using System;
using System.IO;
using System.Text.Json;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 神经 1:1 模糊/抖动 ONNX 模型的运行时规格（AI-07）：
/// 强制静态固定 shape（<c>[BatchSize, 3, PatchSize, PatchSize]</c> uint8 输入，图内归一化 →
/// <c>[BatchSize, 6]</c> float32 输出 <c>[sharp, motion, defocus, cos2θ, sin2θ, log_extent]</c>）。
/// 仅 AI 版编译；开发/验收期可由 <c>dev-models/blur/spec.json</c> 外挂覆盖。
/// </summary>
public sealed record BlurModelSpec
{
    /// <summary>输出通道数：[sharp, motion, defocus, cos2θ, sin2θ, log_extent]。</summary>
    public const int OutputChannels = 6;

    /// <summary>默认神经模糊模型预设（供后续随包与统一协议参考）。</summary>
    public static BlurModelSpec DefaultNeuralV1 { get; } = new()
    {
        EngineId = "blur_net_v1",
        DisplayName = "BlurNet v1",
        ResourcePath = "Assets/blur_net_v1.onnx",
        BatchSize = 16,
        PatchSize = BlurPatchSampler.DefaultPatchSize,
        InputName = "input",
        OutputName = "output",
        OutputIsLogits = true,
        SessionWorkspaceBytes = 48L * 1024 * 1024,
    };

    /// <summary>持久化进 <c>photo_blur.engine_id</c> 的稳定版本标识。</summary>
    public required string EngineId { get; init; }

    /// <summary>诊断页展示用引擎名。</summary>
    public string DisplayName { get; init; } = "BlurNet";

    /// <summary>随包逻辑资源标识（<see cref="AppResources.OpenAsset"/>）；外挂模型可留空。</summary>
    public string ResourcePath { get; init; } = string.Empty;

    /// <summary>开发/验收期外挂模型磁盘路径；非空时优先于 <see cref="ResourcePath"/>。</summary>
    public string? ExternalFilePath { get; init; }

    /// <summary>静态固定批大小 <c>B_fixed</c>（1–64，满足 CoreML / DirectML 静态 shape 约束）。</summary>
    public int BatchSize { get; init; } = 16;

    /// <summary>静态固定局部块边长（像素，默认 256）。</summary>
    public int PatchSize { get; init; } = BlurPatchSampler.DefaultPatchSize;

    /// <summary>原生尺度模型保持逐像素采样，旧规格保留规范尺度。</summary>
    public bool NativePixels { get; init; }

    /// <summary>长边网格数，约束整图采样及推理开销。</summary>
    public int LongEdgeGrid { get; init; } = BlurPatchSampler.DefaultLongEdgeGrid;

    /// <summary>静态 uint8 NCHW 输入张量名。</summary>
    public string InputName { get; init; } = "input";

    /// <summary>静态 float32 输出张量名（shape <c>[BatchSize, 6]</c>）。</summary>
    public string OutputName { get; init; } = "output";

    /// <summary>前 3 通道是否为未归一化 logits（true 做数值稳定 softmax；false 按概率夹取归一）。</summary>
    public bool OutputIsLogits { get; init; } = true;

    /// <summary>会话工作区估算字节数（供 <c>MEM-05</c> 与批量准入使用）。</summary>
    public long SessionWorkspaceBytes { get; init; } = 48L * 1024 * 1024;

    /// <summary>该模型专属的加速与线程策略。</summary>
    public OnnxBackendPolicy? BackendPolicy { get; init; }

    /// <summary>转为运行期引擎描述。</summary>
    public BlurEngineDescriptor ToDescriptor() => new(EngineId, DisplayName, IsNeural: true);

