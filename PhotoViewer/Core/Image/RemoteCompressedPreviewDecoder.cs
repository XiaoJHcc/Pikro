using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Jpeg;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 远端协议压缩预览（如 Sony PTP 3 <c>0x923E</c> Thumbnail / Screennail）的统一内存解码器：
/// 按容器魔数自动识别 JPEG 与 ISOBMFF/HEIF 双格式，零落盘直接解码；
/// 供胶片栏缩略图、无线代理档与主图顶替预览共用，消除各链路重复拷贝与只认 JPEG 的盲区。
/// </summary>
internal static class RemoteCompressedPreviewDecoder
{
    private static readonly ILogger Log = AppLog.For(typeof(RemoteCompressedPreviewDecoder));

    private const int MinValidImageBytes = 100;

    /// <summary>从可能经过包装的文件引用中解析内嵌缩略图提供方。</summary>
    internal static IEmbeddedThumbnailProvider? UnwrapProvider(IFileRef? file)
    {
        IFileRef? current = file;
        while (current != null)
        {
            if (current is IEmbeddedThumbnailProvider provider) return provider;
            current = current is IFileRefWrapper wrapper ? wrapper.InnerFile : null;
        }

        return null;
    }

    /// <summary>从可能经过包装的文件引用中读取预取像素尺寸。</summary>
    internal static PhotoPixelSize? TryGetPrefetchedPixelSize(IFileRef? file)
    {
        IFileRef? current = file;
        while (current != null)
        {
            if (current is IPrefetchedMetadataProvider provider
                && provider.TryGetPrefetchedMetadata()?.PixelSize is { Width: > 0, Height: > 0 } size)
            {
                return size;
            }

            current = current is IFileRefWrapper wrapper ? wrapper.InnerFile : null;
        }

        return null;
    }

    /// <summary>判定载荷是否为 JPEG（SOI 魔数 <c>FF D8</c>）。</summary>
    internal static bool IsJpegBytes(ReadOnlySpan<byte> data)
        => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8;

    /// <summary>判定载荷是否为 ISOBMFF / HEIF 容器（offset 4 处为 <c>ftyp</c>）。</summary>
    internal static bool IsHeifBytes(ReadOnlySpan<byte> data)
        => data.Length >= 12
            && data[4] == (byte)'f'
            && data[5] == (byte)'t'
            && data[6] == (byte)'y'
            && data[7] == (byte)'p';

    /// <summary>
    /// 零冗余拷贝读取流内完整字节数组：若底层已是可暴露完整缓冲的 <see cref="MemoryStream"/> 直接复用，
    /// 否则一次性拷贝到紧凑数组。
    /// </summary>
    internal static async Task<byte[]> ReadStreamBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (stream is MemoryStream memoryStream
            && memoryStream.Position == 0
            && memoryStream.TryGetBuffer(out ArraySegment<byte> segment)
            && segment.Array != null
            && segment.Offset == 0
            && segment.Count == segment.Array.Length)
        {
            return segment.Array;
        }

