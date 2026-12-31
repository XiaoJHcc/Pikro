using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 视觉嵌入提取门面（底层委托给 <see cref="VisionModelRegistry.ActiveEngine"/>，
/// 平台加速执行提供器由启动装配 <c>AppBootstrap.RegisterInferenceAccelerator</c> 注入并冻结，AI-04 / AI-07）。
/// </summary>
public static class DinoFeatureExtractor
{
    /// <summary>当前活跃视觉模型规格。</summary>
    public static VisionModelSpec ActiveSpec => VisionModelRegistry.ActiveSpec;

    /// <summary>
    /// 当前 ONNX 会话是否成功注册了平台 GPU Execution Provider（诊断/验收用）。
    /// 会话尚未就绪、已卸载或已回退 CPU 时为 false。
    /// </summary>
    public static bool UsesGpuExecutionProvider => VisionModelRegistry.ActiveEngine.UsesGpuExecutionProvider;

    /// <summary>
    /// 覆盖 ONNX 模型字节来源（训练工具与验收故障注入用）；session 已建后需配合 <see cref="UnloadSession"/> 生效。
    /// </summary>
    public static void ConfigureModelOverride(byte[] modelBytes)
        => VisionModelRegistry.ActiveEngine.ConfigureModelOverride(modelBytes);

    /// <summary>卸载 ONNX 会话（非 UI 线程调用）：先取推理闸确保无在途推理再释放，下次推理惰性重建。</summary>
    public static void UnloadSession() => VisionModelRegistry.ActiveEngine.UnloadSession();

    /// <summary>批量首次需要视觉特征时预热模型会话。</summary>
    public static Task PrepareBatchSessionAsync(CancellationToken ct = default)
        => VisionModelRegistry.ActiveEngine.PrepareBatchSessionAsync(ct);

    /// <summary>供批量索引器在整段推理阶段持有的后台作用域，避免单组间隙误触发非 Critical 卸载。</summary>
    internal static IDisposable EnterBatchSessionScope()
        => VisionModelRegistry.ActiveEngine.EnterBatchSessionScope();

    /// <summary>从已解码图像提取 L2 归一化全局特征向量。</summary>
    public static async Task<float[]> ExtractAsync(DecodedImage image, CancellationToken ct = default)
    {
        var output = await VisionModelRegistry.ActiveEngine
            .ExtractAsync(image, includePatches: false, background: false, ct)
            .ConfigureAwait(false);
        return output.Cls;
    }

    /// <summary>
    /// 双输出推理：同时返回全局向量与可选的 patch token 张量。
    /// </summary>
    public static async Task<(float[] Cls, float[]? Patches)> ExtractDualAsync(
        DecodedImage image,
        bool includePatches,
        CancellationToken ct = default,
        bool background = false)
    {
        var output = await VisionModelRegistry.ActiveEngine
            .ExtractAsync(image, includePatches, background, ct)
            .ConfigureAwait(false);
        return (output.Cls, output.Patches);
    }

    /// <summary>双输出推理并携带动态网格与特征维度元数据。</summary>
    public static Task<VisionEmbeddingOutput> ExtractWithMetadataAsync(
        DecodedImage image,
        bool includePatches,
        CancellationToken ct = default,
        bool background = false)
        => VisionModelRegistry.ActiveEngine.ExtractAsync(image, includePatches, background, ct);

    /// <summary>将图像拉伸缩放到当前模型输入边长并统一转为 sRGB8。</summary>
    public static DecodedImage RenderInputImage(DecodedImage source)
        => VisionModelRegistry.ActiveEngine.RenderInputImage(source);
}
