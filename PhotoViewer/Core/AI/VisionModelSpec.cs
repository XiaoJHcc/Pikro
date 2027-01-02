using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>视觉模型输入张量编码格式（AI-04 / AI-07）。</summary>
public enum VisionInputEncoding
{
    /// <summary>NCHW float32，已在主机侧完成 0..1 缩放与均值/方差归一化（兼容既有 DINO@518）。</summary>
    NormalizedFloat32 = 0,

    /// <summary>NCHW uint8 RGB，归一化内置于 ONNX 计算图内（主选轻量化导出规范）。</summary>
    Uint8Rgb = 1,
}

/// <summary>空间 patch token 持久化精度（AI-01）。</summary>
public enum PatchStoragePrecision
{
    /// <summary>IEEE 754 单精度小端（4 字节/元素）。</summary>
    Float32 = 0,

    /// <summary>IEEE 754 半精度小端（2 字节/元素，patch 存库体积减半）。</summary>
    Float16 = 1,
}

/// <summary>
/// 原始余弦相似度到统一 UI 分数区间 [0, 1] 的单调标定曲线（AI-04 / SIM-08）。
/// 保证更换模型或分辨率后，用户既有阈值（0.75–0.95，默认 0.85）与柱状条刻度保持语义一致。
/// </summary>
public sealed class ScoreCalibration
{
    private readonly (double RawCosine, double CalibratedScore)[]? _knots;

    private ScoreCalibration((double RawCosine, double CalibratedScore)[]? knots)
    {
        _knots = knots;
    }

    /// <summary>默认线性映射：<c>clamp((cos + 1) / 2, 0, 1)</c>。</summary>
    public static ScoreCalibration DefaultLinear { get; } = new(null);

    /// <summary>是否为分段线性标定曲线（否则为默认线性映射）。</summary>
    public bool IsPiecewiseLinear => _knots is { Length: >= 2 };

    /// <summary>只读控制点列表；默认线性映射返回空列表。</summary>
    public IReadOnlyList<(double RawCosine, double CalibratedScore)> Knots
        => _knots ?? Array.Empty<(double, double)>();

    /// <summary>
    /// 从严格递增的原始余弦控制点构造单调不减的分段线性标定曲线。
    /// </summary>
    public static ScoreCalibration FromKnots(IReadOnlyList<(double RawCosine, double CalibratedScore)> knots)
    {
        ArgumentNullException.ThrowIfNull(knots);
        if (knots.Count < 2)
            throw new ArgumentException("标定曲线至少需要 2 个控制点。", nameof(knots));

        var copy = new (double RawCosine, double CalibratedScore)[knots.Count];
        for (int i = 0; i < knots.Count; i++)
        {
            var (raw, cal) = knots[i];
            if (!double.IsFinite(raw) || !double.IsFinite(cal))
                throw new ArgumentException("标定控制点必须为有限数值。", nameof(knots));
            if (cal < 0.0 || cal > 1.0)
                throw new ArgumentOutOfRangeException(nameof(knots), "标定输出分数必须落在 [0, 1] 内。");
            if (i > 0)
            {
                if (raw <= copy[i - 1].RawCosine)
                    throw new ArgumentException("标定控制点的原始余弦必须严格递增。", nameof(knots));
                if (cal < copy[i - 1].CalibratedScore)
                    throw new ArgumentException("标定曲线输出必须单调不减。", nameof(knots));
            }
            copy[i] = (raw, cal);
        }

        return new ScoreCalibration(copy);
    }

    /// <summary>将原始余弦（通常在 [-1, 1]）映射为统一展示与阈值分数 [0, 1]。</summary>
    public double Map(double rawCosine)
    {
        if (!double.IsFinite(rawCosine)) return 0.0;
        if (_knots is not { Length: >= 2 } knots)
            return Math.Clamp((rawCosine + 1.0) * 0.5, 0.0, 1.0);

        if (rawCosine <= knots[0].RawCosine) return knots[0].CalibratedScore;
        int last = knots.Length - 1;
        if (rawCosine >= knots[last].RawCosine) return knots[last].CalibratedScore;

        // 控制点通常 2–32 个，线性扫描零分配且缓存友好。
        for (int i = 1; i < knots.Length; i++)
        {
            if (rawCosine <= knots[i].RawCosine)
            {
                var (x0, y0) = knots[i - 1];
                var (x1, y1) = knots[i];
                double t = (rawCosine - x0) / (x1 - x0);
                return Math.Clamp(y0 + t * (y1 - y0), 0.0, 1.0);
            }
        }

        return knots[last].CalibratedScore;
    }
}

