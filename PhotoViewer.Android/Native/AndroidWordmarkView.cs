using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 矢量文字版 Logo 视图（STATE-01 / SETTINGS-18）：将共享 <see cref="BrandWordmark.Current"/>
/// 以 <see cref="Path.FillType.Winding"/> 抗锯齿绘制，任意密度清晰，默认不拦截点击。
/// </summary>
internal sealed class AndroidWordmarkView : View
{
    private readonly BrandWordmarkSpec _spec = BrandWordmark.Current;
    private readonly Path _unitPath;
    private readonly Path _drawPath = new();
    private readonly Matrix _matrix = new();
    private readonly Paint _paint;
    private double _targetHeightDp;

    public AndroidWordmarkView(Context context, double targetHeightDp = 0, Color? fillColor = null) : base(context)
    {
        _targetHeightDp = targetHeightDp;
        _unitPath = BuildUnitPath(_spec);
        _paint = new Paint(PaintFlags.AntiAlias)
        {
            Color = fillColor ?? AndroidUiTheme.TextPrimary,
        };
        _paint.SetStyle(Paint.Style.Fill);
        Clickable = false;
        Focusable = false;
        ContentDescription = PhotoHintText.EmptyProductTitle;
    }

    public Color FillColor
    {
        get => _paint.Color;
        set
        {
            _paint.Color = value;
            Invalidate();
        }
    }

    public double TargetHeightDp
    {
        get => _targetHeightDp;
        set
        {
            if (Math.Abs(_targetHeightDp - value) < 0.01) return;
            _targetHeightDp = value;
            RequestLayout();
            Invalidate();
        }
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int wMode = (int)MeasureSpec.GetMode(widthMeasureSpec);
        int wSize = MeasureSpec.GetSize(widthMeasureSpec);
        int hMode = (int)MeasureSpec.GetMode(heightMeasureSpec);
        int hSize = MeasureSpec.GetSize(heightMeasureSpec);

        if (wMode == (int)MeasureSpecMode.Exactly && hMode == (int)MeasureSpecMode.Exactly)
        {
            SetMeasuredDimension(wSize, hSize);
            return;
        }

        double desiredH = _targetHeightDp > 0
            ? AndroidUiTheme.Dp(Context!, _targetHeightDp)
            : (hMode != (int)MeasureSpecMode.Unspecified ? hSize : AndroidUiTheme.Dp(Context!, DesignTokens.ImageHintLogoHeight));
        double maxW = wMode == (int)MeasureSpecMode.Unspecified ? double.PositiveInfinity : wSize;
        var (fitW, fitH) = _spec.Fit(desiredH, maxW);
        int measuredW = wMode == (int)MeasureSpecMode.Exactly ? wSize : Math.Max(1, (int)Math.Ceiling(fitW));
        int measuredH = hMode == (int)MeasureSpecMode.Exactly ? hSize : Math.Max(1, (int)Math.Ceiling(fitH));
        SetMeasuredDimension(measuredW, measuredH);
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Width <= 0 || Height <= 0 || _spec.Width <= 0 || _spec.Height <= 0) return;

        float scale = (float)Math.Min(Width / _spec.Width, Height / _spec.Height);
        float drawW = (float)(_spec.Width * scale);
        float drawH = (float)(_spec.Height * scale);
        float offsetX = (Width - drawW) / 2f;
        float offsetY = (Height - drawH) / 2f;

        _matrix.Reset();
        _matrix.PostScale(scale, scale);
        _matrix.PostTranslate(offsetX, offsetY);
        _drawPath.Reset();
        _unitPath.Transform(_matrix, _drawPath);
        canvas.DrawPath(_drawPath, _paint);
    }

    private static Path BuildUnitPath(BrandWordmarkSpec spec)
    {
        var path = new Path();
        path.SetFillType(Path.FillType.Winding!);
        foreach (var cmd in spec.Commands)
        {
            switch (cmd.Type)
            {
                case BrandPathCommandType.MoveTo:
                    path.MoveTo(cmd.X1, cmd.Y1);
                    break;
                case BrandPathCommandType.LineTo:
                    path.LineTo(cmd.X1, cmd.Y1);
                    break;
                case BrandPathCommandType.CubicTo:
                    path.CubicTo(cmd.X1, cmd.Y1, cmd.X2, cmd.Y2, cmd.X3, cmd.Y3);
                    break;
                case BrandPathCommandType.Close:
                    path.Close();
                    break;
            }
        }
        return path;
    }
}
