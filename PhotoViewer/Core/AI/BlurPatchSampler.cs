using System;
using System.Collections.Generic;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.AI;

/// <summary>1:1 局部块采样参数。</summary>
/// <param name="PatchSize">单块边长（像素，默认 256）。</param>
/// <param name="LongEdgeGrid">长边划分格数（默认 14，3:2 图为 14×9 = 126 格）。</param>
/// <param name="CanonicalMaxLongEdge">规范像素尺度长边上限（默认 6000 px，拉平 61MP / 24MP 机身像素尺度差异）。</param>
public sealed record BlurSamplerOptions(
    int PatchSize = BlurPatchSampler.DefaultPatchSize,
    int LongEdgeGrid = BlurPatchSampler.DefaultLongEdgeGrid,
    int CanonicalMaxLongEdge = BlurPatchSampler.CanonicalMaxLongEdge)
{
    public static BlurSamplerOptions Default { get; } = new();
}

/// <summary>一个通过纹理门控的 uint8 RGB 局部块。</summary>
/// <param name="CellIndex">在 <c>GridWidth × GridHeight</c> 网格中的线性索引。</param>
/// <param name="GridX">网格列号。</param>
/// <param name="GridY">网格行号。</param>
/// <param name="ValidWeight">局部纹理/对比度有效权重 ∈ (0, 1]。</param>
/// <param name="RgbBytes">按 HWC RGB 排布的 <c>PatchSize × PatchSize × 3</c> uint8 像素（独立所有权，不引用整幅原图）。</param>
public readonly record struct BlurPatch(
    int CellIndex,
    int GridX,
    int GridY,
    float ValidWeight,
    byte[] RgbBytes);

/// <summary>
/// 采样产出的紧凑局部块批次：只持有有效块的 uint8 字节与几何信息，不持有全分辨率原图引用，
/// 使调用方可在采样后立刻释放全分辨率图像租约再进入推理闸（AI-02）。
/// </summary>
public sealed class BlurPatchBatch
{
    public int ImageWidth { get; }
    public int ImageHeight { get; }
    public int GridWidth { get; }
    public int GridHeight { get; }
    public int PatchSize { get; }
    public float CanonicalScale { get; }
    public IReadOnlyList<BlurPatch> ValidPatches { get; }

    public BlurPatchBatch(
        int imageWidth,
        int imageHeight,
        int gridWidth,
        int gridHeight,
        int patchSize,
        float canonicalScale,
        IReadOnlyList<BlurPatch> validPatches)
    {
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        GridWidth = gridWidth;
        GridHeight = gridHeight;
        PatchSize = patchSize;
        CanonicalScale = canonicalScale;
        ValidPatches = validPatches;
    }

    /// <summary>估算本批次有效块占用的像素字节数。</summary>
    public long EstimatedBytes => (long)ValidPatches.Count * PatchSize * PatchSize * 3;
}

/// <summary>
/// 统一 1:1 局部块采样器（AI-02）：
/// 按引擎尺度和图像纵横比划定空间网格，裁取指定边长的 uint8 RGB 块，
/// 并基于局部亮度动态范围与梯度能量剪枝纯蓝天、均匀水面、死黑阴影等无信息区域。
/// 采样完成后不保留对源 <see cref="DecodedImage"/> 的任何引用。
/// </summary>
public static class BlurPatchSampler
{
    /// <summary>默认局部块边长（256 px）。</summary>
    public const int DefaultPatchSize = 256;

    /// <summary>默认长边网格数（3:2 画幅对应 14×9 = 126 格）。</summary>
    public const int DefaultLongEdgeGrid = 14;

    /// <summary>规范像素尺度长边上限（约 6000 px，约 24MP 基准）。</summary>
    public const int CanonicalMaxLongEdge = 6000;

    /// <summary>动态范围最低门槛（0–255 亮度跨度）：低于此视为纯平天空/水面/纯黑阴影。</summary>
    private const float MinDynamicRange = 16f;

    /// <summary>均值梯度最低门槛（0–255 标度）：过滤无边缘低频平滑渐变（如晴空渐变）。</summary>
    private const float MinMeanGradient = 1.6f;

    /// <summary>网格中心对应的裁块起点，坐标与长度均以采样尺度计。</summary>
    public static int CropStart(int index, int count, int length, int patchSize)
    {
        // 先在整数域计算两倍的起点，避免浮点舍入使整数边界向左偏移一像素。
        long numerator = (2L * index + 1) * length - (long)count * patchSize;
        return (int)Math.Clamp(numerator / (2L * count), 0L, Math.Max(0, length - patchSize));
    }

