using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 纯 C# 零依赖局部模糊检测与三分类引擎（标准版主力 / AI 版基线，EDITION-01 / AI-06）。
/// <para>算法依据社区公认的局部模糊检测与分类框架：
/// <list type="bullet">
/// <item>Liu, Li &amp; Jia (CVPR 2008)《Image Partial Blur Detection and Classification》：径向功率谱斜率 α 与空间梯度重尾分布；</item>
/// <item>Shi, Xu &amp; Jia (CVPR 2014)《Discriminative Blur Detection Features》：高频谱能量比与局部边缘锐利度；</item>
/// <item>Yitzhaky &amp; Kopeika (1998)：方向频谱缺口与导数各向异性估计运动模糊方向 <c>(cos 2θ, sin 2θ)</c> 与尺度。</item>
/// </list>
/// 内置自包含基-2 2D FFT（零 MathNet、零 ONNX Runtime 依赖），结合轻量 3 类逻辑回归输出规范化概率。</para>
/// </summary>
public sealed class ClassicalBlurAnalyzer : IBlurShakeAnalyzer
{
    /// <summary>本引擎写入 <c>photo_blur.engine_id</c> 的稳定标识。</summary>
    public static BlurEngineDescriptor EngineDescriptor { get; } = new(
        EngineId: "s1_classical_v1",
        DisplayName: "Classical S1 (Spectral + Gradient)",
        IsNeural: false);

    private const int FftSize = 256;
    private const int FftBits = 8; // log2(256)

    // 预计算 Hann 窗与基-2 FFT 旋转因子（线程安全只读，零重复三角函数开销）
    private static readonly float[] HannWindow = BuildHannWindow(FftSize);
    private static readonly int[] BitReversed = BuildBitReversalTable(FftSize, FftBits);
    private static readonly float[] TwiddleCos = BuildTwiddleCos(FftSize);
    private static readonly float[] TwiddleSin = BuildTwiddleSin(FftSize);

    /// <inheritdoc />
    public BlurEngineDescriptor Descriptor => EngineDescriptor;

