using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 视觉模型一次推理输出：L2 归一化全局向量与可选的动态网格 patch token。
/// 无 patch 输出的模型返回 <c>Patches = null</c> 且 <c>PatchGridWidth = PatchGridHeight = 0</c>。
/// </summary>
public readonly record struct VisionEmbeddingOutput(
    float[] Cls,
    float[]? Patches,
    int PatchGridWidth,
    int PatchGridHeight,
    int FeatureDim)
{
    /// <summary>是否包含有效的空间 patch token。</summary>
    public bool HasPatches => Patches != null && PatchGridWidth > 0 && PatchGridHeight > 0 && FeatureDim > 0;
}

/// <summary>
/// 视觉嵌入引擎统一端口（AI-04）：屏蔽具体模型结构、输入编码（uint8 / float32）与 patch 网格规格差异。
/// </summary>
public interface IVisionEmbeddingEngine
{
    /// <summary>当前模型规格。</summary>
    VisionModelSpec Spec { get; }

    /// <summary>底层会话当前是否成功启用了平台加速执行提供器。</summary>
    bool UsesGpuExecutionProvider { get; }

    /// <summary>覆盖模型字节来源（训练工具与验收故障注入用）。</summary>
    void ConfigureModelOverride(byte[]? modelBytes);

    /// <summary>卸载底层会话释放原生内存，下次推理惰性重建。</summary>
    void UnloadSession();

    /// <summary>批量提取前预热模型会话。</summary>
    Task PrepareBatchSessionAsync(CancellationToken ct = default);

    /// <summary>进入批量会话作用域，防止组间短暂空闲触发非 Critical 卸载。</summary>
    IDisposable EnterBatchSessionScope();

    /// <summary>将输入图统一规范为 sRGB8 并缩放到模型输入尺寸。</summary>
    DecodedImage RenderInputImage(DecodedImage source);

    /// <summary>提取全局向量及可选的空间 patch token。</summary>
    Task<VisionEmbeddingOutput> ExtractAsync(
        DecodedImage image,
        bool includePatches,
        bool background = false,
        CancellationToken ct = default);
}

/// <summary>
/// 基于 <see cref="OnnxSessionHost"/> 的通用 ONNX 视觉嵌入引擎实现（AI-04 / AI-07）。
/// 支持 float32 归一化与 uint8 图内归一化两种输入格式，并支持双输出或纯 CLS 模型。
/// </summary>
public sealed class OnnxVisionEmbeddingEngine : IVisionEmbeddingEngine, IDisposable
{
    private static readonly ILogger Log = AppLog.For(typeof(OnnxVisionEmbeddingEngine));

    private readonly OnnxSessionHost _host;
    private int _inputSize;
    private int _featureDim;
    private int _patchGridWidth;
    private int _patchGridHeight;

    /// <summary>按给定模型规格构造视觉嵌入引擎。</summary>
    public OnnxVisionEmbeddingEngine(VisionModelSpec spec, string sessionName = "DinoOnnxSession")
    {
        ArgumentNullException.ThrowIfNull(spec);
        Spec = spec;
        _inputSize = spec.InputSize;
        _featureDim = spec.FeatureDim;
        _patchGridWidth = spec.PatchGridWidth;
        _patchGridHeight = spec.PatchGridHeight;

        _host = new OnnxSessionHost(new OnnxSessionHostOptions(
            Name: sessionName,
            OpenModelStream: spec.OpenModelStream,
            SessionWorkspaceBytes: spec.SessionWorkspaceBytes,
            ValidateAndInspectSession: ValidateAndInspectSession,
            BackendPolicy: spec.BackendPolicy));
    }

    /// <inheritdoc />
    public VisionModelSpec Spec { get; }

    /// <inheritdoc />
    public bool UsesGpuExecutionProvider => _host.UsesGpuExecutionProvider;

    /// <inheritdoc />
    public void ConfigureModelOverride(byte[]? modelBytes) => _host.ConfigureModelOverride(modelBytes);

    /// <inheritdoc />
    public void UnloadSession() => _host.UnloadSession();

    /// <inheritdoc />
    public Task PrepareBatchSessionAsync(CancellationToken ct = default)
        => _host.PrepareBatchSessionAsync(ct);

    /// <inheritdoc />
    public IDisposable EnterBatchSessionScope() => _host.EnterBatchSessionScope();

    /// <inheritdoc />
    public DecodedImage RenderInputImage(DecodedImage source)
    {
        int size = Volatile.Read(ref _inputSize);
        var srgb = source.Encoding == PixelEncoding.Bgra32 && source.ColorSpace == ImageColorSpace.Srgb
            ? null
            : ColorEngine.ToSrgb8(source);
        try
        {
            var scaled = SkiaImageCodec.ScaleToExact(srgb ?? source, size, size);
            if (scaled == null)
            {
                Log.LogError(
                    "[OnnxVisionEmbeddingEngine] 模型输入缩放失败：{Size}×{Size}，SkiaImageCodec.ScaleToExact 返回 null",
                    size, size);
                throw new UserFacingException(Strings.Reason.AiPreprocessFailed);
            }

            return scaled;
        }
        finally
        {
            srgb?.Release();
        }
    }

