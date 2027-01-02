using System.Buffers.Binary;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Imaging;

namespace CoreContractCheck;

/// <summary>
/// 1:1 模糊/抖动分析统一契约自检（AI-01 / AI-02 / AI-06 / DATA-02 / DATA-04）：
/// 覆盖 BLR1 编解码、规范像素尺度采样与纯平区域剪枝、经典纯 C# 引擎（S1′）清晰/运动/散焦区分、
/// 派生判定器（含 2θ 全局方向一致性与失焦徽标开关）、四态热力图以及 photo_blur 纵表多引擎隔离与清库。
/// 标准版与 AI 版共用全部用例。
/// </summary>
internal static class BlurAnalysisChecks
{
    public static async Task RunAsync(Checks c)
    {
        c.Section("1:1 模糊/抖动分析契约（BLR1 / 采样 / S1′ / 判定 / photo_blur）");

        RunCodecChecks(c);
        RunSamplerChecks(c);
        await RunClassicalAnalyzerChecksAsync(c).ConfigureAwait(false);
        RunVerdictAndHeatmapChecks(c);
        await RunDatabaseIsolationChecksAsync(c).ConfigureAwait(false);
        await RunBackendSwitchingChecksAsync(c).ConfigureAwait(false);
    }

    private static void RunCodecChecks(Checks c)
    {
        const int gw = 5, gh = 4;
        var data = new float[gw * gh * BlurAnalysisResult.ChannelsPerCell];
        for (int i = 0; i < gw * gh; i++)
        {
            int o = i * BlurAnalysisResult.ChannelsPerCell;
            data[o + BlurAnalysisResult.ChannelSharp] = 0.7f;
            data[o + BlurAnalysisResult.ChannelMotion] = 0.2f;
            data[o + BlurAnalysisResult.ChannelDefocus] = 0.1f;
            data[o + BlurAnalysisResult.ChannelCos2Theta] = 0.5f;
            data[o + BlurAnalysisResult.ChannelSin2Theta] = -0.5f;
            data[o + BlurAnalysisResult.ChannelLogExtent] = 1.25f;
            data[o + BlurAnalysisResult.ChannelValidWeight] = i % 3 == 0 ? 0f : 0.85f;
        }

        var original = new BlurAnalysisResult(gw, gh, 256, 0.625f, data, flags: 7u);
        byte[] encoded = original.Encode();
        c.Equal("BLR1 编码字节数等于头 + 格数×7×4",
            BlurAnalysisResult.HeaderBytes + data.Length * sizeof(float), encoded.Length);

        var decoded = BlurAnalysisResult.Decode(encoded);
        c.True("BLR1 往返解码成功", decoded != null);
        if (decoded != null)
        {
            c.Equal("BLR1 往返 GridWidth", gw, decoded.GridWidth);
            c.Equal("BLR1 往返 GridHeight", gh, decoded.GridHeight);
            c.Equal("BLR1 往返 PatchSize", 256, decoded.PatchSize);
            c.Equal("BLR1 往返 CanonicalScale", 0.625f, decoded.CanonicalScale);
            c.Equal("BLR1 往返 Flags", 7u, decoded.Flags);
            c.True("BLR1 逐浮点无损往返", decoded.Data.AsSpan().SequenceEqual(data));
        }

        // 畸形载荷拒绝
        c.True("BLR1 拒绝过短字节", BlurAnalysisResult.Decode(encoded.AsSpan(0, 12)) == null);
        var badMagic = encoded.ToArray();
        badMagic[0] ^= 0xFF;
        c.True("BLR1 拒绝错误魔数", BlurAnalysisResult.Decode(badMagic) == null);

        var badVersion = encoded.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(badVersion.AsSpan(4, 2), 99);
        c.True("BLR1 拒绝未知格式版本", BlurAnalysisResult.Decode(badVersion) == null);

        var badScale = encoded.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(badScale.AsSpan(20, 4), float.NaN);
        c.True("BLR1 拒绝 NaN 规范尺度", BlurAnalysisResult.Decode(badScale) == null);

        c.True("BLR1 拒绝截断正文", BlurAnalysisResult.Decode(encoded.AsSpan(0, encoded.Length - 4)) == null);
    }

