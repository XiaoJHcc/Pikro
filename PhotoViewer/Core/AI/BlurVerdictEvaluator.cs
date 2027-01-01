using System;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Core.AI;

/// <summary>统一模糊/抖动综合判定分类（AI-01 / ANALYSIS-02 / FILM-05 / TOOLS-05）。</summary>
public enum BlurVerdict
{
    /// <summary>有效纹理区域过少，无法可靠判定。</summary>
    Insufficient = 0,

    /// <summary>主体或画面清晰。</summary>
    Sharp = 1,

    /// <summary>存在全局一致的相机运动抖动。</summary>
    MotionBlur = 2,

    /// <summary>存在明显失焦/散焦虚化。</summary>
    Defocus = 3,

    /// <summary>清晰与模糊信号混杂或存在局部主体运动，无法归类为明确废片。</summary>
    Uncertain = 4,
}

/// <summary>可选对焦点归一化提示（用于派生层在读取时加权主体对焦区域，不入库）。</summary>
/// <param name="U">归一化横坐标 ∈ [0, 1]。</param>
/// <param name="V">归一化纵坐标 ∈ [0, 1]。</param>
public readonly record struct BlurFocusHint(double U, double V);

/// <summary>
/// 由 <see cref="BlurAnalysisResult"/> 在读取或展示时现算的派生综合评估（AI-01：绝不入库）。
/// </summary>
public readonly record struct BlurEvaluation(
    BlurVerdict Verdict,
    int ValidCells,
    int TotalCells,
    float ValidRatio,
    float SharpScore,
    float MotionScore,
    float DefocusScore,
    float GlobalDirectionConsistency,
    bool FlagAsBlurred);

/// <summary>
/// 模糊/抖动派生判定评估器（AI-01 / AI-06 / FILM-05）：
/// 结合逐格原始概率、可选 Sony 对焦点区域权重与全图 2θ 方向一致性，在读取时现算综合判定。
/// 调整阈值或失焦徽标开关立即生效，无需重提特征库。
/// </summary>
public static class BlurVerdictEvaluator
{
    /// <summary>最少有效格数门槛。</summary>
    private const int MinValidCells = 3;

    /// <summary>最低有效区域占比门槛。</summary>
    private const float MinValidRatio = 0.04f;

    /// <summary>判定为清晰所需的加权清晰度下限。</summary>
    private const float SharpThreshold = 0.50f;

    /// <summary>判定为运动抖动所需的加权运动概率下限。</summary>
    private const float MotionThreshold = 0.48f;

    /// <summary>判定为全局相机手抖所需的 2θ 方向一致性下限（用于区分三脚架慢门流水/浮云等局部运动）。</summary>
    private const float GlobalConsistencyThreshold = 0.42f;

    /// <summary>判定为失焦所需的加权散焦概率下限。</summary>
    private const float DefocusThreshold = 0.52f;

    /// <summary>
    /// 是否将「失焦」纳入缩略图徽标触发范围（FILM-05）。
    /// 默认开启；若实拍验收中失焦误报偏高，可单点关闭且无需重建特征库。
    /// </summary>
    public static bool IncludeDefocusInBadge { get; set; } = true;

