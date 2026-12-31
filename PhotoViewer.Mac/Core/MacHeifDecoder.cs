using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading.Tasks;
#if MACOS
using Foundation;
#endif
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Apple;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Mac.Core;

public sealed class MacHeifDecoder : IHeifDecoder
{
    public bool IsSupported => OperatingSystem.IsMacOS();

    /// <summary>ImageIO 路径全部预旋转(全尺寸走 CTM、代理走 WithTransform),BitmapLoader 不再二次旋转。</summary>
    public bool OutputPreRotated => true;

    /// <summary>
    /// 解码 HEIF。maxSize = null 全分辨率(CGImageSourceCreateImageAtIndex);
    /// 非空走编解码器级子采样(CGImageSourceCreateThumbnailAtIndex,省解码成本与瞬时峰值)。
    /// </summary>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
    {
        string? path = file.TryGetLocalPath();
        byte[]? data = null;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            path = null;
            try
            {
                await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
                if (stream is System.IO.MemoryStream ms
                    && ms.Position == 0
                    && ms.TryGetBuffer(out var seg)
                    && seg.Array != null
                    && seg.Offset == 0
                    && seg.Count == seg.Array.Length)
                {
                    data = seg.Array;
                }
                else
                {
                    using var buffer = new System.IO.MemoryStream();
                    await stream.CopyToAsync(buffer).ConfigureAwait(false);
                    data = buffer.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        return await Task.Run(() =>
        {
#if MACOS
            using var pool = new NSAutoreleasePool();
#endif
            return maxSize.HasValue
                ? AppleImageIoDecoder.DecodeSubsampled(path, maxSize.Value, data,
                    preferEmbedded: AppleImageIoDecoder.PreferEmbedded(file, maxSize.Value))
                : AppleImageIoDecoder.DecodeFull(path, null, data);
        }).ConfigureAwait(false);
    }

    internal static DecodedImage? DecodeSubsampledWithImageIO(string path, int maxSize, bool preferEmbedded = false)
        => AppleImageIoDecoder.DecodeSubsampled(path, maxSize, preferEmbedded: preferEmbedded);

    internal static DecodedImage? DecodeWithImageIO(string path, int? maxSize)
        => AppleImageIoDecoder.DecodeFull(path, maxSize);
}