    /// <summary>从显示朝向的 sRGB8 全分辨率位图采样紧凑有效局部块批次。</summary>
    public static BlurPatchBatch Sample(DecodedImage source, BlurSamplerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var opt = options ?? BlurSamplerOptions.Default;
        int patchSize = Math.Max(32, opt.PatchSize);
        int longGrid = Math.Clamp(opt.LongEdgeGrid, 4, 32);
        int maxLongEdge = Math.Max(patchSize, opt.CanonicalMaxLongEdge);

        int srcW = source.Width;
        int srcH = source.Height;
        if (srcW <= 0 || srcH <= 0)
            return new BlurPatchBatch(0, 0, 1, 1, patchSize, 1f, Array.Empty<BlurPatch>());

        int longSide = Math.Max(srcW, srcH);
        float canonicalScale = longSide > maxLongEdge
            ? maxLongEdge / (float)longSide
            : 1f;
        float invScale = 1f / canonicalScale;

        int canonW = Math.Max(1, (int)MathF.Round(srcW * canonicalScale));
        int canonH = Math.Max(1, (int)MathF.Round(srcH * canonicalScale));

        int gridW;
        int gridH;
        if (canonW >= canonH)
        {
            gridW = longGrid;
            gridH = Math.Clamp((int)MathF.Round(longGrid * (canonH / (float)canonW)), 1, longGrid);
        }
        else
        {
            gridH = longGrid;
            gridW = Math.Clamp((int)MathF.Round(longGrid * (canonW / (float)canonH)), 1, longGrid);
        }

        // 小图自适应收窄网格数，避免在小于 256×256 的图上重复裁出上百份完全相同的块
        gridW = Math.Min(gridW, Math.Max(1, (canonW + patchSize / 2 - 1) / Math.Max(1, patchSize / 2)));
        gridH = Math.Min(gridH, Math.Max(1, (canonH + patchSize / 2 - 1) / Math.Max(1, patchSize / 2)));

        var pixels = source.Pixels;
        int stride = source.Stride;
        var valid = new List<BlurPatch>(gridW * gridH);
        var scratch = new byte[patchSize * patchSize * 3];

        for (int gy = 0; gy < gridH; gy++)
        {
            int y0Canon = CropStart(gy, gridH, canonH, patchSize);

            for (int gx = 0; gx < gridW; gx++)
            {
                int x0Canon = CropStart(gx, gridW, canonW, patchSize);

                float weight = ExtractAndEvaluatePatch(
                    pixels, srcW, srcH, stride,
                    x0Canon, y0Canon, patchSize, invScale, scratch);

                if (weight <= 0f) continue;

                var owned = new byte[scratch.Length];
                Buffer.BlockCopy(scratch, 0, owned, 0, scratch.Length);
                valid.Add(new BlurPatch(gy * gridW + gx, gx, gy, weight, owned));
            }
        }

        return new BlurPatchBatch(srcW, srcH, gridW, gridH, patchSize, canonicalScale, valid);
    }

    /// <summary>
    /// 从 Bgra32 源图裁取单个 <c>patchSize×patchSize</c> RGB 块并评估纹理/对比度有效权重。
    /// 同步计算亮度动态范围与 4 像素步长梯度能量，纯平低纹理块返回 0 直接剪枝。
    /// </summary>
    private static float ExtractAndEvaluatePatch(
        byte[] pixels,
        int srcW,
        int srcH,
        int stride,
        int x0Canon,
        int y0Canon,
        int patchSize,
        float invScale,
        byte[] dstRgb)
    {
        bool exact1To1 = MathF.Abs(invScale - 1f) < 1e-4f;
        int minLuma = 255;
        int maxLuma = 0;
        double gradSum = 0;
        int gradCount = 0;

        for (int py = 0; py < patchSize; py++)
        {
            int sy = exact1To1
                ? Math.Clamp(y0Canon + py, 0, srcH - 1)
                : Math.Clamp((int)((y0Canon + py) * invScale), 0, srcH - 1);
            long rowOff = (long)sy * stride;
            int dstRow = py * patchSize * 3;

            int prevLuma = -1;
            for (int px = 0; px < patchSize; px++)
            {
                int sx = exact1To1
                    ? Math.Clamp(x0Canon + px, 0, srcW - 1)
                    : Math.Clamp((int)((x0Canon + px) * invScale), 0, srcW - 1);
                long idx = rowOff + sx * 4;
                byte b = pixels[idx + 0];
                byte g = pixels[idx + 1];
                byte r = pixels[idx + 2];

                int o = dstRow + px * 3;
                dstRgb[o + 0] = r;
                dstRgb[o + 1] = g;
                dstRgb[o + 2] = b;

                // 4 像素步长抽样统计动态范围与水平/垂直局部梯度，兼顾速度与灵敏度
                if ((py & 3) == 0 && (px & 3) == 0)
                {
                    int luma = (r * 54 + g * 183 + b * 19) >> 8;
                    if (luma < minLuma) minLuma = luma;
                    if (luma > maxLuma) maxLuma = luma;
                    if (prevLuma >= 0)
                    {
                        gradSum += Math.Abs(luma - prevLuma);
                        gradCount++;
                    }
                    prevLuma = luma;
                }
            }
        }

        // 补充垂直方向 4 像素步长梯度（避免纯水平条纹漏检）
        for (int py = 4; py < patchSize; py += 4)
        {
            int rowCurr = py * patchSize * 3;
            int rowPrev = (py - 4) * patchSize * 3;
            for (int px = 0; px < patchSize; px += 4)
            {
                int o1 = rowCurr + px * 3;
                int o0 = rowPrev + px * 3;
                int l1 = (dstRgb[o1] * 54 + dstRgb[o1 + 1] * 183 + dstRgb[o1 + 2] * 19) >> 8;
                int l0 = (dstRgb[o0] * 54 + dstRgb[o0 + 1] * 183 + dstRgb[o0 + 2] * 19) >> 8;
                gradSum += Math.Abs(l1 - l0);
                gradCount++;
            }
        }

        float range = maxLuma - minLuma;
        float meanGrad = gradCount > 0 ? (float)(gradSum / gradCount) : 0f;
        if (range < MinDynamicRange || meanGrad < MinMeanGradient)
            return 0f;

        // 软权重 ∈ (0, 1]：兼顾对比度与有效结构强度
        float rangeFactor = Math.Clamp((range - MinDynamicRange) / 64f, 0.1f, 1f);
        float gradFactor = Math.Clamp((meanGrad - MinMeanGradient) / 10f, 0.1f, 1f);
        return Math.Clamp(MathF.Sqrt(rangeFactor * gradFactor), 0.1f, 1f);
    }
}
