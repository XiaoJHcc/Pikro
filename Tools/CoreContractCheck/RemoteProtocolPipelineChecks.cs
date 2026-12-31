using System.Runtime.CompilerServices;
using System.Text;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Tools;

namespace CoreContractCheck;

/// <summary>
/// M1 远端协议共享层契约：逻辑分组、隔离物化与单次下载复用、零开流尺寸估算、
/// 远端顶替预览的编码/方向/状态机、方案 A 统一星级策略、断线重连与同步子目录/租约。
/// </summary>
internal static class RemoteProtocolPipelineChecks
{
    private static readonly byte[] IccProfile = [0x01, 0x02, 0x03, 0x04];

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("M1 远端协议共享层契约");
        UiDispatcher.Initialize(new InlineDispatcher());
        var workRoot = Path.Combine(root, "remote-protocol-m1");
        Directory.CreateDirectory(workRoot);

        CheckLogicalPhotoGrouping(c);
        await CheckMaterializeProviderAndStagingAsync(c, Path.Combine(workRoot, "materialize")).ConfigureAwait(false);
        await CheckRemoteMaterializeAndZeroStreamAsync(c, Path.Combine(workRoot, "decode-share")).ConfigureAwait(false);
        await CheckRemoteQuickPreviewAsync(c, Path.Combine(workRoot, "quick-preview")).ConfigureAwait(false);
        await CheckSchemeARatingPolicyAsync(c, Path.Combine(workRoot, "rating-scheme-a")).ConfigureAwait(false);
        await CheckRemoteDisconnectAndReconnectAsync(c, Path.Combine(workRoot, "reconnect")).ConfigureAwait(false);
        await CheckRatingSyncSubdirectoriesAndLeasesAsync(c, Path.Combine(workRoot, "sync")).ConfigureAwait(false);
    }

    // ------------------------------------------------------------ 场景 1：逻辑分组

    private static void CheckLogicalPhotoGrouping(Checks c)
    {
        c.Section("M1-1 逻辑分组键与本地回退");
        var rules = new[]
        {
            new PhotoFormatRule("raw", "RAW", [".arw"], true),
            new PhotoFormatRule("jpg", "JPG", [".jpg"], true),
        };

        var raw100 = SimulatedFile("group:100:raw", "DSC00001.ARW", logicalKey: "media/1/100/1");
        var jpg100 = SimulatedFile("group:100:jpg", "DSC00001.JPG", logicalKey: "media/1/100/1");
        var raw101 = SimulatedFile("group:101:raw", "DSC00001.ARW", logicalKey: "media/1/101/1");
        var jpg101 = SimulatedFile("group:101:jpg", "DSC00001.JPG", logicalKey: "media/1/101/1");
        var files = new[]
        {
            new ImageFile(raw100),
            new ImageFile(jpg100),
            new ImageFile(raw101),
            new ImageFile(jpg101),
        };

        var map = PhotoGroupMap.Build(files, mergeSameName: true, rules);
        c.Equal("同卡不同目录同名文件拆为两组", 2, map.Groups.Count);
        var group100 = files[0].Group;
        var group101 = files[2].Group;
        c.True("100MSDCF 组正确成对合并",
            group100 != null && group100.Files.Count == 2
            && group100.Files.Any(file => ReferenceEquals(file, files[0]))
            && group100.Files.Any(file => ReferenceEquals(file, files[1])));
        c.True("101MSDCF 组正确成对合并",
            group101 != null && group101.Files.Count == 2
            && group101.Files.Any(file => ReferenceEquals(file, files[2]))
            && group101.Files.Any(file => ReferenceEquals(file, files[3])));
        c.True("跨目录同名 ARW 不误合并", !ReferenceEquals(group100, group101));

        // 逻辑键为 null 时回退文件名主干：不同目录同名文件按既有规则合并为一组。
        var fallbackRaw = SimulatedFile("group:fallback:raw", "DSC00002.ARW", logicalKey: null);
        var fallbackJpg = SimulatedFile("group:fallback:jpg", "DSC00002.JPG", logicalKey: null);
        var fallbackFiles = new[] { new ImageFile(fallbackRaw), new ImageFile(fallbackJpg) };
        var fallbackMap = PhotoGroupMap.Build(fallbackFiles, mergeSameName: true, rules);
        c.Equal("逻辑键缺失时回退文件名主干合并", 1, fallbackMap.Groups.Count);
        c.Equal("回退分组包含 ARW 与 JPG", 2, fallbackMap.Groups[0].Files.Count);

        // 本地文件未实现 ILogicalPhotoGroupProvider：同名保持原有合并行为。
        var localRaw = new LocalFileRef(Path.Combine(Path.GetTempPath(), "pv-local-group", "DSC00003.ARW"));
        var localJpg = new LocalFileRef(Path.Combine(Path.GetTempPath(), "pv-local-group", "DSC00003.JPG"));
        var localFiles = new[] { new ImageFile(localRaw), new ImageFile(localJpg) };
        var localMap = PhotoGroupMap.Build(localFiles, mergeSameName: true, rules);
        c.Equal("本地同名文件保持原合并行为", 1, localMap.Groups.Count);
        c.Equal("本地合并组包含两个成员", 2, localMap.Groups[0].Files.Count);
    }

    // ------------------------------------------------------------ 场景 2：物化下载契约与暂存

    private static async Task CheckMaterializeProviderAndStagingAsync(Checks c, string root)
    {
        c.Section("M1-2 隔离暂存、原子落位、零下载命中与陈旧暂存清理");
        var cacheDirectory = Path.Combine(root, "cache");
        var content = Encoding.UTF8.GetBytes("provider materialized payload 0123456789");
        var modified = new DateTimeOffset(2025, 4, 1, 2, 3, 4, TimeSpan.Zero);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerFile = new ProviderFileRef(
            "provider-file",
            "photo.jpg",
            content,
            modified,
            started,
            gate);
        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096);

        c.True("下载前零下载查询未命中", cache.TryAcquireCompleted(providerFile) is null);
        c.Equal("未命中不启动下载", 0, providerFile.DownloadCount);

        var pending = cache.MaterializeAsync(providerFile);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("下载在隔离暂存工作区进行",
            providerFile.LastWorkspace != null
            && Path.GetFileName(Path.GetDirectoryName(providerFile.LastWorkspace)) == ".staging"
            && providerFile.LastStagingPath != null
            && Path.GetDirectoryName(providerFile.LastStagingPath) == providerFile.LastWorkspace,
            $"{providerFile.LastStagingPath} / {providerFile.LastWorkspace}");
        c.Equal("下载完成前不产生可命中完整文件", 0, Directory.GetFiles(cacheDirectory, "*.jpg").Length);
        c.Equal("下载完成前零下载查询仍未命中", null, cache.TryAcquireCompleted(providerFile));

        gate.SetResult();
        string finalPath;
        using (var materialized = await pending.ConfigureAwait(false))
        {
            finalPath = materialized.LocalPath;
            c.Bytes("原子落位内容完整", content, await File.ReadAllBytesAsync(finalPath).ConfigureAwait(false));
        }

        c.Equal("专用下载契约只调用一次下载", 1, providerFile.DownloadCount);
        c.Equal("专用下载不打开普通读流", 0, providerFile.OpenReadCount);
        c.True("完成后清理该键暂存目录",
            !Directory.Exists(providerFile.LastWorkspace!),
            string.Join(", ", Directory.GetDirectories(cacheDirectory, "*", SearchOption.AllDirectories)));
        c.True("暂存工作区路径包含下载临时文件",
            Path.GetDirectoryName(providerFile.LastStagingPath) == providerFile.LastWorkspace
            && Path.GetExtension(providerFile.LastStagingPath) == ".jpg");

        using (var hit = cache.TryAcquireCompleted(providerFile))
        {
            c.True("完整落地后零下载命中", hit != null);
            c.Equal("零下载命中返回同一缓存文件", finalPath, hit?.LocalPath);
        }

        c.Equal("零下载命中不增加下载计数", 1, providerFile.DownloadCount);

        var mismatchedRevision = new ProviderFileRef(
            "provider-file",
            "photo.jpg",
            content,
            modified.AddSeconds(5));
        c.True("修订不同不命中旧缓存", cache.TryAcquireCompleted(mismatchedRevision) is null);
        c.Equal("修订不同查询也不触发下载", 0, mismatchedRevision.DownloadCount);

        // 构造期清理过期暂存目录：过期目录删除、新鲜目录保留。
        var staleCache = Path.Combine(root, "stale-cache");
        var staleRoot = Path.Combine(staleCache, ".staging");
        var staleDirectory = Path.Combine(staleRoot, "STALE");
        var freshDirectory = Path.Combine(staleRoot, "FRESH");
        Directory.CreateDirectory(staleDirectory);
        Directory.CreateDirectory(freshDirectory);
        var staleFile = Path.Combine(staleDirectory, "photo.jpg.partial");
        var freshFile = Path.Combine(freshDirectory, "photo.jpg.partial");
        await File.WriteAllBytesAsync(staleFile, new byte[16]).ConfigureAwait(false);
        await File.WriteAllBytesAsync(freshFile, new byte[16]).ConfigureAwait(false);
        var oldTime = DateTime.UtcNow - MaterializedFileCache.StagingStaleAge - TimeSpan.FromMinutes(5);
        File.SetLastWriteTimeUtc(staleFile, oldTime);
        Directory.SetLastWriteTimeUtc(staleDirectory, oldTime);
        using (var cleaned = new MaterializedFileCache(staleCache, capacityBytes: 4096))
        {
            c.True("构造期清理过期暂存半成品", !Directory.Exists(staleDirectory));
            c.True("构造期保留未过期的暂存工作区", Directory.Exists(freshDirectory));
        }

        // 总暂存超额时清理最旧的暂存工作区，保留最新工作区。
        var quotaCache = Path.Combine(root, "quota-cache");
        var quotaRoot = Path.Combine(quotaCache, ".staging");
        var olderDirectory = Path.Combine(quotaRoot, "OLDER");
        var newerDirectory = Path.Combine(quotaRoot, "NEWER");
        Directory.CreateDirectory(olderDirectory);
        Directory.CreateDirectory(newerDirectory);
        var olderFile = Path.Combine(olderDirectory, "payload.bin");
        var newerFile = Path.Combine(newerDirectory, "payload.bin");
        await File.WriteAllBytesAsync(olderFile, new byte[80]).ConfigureAwait(false);
        await File.WriteAllBytesAsync(newerFile, new byte[80]).ConfigureAwait(false);
        var olderTime = DateTime.UtcNow.AddMinutes(-20);
        var newerTime = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(olderFile, olderTime);
        Directory.SetLastWriteTimeUtc(olderDirectory, olderTime);
        File.SetLastWriteTimeUtc(newerFile, newerTime);
        Directory.SetLastWriteTimeUtc(newerDirectory, newerTime);
        using (var quota = new MaterializedFileCache(quotaCache, capacityBytes: 100))
        {
            c.True("总暂存超额时清理最旧工作区", !Directory.Exists(olderDirectory));
            c.True("总暂存超额时保留最新工作区", Directory.Exists(newerDirectory));
        }
    }

    // ------------------------------------------------------------ 场景 3：物化解码/分享/尺寸

    private static async Task CheckRemoteMaterializeAndZeroStreamAsync(Checks c, string root)
    {
        c.Section("M1-3 物理解码/分析/分享单次复用与零开流尺寸");
        Directory.CreateDirectory(root);
        var injection = BitmapInjection.Capture();
        var cacheDirectory = Path.Combine(root, "materialized-cache");
        var materializer = new MaterializedFileCache(cacheDirectory, capacityBytes: 16L * 1024 * 1024);
        var decoder = new TestPresentationDecoder();
        var policy = new MutableEncodingPolicy(PixelEncoding.Rgba8);
        BitmapLoader.ClearCache();
        try
        {
            BitmapLoader.InitializePresentationDecoder(decoder, policy);
            BitmapLoader.InitializeFileMaterializer(materializer);

            var content = await File.ReadAllBytesAsync("Fixtures/jpeg/color-srgb.jpg").ConfigureAwait(false);
            var captureTime = new DateTime(2026, 7, 1, 10, 11, 12, DateTimeKind.Unspecified);
            var metadata = new PrefetchedPhotoMetadata(
                CaptureWallTime: captureTime,
                CameraMake: "Sony",
                CameraModel: "ILCE-7CM2",
                CameraSerial: "SIM-SERIAL-001",
                ProtocolUniqueId: "0123456789abcdef0123456789abcdef",
                PixelSize: new PhotoPixelSize(1200, 800),
                ProtocolRating: new PrefetchedRating(2));
            var remoteFile = new SimulatedProtocolFileRef(
                "decode-share-file",
                "DSC01001.JPG",
                content,
                metadata,
                logicalKey: "media/1/100/101");

            // 零开流尺寸：预取 PixelSize 直接返回，不打开文件流也不触发物化下载。
            var dimensions = await ExifLoader.TryGetDimensionsAsync(remoteFile).ConfigureAwait(false);
            c.Equal("远端文件尺寸消费预取 PixelSize", (1200, 800), dimensions);
            c.Equal("尺寸估算不打开远程流", 0, remoteFile.OpenReadCount);
            c.Equal("尺寸估算不触发物化下载", 0, remoteFile.DownloadCount);
            c.Equal("逻辑显示尺寸消费预取 PixelSize", (1200, 800),
                await BitmapLoader.GetLogicalDisplaySizeAsync(remoteFile).ConfigureAwait(false));
            c.Equal("逻辑显示尺寸不触发物化下载", 0, remoteFile.DownloadCount);

            // 无预取尺寸的远端文件返回 null，绝不为此开流。
            var noSizeFile = new SimulatedProtocolFileRef(
                "decode-share-nosize",
                "DSC01002.JPG",
                content,
                new PrefetchedPhotoMetadata(CaptureWallTime: captureTime));
            c.Equal("无预取尺寸时返回 null 且零开流", null,
                await ExifLoader.TryGetDimensionsAsync(noSizeFile).ConfigureAwait(false));
            c.Equal("无预取尺寸零远程流", 0, noSizeFile.OpenReadCount);

            var received = new List<IFileRef>();
            decoder.DecodeHook = async (file, target, encoding, token) =>
            {
                received.Add(file);
                await Task.Yield();
                if (target.IsFull)
                {
                    return CreateImage(1200, 800, 1200, 800, encoding);
                }

                return CreateImage(400, 267, 1200, 800, encoding);
            };

            var proxy = await BitmapLoader.GetBitmapAsync(
                remoteFile, DecodeSizeHint.ProxyTo(400), DecodePriority.P0_Current, CancellationToken.None)
                .ConfigureAwait(false);
            c.True("远端代理解码成功", proxy is { Width: 400, Height: 267 });
            c.Equal("代理解码前自动物化一次", 1, remoteFile.DownloadCount);
            c.True("代理解码使用本地缓存路径",
                received.Count == 1
                && received[0].TryGetLocalPath() is { } localPath
                && File.Exists(localPath)
                && received[0] is MaterializedFileRef
                && received[0] is not IPrefetchedMetadataProvider
                && received[0] is not IEmbeddedThumbnailProvider);

            var full = await BitmapLoader.GetBitmapAsync(
                remoteFile, DecodePriority.P0_Current, CancellationToken.None).ConfigureAwait(false);
            c.True("远端 Full 解码成功", full is { Width: 1200, Height: 800 });
            c.Equal("Full 解码复用同一物化缓存不二次下载", 1, remoteFile.DownloadCount);
            c.Equal("普通读流保持零打开", 0, remoteFile.OpenReadCount);

            // 分享原文件复用同一物化缓存。
            var shareRoot = Path.Combine(root, "share-cache");
            var sharedPath = await PhotoShareJpegExporter
                .CopyOriginalToCacheAsync(remoteFile, shareRoot, CancellationToken.None)
                .ConfigureAwait(false);
            c.True("分享副本落盘且保留原文件名", File.Exists(sharedPath)
                && Path.GetFileName(sharedPath) == "DSC01001.JPG");
            c.Bytes("分享副本内容与原文件一致", content, await File.ReadAllBytesAsync(sharedPath).ConfigureAwait(false));
            c.Equal("分享复用物化缓存不二次下载", 1, remoteFile.DownloadCount);
            c.Equal("分享不打开远程读流", 0, remoteFile.OpenReadCount);

            // 分析取图同样走同一物化租约。
            using (var analysis = await BitmapLoader
                .AcquireAnalysisImageAsync(remoteFile, CancellationToken.None)
                .ConfigureAwait(false))
            {
                c.Equal("分析取图复用物化缓存", 1, remoteFile.DownloadCount);
                c.True("分析产物已转换", analysis.Image.Width > 0
                    && analysis.Image.Encoding == PixelEncoding.Bgra32);
            }

            // 已物化 EXIF 补全：完整元数据填充且保留 Protocol 来源与协议身份。
            var prefetchedExif = await ExifLoader.LoadExifDataAsync(remoteFile).ConfigureAwait(false);
            using (var completedLease = materializer.TryAcquireCompleted(remoteFile))
            {
                c.True("TryAcquireCompleted 零下载命中已物化文件", completedLease != null);
                var materializedRef = new MaterializedFileRef(remoteFile, completedLease!);
                var enriched = await ExifLoader
                    .EnrichFromMaterializedAsync(remoteFile, materializedRef, prefetchedExif, CancellationToken.None)
                    .ConfigureAwait(false);
                c.True("物化 EXIF 补全成功", enriched != null);
                c.True("补全后 AllMetadata 非空", enriched!.AllMetadata.Count > 0);
                c.True("补全保留 Protocol 评分来源",
                    enriched.RatingSources.Count == 1
                    && enriched.RatingSources[0].Source == XmpRatingSource.Protocol
                    && enriched.RatingSources[0].Value == 2);
                c.Equal("补全不把 Protocol 来源覆盖为 Embedded", XmpRatingSource.Protocol,
                    enriched.EmbeddedRating?.Source);
                c.True("补全保留协议身份",
                    enriched.Identity?.PtpUmid == prefetchedExif?.Identity?.PtpUmid
                    && !string.IsNullOrEmpty(enriched.Identity?.PtpUmid));
            }

            // 真实 RAW 容器从本地文件补全拍摄参数、镜头与 Sony 对焦点。
            var rawOriginal = new SimulatedProtocolFileRef(
                "enrich-raw-original",
                "A7C01489.ARW",
                Array.Empty<byte>(),
                new PrefetchedPhotoMetadata(
                    CaptureWallTime: new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
                    CameraMake: "SONY",
                    CameraModel: "ILCE-7CM2",
                    ProtocolUniqueId: "fedcba9876543210fedcba9876543210",
                    ProtocolRating: new PrefetchedRating(3)),
                logicalKey: "media/1/100/999");
            var rawExisting = await ExifLoader.LoadExifDataAsync(rawOriginal).ConfigureAwait(false);
            var rawEnriched = await ExifLoader.EnrichFromMaterializedAsync(
                rawOriginal,
                new LocalFileRef("Fixtures/raw/A7C01489.ARW"),
                rawExisting,
                CancellationToken.None).ConfigureAwait(false);
            c.True("RAW 物化补全解析出光圈/快门/ISO/镜头",
                rawEnriched?.Aperture != null
                && rawEnriched.ExposureTime != null
                && rawEnriched.Iso != null
                && !string.IsNullOrEmpty(rawEnriched.LensModel),
                $"Aperture={rawEnriched?.Aperture} Exposure={rawEnriched?.ExposureTime} Iso={rawEnriched?.Iso} Lens={rawEnriched?.LensModel}");
            c.True("RAW 物化补全保留 Protocol 来源",
                rawEnriched?.EmbeddedRating?.Source == XmpRatingSource.Protocol
                && rawEnriched.RatingSources.All(source => source.Source == XmpRatingSource.Protocol));

            full?.Release();
            proxy?.Release();
        }
        finally
        {
            BitmapLoader.ClearCache();
            injection.Restore();
            materializer.Dispose();
            injection.RestoreMaterializer();
        }
    }

    // ------------------------------------------------------------ 场景 4：远端 QuickPreview

    private static async Task CheckRemoteQuickPreviewAsync(Checks c, string root)
    {
        c.Section("M1-4 远端 Screennail 顶替预览编码/方向/刷新与撤下");
        Directory.CreateDirectory(root);
        var injection = BitmapInjection.Capture();
        var cacheDirectory = Path.Combine(root, "materialized-cache");
        var materializer = new MaterializedFileCache(cacheDirectory, capacityBytes: 16L * 1024 * 1024);
        var decoder = new TestPresentationDecoder();
        var policy = new MutableEncodingPolicy(PixelEncoding.RgbaF16);
        BitmapLoader.ClearCache();
        try
        {
            BitmapLoader.InitializePresentationDecoder(decoder, policy);
            BitmapLoader.InitializeFileMaterializer(materializer);
            decoder.DecodeHook = async (_, _, _, token) =>
            {
                await decoder.Gate!.Task.WaitAsync(token).ConfigureAwait(false);
                return null;
            };

            var content = await File.ReadAllBytesAsync("Fixtures/jpeg/color-srgb.jpg").ConfigureAwait(false);
            var preview6 = await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-6.jpg").ConfigureAwait(false);
            var preview8 = await File.ReadAllBytesAsync("Fixtures/jpeg/orientation-8.jpg").ConfigureAwait(false);
            var metadata = new PrefetchedPhotoMetadata(
                CaptureWallTime: new DateTime(2026, 8, 1, 8, 0, 0, DateTimeKind.Unspecified),
                CameraMake: "Sony",
                CameraModel: "ILCE-7CM2",
                ProtocolUniqueId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                PixelSize: new PhotoPixelSize(6000, 4000),
                ProtocolRating: new PrefetchedRating(4));
            var remote6 = new SimulatedProtocolFileRef(
                "quick-preview-6",
                "DSC02006.ARW",
                content,
                metadata,
                quickPreview: preview6,
                logicalKey: "media/1/100/206");

            // 1) 适屏浏览（needsFull: false）：远端 Screennail 直接作为 Proxy 入缓存，零原文件下载。
            decoder.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.QuickPreviewCalls = 0;
            using (var session = new PhotoLoadSession())
            {
                session.UpdateViewport(300, 200, needsFull: false);
                session.SetFile(remote6);
                var shown = await WaitUntilAsync(
                    () => session.Image != null && session.IsProxy && !session.IsSubstitute,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("远端适屏直接以 Screennail 作为 Proxy 上屏", shown,
                    $"image={session.Image?.Width}x{session.Image?.Height} proxy={session.IsProxy} substitute={session.IsSubstitute}");
                c.Equal("Screennail 代理零原文件下载", 0, remote6.DownloadCount);
                c.Equal("远端文件不走平台本地 QuickPreviewDecoder", 0, decoder.QuickPreviewCalls);
                var preview = session.Image;
                c.True("远端 Screennail 代理 F16 编码合规",
                    preview != null
                    && preview.Encoding == PixelEncoding.RgbaF16
                    && preview.ColorSpace == ImageColorSpace.LinearSrgb,
                    $"{preview?.Encoding}/{preview?.ColorSpace}");
                c.Equal("远端 Screennail 保留未旋转像素尺寸", (1200, 800),
                    preview == null ? (0, 0) : (preview.Width, preview.Height));
                c.Equal("远端 Screennail 保留流内 EXIF 方向 6", 6, preview?.Orientation);
                c.Equal("远端 Screennail 源尺寸取预取 PixelSize", (6000, 4000),
                    preview == null ? (0, 0) : (preview.SourceWidth, preview.SourceHeight));
                c.True("远端 Screennail 代理写入 Proxy 缓存（不入 Full）",
                    BitmapLoader.IsInCache(remote6.StorageId.Value, ImageSizeClass.Proxy)
                    && !BitmapLoader.IsInCache(remote6.StorageId.Value, ImageSizeClass.Full));

                // 大屏视口增长但仍为适屏（needsFull: false）：不触发原文件下载。
                session.UpdateViewport(2500, 1600, needsFull: false);
                await Task.Delay(80).ConfigureAwait(false);
                c.Equal("大屏适屏不因超出 Screennail 分辨率触发原文件下载", 0, remote6.DownloadCount);

                // 放大超出覆盖率（needsFull: true）：按需触发原文件下载。
                decoder.Gate.TrySetResult();
                session.UpdateViewport(2500, 1600, needsFull: true);
                var upgraded = await WaitUntilAsync(
                    () => remote6.DownloadCount == 1,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("放大触发 needsFull 后按需物化原文件", upgraded);
            }

            // 2) 初始即需要 Full（needsFull: true，例如分析栏开启）：Screennail 作为顶替预览先上屏，
            //    支持修订刷新；真图失败时必须撤下顶替预览并报错。
            BitmapLoader.ClearCache();
            var remote6Full = new SimulatedProtocolFileRef(
                "quick-preview-6-full",
                "DSC02016.ARW",
                content,
                metadata,
                quickPreview: preview6,
                logicalKey: "media/1/100/216");
            decoder.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var session = new PhotoLoadSession())
            {
                session.UpdateViewport(300, 200, needsFull: true);
                session.SetFile(remote6Full);
                var shown = await WaitUntilAsync(
                    () => session.Image != null && session.IsSubstitute, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("needsFull 场景远端 Screennail 顶替预览上屏", shown,
                    $"image={session.Image?.Width}x{session.Image?.Height} substitute={session.IsSubstitute}");
                c.True("顶替预览不入展示缓存",
                    !BitmapLoader.IsInCache(remote6Full.StorageId.Value, ImageSizeClass.Proxy)
                    && !BitmapLoader.IsInCache(remote6Full.StorageId.Value, ImageSizeClass.Full));

                var oldPreview = session.Image;
                var openCountBefore = remote6Full.QuickPreviewOpenCount;
                BitmapLoader.InvalidateStorage(remote6Full.StorageId.Value);
                var reloaded = await WaitUntilAsync(
                    () => remote6Full.QuickPreviewOpenCount > openCountBefore
                        && session.Image != null
                        && session.IsSubstitute,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("修订刷新后仍可从远端 Screennail 顶替", reloaded);
                c.True("刷新后重建顶替预览实例", !ReferenceEquals(oldPreview, session.Image));
                c.Equal("刷新后仍按预取 PixelSize 给出源尺寸", (6000, 4000),
                    session.Image == null ? (0, 0) : (session.Image.SourceWidth, session.Image.SourceHeight));
                c.Equal("刷新后仍保留流内方向", 6, session.Image?.Orientation);
                c.Equal("刷新后仍不误入平台本地顶替", 0, decoder.QuickPreviewCalls);

                decoder.Gate.TrySetResult();
                var failed = await WaitUntilAsync(
                    () => !session.IsSubstitute && session.Image == null && session.Error.Length > 0,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("真图失败撤下顶替预览并报错", failed,
                    $"sub={session.IsSubstitute} img={session.Image != null} err={session.Error}");
            }

            // 3) Rgba8 策略 + 方向 8（needsFull: true 顶替 + 适屏代理）
            policy.Proxy = PixelEncoding.Rgba8;
            decoder.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remote8 = new SimulatedProtocolFileRef(
                "quick-preview-8",
                "DSC02008.ARW",
                content,
                metadata,
                quickPreview: preview8,
                logicalKey: "media/1/100/208");
            using (var session = new PhotoLoadSession())
            {
                session.UpdateViewport(300, 200, needsFull: true);
                session.SetFile(remote8);
                var shown = await WaitUntilAsync(
                    () => session.Image != null && session.IsSubstitute, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                c.True("远端 Screennail 8 方向顶替上屏", shown);
                var preview = session.Image;
                c.True("远端顶替 Rgba8 编码为 DisplayP3",
                    preview != null
                    && preview.Encoding == PixelEncoding.Rgba8
                    && preview.ColorSpace == ImageColorSpace.DisplayP3,
                    $"{preview?.Encoding}/{preview?.ColorSpace}");
                c.Equal("远端顶替方向 8 不双旋转", 8, preview?.Orientation);
                c.Equal("方向 8 保留未旋转像素尺寸", (1200, 800),
                    preview == null ? (0, 0) : (preview.Width, preview.Height));
                c.Equal("方向 8 源尺寸取预取 PixelSize", (6000, 4000),
                    preview == null ? (0, 0) : (preview.SourceWidth, preview.SourceHeight));
                c.True("8 位顶替不入展示缓存",
                    !BitmapLoader.IsInCache(remote8.StorageId.Value, ImageSizeClass.Proxy));
                c.Equal("8 位策略同样不走平台本地顶替", 0, decoder.QuickPreviewCalls);
                decoder.Gate.TrySetResult();
                await WaitUntilAsync(
                    () => !session.IsSubstitute && session.Image == null && session.Error.Length > 0,
                    TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }

            // 4) 真实 HEIF 容器载荷（ftypheix）：0x923E 返回 HEIF 缩略图与屏幕图时走 HeifLoader 解码而非丢弃。
            var heifBytes = await File.ReadAllBytesAsync("Fixtures/heif/color-srgb.heic").ConfigureAwait(false);
            var stubHeif = new StubMemoryHeifDecoder();
            HeifLoader.Initialize(stubHeif);
            var heifRemote = new SimulatedProtocolFileRef(
                "heif-compressed-preview",
                "DSC03001.HIF",
                content,
                metadata,
                listThumb: heifBytes,
                quickPreview: heifBytes,
                logicalKey: "media/1/100/301");

            var thumb = await ThumbnailService
                .GetThumbnailAsync(heifRemote, targetShortSide: 120, ct: CancellationToken.None)
                .ConfigureAwait(false);
            c.True("0x923E 返回真实 HEIF 缩略图时可成功解码", thumb is { Width: > 0, Height: > 0 });
            c.Equal("HEIF 缩略图命中首档不重复拉 Screennail", 0, heifRemote.QuickPreviewOpenCount);
            c.Equal("HEIF 缩略图经 HeifLoader 零落盘内存解码", 1, stubHeif.DecodeCalls);
            thumb?.Dispose();

            policy.Proxy = PixelEncoding.RgbaF16;
            var heifProxy = await BitmapLoader.GetBitmapAsync(
                heifRemote, DecodeSizeHint.ProxyTo(1600), DecodePriority.P0_Current, CancellationToken.None)
                .ConfigureAwait(false);
            c.True("0x923E 返回真实 HEIF Screennail 时直接产出 F16 代理",
                heifProxy is { Encoding: PixelEncoding.RgbaF16, ColorSpace: ImageColorSpace.LinearSrgb });
            c.Equal("HEIF Screennail 代理零原文件下载", 0, heifRemote.DownloadCount);
            heifProxy?.Release();
        }
        finally
        {
            BitmapLoader.ClearCache();
            injection.Restore();
            materializer.Dispose();
            injection.RestoreMaterializer();
        }
    }

    // ------------------------------------------------------------ 场景 5：方案 A 星级数据库

    private static async Task CheckSchemeARatingPolicyAsync(Checks c, string root)
    {
        c.Section("M1-5 方案 A：协议源隐式星级数据库与普通只读卷不变");
        Directory.CreateDirectory(root);
        var rules = new[]
        {
            new PhotoFormatRule("jpg", "JPG", [".jpg"], true),
            new PhotoFormatRule("raw", "RAW", [".arw"], true),
        };

        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = false;
            c.True("全局星级数据库可用性关闭", !main.RatingCoordinator.IsDatabaseRatingAvailable);
            c.True("产品入口未开放", !FeatureExposurePolicy.IsRatingDatabaseExposed);

            var captureTime = new DateTime(2026, 9, 15, 14, 20, 30, DateTimeKind.Unspecified);
            var metadata = new PrefetchedPhotoMetadata(
                CaptureWallTime: captureTime,
                CameraMake: "Sony",
                CameraModel: "ILCE-7CM2",
                CameraSerial: "SIM-SERIAL-050",
                ProtocolUniqueId: "11112222333344445555666677778888",
                PixelSize: new PhotoPixelSize(6000, 4000),
                ProtocolRating: new PrefetchedRating(2));
            var remoteFile = new SimulatedProtocolFileRef(
                "scheme-a-protocol",
                "DSC05001.JPG",
                Array.Empty<byte>(),
                metadata,
                logicalKey: "media/2/100/501");
            var image = new ImageFile(remoteFile);
            await image.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            var group = PhotoGroupMap.Build([image], mergeSameName: false, rules).GroupFor(image)!;

            c.True("协议源识别为协议来源组", group.IsProtocolSourceGroup);
            c.True("全局关闭但协议组生效策略开启", !group.EnableRatingDatabase && group.EffectiveEnableRatingDatabase);
            c.True("协议组未入库时回退 Protocol 2 星", image.Rating == 2);
            c.True("协调器对协议文件返回有效数据库策略", main.RatingCoordinator.IsDatabaseRatingAvailableFor(image));
            c.True("协调器对协议组返回有效数据库策略", main.RatingCoordinator.IsDatabaseRatingAvailableFor(group));

            var outcome = await main.SetRatingWithResultAsync(image, 5).ConfigureAwait(false);
            c.Equal("协议源写星级成功落库", RatingWriteOutcome.Applied, outcome);
            c.Equal("写后展示优先取数据库 5 星", 5, image.Rating);
            c.True("协议源写后优先 Database 且不报冲突", !image.HasRatingConflict);
            c.Equal("数据库来源快照生效", 5, image.DatabaseRating?.Value);
            c.Equal("协议来源保持 2 星不被覆盖", 2, image.RatingSources.Single().Value);

            var identity = image.Identity!;
            var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(identity).ConfigureAwait(false);
            c.True("协议源身份已落库", resolved.HasAsset);
            var stored = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!).ConfigureAwait(false);
            c.Equal("library.db 回读 5 星", 5, stored?.Value);
            c.Equal("协议源写入来源为 PtpRate", RatingOriginKind.PtpRate, stored?.Origin);

            // 重新读取回填：新建 ImageFile 实例仍按有效策略读取库内星级。
            var freshImage = new ImageFile(new SimulatedProtocolFileRef(
                "scheme-a-protocol",
                "DSC05001.JPG",
                Array.Empty<byte>(),
                metadata,
                logicalKey: "media/2/100/501"));
            await freshImage.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            var freshGroup = PhotoGroupMap.Build([freshImage], mergeSameName: false, rules).GroupFor(freshImage)!;
            await main.EnsureDatabaseRatingAsync(freshImage, CancellationToken.None, notify: false).ConfigureAwait(false);
            c.Equal("新实例按有效策略回读库内 5 星", 5, freshImage.DatabaseRating?.Value);
            c.Equal("新实例展示优先数据库 5 星", 5, freshImage.Rating);
            c.True("新实例 Database 与 Protocol 差异不报冲突", !freshImage.HasRatingConflict);

            // 切离列表后以新实例回归仍能查询（查询代际按实例引用失效）。
            var replaced = new ImageFile(new SimulatedProtocolFileRef(
                "scheme-a-protocol",
                "DSC05001.JPG",
                Array.Empty<byte>(),
                metadata,
                logicalKey: "media/2/100/501"));
            await replaced.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            main.RatingCoordinator.OnFileListChanged();
            await main.EnsureDatabaseRatingAsync(replaced, CancellationToken.None, notify: false).ConfigureAwait(false);
            c.Equal("列表替换后新实例不被旧查询记录误跳过", 5, replaced.DatabaseRating?.Value);

            // 普通只读本地卷不是协议源：不因协议策略隐式启用数据库。
            var localDir = Path.Combine(root, "local-readonly");
            Directory.CreateDirectory(localDir);
            var localPath = Path.Combine(localDir, "DSC06001.JPG");
            File.Copy("Fixtures/jpeg/color-srgb.jpg", localPath, overwrite: true);
            var localFile = new ReadOnlyVolumeFileRef(new LocalFileRef(localPath));
            var localImage = new ImageFile(localFile);
            await localImage.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            var localGroup = PhotoGroupMap.Build([localImage], mergeSameName: false, rules).GroupFor(localImage)!;
            c.True("普通只读本地卷不是协议来源组", !localGroup.IsProtocolSourceGroup);
            c.True("普通只读本地卷不隐式启用数据库", !localGroup.EffectiveEnableRatingDatabase);
            c.True("普通只读本地卷协调器仍走全局策略", !main.RatingCoordinator.IsDatabaseRatingAvailableFor(localImage));
            c.True("普通只读本地卷协调器组策略仍走全局", !main.RatingCoordinator.IsDatabaseRatingAvailableFor(localGroup));
            localImage.ApplyDatabaseRating(
                new XmpRatingSnapshot(XmpRatingState.Rated, 5, XmpRatingSource.Database), notify: false);
            c.True("普通只读本地卷关闭时不暴露数据库快照",
                localGroup.DatabaseRatingSnapshot is null
                && localGroup.DisplayRatingSnapshot.Source != XmpRatingSource.Database);
        }

        // 目录切换：协议目录回填后切回本地目录零残留。
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = false;
            var remoteCapture = new DateTime(2026, 9, 16, 9, 30, 0, DateTimeKind.Unspecified);
            var remoteMetadata = new PrefetchedPhotoMetadata(
                CaptureWallTime: remoteCapture,
                CameraMake: "Sony",
                CameraModel: "ILCE-7CM2",
                CameraSerial: "SIM-SERIAL-051",
                ProtocolUniqueId: "99998888777766665555444433332222",
                PixelSize: new PhotoPixelSize(6000, 4000),
                ProtocolRating: new PrefetchedRating(1));
            var remoteFile = new SimulatedProtocolFileRef(
                "scheme-a-folder",
                "DSC05101.JPG",
                Array.Empty<byte>(),
                remoteMetadata,
                logicalKey: "media/2/100/511");
            var identity = new PhotoIdentityProbe(
                ptpUmid: remoteMetadata.ProtocolUniqueId,
                captureWallTime: remoteMetadata.CaptureWallTime,
                originalStem: "DSC05101",
                cameraMake: remoteMetadata.CameraMake,
                cameraModel: remoteMetadata.CameraModel,
                cameraSerial: remoteMetadata.CameraSerial);
            var asset = await PhotoLibraryDatabase.ResolveAssetAsync(identity).ConfigureAwait(false);
            await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 4, RatingOriginKind.PtpRate).ConfigureAwait(false);

            var remoteFolder = new SimulatedRemoteFolderRef(
                "scheme-a-remote-folder",
                "DCIM",
                generation => new IStorageItemRef[] { remoteFile },
                profile: StorageProfile.RemoteProtocol);
            await main.FolderVM.OpenFolderAsync(remoteFolder).ConfigureAwait(false);
            var loadedRemote = await WaitUntilAsync(
                () => main.FolderVM.AllFiles.Count == 1
                    && main.FolderVM.AllFiles[0].DatabaseRating?.Value == 4,
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            c.True("协议目录自动回填库内星级", loadedRemote,
                main.FolderVM.AllFiles.Count == 0 ? "无文件" : $"db={main.FolderVM.AllFiles[0].DatabaseRating?.Value}");
            var protocolImage = main.FolderVM.AllFiles[0];
            await protocolImage.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            var protocolGroup = PhotoGroupMap.Build([protocolImage], false, rules).GroupFor(protocolImage)!;
            c.Equal("协议目录展示优先库内 4 星", 4, protocolImage.Rating);
            c.True("协议目录 Database 与 Protocol 差异不报冲突", !protocolImage.HasRatingConflict);
            c.True("协议目录组按有效策略优先数据库",
                protocolGroup.DatabaseRatingSnapshot?.Value == 4
                && protocolGroup.DisplayRatingSnapshot.Source == XmpRatingSource.Database);

            var localDir = Path.Combine(root, "folder-switch-local");
            Directory.CreateDirectory(localDir);
            File.Copy("Fixtures/jpeg/color-srgb.jpg", Path.Combine(localDir, "DSC06002.JPG"), overwrite: true);
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(localDir)).ConfigureAwait(false);
            var localImage = main.FolderVM.AllFiles.Single();
            await localImage.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
            await main.EnsureDatabaseRatingAsync(localImage, CancellationToken.None, notify: false).ConfigureAwait(false);
            var localGroup = PhotoGroupMap.Build([localImage], false, rules).GroupFor(localImage)!;
            c.True("切回本地目录后不隐式启用数据库",
                !localGroup.EffectiveEnableRatingDatabase
                && localGroup.DatabaseRatingSnapshot is null
                && localImage.DatabaseRating is null);
            c.True("切回本地目录展示不取数据库来源",
                localGroup.DisplayRatingSnapshot.Source != XmpRatingSource.Database);

            var queriedField = typeof(PhotoRatingCoordinator).GetField(
                "_databaseRatingQueried", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var inFlightField = typeof(PhotoRatingCoordinator).GetField(
                "_databaseRatingInFlight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var queried = ((System.Collections.IEnumerable)queriedField
                .GetValue(main.RatingCoordinator)!).Cast<object>().Count();
            var inFlight = ((System.Collections.IEnumerable)inFlightField
                .GetValue(main.RatingCoordinator)!).Cast<object>().Count();
            c.Equal("切回本地目录后查询记录零残留", 0, queried);
            c.Equal("切回本地目录后在途补齐全零残留", 0, inFlight);
        }
    }

    // ------------------------------------------------------------ 场景 6：断线重连

    private static async Task CheckRemoteDisconnectAndReconnectAsync(Checks c, string root)
    {
        c.Section("M1-6 远端断线进入 STATE-05 与重连重建令牌");
        Directory.CreateDirectory(root);
        var metadata = new PrefetchedPhotoMetadata(
            CaptureWallTime: new DateTime(2026, 10, 1, 7, 0, 0, DateTimeKind.Unspecified),
            CameraMake: "Sony",
            CameraModel: "ILCE-7CM2",
            ProtocolUniqueId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            PixelSize: new PhotoPixelSize(6000, 4000),
            ProtocolRating: new PrefetchedRating(3));

        var folder = new SimulatedRemoteFolderRef(
            "reconnect-folder",
            "DCIM",
            generation => new IStorageItemRef[]
            {
                new SimulatedProtocolFileRef(
                    "reconnect-file",
                    "DSC07001.ARW",
                    Array.Empty<byte>(),
                    metadata,
                    logicalKey: "media/3/100/701",
                    modified: new DateTimeOffset(2026, 10, 1, 7, 0, 0, TimeSpan.Zero).AddMinutes(generation)),
            },
            profile: StorageProfile.RemoteProtocol);

        // 监控器直接订阅并断线收口；Dispose 后取消订阅。
        int monitorCallbacks = 0;
        using (var monitor = new FolderAvailabilityMonitor(folder, () => monitorCallbacks++))
        {
            c.True("初始状态为已连接", folder.IsRemoteConnected && !folder.DisconnectedRaised);
            folder.RaiseDisconnected();
            c.Equal("远端断线事件触发监控器收口", 1, monitorCallbacks);
            c.True("监控器断线后取消共享访问令牌", monitor.AccessToken.IsCancellationRequested);
        }

        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = false;
            var failures = new List<string>();
            main.OpenFailed += failures.Add;
            await main.FolderVM.OpenFolderAsync(folder).ConfigureAwait(false);
            c.True("远端目录已打开且识别为远端会话", main.FolderVM.IsCurrentFolderRemote);
            c.Equal("远端目录载入一个文件", 1, main.FolderVM.AllFiles.Count);
            var oldToken = main.FolderVM.FolderAccessToken;
            var oldFile = main.FolderVM.AllFiles[0];
            c.True("打开时访问令牌有效", oldToken.CanBeCanceled && !oldToken.IsCancellationRequested);

            folder.RaiseDisconnected();
            var unavailable = await WaitUntilAsync(
                () => main.FolderVM.IsFolderUnavailable, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            c.True("远端断线触发目录进入 STATE-05", unavailable);
            c.True("STATE-05 取消共享访问令牌", main.FolderVM.FolderAccessToken.IsCancellationRequested);

            // 重连失败：上报失败提示，不弹本地目录选择器，保持不可用态。
            folder.ReconnectSucceeds = false;
            await main.FolderVM.ReopenFolderAsync().ConfigureAwait(false);
            c.Equal("重连失败调用 TryReconnectAsync", 1, folder.TryReconnectCalls);
            c.True("重连失败保持 STATE-05", main.FolderVM.IsFolderUnavailable);
            c.True("重连失败给出可读原因与重连建议",
                failures.Any(message => message.Contains(Strings.Reason.Disconnected, StringComparison.Ordinal)
                    && message.Contains(Strings.Advice.Reconnect, StringComparison.Ordinal)),
                string.Join(" | ", failures));

            folder.ReconnectSucceeds = true;
            await main.FolderVM.ReopenFolderAsync().ConfigureAwait(false);
            var recovered = await WaitUntilAsync(
                () => !main.FolderVM.IsFolderUnavailable
                    && main.FolderVM.AllFiles.Count == 1
                    && !ReferenceEquals(main.FolderVM.AllFiles[0], oldFile),
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            c.True("重连成功后走完整目录恢复流程", recovered,
                $"unavailable={main.FolderVM.IsFolderUnavailable} count={main.FolderVM.AllFiles.Count}");
            c.Equal("重连恢复再次调用 TryReconnectAsync", 2, folder.TryReconnectCalls);
            var newToken = main.FolderVM.FolderAccessToken;
            c.True("重连后生成新的有效访问令牌",
                newToken.CanBeCanceled && !newToken.IsCancellationRequested && newToken != oldToken);
            var newFile = main.FolderVM.AllFiles[0];
            c.True("重连后重建新文件引用", !ReferenceEquals(newFile, oldFile));
            c.True("重连后文件绑定新访问令牌", newFile.FolderAccessToken == newToken);
            c.Equal("重连后未误触发本地目录选择器提示", 0,
                failures.Count(message => message.Contains(Strings.Action.OpenFile, StringComparison.Ordinal)));
        }
    }

    // ------------------------------------------------------------ 场景 7：同步子目录与租约

    private static async Task CheckRatingSyncSubdirectoriesAndLeasesAsync(Checks c, string root)
    {
        c.Section("M1-7 星级同步子目录扫描与目录租约成对释放");
        Directory.CreateDirectory(root);
        var dcim = Path.Combine(root, "DCIM");
        var dir100 = Path.Combine(dcim, "100MSDCF");
        var dir101 = Path.Combine(dcim, "101MSDCF");
        Directory.CreateDirectory(dir100);
        Directory.CreateDirectory(dir101);

        // 两个子目录使用相同主文件名，但身份不同、各自已有独立 sidecar。
        var photo100 = Path.Combine(dir100, "DSC00001.ARW");
        var photo101 = Path.Combine(dir101, "DSC00001.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", photo100, overwrite: true);
        File.Copy("Fixtures/raw/A7C01495.ARW", photo101, overwrite: true);
        var sidecar100 = Path.Combine(dir100, "DSC00001.xmp");
        var sidecar101 = Path.Combine(dir101, "DSC00001.xmp");
        await File.WriteAllBytesAsync(sidecar100, MinimalXmpSidecarBuilder.BuildBytes(5)).ConfigureAwait(false);
        await File.WriteAllBytesAsync(sidecar101, MinimalXmpSidecarBuilder.BuildBytes(1)).ConfigureAwait(false);

        var probe100 = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(photo100)).ConfigureAwait(false);
        var probe101 = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(photo101)).ConfigureAwait(false);
        var asset100 = await PhotoLibraryDatabase.ResolveAssetAsync(probe100!.Value.Identity).ConfigureAwait(false);
        var asset101 = await PhotoLibraryDatabase.ResolveAssetAsync(probe101!.Value.Identity).ConfigureAwait(false);
        await PhotoLibraryDatabase.SetRatingAsync(asset100.AssetId!, 4, RatingOriginKind.Manual).ConfigureAwait(false);
        await PhotoLibraryDatabase.SetRatingAsync(asset101.AssetId!, 2, RatingOriginKind.Manual).ConfigureAwait(false);

        var rootFolder = new LocalFolderRef(dcim);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([rootFolder]).ConfigureAwait(false);
        c.Equal("扫描 DCIM 一级子目录得到两行照片", 2, workspace.Rows.Count);
        var sidecarColumn = workspace.AllColumns.Single(column =>
            column.ScopeId == rootFolder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.SidecarXmp);
        var row100 = workspace.Rows.Single(row =>
            row.Cells.TryGetValue(sidecarColumn.Id, out var cell)
            && cell.File?.TryGetLocalPath() == sidecar100);
        var row101 = workspace.Rows.Single(row =>
            row.Cells.TryGetValue(sidecarColumn.Id, out var cell)
            && cell.File?.TryGetLocalPath() == sidecar101);
        c.Equal("100MSDCF 行配对同目录 sidecar 5 星",
            5, row100.Cells[sidecarColumn.Id].Snapshot.Value);
        c.Equal("101MSDCF 行配对同目录 sidecar 1 星",
            1, row101.Cells[sidecarColumn.Id].Snapshot.Value);
        c.Equal("100MSDCF 单元格保留直接父目录", "100MSDCF",
            row100.Cells[sidecarColumn.Id].Folder?.Name);
        c.Equal("101MSDCF 单元格保留直接父目录", "101MSDCF",
            row101.Cells[sidecarColumn.Id].Folder?.Name);
        var formatColumn = workspace.AllColumns.Single(column =>
            column.ScopeId == rootFolder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.EmbeddedFormat
            && column.FormatTag == "ARW");
        c.True("格式单元格记录子目录直接父目录",
            row100.Cells[formatColumn.Id].Folder?.Name == "100MSDCF"
            && row101.Cells[formatColumn.Id].Folder?.Name == "101MSDCF");

        var standard = workspace.AllColumns.Single(column => column.Id == RatingSyncScope.DatabaseColumnId);
        var plan = RatingSyncPlanner.BuildPlan(workspace, new RatingSyncPlanOptions(
            standard.Id,
            new HashSet<string>(StringComparer.Ordinal) { sidecarColumn.Id },
            RatingSyncConflictPolicy.OverwriteTarget,
            AllowCreateSidecar: true));
        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true).ConfigureAwait(false);
        c.Equal("子目录 sidecar 覆盖同步成功", 2, result.SucceededCount);
        c.Equal("100MSDCF sidecar 写入库内 4 星",
            4, (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecar100)).ConfigureAwait(false))
                .Snapshot.Value);
        c.Equal("101MSDCF sidecar 写入库内 2 星",
            2, (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecar101)).ConfigureAwait(false))
                .Snapshot.Value);
        c.True("同步不跨目录在 DCIM 根新建 sidecar",
            !File.Exists(Path.Combine(dcim, "DSC00001.xmp")));

        // 缺失 sidecar 在子目录内原子新建，不落到根目录。
        File.Delete(sidecar101);
        await PhotoLibraryDatabase.SetRatingAsync(asset101.AssetId!, 3, RatingOriginKind.Manual).ConfigureAwait(false);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([rootFolder]).ConfigureAwait(false);
        sidecarColumn = workspace.AllColumns.Single(column =>
            column.ScopeId == rootFolder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.SidecarXmp);
        standard = workspace.AllColumns.Single(column => column.Id == RatingSyncScope.DatabaseColumnId);
        plan = RatingSyncPlanner.BuildPlan(workspace, new RatingSyncPlanOptions(
            standard.Id,
            new HashSet<string>(StringComparer.Ordinal) { sidecarColumn.Id },
            RatingSyncConflictPolicy.OverwriteTarget,
            AllowCreateSidecar: true));
        result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true).ConfigureAwait(false);
        c.Equal("子目录缺失 sidecar 原子新建成功", 1, result.SucceededCount);
        c.True("缺失 sidecar 落在 101MSDCF 子目录", File.Exists(sidecar101));
        c.True("缺失 sidecar 不落到 DCIM 根目录", !File.Exists(Path.Combine(dcim, "DSC00001.xmp")));
        c.Equal("新建 sidecar 内容为库内 3 星",
            3, (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecar101)).ConfigureAwait(false))
                .Snapshot.Value);

        // RatingSyncViewModel 按目录成对获取与释放 IStorageAccessSession 租约。
        var leaseHost = new RecordingToolsHost();
        var folderA = new LocalFolderRef(dir100);
        var folderB = new LocalFolderRef(dir101);
        using (var viewModel = new RatingSyncViewModel(leaseHost))
        {
            await viewModel.AddFolderAsync(folderA).ConfigureAwait(false);
            await viewModel.AddFolderAsync(folderB).ConfigureAwait(false);
            c.Equal("每个已添加目录各取得一份租约", 2, leaseHost.Acquired.Count);
            c.True("添加后未释放任何租约",
                leaseHost.Acquired.All(lease => !lease.Disposed));
            c.True("租约与目录作用域一一对应",
                leaseHost.Acquired.First(lease => lease.Item.StorageId == folderA.StorageId).Disposed == false
                && leaseHost.Acquired.First(lease => lease.Item.StorageId == folderB.StorageId).Disposed == false);

            await viewModel.RemoveFolderAsync(folderA.StorageId.Value).ConfigureAwait(false);
            var leaseA = leaseHost.Acquired.First(lease => lease.Item.StorageId == folderA.StorageId);
            var leaseB = leaseHost.Acquired.First(lease => lease.Item.StorageId == folderB.StorageId);
            c.True("移除目录后释放对应租约", leaseA.Disposed);
            c.True("移除目录不影响其他目录租约", !leaseB.Disposed);
            c.Equal("租约释放次数与获取配对", 1, leaseHost.DisposedCount);
        }

        c.True("视图模型释放时归还剩余目录租约", leaseHost.DisposedCount == 2);
        c.True("全部目录租约均已释放", leaseHost.Acquired.All(lease => lease.Disposed));

        // 首次进入页带入当前目录也成对持有/释放租约。
        var initHost = new RecordingToolsHost { CurrentFolder = new LocalFolderRef(dir100) };
        using (var initialized = new RatingSyncViewModel(initHost))
        {
            await initialized.EnsureInitializedAsync().ConfigureAwait(false);
            c.Equal("默认带入当前目录取得租约", 1, initHost.Acquired.Count);
            c.True("初始化后租约保持持有", !initHost.Acquired[0].Disposed);
        }
        c.True("初始化视图模型释放后归还租约",
            initHost.Acquired.Count == 1 && initHost.Acquired[0].Disposed);

        // ToolsViewModel 挂载并暴露 RatingSync。
        var toolsHost = new RecordingToolsHost();
        using (var tools = new ToolsViewModel(toolsHost))
        {
            c.True("ToolsViewModel 暴露 RatingSync 实例", tools.RatingSync != null);
            tools.OpenRatingSync();
            c.True("OpenRatingSync 切换到星级同步页", ReferenceEquals(tools.CurrentTool, tools.RatingSync));
        }
    }

    // ------------------------------------------------------------ 公共辅助与替身

    private static SimulatedProtocolFileRef SimulatedFile(
        string storageKey,
        string name,
        string? logicalKey)
        => new(storageKey, name, Array.Empty<byte>(), metadata: null, logicalKey: logicalKey);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(15).ConfigureAwait(false);
        }

        return true;
    }

    private static DecodedImage CreateImage(
        int width,
        int height,
        int sourceWidth,
        int sourceHeight,
        PixelEncoding encoding)
    {
        int bytesPerPixel = DecodedImage.BytesPerPixel(encoding);
        int stride = checked(width * bytesPerPixel);
        var pixels = ImageBufferPool.Rent(checked(stride * height));
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7 + 13);
        var colorSpace = encoding switch
        {
            PixelEncoding.RgbaF16 => ImageColorSpace.LinearSrgb,
            PixelEncoding.Bgra32 => ImageColorSpace.Srgb,
            _ => ImageColorSpace.DisplayP3,
        };
        return ImageBufferPool.CreateImage(pixels, width, height, stride, encoding, colorSpace,
            sourceWidth, sourceHeight, orientation: 1,
            iccProfile: colorSpace == ImageColorSpace.DisplayP3 ? IccProfile : null);
    }

    /// <summary>BitmapLoader / ThumbnailService 注入快照：用例完成后恢复原始字段，不给装配门禁留下残留。</summary>
    private sealed class BitmapInjection
    {
        private static readonly System.Reflection.FieldInfo PresentationDecoderField =
            typeof(BitmapLoader).GetField("_presentationDecoder",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo EncodingPolicyField =
            typeof(BitmapLoader).GetField("_encodingPolicy",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo FileMaterializerField =
            typeof(BitmapLoader).GetField("_fileMaterializer",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo MissingPreviewDecoderField =
            typeof(ThumbnailService).GetField("_missingPreviewDecoder",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo HeifDecoderField =
            typeof(HeifLoader).GetField("_decoder",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        private readonly object? _presentationDecoder = PresentationDecoderField.GetValue(null);
        private readonly object? _encodingPolicy = EncodingPolicyField.GetValue(null);
        private readonly object? _fileMaterializer = FileMaterializerField.GetValue(null);
        private readonly object? _missingPreviewDecoder = MissingPreviewDecoderField.GetValue(null);
        private readonly object? _heifDecoder = HeifDecoderField.GetValue(null);

        public static BitmapInjection Capture() => new();

        public void Restore()
        {
            PresentationDecoderField.SetValue(null, _presentationDecoder);
            EncodingPolicyField.SetValue(null, _encodingPolicy);
            MissingPreviewDecoderField.SetValue(null, _missingPreviewDecoder);
            HeifDecoderField.SetValue(null, _heifDecoder);
        }

        public void RestoreMaterializer() => FileMaterializerField.SetValue(null, _fileMaterializer);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public System.Reactive.Concurrency.IScheduler MainThreadScheduler =>
            System.Reactive.Concurrency.ImmediateScheduler.Instance;

        public bool CheckAccess() => true;

        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
    }

    private sealed class MutableEncodingPolicy(PixelEncoding proxy) : IPresentationEncodingPolicy
    {
        public PixelEncoding Proxy { get; set; } = proxy;

        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure)
            => Proxy;
    }

    private sealed class StubMemoryHeifDecoder : IHeifDecoder
    {
        private int _decodeCalls;

        public bool IsSupported => true;

        public bool OutputPreRotated => true;

        public int DecodeCalls => Volatile.Read(ref _decodeCalls);

        public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        {
            Interlocked.Increment(ref _decodeCalls);
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms).ConfigureAwait(false);
            var bytes = ms.ToArray();
            if (bytes.Length < 12 || bytes[4] != (byte)'f' || bytes[5] != (byte)'t'
                || bytes[6] != (byte)'y' || bytes[7] != (byte)'p')
            {
                return null;
            }

            int width = maxSize is { } limit ? Math.Min(320, limit) : 1616;
            int height = Math.Max(1, width * 2 / 3);
            int stride = width * 4;
            var pixels = new byte[stride * height];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
        }
    }

    private sealed class TestPresentationDecoder : IPresentationImageDecoder, IQuickPreviewDecoder
    {
        public Func<IFileRef, ProxyDecodeTarget, PixelEncoding, CancellationToken, Task<DecodedImage?>>? DecodeHook { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public int QuickPreviewCalls { get; set; }

        public Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            return DecodeHook is { } hook
                ? hook(file, target, encoding, cancellationToken)
                : Task.FromResult<DecodedImage?>(null);
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(
            IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(null);

        public bool HasQuickPreview(IFileRef file) => true;

        public Task<DecodedImage?> DecodeQuickPreviewAsync(IFileRef file, CancellationToken cancellationToken)
        {
            QuickPreviewCalls++;
            return Task.FromResult<DecodedImage?>(null);
        }
    }

    /// <summary>模拟远端协议文件：预取元数据、逻辑分组键、内嵌缩略图与专用物化下载契约。</summary>
    private sealed class SimulatedProtocolFileRef
        : IFileRef, IPrefetchedMetadataProvider, IEmbeddedThumbnailProvider, IMaterializeDownloadProvider,
            ILogicalPhotoGroupProvider
    {
        private readonly byte[] _content;
        private readonly PrefetchedPhotoMetadata? _metadata;
        private readonly byte[]? _listThumb;
        private readonly byte[]? _quickPreview;
        private readonly DateTimeOffset _modified;
        private int _openReadCount;
        private int _downloadCount;
        private int _quickPreviewOpenCount;

        public SimulatedProtocolFileRef(
            string storageKey,
            string name,
            byte[] content,
            PrefetchedPhotoMetadata? metadata = null,
            string? logicalKey = null,
            byte[]? quickPreview = null,
            StorageProfile? profile = null,
            StorageCapabilities? capabilities = null,
            DateTimeOffset? modified = null,
            byte[]? listThumb = null)
        {
            StorageId = StorageItemId.FromProvider("sim-ptp", storageKey);
            Name = name;
            _content = content;
            _metadata = metadata;
            LogicalKey = logicalKey;
            _listThumb = listThumb;
            _quickPreview = quickPreview;
            Profile = profile ?? StorageProfile.RemoteProtocol;
            Capabilities = capabilities ?? new StorageCapabilities
            {
                RandomAccessWrite = StorageCapability.Unsupported,
                AtomicReplace = StorageCapability.Unsupported,
                CreateChild = StorageCapability.Unsupported,
                Delete = StorageCapability.Unsupported,
            };
            _modified = modified ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }

        public string Name { get; }

        public Uri Path => new("sim-ptp://item/" + Uri.EscapeDataString(StorageId.Value));

        public StorageItemId StorageId { get; }

        public StorageCapabilities Capabilities { get; }

        public StorageProfile Profile { get; }

        public string? LogicalKey { get; }

        public int OpenReadCount => Volatile.Read(ref _openReadCount);

        public int DownloadCount => Volatile.Read(ref _downloadCount);

        public int QuickPreviewOpenCount => Volatile.Read(ref _quickPreviewOpenCount);

        public string? TryGetLocalPath() => null;

        public PrefetchedPhotoMetadata? TryGetPrefetchedMetadata() => _metadata;

        public string? TryGetLogicalPhotoGroupKey()
            => string.IsNullOrEmpty(LogicalKey) ? null : LogicalKey;

        public Task<Stream?> OpenThumbnailStreamAsync(
            EmbeddedThumbnailTier tier,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tier == EmbeddedThumbnailTier.ListThumb)
            {
                return Task.FromResult<Stream?>(_listThumb == null
                    ? null
                    : new MemoryStream(_listThumb, 0, _listThumb.Length, writable: false, publiclyVisible: true));
            }

            Interlocked.Increment(ref _quickPreviewOpenCount);
            return Task.FromResult<Stream?>(_quickPreview == null
                ? null
                : new MemoryStream(_quickPreview, 0, _quickPreview.Length, writable: false, publiclyVisible: true));
        }

        public async Task DownloadToFileAsync(
            string stagingFilePath,
            string resumeWorkspaceDirectory,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadCount);
            cancellationToken.ThrowIfCancellationRequested();
            await File.WriteAllBytesAsync(stagingFilePath, _content, cancellationToken).ConfigureAwait(false);
        }

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
            => new((ulong)_content.Length, _modified, new StorageRevision(_content.Length, _modified));

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new StorageItemBasicProperties(
                (ulong)_content.Length, _modified, new StorageRevision(_content.Length, _modified)));
        }

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openReadCount);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new MemoryStream(_content, writable: false));
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }

    /// <summary>模拟普通只读本地卷（如只读 SD 卡）：能力只读但非协议源。</summary>
    private sealed class ReadOnlyVolumeFileRef(LocalFileRef inner) : IFileRef
    {
        public string Name => inner.Name;

        public Uri Path => inner.Path;

        public StorageItemId StorageId => inner.StorageId;

        public StorageCapabilities Capabilities => new()
        {
            RandomAccessWrite = StorageCapability.Unsupported,
            AtomicReplace = StorageCapability.Unsupported,
            CreateChild = StorageCapability.Unsupported,
            Delete = StorageCapability.Unsupported,
        };

        public StorageProfile Profile => StorageProfile.RemovableUsb;

        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
            => inner.TryGetEnumeratedBasicProperties();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
            => inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);
    }

    private sealed class ProviderFileRef
        : IFileRef, IMaterializeDownloadProvider
    {
        private readonly byte[] _content;
        private readonly DateTimeOffset _modified;
        private readonly TaskCompletionSource? _started;
        private readonly TaskCompletionSource? _gate;
        private int _downloadCount;
        private int _openReadCount;

        public ProviderFileRef(
            string storageKey,
            string name,
            byte[] content,
            DateTimeOffset modified,
            TaskCompletionSource? started = null,
            TaskCompletionSource? gate = null)
        {
            StorageId = StorageItemId.FromProvider("provider-test", storageKey);
            Name = name;
            _content = content;
            _modified = modified;
            _started = started;
            _gate = gate;
        }

        public string Name { get; }

        public Uri Path => new("provider-test://item/" + Uri.EscapeDataString(StorageId.Value));

        public StorageItemId StorageId { get; }

        public StorageCapabilities Capabilities => default;

        public StorageProfile Profile => StorageProfile.RemoteProtocol;

        public string? LastWorkspace { get; private set; }

        public string? LastStagingPath { get; private set; }

        public int DownloadCount => Volatile.Read(ref _downloadCount);

        public int OpenReadCount => Volatile.Read(ref _openReadCount);

        public string? TryGetLocalPath() => null;

        public async Task DownloadToFileAsync(
            string stagingFilePath,
            string resumeWorkspaceDirectory,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadCount);
            LastWorkspace = resumeWorkspaceDirectory;
            LastStagingPath = stagingFilePath;
            _started?.TrySetResult();
            if (_gate != null) await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(stagingFilePath, _content, cancellationToken).ConfigureAwait(false);
        }

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
            => new((ulong)_content.Length, _modified, new StorageRevision(_content.Length, _modified));

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageItemBasicProperties(
                (ulong)_content.Length, _modified, new StorageRevision(_content.Length, _modified)));

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openReadCount);
            return Task.FromResult<Stream>(new MemoryStream(_content, writable: false));
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }

    private sealed class SimulatedRemoteFolderRef : IFolderRef, IRemoteFolderSession
    {
        private readonly Func<int, IReadOnlyList<IStorageItemRef>> _itemsFactory;
        private int _generation;
        private int _tryReconnectCalls;

        public SimulatedRemoteFolderRef(
            string storageKey,
            string name,
            Func<int, IReadOnlyList<IStorageItemRef>> itemsFactory,
            StorageProfile profile)
        {
            StorageId = StorageItemId.FromProvider("sim-ptp-folder", storageKey);
            Name = name;
            _itemsFactory = itemsFactory;
            Profile = profile;
        }

        public string Name { get; }

        public Uri Path => new("sim-ptp-folder://item/" + Uri.EscapeDataString(StorageId.Value));

        public StorageItemId StorageId { get; }

        public StorageCapabilities Capabilities => new()
        {
            RandomAccessWrite = StorageCapability.Unsupported,
            AtomicReplace = StorageCapability.Unsupported,
            CreateChild = StorageCapability.Unsupported,
            Delete = StorageCapability.Unsupported,
        };

        public StorageProfile Profile { get; }

        public bool IsRemoteConnected { get; private set; } = true;

        public bool DisconnectedRaised { get; private set; }

        public bool ReconnectSucceeds { get; set; } = true;

        public int TryReconnectCalls => Volatile.Read(ref _tryReconnectCalls);

        public event Action? Disconnected;

        public string? TryGetLocalPath() => null;

        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default)
        {
            var items = _itemsFactory(Volatile.Read(ref _generation));
            return EnumerateAsync(items, cancellationToken);
        }

        private static async IAsyncEnumerable<IStorageItemRef> EnumerateAsync(
            IReadOnlyList<IStorageItemRef> items,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return item;
            }
        }

        public Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _tryReconnectCalls);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReconnectSucceeds) return Task.FromResult(false);
            IsRemoteConnected = true;
            Interlocked.Increment(ref _generation);
            return Task.FromResult(true);
        }

        public void RaiseDisconnected()
        {
            IsRemoteConnected = false;
            DisconnectedRaised = true;
            Disconnected?.Invoke();
        }
    }

    private sealed class RecordingToolsHost : IToolsHost
    {
        public List<RecordingLease> Acquired { get; } = [];

        public int DisposedCount => Acquired.Count(lease => lease.Disposed);

        public IObservable<ImageFile?> CurrentFileChanged => System.Reactive.Linq.Observable.Return<ImageFile?>(null);

        public ImageFile? CurrentFile => null;

        public IFolderRef? CurrentFolder { get; set; }

        public bool SafeSetRating => false;

        public Task RefreshAfterRatingSyncAsync(RatingSyncExecutionResult result) => Task.CompletedTask;

        public IStorageAccessSession? AcquireStorageAccess(IStorageItemRef item)
        {
            var lease = new RecordingLease(item);
            Acquired.Add(lease);
            return lease;
        }
    }

    private sealed class RecordingLease(IStorageItemRef item) : IStorageAccessSession
    {
        public IStorageItemRef Item { get; } = item;

        public bool Disposed { get; private set; }

        public void Attach(IStorageItemRef attached)
        {
        }

        public void Dispose() => Disposed = true;
    }
}
