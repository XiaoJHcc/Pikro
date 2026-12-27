using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;
using PhotoViewer.Core.Design;
using Windows.Foundation;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// Windows 原生 WinUI 3 矢量文字版 Logo 构建器（STATE-01）：将 <see cref="BrandWordmark.Current"/>
/// 转为 <see cref="ShapePath"/> + <see cref="PathGeometry"/>，任意 DPI 锐利且不拦截主图命中。
/// </summary>
internal static class WindowsWordmarkView
{
    internal static ShapePath Create(Color fillColor, double height)
    {
        var spec = BrandWordmark.Current;
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
        PathFigure? figure = null;

        foreach (var cmd in spec.Commands)
        {
            switch (cmd.Type)
            {
                case BrandPathCommandType.MoveTo:
                    figure = new PathFigure
                    {
                        StartPoint = new Point(cmd.X1, cmd.Y1),
                        IsFilled = true,
                        IsClosed = false,
                    };
                    geometry.Figures.Add(figure);
                    break;
                case BrandPathCommandType.LineTo:
                    figure?.Segments.Add(new LineSegment { Point = new Point(cmd.X1, cmd.Y1) });
                    break;
                case BrandPathCommandType.CubicTo:
                    figure?.Segments.Add(new BezierSegment
                    {
                        Point1 = new Point(cmd.X1, cmd.Y1),
                        Point2 = new Point(cmd.X2, cmd.Y2),
                        Point3 = new Point(cmd.X3, cmd.Y3),
                    });
                    break;
                case BrandPathCommandType.Close:
                    if (figure != null) figure.IsClosed = true;
                    break;
            }
        }

        var path = new ShapePath
        {
            Data = geometry,
            Fill = new SolidColorBrush(fillColor),
            Stretch = Stretch.Uniform,
            Height = height,
            Width = height * spec.AspectRatio,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        AutomationProperties.SetName(path, PhotoHintText.EmptyProductTitle);
        return path;
    }
}
