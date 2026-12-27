using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.iOS.Native;
using UIKit;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// 移动端设置页底部的「关于 Pikro」液态玻璃胶囊按钮（SETTINGS-18）：
/// 使用 iOS 26 原生交互式 <see cref="UIGlassEffect"/> 胶囊底座，采用显式几何测量与帧排版，
/// 避免 <see cref="UIVisualEffectView.ContentView"/> 反向撑开 AutoLayout 导致的错位与截断。
/// </summary>
internal sealed class iOSAboutCapsuleButton : UIVisualEffectView
{
    private const double CapsuleHeight = 42;
    private const double HorizontalPadding = 18;
    private const double ItemSpacing = 6;
    private const double WordmarkHeight = 12.5;

    private readonly UIButton _hitButton;
    private readonly UILabel _prefixLabel;
    private readonly iOSWordmarkView _wordmark;

    public iOSAboutCapsuleButton(Action onTap)
        : base(new UIGlassEffect { Interactive = true })
    {
        CornerConfiguration = UICornerConfiguration.CreateCapsule();
        BackgroundColor = UIColor.Clear;

        _prefixLabel = new UILabel
        {
            Text = Strings.Settings.AboutPrefix,
            Font = UIFont.SystemFontOfSize(14, UIFontWeight.Regular)!,
            TextColor = UIColor.SecondaryLabel,
            UserInteractionEnabled = false,
            LineBreakMode = UILineBreakMode.Clip,
        };
        _wordmark = new iOSWordmarkView(WordmarkHeight)
        {
            FillColor = UIColor.SecondaryLabel,
        };

        _hitButton = UIButton.FromType(UIButtonType.System);
        _hitButton.Configuration = UIButtonConfiguration.PlainButtonConfiguration;
        _hitButton.AccessibilityLabel = Strings.Settings.AboutTitle(PhotoHintText.EmptyProductTitle);
        _hitButton.TouchUpInside += (_, _) => onTap();

        ContentView.AddSubview(_hitButton);
        ContentView.AddSubview(_prefixLabel);
        ContentView.AddSubview(_wordmark);
    }

    /// <summary>根据当前文案与字标宽度计算完整不截断的胶囊尺寸。</summary>
    internal CGSize MeasureSize(double maxWidth)
    {
        var labelSize = _prefixLabel.SizeThatFits(new CGSize(nfloat.MaxValue, (nfloat)CapsuleHeight));
        double maxLogoWidth = Math.Max(40, maxWidth - HorizontalPadding * 2 - (double)labelSize.Width - ItemSpacing);
        var (logoW, _) = BrandWordmark.Current.Fit(WordmarkHeight, maxLogoWidth);
        double totalWidth = Math.Ceiling(HorizontalPadding * 2 + (double)labelSize.Width + ItemSpacing + logoW);
        return new CGSize(Math.Min(totalWidth, Math.Max(88, maxWidth)), CapsuleHeight);
    }

    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        var bounds = ContentView.Bounds;
        _hitButton.Frame = bounds;

        var labelSize = _prefixLabel.SizeThatFits(new CGSize(nfloat.MaxValue, bounds.Height));
        double labelW = Math.Ceiling((double)labelSize.Width);
        double labelH = Math.Ceiling((double)labelSize.Height);
        double maxLogoW = Math.Max(20, (double)bounds.Width - HorizontalPadding * 2 - labelW - ItemSpacing);
        var (logoW, logoH) = BrandWordmark.Current.Fit(WordmarkHeight, maxLogoW);

        double contentW = labelW + ItemSpacing + logoW;
        double startX = ((double)bounds.Width - contentW) / 2.0;
        double midY = (double)bounds.Height / 2.0;

        _prefixLabel.Frame = new CGRect(startX, midY - labelH / 2.0, labelW, labelH);
        _wordmark.Frame = new CGRect(startX + labelW + ItemSpacing, midY - logoH / 2.0, logoW, logoH);
    }
}

/// <summary>
/// 设置根页底部容器：随 <see cref="UITableView"/> 宽度变化实时将「关于」液态玻璃胶囊水平居中。
/// </summary>
internal sealed class iOSAboutFooterView : UIView
{
    private const double TopMargin = 20;
    private const double BottomMargin = 24;
    private const double HorizontalInset = 24;
    private readonly iOSAboutCapsuleButton _capsule;