    /// <inheritdoc />
    public Task<BlurAnalysisResult> AnalyzeAsync(BlurPatchBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        int totalCells = checked(batch.GridWidth * batch.GridHeight);
        var data = new float[totalCells * BlurAnalysisResult.ChannelsPerCell];

        if (batch.ValidPatches.Count == 0)
        {
            return Task.FromResult(new BlurAnalysisResult(
                batch.GridWidth, batch.GridHeight, batch.PatchSize, batch.CanonicalScale, data));
        }

        // 批量场景入共享有界 CPU 调度器，单图交互走线程池并行且按块响应取消
        var scheduler = BatchAnalysisContext.IsActive ? BatchAnalysisContext.CpuScheduler : TaskScheduler.Default;
        return Task.Factory.StartNew(
            () =>
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
                    CancellationToken = ct,
                    TaskScheduler = scheduler,
                };

                Parallel.For(0, batch.ValidPatches.Count, options, i =>
                {
                    ct.ThrowIfCancellationRequested();
                    var patch = batch.ValidPatches[i];
                    var cell = AnalyzeSinglePatch(patch.RgbBytes, batch.PatchSize, patch.ValidWeight);
                    int off = patch.CellIndex * BlurAnalysisResult.ChannelsPerCell;
                    data[off + BlurAnalysisResult.ChannelSharp] = cell.SharpProb;
                    data[off + BlurAnalysisResult.ChannelMotion] = cell.MotionProb;
                    data[off + BlurAnalysisResult.ChannelDefocus] = cell.DefocusProb;
                    data[off + BlurAnalysisResult.ChannelCos2Theta] = cell.Cos2Theta;
                    data[off + BlurAnalysisResult.ChannelSin2Theta] = cell.Sin2Theta;
                    data[off + BlurAnalysisResult.ChannelLogExtent] = cell.LogExtent;
                    data[off + BlurAnalysisResult.ChannelValidWeight] = cell.ValidWeight;
                });

                return new BlurAnalysisResult(
                    batch.GridWidth, batch.GridHeight, batch.PatchSize, batch.CanonicalScale, data);
            },
            ct,
            TaskCreationOptions.DenyChildAttach,
            scheduler);
    }

    /// <summary>分析单个局部块，输出 7 维原始量（公开内部入口供契约自检单块核对）。</summary>
    internal static BlurCellRaw AnalyzeSinglePatch(byte[] rgbBytes, int patchSize, float validWeight)
    {
        if (validWeight <= 0f || patchSize <= 0 || rgbBytes.Length < patchSize * patchSize * 3)
            return default;

        // 1) 构造 256×256 归一化亮度平面 [0, 1]
        var luma = new float[FftSize * FftSize];
        BuildLumaPlane(rgbBytes, patchSize, luma);

        // 2) 空间域特征：梯度重尾率（CVPR 2008）、结构张量各向异性与高通边缘锐度（CVPR 2014）
        ComputeSpatialFeatures(
            luma,
            out float highFreqGradRatio,
            out float gradTailRatio,
            out float spatialAnisotropy,
            out float spatialCos2Theta,
            out float spatialSin2Theta);

        // 3) 频域特征：256×256 基-2 2D FFT 径向功率谱斜率 α、高频能量比与方向频谱缺口（Yitzhaky-Kopeika）
        ComputeSpectralFeatures(
            luma,
            out float spectralSlope,
            out float highFreqEnergyRatio,
            out float spectralAnisotropy,
            out float motionCos2Theta,
            out float motionSin2Theta,
            out float estimatedExtentPx);

        // 融合频域与空间域的方向估计：运动模糊在频域呈垂直于运动方向的亮带/缺口，与空间边缘方向一致
        float anisotropy = 0.65f * spectralAnisotropy + 0.35f * spatialAnisotropy;
        float dirX = 0.65f * spectralAnisotropy * motionCos2Theta + 0.35f * spatialAnisotropy * spatialCos2Theta;
        float dirY = 0.65f * spectralAnisotropy * motionSin2Theta + 0.35f * spatialAnisotropy * spatialSin2Theta;
        float dirNorm = MathF.Sqrt(dirX * dirX + dirY * dirY);
        float cos2Theta = dirNorm > 1e-5f ? dirX / dirNorm : 0f;
        float sin2Theta = dirNorm > 1e-5f ? dirY / dirNorm : 0f;

        // 4) 轻量 3 类逻辑回归 softmax（[sharp, motion, defocus]）
        // 特征归一化尺度：
        //   fSharpSpectral: 功率谱斜率越小（接近自然锐利 ~1.8-2.2）越清晰，斜率 > 3.2 趋于模糊
        //   fHighFreq: 高频能量比（清晰块显著更高）
        //   fGradSharp: 空间梯度与拉普拉斯高频比（清晰块高，失焦/拖影均骤降）
        //   fTail: 梯度重尾比 p95/mean（清晰边缘梯度呈强尖峰重尾，散焦更平滑）
        //   fAniso: 频域+空间各向异性（运动抖动显著高于各向同性散焦）
        float fSlope = Math.Clamp((spectralSlope - 2.3f) / 1.5f, -1.5f, 2.5f);
        float fHighFreq = Math.Clamp((highFreqEnergyRatio - 0.14f) / 0.14f, -1.5f, 2.5f);
        float fGradSharp = Math.Clamp((highFreqGradRatio - 0.32f) / 0.22f, -1.5f, 2.5f);
        float fTail = Math.Clamp((gradTailRatio - 2.8f) / 1.6f, -1.5f, 2.5f);
        float fAniso = Math.Clamp((anisotropy - 0.28f) / 0.25f, -1.2f, 2.5f);

        float logitSharp = 0.20f - 1.35f * fSlope + 1.45f * fHighFreq + 1.25f * fGradSharp + 0.55f * fTail - 0.30f * fAniso;
        float logitMotion = -0.35f + 0.95f * fSlope - 1.05f * fHighFreq - 0.85f * fGradSharp + 1.85f * fAniso;
        float logitDefocus = -0.15f + 1.25f * fSlope - 1.20f * fHighFreq - 1.10f * fGradSharp - 0.45f * fTail - 1.15f * fAniso;

        Softmax3(logitSharp, logitMotion, logitDefocus, out float pSharp, out float pMotion, out float pDefocus);

        float logExtent = MathF.Log(1f + Math.Clamp(estimatedExtentPx, 0f, 64f));
        return new BlurCellRaw(pSharp, pMotion, pDefocus, cos2Theta, sin2Theta, logExtent, validWeight);
    }

    private static void BuildLumaPlane(byte[] rgb, int patchSize, float[] dst)
    {
        if (patchSize == FftSize)
        {
            for (int i = 0; i < FftSize * FftSize; i++)
            {
                int o = i * 3;
                dst[i] = (0.2126f * rgb[o] + 0.7152f * rgb[o + 1] + 0.0722f * rgb[o + 2]) * (1f / 255f);
            }
            return;
        }

        float scale = patchSize / (float)FftSize;
        for (int y = 0; y < FftSize; y++)
        {
            int sy = Math.Clamp((int)(y * scale), 0, patchSize - 1);
            int srcRow = sy * patchSize * 3;
            int dstRow = y * FftSize;
            for (int x = 0; x < FftSize; x++)
            {
                int sx = Math.Clamp((int)(x * scale), 0, patchSize - 1);
                int o = srcRow + sx * 3;
                dst[dstRow + x] = (0.2126f * rgb[o] + 0.7152f * rgb[o + 1] + 0.0722f * rgb[o + 2]) * (1f / 255f);
            }
        }
    }

    private static void ComputeSpatialFeatures(
        float[] luma,
        out float highFreqGradRatio,
        out float gradTailRatio,
        out float anisotropy,
        out float cos2Theta,
        out float sin2Theta)
    {
        const int n = FftSize;
        double sumFineGrad = 0;
        double sumCoarseGrad = 0;
        double jxx = 0, jyy = 0, jxy = 0;
        // 128 桶梯度幅值直方图用于 O(N) 精确求 p95 重尾比
        Span<int> hist = stackalloc int[128];
        int count = 0;

        for (int y = 2; y < n - 2; y++)
        {
            int r0 = (y - 1) * n;
            int r1 = y * n;
            int r2 = (y + 1) * n;
            int rm2 = (y - 2) * n;
            int rp2 = (y + 2) * n;

            for (int x = 2; x < n - 2; x++)
            {
                // 1 px 精细一阶差分（对高频锐利边缘敏感）
                float gx1 = luma[r1 + x + 1] - luma[r1 + x - 1];
                float gy1 = luma[r2 + x] - luma[r0 + x];
                float g1 = MathF.Sqrt(gx1 * gx1 + gy1 * gy1);

                // 2 px 较粗差分（散焦与中度拖影仍保留一定粗梯度，但精细/粗梯度比骤降）
                float gx2 = luma[r1 + x + 2] - luma[r1 + x - 2];
                float gy2 = luma[rp2 + x] - luma[rm2 + x];
                float g2 = MathF.Sqrt(gx2 * gx2 + gy2 * gy2);

                sumFineGrad += g1;
                sumCoarseGrad += g2;

                // 结构张量累计（仅对显著边缘，抑制暗部噪声）
                if (g1 > 0.02f)
                {
                    jxx += gx1 * gx1;
                    jyy += gy1 * gy1;
                    jxy += gx1 * gy1;
                }

                int bin = Math.Clamp((int)(g1 * 127f), 0, 127);
                hist[bin]++;
                count++;
            }
        }

        highFreqGradRatio = sumCoarseGrad > 1e-6 ? (float)(sumFineGrad / (sumFineGrad + sumCoarseGrad)) : 0f;

        // 从直方图求 p95 梯度并除以均值梯度得到重尾率
        float meanGrad = count > 0 ? (float)(sumFineGrad / count) : 0f;
        int target95 = (int)(count * 0.95);
        int acc = 0;
        int p95Bin = 0;
        for (int b = 0; b < 128; b++)
        {
            acc += hist[b];
            if (acc >= target95)
            {
                p95Bin = b;
                break;
            }
        }
        float p95Grad = (p95Bin + 0.5f) / 127f;
        gradTailRatio = meanGrad > 1e-4f ? Math.Clamp(p95Grad / meanGrad, 0f, 10f) : 0f;

        // 结构张量相干性（各向异性）：运动拖影令梯度垂直于运动方向高度一致
        double trace = jxx + jyy;
        if (trace > 1e-7)
        {
            double diff = jxx - jyy;
            double rad = Math.Sqrt(diff * diff + 4.0 * jxy * jxy);
            anisotropy = (float)Math.Clamp(rad / trace, 0.0, 1.0);
            // 梯度主方向 2φ = atan2(2*jxy, jxx - jyy)；运动方向 θ = φ + π/2 → 2θ = 2φ + π → 取负号
            if (rad > 1e-9)
            {
                cos2Theta = (float)(-diff / rad);
                sin2Theta = (float)(-2.0 * jxy / rad);
            }
            else
            {
                cos2Theta = 0f;
                sin2Theta = 0f;
            }
        }
        else
        {
            anisotropy = 0f;
            cos2Theta = 0f;
            sin2Theta = 0f;
        }
    }

    private static void ComputeSpectralFeatures(
        float[] luma,
        out float spectralSlope,
        out float highFreqEnergyRatio,
        out float spectralAnisotropy,
        out float motionCos2Theta,
        out float motionSin2Theta,
        out float estimatedExtentPx)
    {
        const int n = FftSize;
        const int half = n / 2;

        // 去均值 + 施加 2D Hann 窗消除块边界十字频谱泄漏
        double mean = 0;
        for (int i = 0; i < luma.Length; i++) mean += luma[i];
        float meanF = (float)(mean / luma.Length);

        var re = new float[n * n];
        var im = new float[n * n];
        for (int y = 0; y < n; y++)
        {
            float wy = HannWindow[y];
            int row = y * n;
            for (int x = 0; x < n; x++)
                re[row + x] = (luma[row + x] - meanF) * wy * HannWindow[x];
        }

        Fft2D(re, im);

        // 统计径向对数功率谱（半径 r ∈ [4, 110]）与 12 个方向扇区能量（[0, π)）
        const int numRadialBins = 24;
        const int numAngleBins = 12;
        Span<double> radialLogSum = stackalloc double[numRadialBins];
        Span<int> radialCount = stackalloc int[numRadialBins];
        Span<double> angleMidEnergy = stackalloc double[numAngleBins];
        Span<int> angleCount = stackalloc int[numAngleBins];

        double totalEnergy = 0;
        double highEnergy = 0;

        for (int ky = 0; ky < n; ky++)
        {
            int fy = ky <= half ? ky : ky - n;
            int row = ky * n;
            for (int kx = 0; kx < n; kx++)
            {
                int fx = kx <= half ? kx : kx - n;
                int r2 = fx * fx + fy * fy;
                if (r2 < 16 || r2 > 115 * 115) continue; // 排除直流极低频与对角线外高频角

                float r = MathF.Sqrt(r2);
                float vr = re[row + kx];
                float vi = im[row + kx];
                double p = (double)vr * vr + (double)vi * vi;

                totalEnergy += p;
                if (r >= 38f) highEnergy += p; // f >= ~0.15 Nyquist

                int rBin = Math.Clamp((int)((MathF.Log(r) - MathF.Log(4f)) / (MathF.Log(115f) - MathF.Log(4f)) * numRadialBins), 0, numRadialBins - 1);
                radialLogSum[rBin] += Math.Log(p + 1e-12);
                radialCount[rBin]++;

                // 中高频扇区能量 [12, 72]：运动模糊在此频带沿运动方向产生明显 sinc² 衰减缺口
                if (r >= 12f && r <= 72f)
                {
                    float angle = MathF.Atan2(fy, fx);
                    if (angle < 0f) angle += MathF.PI;
                    int aBin = Math.Clamp((int)(angle / MathF.PI * numAngleBins), 0, numAngleBins - 1);
                    angleMidEnergy[aBin] += Math.Log(p + 1e-12);
                    angleCount[aBin]++;
                }
            }
        }

        // 线性最小二乘拟合径向对数功率谱斜率：log P(r) ≈ c - α · log(r)
        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        int validBins = 0;
        float logMin = MathF.Log(4f);
        float logSpan = MathF.Log(115f) - logMin;
        for (int b = 0; b < numRadialBins; b++)
        {
            if (radialCount[b] == 0) continue;
            double x = logMin + (b + 0.5) / numRadialBins * logSpan;
            double y = radialLogSum[b] / radialCount[b];
            sumX += x;
            sumY += y;
            sumXX += x * x;
            sumXY += x * y;
            validBins++;
        }

        double denom = validBins * sumXX - sumX * sumX;
        double slope = validBins >= 3 && Math.Abs(denom) > 1e-9
            ? -(validBins * sumXY - sumX * sumY) / denom
            : 2.0;
        spectralSlope = (float)Math.Clamp(slope, 0.5, 8.0);

        highFreqEnergyRatio = totalEnergy > 1e-12 ? (float)(highEnergy / totalEnergy) : 0f;

        // 方向频谱缺口分析（Yitzhaky-Kopeika）：
        // 运动模糊沿运动方向 θ 在频谱中形成能量低谷（最大缺口方向即为运动方向 θ）
        double avgSector = 0;
        int validSectors = 0;
        for (int a = 0; a < numAngleBins; a++)
        {
            if (angleCount[a] > 0)
            {
                angleMidEnergy[a] /= angleCount[a];
                avgSector += angleMidEnergy[a];
                validSectors++;
            }
        }

        if (validSectors >= 6)
        {
            avgSector /= validSectors;
            double sumDeficit = 0;
            double vx = 0, vy = 0;
            double minSec = double.PositiveInfinity, maxSec = double.NegativeInfinity;
            for (int a = 0; a < numAngleBins; a++)
            {
                if (angleCount[a] == 0) continue;
                double val = angleMidEnergy[a];
                if (val < minSec) minSec = val;
                if (val > maxSec) maxSec = val;
                double deficit = Math.Max(0.0, avgSector - val);
                double twoTheta = 2.0 * (a + 0.5) * Math.PI / numAngleBins;
                vx += deficit * Math.Cos(twoTheta);
                vy += deficit * Math.Sin(twoTheta);
                sumDeficit += deficit;
            }

            double spread = Math.Max(0.0, maxSec - minSec);
            double rVec = sumDeficit > 1e-9 ? Math.Sqrt(vx * vx + vy * vy) / sumDeficit : 0.0;
            // 同时要求方向集中度 rVec 与实际对数功率差 spread 都显著（抑制噪声偶然起伏）
            spectralAnisotropy = (float)Math.Clamp(rVec * Math.Clamp(spread / 2.2, 0.0, 1.0), 0.0, 1.0);
            double mag = Math.Sqrt(vx * vx + vy * vy);
            motionCos2Theta = mag > 1e-9 ? (float)(vx / mag) : 0f;
            motionSin2Theta = mag > 1e-9 ? (float)(vy / mag) : 0f;
        }
        else
        {
            spectralAnisotropy = 0f;
            motionCos2Theta = 0f;
            motionSin2Theta = 0f;
        }

        // 由功率谱衰减斜率给出粗略模糊像素尺度估计（供诊断与后续融合）
        estimatedExtentPx = Math.Clamp((spectralSlope - 2.0f) * 3.5f, 0f, 32f);
    }

    private static void Softmax3(float a, float b, float c, out float pa, out float pb, out float pc)
    {
        float m = MathF.Max(a, MathF.Max(b, c));
        float ea = MathF.Exp(a - m);
        float eb = MathF.Exp(b - m);
        float ec = MathF.Exp(c - m);
        float inv = 1f / (ea + eb + ec);
        pa = ea * inv;
        pb = eb * inv;
        pc = ec * inv;
    }

    /// <summary>自包含原位基-2 2D FFT（256×256，先逐行后逐列）。</summary>
    private static void Fft2D(float[] re, float[] im)
    {
        const int n = FftSize;
        var lineRe = new float[n];
        var lineIm = new float[n];

        // 逐行 1D FFT
        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = 0; x < n; x++)
            {
                int br = BitReversed[x];
                lineRe[x] = re[row + br];
                lineIm[x] = im[row + br];
            }
            Fft1DBitReversed(lineRe, lineIm);
            Array.Copy(lineRe, 0, re, row, n);
            Array.Copy(lineIm, 0, im, row, n);
        }

        // 逐列 1D FFT
        for (int x = 0; x < n; x++)
        {
            for (int y = 0; y < n; y++)
            {
                int idx = BitReversed[y] * n + x;
                lineRe[y] = re[idx];
                lineIm[y] = im[idx];
            }
            Fft1DBitReversed(lineRe, lineIm);
            for (int y = 0; y < n; y++)
            {
                int idx = y * n + x;
                re[idx] = lineRe[y];
                im[idx] = lineIm[y];
            }
        }
    }

    private static void Fft1DBitReversed(float[] re, float[] im)
    {
        const int n = FftSize;
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            int step = n / len;
            for (int i = 0; i < n; i += len)
            {
                int tw = 0;
                for (int j = 0; j < half; j++)
                {
                    float wr = TwiddleCos[tw];
                    float wi = TwiddleSin[tw];
                    tw += step;

                    int u = i + j;
                    int v = u + half;
                    float tr = wr * re[v] - wi * im[v];
                    float ti = wr * im[v] + wi * re[v];

                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }
    }

    private static float[] BuildHannWindow(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++)
            w[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (n - 1)));
        return w;
    }

    private static int[] BuildBitReversalTable(int n, int bits)
    {
        var table = new int[n];
        for (int i = 0; i < n; i++)
        {
            int x = i;
            int r = 0;
            for (int b = 0; b < bits; b++)
            {
                r = (r << 1) | (x & 1);
                x >>= 1;
            }
            table[i] = r;
        }
        return table;
    }

    private static float[] BuildTwiddleCos(int n)
    {
        var c = new float[n / 2];
        for (int i = 0; i < c.Length; i++)
            c[i] = MathF.Cos(-2f * MathF.PI * i / n);
        return c;
    }

    private static float[] BuildTwiddleSin(int n)
    {
        var s = new float[n / 2];
        for (int i = 0; i < s.Length; i++)
            s[i] = MathF.Sin(-2f * MathF.PI * i / n);
        return s;
    }
}
