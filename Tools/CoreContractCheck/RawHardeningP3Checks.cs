using System.Reflection;
using System.Runtime.InteropServices;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// RAW 补强 P3.2 契约自检：无 UI 稀疏预览与单帧兜底 ABI 布局、缺库优雅降级、
/// 本地 RAW 缩略图优先稀疏预览且非本地 RAW 不物化。
/// </summary>
internal static class RawHardeningP3Checks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("P3.2 RAW 稀疏预览与单帧兜底结构体布局");
        CheckAbiLayout(c);

        c.Section("P3.2 RAW 原生库缺库优雅降级");
        CheckMissingNativeLibrary(c);

        c.Section("P3.2 缩略图稀疏预览与远端零物化");
        await CheckThumbnailSparsePreviewAsync(c, root);
    }

    private static void CheckAbiLayout(Checks c)
    {
        c.Equal("PvSparsePreview sizeof == 56", 56, Marshal.SizeOf<PvSparsePreview>());
        c.Equal("PvSparsePreview.Data offset 0", 0, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.Data)));
        c.Equal("PvSparsePreview.Len offset 8", 8, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.Len)));
        c.Equal("PvSparsePreview.Capacity offset 16", 16, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.Capacity)));
        c.Equal("PvSparsePreview.PreviewWidth offset 24", 24, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.PreviewWidth)));
        c.Equal("PvSparsePreview.PreviewHeight offset 28", 28, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.PreviewHeight)));
        c.Equal("PvSparsePreview.SourceWidth offset 32", 32, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.SourceWidth)));
        c.Equal("PvSparsePreview.SourceHeight offset 36", 36, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.SourceHeight)));
        c.Equal("PvSparsePreview.ExifOrientation offset 40", 40, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.ExifOrientation)));
        c.Equal("PvSparsePreview.Flags offset 44", 44, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.Flags)));
        c.Equal("PvSparsePreview.BytesRead offset 48", 48, (int)Marshal.OffsetOf<PvSparsePreview>(nameof(PvSparsePreview.BytesRead)));

        c.Equal("PvRawFrameResult sizeof == 64", 64, Marshal.SizeOf<PvRawFrameResult>());
        c.Equal("PvRawFrameResult.Frame sizeof == 48", 48, Marshal.SizeOf<PvFrame>());
        c.Equal("PvRawFrameResult.Frame offset 0", 0, (int)Marshal.OffsetOf<PvRawFrameResult>(nameof(PvRawFrameResult.Frame)));
        c.Equal("PvRawFrameResult.SourceWidth offset 48", 48, (int)Marshal.OffsetOf<PvRawFrameResult>(nameof(PvRawFrameResult.SourceWidth)));
        c.Equal("PvRawFrameResult.SourceHeight offset 52", 52, (int)Marshal.OffsetOf<PvRawFrameResult>(nameof(PvRawFrameResult.SourceHeight)));
        c.Equal("PvRawFrameResult.ExifOrientation offset 56", 56, (int)Marshal.OffsetOf<PvRawFrameResult>(nameof(PvRawFrameResult.ExifOrientation)));
        c.Equal("PvRawFrameResult.OutputSpec offset 60", 60, (int)Marshal.OffsetOf<PvRawFrameResult>(nameof(PvRawFrameResult.OutputSpec)));
    }

    private static void CheckMissingNativeLibrary(Checks c)
    {
        var previousSparse = RawFallbackServices.SparsePreview;
        var previousFallback = RawFallbackServices.FallbackDecoder;
        try
        {
            bool initialized = true;
            Exception? failure = null;
            try
            {
                initialized = RawFallbackServices.TryInitializeNative("/nonexistent/libpvrawdevelop.dylib");
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            c.True("缺库 TryInitializeNative 不抛异常", failure is null, failure?.ToString() ?? string.Empty);
            c.True("缺库 TryInitializeNative 返回 false", !initialized);
            c.True("缺库后 SparsePreview.IsAvailable 为 false",
                RawFallbackServices.SparsePreview?.IsAvailable == false);
            c.True("缺库后 FallbackDecoder.IsAvailable 为 false",
                RawFallbackServices.FallbackDecoder?.IsAvailable == false);
            c.True("不可用稀疏预览端口返回 null",
                RawFallbackServices.SparsePreview?.TryExtract("/nonexistent/probe.ARW", 512, true) is null);
            c.True("不可用单帧兜底端口返回 null",
                RawFallbackServices.FallbackDecoder?.TryDecode(
                    "/nonexistent/probe.ARW", 2048, PixelEncoding.RgbaF16, DecodePriority.P1_HighValue) is null);
        }
        finally
        {
            RawFallbackServices.Initialize(previousSparse, previousFallback);
        }
    }

    private static async Task CheckThumbnailSparsePreviewAsync(Checks c, string root)
    {
        var directory = Path.Combine(root, "p3-raw-sparse");
        Directory.CreateDirectory(directory);
        var localPath = Path.Combine(directory, "local.ARW");
        await File.WriteAllBytesAsync(localPath, new byte[256]);
        byte[] jpeg = await File.ReadAllBytesAsync(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"));
        var preview = new RawSparsePreviewResult(jpeg, 1200, 800, 4000, 3000, 6, jpeg.Length);
        var sparse = new RecordingSparseProvider(preview);
        var missing = new CountingMissingPreviewDecoder();

        var missingField = typeof(ThumbnailService).GetField(
            "_missingPreviewDecoder", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousMissing = missingField.GetValue(null);
        var previousSparse = RawFallbackServices.SparsePreview;
        var previousFallback = RawFallbackServices.FallbackDecoder;
        try
        {
            missingField.SetValue(null, missing);
            RawFallbackServices.Initialize(sparse, null);
            using var thumb = await ThumbnailService.GetThumbnailAsync(new LocalFileRef(localPath), 240);
            c.True("本地 RAW 经稀疏预览产出缩略图", thumb is not null && thumb.Width > 0 && thumb.Height > 0);
            c.True("缩略图出口为 sRGB8",
                thumb is { Encoding: PixelEncoding.Bgra32, ColorSpace: ImageColorSpace.Srgb });
            c.Equal("本地 RAW 调用稀疏预览一次", 1, sparse.ExtractCalls);
            c.Equal("稀疏预览收到本地路径", localPath, sparse.LastPath);
            c.Equal("稀疏预览目标最小长边 max(2×目标,512)", 512, sparse.LastMinLongEdge);
            c.True("稀疏预览允许返回更小来源", sparse.LastAllowSmaller);
            c.Equal("命中稀疏预览零触发全尺寸 RAW 兜底解码", 0, missing.DecodeCalls);

            IReadOnlyList<ThumbnailSource> sources = await ThumbnailService.GetAvailableSourcesAsync(new LocalFileRef(localPath));
            c.True("诊断来源枚举纳入 RAW 稀疏预览来源",
                sources.Any(source => source.Origin == ThumbnailOrigin.RawSparsePreview && source.ShortSide > 0));
        }
        finally
        {
            missingField.SetValue(null, previousMissing);
            RawFallbackServices.Initialize(previousSparse, previousFallback);
        }

        var remoteSparse = new RecordingSparseProvider(preview);
        var remoteMissing = new CountingMissingPreviewDecoder();
        var remote = new RemoteRawFileRef();
        try
        {
            missingField.SetValue(null, remoteMissing);
            RawFallbackServices.Initialize(remoteSparse, null);
            using var remoteThumb = await ThumbnailService.GetThumbnailAsync(remote, 240);
            c.True("非本地 RAW 缩略图返回 null", remoteThumb is null);
            c.Equal("非本地 RAW 绝不调用稀疏预览", 0, remoteSparse.ExtractCalls);
            c.Equal("非本地 RAW 绝不触发整文件读取物化", 0, remote.OpenReadCalls);
            c.Equal("非本地 RAW 绝不触发全尺寸兜底解码", 0, remoteMissing.DecodeCalls);
        }
        finally
        {
            missingField.SetValue(null, previousMissing);
            RawFallbackServices.Initialize(previousSparse, previousFallback);
        }
    }

    private sealed class RecordingSparseProvider(RawSparsePreviewResult? result) : IRawSparsePreviewProvider
    {
        private int _extractCalls;

        public bool IsAvailable => true;
        public int ExtractCalls => Volatile.Read(ref _extractCalls);
        public string? LastPath { get; private set; }
        public int LastMinLongEdge { get; private set; }
        public bool LastAllowSmaller { get; private set; }

        public RawSparsePreviewResult? TryExtract(
            string localPath,
            int minLongEdge,
            bool allowSmaller,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _extractCalls);
            LastPath = localPath;
            LastMinLongEdge = minLongEdge;
            LastAllowSmaller = allowSmaller;
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    private sealed class CountingMissingPreviewDecoder : IPresentationImageDecoder
    {
        private int _decodeCalls;

        public int DecodeCalls => Volatile.Read(ref _decodeCalls);

        public Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _decodeCalls);
            return Task.FromResult<DecodedImage?>(null);
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(
            IFileRef file, int minShortEdge, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _decodeCalls);
            return Task.FromResult<DecodedImage?>(null);
        }
    }

    private sealed class RemoteRawFileRef : IFileRef
    {
        private int _openReadCalls;

        public int OpenReadCalls => Volatile.Read(ref _openReadCalls);
        public string Name => "remote.ARW";
        public Uri Path => new("remote://camera/remote.ARW");
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public StorageProfile Profile => StorageProfile.RemoteProtocol;
        public string? TryGetLocalPath() => null;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openReadCalls);
            throw new InvalidOperationException("非本地 RAW 缩略图不应触发整文件读取");
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageItemBasicProperties(null, null));

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }
}
