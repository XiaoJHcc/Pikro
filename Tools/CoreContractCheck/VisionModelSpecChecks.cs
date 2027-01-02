using PhotoViewer.Core.Memory;
#if PHOTOVIEWER_DINO
using System.Linq;
using Microsoft.ML.OnnxRuntime.Tensors;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Imaging;
#endif

namespace CoreContractCheck;

/// <summary>
/// 视觉模型规格契约：分版类型边界、分数标定曲线、FP16/FP32 patch 编解码、
/// 动态网格 PCA/Cosine、无 patch 模型退化、外挂 dev-models 规格解析与非活跃模型清库。
/// </summary>
internal static class VisionModelSpecChecks
{
    private static readonly string[] VisionTypes =
    [
        "PhotoViewer.Core.AI.VisionModelSpec",
        "PhotoViewer.Core.AI.ScoreCalibration",
        "PhotoViewer.Core.AI.IVisionEmbeddingEngine",
        "PhotoViewer.Core.AI.OnnxVisionEmbeddingEngine",
        "PhotoViewer.Core.AI.VisionModelRegistry",
    ];

#if PHOTOVIEWER_DINO
    private const int GridWidth = 16;
    private const int GridHeight = 16;
    private const int FeatureDim = 384;
    private const int TokenCount = GridWidth * GridHeight;
    private const double MappingTolerance = 1e-12;
#endif

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("视觉模型规格分版边界");
        var assembly = typeof(MemoryGovernor).Assembly;
        foreach (var name in VisionTypes)
        {
#if PHOTOVIEWER_DINO
            c.True($"AI 版共享程序集包含 {name}", assembly.GetType(name, throwOnError: false) is not null);
#else
            c.True($"标准版共享程序集排除 {name}", assembly.GetType(name, throwOnError: false) is null);
#endif
        }

#if PHOTOVIEWER_DINO
        try
        {
            RunScoreCalibrationChecks(c);
            RunPatchCodecChecks(c);
            RunPatchHeatmapChecks(c);
            RunAnalysisComputerChecks(c);
            RunUint8TensorChecks(c);
            await RunClsOnlyDegradationChecksAsync(c).ConfigureAwait(false);
            RunDevModelSpecChecks(c, root);
            await RunPruneInactiveModelsChecksAsync(c).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            c.Fail("视觉模型规格契约用例执行", "未处理的异常：" + exception);
        }
#endif
    }

