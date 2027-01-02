using System.Reactive.Concurrency;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace CoreContractCheck;

/// <summary>
/// RAW 补强 P2 星级来源与三类安全写回事务契约自检：
/// 稳定不支持标记、来源策略/展示与冲突参与集合、Plan 2/Plan 3 物理写计划、同名拆组共享侧车、
/// 文件/数据库组合结果与写后刷新。
/// </summary>
internal static class RawHardeningP2Checks
{
    private const string AcrFixture = "Fixtures/xmp/acr19-develop-sidecar.xmp";
    private const string CrsNamespace = "http://ns.adobe.com/camera-raw-settings/1.0/";

    public static async Task RunAsync(Checks c, string root)
    {
        UiDispatcher.Initialize(new InlineDispatcher());
        c.Section("P2 星级来源稳定不支持标记与四类来源模型");
        await CheckStableUnsupportedFlagAsync(c, root);

        c.Section("P2 无线 PTP 首开回退、DB 显式 0 与只读跳过");
        await CheckWirelessPtpFallbackAndExplicitZeroAsync(c, root);

        c.Section("P2 关闭 RAW 内嵌写入并开启自动新建 XMP");
        await CheckRawAutoCreateSidecarAsync(c, root);

        c.Section("P2 四项来源全不勾选零写入");
        await CheckAllSourcesDisabledAsync(c, root);

        c.Section("P2 高优先级 -1 压过低优先级正星级");
        await CheckRejectedPriorityAsync(c, root);

        c.Section("P2 已有缺 Rating 的 ACR19 侧车走受控 XML 原子替换");
        await CheckAcr19SidecarReplacePlanAsync(c, root);

        c.Section("P2 已有 .xmp 损坏/只读整组拒写不写库");
        await CheckExistingSidecarFailureBlocksDatabaseAsync(c, root);

        c.Section("P2 同名拆组共享侧车防护与刷新");
        await CheckSplitGroupSharedSidecarAsync(c, root);

        c.Section("P2 文件 NoChange + DB 变更与文件成功 + DB 失败");
        await CheckCombinedFileDatabaseOutcomeAsync(c, root);

        c.Section("P2 全部内嵌可写不新建冗余 .xmp");
        await CheckNoRedundantSidecarAsync(c, root);

        c.Section("P2 同步执行器受控 XML 原子替换与失败路径外部来源增删复核");
        await CheckSyncExecutorSidecarReplaceAndCommitFailureSourceSetChangeAsync(c, root);
    }

    private static async Task CheckStableUnsupportedFlagAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-stable-flag");
        var pngPath = Path.Combine(dir, "plain.png");
        await File.WriteAllBytesAsync(pngPath, PlainPng);
        var (_, pngSources) = await RatingSourceReader.ReadAsync(new LocalFileRef(pngPath), null);
        c.True("PNG 内嵌来源标记为稳定不支持", pngSources[0].Source == XmpRatingSource.Embedded && pngSources[0].IsStableUnsupported);

        var jpegNoCanonical = Path.Combine(dir, "no-canonical.jpg");
        await File.WriteAllBytesAsync(jpegNoCanonical, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        var (_, noCanonicalSources) = await RatingSourceReader.ReadAsync(new LocalFileRef(jpegNoCanonical), null);
        c.True("可写格式但无 canonical XMP 包标记为稳定不支持",
            noCanonicalSources[0].Source == XmpRatingSource.Embedded && noCanonicalSources[0].IsStableUnsupported);

        var missingRatingPath = Path.Combine(dir, "missing-rating.jpg");
        var missingRatingBytes = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:CreatorTool=\"test\"  />"
            + "</rdf:RDF></x:xmpmeta>");
        await File.WriteAllBytesAsync(missingRatingPath, MinimalJpeg(missingRatingBytes));
        var (_, missingRatingSources) = await RatingSourceReader.ReadAsync(new LocalFileRef(missingRatingPath), null);
        c.True("包存在但缺 xap:Rating 不属于稳定不支持",
            missingRatingSources[0].State == XmpRatingState.Missing &&
            !missingRatingSources[0].IsStableUnsupported);

