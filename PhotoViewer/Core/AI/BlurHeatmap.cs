using System;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 模糊/抖动分析的统一派生热力图生成器（AI-01 / ANALYSIS-02 / TOOLS-05）：
/// 锐度瓦片采用 Viridis 渲染逐格 <c>sharp_prob</c>；抖动/失焦瓦片采用设计令牌
/// <c>color.analysis.blur.{sharp,defocus,motion,invalid}</c> 渲染四态热力图，放大交原生最近邻。
/// </summary>
public static class BlurHeatmap
{
    /// <summary>生成逐格清晰度概率热力图（Viridis 配色，无效低纹理格置 0 深底）。</summary>
    public static DecodedImage BuildSharpnessMap(BlurAnalysisResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        int count = result.CellCount;
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            var cell = result.GetCellAt(i);
            values[i] = cell.ValidWeight > 0f ? Math.Clamp(cell.SharpProb, 0f, 1f) : 0f;
        }
        return HeatmapBitmapBuilder.BuildViridis(values, result.GridWidth, result.GridHeight);
    }

    /// <summary>
    /// 生成四态抖动/失焦热力图（清晰 / 散焦 / 运动抖动 / 无效低纹理暗灰），
    /// 配色唯一来源为 <see cref="DesignTokens"/> 的 <c>color.analysis.blur.*</c> 令牌。
    /// </summary>
    public static DecodedImage BuildBlurMap(BlurAnalysisResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        int w = result.GridWidth;
        int h = result.GridHeight;
        var pixels = new byte[w * h * 4];

        UnpackColor(DesignTokens.ColorAnalysisBlurSharp, out byte sR, out byte sG, out byte sB);
        UnpackColor(DesignTokens.ColorAnalysisBlurMotion, out byte mR, out byte mG, out byte mB);
        UnpackColor(DesignTokens.ColorAnalysisBlurDefocus, out byte dR, out byte dG, out byte dB);
        UnpackColor(DesignTokens.ColorAnalysisBlurInvalid, out byte iR, out byte iG, out byte iB);

        for (int i = 0; i < w * h; i++)
        {
            var cell = result.GetCellAt(i);
            byte r, g, b;
            if (cell.ValidWeight <= 0f)
            {
                r = iR; g = iG; b = iB;
            }
            else
            {
                // 按三类概率加权混合并偏向主导态，既保持四态高辨识度又反映置信过渡
                float pS = Math.Clamp(cell.SharpProb, 0f, 1f);
                float pM = Math.Clamp(cell.MotionProb, 0f, 1f);
                float pD = Math.Clamp(cell.DefocusProb, 0f, 1f);
                float sum = pS + pM + pD;
                if (sum <= 1e-6f)
                {
                    r = iR; g = iG; b = iB;
                }
                else
                {
                    // 温度锐化（γ=1.8）让主导状态色清晰可辨，不确定边界平滑过渡
                    float wS = MathF.Pow(pS / sum, 1.8f);
                    float wM = MathF.Pow(pM / sum, 1.8f);
                    float wD = MathF.Pow(pD / sum, 1.8f);
                    float inv = 1f / (wS + wM + wD);
                    wS *= inv;
                    wM *= inv;
                    wD *= inv;

                    // 轻微按 validWeight 调制低对比度格向暗灰过渡
                    float alpha = 0.45f + 0.55f * Math.Clamp(cell.ValidWeight, 0f, 1f);
                    float rf = (wS * sR + wM * mR + wD * dR) * alpha + iR * (1f - alpha);
                    float gf = (wS * sG + wM * mG + wD * dG) * alpha + iG * (1f - alpha);
                    float bf = (wS * sB + wM * mB + wD * dB) * alpha + iB * (1f - alpha);

                    r = (byte)Math.Clamp((int)MathF.Round(rf), 0, 255);
                    g = (byte)Math.Clamp((int)MathF.Round(gf), 0, 255);
                    b = (byte)Math.Clamp((int)MathF.Round(bf), 0, 255);
                }
            }

            int o = i * 4;
            pixels[o + 0] = b;
            pixels[o + 1] = g;
            pixels[o + 2] = r;
            pixels[o + 3] = 255;
        }

        return new DecodedImage(pixels, w, h, w * 4, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    private static void UnpackColor(uint argb, out byte r, out byte g, out byte b)
    {
        r = (byte)((argb >> 16) & 0xFF);
        g = (byte)((argb >> 8) & 0xFF);
        b = (byte)(argb & 0xFF);
    }
}