    private static void RunSamplerChecks(Checks c)
    {
        // 纯蓝天（平滑渐变低动态范围）全部剪枝
        using var flatSky = CreateImage(512, 384, static (x, y) =>
            ((byte)(120 + (y & 7)), (byte)(170 + (y & 7)), (byte)220));
        var skyBatch = BlurPatchSampler.Sample(flatSky);
        c.Equal("纯平天空有效块全部剪枝", 0, skyBatch.ValidPatches.Count);
        c.Equal("≤6000 px 图规范尺度保持 1.0", 1f, skyBatch.CanonicalScale);

        // 纹理图产出有效块，独立拥有 uint8 RGB 像素数组
        using var textured = CreateSharpPattern(768, 512);
        var batch = BlurPatchSampler.Sample(textured);
        c.True("纹理图产出至少 4 个有效 256×256 块", batch.ValidPatches.Count >= 4,
            $"实际 {batch.ValidPatches.Count}");
        c.True("每块字节数为 256×256×3 且 ValidWeight > 0",
            batch.ValidPatches.All(p => p.RgbBytes.Length == 256 * 256 * 3 && p.ValidWeight > 0f));

        // 高像素机身用逐像素色阶，验证各列的起点和连续性。
        using var wide = CreateImage(7008, 192, static (x, y) =>
            ((byte)(x % 251), (byte)(y * 13 % 239), (byte)((x + y) % 241)));
        var native = BlurPatchSampler.Sample(wide, new BlurSamplerOptions(160, 12, int.MaxValue));
        c.Equal("原生采样不缩小高像素图", 1f, native.CanonicalScale);
        c.Equal("原生采样遵循模型网格", 12, native.GridWidth);
        c.True("原生采样没有跳像素", native.ValidPatches.Count == 12 &&
            native.ValidPatches.All(p => Enumerable.Range(0, 160).All(
                x => p.RgbBytes[x * 3] == (p.GridX * 584 + 212 + x) % 251)));

        // 超过规范像素尺度上限时按比例缩小
        var scaledBatch = BlurPatchSampler.Sample(textured,
            new BlurSamplerOptions(PatchSize: 256, LongEdgeGrid: 6, CanonicalMaxLongEdge: 512));
        c.True("超过规范长边上限时 CanonicalScale < 1",
            scaledBatch.CanonicalScale < 1f && MathF.Abs(scaledBatch.CanonicalScale - (512f / 768f)) < 1e-4f,
            $"scale={scaledBatch.CanonicalScale}");
    }

