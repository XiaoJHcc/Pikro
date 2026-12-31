using System;
using System.Globalization;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;

namespace PhotoViewer.ViewModels.Analysis;

/// <summary>
/// 诊断页共用结构化文本格式化（TOOLS-05 / COPY-03）：
/// DINO 与 CV 诊断 presenter 输出同一份「标签：数值」模糊分析文本，
/// 快门参考直接读取已加载 EXIF 且仅作展示，判定标签与缩略图徽标同源。
/// </summary>
internal static class DiagnosticTextFormatter
{
    /// <summary>把模糊/抖动评估结果格式化为 8 行结构化文本。</summary>
    public static string FormatBlurAnalysis(BlurEvaluation evaluation, ExifData? exif, string engineId)
    {
        string verdictLabel = BlurVerdictEvaluator.FormatVerdictLabel(evaluation.Verdict);
        string shutterText = FormatShutter(exif);
        string engineText = string.IsNullOrWhiteSpace(engineId) ? "—" : engineId;

        return string.Join('\n',
            Strings.Tools.DiagBlurValidCells(
                evaluation.ValidCells,
                evaluation.TotalCells,
                Fixed(evaluation.ValidRatio * 100f, 1)),
            Strings.Tools.DiagBlurSharpness(Fixed(evaluation.SharpScore * 100f, 1)),
            Strings.Tools.DiagBlurMotion(Fixed(evaluation.MotionScore * 100f, 1)),
            Strings.Tools.DiagBlurDefocus(Fixed(evaluation.DefocusScore * 100f, 1)),
            Strings.Tools.DiagBlurConsistency(Fixed(evaluation.GlobalDirectionConsistency, 2)),
            Strings.Tools.DiagBlurShutter(shutterText),
            Strings.Tools.DiagBlurEngine(engineText),
            Strings.Tools.DiagBlurVerdict(verdictLabel));
    }

    private static string FormatShutter(ExifData? exif)
    {
        if (exif?.ExposureTime is not { } exp) return "—";
        double seconds = exp.ToDouble();
        if (!double.IsFinite(seconds) || seconds <= 0) return "—";
        if (seconds < 1.0)
        {
            long denom = Math.Max(1L, (long)Math.Round(1.0 / seconds));
            return $"1/{denom.ToString(CultureInfo.InvariantCulture)}s";
        }
        return $"{seconds.ToString("0.#", CultureInfo.InvariantCulture)}s";
    }

    private static string Fixed(float value, int decimals)
        => value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