    /// <summary>校验规格字段合法性。</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(EngineId))
            throw new InvalidDataException("BlurModelSpec.EngineId 不能为空。");
        if (BatchSize < 1 || BatchSize > 64)
            throw new InvalidDataException($"BlurModelSpec.BatchSize 必须位于 1..64，实际 {BatchSize}。");
        if (PatchSize < 32 || PatchSize > 1024)
            throw new InvalidDataException($"BlurModelSpec.PatchSize 必须位于 32..1024，实际 {PatchSize}。");
        if (LongEdgeGrid is < 4 or > 32)
            throw new InvalidDataException($"BlurModelSpec.LongEdgeGrid 必须位于 4..32，实际 {LongEdgeGrid}。");
        if (string.IsNullOrWhiteSpace(InputName))
            throw new InvalidDataException("BlurModelSpec.InputName 不能为空。");
        if (string.IsNullOrWhiteSpace(OutputName))
            throw new InvalidDataException("BlurModelSpec.OutputName 不能为空。");
        if (SessionWorkspaceBytes < 0)
            throw new InvalidDataException("BlurModelSpec.SessionWorkspaceBytes 不能为负。");
    }

    /// <summary>打开本规格对应的模型字节流（优先外挂磁盘路径，其次打包逻辑资源）。</summary>
    public Stream? OpenModelStream()
    {
        if (!string.IsNullOrWhiteSpace(ExternalFilePath))
            return File.Exists(ExternalFilePath) ? File.OpenRead(ExternalFilePath) : null;
        if (!string.IsNullOrWhiteSpace(ResourcePath))
            return AppResources.OpenAsset(ResourcePath);
        return null;
    }

    /// <summary>
    /// 从外挂目录解析 <c>spec.json</c> + <c>.onnx</c>（手动 <see cref="JsonDocument"/>，零反射、AOT 安全）。
    /// 目录或 <c>spec.json</c> 不存在返回 null；格式非法或模型文件缺失抛出异常。
    /// </summary>
    public static BlurModelSpec? TryLoadFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        string specPath = Path.Combine(directory, "spec.json");
        if (!File.Exists(specPath))
            return null;

        using var stream = File.OpenRead(specPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("blur spec.json 根节点必须为 JSON 对象。");

        // 判决语义不兼容时拒绝挂载，避免沿用同一 engine_id 误读已有结果。
        if (ReadOptionalBool(root, "hierarchicalPooling") == true)
            throw new InvalidDataException("blur spec.json 要求的分层聚合与当前判定器不兼容。");

        string engineId = ReadRequiredString(root, "engineId");
        string modelFile = ReadRequiredString(root, "modelFile");
        string modelPath = Path.IsPathRooted(modelFile) ? modelFile : Path.Combine(directory, modelFile);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"外挂模糊模型文件不存在：{modelPath}", modelPath);

        string displayName = ReadOptionalString(root, "displayName") ?? engineId;
        int batchSize = ReadOptionalInt(root, "batchSize") ?? 16;
        int patchSize = ReadOptionalInt(root, "patchSize") ?? BlurPatchSampler.DefaultPatchSize;
        string inputName = ReadOptionalString(root, "inputName") ?? "input";
        string outputName = ReadOptionalString(root, "outputName") ?? "output";
        bool outputIsLogits = ReadOptionalBool(root, "outputIsLogits") ?? true;
        long workspaceBytes = ReadOptionalLong(root, "workspaceBytes") ?? (48L * 1024 * 1024);

        OnnxBackendPolicy? backendPolicy = null;
        bool? allowAccel = ReadOptionalBool(root, "allowAccelerator");
        int? intraThreads = ReadOptionalInt(root, "intraOpThreads");
        if (allowAccel.HasValue || intraThreads.HasValue)
        {
            backendPolicy = new OnnxBackendPolicy(
                AllowAccelerator: allowAccel ?? true,
                IntraOpThreads: intraThreads);
        }

        var spec = new BlurModelSpec
        {
            EngineId = engineId,
            DisplayName = displayName,
            ExternalFilePath = modelPath,
            BatchSize = batchSize,
            PatchSize = patchSize,
            NativePixels = ReadOptionalBool(root, "nativePixels") ?? false,
            LongEdgeGrid = ReadOptionalInt(root, "longEdgeGrid") ?? BlurPatchSampler.DefaultLongEdgeGrid,
            InputName = inputName,
            OutputName = outputName,
            OutputIsLogits = outputIsLogits,
            SessionWorkspaceBytes = workspaceBytes,
            BackendPolicy = backendPolicy,
        };
        spec.Validate();
        return spec;
    }

    private static string ReadRequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"blur spec.json 缺少必需字符串字段：{name}");
        string? value = prop.GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"blur spec.json 字段 {name} 不能为空。");
        return value;
    }

    private static string? ReadOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return null;
        if (prop.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"blur spec.json 字段 {name} 必须为字符串。");
        return prop.GetString();
    }

    private static int? ReadOptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int value))
            throw new InvalidDataException($"blur spec.json 字段 {name} 必须为整数。");
        return value;
    }

    private static long? ReadOptionalLong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long value))
            throw new InvalidDataException($"blur spec.json 字段 {name} 必须为长整数。");
        return value;
    }

    private static bool? ReadOptionalBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"blur spec.json 字段 {name} 必须为布尔值。"),
        };
    }
}
