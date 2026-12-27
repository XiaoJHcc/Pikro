using CoreGraphics;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Apple;

/// <summary>
/// 将共享矢量文字 Logo（<see cref="BrandWordmarkSpec"/>）绘制到 CoreGraphics 上下文的共享工具，
/// 供 macOS（AppKit）与 iOS（UIKit）首屏空态、关于胶囊与品牌展示共用。
/// </summary>
internal static class AppleWordmarkPath
{
    /// <summary>按给定规格与目标矩形生成填充路径（保持纵横比居中缩放）。</summary>
    internal static CGPath CreatePath(BrandWordmarkSpec spec, CGRect bounds)
    {
        var path = new CGPath();
        if (spec.Width <= 0 || spec.Height <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
            return path;

        nfloat scale = (nfloat)Math.Min((double)bounds.Width / spec.Width, (double)bounds.Height / spec.Height);
        nfloat drawWidth = (nfloat)(spec.Width * (double)scale);
        nfloat drawHeight = (nfloat)(spec.Height * (double)scale);
        nfloat offsetX = bounds.X + (bounds.Width - drawWidth) / 2f;
        nfloat offsetY = bounds.Y + (bounds.Height - drawHeight) / 2f;

        var transform = CGAffineTransform.MakeScale(scale, scale);
        transform.Translate(offsetX / scale, offsetY / scale);

        foreach (var cmd in spec.Commands)
        {
            switch (cmd.Type)
            {
                case BrandPathCommandType.MoveTo:
                    path.MoveToPoint(transform, cmd.X1, cmd.Y1);
                    break;
                case BrandPathCommandType.LineTo:
                    path.AddLineToPoint(transform, cmd.X1, cmd.Y1);
                    break;
                case BrandPathCommandType.CubicTo:
                    path.AddCurveToPoint(transform, cmd.X1, cmd.Y1, cmd.X2, cmd.Y2, cmd.X3, cmd.Y3);
                    break;
                case BrandPathCommandType.Close:
                    path.CloseSubpath();
                    break;
            }
        }

        return path;
    }

    /// <summary>以 nonzero 填充规则在目标矩形内绘制矢量文字 Logo。</summary>
    internal static void Draw(CGContext context, BrandWordmarkSpec spec, CGRect bounds, CGColor color)
    {
        using var path = CreatePath(spec, bounds);
        context.SaveState();
        context.SetShouldAntialias(true);
        context.SetAllowsAntialiasing(true);
        context.SetFillColor(color);
        context.AddPath(path);
        context.FillPath();
        context.RestoreState();
    }
}