    /// <inheritdoc />
    public Task<VisionEmbeddingOutput> ExtractAsync(
        DecodedImage image,
        bool includePatches,
        bool background = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        bool wantPatches = includePatches && Spec.HasPatches;
        return _host.RunAsync(
            buildInputs: _ => [BuildInputValue(image)],
            readOutputs: (_, outputs) => ReadOutputs(outputs, wantPatches),
            background: background,
            ct: ct);
    }

    /// <summary>释放底层会话宿主并注销内存客户端。</summary>
    public void Dispose() => _host.Dispose();

    private void ValidateAndInspectSession(InferenceSession session)
    {
        bool hasCls = false;
        bool hasPatch = !Spec.HasPatches;
        foreach (var meta in session.OutputMetadata)
        {
            if (meta.Key == Spec.ClsOutputName) hasCls = true;
            else if (Spec.HasPatches && meta.Key == Spec.PatchOutputName) hasPatch = true;
        }

        if (!hasCls || !hasPatch)
        {
            Log.LogError(
                "[OnnxVisionEmbeddingEngine] 模型 {ModelId} 缺少必要输出端口：cls={HasCls}, patch={HasPatch}",
                Spec.ModelId, hasCls, hasPatch);
            throw new UserFacingException(Strings.Reason.AiModelIncompatible);
        }

        if (session.InputMetadata.TryGetValue(Spec.InputName, out var inputMeta)
            && inputMeta.Dimensions.Length == 4 && inputMeta.Dimensions[2] > 0)
        {
            Volatile.Write(ref _inputSize, inputMeta.Dimensions[2]);
            Log.LogDebug(
                "[OnnxVisionEmbeddingEngine] 模型 {ModelId} 输入边长 = {InputSize}（按 ONNX 元数据）",
                Spec.ModelId, inputMeta.Dimensions[2]);
        }

        if (session.OutputMetadata.TryGetValue(Spec.ClsOutputName, out var clsMeta)
            && clsMeta.Dimensions.Length >= 2 && clsMeta.Dimensions[^1] > 0)
        {
            Volatile.Write(ref _featureDim, clsMeta.Dimensions[^1]);
        }

        if (Spec.HasPatches && Spec.PatchOutputName is { } patchName
            && session.OutputMetadata.TryGetValue(patchName, out var patchMeta))
        {
            // 支持 [1, N, D]（正方形网格）或 [1, H, W, D]
            if (patchMeta.Dimensions.Length == 3 && patchMeta.Dimensions[1] > 0)
            {
                int tokens = patchMeta.Dimensions[1];
                int expected = Spec.PatchGridWidth * Spec.PatchGridHeight;
                if (tokens != expected)
                {
                    int side = (int)Math.Round(Math.Sqrt(tokens));
                    if (side * side == tokens)
                    {
                        Volatile.Write(ref _patchGridWidth, side);
                        Volatile.Write(ref _patchGridHeight, side);
                    }
                }
            }
            else if (patchMeta.Dimensions.Length == 4 && patchMeta.Dimensions[1] > 0 && patchMeta.Dimensions[2] > 0)
            {
                Volatile.Write(ref _patchGridHeight, patchMeta.Dimensions[1]);
                Volatile.Write(ref _patchGridWidth, patchMeta.Dimensions[2]);
            }
        }
    }

    private NamedOnnxValue BuildInputValue(DecodedImage source)
    {
        int size = Volatile.Read(ref _inputSize);
        using var input = RenderInputImage(source);

        if (Spec.InputEncoding == VisionInputEncoding.Uint8Rgb)
            return NamedOnnxValue.CreateFromTensor(Spec.InputName, BuildUint8Tensor(input, size, Spec.InputChannels));

        return NamedOnnxValue.CreateFromTensor(
            Spec.InputName,
            BuildFloat32Tensor(
                input,
                size,
                Spec.InputChannels,
                Spec.NormalizeMean ?? DinoModelResources.NormalizeMean,
                Spec.NormalizeStd ?? DinoModelResources.NormalizeStd));
    }

