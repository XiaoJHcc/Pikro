using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// RAW 稀疏预览（无 UI 端口）返回的不可变结果：内嵌 JPEG 字节、预览尺寸、全分辨率源尺寸、待应用 EXIF 方向与读取字节数。
/// </summary>
public sealed class RawSparsePreviewResult
{
    public RawSparsePreviewResult(
        byte[] jpegBytes,
        int previewWidth,
        int previewHeight,
        int sourceWidth,
        int sourceHeight,
        int exifOrientation,
        long bytesRead)
    {
        ArgumentNullException.ThrowIfNull(jpegBytes);
        JpegBytes = jpegBytes;
        PreviewWidth = previewWidth;
        PreviewHeight = previewHeight;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        ExifOrientation = exifOrientation;
        BytesRead = bytesRead;
    }

    /// <summary>内嵌 JPEG 字节（调用方只读使用）。</summary>
    public byte[] JpegBytes { get; }

    /// <summary>内嵌 JPEG 自身宽度（未应用方向）。</summary>
    public int PreviewWidth { get; }

    /// <summary>内嵌 JPEG 自身高度（未应用方向）。</summary>
    public int PreviewHeight { get; }

    /// <summary>全分辨率源宽度（未应用方向）。</summary>
    public int SourceWidth { get; }

    /// <summary>全分辨率源高度（未应用方向）。</summary>
    public int SourceHeight { get; }

    /// <summary>待应用 EXIF 方向（1..8）。</summary>
    public int ExifOrientation { get; }

    /// <summary>稀疏读取实际读取的原始文件字节数。</summary>
    public long BytesRead { get; }
}

/// <summary>
/// B1 无 UI 的 RAW 稀疏内嵌预览端口：只读取容器头与内嵌 JPEG 段，不触发全尺寸 RAW 开发。
/// </summary>
public interface IRawSparsePreviewProvider
{
    /// <summary>原生库与入口是否可用；缺库或入口缺失时为 false。</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 从本地 RAW 提取内嵌 JPEG 预览；失败、缺库、内存准入拒绝或取消时按契约返回 null 或抛取消。
    /// </summary>
    /// <param name="localPath">本机 RAW 路径（调用方保证不是远端物化路径）。</param>
    /// <param name="minLongEdge">期望的预览最小长边。</param>
    /// <param name="allowSmaller">是否允许返回小于目标的预览。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>稀疏预览结果；不可得时为 null。</returns>
    RawSparsePreviewResult? TryExtract(string localPath, int minLongEdge, bool allowSmaller, CancellationToken cancellationToken = default);
}

/// <summary>
/// B1 无 UI 的 RAW 单帧全分辨率兜底端口：经非原生 <c>rawmakase</c> 单帧输出线性 scRGB 真开发产物。
/// </summary>
public interface IRawFallbackDecoder
{
    /// <summary>原生库与入口是否可用；缺库或入口缺失时为 false。</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 单帧解码本地 RAW；产物已由引擎摆正方向（<see cref="DecodedImage.Orientation"/> = 1），
    /// <see cref="DecodedImage.DecodeSource"/> 为 <see cref="DecodeSource.RawDeveloped"/>。
    /// </summary>
    /// <param name="localPath">本机 RAW 路径。</param>
    /// <param name="maxLongEdge">输出长边上限；null 或非正数表示全分辨率。</param>
    /// <param name="preferredEncoding">期望的像素编码（<see cref="PixelEncoding.RgbaF16"/> 或 <see cref="PixelEncoding.Rgba8"/>）。</param>
    /// <param name="priority">内存准入优先级。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>真开发产物；缺库、准入拒绝、取消失败时为 null 或抛取消。</returns>
    DecodedImage? TryDecode(string localPath, int? maxLongEdge, PixelEncoding preferredEncoding, DecodePriority priority, CancellationToken cancellationToken = default);
}