        var corruptPath = Path.Combine(dir, "corrupt.jpg");
        await File.WriteAllBytesAsync(corruptPath, MinimalJpeg(Encoding.UTF8.GetBytes("<x:xmpmeta><rdf:RDF>")));
        var (_, corruptSources) = await RatingSourceReader.ReadAsync(new LocalFileRef(corruptPath), null);
        c.True("包损坏属于异常状态而非稳定不支持",
            corruptSources[0].State == XmpRatingState.Invalid && !corruptSources[0].IsStableUnsupported);
    }

    private static async Task CheckWirelessPtpFallbackAndExplicitZeroAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-ptp");
        var backingPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", dir, "ptp-shot.jpg");
        var originalBytes = await File.ReadAllBytesAsync(backingPath);
        var captureTime = new DateTime(2026, 7, 1, 9, 30, 0, DateTimeKind.Unspecified);
        var prefetched = new PrefetchedPhotoMetadata(
            CaptureWallTime: captureTime,
            CameraMake: "Sony",
            CameraModel: "ILCE-7CM2",
            ProtocolUniqueId: "ptp-p2-umid-001",
            ProtocolRating: new PrefetchedRating(2));
        var ptpFileRef = new FakeProtocolFileRef(new LocalFileRef(backingPath), "PTP0001.JPG", prefetched);
        var ptpImage = new ImageFile(ptpFileRef);
        await ptpImage.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        c.True("协议图具备有效拍摄身份", ptpImage.Identity is { HasValidCaptureIdentity: true });

        // 预置数据库中显式 0 星记录。
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(ptpImage.Identity!);
        c.True("预置协议图数据库资产成功", resolved.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 0, RatingOriginKind.PtpRate);

        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;
        var notices = new List<string>();
        main.RatingNotice += notices.Add;

        // 首开（尚未读取数据库来源）：只读协议回退机内星级 2，且协议源不制造冲突。
        c.Equal("无线首开回退机内协议星级", 2, ptpImage.Rating);
        c.True("协议只读源不产生误报冲突", !ptpImage.HasRatingConflict);

        await main.EnsureDatabaseRatingAsync(ptpImage, CancellationToken.None, notify: true);
        _ = main.GetRatingGroup(ptpImage);
        c.Equal("数据库显式 0 星来源已落地", 0, ptpImage.DatabaseRating?.Value);
        c.Equal("DB 显式 0 不被只读协议正星级顶回", 0, ptpImage.Rating);
        c.Equal("显式 0 保留 Rated 状态", XmpRatingState.Rated, ptpImage.RatingState);
        c.True("协议源排除后单 DB 来源不误报红三角", !ptpImage.HasRatingConflict);

        main.ShowRatingSources(ptpImage);
        c.True("来源浮窗列出协议与数据库两个实际来源", main.RatingSources.Items.Count == 2);
        c.True("多实际来源浮窗展开全部条目", main.RatingSources.ShowAllSources);
        main.RatingSources.Close();

        var outcome = await main.SetRatingWithResultAsync(ptpImage, 5);
        c.Equal("协议只读源改星仅写数据库成功", RatingWriteOutcome.Applied, outcome);
        c.Bytes("协议源原文件字节零修改", originalBytes, await File.ReadAllBytesAsync(backingPath));
        c.Equal("协议只读源写后数据库为 5", 5, (await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!))?.Value);
        c.Equal("协议只读源写后展示数据库 5 星", 5, ptpImage.Rating);
        c.True("协议只读源与 DB 不同不报冲突", !ptpImage.HasRatingConflict);
        c.True("仅写数据库给出非阻塞提示",
            notices.Any(note => note.Contains(Strings.Status.RatingSavedToDatabaseOnly, StringComparison.Ordinal)));
    }

    private static async Task CheckRawAutoCreateSidecarAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-raw-auto-sidecar");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", dir, "auto.ARW");
        var originalBytes = await File.ReadAllBytesAsync(rawPath);
        using var main = TestPlatform.CreateMainViewModel();
        SetOnlySources(main.Settings, RatingSourceIds.Sidecar, RatingSourceIds.Standard);
        main.Settings.AutoCreateXmpSidecar = true;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
        var file = main.FolderVM.AllFiles.Single();
        c.True("RAW 星级读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && file.RatingSources.Count > 0, 5000));

        var outcome = await main.SetRatingWithResultAsync(file, 4);
        c.True("关闭 RAW 内嵌并自动新建 sidecar 写入成功", outcome == RatingWriteOutcome.Applied,
            $"{outcome}: {main.LastRatingWriteError}");
        var sidecarPath = Path.Combine(dir, "auto.xmp");
        c.True("按需创建同名最小 .xmp", File.Exists(sidecarPath));
        c.Equal("新建 sidecar 星级为 4", 4,
            (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath))).NumericValue);
        c.Bytes("原始 RAW 字节逐字节零修改", originalBytes, await File.ReadAllBytesAsync(rawPath));
        c.True("未勾选 RAW 通道的来源不产生误报冲突", !file.HasRatingConflict);
        c.Equal("展示取新建 sidecar 的 4 星", 4, file.Rating);

        main.ShowRatingSources(file);
        c.True("来源浮窗含内嵌与新建 sidecar 全部实际来源",
            main.RatingSources.Items.Count == 2 &&
            main.RatingSources.Items.Any(item => item.State.Source == XmpRatingSource.Embedded) &&
            main.RatingSources.Items.Any(item => item.State.Source == XmpRatingSource.Sidecar));
        c.True("多实际来源 ShowAllSources 为 true", main.RatingSources.ShowAllSources);
        main.RatingSources.Close();
    }

    private static async Task CheckAllSourcesDisabledAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-all-off");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", dir, "off.ARW");
        await XmpRatingStoreFactory.Create(new LocalFileRef(rawPath)).WriteAsync(3, safeMode: true);
        var originalBytes = await File.ReadAllBytesAsync(rawPath);

        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 3, RatingOriginKind.Manual);

        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;
        SetOnlySources(main.Settings);
        var failures = new List<RatingWriteFailure>();
        main.RatingWriteFailedDetailed += failures.Add;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
        var file = main.FolderVM.AllFiles.Single();
        c.True("四项全不勾仍完成只读加载", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && file.RatingSources.Count > 0, 5000));
        c.Equal("全不勾时只读回退展示原星级 3", 3, file.Rating);
        c.True("全不勾时参与集合为空无误报冲突", !file.HasRatingConflict);

        var outcome = await main.SetRatingWithResultAsync(file, 5);
        c.Equal("全不勾改星返回失败", RatingWriteOutcome.RolledBack, outcome);
        c.True("全不勾失败原因明确",
            failures.Count == 1 &&
            failures[0].Reason?.Contains(Strings.Reason.RatingNoWritableSource, StringComparison.Ordinal) == true,
            failures.FirstOrDefault()?.Reason ?? "无失败事件");
        c.Bytes("全不勾原文件字节零修改", originalBytes, await File.ReadAllBytesAsync(rawPath));
        c.True("全不勾不新建 sidecar", !File.Exists(Path.Combine(dir, "off.xmp")));
        c.Equal("全不勾不改写数据库", 3, (await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!))?.Value);
    }

    private static async Task CheckRejectedPriorityAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-rejected-priority");
        CopyFixture("Fixtures/jpeg/color-srgb.jpg", dir, "prio.jpg");
        await File.WriteAllBytesAsync(Path.Combine(dir, "prio.xmp"), SidecarPacket(-1));

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
        var file = main.FolderVM.AllFiles.Single();
        c.True("星级读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && file.RatingSources.Count == 2, 5000));

        c.Equal("高优先级 -1 不被低优先级正星级覆盖", -1, file.Rating);
        c.Equal("-1 保持 Rejected 状态", XmpRatingState.Rejected, file.RatingState);
        c.True("不同来源取值产生组级冲突", file.HasRatingConflict);
        c.Equal("已拒绝筛选命中", 1,
            PhotoListProjection.Project([file], main.Settings, "Rejected").Items.Count);
        c.Equal("三星筛选不命中被 -1 覆盖的组", 0,
            PhotoListProjection.Project([file], main.Settings, "Eq3").Items.Count);
    }

    private static async Task CheckAcr19SidecarReplacePlanAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-acr19-replace");
        var rawPath = Path.Combine(dir, "acr.ARW");
        var rawBytes = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        await File.WriteAllBytesAsync(rawPath, rawBytes);
        var fixturePath = ResolveRepoFile(AcrFixture);
        string text = await File.ReadAllTextAsync(fixturePath);
        string withoutRating = text.Replace(" xmp:Rating=\"3\"", string.Empty, StringComparison.Ordinal);
        c.True("ACR19 副本已去除 xmp:Rating", !withoutRating.Contains("xmp:Rating", StringComparison.Ordinal));
        var sidecarPath = Path.Combine(dir, "acr.xmp");
        byte[] originalPacket = Encoding.UTF8.GetBytes(withoutRating);
        await File.WriteAllBytesAsync(sidecarPath, originalPacket);

        var raw = new ImageFile(new LocalFileRef(rawPath));
        var group = PhotoGroupMap.Build([raw], false,
            [new PhotoFormatRule("raw", "RAW", [".arw"], true)]).GroupFor(raw)!;
        var policy = new RatingWritePolicySnapshot(
            [
                new RatingSourceSetting(RatingSourceIds.Sidecar, true),
                new RatingSourceSetting(RatingSourceIds.Raw, false),
                new RatingSourceSetting(RatingSourceIds.Standard, false),
                new RatingSourceSetting(RatingSourceIds.Database, false),
            ],
            AutoCreateXmpSidecar: false,
            SafeSetRating: true,
            DatabaseEnabled: false);
        var service = new RatingService();
        var result = await service.SetRatingAsync(group, 4, policy);
        c.True("缺 Rating 的外部 ACR19 侧车走受控原子替换成功",
            result.Outcome == RatingWriteOutcome.Applied,
            $"{result.Outcome}: {result.FailureReason}");
        c.Bytes("Plan 2 不改原始 RAW", rawBytes, await File.ReadAllBytesAsync(rawPath));

        byte[] afterPlan2 = await File.ReadAllBytesAsync(sidecarPath);
        var edited = XmpRatingReader.ReadPacket(afterPlan2, XmpRatingSource.Sidecar);
        c.True("Plan 2 写入后 Rating 为 4",
            edited.State == XmpRatingState.Rated && edited.Value == 4);
        c.True("Plan 2 写后硬自检通过",
            XmpDevelopEditor.VerifySidecarRatingPacket(originalPacket, afterPlan2, 4).Succeeded);
        c.True("Plan 2 保留全部 Table_* 负载 SHA-256",
            TableDigests(originalPacket).SequenceEqual(TableDigests(afterPlan2)));
        c.True("Plan 2 保留全部 crs 调色属性与节点",
            CrsAttributes(originalPacket).SequenceEqual(CrsAttributes(afterPlan2)) &&
            CrsElements(originalPacket).SequenceEqual(CrsElements(afterPlan2)));

        var inPlace = await service.SetRatingAsync(group, 5, policy);
        c.Equal("Plan 2 之后可继续原位改星", RatingWriteOutcome.Applied, inPlace.Outcome);
        byte[] afterInPlace = await File.ReadAllBytesAsync(sidecarPath);
        c.Equal("后续原位改星保持文件长度", afterPlan2.Length, afterInPlace.Length);
        c.Equal("后续原位改星仅改 Rating 值 1 字节", 1, CountChangedBytes(afterPlan2, afterInPlace));
        c.True("后续原位改星后 Rating 为 5",
            XmpRatingReader.ReadPacket(afterInPlace, XmpRatingSource.Sidecar) is { State: XmpRatingState.Rated, Value: 5 });
        c.True("后续原位改星仍保留 Table_*",
            TableDigests(originalPacket).SequenceEqual(TableDigests(afterInPlace)));
    }

    private static async Task CheckExistingSidecarFailureBlocksDatabaseAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-sidecar-block-db");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", dir, "blocked.ARW");
        var rawOriginal = await File.ReadAllBytesAsync(rawPath);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 5, RatingOriginKind.Manual);

        // 1) 已有损坏侧车：整组预检失败，不得跳过它只写数据库。
        var corruptDir = CreateSubDir(dir, "corrupt");
        var corruptRawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", corruptDir, "corrupt.ARW");
        var corruptRawOriginal = await File.ReadAllBytesAsync(corruptRawPath);
        var corruptProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(corruptRawPath));
        var corruptResolved = await PhotoLibraryDatabase.ResolveAssetAsync(corruptProbe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(corruptResolved.AssetId!, 5, RatingOriginKind.Manual);
        var corruptSidecarPath = Path.Combine(corruptDir, "corrupt.xmp");
        var corruptBytes = Encoding.UTF8.GetBytes("<x:xmpmeta><rdf:RDF>");
        await File.WriteAllBytesAsync(corruptSidecarPath, corruptBytes);

        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = true;
            var failures = new List<RatingWriteFailure>();
            main.RatingWriteFailedDetailed += failures.Add;
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(corruptDir));
            var file = main.FolderVM.AllFiles.Single();
            c.True("损坏侧车读取结果标为 Invalid", await WaitForAsync(() =>
                main.FolderVM.AreRatingsLoaded &&
                file.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar &&
                    source.State == XmpRatingState.Invalid), 5000));

            var outcome = await main.SetRatingWithResultAsync(file, 4);
            c.Equal("损坏 .xmp 整组拒写", RatingWriteOutcome.RolledBack, outcome);
            c.True("损坏 .xmp 触发失败通道", failures.Count == 1);
            c.Bytes("损坏 .xmp 不改原始 RAW", corruptRawOriginal, await File.ReadAllBytesAsync(corruptRawPath));
            c.Bytes("损坏 .xmp 不改侧车", corruptBytes, await File.ReadAllBytesAsync(corruptSidecarPath));
            c.Equal("损坏 .xmp 不跳过它只写数据库", 5,
                (await PhotoLibraryDatabase.GetRatingAsync(corruptResolved.AssetId!))?.Value);
        }

        // 2) 只读已有侧车：整组在动盘前拒写。
        var readOnlySidecarPath = Path.Combine(dir, "blocked.xmp");
        var sidecarOriginal = SidecarPacket(1);
        await File.WriteAllBytesAsync(readOnlySidecarPath, sidecarOriginal);
        try
        {
            SetReadOnly(readOnlySidecarPath, true);
            using var main = TestPlatform.CreateMainViewModel();
            main.Settings.EnableRatingDatabase = true;
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
            var file = main.FolderVM.AllFiles.Single();
            c.True("只读侧车读取就绪", await WaitForAsync(() =>
                main.FolderVM.AreRatingsLoaded &&
                file.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar), 5000));
            var outcome = await main.SetRatingWithResultAsync(file, 4);
            c.Equal("只读 .xmp 整组拒写", RatingWriteOutcome.RolledBack, outcome);
            c.Bytes("只读 .xmp 原文件零修改", rawOriginal, await File.ReadAllBytesAsync(rawPath));
            c.Bytes("只读 .xmp 侧车零修改", sidecarOriginal, await File.ReadAllBytesAsync(readOnlySidecarPath));
            c.Equal("只读 .xmp 不跳过它只写数据库", 5,
                (await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!))?.Value);
        }
        finally
        {
            SetReadOnly(readOnlySidecarPath, false);
        }
    }

    private static async Task CheckSplitGroupSharedSidecarAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-split-sidecar");

        // 1) 同名拆组归属歧义：禁止自动新建共享 .xmp。
        var createDir = CreateSubDir(dir, "create");
        CopyFixture("Fixtures/jpeg/color-srgb.jpg", createDir, "split.jpg");
        var hifPath = CopyFixture("Fixtures/heif/color-srgb.heic", createDir, "split.hif");
        var hifOriginal = await File.ReadAllBytesAsync(hifPath);
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.SameNameAsOnePhoto = false;
            SetOnlySources(main.Settings, RatingSourceIds.Sidecar);
            main.Settings.AutoCreateXmpSidecar = true;
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(createDir));
            c.True("同名拆组形成两个独立组", main.FolderVM.AllFiles.Count == 2);
            var target = main.FolderVM.AllFiles.Single(file => file.Name == "split.jpg");
            c.True("拆组星级读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && target.RatingSources.Count > 0, 5000));
            var outcome = await main.SetRatingWithResultAsync(target, 4);
            c.Equal("拆组归属歧义禁止自动新建共享侧车而失败", RatingWriteOutcome.RolledBack, outcome);
            c.True("拆组歧义未创建共享 .xmp", !File.Exists(Path.Combine(createDir, "split.xmp")));
            c.Bytes("拆组歧义不改其它拆组成员", hifOriginal, await File.ReadAllBytesAsync(hifPath));
        }

        // 2) 写已有共享 .xmp 成功后同步刷新全部引用该 stem 的逻辑组与 sidecar 索引。
        var sharedDir = CreateSubDir(dir, "shared");
        CopyFixture("Fixtures/jpeg/color-srgb.jpg", sharedDir, "shared.jpg");
        CopyFixture("Fixtures/heif/color-srgb.heic", sharedDir, "shared.hif");
        var sharedSidecar = Path.Combine(sharedDir, "shared.xmp");
        await File.WriteAllBytesAsync(sharedSidecar, SidecarPacket(1));
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.SameNameAsOnePhoto = false;
            SetOnlySources(main.Settings, RatingSourceIds.Sidecar);
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(sharedDir));
            var jpg = main.FolderVM.AllFiles.Single(file => file.Name == "shared.jpg");
            var hif = main.FolderVM.AllFiles.Single(file => file.Name == "shared.hif");
            c.True("共享侧车拆组读取就绪", await WaitForAsync(() =>
                main.FolderVM.AreRatingsLoaded &&
                jpg.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar) &&
                hif.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar), 5000));

            var outcome = await main.SetRatingWithResultAsync(jpg, 5);
            c.Equal("写已有共享侧车成功", RatingWriteOutcome.Applied, outcome);
            c.Equal("共享侧车磁盘值更新为 5", 5,
                (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sharedSidecar))).NumericValue);
            c.Equal("当前逻辑组展示更新为 5", 5, jpg.Rating);
            c.Equal("另一拆分组同步刷新为 5", 5, hif.Rating);
            c.True("另一拆分组来源快照含更新后的共享侧车",
                hif.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar && source.Value == 5));
            c.Equal("目录 sidecar 索引已更新共享侧车引用", "shared.xmp",
                main.FolderVM.CurrentSidecarIndex?.Find("shared.hif")?.Name);
        }

        // 3) 共享侧车同 stem 其它成员存在明确冲突确定性身份：拒写。
        var conflictDir = CreateSubDir(dir, "conflict");
        CopyFixture("Fixtures/jpeg/color-srgb.jpg", conflictDir, "dup.jpg");
        CopyFixture("Fixtures/heif/color-srgb.heic", conflictDir, "dup.hif");
        var conflictSidecar = Path.Combine(conflictDir, "dup.xmp");
        var conflictSidecarBytes = SidecarPacket(1);
        await File.WriteAllBytesAsync(conflictSidecar, conflictSidecarBytes);
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.SameNameAsOnePhoto = false;
            SetOnlySources(main.Settings, RatingSourceIds.Sidecar);
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(conflictDir));
            var jpg = main.FolderVM.AllFiles.Single(file => file.Name == "dup.jpg");
            var hif = main.FolderVM.AllFiles.Single(file => file.Name == "dup.hif");
            c.True("冲突身份前置读取就绪", await WaitForAsync(() =>
                main.FolderVM.AreRatingsLoaded &&
                jpg.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar), 5000));
            jpg.ApplyIdentityProbe(new PhotoIdentityProbe(
                captureWallTime: new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Unspecified),
                imageUniqueId: "p2-shared-id-a",
                originalStem: "dup"));
            hif.ApplyIdentityProbe(new PhotoIdentityProbe(
                captureWallTime: new DateTime(2026, 8, 1, 11, 0, 0, DateTimeKind.Unspecified),
                imageUniqueId: "p2-shared-id-b",
                originalStem: "dup"));
            var failures = new List<RatingWriteFailure>();
            main.RatingWriteFailedDetailed += failures.Add;

            var outcome = await main.SetRatingWithResultAsync(jpg, 5);
            c.Equal("同 stem 冲突身份拒绝写共享侧车", RatingWriteOutcome.RolledBack, outcome);
            c.True("共享侧车身份冲突有明确失败原因",
                failures.Count == 1 &&
                failures[0].Reason?.Contains(Strings.Reason.SharedSidecarIdentityConflict, StringComparison.Ordinal) == true,
                failures.FirstOrDefault()?.Reason ?? "无失败事件");
            c.Bytes("身份冲突共享侧车零修改", conflictSidecarBytes, await File.ReadAllBytesAsync(conflictSidecar));
        }
    }

    private static async Task CheckCombinedFileDatabaseOutcomeAsync(Checks c, string root)
    {
        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);

        // 1) 文件 NoChange + 数据库值变化 → 组合结果仍为 Applied。
        var noChangeDir = CreateSubDir(root, "p2-combo-nochange");
        var noChangeRaw = CopyFixture("Fixtures/raw/A7C01489.ARW", noChangeDir, "same.ARW");
        await XmpRatingStoreFactory.Create(new LocalFileRef(noChangeRaw)).WriteAsync(1, safeMode: true);
        var noChangeOriginal = await File.ReadAllBytesAsync(noChangeRaw);
        var noChangeProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(noChangeRaw));
        var noChangeAsset = await PhotoLibraryDatabase.ResolveAssetAsync(noChangeProbe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(noChangeAsset.AssetId!, 2, RatingOriginKind.Manual);
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = true;
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(noChangeDir));
            var file = main.FolderVM.AllFiles.Single();
            c.True("NoChange 前置读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && file.RatingSources.Count > 0, 5000));
            await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
            c.Equal("前置数据库值 2", 2, file.DatabaseRating?.Value);

            var outcome = await main.SetRatingWithResultAsync(file, 1);
            c.Equal("文件 NoChange + DB 变更组合结果为 Applied", RatingWriteOutcome.Applied, outcome);
            c.Bytes("文件 NoChange 不改磁盘字节", noChangeOriginal, await File.ReadAllBytesAsync(noChangeRaw));
            c.Equal("数据库已更新为 1", 1, (await PhotoLibraryDatabase.GetRatingAsync(noChangeAsset.AssetId!))?.Value);
            c.Equal("写后展示为 1", 1, file.Rating);
            c.True("写后冲突解除", !file.HasRatingConflict);
        }

        // 2) 文件成功 + 数据库失败（缺身份）：磁盘生效且提示失败，旧 DB 值冲突保持可见。
        var failDir = CreateSubDir(root, "p2-combo-dbfail");
        var jpgPath = Path.Combine(failDir, "nodb.jpg");
        await File.WriteAllBytesAsync(jpgPath, MinimalJpeg(MinimalPacket(3)));
        using (var main = TestPlatform.CreateMainViewModel())
        {
            main.Settings.EnableRatingDatabase = true;
            var notices = new List<string>();
            var failures = new List<RatingWriteFailure>();
            main.RatingNotice += notices.Add;
            main.RatingWriteFailedDetailed += failures.Add;
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(failDir));
            var file = main.FolderVM.AllFiles.Single();
            c.True("DB 失败前置读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && file.RatingSources.Count > 0, 5000));
            file.ApplyDatabaseRating(
                new XmpRatingSnapshot(XmpRatingState.Rated, 5, XmpRatingSource.Database), notify: true);
            c.True("前置旧 DB 值与磁盘不同构成冲突", file.HasRatingConflict);

            var outcome = await main.SetRatingWithResultAsync(file, 4);
            c.Equal("文件成功但数据库失败仍返回 Applied", RatingWriteOutcome.Applied, outcome);
            c.Equal("磁盘内嵌评分已生效为 4", 4,
                (await XmpRatingStoreFactory.Create(new LocalFileRef(jpgPath)).ReadAsync()).Value);
            c.True("数据库同步失败给出可读提示",
                notices.Any(note => note.Contains(Strings.Action.SyncRatingDatabase, StringComparison.Ordinal)),
                string.Join(" | ", notices));
            c.Equal("库同步失败不触发写入失败弹窗", 0, failures.Count);
            c.Equal("库保留旧值 5", 5, file.DatabaseRating?.Value);
            c.Equal("写后磁盘展示为 4", 4, file.Rating);
            c.True("库旧值仍在参与集合中保持冲突可见", file.HasRatingConflict);
        }
    }

    private static async Task CheckNoRedundantSidecarAsync(Checks c, string root)
    {
        var dir = CreateSubDir(root, "p2-no-redundant");
        var jpgPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", dir, "pair.jpg");
        var heifPath = CopyFixture("Fixtures/heif/color-srgb.heic", dir, "pair.hif");
        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
        var representative = main.FolderVM.AllFiles.Single(file => file.Name == "pair.jpg");
        c.True("同名成员读取就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && representative.RatingSources.Count > 0, 5000));

        var outcome = await main.SetRatingWithResultAsync(representative, 5);
        c.Equal("全部成员均可内嵌写回时写入成功", RatingWriteOutcome.Applied, outcome);
        c.True("不凭空新建冗余 .xmp sidecar", !File.Exists(Path.Combine(dir, "pair.xmp")));
        c.Equal("JPG 内嵌写后为 5",
            5, (await XmpRatingStoreFactory.Create(new LocalFileRef(jpgPath)).ReadAsync()).Value);
        c.Equal("HEIF 内嵌写后为 5",
            5, (await XmpRatingStoreFactory.Create(new LocalFileRef(heifPath)).ReadAsync()).Value);
        c.True("全部内嵌一致无冲突", !representative.HasRatingConflict);
    }

    private static async Task CheckSyncExecutorSidecarReplaceAndCommitFailureSourceSetChangeAsync(Checks c, string root)
    {
        // 1) RatingSyncExecutor 对缺 xmp:Rating 的 ACR19 外部侧车自动切换 EXIF-03 受控 XML 原子替换。
        var syncDir = CreateSubDir(root, "p2-sync-acr-replace");
        var stdDir = CreateSubDir(root, "p2-sync-acr-std");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", syncDir, "shot.ARW");
        var stdPath = CopyFixture("Fixtures/raw/A7C01489.ARW", stdDir, "shot.ARW");
        await XmpRatingStoreFactory.Create(new LocalFileRef(stdPath)).WriteAsync(5, safeMode: true);
        // 基于真实 ACR19 侧车移除 xmp:Rating，构造缺 Rating 且无原位改写槽位的外部侧车。
        string acrXml = await File.ReadAllTextAsync(ResolveRepoFile(AcrFixture), Encoding.UTF8);
        acrXml = System.Text.RegularExpressions.Regex.Replace(acrXml, @"\s+xmp:Rating=""[^""]*""", string.Empty);
        var acrPath = Path.Combine(syncDir, "shot.xmp");
        await File.WriteAllTextAsync(acrPath, acrXml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        byte[] acrBefore = await File.ReadAllBytesAsync(acrPath);
        var stdRef = new LocalFolderRef(stdDir);
        var dstRef = new LocalFolderRef(syncDir);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([stdRef, dstRef]);
        var stdCol = workspace.AllColumns.Single(col =>
            col.Kind == RatingSyncColumnKind.EmbeddedFormat
            && workspace.Scopes.Single(s => s.Id == col.ScopeId).Folder?.StorageId == stdRef.StorageId);
        var xmpCol = workspace.AllColumns.Single(col =>
            col.Kind == RatingSyncColumnKind.SidecarXmp
            && workspace.Scopes.Single(s => s.Id == col.ScopeId).Folder?.StorageId == dstRef.StorageId);

        var syncPlan = RatingSyncPlanner.BuildPlan(
            workspace,
            new RatingSyncPlanOptions(
                stdCol.Id,
                new HashSet<string>(StringComparer.Ordinal) { xmpCol.Id },
                RatingSyncConflictPolicy.OverwriteTarget,
                AllowCreateSidecar: false));
        var syncResult = await RatingSyncExecutor.ExecuteAsync(syncPlan, safeMode: true);
        c.Equal("同步执行器受控替换缺 Rating 侧车成功数 1", 1, syncResult.SucceededCount);
        c.Equal("同步执行器失败数 0", 0, syncResult.FailedCount);
        var afterSidecar = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(acrPath));
        c.Equal("同步受控替换后侧车星级为 5", 5, afterSidecar.Snapshot.Value);
        byte[] acrAfter = await File.ReadAllBytesAsync(acrPath);
        c.True("同步受控替换后保持 ACR 调色节点完整",
            XmpDevelopEditor.VerifySidecarRatingPacket(acrBefore, acrAfter, 5).Succeeded);
        _ = rawPath;

        // 2) RatingService 提交阶段失败且期间外部新增侧车：即使已写目标回滚，结果也必须报 Partial 而非 RolledBack。
        var partialDir = CreateSubDir(root, "p2-commit-fail-added-sidecar");
        var jpgA = CopyFixture("Fixtures/jpeg/color-srgb.jpg", partialDir, "pair.jpg");
        var heifA = CopyFixture("Fixtures/heif/color-srgb.heic", partialDir, "pair.hif");
        var extraSidecar = Path.Combine(partialDir, "pair.xmp");
        var imgJpg = new ImageFile(new LocalFileRef(jpgA));
        var imgHeif = new ImageFile(new LocalFileRef(heifA));
        var rules = new[]
        {
            new PhotoFormatRule("jpg", "JPG", [".jpg"]),
            new PhotoFormatRule("heif", "HEIF", [".hif"]),
        };
        var group = PhotoGroupMap.Build([imgJpg, imgHeif], true, rules)
            .GroupFor(imgJpg)!;
        var service = new RatingService
        {
            BeforeFirstCommitForTest = () =>
            {
                // 首个目标提交前删除第二目标触发提交失败，同时在目录中外部新增一个 .xmp 侧车。
                File.Delete(heifA);
                File.WriteAllBytes(extraSidecar, SidecarPacket(2));
                return Task.CompletedTask;
            },
        };
        var result = await service.SetRatingAsync(group, 4, safeMode: true);
        c.Equal("提交失败期间外部新增侧车必须报告 Partial", RatingWriteOutcome.Partial, result.Outcome);
    }

    // ---------------------------------------------------------------- 工具

    private static readonly byte[] PlainPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAFUlEQVR42mNsaGhgwAaYGHCAwSkBADAXAZDUexXGAAAAAElFTkSuQmCC");

    private static void SetOnlySources(SettingsViewModel settings, params string[] sourceIds)
    {
        foreach (var item in settings.RatingSources)
            item.IsEnabled = sourceIds.Contains(item.Id, StringComparer.Ordinal);
    }

    private static string CreateSubDir(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyFixture(string fixture, string dir, string fileName)
    {
        var destination = Path.Combine(dir, fileName);
        File.Copy(fixture, destination, overwrite: true);
        return destination;
    }

    private static string ResolveRepoFile(string relative)
    {
        if (File.Exists(relative)) return relative;
        var baseDir = AppContext.BaseDirectory;
        for (var current = new DirectoryInfo(baseDir); current != null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("缺少验收夹具", relative);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(15).ConfigureAwait(false);
        }

        return condition();
    }

    private static void SetReadOnly(string path, bool readOnly)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, readOnly ? FileAttributes.ReadOnly : FileAttributes.Normal);
            return;
        }

        File.SetUnixFileMode(path,
            readOnly ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static byte[] SidecarPacket(int rating) => MinimalPacket(rating);

    private static byte[] MinimalPacket(int rating)
    {
        string text = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"" + rating + "\" />"
            + "</rdf:RDF></x:xmpmeta>"
            + new string(' ', 4096);
        return Encoding.UTF8.GetBytes(text);
    }

    private static byte[] MinimalJpeg(byte[] packet)
    {
        var identifier = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        var length = packet.Length + identifier.Length + 2;
        return new byte[] { 255, 216, 255, 225, (byte)(length >> 8), (byte)length }
            .Concat(identifier).Concat(packet).Concat(new byte[] { 255, 217 }).ToArray();
    }

    private static List<string> TableDigests(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var crs = XNamespace.Get(CrsNamespace);
        return doc.Descendants()
            .SelectMany(element => element.Attributes()
                .Where(attribute => attribute.Name.Namespace == crs &&
                    attribute.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal))
                .Select(attribute => attribute.Name.LocalName + "=" +
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attribute.Value)))))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();
    }

    private static List<string> CrsAttributes(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var crs = XNamespace.Get(CrsNamespace);
        return doc.Descendants()
            .SelectMany(element => element.Attributes())
            .Where(attribute => attribute.Name.Namespace == crs)
            .Select(attribute => attribute.Name.LocalName + "=" + attribute.Value)
            .ToList();
    }

    private static List<string> CrsElements(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var crs = XNamespace.Get(CrsNamespace);
        return doc.Descendants()
            .Where(element => element.Name.Namespace == crs)
            .Select(element => element.Name.LocalName + "=" + element.Value)
            .ToList();
    }

    private static int CountChangedBytes(byte[] left, byte[] right)
    {
        if (left.Length != right.Length) return -1;
        int changed = 0;
        for (int index = 0; index < left.Length; index++)
        {
            if (left[index] != right[index]) changed++;
        }

        return changed;
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) =>
            Task.FromResult(func());
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
    }

    private sealed class FakeProtocolFileRef : IFileRef, IPrefetchedMetadataProvider
    {
        private readonly IFileRef _inner;
        private readonly PrefetchedPhotoMetadata _metadata;

        public FakeProtocolFileRef(IFileRef inner, string name, PrefetchedPhotoMetadata metadata)
        {
            _inner = inner;
            Name = name;
            _metadata = metadata;
            StorageId = StorageItemId.FromProvider("ptp-test", name);
            Capabilities = new StorageCapabilities
            {
                RandomAccessWrite = StorageCapability.Unsupported,
                AtomicReplace = StorageCapability.Unsupported,
                CreateChild = StorageCapability.Unsupported,
                Delete = StorageCapability.Unsupported,
            };
        }

        public string Name { get; }
        public Uri Path => _inner.Path;
        public StorageItemId StorageId { get; }
        public StorageCapabilities Capabilities { get; }
        public StorageProfile Profile => StorageProfile.RemoteProtocol;
        public string? TryGetLocalPath() => null;

        public PrefetchedPhotoMetadata? TryGetPrefetchedMetadata() => _metadata;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IFolderRef?>(null);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode,
            CancellationToken cancellationToken = default) =>
            throw StorageException.NotSeekable();

        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default) =>
            throw new StorageException(StorageError.Unsupported, "只读协议源不支持写入");

        public Task DeleteAsync(CancellationToken cancellationToken = default) =>
            throw new StorageException(StorageError.Unsupported, "只读协议源不支持删除");
    }
}
