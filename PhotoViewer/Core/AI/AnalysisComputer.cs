using System;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 派生层现算器：把 <see cref="AnalysisDataReader.Result"/> 转成 <see cref="AnalysisResultCache.Entry"/> —
/// 执行 PCA-RGB / 默认中心 cosine / 锐度概率热力图 / 抖动与失焦四态热力图 / 综合模糊判定。
/// 纯函数、无状态、线程安全（AI-01）。
/// </summary>
public static class AnalysisComputer
{
    /// <summary>默认 patch 网格边长（仅兼容无动态尺寸的旧引用；实际网格随特征条目携带）。</summary>
#if PHOTOVIEWER_DINO
    public const int PatchGridPixels = PatchHeatmap.Grid;
#else
    public const int PatchGridPixels = 32;
#endif

    /// <summary>
    /// 把读库结果或即时原始结果转成可缓存的派生数据（4 张诊断位图 + 模糊综合评估 + patch tokens）。
    /// 缺数据的部分对应字段留 null，UI 端以「未提取」占位。
    /// </summary>
    public static AnalysisResultCache.Entry Compute(AnalysisDataReader.Result data)
    {
        ArgumentNullException.ThrowIfNull(data);

        DecodedImage? sharpnessBmp = null;
        DecodedImage? blurBmp = null;
        BlurEvaluation? blurEval = null;
        ShakeVerdict? legacyVerdict = null;
        string? blurEngineId = data.BlurEngineId;
        int imgW = data.ImageWidth;
        int imgH = data.ImageHeight;
        double aspect = imgW > 0 && imgH > 0 ? (double)imgW / imgH : 1.0;

        if (data.Blur != null)
        {
            sharpnessBmp = BlurHeatmap.BuildSharpnessMap(data.Blur);
            blurBmp = BlurHeatmap.BuildBlurMap(data.Blur);
            blurEval = BlurVerdictEvaluator.Evaluate(data.Blur, data.FocusHint);
            if (imgW <= 0 || imgH <= 0)
                aspect = data.Blur.GridHeight > 0 ? (double)data.Blur.GridWidth / data.Blur.GridHeight : 1.0;
        }
        else if (data.CvGrid != null && imgW > 0 && imgH > 0)
        {
            float diagonal = MathF.Sqrt((float)imgW * imgW + (float)imgH * imgH);
            var sharpness = CvHeatmap.BuildSharpness(data.CvGrid);
            sharpnessBmp = HeatmapBitmapBuilder.BuildViridis(sharpness, CvGridResult.GridSize, CvGridResult.GridSize);
            var shakeField = CvHeatmap.BuildShakeField(data.CvGrid, diagonal);
            blurBmp = CvHeatmap.BuildShakeHeatmap(shakeField);
            var rigid = CvHeatmap.FitRigidMotion(shakeField);
            legacyVerdict = ShakeClassifier.Classify(rigid, diagonal);
            blurEngineId ??= data.CvGrid.Version;
        }

        DecodedImage? pcaBmp = null;
        DecodedImage? cosineBmp = null;
        int patchW = 0;
        int patchH = 0;
        int patchDim = 0;
#if PHOTOVIEWER_DINO
        if (data.Patches != null)
        {
            patchW = data.PatchGridWidth;
            patchH = data.PatchGridHeight;
            patchDim = data.PatchFeatureDim;
            if (patchW <= 0 || patchH <= 0 || patchDim <= 0)
            {
                var spec = VisionModelRegistry.ActiveSpec;
                if (spec.HasPatches && data.Patches.Length == spec.ExpectedPatchElementCount)
                {
                    patchW = spec.PatchGridWidth;
                    patchH = spec.PatchGridHeight;
                    patchDim = spec.FeatureDim;
                }
                else if (data.Patches.Length == PatchHeatmap.Tokens * PatchHeatmap.Dim)
                {
                    patchW = PatchHeatmap.Grid;
                    patchH = PatchHeatmap.Grid;
                    patchDim = PatchHeatmap.Dim;
                }
            }

            if (patchW > 0 && patchH > 0 && patchDim > 0
                && data.Patches.Length == checked(patchW * patchH * patchDim))
            {
                var pcaRgb = PatchHeatmap.ComputePcaRgb(data.Patches, patchW, patchH, patchDim);
                pcaBmp = HeatmapBitmapBuilder.BuildRgb(pcaRgb, patchW, patchH);

                int rx = patchW / 2;
                int ry = patchH / 2;
                var cos = PatchHeatmap.ComputeRefCosine(data.Patches, patchW, patchH, patchDim, rx, ry);
                cosineBmp = HeatmapBitmapBuilder.BuildViridis(cos, patchW, patchH);
            }
            else
            {
                patchW = 0;
                patchH = 0;
                patchDim = 0;
            }
        }
#endif

        return new AnalysisResultCache.Entry
        {
            AspectRatio = aspect > 0 ? aspect : 1.0,
            PcaBmp = pcaBmp,
            CenterCosineBmp = cosineBmp,
            SharpnessBmp = sharpnessBmp,
            BlurBmp = blurBmp,
            Blur = data.Blur,
            CvGrid = data.CvGrid,
            BlurEvaluation = blurEval,
            LegacyShakeVerdict = legacyVerdict,
            BlurEngineId = blurEngineId,
            Patches = patchW > 0 ? data.Patches : null,
            PatchGridWidth = patchW,
            PatchGridHeight = patchH,
            PatchFeatureDim = patchDim,
        };
    }
}
