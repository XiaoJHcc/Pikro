using CoreGraphics;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// iOS / iPadOS 矢量文字版 Logo 视图（STATE-01 / SETTINGS-18）：纯 CoreGraphics 矢量绘制，
/// 支持指定目标高度驱动 AutoLayout <see cref="IntrinsicContentSize"/>，默认不拦截触摸。
/// </summary>
internal sealed class iOSWordmarkView : UIView
{
    private UIColor _fillColor = iOSColors.FromToken(DesignTokens.ColorTextPrimary);
    private double _preferredHeight;

    public iOSWordmarkView(double preferredHeight = 0)
    {
        _preferredHeight = preferredHeight;
        Opaque = false;
        BackgroundColor = UIColor.Clear;
        ContentMode = UIViewContentMode.Redraw;
        UserInteractionEnabled = false;
        IsAccessibilityElement = true;
        AccessibilityTraits = UIAccessibilityTrait.Image;
        AccessibilityLabel = PhotoHintText.EmptyProductTitle;
    }

    /// <summary>填充色；默认取 <c>color.text.primary</c>。</summary>
    public UIColor FillColor
    {
        get => _fillColor;
        set
        {
            _fillColor = value;
            SetNeedsDisplay();
        }
    }

    /// <summary>用于 AutoLayout 的固有高度（pt）；0 表示仅由父视图 Frame 决定。</summary>
    public double PreferredHeight
    {
        get => _preferredHeight;
        set
        {
            if (Math.Abs(_preferredHeight - value) < 0.01) return;
            _preferredHeight = value;
            InvalidateIntrinsicContentSize();
            SetNeedsDisplay();
        }
    }

    public override CGSize IntrinsicContentSize
    {
        get
        {
            if (_preferredHeight <= 0) return base.IntrinsicContentSize;
            var spec = BrandWordmark.Current;
            return new CGSize(_preferredHeight * spec.AspectRatio, _preferredHeight);
        }
    }

    public override void Draw(CGRect rect)
    {
        var context = UIGraphics.GetCurrentContext();
        if (context == null) return;
        AppleWordmarkPath.Draw(context, BrandWordmark.Current, Bounds, _fillColor.CGColor);
    }
}