    /// <summary>构造 uint8 NCHW RGB 张量（主机张量体积较 float32 缩小 4 倍，归一化内置于 ONNX 图内）。</summary>
    internal static DenseTensor<byte> BuildUint8Tensor(DecodedImage input, int size, int channels = 3)
    {
        var tensor = new DenseTensor<byte>([1, channels, size, size]);
        var buf = tensor.Buffer.Span;
        int plane = size * size;
        var pixels = input.Pixels;
        int stride = input.Stride;

        for (int y = 0; y < size; y++)
        {
            long rowOffset = (long)y * stride;
            for (int x = 0; x < size; x++)
            {
                long i = rowOffset + x * 4;
                int pixelIdx = y * size + x;
                buf[0 * plane + pixelIdx] = pixels[i + 2]; // R
                buf[1 * plane + pixelIdx] = pixels[i + 1]; // G
                buf[2 * plane + pixelIdx] = pixels[i + 0]; // B
            }
        }

        return tensor;
    }

    /// <summary>构造 float32 NCHW RGB 归一化张量（兼容既有 DINO@518 导出）。</summary>
    internal static DenseTensor<float> BuildFloat32Tensor(
        DecodedImage input,
        int size,
        int channels,
        float[] mean,
        float[] std)
    {
        var tensor = new DenseTensor<float>([1, channels, size, size]);
        var buf = tensor.Buffer.Span;
        int plane = size * size;
        var pixels = input.Pixels;
        int stride = input.Stride;

        for (int y = 0; y < size; y++)
        {
            long rowOffset = (long)y * stride;
            for (int x = 0; x < size; x++)
            {
                long i = rowOffset + x * 4;
                byte b = pixels[i + 0];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];

                int pixelIdx = y * size + x;
                buf[0 * plane + pixelIdx] = (r / 255f - mean[0]) / std[0];
                buf[1 * plane + pixelIdx] = (g / 255f - mean[1]) / std[1];
                buf[2 * plane + pixelIdx] = (b / 255f - mean[2]) / std[2];
            }
        }

        return tensor;
    }

    private VisionEmbeddingOutput ReadOutputs(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        bool wantPatches)
    {
        var cls = outputs.First(v => v.Name == Spec.ClsOutputName).AsTensor<float>();
        var clsVec = new float[cls.Length];
        int i = 0;
        foreach (var v in cls) clsVec[i++] = v;
        L2Normalize(clsVec);

        int dim = clsVec.Length > 0 ? clsVec.Length : Volatile.Read(ref _featureDim);
        float[]? patchVec = null;
        int gridW = 0;
        int gridH = 0;
        if (wantPatches && Spec.PatchOutputName is { } patchName)
        {
            var patches = outputs.First(v => v.Name == patchName).AsTensor<float>();
            patchVec = new float[patches.Length];
            int j = 0;
            foreach (var v in patches) patchVec[j++] = v;
            gridW = Volatile.Read(ref _patchGridWidth);
            gridH = Volatile.Read(ref _patchGridHeight);
            if (dim > 0 && gridW * gridH * dim != patchVec.Length)
            {
                int tokens = patchVec.Length / dim;
                int side = (int)Math.Round(Math.Sqrt(tokens));
                if (side * side == tokens)
                {
                    gridW = side;
                    gridH = side;
                }
            }
        }

        return new VisionEmbeddingOutput(clsVec, patchVec, gridW, gridH, dim);
    }

    private static void L2Normalize(Span<float> v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += v[i] * v[i];
        var norm = (float)Math.Sqrt(sum);
        if (norm < 1e-12f) return;
        for (int i = 0; i < v.Length; i++) v[i] /= norm;
    }
}

/// <summary>
/// 当前进程活跃视觉嵌入引擎的单一登记点（AI-04 / AI-07）。
/// 常规发布使用内置默认规格；Debug / 验收构建可在启动冻结前从 <c>dev-models/vision/</c> 单次加载外挂模型，
/// 冻结后不再允许运行期切换，避免缓存与徽标状态机失步。
/// </summary>
public static class VisionModelRegistry
{
    private static readonly ILogger Log = AppLog.For(typeof(VisionModelRegistry));
    private static readonly object Gate = new();
    private static IVisionEmbeddingEngine _active = new OnnxVisionEmbeddingEngine(VisionModelSpec.DinoV3VitS256Fp16);
    private static string? _prunedForModelId;

    /// <summary>默认随包视觉模型规格（DINOv3 ViT-S/16 @ 256 FP16 存储）。</summary>
    public static VisionModelSpec DefaultSpec => VisionModelSpec.DinoV3VitS256Fp16;

    /// <summary>当前活跃视觉嵌入引擎。</summary>
    public static IVisionEmbeddingEngine ActiveEngine => Volatile.Read(ref _active);

    /// <summary>当前活跃视觉模型规格。</summary>
    public static VisionModelSpec ActiveSpec => Volatile.Read(ref _active).Spec;

    /// <summary>当前是否运行在启动期加载的外部调试模型覆盖模式（<c>dev-models/vision/</c>）。</summary>
    public static bool IsExternalOverride => !string.IsNullOrEmpty(ActiveSpec.ExternalFilePath);