    private static async Task RunClassicalAnalyzerChecksAsync(Checks c)
    {
        var analyzer = new ClassicalBlurAnalyzer();
        c.Equal("默认经典引擎 ID 为 s1_classical_v1", "s1_classical_v1", analyzer.Descriptor.EngineId);
        c.True("经典引擎非神经网络", !analyzer.Descriptor.IsNeural);

        using var sharp = CreateSharpPattern(512, 512);
        using var defocus = BoxBlur(sharp, radiusX: 7, radiusY: 7, passes: 3);
        using var motion = BoxBlur(sharp, radiusX: 16, radiusY: 0, passes: 2);

        var sharpRes = await analyzer.AnalyzeAsync(BlurPatchSampler.Sample(sharp)).ConfigureAwait(false);
        var defocusRes = await analyzer.AnalyzeAsync(BlurPatchSampler.Sample(defocus)).ConfigureAwait(false);
        var motionRes = await analyzer.AnalyzeAsync(BlurPatchSampler.Sample(motion)).ConfigureAwait(false);

        var sharpEval = BlurVerdictEvaluator.Evaluate(sharpRes);
        var defocusEval = BlurVerdictEvaluator.Evaluate(defocusRes);
        var motionEval = BlurVerdictEvaluator.Evaluate(motionRes);

        c.True("S1′：清晰图三类概率之和归一化为 1",
            MathF.Abs((sharpEval.SharpScore + sharpEval.MotionScore + sharpEval.DefocusScore) - 1f) < 1e-3f,
            $"sum={sharpEval.SharpScore + sharpEval.MotionScore + sharpEval.DefocusScore:0.####}");
        c.True("S1′：清晰图 SharpScore 明显高于散焦与运动模糊图",
            sharpEval.SharpScore > defocusEval.SharpScore + 0.10f
            && sharpEval.SharpScore > motionEval.SharpScore + 0.10f,
            $"sharp={sharpEval.SharpScore:0.00}, defocus={defocusEval.SharpScore:0.00}, motion={motionEval.SharpScore:0.00}");
        c.True("S1′：水平运动拖影的 MotionScore 高于各向同性散焦图",
            motionEval.MotionScore > defocusEval.MotionScore,
            $"motion={motionEval.MotionScore:0.00}, defocus={defocusEval.DefocusScore:0.00}");
        c.True("S1′：各向同性散焦的 DefocusScore 高于清晰图",
            defocusEval.DefocusScore > sharpEval.DefocusScore + 0.10f,
            $"defocus={defocusEval.DefocusScore:0.00}, sharp={sharpEval.DefocusScore:0.00}");
        c.True("S1′：全局一致水平拖影呈现高方向一致性",
            motionEval.GlobalDirectionConsistency >= 0.65f,
            $"consistency={motionEval.GlobalDirectionConsistency:0.00}");
    }

