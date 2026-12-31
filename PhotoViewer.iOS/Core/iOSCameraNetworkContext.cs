using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using CoreFoundation;
using Network;
using PtpRemote.Transport;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// iOS 相机网络上下文工厂：对外部相机目标使用 Network.framework 的 TCP 连接并锁定 Wi-Fi 接口，
/// 防止连接无外网相机热点时回落到蜂窝网络；对回环地址保留普通 TcpClient 路由以承载 SSH 本地端口桥。
/// 多播租约默认未注入，保留后续获批组播权限后的扩展位。
/// </summary>
internal static class iOSCameraNetworkContext
{
    /// <summary>创建 iOS 相机网络上下文。</summary>
    /// <param name="acquireMulticastLease">可选多播租约工厂；默认未获批，SSDP 组播不可用。</param>
    /// <returns>平台网络上下文。</returns>
    internal static IosPlatformNetworkContext Create(
        Func<CancellationToken, ValueTask<IAsyncDisposable>>? acquireMulticastLease = null)
        => new(OpenTcpStreamAsync, acquireMulticastLease);

    /// <summary>判断相机主机地址是否为本机回环。</summary>
    /// <param name="host">主机名或 IP 字面量。</param>
    /// <returns>是否为回环地址。</returns>
    internal static bool IsLoopbackHost(string host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        string trimmed = host.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out IPAddress? address) && IPAddress.IsLoopback(address);
    }

    private static async ValueTask<Stream> OpenTcpStreamAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        cancellationToken.ThrowIfCancellationRequested();

        if (IsLoopbackHost(host))
        {
            return await OpenLoopbackStreamAsync(host, port, cancellationToken).ConfigureAwait(false);
        }

        return await OpenWifiOnlyStreamAsync(host, port, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> OpenLoopbackStreamAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        string normalized = host.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']'))
        {
            normalized = normalized[1..^1];
        }

        AddressFamily family = normalized.Contains(':', StringComparison.Ordinal)
            ? AddressFamily.InterNetworkV6
            : AddressFamily.InterNetwork;
        var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            string connectHost = string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
                ? IPAddress.Loopback.ToString()
                : normalized;
            await socket.ConnectAsync(connectHost, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async ValueTask<Stream> OpenWifiOnlyStreamAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        using NWParameters parameters = NWParameters.CreateTcp(options =>
        {
            if (options is NWProtocolTcpOptions tcp) tcp.SetNoDelay(true);
        });
        parameters.RequiredInterfaceType = NWInterfaceType.Wifi;

        using NWEndpoint endpoint = NWEndpoint.Create(host.Trim(), port.ToString(CultureInfo.InvariantCulture))
            ?? throw new IOException($"无法创建相机连接地址 {host}:{port}。");
        var connection = new NWConnection(endpoint, parameters);
        var stream = new NWConnectionStream(connection, host.Trim(), port);
        try
        {
            await stream.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 以 Thread-safe 双向异步 Stream 封装 <see cref="NWConnection"/>：
    /// 独立接收泵入队保证并行读写与可取消等待，写侧串行发送并映射错误、EOF 与半关闭。
    /// </summary>
    private sealed class NWConnectionStream : Stream
    {
        private const uint MaxReadChunk = 64 * 1024;
        private const int MaxBufferedChunks = 16;
        private static long s_queueSequence;

        private readonly record struct PooledChunk(byte[] Buffer, int Length);

        private readonly DispatchQueue _queue;
        private readonly NWConnection _connection;
        private readonly string _host;
        private readonly int _port;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<PooledChunk> _receive = Channel.CreateBounded<PooledChunk>(
            new BoundedChannelOptions(MaxBufferedChunks)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
            });
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly SemaphoreSlim _readGate = new(1, 1);
        private readonly object _gate = new();

        private Exception? _failure;
        private string? _waitingMessage;
        private byte[]? _readBuffer;
        private int _readLength;
        private int _readOffset;
        private int _disposed;
        private int _nativeDisposed;
        private int _receiveStarted;

        internal NWConnectionStream(NWConnection connection, string host, int port)
        {
            _connection = connection;
            _host = host;
            _port = port;
            long id = Interlocked.Increment(ref s_queueSequence);
            _queue = new DispatchQueue($"cc.xiaojh.pikro.camera.net.{id}");
            _connection.SetQueue(_queue);
            _connection.SetStateChangeHandler(OnStateChanged);
            _connection.Start();
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;

        public override bool CanWrite => Volatile.Read(ref _disposed) == 0;

        public override bool CanSeek => false;

        public override bool CanTimeout => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal async Task ConnectAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                string? waiting;
                lock (_gate) waiting = _waitingMessage;
                string message = string.IsNullOrWhiteSpace(waiting)
                    ? $"连接相机 {_host}:{_port} 已取消。"
                    : $"连接相机 {_host}:{_port} 等待网络或本地网络授权时已取消：{waiting}";
                throw new OperationCanceledException(message, cancellationToken);
            }
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfFailed();
                while (true)
                {
                    if (_readBuffer is { } pending && _readOffset < _readLength)
                    {
                        int take = Math.Min(buffer.Length, _readLength - _readOffset);
                        pending.AsSpan(_readOffset, take).CopyTo(buffer.Span);
                        _readOffset += take;
                        if (_readOffset == _readLength)
                        {
                            _readBuffer = null;
                            _readLength = 0;
                            _readOffset = 0;
                            ArrayPool<byte>.Shared.Return(pending);
                        }

                        return take;
                    }

                    bool available;
                    try
                    {
                        available = await _receive.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ThrowIfFailed();
                        throw new IOException($"读取相机 {_host}:{_port} 连接失败。", exception);
                    }

                    if (!available)
                    {
                        ThrowIfFailed();
                        return 0;
                    }

                    if (_receive.Reader.TryRead(out PooledChunk chunk))
                    {
                        _readBuffer = chunk.Buffer;
                        _readLength = chunk.Length;
                        _readOffset = 0;
                    }
                }
            }
            finally
            {
                _readGate.Release();
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(Span<byte> buffer)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                int read = ReadAsync(rented.AsMemory(0, buffer.Length), CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
                rented.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfFailed();
                byte[] payload = MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment)
                    && segment.Array is not null
                    && segment.Offset == 0
                    && segment.Count == segment.Array.Length
                    ? segment.Array
                    : buffer.ToArray();
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _connection.Send(payload, NWContentContext.DefaultMessage, false, error =>
                {
                    if (error is not null) completion.TrySetException(MapError(error, _host, _port));
                    else completion.TrySetResult(true);
                });
                try
                {
                    await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Abort(new IOException($"写入相机 {_host}:{_port} 已取消。"));
                    throw;
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(ReadOnlySpan<byte> buffer)
            => WriteAsync(buffer.ToArray().AsMemory(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count)
            => Write(buffer.AsSpan(offset, count));

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            _writeGate.Release();
            ThrowIfFailed();
        }

        public override void Flush()
            => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                var disposedException = new ObjectDisposedException(nameof(NWConnectionStream));
                lock (_gate) _failure ??= disposedException;
                _ready.TrySetException(disposedException);
                _receive.Writer.TryComplete(disposedException);
                DrainBufferedChunks();
                try
                {
                    // NWConnection.Cancel 为异步终结，原生句柄释放延后至 Cancelled 回调执行，避免与在途回调竞态。
                    _connection.Cancel();
                }
                catch (Exception)
                {
                    DisposeNativeHandlesOnce();
                }
            }

            base.Dispose(disposing);
        }

        private void DrainBufferedChunks()
        {
            while (_receive.Reader.TryRead(out PooledChunk chunk))
            {
                ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }

            byte[]? pending = Interlocked.Exchange(ref _readBuffer, null);
            if (pending is not null)
            {
                _readLength = 0;
                _readOffset = 0;
                ArrayPool<byte>.Shared.Return(pending);
            }
        }

        private void DisposeNativeHandlesOnce()
        {
            if (Interlocked.Exchange(ref _nativeDisposed, 1) != 0) return;
            try { _connection.Dispose(); } catch (Exception) { }
            try { _queue.Dispose(); } catch (Exception) { }
        }

        public override ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private void OnStateChanged(NWConnectionState state, NWError? error)
        {
            if (state == NWConnectionState.Cancelled)
            {
                if (Volatile.Read(ref _disposed) == 0)
                    RecordFailure(new IOException($"连接相机 {_host}:{_port} 已取消。"));
                DisposeNativeHandlesOnce();
                return;
            }

            if (Volatile.Read(ref _disposed) != 0) return;
            switch (state)
            {
                case NWConnectionState.Ready:
                    lock (_gate) _waitingMessage = null;
                    _ready.TrySetResult(true);
                    StartReceive();
                    break;

                case NWConnectionState.Waiting:
                    string waitingMessage = error is null
                        ? "网络不可用或等待本地网络授权"
                        : MapError(error, _host, _port).Message;
                    lock (_gate) _waitingMessage = waitingMessage;
                    break;

                case NWConnectionState.Failed:
                    RecordFailure(error is null
                        ? new IOException($"连接相机 {_host}:{_port} 失败。")
                        : MapError(error, _host, _port));
                    break;
            }
        }

        private void StartReceive()
        {
            if (Interlocked.Exchange(ref _receiveStarted, 1) != 0) return;
            BeginReceive();
        }

        private void BeginReceive()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _connection.ReceiveData(1, MaxReadChunk, OnReceive);
            }
            catch (Exception exception)
            {
                if (Volatile.Read(ref _disposed) == 0) RecordFailure(exception);
            }
        }

        private void OnReceive(DispatchData? data, NWContentContext? context, bool isComplete, NWError? error)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                data?.Dispose();
                return;
            }

            if (error is not null)
            {
                data?.Dispose();
                RecordFailure(MapError(error, _host, _port));
                return;
            }

            PooledChunk? chunk = null;
            if (data is not null)
            {
                try
                {
                    chunk = CopyDispatchDataToPooledChunk(data);
                }
                finally
                {
                    data.Dispose();
                }
            }

            if (chunk is { } item)
            {
                if (_receive.Writer.TryWrite(item))
                {
                    if (isComplete) _receive.Writer.TryComplete();
                    else BeginReceive();
                    return;
                }

                // 背压：不阻塞当前连接队列，待消费方腾出槽位后再继续拉下一块。
                _ = WriteChunkAndResumeAsync(item, isComplete);
                return;
            }

            if (isComplete)
            {
                _receive.Writer.TryComplete();
                return;
            }

            BeginReceive();
        }

        private static unsafe PooledChunk? CopyDispatchDataToPooledChunk(DispatchData data)
        {
            using DispatchData mapped = data.CreateMap(out IntPtr pointer, out nuint mappedSize);
            int size = checked((int)mappedSize);
            if (size <= 0 || pointer == IntPtr.Zero) return null;
            byte[] rented = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                new ReadOnlySpan<byte>((void*)pointer, size).CopyTo(rented);
                return new PooledChunk(rented, size);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }

        private async Task WriteChunkAndResumeAsync(PooledChunk chunk, bool isComplete)
        {
            bool handedOff = false;
            try
            {
                await _receive.Writer.WriteAsync(chunk).ConfigureAwait(false);
                handedOff = true;
                if (isComplete) _receive.Writer.TryComplete();
                else if (Volatile.Read(ref _disposed) == 0) _queue.DispatchAsync(BeginReceive);
            }
            catch (ChannelClosedException)
            {
            }
            catch (Exception exception)
            {
                if (Volatile.Read(ref _disposed) == 0) RecordFailure(exception);
            }
            finally
            {
                if (!handedOff) ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }
        }

        private void RecordFailure(Exception exception)
        {
            lock (_gate)
            {
                _failure ??= exception;
                exception = _failure;
            }

            _ready.TrySetException(exception);
            _receive.Writer.TryComplete(exception);
        }

        private void Abort(Exception exception)
        {
            RecordFailure(exception);
            try
            {
                _connection.Cancel();
            }
            catch (Exception)
            {
                // 中止路径尽力而为。
            }
        }

        private void ThrowIfFailed()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Exception? failure;
            lock (_gate) failure = _failure;
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private static Exception MapError(NWError error, string host, int port)
        {
            return error.ErrorDomain switch
            {
                NWErrorDomain.Posix => error.ErrorCode switch
                {
                    1 => new UnauthorizedAccessException($"系统拒绝了访问本地网络以连接相机 {host}:{port} 的权限。"),
                    50 or 51 or 65 => new SocketException((int)SocketError.NetworkUnreachable),
                    54 => new IOException($"相机 {host}:{port} 重置了连接。",
                        new SocketException((int)SocketError.ConnectionReset)),
                    60 => new TimeoutException($"连接相机 {host}:{port} 超时。"),
                    61 => new SocketException((int)SocketError.ConnectionRefused),
                    _ => new IOException($"连接相机 {host}:{port} 失败（POSIX {error.ErrorCode}）。"),
                },
                NWErrorDomain.Dns => new SocketException((int)SocketError.HostNotFound),
                NWErrorDomain.Tls => new IOException($"与相机 {host}:{port} 的 TLS 握手失败。"),
                _ => new IOException($"连接相机 {host}:{port} 失败（{error.ErrorDomain} {error.ErrorCode}）。"),
            };
        }
    }
}