    /// <summary>对原始逐格分析结果现算综合评估与徽标触发结论。</summary>
    public static BlurEvaluation Evaluate(BlurAnalysisResult result, BlurFocusHint? focus = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        int total = result.CellCount;
        if (total <= 0)
            return new BlurEvaluation(BlurVerdict.Insufficient, 0, 0, 0f, 0f, 0f, 0f, 0f, false);

        int validCells = 0;
        bool hierarchical = (result.Flags & BlurAnalysisResult.HierarchicalPooling) != 0;
        double weightSum = 0;
        double sharpSum = 0;
        double motionSum = 0;
        double defocusSum = 0;
        double motionLogOdds = 0;

        double dirWeightSum = 0;
        double dirCosSum = 0;
        double dirSinSum = 0;
        int sharpDominantCells = 0;

        int gw = result.GridWidth;
        int gh = result.GridHeight;

        for (int gy = 0; gy < gh; gy++)
        {
            double cv = (gy + 0.5) / gh;
            for (int gx = 0; gx < gw; gx++)
            {
                var cell = result.GetCell(gx, gy);
                if (cell.ValidWeight <= 0f) continue;

                validCells++;

                // 对焦点加权（主体附近格权重提高至最多 2.2×），保留全局上下文
                double spatialWeight = 1.0;
                if (focus is { } f)
                {
                    double cu = (gx + 0.5) / gw;
                    double du = cu - f.U;
                    double dv = cv - f.V;
                    double dist2 = du * du + dv * dv;
                    spatialWeight = 1.0 + 1.2 * Math.Exp(-dist2 / 0.045);
                }

                double w = cell.ValidWeight * spatialWeight;
                weightSum += w;
                if (hierarchical)
                {
                    // 均方根保留局部合焦主体的证据。两种模糊的对数几率差与训练时的平均 logits 等价。
                    sharpSum += w * cell.SharpProb * cell.SharpProb;
                    motionLogOdds += w * Math.Log(Math.Max(cell.MotionProb, 1e-7) / Math.Max(cell.DefocusProb, 1e-7));
                }
                else
                {
                    sharpSum += w * cell.SharpProb;
                    motionSum += w * cell.MotionProb;
                    defocusSum += w * cell.DefocusProb;
                    if (cell.SharpProb >= 0.55f) sharpDominantCells++;
                }

                // 全局 2θ 方向一致性只在具运动倾向的格上累计（不加对焦点偏置，测真实机身整体一致性）
                if (cell.MotionProb >= 0.30f)
                {
                    double mw = cell.ValidWeight * cell.MotionProb;
                    dirWeightSum += mw;
                    dirCosSum += mw * cell.Cos2Theta;
                    dirSinSum += mw * cell.Sin2Theta;
                }
            }
        }

        float validRatio = validCells / (float)total;
        if (validCells < MinValidCells || validRatio < MinValidRatio || weightSum <= 1e-6)
        {
            return new BlurEvaluation(
                BlurVerdict.Insufficient, validCells, total, validRatio,
                0f, 0f, 0f, 0f, FlagAsBlurred: false);
        }

        float globalConsistency = dirWeightSum > 1e-6
            ? (float)Math.Clamp(Math.Sqrt(dirCosSum * dirCosSum + dirSinSum * dirSinSum) / dirWeightSum, 0.0, 1.0)
            : 0f;
        if (hierarchical)
        {
            float sharp = (float)Math.Sqrt(Math.Clamp(sharpSum / weightSum, 0, 1));
            float motion = (float)((1 - sharp) / (1 + Math.Exp(-motionLogOdds / weightSum)));
            float defocus = 1 - sharp - motion;
            var winner = sharp > 0.5f ? BlurVerdict.Sharp
                : motion > 0.5f ? BlurVerdict.MotionBlur
                : defocus > 0.5f ? BlurVerdict.Defocus
                : BlurVerdict.Uncertain;
            return new BlurEvaluation(winner, validCells, total, validRatio,
                sharp, motion, defocus, globalConsistency, ShouldFlagBadge(winner));
        }

        float sharpScore = (float)Math.Clamp(sharpSum / weightSum, 0.0, 1.0);
        float motionScore = (float)Math.Clamp(motionSum / weightSum, 0.0, 1.0);
        float defocusScore = (float)Math.Clamp(defocusSum / weightSum, 0.0, 1.0);
        float sharpAreaRatio = sharpDominantCells / (float)validCells;

        BlurVerdict verdict;
        if (sharpScore >= SharpThreshold && motionScore < MotionThreshold && defocusScore < DefocusThreshold)
        {
            verdict = BlurVerdict.Sharp;
        }
        else if (motionScore >= MotionThreshold && motionScore >= defocusScore)
        {
            // 风光保护：若画面仍有相当比例清晰静物且运动方向不一致（如慢门流水/浮云/过车），归入 Uncertain 而非机身手抖
            if (globalConsistency < GlobalConsistencyThreshold && sharpAreaRatio >= 0.25f)
                verdict = BlurVerdict.Uncertain;
            else if (globalConsistency >= GlobalConsistencyThreshold || motionScore >= 0.68f)
                verdict = BlurVerdict.MotionBlur;
            else
                verdict = BlurVerdict.Uncertain;
        }
        else if (defocusScore >= DefocusThreshold && defocusScore > motionScore)
        {
            // 若对焦区域或局部有大面积锐利主体（浅景深风光前景/人像），避免把正常虚化背景误判为失焦
            verdict = sharpAreaRatio >= 0.30f && sharpScore >= 0.32f
                ? BlurVerdict.Sharp
                : BlurVerdict.Defocus;
        }
        else
        {
            verdict = BlurVerdict.Uncertain;
        }

        bool flagged = ShouldFlagBadge(verdict);
        return new BlurEvaluation(
            verdict, validCells, total, validRatio,
            sharpScore, motionScore, defocusScore, globalConsistency, flagged);
    }

    /// <summary>该判定是否应点亮缩略图徽标（受 <see cref="IncludeDefocusInBadge"/> 单点控制）。</summary>
    public static bool ShouldFlagBadge(BlurVerdict verdict)
        => verdict == BlurVerdict.MotionBlur || (IncludeDefocusInBadge && verdict == BlurVerdict.Defocus);

    /// <summary>分析栏抖动/失焦瓦片左上角简洁角标文案（ANALYSIS-02）。</summary>
    public static string FormatBadgeLabel(BlurVerdict verdict) => verdict switch
    {
        BlurVerdict.Insufficient => Strings.Analysis.BlurBadgeInsufficient,
        BlurVerdict.Sharp => Strings.Analysis.BlurBadgeSharp,
        BlurVerdict.MotionBlur => Strings.Analysis.BlurBadgeMotion,
        BlurVerdict.Defocus => Strings.Analysis.BlurBadgeDefocus,
        _ => Strings.Analysis.BlurBadgeUncertain,
    };

    /// <summary>缩略图徽标弹出层与工具诊断页使用的完整判定标签（FILM-05 / TOOLS-05）。</summary>
    public static string FormatVerdictLabel(BlurVerdict verdict) => verdict switch
    {
        BlurVerdict.Insufficient => Strings.Tools.DiagVerdictInsufficient,
        BlurVerdict.Sharp => Strings.Tools.DiagVerdictSharp,
        BlurVerdict.MotionBlur => Strings.Tools.DiagVerdictMotionBlur,
        BlurVerdict.Defocus => Strings.Tools.DiagVerdictDefocus,
        _ => Strings.Tools.DiagVerdictUncertain,
    };
}