    private static void RunVerdictAndHeatmapChecks(Checks c)
    {
        // 1) 有效格过少 → Insufficient
        var empty = BuildResult(4, 3, (_, _) => new BlurCellRaw(0f, 0f, 0f, 0f, 0f, 0f, 0f));
        var emptyEval = BlurVerdictEvaluator.Evaluate(empty);
        c.Equal("无有效格判为 Insufficient", BlurVerdict.Insufficient, emptyEval.Verdict);
        c.True("Insufficient 不挂徽标", !emptyEval.FlagAsBlurred);

        // 2) 清晰画面 → Sharp
        var sharp = BuildResult(6, 4, (_, _) => new BlurCellRaw(0.85f, 0.08f, 0.07f, 0f, 0f, 0f, 0.9f));
        var sharpEval = BlurVerdictEvaluator.Evaluate(sharp);
        c.Equal("高清晰度判为 Sharp", BlurVerdict.Sharp, sharpEval.Verdict);
        c.True("Sharp 不挂徽标", !sharpEval.FlagAsBlurred);

        // 3) 全局方向一致的运动模糊 → MotionBlur
        var motion = BuildResult(6, 4, (_, _) => new BlurCellRaw(0.10f, 0.78f, 0.12f, 1f, 0f, 2f, 0.9f));
        var motionEval = BlurVerdictEvaluator.Evaluate(motion);
        c.Equal("全局一致运动判为 MotionBlur", BlurVerdict.MotionBlur, motionEval.Verdict);
        c.True("MotionBlur 挂徽标", motionEval.FlagAsBlurred);

        // 4) 风光慢门流水保护：半幅清晰静物 + 半幅方向杂乱运动 → Uncertain（不误判为手抖）
        var waterfall = BuildResult(6, 4, (gx, gy) =>
        {
            if (gy < 2) return new BlurCellRaw(0.75f, 0.15f, 0.10f, 0f, 0f, 0f, 0.8f);
            // 方向相反的 2θ 向量彼此抵消
            float cos2 = ((gx + gy) & 1) == 0 ? 1f : -1f;
            return new BlurCellRaw(0.05f, 0.85f, 0.10f, cos2, 0f, 2.2f, 1.0f);
        });
        var waterfallEval = BlurVerdictEvaluator.Evaluate(waterfall);
        c.Equal("慢门流水/局部杂乱运动受全局一致性保护不误判为 MotionBlur",
            BlurVerdict.Uncertain, waterfallEval.Verdict);
        c.True("慢门流水 Uncertain 不挂徽标", !waterfallEval.FlagAsBlurred);

        // 5) 失焦判定与 IncludeDefocusInBadge 单点开关
        var defocus = BuildResult(6, 4, (_, _) => new BlurCellRaw(0.12f, 0.14f, 0.74f, 0f, 0f, 1.5f, 0.9f));
        bool savedToggle = BlurVerdictEvaluator.IncludeDefocusInBadge;
        try
        {
            BlurVerdictEvaluator.IncludeDefocusInBadge = true;
            var defOn = BlurVerdictEvaluator.Evaluate(defocus);
            c.Equal("高散焦判为 Defocus", BlurVerdict.Defocus, defOn.Verdict);
            c.True("IncludeDefocusInBadge=true 时失焦挂徽标", defOn.FlagAsBlurred);

            BlurVerdictEvaluator.IncludeDefocusInBadge = false;
            var defOff = BlurVerdictEvaluator.Evaluate(defocus);
            c.Equal("关闭开关后判定仍为 Defocus", BlurVerdict.Defocus, defOff.Verdict);
            c.True("IncludeDefocusInBadge=false 时失焦不挂徽标", !defOff.FlagAsBlurred);
        }
        finally
        {
            BlurVerdictEvaluator.IncludeDefocusInBadge = savedToggle;
        }

        // 6) 四态热力图：无效格严格取 color.analysis.blur.invalid 令牌
        var mixed = BuildResult(2, 2, (gx, gy) => (gx, gy) switch
        {
            (0, 0) => new BlurCellRaw(0f, 0f, 0f, 0f, 0f, 0f, 0f),
            (1, 0) => new BlurCellRaw(1f, 0f, 0f, 0f, 0f, 0f, 1f),
            (0, 1) => new BlurCellRaw(0f, 1f, 0f, 1f, 0f, 2f, 1f),
            _ => new BlurCellRaw(0f, 0f, 1f, 0f, 0f, 2f, 1f),
        });
        using var sharpMap = BlurHeatmap.BuildSharpnessMap(mixed);
        using var blurMap = BlurHeatmap.BuildBlurMap(mixed);
        c.True("锐度与四态热力图尺寸等于网格尺寸",
            sharpMap.Width == 2 && sharpMap.Height == 2 && blurMap.Width == 2 && blurMap.Height == 2);
        c.Equal("无效格像素严格匹配 color.analysis.blur.invalid",
            DesignTokens.ColorAnalysisBlurInvalid, ReadArgb(blurMap, 0, 0));
        c.Equal("纯清晰格像素严格匹配 color.analysis.blur.sharp",
            DesignTokens.ColorAnalysisBlurSharp, ReadArgb(blurMap, 1, 0));
        c.Equal("纯运动格像素严格匹配 color.analysis.blur.motion",
            DesignTokens.ColorAnalysisBlurMotion, ReadArgb(blurMap, 0, 1));
        c.Equal("纯失焦格像素严格匹配 color.analysis.blur.defocus",
            DesignTokens.ColorAnalysisBlurDefocus, ReadArgb(blurMap, 1, 1));
    }