    public iOSAboutFooterView(Action onTap)
        : base(new CGRect(0, 0, 320, TopMargin + 44 + BottomMargin))
    {
        BackgroundColor = UIColor.Clear;
        AutoresizingMask = UIViewAutoresizing.FlexibleWidth;
        _capsule = new iOSAboutCapsuleButton(onTap);
        AddSubview(_capsule);
    }

    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        double availW = Math.Max(120, (double)Bounds.Width - HorizontalInset * 2);
        var size = _capsule.MeasureSize(availW);
        var rect = new CGRect(((double)Bounds.Width - (double)size.Width) / 2.0, TopMargin, size.Width, size.Height);
        iOSViewGeometry.SetRectIfNeeded(_capsule, rect);
    }
}

/// <summary>
/// 关于页内的 GitHub 液态玻璃胶囊按钮：采用显式测量与 <see cref="LayoutSubviews"/> 精准排布图标、文案与外链箭头。
/// </summary>
internal sealed class iOSGitHubCapsuleButton : UIVisualEffectView
{
    private const double CapsuleHeight = 42;
    private const double HorizontalPadding = 18;
    private const double ItemSpacing = 8;
    private const double MarkSize = 16;
    private const double ArrowSize = 12;

    private readonly UIButton _hitButton;
    private readonly UIImageView _mark;
    private readonly UILabel _title;
    private readonly UIImageView _arrow;

    public iOSGitHubCapsuleButton(UIImage markImage, Action onTap)
        : base(new UIGlassEffect { Interactive = true })
    {
        CornerConfiguration = UICornerConfiguration.CreateCapsule();
        BackgroundColor = UIColor.Clear;

        _mark = new UIImageView(markImage)
        {
            ContentMode = UIViewContentMode.ScaleAspectFit,
            TintColor = UIColor.SecondaryLabel,
            UserInteractionEnabled = false,
        };
        _title = new UILabel
        {
            Text = Strings.Settings.AboutGithub,
            Font = UIFont.SystemFontOfSize(14, UIFontWeight.Regular)!,
            TextColor = UIColor.SecondaryLabel,
            UserInteractionEnabled = false,
            LineBreakMode = UILineBreakMode.Clip,
        };
        var arrowConfig = UIImageSymbolConfiguration.Create(11, UIImageSymbolWeight.Medium);
        _arrow = new UIImageView(UIImage.GetSystemImage("arrow.up.right", arrowConfig))
        {
            ContentMode = UIViewContentMode.ScaleAspectFit,
            TintColor = UIColor.TertiaryLabel,
            UserInteractionEnabled = false,
        };

        _hitButton = UIButton.FromType(UIButtonType.System);
        _hitButton.Configuration = UIButtonConfiguration.PlainButtonConfiguration;
        _hitButton.AccessibilityLabel = Strings.Settings.AboutGithub;
        _hitButton.TouchUpInside += (_, _) => onTap();

        ContentView.AddSubview(_hitButton);
        ContentView.AddSubview(_mark);
        ContentView.AddSubview(_title);
        ContentView.AddSubview(_arrow);
    }

    internal CGSize MeasureSize(double maxWidth)
    {
        var titleSize = _title.SizeThatFits(new CGSize(nfloat.MaxValue, (nfloat)CapsuleHeight));
        double totalWidth = Math.Ceiling(HorizontalPadding * 2 + MarkSize + ItemSpacing + (double)titleSize.Width + ItemSpacing + ArrowSize);
        return new CGSize(Math.Min(totalWidth, Math.Max(120, maxWidth)), CapsuleHeight);
    }

    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        var bounds = ContentView.Bounds;
        _hitButton.Frame = bounds;

        var titleSize = _title.SizeThatFits(new CGSize(nfloat.MaxValue, bounds.Height));
        double titleW = Math.Ceiling((double)titleSize.Width);
        double titleH = Math.Ceiling((double)titleSize.Height);
        double contentW = MarkSize + ItemSpacing + titleW + ItemSpacing + ArrowSize;
        double x = ((double)bounds.Width - contentW) / 2.0;
        double midY = (double)bounds.Height / 2.0;

