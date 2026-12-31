using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>
/// 协议源可寻址只读流：按 2 MiB 块经 <c>SDIO_GetContentData (0x923D)</c> 按需拉取任意 64 位偏移，
/// 每次读取都从当前活动会话代际取内容客户端，绝不整文件一次性下载。
/// </summary>
internal sealed class PtpContentReadStream : Stream
{
    public const int ChunkSize = 2 * 1024 * 1024;

    private readonly IPtpContentAccessProvider _provider;
    private readonly uint _slotId;
    private readonly uint _contentId;
    private readonly ushort _fileId;
    private readonly long _length;

    private long _position;
    private long _cachedChunkStart = -1;
    private byte[]? _cachedChunk;
    private bool _disposed;

    public PtpContentReadStream(
        IPtpContentAccessProvider provider,
        uint slotId,
        uint contentId,
        ushort fileId,
        ulong fileSize)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (fileSize > long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(fileSize), "文件大小超过流可寻址范围");
        _provider = provider;
        _slotId = slotId;
        _contentId = contentId;
        _fileId = fileId;
        _length = (long)fileSize;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }
        set
        {
            ThrowIfDisposed();
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _position = value;
        }
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBuffer(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBuffer(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
        => ReadCoreAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0) throw new IOException(Strings.Reason.StorageNoDirectModify);
        _position = target;
        return target;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        _cachedChunk = null;
        base.Dispose(disposing);
    }

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _position >= _length) return 0;

        if (_cachedChunk is null || _position < _cachedChunkStart
            || _position >= _cachedChunkStart + _cachedChunk.Length)
        {
            long remaining = _length - _position;
            uint maxBytes = (uint)Math.Min(ChunkSize, remaining);
            bool isEndPoint = _position + maxBytes >= _length;
            PtpContentSession session = await _provider
                .RequireContentSessionAsync(_slotId, cancellationToken)
                .ConfigureAwait(false);
            var chunk = await session.Contents
                .GetContentDataChunkAsync(
                    _contentId,
                    _slotId,
                    _fileId,
                    (ulong)_position,
                    maxBytes,
                    isEndPoint,
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if ((uint)chunk.Data.Length > maxBytes)
                throw new StorageException(StorageError.IoError, "协议源返回了超出请求范围的内容块");
            _cachedChunkStart = _position;
            _cachedChunk = chunk.Data;
        }

        if (_cachedChunk.Length == 0) return 0;
        int innerOffset = checked((int)(_position - _cachedChunkStart));
        int available = _cachedChunk.Length - innerOffset;
        if (available <= 0)
        {
            _cachedChunk = null;
            return 0;
        }

        int toCopy = Math.Min(Math.Min(buffer.Length, available), (int)Math.Min(int.MaxValue, _length - _position));
        _cachedChunk.AsSpan(innerOffset, toCopy).CopyTo(buffer.Span);
        _position += toCopy;
        return toCopy;
    }

    private static void ValidateBuffer(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PtpContentReadStream));
    }
}