    private static async Task RunDatabaseIsolationChecksAsync(Checks c)
    {
        var input = new PhotoFingerprintInput
        {
            FilenameNoExt = "blur-isolation-test",
            CaptureTime = new DateTime(2026, 6, 15, 9, 30, 0, DateTimeKind.Unspecified),
            CaptureSubSec = "555",
        };
        string fp = PhotoFingerprint.Compute(input);
        var blobA = BuildResult(3, 2, (_, _) => new BlurCellRaw(0.9f, 0.05f, 0.05f, 0f, 0f, 0f, 0.9f)).Encode();
        var blobB = BuildResult(3, 2, (_, _) => new BlurCellRaw(0.1f, 0.8f, 0.1f, 1f, 0f, 2f, 0.9f)).Encode();

        const string engineA = "test_blur_engine_a";
        const string engineB = "test_blur_engine_b";

        c.True("写入引擎 A 成功",
            await PhotoDatabase.WriteSingleBlurAsync(input, fp, engineA, blobA, 600, 400).ConfigureAwait(false));
        c.True("写入引擎 B 成功",
            await PhotoDatabase.WriteSingleBlurAsync(input, fp, engineB, blobB, 600, 400).ConfigureAwait(false));

        var readA = await PhotoDatabase.ReadBlurAsync(fp, engineA).ConfigureAwait(false);
        var readB = await PhotoDatabase.ReadBlurAsync(fp, engineB).ConfigureAwait(false);
        c.True("photo_blur 多引擎隔离：A 与 B 各自完整可读、互不覆盖",
            readA is { } a && readB is { } b
            && a.Blob.AsSpan().SequenceEqual(blobA)
            && b.Blob.AsSpan().SequenceEqual(blobB),
            $"a={readA?.EngineId ?? "null"}, b={readB?.EngineId ?? "null"}");

        c.True("HasAnyBlurAsync 按引擎精确命中",
            await PhotoDatabase.HasAnyBlurAsync(engineA).ConfigureAwait(false)
            && !await PhotoDatabase.HasAnyBlurAsync("nonexistent_blur_engine").ConfigureAwait(false));

        var missingA = await PhotoDatabase.EvaluateMissingPartsForBlurAsync(fp, "unused_model", engineA).ConfigureAwait(false);
        var missingOther = await PhotoDatabase.EvaluateMissingPartsForBlurAsync(fp, "unused_model", "other_engine").ConfigureAwait(false);
        c.True("EvaluateMissingPartsForBlurAsync 按引擎判断缺失",
            !missingA.NeedCv && missingOther.NeedCv);

        int pruned = await PhotoDatabase.PruneInactiveBlurEnginesAsync(engineB).ConfigureAwait(false);
        c.True("PruneInactiveBlurEnginesAsync 清理非活跃引擎行", pruned >= 1, $"pruned={pruned}");
        c.True("清理后旧引擎 A 消失、活跃引擎 B 与 photos 行保留",
            await PhotoDatabase.ReadBlurAsync(fp, engineA).ConfigureAwait(false) == null
            && await PhotoDatabase.ReadBlurAsync(fp, engineB).ConfigureAwait(false) != null
            && await PhotoDatabase.GetAsync(fp).ConfigureAwait(false) != null);

        // 清理测试痕迹（仅删除测试用 engineB 与主行）
        await using var conn = PhotoDatabase.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM photos WHERE fingerprint = $fp;";
        cmd.Parameters.AddWithValue("$fp", fp);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        c.True("外键级联删除同步清除 photo_blur 行",
            await PhotoDatabase.ReadBlurAsync(fp, engineB).ConfigureAwait(false) == null);
    }