        _mark.Frame = new CGRect(x, midY - MarkSize / 2.0, MarkSize, MarkSize);
        x += MarkSize + ItemSpacing;
        _title.Frame = new CGRect(x, midY - titleH / 2.0, titleW, titleH);
        x += titleW + ItemSpacing;
        _arrow.Frame = new CGRect(x, midY - ArrowSize / 2.0, ArrowSize, ArrowSize);
    }
}

/// <summary>
/// 移动端品牌关于弹窗（SETTINGS-18）：展示应用图标、大号矢量文字版 Logo、版本号/构建号与 GitHub 链接。
/// 直接以 <see cref="UIModalPresentationStyle.PageSheet"/> 弹出，显式帧布局配内置 <see cref="UIScrollView"/>，
/// 确保竖屏舒展无截断、横屏与大号动态字体可流畅滚动，不提交也不中断外层设置工作副本。
/// </summary>
internal sealed class iOSAboutViewController : UIViewController
{
    private const double IconSize = 80;
    private const double IconCornerRadius = 18;
    private const double WordmarkHeight = 26;
    private const double CloseButtonSize = 40;
    private const double SheetHeight = 392;

    private UIScrollView _scroll = null!;
    private UIView _content = null!;
    private UIView _iconShadow = null!;
    private UIImageView _iconView = null!;
    private iOSWordmarkView _wordmark = null!;
    private UILabel _versionLabel = null!;
    private iOSGitHubCapsuleButton _githubButton = null!;
    private UILabel _copyrightLabel = null!;
    private UIButton _closeButton = null!;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
        View!.BackgroundColor = UIColor.SystemGroupedBackground;

        _scroll = new UIScrollView
        {
            BackgroundColor = UIColor.Clear,
            AlwaysBounceVertical = false,
            ShowsHorizontalScrollIndicator = false,
        };
        _content = new UIView { BackgroundColor = UIColor.Clear };
        _scroll.AddSubview(_content);
        View.AddSubview(_scroll);

        _iconShadow = new UIView { BackgroundColor = UIColor.Clear };
        _iconShadow.Layer.ShadowColor = UIColor.Black.CGColor;
        _iconShadow.Layer.ShadowOpacity = 0.35f;
        _iconShadow.Layer.ShadowRadius = 14f;
        _iconShadow.Layer.ShadowOffset = new CGSize(0, 6);

        _iconView = new UIImageView
        {
            Image = UIImage.FromBundle("AboutAppIcon"),
            ContentMode = UIViewContentMode.ScaleAspectFit,
            ClipsToBounds = true,
        };
        _iconView.Layer.CornerRadius = (nfloat)IconCornerRadius;
        _iconView.Layer.CornerCurve = CACornerCurve.Continuous;
        _iconShadow.AddSubview(_iconView);

        _wordmark = new iOSWordmarkView(WordmarkHeight)
        {
            FillColor = iOSColors.FromToken(DesignTokens.ColorTextPrimary),
        };

        _versionLabel = new UILabel
        {
            Text = FormatVersionText(),
            Font = UIFont.MonospacedDigitSystemFontOfSize(13, UIFontWeight.Regular)!,
            TextColor = UIColor.TertiaryLabel,
            TextAlignment = UITextAlignment.Center,
            Lines = 0,
        };

        _githubButton = new iOSGitHubCapsuleButton(RenderGitHubMark(16), () =>
        {
            using var url = new NSUrl(BrandWordmark.GitHubUrl);
            UIApplication.SharedApplication.OpenUrl(url, new UIApplicationOpenUrlOptions(), null);
        });

        _copyrightLabel = new UILabel
        {
            Text = BrandWordmark.Copyright,
            Font = UIFont.SystemFontOfSize(11, UIFontWeight.Regular)!,
            TextColor = UIColor.FromWhiteAlpha(1f, 0.30f),
            TextAlignment = UITextAlignment.Center,
            Lines = 0,
        };