/// <summary>
/// 视觉嵌入模型运行时规格对象（AI-04 / AI-07）：
/// 集中声明模型标识、资源路径、静态输入尺寸、特征维度、可选动态 patch 网格、存库精度与分数标定，
/// 消除共享核心对单一模型尺寸（518 / 384 / 32）的编译期硬编码。
/// </summary>
public sealed record VisionModelSpec(
    string ModelId,
    string AssetPath,
    int InputSize,
    int FeatureDim,
    int PatchGridWidth,
    int PatchGridHeight,
    string InputName,
    string ClsOutputName,
    string? PatchOutputName,
    VisionInputEncoding InputEncoding,
    float[]? NormalizeMean,
    float[]? NormalizeStd,
    PatchStoragePrecision PatchPrecision,
    ScoreCalibration Calibration,
    OnnxBackendPolicy BackendPolicy,
    int DecodeShortSide,
    long SessionWorkspaceBytes = 128L * 1024 * 1024,
    int InputChannels = 3,
    string? ExternalFilePath = null)
{
    /// <summary>历史 518 回退规格：DINOv3 ViT-S/16 @ 518（FP32，32×32 patch，线性余弦映射）。</summary>
    public static VisionModelSpec DinoV3VitS518 { get; } = new(
        ModelId: DinoModelResources.Legacy518ModelId,
        AssetPath: DinoModelResources.Legacy518ModelAssetPath,
        InputSize: 518,
        FeatureDim: DinoModelResources.FeatureDim,
        PatchGridWidth: 32,
        PatchGridHeight: 32,
        InputName: DinoModelResources.InputName,
        ClsOutputName: DinoModelResources.ClsOutputName,
        PatchOutputName: DinoModelResources.PatchOutputName,
        InputEncoding: VisionInputEncoding.NormalizedFloat32,
        NormalizeMean: DinoModelResources.NormalizeMean,
        NormalizeStd: DinoModelResources.NormalizeStd,
        PatchPrecision: PatchStoragePrecision.Float32,
        Calibration: ScoreCalibration.DefaultLinear,
        BackendPolicy: OnnxBackendPolicy.Default,
        DecodeShortSide: 560);

    /// <summary>
    /// 当前随包默认规格：DINOv3 ViT-S/16 @ 256（FP16 权重存储 + 图内 Cast FP32，uint8 图内归一化，
    /// 16×16 网格，FP16 patch 持久化，约 6.2 GMACs），携带由多目录标定拟合的 17 点保序回归分数标定曲线。
    /// </summary>
    public static VisionModelSpec DinoV3VitS256Fp16 { get; } = new(
        ModelId: DinoModelResources.ModelId,
        AssetPath: DinoModelResources.ModelAssetPath,
        InputSize: DinoModelResources.InputSize,
        FeatureDim: DinoModelResources.FeatureDim,
        PatchGridWidth: DinoModelResources.PatchGrid,
        PatchGridHeight: DinoModelResources.PatchGrid,
        InputName: DinoModelResources.InputName,
        ClsOutputName: DinoModelResources.ClsOutputName,
        PatchOutputName: DinoModelResources.PatchOutputName,
        InputEncoding: VisionInputEncoding.Uint8Rgb,
        NormalizeMean: null,
        NormalizeStd: null,
        PatchPrecision: PatchStoragePrecision.Float16,
        Calibration: ScoreCalibration.FromKnots([
            (-1.0, 0.0),
            (-0.04731, 0.48603),
            (0.0, 0.50293),
            (0.0527, 0.52588),
            (0.12403, 0.5538),
            (0.2, 0.58583),
            (0.23288, 0.60103),
            (0.35999, 0.66099),
            (0.4, 0.67634),
            (0.5, 0.73544),
            (0.6, 0.79063),
            (0.67661, 0.8371),
            (0.78, 0.89595),
            (0.83008, 0.9256),
            (0.91, 0.96404),
            (0.96, 0.98482),
            (1.0, 1.0),
        ]),
        BackendPolicy: OnnxBackendPolicy.Default,
        DecodeShortSide: 288,
        SessionWorkspaceBytes: 64L * 1024 * 1024);

    /// <summary>模型是否提供空间 patch 输出；false 时分析栏 PCA / Cosine 保持「未提取」。</summary>
    public bool HasPatches => !string.IsNullOrEmpty(PatchOutputName) && PatchGridWidth > 0 && PatchGridHeight > 0;

    /// <summary>patch token 总数（无 patch 时为 0）。</summary>
    public int PatchTokenCount => HasPatches ? PatchGridWidth * PatchGridHeight : 0;

    /// <summary>patch 张量总元素数（无 patch 时为 0）。</summary>
    public int ExpectedPatchElementCount => PatchTokenCount * FeatureDim;

    /// <summary>打开本规格对应的模型字节流（优先外挂文件，其次打包资源）。</summary>
    internal Stream? OpenModelStream()
    {
        if (!string.IsNullOrEmpty(ExternalFilePath))
            return File.Exists(ExternalFilePath) ? File.OpenRead(ExternalFilePath) : null;

        try
        {
            return AppResources.OpenAsset(AssetPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>按规格声明的精度将 patch token 数组编码为小端 BLOB（支持 Float32 与 Float16）。</summary>
    public static byte[] EncodePatches(ReadOnlySpan<float> patches, PatchStoragePrecision precision)
    {
        if (precision == PatchStoragePrecision.Float16)
        {
            var bytes = new byte[patches.Length * 2];
            for (int i = 0; i < patches.Length; i++)
                BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(i * 2, 2), (Half)patches[i]);
            return bytes;
        }

        var f32 = new byte[patches.Length * sizeof(float)];
        for (int i = 0; i < patches.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(f32.AsSpan(i * sizeof(float), sizeof(float)), patches[i]);
        return f32;
    }

    /// <summary>
    /// 按规格声明的网格、维度与存储精度解码 patch BLOB；字节长度不匹配或规格无 patch 时返回 null。
    /// </summary>
    public float[]? DecodePatches(ReadOnlySpan<byte> blob)
    {
        if (!HasPatches) return null;
        int total = ExpectedPatchElementCount;
        if (total <= 0) return null;

        if (PatchPrecision == PatchStoragePrecision.Float16)
        {
            if (blob.Length != total * 2) return null;
            var decoded = new float[total];
            for (int i = 0; i < total; i++)
                decoded[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(blob.Slice(i * 2, 2));
            return decoded;
        }

        if (blob.Length != total * sizeof(float)) return null;
        var result = new float[total];
        for (int i = 0; i < total; i++)
            result[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(i * sizeof(float), sizeof(float)));
        return result;
    }

    /// <summary>
    /// 从外挂目录读取 <c>spec.json</c> 及同目录 ONNX 文件构造 <see cref="VisionModelSpec"/>
    /// （供开发/验收在启动冻结前单次加载实验视觉模型；目录或文件缺失返回 null）。
    /// 手动解析 <see cref="JsonDocument"/>，保持 AOT 与裁剪安全。
    /// </summary>
    public static VisionModelSpec? TryLoadFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string specPath = Path.Combine(directory, "spec.json");
        if (!File.Exists(specPath)) return null;

        using var stream = File.OpenRead(specPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("dev-models/vision/spec.json 根节点必须为 JSON 对象。");

        string modelId = ReadRequiredString(root, "modelId");
        string onnxFile = ReadRequiredString(root, "onnxFile");
        string fullOnnxPath = Path.GetFullPath(Path.Combine(directory, onnxFile));
        if (!File.Exists(fullOnnxPath))
            throw new FileNotFoundException($"外挂视觉模型文件不存在：{fullOnnxPath}", fullOnnxPath);

        int inputSize = ReadRequiredPositiveInt(root, "inputSize");
        int featureDim = ReadRequiredPositiveInt(root, "featureDim");
        int patchGridW = ReadOptionalInt(root, "patchGridWidth", 0);
        int patchGridH = ReadOptionalInt(root, "patchGridHeight", patchGridW);
        string inputName = ReadOptionalString(root, "inputName") ?? "pixel_values";
        string clsOutputName = ReadOptionalString(root, "clsOutputName") ?? "cls_embedding";
        string? patchOutputName = ReadOptionalString(root, "patchOutputName");
        if (patchGridW <= 0 || patchGridH <= 0 || string.IsNullOrWhiteSpace(patchOutputName))
        {
            patchGridW = 0;
            patchGridH = 0;
            patchOutputName = null;
        }

        string encodingText = ReadOptionalString(root, "inputEncoding") ?? "uint8";
        var encoding = encodingText.Equals("float32", StringComparison.OrdinalIgnoreCase)
            ? VisionInputEncoding.NormalizedFloat32
            : encodingText.Equals("uint8", StringComparison.OrdinalIgnoreCase)
                ? VisionInputEncoding.Uint8Rgb
                : throw new InvalidDataException($"不支持的 inputEncoding：{encodingText}");

        float[]? mean = ReadOptionalFloatArray(root, "normalizeMean")
            ?? (encoding == VisionInputEncoding.NormalizedFloat32 ? DinoModelResources.NormalizeMean : null);
        float[]? std = ReadOptionalFloatArray(root, "normalizeStd")
            ?? (encoding == VisionInputEncoding.NormalizedFloat32 ? DinoModelResources.NormalizeStd : null);

        string precisionText = ReadOptionalString(root, "patchPrecision") ?? "float16";
        var precision = precisionText.Equals("float32", StringComparison.OrdinalIgnoreCase)
            ? PatchStoragePrecision.Float32
            : precisionText.Equals("float16", StringComparison.OrdinalIgnoreCase)
                ? PatchStoragePrecision.Float16
                : throw new InvalidDataException($"不支持的 patchPrecision：{precisionText}");

        bool allowAccelerator = ReadOptionalBool(root, "allowAccelerator", true);
        int? intraOpThreads = ReadOptionalNullablePositiveInt(root, "intraOpThreads");
        int decodeShortSide = ReadOptionalInt(root, "decodeShortSide", Math.Max(inputSize + 32, (int)Math.Ceiling(inputSize * 1.12)));
        long workspaceBytes = ReadOptionalLong(root, "sessionWorkspaceBytes", 128L * 1024 * 1024);

        var calibration = ScoreCalibration.DefaultLinear;
        if (root.TryGetProperty("scoreCalibration", out var calElem) && calElem.ValueKind == JsonValueKind.Array)
        {
            var knots = new List<(double, double)>(calElem.GetArrayLength());
            foreach (var pair in calElem.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2)
                    throw new InvalidDataException("scoreCalibration 每项必须是 [rawCosine, calibratedScore] 二元数组。");
                knots.Add((pair[0].GetDouble(), pair[1].GetDouble()));
            }
            if (knots.Count > 0)
                calibration = ScoreCalibration.FromKnots(knots);
        }

        return new VisionModelSpec(
            ModelId: modelId,
            AssetPath: onnxFile,
            InputSize: inputSize,
            FeatureDim: featureDim,
            PatchGridWidth: patchGridW,
            PatchGridHeight: patchGridH,
            InputName: inputName,
            ClsOutputName: clsOutputName,
            PatchOutputName: patchOutputName,
            InputEncoding: encoding,
            NormalizeMean: mean,
            NormalizeStd: std,
            PatchPrecision: precision,
            Calibration: calibration,
            BackendPolicy: new OnnxBackendPolicy(AllowAccelerator: allowAccelerator, IntraOpThreads: intraOpThreads),
            DecodeShortSide: decodeShortSide,
            SessionWorkspaceBytes: workspaceBytes,
            ExternalFilePath: fullOnnxPath);
    }

    private static string ReadRequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"spec.json 缺少必填字符串字段：{name}");
        string? value = elem.GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"spec.json 字段不能为空：{name}");
        return value.Trim();
    }

    private static string? ReadOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return null;
        if (elem.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"spec.json 字段应为字符串：{name}");
        string? value = elem.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int ReadRequiredPositiveInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || !elem.TryGetInt32(out int value) || value <= 0)
            throw new InvalidDataException($"spec.json 缺少正整数字段：{name}");
        return value;
    }

    private static int ReadOptionalInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return fallback;
        if (!elem.TryGetInt32(out int value))
            throw new InvalidDataException($"spec.json 字段应为整数：{name}");
        return value;
    }

    private static int? ReadOptionalNullablePositiveInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return null;
        if (!elem.TryGetInt32(out int value) || value <= 0)
            throw new InvalidDataException($"spec.json 字段应为正整数：{name}");
        return value;
    }

    private static long ReadOptionalLong(JsonElement root, string name, long fallback)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return fallback;
        if (!elem.TryGetInt64(out long value) || value < 0)
            throw new InvalidDataException($"spec.json 字段应为非负长整数：{name}");
        return value;
    }

    private static bool ReadOptionalBool(JsonElement root, string name, bool fallback)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return fallback;
        if (elem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"spec.json 字段应为布尔值：{name}");
        return elem.GetBoolean();
    }

    private static float[]? ReadOptionalFloatArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null) return null;
        if (elem.ValueKind != JsonValueKind.Array || elem.GetArrayLength() != 3)
            throw new InvalidDataException($"spec.json 字段应为长度为 3 的数值数组：{name}");
        return [elem[0].GetSingle(), elem[1].GetSingle(), elem[2].GetSingle()];
    }
}