#if PHOTOVIEWER_DINO
    private static void RunScoreCalibrationChecks(Checks c)
    {
        c.Section("默认视觉模型规格（DINOv3 @ 256 FP16 存储）");
        var defaultSpec = VisionModelRegistry.DefaultSpec;
        c.Equal("默认视觉模型 ModelId 为 dinov3_vits16_fp16w_256_v1",
            "dinov3_vits16_fp16w_256_v1", defaultSpec.ModelId);
        c.Equal("默认视觉模型资源为 models/dinov3_vits16_256.onnx",
            "models/dinov3_vits16_256.onnx", defaultSpec.AssetPath);
        c.Equal("默认视觉模型输入尺寸为 256", 256, defaultSpec.InputSize);
        c.Equal("默认视觉模型网格为 16×16", (16, 16), (defaultSpec.PatchGridWidth, defaultSpec.PatchGridHeight));
        c.Equal("默认视觉模型输入编码为 Uint8Rgb", VisionInputEncoding.Uint8Rgb, defaultSpec.InputEncoding);
        c.Equal("默认视觉模型 patch 存库精度为 Float16", PatchStoragePrecision.Float16, defaultSpec.PatchPrecision);
        c.True("默认视觉模型携带 17 点单调分数标定曲线",
            defaultSpec.Calibration.IsPiecewiseLinear && defaultSpec.Calibration.Knots.Count == 17,
            $"IsPiecewiseLinear={defaultSpec.Calibration.IsPiecewiseLinear}, Knots={defaultSpec.Calibration.Knots.Count}");
        c.True("历史 518 回退预设完整保留",
            VisionModelSpec.DinoV3VitS518.InputSize == 518
            && VisionModelSpec.DinoV3VitS518.PatchGridWidth == 32
            && VisionModelSpec.DinoV3VitS518.ModelId == DinoModelResources.Legacy518ModelId);

        c.Section("ScoreCalibration 分数标定曲线");
        var linear = ScoreCalibration.DefaultLinear;
        c.True("DefaultLinear：非分段线性且无控制点",
            !linear.IsPiecewiseLinear && linear.Knots.Count == 0,
            $"IsPiecewiseLinear={linear.IsPiecewiseLinear}, Knots={linear.Knots.Count}");
        c.True("DefaultLinear：-1 → 0", Near(linear.Map(-1.0), 0.0), linear.Map(-1.0).ToString("R"));
        c.True("DefaultLinear：0 → 0.5", Near(linear.Map(0.0), 0.5), linear.Map(0.0).ToString("R"));
        c.True("DefaultLinear：1 → 1", Near(linear.Map(1.0), 1.0), linear.Map(1.0).ToString("R"));
        c.True("DefaultLinear：超界夹取到 [0, 1]",
            linear.Map(-2.5) == 0.0 && linear.Map(2.5) == 1.0,
            $"-2.5→{linear.Map(-2.5)}, 2.5→{linear.Map(2.5)}");

        var knots = new (double, double)[] { (0.2, 0.50), (0.6, 0.85), (0.9, 0.98) };
        var calibration = ScoreCalibration.FromKnots(knots);
        c.True("FromKnots：曲线类型与控制点完整保留",
            calibration.IsPiecewiseLinear && calibration.Knots.Count == 3
            && calibration.Knots[0] == knots[0]
            && calibration.Knots[1] == knots[1]
            && calibration.Knots[2] == knots[2],
            $"Knots={string.Join(", ", calibration.Knots)}");
        c.True("FromKnots：低端端点夹取", Near(calibration.Map(0.0), 0.50), calibration.Map(0.0).ToString("R"));
        c.True("FromKnots：高端端点夹取", Near(calibration.Map(1.0), 0.98), calibration.Map(1.0).ToString("R"));
        c.True("FromKnots：控制点精确命中",
            Near(calibration.Map(0.2), 0.50)
            && Near(calibration.Map(0.6), 0.85)
            && Near(calibration.Map(0.9), 0.98),
            $"0.2→{calibration.Map(0.2)}, 0.6→{calibration.Map(0.6)}, 0.9→{calibration.Map(0.9)}");

        var interpolationSamples = new (double Raw, double Expected)[]
        {
            (0.3, 0.5875),
            (0.4, 0.675),
            (0.75, 0.915),
            (0.85, 0.85 + (0.25 / 0.30) * 0.13),
        };
        foreach (var (raw, expected) in interpolationSamples)
        {
            double actual = calibration.Map(raw);
            c.True($"FromKnots：原始余弦 {raw:0.00} 分段线性插值误差 < 1e-9",
                Math.Abs(actual - expected) < 1e-9,
                $"期望 {expected:0.###############}，实际 {actual:0.###############}");
        }

        c.True("SimilarityService.CalibrateCosine 与标定曲线一致",
            interpolationSamples.All(sample =>
                Math.Abs(
                    SimilarityService.CalibrateCosine(sample.Raw, calibration)
                    - calibration.Map(sample.Raw)) < MappingTolerance)
            && Math.Abs(SimilarityService.CalibrateCosine(0.0, calibration) - calibration.Map(0.0)) < MappingTolerance
            && Math.Abs(SimilarityService.CalibrateCosine(1.0, calibration) - calibration.Map(1.0)) < MappingTolerance,
            "标定入口映射结果不一致");

        c.ThrowsExact<ArgumentException>("FromKnots：空控制点抛 ArgumentException",
            () => ScoreCalibration.FromKnots(Array.Empty<(double, double)>()));
        c.ThrowsExact<ArgumentException>("FromKnots：单个控制点抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (0.5, 0.5) }));
        c.ThrowsExact<ArgumentException>("FromKnots：原始余弦相等（非严格递增）抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (0.2, 0.5), (0.2, 0.6) }));
        c.ThrowsExact<ArgumentException>("FromKnots：原始余弦递减抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (0.6, 0.5), (0.2, 0.6) }));
        c.ThrowsExact<ArgumentException>("FromKnots：标定输出递减抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (0.2, 0.6), (0.6, 0.5) }));
        c.ThrowsExact<ArgumentOutOfRangeException>("FromKnots：标定输出越界（> 1）抛 ArgumentOutOfRangeException",
            () => ScoreCalibration.FromKnots(new[] { (0.2, 0.5), (0.6, 1.2) }));
        c.ThrowsExact<ArgumentOutOfRangeException>("FromKnots：标定输出越界（< 0）抛 ArgumentOutOfRangeException",
            () => ScoreCalibration.FromKnots(new[] { (0.2, -0.1), (0.6, 0.5) }));
        c.ThrowsExact<ArgumentException>("FromKnots：原始余弦 NaN 抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (double.NaN, 0.5), (0.6, 0.8) }));
        c.ThrowsExact<ArgumentException>("FromKnots：标定输出 NaN 抛 ArgumentException",
            () => ScoreCalibration.FromKnots(new[] { (0.2, 0.5), (0.6, double.NaN) }));
    }

    private static void RunPatchCodecChecks(Checks c)
    {
        c.Section("FP16 与 FP32 patch 编解码");
        float[] tokens = CreateTokens();
        int elementCount = TokenCount * FeatureDim;
        c.Equal("合成 patch 数组元素数为 16×16×384", elementCount, tokens.Length);

        byte[] fp16Blob = VisionModelSpec.EncodePatches(tokens, PatchStoragePrecision.Float16);
        byte[] fp32Blob = VisionModelSpec.EncodePatches(tokens, PatchStoragePrecision.Float32);
        c.Equal("FP16 patch 编码长度为 16×16×384×2 = 196608 字节", 16 * 16 * 384 * 2, fp16Blob.Length);
        c.Equal("FP32 patch 编码长度为 16×16×384×4 = 393216 字节", 16 * 16 * 384 * 4, fp32Blob.Length);
        c.Equal("FP16 编码体积恰为 FP32 一半", fp32Blob.Length / 2, fp16Blob.Length);

        var fp16Spec = VisionModelSpec.DinoV3VitS256Fp16;
        float[]? decodedFp16 = fp16Spec.DecodePatches(fp16Blob);
        c.True("DinoV3VitS256Fp16.DecodePatches：返回完整 16×16×384 数组",
            decodedFp16 is { Length: var decodedLength } && decodedLength == elementCount,
            decodedFp16 is null ? "null" : $"长度 {decodedFp16.Length}");
        if (decodedFp16 is not null)
        {
            double maxError = 0;
            for (int i = 0; i < tokens.Length; i++)
            {
                double error = Math.Abs(decodedFp16[i] - tokens[i]);
                if (error > maxError) maxError = error;
            }
            c.True("DinoV3VitS256Fp16.DecodePatches：FP16 往返误差 ≤ 1e-2",
                maxError <= 1e-2, $"最大误差 {maxError:R}");
        }

        var fp32Spec = fp16Spec with { PatchPrecision = PatchStoragePrecision.Float32 };
        float[]? decodedFp32 = fp32Spec.DecodePatches(fp32Blob);
        bool fp32Exact = decodedFp32 is { Length: var fp32Length } && fp32Length == elementCount;
        if (fp32Exact && decodedFp32 is not null)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                if (decodedFp32[i] != tokens[i])
                {
                    fp32Exact = false;
                    break;
                }
            }
        }
        c.True("FP32 patch 编解码无损往返", fp32Exact);

        c.True("DecodePatches：FP16 截断返回 null",
            fp16Spec.DecodePatches(fp16Blob.AsSpan(0, fp16Blob.Length - 2)) is null);
        c.True("DecodePatches：FP16 多余字节返回 null",
            fp16Spec.DecodePatches(new byte[fp16Blob.Length + 2]) is null);
        c.True("DecodePatches：FP16 空输入返回 null",
            fp16Spec.DecodePatches(ReadOnlySpan<byte>.Empty) is null);
        c.True("DecodePatches：FP32 规格收到 FP16 长度返回 null",
            fp32Spec.DecodePatches(fp16Blob) is null);
    }

    private static void RunPatchHeatmapChecks(Checks c)
    {
        c.Section("动态网格 PCA / Cosine");
        float[] tokens = CreateTokens();

        float[] pca = PatchHeatmap.ComputePcaRgb(tokens, GridWidth, GridHeight, FeatureDim);
        c.Equal("ComputePcaRgb：输出 16×16×3", TokenCount * 3, pca.Length);
        bool pcaInRange = pca.All(value => !float.IsNaN(value) && value >= 0f && value <= 1f);
        c.True("ComputePcaRgb：所有通道值位于 [0, 1]", pcaInRange,
            pcaInRange ? string.Empty : $"min={pca.Min():R}, max={pca.Max():R}");

        float[] cosine = PatchHeatmap.ComputeRefCosine(tokens, GridWidth, GridHeight, FeatureDim, 3, 12);
        c.Equal("ComputeRefCosine：输出 16×16", TokenCount, cosine.Length);
        int refIndex = 12 * GridWidth + 3;
        c.Equal("ComputeRefCosine：自参考点 (3, 12) 等于 1.0f", 1.0f, cosine[refIndex]);
        c.ThrowsExact<ArgumentOutOfRangeException>("ComputeRefCosine：x = 16 越界抛 ArgumentOutOfRangeException",
            () => PatchHeatmap.ComputeRefCosine(tokens, GridWidth, GridHeight, FeatureDim, GridWidth, 0));
        c.ThrowsExact<ArgumentOutOfRangeException>("ComputeRefCosine：y = 16 越界抛 ArgumentOutOfRangeException",
            () => PatchHeatmap.ComputeRefCosine(tokens, GridWidth, GridHeight, FeatureDim, 0, GridHeight));
    }

    private static void RunAnalysisComputerChecks(Checks c)
    {
        c.Section("AnalysisComputer 动态网格派生");
        float[] tokens = CreateTokens();
        var entry = AnalysisComputer.Compute(new AnalysisDataReader.Result
        {
            Patches = tokens,
            PatchGridWidth = GridWidth,
            PatchGridHeight = GridHeight,
            PatchFeatureDim = FeatureDim,
        });
        try
        {
            c.Equal("AnalysisComputer：Entry.PatchGridWidth = 16", GridWidth, entry.PatchGridWidth);
            c.Equal("AnalysisComputer：Entry.PatchGridHeight = 16", GridHeight, entry.PatchGridHeight);
            c.Equal("AnalysisComputer：Entry.PatchFeatureDim = 384", FeatureDim, entry.PatchFeatureDim);
            c.True("AnalysisComputer：Entry 保留 patch tokens",
                entry.HasPatches && ReferenceEquals(entry.Patches, tokens));
            c.True("AnalysisComputer：PcaBmp 像素尺寸为 16×16",
                entry.PcaBmp is { Width: GridWidth, Height: GridHeight },
                entry.PcaBmp is { } pca ? $"{pca.Width}×{pca.Height}" : "null");
            c.True("AnalysisComputer：CenterCosineBmp 像素尺寸为 16×16",
                entry.CenterCosineBmp is { Width: GridWidth, Height: GridHeight },
                entry.CenterCosineBmp is { } cos ? $"{cos.Width}×{cos.Height}" : "null");
        }
        finally
        {
            entry.PcaBmp?.Dispose();
            entry.CenterCosineBmp?.Dispose();
        }
    }

    private static void RunUint8TensorChecks(Checks c)
    {
        c.Section("uint8 NCHW RGB 张量排布");
        const int width = 2;
        const int height = 2;
        var pixels = new byte[width * height * 4];
        WriteBgra(pixels, 0, 10, 20, 30);
        WriteBgra(pixels, 1, 40, 50, 60);
        WriteBgra(pixels, 2, 70, 80, 90);
        WriteBgra(pixels, 3, 100, 110, 120);

        using var image = new DecodedImage(pixels, width, height, width * 4, PixelEncoding.Bgra32);
        DenseTensor<byte> tensor = OnnxVisionEmbeddingEngine.BuildUint8Tensor(image, width, 3);
        c.True("BuildUint8Tensor：张量形状为 [1, 3, 2, 2]",
            tensor.Dimensions.Length == 4
            && tensor.Dimensions[0] == 1
            && tensor.Dimensions[1] == 3
            && tensor.Dimensions[2] == 2
            && tensor.Dimensions[3] == 2,
            string.Join("×", tensor.Dimensions.ToArray()));

        var buffer = tensor.Buffer.Span;
        c.True("BuildUint8Tensor：NCHW 按 RGB 通道排布且像素位置一致",
            buffer.Length == 12
            && buffer[0] == 30 && buffer[1] == 60 && buffer[2] == 90 && buffer[3] == 120
            && buffer[4] == 20 && buffer[5] == 50 && buffer[6] == 80 && buffer[7] == 110
            && buffer[8] == 10 && buffer[9] == 40 && buffer[10] == 70 && buffer[11] == 100,
            $"实际 [{string.Join(",", buffer.ToArray())}]");
    }

    private static async Task RunClsOnlyDegradationChecksAsync(Checks c)
    {
        c.Section("无 patch（CLS-only）模型优雅退化");
        var clsOnlySpec = VisionModelSpec.DinoV3VitS256Fp16 with
        {
            ModelId = "vision_cls_only_check_v1",
            PatchOutputName = null,
            PatchGridWidth = 0,
            PatchGridHeight = 0,
        };
        c.True("CLS-only 规格：HasPatches 为 false", !clsOnlySpec.HasPatches);
        c.Equal("CLS-only 规格：PatchTokenCount 为 0", 0, clsOnlySpec.PatchTokenCount);
        c.True("CLS-only 规格：DecodePatches 返回 null",
            clsOnlySpec.DecodePatches(new byte[8]) is null);

        var (noPatchInput, noPatchFingerprint) = CreateFingerprint("vision-cls-only-missing-patch");
        var (patchInput, patchFingerprint) = CreateFingerprint("vision-cls-only-ignored-patch");
        byte[] existingPatchBlob = VisionModelSpec.EncodePatches(
            new float[TokenCount * FeatureDim], PatchStoragePrecision.Float16);
        try
        {
            c.True("CLS-only 预置 CLS 行",
                await PhotoDatabase.WriteIndexedAsync(
                    noPatchInput, noPatchFingerprint, clsOnlySpec.ModelId,
                    new byte[] { 1, 2, 3, 4 }, null, null, null).ConfigureAwait(false));
            c.True("CLS-only 预置既有 patch 行",
                await PhotoDatabase.WriteIndexedAsync(
                    patchInput, patchFingerprint, clsOnlySpec.ModelId,
                    null, existingPatchBlob, null, null).ConfigureAwait(false));

            IVisionEmbeddingEngine originalEngine = VisionModelRegistry.ActiveEngine;
            VisionModelSpec originalSpec = VisionModelRegistry.ActiveSpec;
            var fakeEngine = new ClsOnlyFakeEngine(clsOnlySpec);
            using (VisionModelRegistry.SwapForTest(fakeEngine))
            {
                c.True("SwapForTest：活跃引擎与规格切到 CLS-only 假引擎",
                    ReferenceEquals(VisionModelRegistry.ActiveEngine, fakeEngine)
                    && ReferenceEquals(VisionModelRegistry.ActiveSpec, clsOnlySpec));

                MissingParts missing = await FolderFeatureIndexer
                    .EvaluateMissingPartsAsync(noPatchFingerprint).ConfigureAwait(false);
                c.True("CLS-only：FolderFeatureIndexer.EvaluateMissingPartsAsync 返回 NeedPatches == false",
                    !missing.NeedPatches, $"实际 NeedPatches={missing.NeedPatches}");
                c.True("CLS-only：已写入 CLS 时 NeedCls == false",
                    !missing.NeedCls, $"实际 NeedCls={missing.NeedCls}");

                AnalysisDataReader.Result read = await AnalysisDataReader
                    .ReadByFingerprintAsync(patchFingerprint, CancellationToken.None).ConfigureAwait(false);
                c.True("CLS-only：AnalysisDataReader.ReadByFingerprintAsync 返回 Patches == null",
                    read.Patches is null,
                    read.Patches is null ? string.Empty : $"长度 {read.Patches.Length}");
                c.True("CLS-only：读库结果网格尺寸与维度均为 0",
                    read.PatchGridWidth == 0 && read.PatchGridHeight == 0 && read.PatchFeatureDim == 0,
                    $"{read.PatchGridWidth}×{read.PatchGridHeight}×{read.PatchFeatureDim}");
            }

            c.True("SwapForTest 释放后恢复原活跃引擎",
                ReferenceEquals(VisionModelRegistry.ActiveEngine, originalEngine)
                && ReferenceEquals(VisionModelRegistry.ActiveSpec, originalSpec));
        }
        finally
        {
            await DeleteFingerprintRowsAsync(noPatchFingerprint).ConfigureAwait(false);
            await DeleteFingerprintRowsAsync(patchFingerprint).ConfigureAwait(false);
        }
    }

    private static void RunDevModelSpecChecks(Checks c, string root)
    {
        c.Section("外挂 dev-models 视觉模型规格解析");
        string baseDirectory = Path.Combine(root, "vision-model-spec");
        Directory.CreateDirectory(baseDirectory);

        string emptyDirectory = Path.Combine(baseDirectory, "empty");
        Directory.CreateDirectory(emptyDirectory);
        c.True("TryLoadFromDirectory：空目录返回 null",
            VisionModelSpec.TryLoadFromDirectory(emptyDirectory) is null);

        string validDirectory = Path.Combine(baseDirectory, "valid");
        Directory.CreateDirectory(validDirectory);
        const string onnxFile = "model.onnx";
        byte[] placeholderModel = [0x4F, 0x4E, 0x4E, 0x58, 0x01, 0x02];
        File.WriteAllBytes(Path.Combine(validDirectory, onnxFile), placeholderModel);
        File.WriteAllText(Path.Combine(validDirectory, "spec.json"), """
            {
              "modelId": "dinov3_dev_test_256_v1",
              "onnxFile": "model.onnx",
              "inputSize": 256,
              "featureDim": 384,
              "patchGridWidth": 16,
              "patchGridHeight": 16,
              "inputName": "pixel_values",
              "clsOutputName": "cls_embedding",
              "patchOutputName": "patch_tokens",
              "inputEncoding": "uint8",
              "normalizeMean": [0.5, 0.4, 0.3],
              "normalizeStd": [0.25, 0.2, 0.3],
              "patchPrecision": "float16",
              "decodeShortSide": 300,
              "allowAccelerator": false,
              "intraOpThreads": 3,
              "sessionWorkspaceBytes": 67108864,
              "scoreCalibration": [[0.2, 0.50], [0.6, 0.85], [0.9, 0.98]]
            }
            """);

        VisionModelSpec? spec = VisionModelSpec.TryLoadFromDirectory(validDirectory);
        c.True("TryLoadFromDirectory：有效规格目录返回非空", spec is not null);
        if (spec is not null)
        {
            c.Equal("解析 modelId", "dinov3_dev_test_256_v1", spec.ModelId);
            c.Equal("解析 onnxFile / AssetPath", onnxFile, spec.AssetPath);
            c.Equal("解析 ExternalFilePath 为绝对路径",
                Path.GetFullPath(Path.Combine(validDirectory, onnxFile)), spec.ExternalFilePath);
            c.Equal("解析 inputSize", 256, spec.InputSize);
            c.Equal("解析 featureDim", 384, spec.FeatureDim);
            c.Equal("解析 patchGridWidth", 16, spec.PatchGridWidth);
            c.Equal("解析 patchGridHeight", 16, spec.PatchGridHeight);
            c.Equal("解析 inputName", "pixel_values", spec.InputName);
            c.Equal("解析 clsOutputName", "cls_embedding", spec.ClsOutputName);
            c.Equal("解析 patchOutputName", "patch_tokens", spec.PatchOutputName);
            c.Equal("解析 inputEncoding = uint8", VisionInputEncoding.Uint8Rgb, spec.InputEncoding);
            c.True("解析 normalizeMean",
                spec.NormalizeMean is { Length: 3 } mean
                && mean[0] == 0.5f && mean[1] == 0.4f && mean[2] == 0.3f,
                spec.NormalizeMean is null ? "null" : string.Join(",", spec.NormalizeMean));
            c.True("解析 normalizeStd",
                spec.NormalizeStd is { Length: 3 } std
                && std[0] == 0.25f && std[1] == 0.2f && std[2] == 0.3f,
                spec.NormalizeStd is null ? "null" : string.Join(",", spec.NormalizeStd));
            c.Equal("解析 patchPrecision = float16", PatchStoragePrecision.Float16, spec.PatchPrecision);
            c.True("解析 scoreCalibration 控制点与分段线性映射",
                spec.Calibration.IsPiecewiseLinear
                && spec.Calibration.Knots.Count == 3
                && spec.Calibration.Knots[0] == (0.2, 0.50)
                && spec.Calibration.Knots[1] == (0.6, 0.85)
                && spec.Calibration.Knots[2] == (0.9, 0.98)
                && Math.Abs(spec.Calibration.Map(0.4) - 0.675) < 1e-9,
                $"Knots={string.Join(", ", spec.Calibration.Knots)}");
            c.Equal("解析 decodeShortSide", 300, spec.DecodeShortSide);
            c.Equal("解析 sessionWorkspaceBytes", 67108864L, spec.SessionWorkspaceBytes);
            c.True("解析 allowAccelerator = false",
                !spec.BackendPolicy.AllowAccelerator && spec.BackendPolicy.CustomizeOptions is null);
            c.Equal("解析 intraOpThreads", 3, spec.BackendPolicy.IntraOpThreads);
            c.True("解析 patch 网格与 token 数",
                spec.HasPatches && spec.PatchTokenCount == 256
                && spec.ExpectedPatchElementCount == 256 * 384);
            using Stream? modelStream = spec.OpenModelStream();
            c.True("OpenModelStream 读取外挂占位模型",
                modelStream is not null && modelStream.Length == placeholderModel.Length);
        }

        string missingDirectory = Path.Combine(baseDirectory, "missing-onnx");
        Directory.CreateDirectory(missingDirectory);
        File.WriteAllText(Path.Combine(missingDirectory, "spec.json"), """
            {
              "modelId": "missing_model",
              "onnxFile": "missing.onnx",
              "inputSize": 256,
              "featureDim": 384,
              "inputEncoding": "uint8",
              "patchPrecision": "float16"
            }
            """);
        c.ThrowsExact<FileNotFoundException>("TryLoadFromDirectory：缺失 .onnx 文件抛 FileNotFoundException",
            () => VisionModelSpec.TryLoadFromDirectory(missingDirectory));

        string invalidDirectory = Path.Combine(baseDirectory, "invalid-encoding");
        Directory.CreateDirectory(invalidDirectory);
        File.WriteAllBytes(Path.Combine(invalidDirectory, "model.onnx"), placeholderModel);
        File.WriteAllText(Path.Combine(invalidDirectory, "spec.json"), """
            {
              "modelId": "invalid_encoding_model",
              "onnxFile": "model.onnx",
              "inputSize": 256,
              "featureDim": 384,
              "inputEncoding": "rgb24"
            }
            """);
        c.ThrowsExact<InvalidDataException>("TryLoadFromDirectory：非法 inputEncoding 抛 InvalidDataException",
            () => VisionModelSpec.TryLoadFromDirectory(invalidDirectory));
    }

    private static async Task RunPruneInactiveModelsChecksAsync(Checks c)
    {
        c.Section("按活跃 model_id 清理历史视觉特征");
        const string oldModelId = "model_old_v1";
        const string activeModelId = "model_active_v2";
        var (input, fingerprint) = CreateFingerprint(
            "vision-prune-inactive-models",
            new DateTime(2026, 7, 2, 8, 30, 0, DateTimeKind.Unspecified));
        byte[] oldCls = [1, 2, 3, 4];
        byte[] oldPatch = [5, 6, 7, 8];
        byte[] activeCls = [11, 12, 13, 14];
        byte[] activePatch = [15, 16, 17, 18];
        try
        {
            c.True("清理前写入旧模型 CLS 与 patch",
                await PhotoDatabase.WriteIndexedAsync(
                    input, fingerprint, oldModelId, oldCls, oldPatch, null, null).ConfigureAwait(false));
            c.True("清理前写入活跃模型 CLS 与 patch",
                await PhotoDatabase.WriteIndexedAsync(
                    input, fingerprint, activeModelId, activeCls, activePatch, null, null).ConfigureAwait(false));

            int deleted = await PhotoDatabase
                .PruneInactiveVisionModelsAsync(activeModelId).ConfigureAwait(false);
            c.True("PruneInactiveVisionModelsAsync 返回删除行数 ≥ 2",
                deleted >= 2, $"实际删除 {deleted} 行");

            c.True("旧模型 CLS 行已删除",
                await PhotoDatabase.ReadFeatureAsync(fingerprint, oldModelId).ConfigureAwait(false) is null);
            c.True("旧模型 patch 行已删除",
                await PhotoDatabase.ReadPatchesAsync(fingerprint, oldModelId).ConfigureAwait(false) is null);
            byte[]? retainedCls = await PhotoDatabase
                .ReadFeatureAsync(fingerprint, activeModelId).ConfigureAwait(false);
            byte[]? retainedPatch = await PhotoDatabase
                .ReadPatchesAsync(fingerprint, activeModelId).ConfigureAwait(false);
            c.True("活跃模型 CLS 完整保留",
                retainedCls is not null && retainedCls.AsSpan().SequenceEqual(activeCls),
                retainedCls is null ? "null" : string.Join(",", retainedCls));
            c.True("活跃模型 patch 完整保留",
                retainedPatch is not null && retainedPatch.AsSpan().SequenceEqual(activePatch),
                retainedPatch is null ? "null" : string.Join(",", retainedPatch));
            c.True("清理后 photos 表记录仍存在",
                await PhotoDatabase.GetAsync(fingerprint).ConfigureAwait(false) is not null);

            // 验证 VisionModelRegistry.PruneInactiveModelsIfNeededAsync：
            // 1) 外挂调试模型跳过自动清理，保护正式库；
            // 2) 正式内置模型执行一次并按 model_id 去重。
            c.True("补写旧 518 模型行供外挂保护验证",
                await PhotoDatabase.WriteIndexedAsync(
                    input, fingerprint, DinoModelResources.Legacy518ModelId, oldCls, oldPatch, null, null).ConfigureAwait(false));
            var externalSpec = VisionModelSpec.DinoV3VitS256Fp16 with
            {
                ModelId = "dev_external_vision_v1",
                ExternalFilePath = Path.Combine(Path.GetTempPath(), "dummy-external-vision.onnx"),
            };
            using (VisionModelRegistry.SwapForTest(new OnnxVisionEmbeddingEngine(externalSpec)))
            {
                VisionModelRegistry.ResetPruneStateForTest();
                int skipped = await VisionModelRegistry.PruneInactiveModelsIfNeededAsync().ConfigureAwait(false);
                c.Equal("外挂调试模型跳过非活跃特征自动清理", 0, skipped);
                c.True("外挂模式下旧 518 CLS 完整保留",
                    await PhotoDatabase.ReadFeatureAsync(fingerprint, DinoModelResources.Legacy518ModelId).ConfigureAwait(false) is not null);
            }

            VisionModelRegistry.ResetPruneStateForTest();
            int autoPruned = await VisionModelRegistry.PruneInactiveModelsIfNeededAsync().ConfigureAwait(false);
            c.True("正式内置模型自动清理旧 518 行", autoPruned >= 2, $"autoPruned={autoPruned}");
            c.True("自动清理后旧 518 CLS 行消失",
                await PhotoDatabase.ReadFeatureAsync(fingerprint, DinoModelResources.Legacy518ModelId).ConfigureAwait(false) is null);
            int deduped = await VisionModelRegistry.PruneInactiveModelsIfNeededAsync().ConfigureAwait(false);
            c.Equal("同一活跃模型二次调用自动去重返回 0", 0, deduped);
        }
        finally
        {
            VisionModelRegistry.ResetPruneStateForTest();
            await DeleteFingerprintRowsAsync(fingerprint).ConfigureAwait(false);
        }
    }

    private static float[] CreateTokens()
    {
        var tokens = new float[TokenCount * FeatureDim];
        for (int token = 0; token < TokenCount; token++)
        {
            int offset = token * FeatureDim;
            for (int dim = 0; dim < FeatureDim; dim++)
            {
                tokens[offset + dim] = MathF.Sin((token * 17 + dim * 13) * 0.017f) * 1.5f
                    + MathF.Cos((token * 5 + dim * 29) * 0.031f) * 0.5f;
            }
        }
        return tokens;
    }

    private static void WriteBgra(byte[] pixels, int pixelIndex, byte b, byte g, byte r, byte a = 255)
    {
        int offset = pixelIndex * 4;
        pixels[offset] = b;
        pixels[offset + 1] = g;
        pixels[offset + 2] = r;
        pixels[offset + 3] = a;
    }

    private static (PhotoFingerprintInput Input, string Fingerprint) CreateFingerprint(
        string stem,
        DateTime? captureTime = null)
    {
        var input = new PhotoFingerprintInput
        {
            FilenameNoExt = stem,
            CaptureTime = captureTime ?? new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Unspecified),
            CaptureSubSec = "123",
        };
        return (input, PhotoFingerprint.Compute(input));
    }

    private static async Task DeleteFingerprintRowsAsync(string fingerprint)
    {
        await using var connection = PhotoDatabase.OpenConnection();
        foreach (string sql in new[]
        {
            "DELETE FROM photo_patches WHERE fingerprint = $fp;",
            "DELETE FROM photo_features WHERE fingerprint = $fp;",
            "DELETE FROM photos WHERE fingerprint = $fp;",
        })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$fp", fingerprint);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private static bool Near(double actual, double expected, double tolerance = MappingTolerance)
        => Math.Abs(actual - expected) <= tolerance;

    private sealed class ClsOnlyFakeEngine(VisionModelSpec spec) : IVisionEmbeddingEngine
    {
        public VisionModelSpec Spec { get; } = spec;

        public bool UsesGpuExecutionProvider => false;

        public void ConfigureModelOverride(byte[]? modelBytes)
        {
        }

        public void UnloadSession()
        {
        }

        public Task PrepareBatchSessionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public IDisposable EnterBatchSessionScope() => EmptyScope.Instance;

        public DecodedImage RenderInputImage(DecodedImage source) => source;

        public Task<VisionEmbeddingOutput> ExtractAsync(
            DecodedImage image,
            bool includePatches,
            bool background = false,
            CancellationToken ct = default)
            => throw new NotSupportedException("CLS-only 契约用例不触发推理");

        private sealed class EmptyScope : IDisposable
        {
            public static EmptyScope Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }
#endif
}
