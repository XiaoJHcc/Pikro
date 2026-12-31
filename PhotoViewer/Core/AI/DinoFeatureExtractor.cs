using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// DINOv3 [CLS] 与 patch 特征提取门面（底层委托给可实例化的 <see cref="OnnxSessionHost"/>，
/// 平台加速执行提供器由启动装配 <c>AppBootstrap.RegisterInferenceAccelerator</c> 注入并冻结，AI-07）。
/// </summary>
public static class DinoFeatureExtractor
{
    private static readonly ILogger Log = AppLog.For(typeof(DinoFeatureExtractor));
    private static int _inputSize = DinoModelResources.InputSize;

    private static readonly OnnxSessionHost Host = new(new OnnxSessionHostOptions(
        Name: "DinoOnnxSession",
        OpenModelStream: DinoModelResources.OpenModelAsset,
        ValidateAndInspectSession: ValidateAndInspectSession));

    /// <summary>
    /// 当前 ONNX 会话是否成功注册了平台 GPU Execution Provider（诊断/验收用）。
    /// 会话尚未就绪、已卸载或已回退 CPU 时为 false。
    /// </summary>
    public static bool UsesGpuExecutionProvider => Host.UsesGpuExecutionProvider;

    /// <summary>
    /// 覆盖 ONNX 模型字节来源（训练工具与验收故障注入用）；session 已建后需配合 <see cref="UnloadSession"/> 生效。
    /// </summary>
    public static void ConfigureModelOverride(byte[] modelBytes) => Host.ConfigureModelOverride(modelBytes);

    /// <summary>卸载 ONNX 会话（非 UI 线程调用）：先取推理闸确保无在途推理再释放，下次推理惰性重建。</summary>
    public static void UnloadSession() => Host.UnloadSession();

    /// <summary>
    /// 批量首次需要 DINO 时预热模型会话：不持有图片与工作集 root，闸内建会话后立即释放。
    /// </summary>
    public static Task PrepareBatchSessionAsync(CancellationToken ct = default)
        => Host.PrepareBatchSessionAsync(ct);

    /// <summary>
    /// 供批量索引器在整段 DINO 推理阶段持有的后台作用域，避免单组间隙误触发非 Critical 卸载。
    /// </summary>
    internal static IDisposable EnterBatchSessionScope() => Host.EnterBatchSessionScope();

    /// <summary>
    /// 从已解码图像提取 [CLS] 特征向量（维度随模型，ViT-S=384）。L2 归一化后返回。
    /// </summary>
    public static async Task<float[]> ExtractAsync(DecodedImage image, CancellationToken ct = default)
    {
        var (cls, _) = await ExtractDualAsync(image, includePatches: false, ct).ConfigureAwait(false);
        return cls;
    }

    /// <summary>
    /// 双输出推理：同时返回 CLS 向量与 patch token 张量（工具页与分析栏可视化用）。
    /// CLS 强制 L2 归一化，patch 保留原始值。<paramref name="includePatches"/> 为 false 时跳过 patch 拷贝以节省内存。
    /// </summary>
    public static Task<(float[] Cls, float[]? Patches)> ExtractDualAsync(
        DecodedImage image,
        bool includePatches,
        CancellationToken ct = default,
        bool background = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Host.RunAsync(
            buildInputs: _ => [NamedOnnxValue.CreateFromTensor(DinoModelResources.InputName, BuildInputTensor(image))],
            readOutputs: (_, outputs) => ReadDualOutputs(outputs, includePatches),
            background: background,
            ct: ct);
    }

    /// <summary>
    /// 将图像拉伸缩放到方形模型输入边长（默认 518×518，按 ONNX 输入元数据自适应），并统一转为 sRGB8。
    /// 训练工具与推理共用此入口以保证像素严格同分布。
    /// </summary>
    public static DecodedImage RenderInputImage(DecodedImage source)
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
                    $"[DinoFeatureExtractor] 模型输入缩放失败：{size}×{size}，SkiaImageCodec.ScaleToExact 返回 null");
                throw new UserFacingException(Strings.Reason.AiPreprocessFailed);
            }

            return scaled;
        }
        finally
        {
            srgb?.Release();
        }
    }

    private static void ValidateAndInspectSession(InferenceSession session)
    {
        EnsureDualOutputSchema(session);
        DetectInputSize(session);
    }

    private static void DetectInputSize(InferenceSession session)
    {
        if (session.InputMetadata.TryGetValue(DinoModelResources.InputName, out var meta)
            && meta.Dimensions.Length == 4 && meta.Dimensions[2] > 0)
        {
            Volatile.Write(ref _inputSize, meta.Dimensions[2]);
            Log.LogDebug($"[DinoFeatureExtractor] 模型输入边长 = {meta.Dimensions[2]}（按 ONNX 元数据）");
        }
    }

    private static void EnsureDualOutputSchema(InferenceSession session)
    {
        bool hasCls = false, hasPatch = false;
        foreach (var meta in session.OutputMetadata)
        {
            if (meta.Key == DinoModelResources.ClsOutputName) hasCls = true;
            else if (meta.Key == DinoModelResources.PatchOutputName) hasPatch = true;
        }
        if (!hasCls || !hasPatch)
        {
            Log.LogError(
                $"[DinoFeatureExtractor] DINOv3 ONNX 模型缺少必要输出端口：cls={hasCls}, patch={hasPatch}。");
            throw new UserFacingException(Strings.Reason.AiModelIncompatible);
        }
    }

    private static (float[] Cls, float[]? Patches) ReadDualOutputs(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        bool includePatches)
    {
        var cls = outputs.First(v => v.Name == DinoModelResources.ClsOutputName).AsTensor<float>();
        var clsVec = new float[cls.Length];
        int i = 0;
        foreach (var v in cls) clsVec[i++] = v;
        L2Normalize(clsVec);

        float[]? patchVec = null;
        if (includePatches)
        {
            var patches = outputs.First(v => v.Name == DinoModelResources.PatchOutputName).AsTensor<float>();
            patchVec = new float[patches.Length];
            int j = 0;
            foreach (var v in patches) patchVec[j++] = v;
        }

        return (clsVec, patchVec);
    }

    private static void L2Normalize(Span<float> v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += v[i] * v[i];
        var norm = (float)Math.Sqrt(sum);
        if (norm < 1e-12f) return;
        for (int i = 0; i < v.Length; i++) v[i] /= norm;
    }

    private static DenseTensor<float> BuildInputTensor(DecodedImage source)
    {
        int size = Volatile.Read(ref _inputSize);
        using var input = RenderInputImage(source);

        int channels = DinoModelResources.InputChannels;
        var tensor = new DenseTensor<float>([1, channels, size, size]);
        var buf = tensor.Buffer.Span;
        var mean = DinoModelResources.NormalizeMean;
        var std = DinoModelResources.NormalizeStd;
        int plane = size * size;
        var pixels = input.Pixels;
        int stride = input.Stride;

        for (int y = 0; y < size; y++)
        {
            long rowOffset = (long)y * stride;
            for (int x = 0; x < size; x++)
            {
                long i = rowOffset + x * 4;
                // Bgra32 字节序: B,G,R,A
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
}