    private static async Task RunBackendSwitchingChecksAsync(Checks c)
    {
        c.Equal("默认模糊分析后端为保守稳定通道 LegacyCv",
            BlurAnalysisBackend.LegacyCv, BlurAnalyzerRegistry.ActiveBackend);
        c.True("默认 UsesLegacyCv 为 true", BlurAnalyzerRegistry.UsesLegacyCv);
        c.Equal("默认活跃引擎标识为 cv_grid_v5_contrast",
            CvGridResult.CurrentVersion, BlurAnalyzerRegistry.ActiveDescriptor.EngineId);

        using var sharp = CreateSharpPattern(512, 384);
        var cvGrid = await CvGridExtractor.ExtractAsync(sharp).ConfigureAwait(false);
        float diag = MathF.Sqrt(512f * 512f + 384f * 384f);
        var shakeField = CvHeatmap.BuildShakeField(cvGrid, diag);
        using var shakeHeatmap = CvHeatmap.BuildShakeHeatmap(shakeField);
        c.Equal("LegacyCv 抖动热力图宽为 32", CvGridResult.GridSize, shakeHeatmap.Width);
        c.Equal("LegacyCv 抖动热力图高为 32", CvGridResult.GridSize, shakeHeatmap.Height);

        var legacyEntry = AnalysisComputer.Compute(new AnalysisDataReader.Result
        {
            CvGrid = cvGrid,
            ImageWidth = 512,
            ImageHeight = 384,
        });
        c.True("LegacyCv 派生产出锐度与抖动热力图及刚体判定",
            legacyEntry.SharpnessBmp != null
            && legacyEntry.BlurBmp != null
            && legacyEntry.LegacyShakeVerdict.HasValue
            && legacyEntry.BlurEvaluation == null);

        // 切换至 PhotoBlur 通道并验证可无损回退至 LegacyCv，两表数据物理隔离
        var input = new PhotoFingerprintInput
        {
            FilenameNoExt = "blur-backend-switch-test",
            CaptureTime = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Unspecified),
            CaptureSubSec = "777",
        };
        string fp = PhotoFingerprint.Compute(input);
        var blurSample = BuildResult(3, 2, (_, _) => new BlurCellRaw(0.85f, 0.10f, 0.05f, 0f, 0f, 0f, 0.9f));
        try
        {
            c.True("写入 LegacyCv 网格行",
                await PhotoDatabase.WriteSingleCvAsync(input, fp, cvGrid.Encode(), cvGrid.Version, 512, 384).ConfigureAwait(false));
            c.True("写入 PhotoBlur 载荷行",
                await PhotoDatabase.WriteSingleBlurAsync(input, fp, ClassicalBlurAnalyzer.EngineDescriptor.EngineId, blurSample.Encode(), 512, 384).ConfigureAwait(false));

            var legacyRead = await AnalysisDataReader.ReadByFingerprintAsync(fp, CancellationToken.None).ConfigureAwait(false);
            c.True("LegacyCv 通道只读 photos.cv_grid，不混入 photo_blur",
                legacyRead.CvGrid != null && legacyRead.Blur == null);

            using (BlurAnalyzerRegistry.SwapForTest(new ClassicalBlurAnalyzer()))
            {
                c.Equal("切入 PhotoBlur 后 ActiveBackend 为 PhotoBlur",
                    BlurAnalysisBackend.PhotoBlur, BlurAnalyzerRegistry.ActiveBackend);
                c.True("切入 PhotoBlur 后 UsesLegacyCv 为 false", !BlurAnalyzerRegistry.UsesLegacyCv);
                c.Equal("切入 PhotoBlur 后引擎 ID 为 s1_classical_v1",
                    ClassicalBlurAnalyzer.EngineDescriptor.EngineId, BlurAnalyzerRegistry.ActiveDescriptor.EngineId);

                var modernRead = await AnalysisDataReader.ReadByFingerprintAsync(fp, CancellationToken.None).ConfigureAwait(false);
                c.True("PhotoBlur 通道只读 photo_blur，不混入 cv_grid",
                    modernRead.Blur != null && modernRead.CvGrid == null);
            }

            c.Equal("作用域释放后无损回退至 LegacyCv",
                BlurAnalysisBackend.LegacyCv, BlurAnalyzerRegistry.ActiveBackend);
            c.Equal("回退后活跃引擎标识恢复为 cv_grid_v5_contrast",
                CvGridResult.CurrentVersion, BlurAnalyzerRegistry.ActiveDescriptor.EngineId);
        }
        finally
        {
            await using var conn = PhotoDatabase.OpenConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM photos WHERE fingerprint = $fp;";
            cmd.Parameters.AddWithValue("$fp", fp);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private static BlurAnalysisResult BuildResult(int gw, int gh, Func<int, int, BlurCellRaw> factory)
    {
        var data = new float[gw * gh * BlurAnalysisResult.ChannelsPerCell];
        for (int gy = 0; gy < gh; gy++)
        {
            for (int gx = 0; gx < gw; gx++)
            {
                var cell = factory(gx, gy);
                int o = (gy * gw + gx) * BlurAnalysisResult.ChannelsPerCell;
                data[o + BlurAnalysisResult.ChannelSharp] = cell.SharpProb;
                data[o + BlurAnalysisResult.ChannelMotion] = cell.MotionProb;
                data[o + BlurAnalysisResult.ChannelDefocus] = cell.DefocusProb;
                data[o + BlurAnalysisResult.ChannelCos2Theta] = cell.Cos2Theta;
                data[o + BlurAnalysisResult.ChannelSin2Theta] = cell.Sin2Theta;
                data[o + BlurAnalysisResult.ChannelLogExtent] = cell.LogExtent;
                data[o + BlurAnalysisResult.ChannelValidWeight] = cell.ValidWeight;
            }
        }
        return new BlurAnalysisResult(gw, gh, 256, 1f, data);
    }

    private static uint ReadArgb(DecodedImage image, int x, int y)
    {
        int o = y * image.Stride + x * 4;
        byte b = image.Pixels[o + 0];
        byte g = image.Pixels[o + 1];
        byte r = image.Pixels[o + 2];
        byte a = image.Pixels[o + 3];
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static DecodedImage CreateImage(int width, int height, Func<int, int, (byte R, byte G, byte B)> pixel)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var (r, g, b) = pixel(x, y);
                int o = y * stride + x * 4;
                pixels[o + 0] = b;
                pixels[o + 1] = g;
                pixels[o + 2] = r;
                pixels[o + 3] = 255;
            }
        }
        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    /// <summary>含清晰多方向阶跃边与细节纹理的合成测试图（模拟建筑/风光锐利结构）。</summary>
    private static DecodedImage CreateSharpPattern(int width, int height)
        => CreateImage(width, height, static (x, y) =>
        {
            bool block = ((x / 16) + (y / 16)) % 2 == 0;
            bool fine = ((x / 3) ^ (y / 5)) % 3 == 0;
            int v = block ? (fine ? 235 : 190) : (fine ? 65 : 22);
            return ((byte)v, (byte)v, (byte)v);
        });

