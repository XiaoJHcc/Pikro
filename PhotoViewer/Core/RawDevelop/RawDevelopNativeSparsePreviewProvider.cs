using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// <see cref="IRawSparsePreviewProvider"/> 的原生实现：调用 <c>pv_raw_extract_sparse_preview</c>，
/// 以 B1 <see cref="MemoryGovernor"/> 做分配前峰值内存准入，并以有限并发信号量约束同时提取路数。
/// </summary>
public sealed class RawDevelopNativeSparsePreviewProvider : IRawSparsePreviewProvider
{
    private static readonly ILogger Log = AppLog.For(typeof(RawDevelopNativeSparsePreviewProvider));
    private static readonly SemaphoreSlim Concurrency = new(4, 4);

    private const ulong MaxPreviewBytes = 32UL * 1024 * 1024;
    private const ulong WindowsMaxFileBytes = 256UL * 1024 * 1024;
    private const ulong DesktopMaxFileBytes = 512UL * 1024 * 1024;
    private const long SparseReadBudget = 16L * 1024 * 1024;

    private int _available;

    public RawDevelopNativeSparsePreviewProvider(string libraryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        string fullPath = Path.GetFullPath(libraryPath);
        NativeLibraryResolver.RegisterPath(PvNative.LibraryName, fullPath);
        _available = 1;
    }

    internal RawDevelopNativeSparsePreviewProvider()
    {
        _available = 0;
    }

    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    public RawSparsePreviewResult? TryExtract(
        string localPath,
        int minLongEdge,
        bool allowSmaller,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(localPath) || minLongEdge < 0) return null;
        cancellationToken.ThrowIfCancellationRequested();

        long fileLength;
        try
        {
            var info = new FileInfo(localPath);
            if (!info.Exists) return null;
            fileLength = info.Length;
        }
        catch (Exception exception)
        {
            if (Log.IsEnabled(LogLevel.Debug))
                Log.LogDebug(exception, "RAW 稀疏预览读取文件信息失败 {Path}", localPath);
            return null;
        }

        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        ulong maxFileBytes = windows ? WindowsMaxFileBytes : DesktopMaxFileBytes;
        long estimate = windows
            ? Math.Max(0, fileLength) + SparseReadBudget
            : Math.Min(Math.Max(0, fileLength), SparseReadBudget);
        if (estimate <= 0) estimate = 1;
        if (!MemoryGovernor.TryAcquire(estimate, DecodeContext.Priority, out var permit)) return null;
        using (permit)
        {
            try
            {
                if (!Concurrency.Wait(0))
                    Concurrency.Wait(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            try
            {
                int? copiedBytes = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PvNative.EnsureOk(PvNative.pv_cancel_create(out IntPtr cancel), "pv_cancel_create");
                    try
                    {
                        using (cancellationToken.Register(
                            static state =>
                            {
                                IntPtr handle = (IntPtr)state!;
                                _ = PvNative.pv_cancel_request(handle);
                            },
                            cancel))
                        {
                            int status = PvNative.pv_raw_extract_sparse_preview(
                                localPath,
                                (uint)minLongEdge,
                                allowSmaller ? 1 : 0,
                                maxFileBytes,
                                MaxPreviewBytes,
                                cancel,
                                out PvSparsePreview native);
                            if (status != PvNative.StatusOk)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (Log.IsEnabled(LogLevel.Debug))
                                {
                                    var failure = PvNative.CreateException(status, "pv_raw_extract_sparse_preview");
                                    Log.LogDebug(failure, "RAW 稀疏预览提取失败 {Path}", localPath);
                                }
                                return null;
                            }

                            try
                            {
                                if (native.Data == IntPtr.Zero || native.Len == 0 || native.Len > MaxPreviewBytes ||
                                    native.Len > int.MaxValue || native.SourceWidth == 0 || native.SourceHeight == 0 ||
                                    native.SourceWidth > int.MaxValue || native.SourceHeight > int.MaxValue)
                                {
                                    return null;
                                }

                                var jpeg = new byte[(int)native.Len];
                                Marshal.Copy(native.Data, jpeg, 0, jpeg.Length);
                                copiedBytes = jpeg.Length;
                                int orientation = native.ExifOrientation is >= 1 and <= 8 ? (int)native.ExifOrientation : 1;
                                return new RawSparsePreviewResult(
                                    jpeg,
                                    (int)native.PreviewWidth,
                                    (int)native.PreviewHeight,
                                    (int)native.SourceWidth,
                                    (int)native.SourceHeight,
                                    orientation,
                                    (long)native.BytesRead);
                            }
                            finally
                            {
                                _ = PvNative.pv_sparse_preview_free(ref native);
                            }
                        }
                    }
                    finally
                    {
                        _ = PvNative.pv_cancel_destroy(cancel);
                    }
                }
                finally
                {
                    if (copiedBytes is int actual) permit?.SetActual(actual);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
            {
                MarkUnavailable(exception);
                return null;
            }
            catch (Exception exception)
            {
                if (Log.IsEnabled(LogLevel.Debug))
                    Log.LogDebug(exception, "RAW 稀疏预览提取异常 {Path}", localPath);
                return null;
            }
            finally
            {
                Concurrency.Release();
            }
        }
    }

    private void MarkUnavailable(Exception exception)
    {
        if (Interlocked.Exchange(ref _available, 0) == 0) return;
        Log.LogWarning(exception, "RAW 稀疏预览原生接口不可用，已置为不可用并优雅降级。");
    }
}