    /// <summary>
    /// 在启动装配冻结前按规格切换活跃视觉模型（如回退至 <see cref="VisionModelSpec.DinoV3VitS518"/>）。
    /// </summary>
    public static void ConfigureSpec(VisionModelSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ConfigureEngine(new OnnxVisionEmbeddingEngine(spec));
    }

    /// <summary>
    /// 正式内置模型首次进入特征提取时，静默清理 <c>photo_features</c>/<c>photo_patches</c> 中
    /// 非当前 <c>model_id</c> 的历史滞留行（如旧 518 patch），外挂调试模型跳过清理以保护正式库。
    /// 进程内按活跃 <c>model_id</c> 去重执行，失败只记诊断日志不阻塞提取。
    /// </summary>
    public static async Task<int> PruneInactiveModelsIfNeededAsync(CancellationToken ct = default)
    {
        var spec = ActiveSpec;
        if (!string.IsNullOrEmpty(spec.ExternalFilePath) || string.IsNullOrWhiteSpace(spec.ModelId))
            return 0;

        lock (Gate)
        {
            if (string.Equals(_prunedForModelId, spec.ModelId, StringComparison.Ordinal))
                return 0;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            int deleted = await PhotoDatabase.PruneInactiveVisionModelsAsync(spec.ModelId).ConfigureAwait(false);
            lock (Gate) _prunedForModelId = spec.ModelId;
            if (deleted > 0)
            {
                Log.LogInformation(
                    "[VisionModelRegistry] 已清理非活跃视觉模型历史特征行 {Count} 条（当前活跃：{ModelId}）",
                    deleted, spec.ModelId);
            }
            return deleted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[VisionModelRegistry] 清理非活跃视觉模型历史特征失败（当前活跃：{ModelId}）", spec.ModelId);
            return 0;
        }
    }

    /// <summary>仅契约自检用：重置单次清理去重标记。</summary>
    internal static void ResetPruneStateForTest()
    {
        lock (Gate) _prunedForModelId = null;
    }

    /// <summary>
    /// 在启动装配冻结前替换活跃视觉引擎（受 <see cref="PlatformFreezeGate"/> 保护，冻结后常规运行拒绝替换）。
    /// </summary>
    public static void ConfigureEngine(IVisionEmbeddingEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        IVisionEmbeddingEngine? previous = null;
        lock (Gate)
        {
            if (!PlatformFreezeGate.GuardReplace("VisionEmbeddingEngine", _active, engine))
                return;
            previous = _active;
            _active = engine;
        }
        if (previous is IDisposable disposable && !ReferenceEquals(previous, engine))
            disposable.Dispose();
    }

    /// <summary>
    /// 在启动装配冻结前尝试从指定目录加载外挂视觉模型（<c>spec.json</c> + <c>.onnx</c>）。
    /// 仅用于开发/验收实测对比；目录不存在或无 <c>spec.json</c> 时静默返回 false。
    /// </summary>
    public static bool TryConfigureFromDirectory(string directory)
    {
        var spec = VisionModelSpec.TryLoadFromDirectory(directory);
        if (spec == null) return false;
        ConfigureEngine(new OnnxVisionEmbeddingEngine(spec));
        Log.LogInformation(
            "[VisionModelRegistry] 已加载外挂视觉模型：{ModelId}（{InputSize}px, dim={Dim}, grid={W}×{H}, encoding={Encoding}, patchPrecision={Precision}）",
            spec.ModelId, spec.InputSize, spec.FeatureDim, spec.PatchGridWidth, spec.PatchGridHeight,
            spec.InputEncoding, spec.PatchPrecision);
        return true;
    }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>
    /// 启动冻结前自动探测应用数据根 <c>dev-models/vision/</c> 外挂视觉模型；
    /// 缺失或加载失败只记录诊断并保持内置默认模型，不阻塞启动。
    /// </summary>
    public static bool TryLoadDevModelOverride()
    {
        if (!AppDataRoot.IsInitialized) return false;
        string devDir = Path.Combine(AppDataRoot.Root, "dev-models", "vision");
        try
        {
            return TryConfigureFromDirectory(devDir);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[VisionModelRegistry] 读取外挂视觉模型失败，回退内置模型");
            return false;
        }
    }
#endif

    /// <summary>仅契约自检用：临时替换活跃引擎并在释放时无损还原（不销毁原引擎）。</summary>
    internal static IDisposable SwapForTest(IVisionEmbeddingEngine replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        IVisionEmbeddingEngine previous;
        lock (Gate)
        {
            previous = _active;
            _active = replacement;
        }
        return new TestSwapScope(previous, replacement);
    }

    private sealed class TestSwapScope(IVisionEmbeddingEngine previous, IVisionEmbeddingEngine replacement) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (ReferenceEquals(_active, replacement))
                    _active = previous;
            }
        }
    }
}