    /// <summary>可分离盒式滤波：radiusX==radiusY 模拟各向同性散焦，radiusX>>radiusY=0 模拟水平运动拖影。</summary>
    private static DecodedImage BoxBlur(DecodedImage src, int radiusX, int radiusY, int passes)
    {
        int w = src.Width, h = src.Height, stride = src.Stride;
        var cur = src.Pixels.ToArray();
        var tmp = new byte[cur.Length];

        for (int p = 0; p < passes; p++)
        {
            if (radiusX > 0)
            {
                int win = radiusX * 2 + 1;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int sr = 0, sg = 0, sb = 0;
                        for (int dx = -radiusX; dx <= radiusX; dx++)
                        {
                            int sx = Math.Clamp(x + dx, 0, w - 1);
                            int o = row + sx * 4;
                            sb += cur[o]; sg += cur[o + 1]; sr += cur[o + 2];
                        }
                        int d = row + x * 4;
                        tmp[d] = (byte)(sb / win);
                        tmp[d + 1] = (byte)(sg / win);
                        tmp[d + 2] = (byte)(sr / win);
                        tmp[d + 3] = 255;
                    }
                }
                (cur, tmp) = (tmp, cur);
            }

            if (radiusY > 0)
            {
                int win = radiusY * 2 + 1;
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int sr = 0, sg = 0, sb = 0;
                        for (int dy = -radiusY; dy <= radiusY; dy++)
                        {
                            int sy = Math.Clamp(y + dy, 0, h - 1);
                            int o = sy * stride + x * 4;
                            sb += cur[o]; sg += cur[o + 1]; sr += cur[o + 2];
                        }
                        int d = y * stride + x * 4;
                        tmp[d] = (byte)(sb / win);
                        tmp[d + 1] = (byte)(sg / win);
                        tmp[d + 2] = (byte)(sr / win);
                        tmp[d + 3] = 255;
                    }
                }
                (cur, tmp) = (tmp, cur);
            }
        }

        return new DecodedImage(cur, w, h, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }
}