        _content.AddSubview(_iconShadow);
        _content.AddSubview(_wordmark);
        _content.AddSubview(_versionLabel);
        _content.AddSubview(_githubButton);
        _content.AddSubview(_copyrightLabel);

        _closeButton = iOSGlassButtons.Round("xmark", Strings.Dialog.Cancel, () => DismissViewController(true, null));
        View.AddSubview(_closeButton);
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        var bounds = View!.Bounds;
        var safe = View.SafeAreaInsets;
        double width = (double)bounds.Width;
        double height = (double)bounds.Height;
        if (width <= 0 || height <= 0) return;

        _scroll.Frame = bounds;
        _closeButton.Frame = new CGRect(
            width - Math.Max(16.0, (double)safe.Right + 16.0) - CloseButtonSize,
            Math.Max(16.0, (double)safe.Top + 12.0),
            CloseButtonSize,
            CloseButtonSize);

        double horizontalInset = Math.Max(28.0, Math.Max((double)safe.Left, (double)safe.Right) + 24.0);
        double maxContentWidth = Math.Max(120.0, width - horizontalInset * 2);

        var (logoW, logoH) = BrandWordmark.Current.Fit(WordmarkHeight, maxContentWidth);
        var versionSize = _versionLabel.SizeThatFits(new CGSize((nfloat)maxContentWidth, nfloat.MaxValue));
        double versionH = Math.Ceiling((double)versionSize.Height);
        var githubSize = _githubButton.MeasureSize(maxContentWidth);
        var copyrightSize = _copyrightLabel.SizeThatFits(new CGSize((nfloat)maxContentWidth, nfloat.MaxValue));
        double copyrightH = Math.Ceiling((double)copyrightSize.Height);

        const double gapIconToLogo = 18;
        const double gapLogoToVersion = 10;
        const double gapVersionToGithub = 24;
        const double gapGithubToCopyright = 18;

        double stackHeight = IconSize + gapIconToLogo + logoH + gapLogoToVersion + versionH
            + gapVersionToGithub + (double)githubSize.Height + gapGithubToCopyright + copyrightH;
        double topMin = Math.Max(48.0, (double)safe.Top + 36.0);
        double bottomMin = Math.Max(28.0, (double)safe.Bottom + 20.0);
        double totalNeededHeight = topMin + stackHeight + bottomMin;
        double contentHeight = Math.Max(height, totalNeededHeight);

        _content.Frame = new CGRect(0, 0, width, contentHeight);
        _scroll.ContentSize = new CGSize(width, contentHeight);

        // 可视区域足够时垂直居中（扣除底部安全区以保持视觉平衡），空间紧凑时从 topMin 开始向下滚动。
        double usableHeight = Math.Max(stackHeight, height - topMin - bottomMin);
        double y = topMin + (usableHeight - stackHeight) / 2.0;

        _iconShadow.Frame = new CGRect((width - IconSize) / 2.0, y, IconSize, IconSize);
        _iconView.Frame = _iconShadow.Bounds;
        y += IconSize + gapIconToLogo;

        _wordmark.Frame = new CGRect((width - logoW) / 2.0, y, logoW, logoH);
        y += logoH + gapLogoToVersion;

        _versionLabel.Frame = new CGRect(horizontalInset, y, maxContentWidth, versionH);
        y += versionH + gapVersionToGithub;

        iOSViewGeometry.SetRectIfNeeded(_githubButton,
            new CGRect((width - (double)githubSize.Width) / 2.0, y, githubSize.Width, githubSize.Height));
        y += (double)githubSize.Height + gapGithubToCopyright;

