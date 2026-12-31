using System;
using MathNet.Numerics.LinearAlgebra;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 视觉空间 patch token 的可视化纯函数（AI-01 / ANALYSIS-08）。
/// 支持任意动态网格（<c>gridWidth × gridHeight × dim</c>，如 32×32×384 或 16×16×384），
/// 输出 PCA-RGB 预览图或参考点 cosine 热力图。
/// </summary>
public static class PatchHeatmap
{
    /// <summary>默认 patch 网格边长（32，仅兼容既有 DINO@518 调用方）。</summary>
    public const int Grid = DinoModelResources.PatchGrid;

    /// <summary>默认 patch 个数（1024）。</summary>
    public const int Tokens = DinoModelResources.PatchTokenCount;

    /// <summary>默认每 token 特征维度（384）。</summary>
    public const int Dim = DinoModelResources.FeatureDim;

    /// <summary>
    /// 计算 PCA-RGB（默认 32×32×384 兼容重载）。
    /// </summary>
    public static float[] ComputePcaRgb(float[] patchTokens)
        => ComputePcaRgb(patchTokens, Grid, Grid, Dim);

    /// <summary>
    /// 计算动态网格 PCA-RGB：取 patch tokens 的前 3 主成分，逐通道归一到 [0,1] → <c>gridWidth × gridHeight × 3</c>。
    /// 输出按 row-major 排布：<c>index = (y * gridWidth + x) * 3 + channel</c>。
    /// </summary>
    public static float[] ComputePcaRgb(float[] patchTokens, int gridWidth, int gridHeight, int dim)
    {
        ArgumentNullException.ThrowIfNull(patchTokens);
        if (gridWidth <= 0 || gridHeight <= 0 || dim <= 0)
            throw new ArgumentOutOfRangeException(nameof(gridWidth), "网格尺寸与特征维度必须为正整数。");
        int tokens = checked(gridWidth * gridHeight);
        int expected = checked(tokens * dim);
        if (patchTokens.Length != expected)
            throw new ArgumentException($"patch tokens 长度应为 {expected}，实际 {patchTokens.Length}", nameof(patchTokens));

        // 1) 构造 tokens × dim 矩阵并中心化
        var matrix = Matrix<double>.Build.Dense(tokens, dim, (i, j) => patchTokens[i * dim + j]);

        for (int j = 0; j < dim; j++)
        {
            double mean = 0;
            for (int i = 0; i < tokens; i++) mean += matrix[i, j];
            mean /= tokens;
            for (int i = 0; i < tokens; i++) matrix[i, j] -= mean;
        }

        // 2) 经济型 SVD: X = U Σ Vᵀ; 取 U[:, :3] × Σ[:3] 作为前 3 主成分投影
        var svd = matrix.Svd(computeVectors: true);
        var u = svd.U;
        var s = svd.S;

        var projection = new double[tokens * 3];
        int take = Math.Min(3, s.Count);
        for (int k = 0; k < take; k++)
        {
            double sk = s[k];
            for (int i = 0; i < tokens; i++)
            {
                projection[i * 3 + k] = u[i, k] * sk;
            }
        }

        // 3) 每个通道独立 min-max 归一化到 [0,1]
        var rgb = new float[tokens * 3];
        for (int k = 0; k < 3; k++)
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            for (int i = 0; i < tokens; i++)
            {
                double v = projection[i * 3 + k];
                if (v < min) min = v;
                if (v > max) max = v;
            }
            double range = max - min;
            if (range < 1e-12) range = 1;
            for (int i = 0; i < tokens; i++)
            {
                rgb[i * 3 + k] = (float)((projection[i * 3 + k] - min) / range);
            }
        }
        return rgb;
    }

    /// <summary>
    /// 点击 cosine 热力图（默认 32×32×384 兼容重载）。
    /// </summary>
    public static float[] ComputeRefCosine(float[] patchTokens, int refGridX, int refGridY)
        => ComputeRefCosine(patchTokens, Grid, Grid, Dim, refGridX, refGridY);

    /// <summary>
    /// 动态网格点击 cosine 热力图：取参考 patch 的特征向量，与所有 patch 做 cosine 相似度 → <c>gridWidth × gridHeight</c>。
    /// 输出映射到 [0,1]：相似为 1，相反为 0。
    /// </summary>
    public static float[] ComputeRefCosine(
        float[] patchTokens,
        int gridWidth,
        int gridHeight,
        int dim,
        int refGridX,
        int refGridY)
    {
        ArgumentNullException.ThrowIfNull(patchTokens);
        if (gridWidth <= 0 || gridHeight <= 0 || dim <= 0)
            throw new ArgumentOutOfRangeException(nameof(gridWidth), "网格尺寸与特征维度必须为正整数。");
        int tokens = checked(gridWidth * gridHeight);
        int expected = checked(tokens * dim);
        if (patchTokens.Length != expected)
            throw new ArgumentException($"patch tokens 长度应为 {expected}，实际 {patchTokens.Length}", nameof(patchTokens));
        if (refGridX < 0 || refGridX >= gridWidth || refGridY < 0 || refGridY >= gridHeight)
            throw new ArgumentOutOfRangeException(nameof(refGridX), "参考 patch 坐标越界");

        int refIndex = refGridY * gridWidth + refGridX;
        int refOffset = refIndex * dim;

        double refNorm = 0;
        for (int j = 0; j < dim; j++)
        {
            double v = patchTokens[refOffset + j];
            refNorm += v * v;
        }
        refNorm = Math.Sqrt(refNorm);
        if (refNorm < 1e-12) return new float[tokens];

        var heatmap = new float[tokens];
        for (int i = 0; i < tokens; i++)
        {
            int offset = i * dim;
            double dot = 0, norm = 0;
            for (int j = 0; j < dim; j++)
            {
                double a = patchTokens[offset + j];
                double b = patchTokens[refOffset + j];
                dot += a * b;
                norm += a * a;
            }
            norm = Math.Sqrt(norm);
            if (norm < 1e-12)
            {
                heatmap[i] = 0.5f;
                continue;
            }
            double cos = dot / (norm * refNorm);
            heatmap[i] = (float)((cos + 1.0) * 0.5);
        }
        return heatmap;
    }
}
