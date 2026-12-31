using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// <see cref="IRawFallbackDecoder"/> 的原生实现：经 <c>pv_raw_decode_single_frame</c> 单帧解码 RAW，
/// 以独立工作集估算经 <see cref="MemoryGovernor"/> 准入并串行执行，避免双 RAW 峰值叠加。
/// </summary>
public sealed class RawDevelopNativeFallbackDecoder : IRawFallbackDecoder
{
    private static readonly ILogger Log = AppLog.For(typeof(RawDevelopNativeFallbackDecoder));
    private static readonly SemaphoreSlim SingleFrame = new(1, 1);

    private const long MinEstimateBytes = 64L << 20;
    private const long MaxEstimateBytes = 512L << 20;

    private int _available;

    public RawDevelopNativeFallbackDecoder(string libraryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        string fullPath = Path.GetFullPath(libraryPath);
        NativeLibraryResolver.RegisterPath(PvNative.LibraryName, fullPath);
        _available = 1;
    }

    internal RawDevelopNativeFallbackDecoder()
    {
        _available = 0;
    }

    public bool IsAvailable => Volatile.Read(ref _available) != 0;

    public DecodedImage? TryDecode(
        string localPath,
        int? maxLongEdge,
        PixelEncoding preferredEncoding,
        DecodePriority priority,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(localPath)) return null;
        if (preferredEncoding is not (PixelEncoding.RgbaF16 or PixelEncoding.Rgba8)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (priority != DecodePriority.P0_Current && MemoryGovernor.CurrentLevel == PressureLevel.Critical) return null;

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
                Log.LogDebug(exception, "RAW 单帧兜底读取文件信息失败 {Path}", localPath);
            return null;
        }

        long estimate = EstimateWorkingSet(fileLength, maxLongEdge);
        if (!MemoryGovernor.TryAcquire(estimate, priority, out var permit)) return null;
        using (permit)
        {
            try
            {
                if (!SingleFrame.Wait(0))
                    SingleFrame.Wait(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PvNative.EnsureOk(PvNative.pv_cancel_create(out IntPtr cancel), "pv_cancel_create");
                try
                {
                    int status;
                    PvRawFrameResult result = default;
                    using (cancellationToken.Register(
                        static state =>
                        {
                            IntPtr handle = (IntPtr)state!;
                            _ = PvNative.pv_cancel_request(handle);
                        },
                        cancel))
                    {
                        status = PvNative.pv_raw_decode_single_frame(
                            localPath,
                            maxLongEdge is > 0 ? (uint)maxLongEdge.Value : 0u,
                            PvNative.RenderOutputLinearScRgbRgba16Float,
                            PvNative.GpuDefault,
                            cancel,
                            out result);
                    }

                    if (status != PvNative.StatusOk)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Log.IsEnabled(LogLevel.Debug))
                        {
                            var failure = PvNative.CreateException(status, "pv_raw_decode_single_frame");
                            Log.LogDebug(failure, "RAW 单帧兜底解码失败 {Path}", localPath);
                        }
                        return null;
                    }

                    byte[]? buffer = null;
                    int width = 0;
                    int height = 0;
                    int stride = 0;
                    int sourceWidth = 0;
                    int sourceHeight = 0;
                    try
                    {
                        PvFrame frame = result.Frame;
                        if (frame.Data == IntPtr.Zero || frame.Width == 0 || frame.Height == 0 ||
                            frame.Width > int.MaxValue || frame.Height > int.MaxValue ||
                            frame.Channels != 4 || frame.SampleFormat != (uint)PvSampleFormat.F16Bits ||
                            frame.Len != (ulong)frame.Width * frame.Height * frame.Channels)
                        {
                            return null;
                        }

                        if (result.SourceWidth == 0 || result.SourceHeight == 0 ||
                            result.SourceWidth > int.MaxValue || result.SourceHeight > int.MaxValue)
                        {
                            return null;
                        }

                        width = (int)frame.Width;
                        height = (int)frame.Height;
                        sourceWidth = (int)result.SourceWidth;
                        sourceHeight = (int)result.SourceHeight;
                        stride = checked(width * 8);
                        int byteLength = checked(stride * height);
                        buffer = ImageBufferPool.Rent(byteLength);
                        Marshal.Copy(frame.Data, buffer, 0, byteLength);
                    }
                    finally
                    {
                        if (result.Frame.Data != IntPtr.Zero)
                        {
                            try { _ = PvNative.pv_frame_free(ref result.Frame); }
                            catch (EntryPointNotFoundException exception) { MarkUnavailable(exception); }
                        }
                    }

                    if (buffer is null) return null;
                    DecodedImage f16;
                    try
                    {
                        f16 = ImageBufferPool.CreateImage(
                            buffer,
                            width,
                            height,
                            stride,
                            PixelEncoding.RgbaF16,
                            ImageColorSpace.LinearSrgb,
                            sourceWidth,
                            sourceHeight,
                            orientation: 1,
                            iccProfile: null,
                            decodeSource: DecodeSource.RawDeveloped);
                    }
                    catch
                    {
                        ImageBufferPool.Return(buffer);
                        throw;
                    }

                    if (preferredEncoding == PixelEncoding.RgbaF16)
                    {
                        permit?.SetActual(f16.ByteCount);
                        return f16;
                    }

                    try
                    {
                        var converted = ColorEngine.ToDisplayEncoding(
                            f16,
                            PixelEncoding.Rgba8,
                            ImageColorSpace.Srgb,
                            cancellationToken: cancellationToken);
                        permit?.SetActual(converted.ByteCount);
                        return converted;
                    }
                    finally
                    {
                        f16.Release();
                    }
                }
                finally
                {
                    _ = PvNative.pv_cancel_destroy(cancel);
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
                    Log.LogDebug(exception, "RAW 单帧兜底解码异常 {Path}", localPath);
                return null;
            }
            finally
            {
                SingleFrame.Release();
            }
        }
    }

    internal static long EstimateWorkingSet(long fileLength, int? maxLongEdge)
    {
        long bytes;
        if (fileLength <= 0) bytes = MinEstimateBytes;
        else if (fileLength > MaxEstimateBytes / 12) bytes = MaxEstimateBytes;
        else bytes = Math.Clamp(fileLength * 12L, MinEstimateBytes, MaxEstimateBytes);
        if (maxLongEdge is > 0 and <= 2048) bytes = Math.Max(MinEstimateBytes, bytes * 3 / 4);
        return bytes;
    }

    private void MarkUnavailable(Exception exception)
    {
        if (Interlocked.Exchange(ref _available, 0) == 0) return;
        Log.LogWarning(exception, "RAW 单帧兜底原生接口不可用，已置为不可用并优雅降级。");
    }
}
