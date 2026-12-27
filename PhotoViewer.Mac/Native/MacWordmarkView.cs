using AppKit;
using CoreGraphics;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// macOS 矢量文字版 Logo 视图（STATE-01）：纯 CoreGraphics 矢量渲染，任意 DPI 锐利，
/// 透传全部鼠标命中（不拦截首屏点按与拖入）。
/// </summary>
internal sealed class MacWordmarkView : NSView
{
    private NSColor _fillColor = MacDesignColors.Argb(DesignTokens.ColorImageHintLogo);

    public MacWordmarkView()
    {
        AccessibilityElement = true;
        AccessibilityRole = NSAccessibilityRoles.ImageRole;
        AccessibilityLabel = PhotoHintText.EmptyProductTitle;
    }

    public override bool IsFlipped => true;

    public NSColor FillColor
    {
        get => _fillColor;
        set
        {
            _fillColor = value;
            NeedsDisplay = true;
        }
    }

    public override NSView? HitTest(CGPoint aPoint) => null;

    public override void DrawRect(CGRect dirtyRect)
    {
        var context = NSGraphicsContext.CurrentContext?.CGContext;
        if (context == null) return;
        AppleWordmarkPath.Draw(context, BrandWordmark.Current, Bounds, _fillColor.CGColor);
    }
}
