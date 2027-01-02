using System;
using System.IO;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// DINOv3 ViT-S/16 端侧默认模型（256 FP16 存储）的静态资源标识与通用流读取工具。
/// 改动此处需同步更新 Training/onnx/export_dinov3_onnx.py、verify_onnx_parity.py 与发布包扫描器。
/// </summary>
public static class DinoModelResources
{
    /// <summary>默认随包视觉模型资源的平台中立逻辑标识（包内相对路径，由各平台资源提供器解析）。</summary>
    public const string ModelAssetPath = "models/dinov3_vits16_256.onnx";

    /// <summary>历史 518 回退模型的逻辑资源标识。</summary>
    public const string Legacy518ModelAssetPath = "models/dinov3_vits16.onnx";

    /// <summary>默认正方形输入边长（像素）。</summary>
    public const int InputSize = 256;

    /// <summary>输入通道数（RGB）。</summary>
    public const int InputChannels = 3;

    /// <summary>[CLS] 特征向量维度（ViT-S/16）。</summary>
    public const int FeatureDim = 384;

    /// <summary>ImageNet 均值（RGB 顺序，供 float32 兼容模型使用）。</summary>
    public static readonly float[] NormalizeMean = [0.485f, 0.456f, 0.406f];

    /// <summary>ImageNet 标准差（RGB 顺序，供 float32 兼容模型使用）。</summary>
    public static readonly float[] NormalizeStd = [0.229f, 0.224f, 0.225f];

    /// <summary>ONNX 输入节点名。</summary>
    public const string InputName = "pixel_values";

    /// <summary>ONNX [CLS] 输出节点名（全局特征，用于相似聚类）。</summary>
    public const string ClsOutputName = "cls_embedding";

    /// <summary>ONNX patch tokens 输出节点名。</summary>
    public const string PatchOutputName = "patch_tokens";

    /// <summary>ViT 的 patch size（像素）。ViT-S/16 为 16。</summary>
    public const int PatchSize = 16;

    /// <summary>默认 patch 网格边长 = InputSize / PatchSize（256/16 = 16）。</summary>
    public const int PatchGrid = InputSize / PatchSize;

    /// <summary>默认 patch token 数量 = PatchGrid²（16×16 = 256）。</summary>
    public const int PatchTokenCount = PatchGrid * PatchGrid;

    /// <summary>
    /// 默认随包视觉模型标识符，写入 <c>photo_features.model_id</c> 与 <c>photo_patches.model_id</c>。
    /// </summary>
    public const string ModelId = "dinov3_vits16_fp16w_256_v1";

    /// <summary>历史 518 回退模型标识符。</summary>
    public const string Legacy518ModelId = "dinov3_vits16_f32_518_v2";

    /// <summary>
    /// 从应用打包资源读取模型字节；若资源不存在返回 null。
    /// </summary>
    public static byte[]? TryLoadModelBytes()
    {
        using var stream = OpenModelAsset();
        return stream == null ? null : ReadModelBytes(stream, RemainingLength(stream));
    }

    /// <summary>打开模型打包资源；资源不存在返回 null，由调用方决定缺失口径与错误文案。</summary>
    internal static Stream? OpenModelAsset()
    {
        try
        {
            return AppResources.OpenAsset(ModelAssetPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>可寻址模型流的剩余字节数（Length - Position）；非法长度提前拒绝。</summary>
    internal static int? RemainingLength(Stream stream)
    {
        if (!stream.CanSeek) return null;
        long remaining = stream.Length - stream.Position;
        if (remaining < 0)
            throw new InvalidDataException("模型资源流位置超出声明长度");
        if (remaining > Array.MaxLength)
            throw new InvalidDataException("模型资源超出单次可分配上限");
        return (int)remaining;
    }

    /// <summary>
    /// 读取模型字节：已知长度的可寻址流按 Length - Position 一次分配并 ReadExactly（截断抛 EndOfStreamException），
    /// 非可寻址流保留通用 CopyTo。
    /// </summary>
    internal static byte[] ReadModelBytes(Stream stream, int? length)
    {
        if (length is int count)
        {
            var bytes = new byte[count];
            stream.ReadExactly(bytes);
            return bytes;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
