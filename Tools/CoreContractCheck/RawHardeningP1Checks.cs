using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// RAW 可信度补强 P1 契约自检：
/// 1. 16 扩展名 RAW 单一真源与只读/可写能力分离（含 RAF 不误开写）；
/// 2. TIFF / ORF / RW2 私有区间独占证明、数组配对校验与正/负例；
/// 3. Fujifilm RAF 容器级 APP1 XMP（含尾随 NUL 填充、缺值、损坏、多包冲突）全入口一致性；
/// 4. DecodeSource 缓存防污染、Supersedes 等级与 PhotoLoadSession 回落终态防循环。
/// </summary>
internal static class RawHardeningP1Checks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("P1 RAW 扩展名单一真源与读写能力分离");
        CheckRawFormatCatalogSsot(c);

        c.Section("P1 TIFF / ORF / RW2 私有区间独占证明回归");
        await CheckTiffMissingStripByteCountsRejectedAsync(c, root);
        await CheckTiffMismatchedStripArraysRejectedAsync(c, root);
        await CheckRw2ValidAndOverlapRejectedAsync(c, root);
        await CheckRw2CameraIfdInlineProtectionAsync(c, root);
        await CheckRw2Format8PrivateStripsRejectedAsync(c, root);
        await CheckOrfValidAndMakerNotePreviewOverlapRejectedAsync(c, root);
        await CheckOrfTrailingNulReadAndProbeConsistencyAsync(c, root);

        c.Section("P1 Fujifilm RAF 全入口容器级只读 XMP 一致性");
        await CheckRafAllEntryPointsAsync(c, root);

        c.Section("P1 DecodeSource 缓存门禁与回落终态防循环");
        CheckDecodeSourceCacheAndSupersedes(c);
        await CheckPhotoLoadSessionFallbackTerminalAndSubstituteSignalAsync(c, root);
    }

    private static void CheckRawFormatCatalogSsot(Checks c)
    {
        c.Equal("RAW 扩展名单一真源数量为 16", 16, RawFormatCatalog.Extensions.Length);

        var settingsRaw = SettingsCatalog.FileFormats.Single(f => f.Id == "raw");
        c.True("SettingsCatalog RAW 组与 RawFormatCatalog 完全一致",
            settingsRaw.Extensions.SequenceEqual(RawFormatCatalog.Extensions));

        foreach (string ext in RawFormatCatalog.Extensions)
        {
            string fileName = "IMG_0001" + ext;
            c.True($"RawLoader.IsRawFile 识别 {ext}", RawLoader.IsRawFile(fileName));
            c.True($"XmpRatingStoreFactory.CanReadEmbedded 支持 {ext}", XmpRatingStoreFactory.CanReadEmbedded(fileName));
            bool expectedWritable = !string.Equals(ext, ".raf", StringComparison.OrdinalIgnoreCase);
            c.Equal($"XmpRatingStoreFactory.CanWriteEmbedded({ext})", expectedWritable, XmpRatingStoreFactory.CanWriteEmbedded(fileName));
        }

        c.True("PNG 仅只读不可写", XmpRatingStoreFactory.CanReadEmbedded("a.png") && !XmpRatingStoreFactory.CanWriteEmbedded("a.png"));
        c.True("RAF 仅只读不可写", XmpRatingStoreFactory.CanReadEmbedded("a.raf") && !XmpRatingStoreFactory.CanWriteEmbedded("a.raf"));
        c.True("RAF 不进入专有 DNG 判断", !RawFormatCatalog.IsProprietaryRawFileName("a.dng") && RawFormatCatalog.IsProprietaryRawFileName("a.raf"));
    }

    private static async Task CheckTiffMissingStripByteCountsRejectedAsync(Checks c, string root)
    {
        var packet = XmpPacket(3);
        var bytes = BuildCustomTiff(0x002A, packet, extraTags:
        [
            (0x0111, 4, 1, 512), // 仅有 StripOffsets，缺 StripByteCounts
        ], rawDataOffset: 512, rawDataLen: 64);

        await AssertTiffRejectedZeroChangeAsync(c, root, "tiff-missing-strip-counts.tif", bytes,
            "缺 StripByteCounts 必须拒写且零修改");
    }

    private static async Task CheckTiffMismatchedStripArraysRejectedAsync(Checks c, string root)
    {
        var packet = XmpPacket(3);
        // 构造 StripOffsets 2 个元素、StripByteCounts 1 个元素
        var bytes = BuildCustomTiff(0x002A, packet, extraTags:
        [
            (0x0111, 4, 2, 0), // 占位，由 builder 写入外置数组 [512, 544]
            (0x0117, 4, 1, 32),
        ], rawDataOffset: 512, rawDataLen: 64, externalLongArrayTag: (0x0111, [512u, 544u]));

        await AssertTiffRejectedZeroChangeAsync(c, root, "tiff-mismatched-strip-arrays.tif", bytes,
            "StripOffsets/StripByteCounts 数量不等必须拒写且零修改");
    }

    private static async Task CheckRw2ValidAndOverlapRejectedAsync(Checks c, string root)
    {
        var packet = XmpPacket(2);
        // 合法 RW2 (magic 0x0055)：XMP 位于头部，0x118 RAW 传感器偏移在 XMP 之后
        int xmpOffset = 200;
        int rawOffset = xmpOffset + packet.Length + 64;
        var validRw2 = BuildCustomTiff(0x0055, packet, extraTags:
        [
            (0x002D, 3, 1, 4),          // RAW_FORMAT = 4 (delta)
            (0x0111, 4, 1, uint.MaxValue),
            (0x0117, 4, 1, 0),
            (0x0118, 4, 1, (uint)rawOffset),
        ], rawDataOffset: rawOffset, rawDataLen: 128, fixedXmpOffset: xmpOffset);

        string validPath = Path.Combine(root, "rw2-valid.rw2");
        await File.WriteAllBytesAsync(validPath, validRw2);
        byte[] originalSensorHash = SHA256.HashData(validRw2.AsSpan(rawOffset, 128));

        var file = new LocalFileRef(validPath);
        var store = XmpRatingStoreFactory.Create(file);
        var receipt = await store.WriteAsync(5, safeMode: true);
        c.Equal("合法 RW2 写入 5 星成功", 5, receipt.After.Value);

        byte[] written = await File.ReadAllBytesAsync(validPath);
        c.Equal("合法 RW2 长度不变", validRw2.Length, written.Length);
        c.Bytes("合法 RW2 传感器数据 SHA-256 零变化", originalSensorHash, SHA256.HashData(written.AsSpan(rawOffset, 128)));
        c.Bytes("合法 RW2 XMP 区间之前字节零变化", validRw2[..xmpOffset], written[..xmpOffset]);
        c.Bytes("合法 RW2 XMP 区间之后字节零变化", validRw2[(xmpOffset + packet.Length)..], written[(xmpOffset + packet.Length)..]);

        await store.RestoreAsync(receipt);
        c.Bytes("合法 RW2 补偿后全文件逐字节还原", validRw2, await File.ReadAllBytesAsync(validPath));

        // 负例：0x118 指向 XMP 之前/之内，覆盖 XMP 区间
        var overlapRw2 = BuildCustomTiff(0x0055, packet, extraTags:
        [
            (0x002D, 3, 1, 4),
            (0x0111, 4, 1, uint.MaxValue),
            (0x0117, 4, 1, 0),
            (0x0118, 4, 1, (uint)(xmpOffset - 8)),
        ], rawDataOffset: rawOffset, rawDataLen: 128, fixedXmpOffset: xmpOffset);

        await AssertTiffRejectedZeroChangeAsync(c, root, "rw2-overlap-0x118.rw2", overlapRw2,
            "RW2 私有 0x118 传感器偏移覆盖 XMP 必须拒写且零修改");
    }

    private static async Task CheckRw2CameraIfdInlineProtectionAsync(Checks c, string root)
    {
        var packet = XmpPacket(3);
        int xmpOffset = 200;
        int cameraIfdOffset = xmpOffset + packet.Length + 64;
        int rawOffset = cameraIfdOffset + 128;

        // 合法内联 0x120 CameraIFD（偏移位于 XMP 之后且与 XMP 无重叠）
        var validBuf = BuildCustomTiff(0x0055, packet, extraTags:
        [
            (0x002D, 3, 1, 4),
            (0x0111, 4, 1, uint.MaxValue),
            (0x0117, 4, 1, 0),
            (0x0118, 4, 1, (uint)rawOffset),
            (0x0120, 4, 1, (uint)cameraIfdOffset),
        ], rawDataOffset: rawOffset, rawDataLen: 128, fixedXmpOffset: xmpOffset);
        WriteIfd(validBuf, cameraIfdOffset, [(0x0001, 4, 1, 1)]);

        string validPath = Path.Combine(root, "rw2-cameraifd-valid.rw2");
        await File.WriteAllBytesAsync(validPath, validBuf);
        var store = XmpRatingStoreFactory.Create(new LocalFileRef(validPath));
        var receipt = await store.WriteAsync(4, safeMode: true);
        c.Equal("RW2 合法内联 CameraIFD(0x120) 写入成功", 4, receipt.After.Value);

        // 负例：0x120 CameraIFD 指向 XMP 区间内，必须拒写且零修改
        var overlapBuf = BuildCustomTiff(0x0055, packet, extraTags:
        [
            (0x002D, 3, 1, 4),
            (0x0111, 4, 1, uint.MaxValue),
            (0x0117, 4, 1, 0),
            (0x0118, 4, 1, (uint)rawOffset),
            (0x0120, 4, 1, (uint)xmpOffset),
        ], rawDataOffset: rawOffset, rawDataLen: 128, fixedXmpOffset: xmpOffset);
        await AssertTiffRejectedZeroChangeAsync(c, root, "rw2-cameraifd-overlap.rw2", overlapBuf,
            "RW2 内联 CameraIFD(0x120) 与 XMP 重叠必须拒写且零修改");
    }

    private static async Task CheckOrfTrailingNulReadAndProbeConsistencyAsync(Checks c, string root)
    {
        byte[] paddedPacket = Combine(XmpPacket(4), [0x00, 0x00]);
        int xmpOffset = 200;
        int mnOffset = xmpOffset + paddedPacket.Length + 64;
        int previewOffset = mnOffset + 256;
        int stripOffset = previewOffset + 128;

        var orfBytes = BuildOrfWithOlympusMakerNote(
            paddedPacket, xmpOffset, mnOffset,
            previewStartFromMn: 256, previewLen: 64,
            stripOffset, stripLen: 128);
        string path = Path.Combine(root, "orf-trailing-nul.orf");
        await File.WriteAllBytesAsync(path, orfBytes);
        var file = new LocalFileRef(path);

        var embedded = await XmpRatingReader.ReadEmbeddedAsync(file);
        var probe = await XmpRatingReader.ProbeEmbeddedAsync(file);
        var summary = await ExifLoader.LoadSortAndRatingAsync(file, RatingSidecarIndex.Empty, throwOnStorageFailure: false, CancellationToken.None);

        c.Equal("ORF 尾随 NUL ReadEmbeddedAsync 读出 4 星", XmpRatingState.Rated, embedded.State);
        c.Equal("ORF 尾随 NUL ReadEmbeddedAsync 取值 4", 4, embedded.Value);
        c.True("ORF 尾随 NUL ProbeEmbeddedAsync 不误判 HasNullMeta", !probe.HasNullMeta);
        c.Equal("ORF 尾随 NUL ProbeEmbeddedAsync 快照取值 4", 4, probe.Snapshot.Value);
        c.Equal("ORF 尾随 NUL ExifLoader 快照取值 4", 4, summary.Embedded.Value);
    }

    private static async Task CheckRw2Format8PrivateStripsRejectedAsync(Checks c, string root)
    {
        var packet = XmpPacket(2);
        int xmpOffset = 200;
        int rawOffset = xmpOffset + packet.Length + 64;
        var format8Rw2 = BuildCustomTiff(0x0055, packet, extraTags:
        [
            (0x002D, 3, 1, 8), // raw format 8（私有条带）
            (0x0040, 3, 1, 1), // 私有条带标签 0x40
            (0x0118, 4, 1, (uint)rawOffset),
        ], rawDataOffset: rawOffset, rawDataLen: 128, fixedXmpOffset: xmpOffset);

        await AssertTiffRejectedZeroChangeAsync(c, root, "rw2-format8.rw2", format8Rw2,
            "RW2 私有格式 8 条带布局必须保守拒写且零修改");
    }

    private static async Task CheckOrfValidAndMakerNotePreviewOverlapRejectedAsync(Checks c, string root)
    {
        var packet = XmpPacket(1);
        int xmpOffset = 200;
        int mnOffset = xmpOffset + packet.Length + 64;
        int previewOffset = mnOffset + 256;
        int stripOffset = previewOffset + 128;

        // 合法 ORF (magic 0x4F52)：OM SYSTEM MakerNote + CameraSettings 预览在 XMP 之后
        var validOrf = BuildOrfWithOlympusMakerNote(packet, xmpOffset, mnOffset, previewStartFromMn: 256, previewLen: 64, stripOffset, stripLen: 128);
        string validPath = Path.Combine(root, "orf-valid.orf");
        await File.WriteAllBytesAsync(validPath, validOrf);
        byte[] sensorHash = SHA256.HashData(validOrf.AsSpan(stripOffset, 128));

        var file = new LocalFileRef(validPath);
        var store = XmpRatingStoreFactory.Create(file);
        var receipt = await store.WriteAsync(4, safeMode: true);
        c.Equal("合法 ORF 写入 4 星成功", 4, receipt.After.Value);

        byte[] written = await File.ReadAllBytesAsync(validPath);
        c.Bytes("合法 ORF 传感器数据 SHA-256 零变化", sensorHash, SHA256.HashData(written.AsSpan(stripOffset, 128)));
        c.Bytes("合法 ORF XMP 区间外字节零变化（前段）", validOrf[..xmpOffset], written[..xmpOffset]);
        c.Bytes("合法 ORF XMP 区间外字节零变化（后段）", validOrf[(xmpOffset + packet.Length)..], written[(xmpOffset + packet.Length)..]);

        await store.RestoreAsync(receipt);
        c.Bytes("合法 ORF 补偿后全文件逐字节还原", validOrf, await File.ReadAllBytesAsync(validPath));

        // 负例：XMP 位于 MakerNote 之后，且 CameraSettings PreviewImageStart 指向 XMP 区间
        int negMnOffset = 200;
        int negXmpOffset = negMnOffset + 256;
        int negStripOffset = negXmpOffset + packet.Length + 64;
        var overlapOrf = BuildOrfWithOlympusMakerNote(
            packet, negXmpOffset, negMnOffset,
            previewStartFromMn: (uint)(negXmpOffset - negMnOffset), previewLen: 64,
            negStripOffset, stripLen: 128);
        await AssertTiffRejectedZeroChangeAsync(c, root, "orf-makernote-preview-overlap.orf", overlapOrf,
            "ORF MakerNote 私有预览偏移撞上 XMP 必须拒写且零修改");
    }

    private static async Task CheckRafAllEntryPointsAsync(Checks c, string root)
    {
        // 1. 合法 RAF：APP1 XMP 带 Fujifilm 典型的尾随 \0\0 填充
        byte[] ratedPacket = Combine(XmpPacket(4), [0x00, 0x00]);
        string ratedPath = Path.Combine(root, "fuji-rated.raf");
        await File.WriteAllBytesAsync(ratedPath, BuildSyntheticRaf([ratedPacket]));
        var ratedFile = new LocalFileRef(ratedPath);

        var viaReader = await XmpRatingReader.ReadEmbeddedAsync(ratedFile);
        var viaSources = await RatingSourceReader.ReadEmbeddedAsync(ratedFile);
        var viaSummary = await ExifLoader.LoadSortAndRatingAsync(ratedFile, RatingSidecarIndex.Empty, throwOnStorageFailure: false, CancellationToken.None);
        var viaIdentity = await ExifLoader.LoadIdentityProbeAsync(ratedFile);
        var viaExif = await ExifLoader.LoadExifDataAsync(ratedFile, RatingSidecarIndex.Empty);

        c.Equal("RAF(带尾随NUL) XmpRatingReader 读取 4 星", XmpRatingState.Rated, viaReader.State);
        c.Equal("RAF(带尾随NUL) XmpRatingReader 取值 4", 4, viaReader.Value);
        c.Equal("RAF RatingSourceReader 一致", 4, viaSources.Value);
        c.Equal("RAF LoadSortAndRating 一致", 4, viaSummary.Embedded.Value);
        c.Equal("RAF LoadIdentityProbe 一致", 4, viaIdentity?.Embedded.Value);
        c.Equal("RAF LoadExifData 一致", 4, viaExif?.EmbeddedRating?.Value);

        // 确认 RAF 写入口仍被明确拒绝
        bool rejectedWrite = false;
        try { _ = XmpRatingStoreFactory.Create(ratedFile); }
        catch (StorageException ex) when (ex.Error == StorageError.Unsupported) { rejectedWrite = true; }
        c.True("RAF Create 写入口明确拒绝 Unsupported", rejectedWrite);

        // 2. 合法无 Rating 包 -> Missing
        byte[] noRatingPacket = Encoding.UTF8.GetBytes(
            "<?xpacket begin='\ufeff' id='W5M0MpCehiHzreSzNTczkc9d'?>" +
            "<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>" +
            "<rdf:Description rdf:about=''/></rdf:RDF></x:xmpmeta><?xpacket end='w'?>\0\0");
        string missingPath = Path.Combine(root, "fuji-missing.raf");
        await File.WriteAllBytesAsync(missingPath, BuildSyntheticRaf([noRatingPacket]));
        var missingSnap = await XmpRatingReader.ReadEmbeddedAsync(new LocalFileRef(missingPath));
        c.Equal("RAF 合法无 Rating 包判 Missing 而非 Invalid", XmpRatingState.Missing, missingSnap.State);

        // 3. 损坏 XML -> Invalid
        byte[] corruptPacket = Encoding.UTF8.GetBytes("<?xpacket begin='' id='W5M0MpCehiHzreSzNTczkc9d'?><broken");
        string corruptPath = Path.Combine(root, "fuji-corrupt.raf");
        await File.WriteAllBytesAsync(corruptPath, BuildSyntheticRaf([corruptPacket]));
        var corruptSnap = await XmpRatingReader.ReadEmbeddedAsync(new LocalFileRef(corruptPath));
        c.Equal("RAF 损坏 XML 包判 Invalid", XmpRatingState.Invalid, corruptSnap.State);

        // 4. 双包冲突 -> Conflict
        string conflictPath = Path.Combine(root, "fuji-conflict.raf");
        await File.WriteAllBytesAsync(conflictPath, BuildSyntheticRaf([XmpPacket(2), XmpPacket(5)]));
        var conflictSnap = await XmpRatingReader.ReadEmbeddedAsync(new LocalFileRef(conflictPath));
        c.Equal("RAF 双 APP1 XMP 冲突判 Conflict", XmpRatingState.Conflict, conflictSnap.State);
    }

    private static void CheckDecodeSourceCacheAndSupersedes(Checks c)
    {
        var store = new BitmapCacheStore();
        string key = "mem://raw-fallback-test.srw";

        // 1. 等尺寸回落预览不得进入 Full 槽、不得满足 TryAcquireFull / TryAcquireFullFor
        var fallbackFull = MakeImage(400, 300, 400, 300, PixelEncoding.Rgba8, DecodeSource.EmbeddedFullPreview);
        bool storedFull = store.StoreFull(key, fallbackFull);
        c.True("回落预览走 StoreFull 被安全重定向至 Proxy 槽", storedFull);
        c.True("TryAcquireFull 拒绝回落预览", store.TryAcquireFull(key) is null);
        c.True("TryAcquireFullFor 拒绝等尺寸回落预览借用", store.TryAcquireFullFor(key, PixelEncoding.Rgba8) is null);

        using var proxyHit = store.TryAcquireProxy(key, DecodeSizeHint.ProxyTo(400), PixelEncoding.Rgba8);
        c.True("回落预览可从 Proxy 槽正常命中", proxyHit is not null && proxyHit.IsFallbackPreview);

        // 2. Supersedes：真开发严格高于等尺寸/更大回落预览；回落预览不得取代真开发
        var devSmall = MakeImage(200, 150, 400, 300, PixelEncoding.Rgba8, DecodeSource.RawDeveloped);
        var fbLarge = MakeImage(400, 300, 400, 300, PixelEncoding.Rgba8, DecodeSource.EmbeddedFullPreview);
        var devFull = MakeImage(400, 300, 400, 300, PixelEncoding.Rgba8, DecodeSource.RawDeveloped);

        c.True("Supersedes：RawDeveloped 压过更大尺寸回落预览", BitmapCacheStore.Supersedes(devSmall, fbLarge));
        c.True("Supersedes：回落预览不得压过 RawDeveloped", !BitmapCacheStore.Supersedes(fbLarge, devSmall));
        c.True("Supersedes：同尺寸 RawDeveloped 压过回落预览", BitmapCacheStore.Supersedes(devFull, fbLarge));
        c.True("IsFullResolutionEligible 拒绝等尺寸回落预览", !BitmapCacheStore.IsFullResolutionEligible(fbLarge));
        c.True("IsFullResolutionEligible 接纳等尺寸 RawDeveloped", BitmapCacheStore.IsFullResolutionEligible(devFull));

        devSmall.Release();
        fbLarge.Release();

        // 真开发写入 Full 槽后可正常命中
        c.True("RawDeveloped 正常进入 Full 槽", store.StoreFull(key, devFull));
        using var fullHit = store.TryAcquireFull(key);
        c.True("TryAcquireFull 命中 RawDeveloped", fullHit is not null && fullHit.DecodeSource == DecodeSource.RawDeveloped);

        // 后续并发落盘的回落预览不得覆盖已存的真开发 Proxy/Full
        var lateFallback = MakeImage(400, 300, 400, 300, PixelEncoding.Rgba8, DecodeSource.EmbeddedFullPreview);
        _ = store.StoreFull(key, lateFallback);
        using var stillFull = store.TryAcquireFull(key);
        c.True("晚到回落预览未覆盖 Full 槽真开发", stillFull is not null && stillFull.DecodeSource == DecodeSource.RawDeveloped);

        store.ClearAll();
    }

    private static async Task CheckPhotoLoadSessionFallbackTerminalAndSubstituteSignalAsync(Checks c, string root)
    {
        var prevDecoder = BitmapLoader.PresentationDecoderOrNull;
        var prevPolicy = BitmapLoader.EncodingPolicyOrNull;
        string rawPath = Path.Combine(root, "fallback-loop-test.srw");
        await File.WriteAllBytesAsync(rawPath, new byte[64]);
        var file = new LocalFileRef(rawPath);

        int fullCalls = 0;
        var allowFormalDecode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var testDecoder = new FallbackOnlyPresentationDecoder(
            () => Interlocked.Increment(ref fullCalls),
            () => allowFormalDecode.Task);
        BitmapLoader.ClearCache();
        BitmapLoader.InitializePresentationDecoder(testDecoder, new FixedRgba8Policy());

        try
        {
            using var session = new PhotoLoadSession();
            int substituteEvents = 0;
            int formalEvents = 0;
            var formalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var subSub = session.SubscribeSubstituteReady((f, src) =>
            {
                if (ReferenceEquals(f, file) && src == DecodeSource.EmbeddedReducedPreview)
                {
                    Interlocked.Increment(ref substituteEvents);
                    // 顶替预览到达时正式信号尚未触发
                    c.Equal("顶替预览到达时不提前触发正式信号", 0, Volatile.Read(ref formalEvents));
                    allowFormalDecode.TrySetResult();
                }
            });
            using var formalSub = session.Subscribe(f =>
            {
                if (ReferenceEquals(f, file))
                {
                    Interlocked.Increment(ref formalEvents);
                    formalDone.TrySetResult();
                }
            });

            session.UpdateViewport(400, 300, needsFull: true);
            session.SetFile(file);

            var completed = await Task.WhenAny(formalDone.Task, Task.Delay(3000));
            c.True("仅回落预览 RAW 首次加载完成", completed == formalDone.Task);
            c.True("Full 交付回落预览后保持 IsProxy=true", session.IsProxy);
            c.True("顶替预览独立信号触发且正式信号独立计数", substituteEvents >= 1 && formalEvents >= 1);

            int callsAfterInitial = Volatile.Read(ref fullCalls);
            // 反复视口缩放/增长更新：已确认仅回落终态不得触发重复 Full 解码循环
            session.UpdateViewport(800, 600, needsFull: true);
            session.UpdateViewport(1200, 900, needsFull: true);
            await Task.Delay(120);
            c.Equal("回落终态下多次 UpdateViewport 不触发重复 Full 重解码", callsAfterInitial, Volatile.Read(ref fullCalls));

            // 显式失效/刷新后允许重新尝试解码
            BitmapLoader.InvalidateStorage(file.StorageId.Value);
            var refreshDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var refreshSub = session.Subscribe(f => { if (ReferenceEquals(f, file)) refreshDone.TrySetResult(); });
            session.SetFile(file);
            await Task.WhenAny(refreshDone.Task, Task.Delay(3000));
            c.True("显式刷新后解除回落终态并重新尝试解码", Volatile.Read(ref fullCalls) > callsAfterInitial);
        }
        finally
        {
            allowFormalDecode.TrySetResult();
            BitmapLoader.ClearCache();
            if (prevDecoder != null && prevPolicy != null)
                BitmapLoader.InitializePresentationDecoder(prevDecoder, prevPolicy);
        }
    }

    private sealed class FixedRgba8Policy : IPresentationEncodingPolicy
    {
        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure) => PixelEncoding.Rgba8;
    }

    private sealed class FallbackOnlyPresentationDecoder(Action onFullDecode, Func<Task> waitBeforeFormal) : IPresentationImageDecoder, IQuickPreviewDecoder
    {
        public bool HasQuickPreview(IFileRef file) => true;

        public Task<DecodedImage?> DecodeQuickPreviewAsync(IFileRef file, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(MakeImage(160, 120, 400, 300, PixelEncoding.Rgba8, DecodeSource.EmbeddedReducedPreview));

        public async Task<DecodedImage?> DecodeAsync(IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            await waitBeforeFormal().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (target.IsFull) onFullDecode();
            return MakeImage(400, 300, 400, 300, encoding, DecodeSource.EmbeddedFullPreview);
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(MakeImage(160, 120, 400, 300, PixelEncoding.Rgba8, DecodeSource.EmbeddedReducedPreview));
    }

    private static DecodedImage MakeImage(int w, int h, int sw, int sh, PixelEncoding enc, DecodeSource src)
    {
        int bpp = DecodedImage.BytesPerPixel(enc);
        return new DecodedImage(new byte[w * h * bpp], w, h, w * bpp, enc, ImageColorSpace.Srgb, sw, sh, 1, null, src);
    }

    private static async Task AssertTiffRejectedZeroChangeAsync(
        Checks c, string root, string fileName, byte[] bytes, string label)
    {
        string path = Path.Combine(root, fileName);
        await File.WriteAllBytesAsync(path, bytes);
        var file = new LocalFileRef(path);
        bool rejected = false;
        try
        {
            var store = XmpRatingStoreFactory.Create(file);
            _ = await store.WriteAsync(5, safeMode: true);
        }
        catch (StorageException ex) when (ex.Error == StorageError.Unsupported)
        {
            rejected = true;
        }
        c.True(label, rejected);
        c.Bytes(label + "（文件零修改）", bytes, await File.ReadAllBytesAsync(path));
    }

    private static byte[] XmpPacket(int rating) =>
        Encoding.UTF8.GetBytes(
            $"<?xpacket begin='\ufeff' id='W5M0MpCehiHzreSzNTczkc9d'?>" +
            $"<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>" +
            $"<rdf:Description rdf:about='' xmlns:xmp='http://ns.adobe.com/xap/1.0/' xmp:Rating='{rating}'/>" +
            $"</rdf:RDF></x:xmpmeta>    <?xpacket end='w'?>");

    private static byte[] BuildCustomTiff(
        ushort magic,
        byte[] xmpPacket,
        (ushort Tag, ushort Type, uint Count, uint Value)[] extraTags,
        int rawDataOffset,
        int rawDataLen,
        int fixedXmpOffset = 200,
        (ushort Tag, uint[] Values)? externalLongArrayTag = null)
    {
        var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>(extraTags)
        {
            (0x02BC, 1, (uint)xmpPacket.Length, (uint)fixedXmpOffset),
        };
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));

        int totalLen = Math.Max(rawDataOffset + rawDataLen, fixedXmpOffset + xmpPacket.Length + 32);
        byte[] buf = new byte[totalLen];
        buf[0] = (byte)'I';
        buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), magic);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 8);

        int pos = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), (ushort)entries.Count);
        pos += 2;

        int arrayOffset = fixedXmpOffset - 32;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            uint val = e.Value;
            if (externalLongArrayTag is { } ext && ext.Tag == e.Tag)
            {
                val = (uint)arrayOffset;
                for (int j = 0; j < ext.Values.Length; j++)
                    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(arrayOffset + j * 4, 4), ext.Values[j]);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), e.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos + 2, 2), e.Type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4, 4), e.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 8, 4), val);
            pos += 12;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), 0); // next IFD

        Buffer.BlockCopy(xmpPacket, 0, buf, fixedXmpOffset, xmpPacket.Length);
        for (int i = 0; i < rawDataLen; i++) buf[rawDataOffset + i] = (byte)((i * 37 + 11) & 0xFF);
        return buf;
    }

    private static byte[] BuildOrfWithOlympusMakerNote(
        byte[] xmpPacket,
        int xmpOffset,
        int mnOffset,
        uint previewStartFromMn,
        uint previewLen,
        int stripOffset,
        int stripLen)
    {
        int exifOffset = 100;
        int csOffsetFromMn = 100;
        int mnLen = Math.Max(200, (int)previewStartFromMn + (int)previewLen);
        if (previewStartFromMn < 256) mnLen = 200;
        int totalLen = stripOffset + stripLen;
        byte[] buf = new byte[totalLen];

        // Header: IIRO
        buf[0] = (byte)'I';
        buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), 0x4F52);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 8);

        // IFD0 at 8 (4 entries: 0x111, 0x117, 0x2BC, 0x8769)
        WriteIfd(buf, 8,
        [
            (0x0111, 4, 1, (uint)stripOffset),
            (0x0117, 4, 1, (uint)stripLen),
            (0x02BC, 1, (uint)xmpPacket.Length, (uint)xmpOffset),
            (0x8769, 4, 1, (uint)exifOffset),
        ]);

        // ExifIFD at 100 (1 entry: 0x927C MakerNote)
        WriteIfd(buf, exifOffset,
        [
            (0x927C, 7, (uint)mnLen, (uint)mnOffset),
        ]);

        // XMP packet
        Buffer.BlockCopy(xmpPacket, 0, buf, xmpOffset, xmpPacket.Length);

        // MakerNote: "OM SYSTEM\0\0\0II\x04\x00" + IFD at mnOffset + 16
        byte[] mnHdr = "OM SYSTEM\0\0\0II\x04\x00"u8.ToArray();
        Buffer.BlockCopy(mnHdr, 0, buf, mnOffset, mnHdr.Length);
        WriteIfd(buf, mnOffset + 16,
        [
            (0x2020, 13, 1, (uint)csOffsetFromMn),
        ]);

        // CameraSettings IFD at mnOffset + csOffsetFromMn
        WriteIfd(buf, mnOffset + csOffsetFromMn,
        [
            (0x0101, 4, 1, previewStartFromMn),
            (0x0102, 4, 1, previewLen),
        ]);

        for (int i = 0; i < stripLen; i++) buf[stripOffset + i] = (byte)((i * 17 + 5) & 0xFF);
        return buf;
    }

    private static void WriteIfd(byte[] buf, int offset, (ushort Tag, ushort Type, uint Count, uint Value)[] entries)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), (ushort)entries.Length);
        int pos = offset + 2;
        foreach (var e in entries)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), e.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos + 2, 2), e.Type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4, 4), e.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 8, 4), e.Value);
            pos += 12;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), 0);
    }

    private static byte[] BuildSyntheticRaf(byte[][] xmpPackets)
    {
        using var jpeg = new MemoryStream();
        jpeg.Write([0xFF, 0xD8]); // SOI
        byte[] app1Header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        foreach (var packet in xmpPackets)
        {
            int segLen = 2 + app1Header.Length + packet.Length;
            jpeg.Write([0xFF, 0xE1, (byte)(segLen >> 8), (byte)(segLen & 0xFF)]);
            jpeg.Write(app1Header);
            jpeg.Write(packet);
        }
        jpeg.Write([0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]); // SOS + EOI
        byte[] jpegBytes = jpeg.ToArray();

        const int jpegOffset = 148;
        byte[] raf = new byte[jpegOffset + jpegBytes.Length];
        byte[] magic = "FUJIFILMCCD-RAW "u8.ToArray();
        Buffer.BlockCopy(magic, 0, raf, 0, magic.Length);
        BinaryPrimitives.WriteUInt32BigEndian(raf.AsSpan(84, 4), jpegOffset);
        BinaryPrimitives.WriteUInt32BigEndian(raf.AsSpan(88, 4), (uint)jpegBytes.Length);
        Buffer.BlockCopy(jpegBytes, 0, raf, jpegOffset, jpegBytes.Length);
        return raf;
    }

    private static byte[] Combine(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }
}