        int initialCapacity = stream.CanSeek && stream.Length > 0 && stream.Length <= int.MaxValue
            ? (int)stream.Length
            : 0;
        using var buffer = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.TryGetBuffer(out ArraySegment<byte> copied)
            && copied.Array != null
            && copied.Offset == 0
            && copied.Count == copied.Array.Length)
        {
            return copied.Array;
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// 解码协议压缩预览为显示朝向的 sRGB8 列表缩略图（JPEG 走 Skia，HEIF 走注入的 <see cref="HeifLoader"/>）。
    /// </summary>
    internal static async Task<DecodedImage?> DecodeThumbnailAsync(
        IFileRef file,
        byte[] bytes,
        int targetShortSide,
        CancellationToken cancellationToken)
    {
        if (bytes.Length < MinValidImageBytes) return null;
        cancellationToken.ThrowIfCancellationRequested();

        if (IsJpegBytes(bytes))
        {
            return DecodeJpegThumbnail(bytes, targetShortSide);
        }

        if (IsHeifBytes(bytes))
        {
            return await DecodeHeifThumbnailAsync(file, bytes, targetShortSide, cancellationToken)
                .ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// 解码协议 Screennail 为符合平台展示编码契约的展示产物（<c>RgbaF16/LinearSrgb</c>、<c>Rgba8/DisplayP3</c>
    /// 或未注入策略时的 <c>Bgra32/Srgb</c>），并保留准确的全分辨率源尺寸、方向与内存准入记账。
    /// </summary>
    internal static async Task<DecodedImage?> DecodePresentationAsync(
        IFileRef file,
        IEmbeddedThumbnailProvider provider,
        PixelEncoding targetEncoding,
        DecodePriority priority,
        CancellationToken cancellationToken,
        bool manageAdmission = true)
    {
        await using var stream = await provider
            .OpenThumbnailStreamAsync(EmbeddedThumbnailTier.QuickPreview, cancellationToken)
            .ConfigureAwait(false);
        if (stream == null) return null;

        byte[] bytes = await ReadStreamBytesAsync(stream, cancellationToken).ConfigureAwait(false);
        return await DecodePresentationBytesAsync(
            file,
            bytes,
            targetEncoding,
            priority,
            cancellationToken,
            manageAdmission).ConfigureAwait(false);
    }

    /// <summary>直接从已读取的 Screennail 字节解码为展示产物（JPEG / HEIF 双格式）。</summary>
    internal static async Task<DecodedImage?> DecodePresentationBytesAsync(
        IFileRef file,
        byte[] bytes,
        PixelEncoding targetEncoding,
        DecodePriority priority,
        CancellationToken cancellationToken,
        bool manageAdmission = true)
    {
        if (bytes.Length < MinValidImageBytes) return null;
        cancellationToken.ThrowIfCancellationRequested();

        if (IsJpegBytes(bytes))
        {
            return DecodeJpegPresentation(file, bytes, targetEncoding, priority, cancellationToken, manageAdmission);
        }

        if (IsHeifBytes(bytes))
        {
            return await DecodeHeifPresentationAsync(
                file,
                bytes,
                targetEncoding,
                priority,
                cancellationToken,
                manageAdmission).ConfigureAwait(false);
        }

        return null;
    }

    private static DecodedImage? DecodeJpegThumbnail(byte[] bytes, int targetShortSide)
    {
        int decodeWidth;
        var dims = JpegDimensionReader.TryReadDimensions(bytes);
        if (dims.width > 0 && dims.height > 0)
        {
            int byteShort = Math.Min(dims.width, dims.height);
            double ratio = (double)targetShortSide / byteShort;
            if (ratio >= 1.0) ratio = 1.0;
            decodeWidth = Math.Max(1, (int)Math.Round(dims.width * ratio));
        }
        else
        {
            decodeWidth = targetShortSide;
        }

        using var ms = new MemoryStream(bytes, writable: false);
        var decoded = SkiaImageCodec.DecodeToWidth(ms, decodeWidth);
        if (decoded == null) return null;

        try
        {
            ms.Position = 0;
            var dirs = ImageMetadataReader.ReadMetadata(ms);
            var orientation = ImageOrientationInfo.FromDirectories(dirs, isHeif: false);
            if (orientation.RotationDegreesCw != 0 || orientation.MirrorHorizontal)
            {
                var rotated = SkiaImageCodec.ApplyOrientation(
                    decoded, orientation.RotationDegreesCw, orientation.MirrorHorizontal);
                if (rotated != null && !ReferenceEquals(rotated, decoded))
                {
                    decoded.Dispose();
                    decoded = rotated;
                }
            }
        }
        catch
        {
            // 协议缩略图可能不含 EXIF 头，保持解码原方向。
        }

        return ConvertToSrgbOrDispose(decoded);
    }

    private static async Task<DecodedImage?> DecodeHeifThumbnailAsync(
        IFileRef file,
        byte[] bytes,
        int targetShortSide,
        CancellationToken cancellationToken)
    {
        if (!HeifLoader.IsSupported) return null;

        int maxLongEdge = ResolveHeifThumbLongEdge(file, targetShortSide);
        var memoryFile = new InMemoryPreviewFileRef(file, bytes, ".hif");
        var decoded = await HeifLoader.DecodeAsync(memoryFile, maxLongEdge).ConfigureAwait(false);
        if (decoded == null) return null;
        if (cancellationToken.IsCancellationRequested)
        {
            decoded.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!HeifLoader.OutputPreRotated)
        {
            int rotation = ReadHeifRotationDegrees(bytes);
            if (rotation != 0)
            {
                var rotated = SkiaImageCodec.ApplyOrientation(decoded, rotation, false);
                if (rotated != null && !ReferenceEquals(rotated, decoded))
                {
                    decoded.Dispose();
                    decoded = rotated;
                }
            }
        }

        return ConvertToSrgbOrDispose(decoded);
    }

    private static DecodedImage? DecodeJpegPresentation(
        IFileRef file,
        byte[] bytes,
        PixelEncoding targetEncoding,
        DecodePriority priority,
        CancellationToken cancellationToken,
        bool manageAdmission)
    {
        int orientation = 1;
        int estimatedWidth = 0;
        int estimatedHeight = 0;
        using var buffer = new MemoryStream(bytes, writable: false);
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(buffer);
            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 != null
                && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var orientationValue)
                && orientationValue is >= 1 and <= 8)
            {
                orientation = orientationValue;
            }

            var jpeg = directories.OfType<JpegDirectory>().FirstOrDefault();
            if (jpeg != null)
            {
                estimatedWidth = jpeg.TryGetInt32(JpegDirectory.TagImageWidth, out var width) ? width : 0;
                estimatedHeight = jpeg.TryGetInt32(JpegDirectory.TagImageHeight, out var height) ? height : 0;
            }
        }
        catch
        {
            orientation = 1;
        }

        MemoryGovernor.AdmissionPermit? permit = null;
        if (manageAdmission)
        {
            long estimate = estimatedWidth > 0 && estimatedHeight > 0
                ? (long)estimatedWidth * estimatedHeight * DecodedImage.BytesPerPixel(targetEncoding)
                : 2048L * 1536L * DecodedImage.BytesPerPixel(targetEncoding);
            if (!MemoryGovernor.TryAcquire(estimate, priority, out permit))
                return null;
        }

        using (permit)
        {
            buffer.Position = 0;
            var raw = SkiaImageCodec.Decode(buffer);
            if (raw == null) return null;
            try
            {
                var prefetched = TryGetPrefetchedPixelSize(file);
                int sourceWidth = prefetched?.Width ?? raw.Width;
                int sourceHeight = prefetched?.Height ?? raw.Height;
                var converted = ConvertToPresentationEncoding(
                    raw,
                    targetEncoding,
                    sourceWidth,
                    sourceHeight,
                    orientation,
                    cancellationToken);
                if (converted != null)
                    permit?.SetActual(raw.ByteCount + converted.ByteCount);
                return converted;
            }
            finally
            {
                raw.Release();
            }
        }
    }

    private static async Task<DecodedImage?> DecodeHeifPresentationAsync(
        IFileRef file,
        byte[] bytes,
        PixelEncoding targetEncoding,
        DecodePriority priority,
        CancellationToken cancellationToken,
        bool manageAdmission)
    {
        if (!HeifLoader.IsSupported) return null;

        MemoryGovernor.AdmissionPermit? permit = null;
        if (manageAdmission)
        {
            long estimate = 2048L * 1536L * DecodedImage.BytesPerPixel(targetEncoding);
            if (!MemoryGovernor.TryAcquire(estimate, priority, out permit))
                return null;
        }

        using (permit)
        {
            var memoryFile = new InMemoryPreviewFileRef(file, bytes, ".hif");
            var raw = await HeifLoader.DecodeAsync(memoryFile, maxSize: null).ConfigureAwait(false);
            if (raw == null) return null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool preRotated = HeifLoader.OutputPreRotated;
                int orientation = preRotated ? 1 : RotationDegreesToExifOrientation(ReadHeifRotationDegrees(bytes));
                var prefetched = TryGetPrefetchedPixelSize(file);
                int sourceWidth = raw.Width;
                int sourceHeight = raw.Height;
                if (prefetched is { Width: > 0, Height: > 0 } size)
                {
                    if (preRotated)
                    {
                        // 已预旋转产物（Orientation=1）要求 SourceWidth/SourceHeight 与产物朝向一致，
                        // 避免竖拍 HEIF 的传感器横尺寸与已摆正像素方向错配导致视口变形。
                        bool rawPortrait = raw.Height > raw.Width;
                        bool prefetchedPortrait = size.Height > size.Width;
                        if (rawPortrait != prefetchedPortrait && size.Width != size.Height)
                        {
                            sourceWidth = size.Height;
                            sourceHeight = size.Width;
                        }
                        else
                        {
                            sourceWidth = size.Width;
                            sourceHeight = size.Height;
                        }
                    }
                    else
                    {
                        sourceWidth = size.Width;
                        sourceHeight = size.Height;
                    }
                }

                var converted = ConvertToPresentationEncoding(
                    raw,
                    targetEncoding,
                    sourceWidth,
                    sourceHeight,
                    orientation,
                    cancellationToken);
                if (converted != null)
                    permit?.SetActual(raw.ByteCount + converted.ByteCount);
                return converted;
            }
            finally
            {
                raw.Release();
            }
        }
    }

    private static DecodedImage? ConvertToPresentationEncoding(
        DecodedImage raw,
        PixelEncoding targetEncoding,
        int sourceWidth,
        int sourceHeight,
        int orientation,
        CancellationToken cancellationToken)
    {
        if (targetEncoding == PixelEncoding.RgbaF16)
        {
            return ColorEngine.ToScRgb16(raw, sourceWidth, sourceHeight, orientation);
        }

        var colorSpace = targetEncoding == PixelEncoding.Rgba8
            ? ImageColorSpace.DisplayP3
            : ImageColorSpace.Srgb;
        return ColorEngine.ToDisplayEncoding(
            raw,
            targetEncoding,
            colorSpace,
            cancellationToken: cancellationToken,
            sourceWidth: sourceWidth,
            sourceHeight: sourceHeight,
            orientation: orientation);
    }

    private static DecodedImage? ConvertToSrgbOrDispose(DecodedImage image)
    {
        if (image.Encoding == PixelEncoding.Bgra32 && image.ColorSpace == ImageColorSpace.Srgb)
            return image;
        try
        {
            var srgb = ColorEngine.ToSrgb8(image);
            if (!ReferenceEquals(srgb, image)) image.Dispose();
            return srgb;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "RemoteCompressedPreviewDecoder: sRGB 出口转换失败，丢弃该来源");
            image.Dispose();
            return null;
        }
    }

    private static int ResolveHeifThumbLongEdge(IFileRef file, int targetShortSide)
    {
        var prefetched = TryGetPrefetchedPixelSize(file);
        double ratio = prefetched is { Width: > 0, Height: > 0 } size
            ? Math.Max(size.Width, size.Height) / (double)Math.Min(size.Width, size.Height)
            : 2.0;
        if (!double.IsFinite(ratio) || ratio < 1.0) ratio = 1.0;
        double longEdge = targetShortSide * ratio;
        return longEdge >= int.MaxValue ? int.MaxValue : Math.Max(targetShortSide, (int)Math.Ceiling(longEdge));
    }

    private static int ReadHeifRotationDegrees(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            if (HeifOrientationReader.TryReadRotationDegreesCw(ms) is { } irot)
                return irot;
            ms.Position = 0;
            var dirs = ImageMetadataReader.ReadMetadata(ms);
            return ImageOrientationInfo.FromDirectories(dirs, isHeif: true).RotationDegreesCw;
        }
        catch
        {
            return 0;
        }
    }

    private static int RotationDegreesToExifOrientation(int rotationDegreesCw) => rotationDegreesCw switch
    {
        90 => 6,
        180 => 3,
        270 => 8,
        _ => 1,
    };

    /// <summary>将已拉取到内存的压缩预览字节包装为只读 <see cref="IFileRef"/>，供各平台 HEIF 解码器零落盘直接解码。</summary>
    private sealed class InMemoryPreviewFileRef : IFileRef
    {
        private readonly IFileRef _original;
        private readonly byte[] _bytes;

        public InMemoryPreviewFileRef(IFileRef original, byte[] bytes, string extension)
        {
            _original = original;
            _bytes = bytes;
            string stem = System.IO.Path.GetFileNameWithoutExtension(original.Name);
            Name = (string.IsNullOrEmpty(stem) ? "preview" : stem) + extension;
        }

        public string Name { get; }

        public Uri Path => _original.Path;

        public StorageItemId StorageId => _original.StorageId;

        public StorageCapabilities Capabilities => _original.Capabilities;

        public StorageProfile Profile => _original.Profile;

        public string? TryGetLocalPath() => null;

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
            => new((ulong)_bytes.Length, null, new StorageRevision(_bytes.Length, null, null));

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new MemoryStream(_bytes, 0, _bytes.Length, writable: false, publiclyVisible: true));
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(TryGetEnumeratedBasicProperties()!);
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }
}