        _copyrightLabel.Frame = new CGRect(horizontalInset, y, maxContentWidth, copyrightH);
    }

    internal static void Present(UIViewController presenter)
    {
        var about = new iOSAboutViewController
        {
            ModalPresentationStyle = UIModalPresentationStyle.PageSheet,
            OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark,
        };
        if (about.SheetPresentationController is { } sheet)
        {
            sheet.Detents =
            [
                UISheetPresentationControllerDetent.Create("about",
                    ctx => (nfloat)Math.Min(SheetHeight, (double)ctx.MaximumDetentValue)),
            ];
            sheet.PrefersGrabberVisible = true;
        }
        presenter.PresentViewController(about, true, null);
    }

    private static string FormatVersionText()
    {
        var info = NSBundle.MainBundle.InfoDictionary;
        string version = info?["CFBundleShortVersionString"]?.ToString() ?? "0.0.0";
        string build = info?["CFBundleVersion"]?.ToString() ?? "0";
        return Strings.Settings.AboutVersion(version, build);
    }

    private static UIImage RenderGitHubMark(double size)
    {
        var renderer = new UIGraphicsImageRenderer(new CGSize(size, size));
        var image = renderer.CreateImage(ctx =>
        {
            var g = ctx.CGContext;
            nfloat scale = (nfloat)(size / 24.0);
            g.ScaleCTM(scale, scale);
            g.SetFillColor(UIColor.White.CGColor);
            using var path = new CGPath();
            // GitHub Invertocat 24×24 标准轮廓
            path.MoveToPoint(12.0f, 0.297f);
            path.AddCurveToPoint(5.37f, 0.297f, 0.0f, 5.67f, 0.0f, 12.297f);
            path.AddCurveToPoint(0.0f, 17.6f, 3.438f, 22.097f, 8.205f, 23.682f);
            path.AddCurveToPoint(8.805f, 23.795f, 9.025f, 23.424f, 9.025f, 23.105f);
            path.AddCurveToPoint(9.025f, 22.82f, 9.015f, 22.065f, 9.01f, 21.065f);
            path.AddCurveToPoint(5.672f, 21.789f, 4.968f, 19.455f, 4.968f, 19.455f);
            path.AddCurveToPoint(4.422f, 18.07f, 3.633f, 17.7f, 3.633f, 17.7f);
            path.AddCurveToPoint(2.546f, 16.956f, 3.717f, 16.971f, 3.717f, 16.971f);
            path.AddCurveToPoint(4.922f, 17.055f, 5.555f, 18.207f, 5.555f, 18.207f);
            path.AddCurveToPoint(6.625f, 20.042f, 8.364f, 19.512f, 9.05f, 19.205f);
            path.AddCurveToPoint(9.158f, 18.429f, 9.467f, 17.9f, 9.81f, 17.6f);
            path.AddCurveToPoint(7.145f, 17.3f, 4.344f, 16.268f, 4.344f, 11.67f);
            path.AddCurveToPoint(4.344f, 10.36f, 4.809f, 9.29f, 5.579f, 8.45f);
            path.AddCurveToPoint(5.444f, 8.147f, 5.039f, 6.927f, 5.684f, 5.274f);
            path.AddCurveToPoint(5.684f, 5.274f, 6.689f, 4.952f, 8.984f, 6.504f);
            path.AddCurveToPoint(9.944f, 6.237f, 10.964f, 6.105f, 11.984f, 6.099f);
            path.AddCurveToPoint(13.004f, 6.105f, 14.024f, 6.237f, 14.984f, 6.504f);
            path.AddCurveToPoint(17.264f, 4.952f, 18.269f, 5.274f, 18.269f, 5.274f);
            path.AddCurveToPoint(18.914f, 6.927f, 18.509f, 8.147f, 18.389f, 8.45f);
            path.AddCurveToPoint(19.154f, 9.29f, 19.619f, 10.36f, 19.619f, 11.67f);
            path.AddCurveToPoint(19.619f, 16.28f, 16.814f, 17.295f, 14.144f, 17.59f);
            path.AddCurveToPoint(14.564f, 17.95f, 14.954f, 18.686f, 14.954f, 19.81f);
            path.AddCurveToPoint(14.954f, 21.416f, 14.939f, 22.706f, 14.939f, 23.096f);
            path.AddCurveToPoint(14.939f, 23.411f, 15.149f, 23.786f, 15.764f, 23.666f);
            path.AddCurveToPoint(20.565f, 22.092f, 24.0f, 17.592f, 24.0f, 12.297f);
            path.AddCurveToPoint(24.0f, 5.67f, 18.627f, 0.297f, 12.0f, 0.297f);
            path.CloseSubpath();
            g.AddPath(path);
            g.FillPath();
        });
        return image.ImageWithRenderingMode(UIImageRenderingMode.AlwaysTemplate);
    }
}
