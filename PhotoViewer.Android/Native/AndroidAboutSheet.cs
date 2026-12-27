using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using WidgetOrientation = Android.Widget.Orientation;
using Google.Android.Material.BottomSheet;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 移动端设置底部的「关于」胶囊与品牌展示弹窗（SETTINGS-18）：
/// 胶囊采用 Material 3 深色质感与水波纹交互，内含「关于」文案令牌与矢量文字版 Logo；
/// 点击后在当前设置浮层之上弹出独立品牌展示 BottomSheet，不提交也不打断外层设置草稿。
/// </summary>
internal static class AndroidAboutSheet
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidAboutSheet));
    private static readonly Color CapsuleFill = Color.ParseColor("#252527")!;
    private static readonly Color CapsuleStroke = Color.Argb(28, 255, 255, 255);
    private static readonly Color CapsuleRipple = Color.Argb(38, 255, 255, 255);
    private static readonly Color VersionMuted = Color.ParseColor("#777777")!;
    private static readonly Color CopyrightMuted = Color.Argb(77, 255, 255, 255);

    /// <summary>创建设置首屏底部的居中「关于 Pikro」胶囊入口。</summary>
    internal static View CreateCapsuleButton(Activity activity, Action onClick)
    {
        double density = AndroidUiTheme.Density(activity);
        int heightPx = (int)Math.Round(42 * density);
        int padXPx = (int)Math.Round(18 * density);
        int gapPx = (int)Math.Round(6 * density);

        var button = new LinearLayout(activity)
        {
            Orientation = WidgetOrientation.Horizontal,
            Clickable = true,
            Focusable = true,
            ContentDescription = Strings.Settings.AboutTitle(PhotoHintText.EmptyProductTitle),
        };
        button.SetGravity(GravityFlags.Center);
        button.SetPadding(padXPx, 0, padXPx, 0);
        button.Background = CreateCapsuleBackground(density, heightPx / 2f);
        button.Click += (_, _) => onClick();

        var prefix = new TextView(activity)
        {
            Text = Strings.Settings.AboutPrefix,
            TextSize = 14f,
            Clickable = false,
            Focusable = false,
        };
        prefix.SetIncludeFontPadding(false);
        prefix.SetTextColor(AndroidUiTheme.TextSecondary);
        prefix.SetTypeface(Typeface.Default, TypefaceStyle.Normal);

        var wordmark = new AndroidWordmarkView(activity, targetHeightDp: 12.5, fillColor: AndroidUiTheme.TextSecondary);

        button.AddView(prefix, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        button.AddView(wordmark, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = gapPx,
        });

        var container = new FrameLayout(activity);
        var buttonParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, heightPx)
        {
            Gravity = GravityFlags.CenterHorizontal,
            TopMargin = (int)Math.Round(24 * density),
            BottomMargin = (int)Math.Round(8 * density),
        };
        container.AddView(button, buttonParams);
        return container;
    }

    /// <summary>弹出关于品牌展示 BottomSheet（应用图标、文字 Logo、版本号与 GitHub 链接）。</summary>
    internal static void Show(Activity activity)
    {
        double density = AndroidUiTheme.Density(activity);
        var dialog = new BottomSheetDialog(activity, Resource.Style.Theme_PhotoViewer_BottomSheet);

        var root = new LinearLayout(activity) { Orientation = WidgetOrientation.Vertical };
        root.SetGravity(GravityFlags.CenterHorizontal);
        var sheetBg = new GradientDrawable();
        sheetBg.SetColor(AndroidUiTheme.SheetBackground);
        float topRadius = (float)(24 * density);
        sheetBg.SetCornerRadii([topRadius, topRadius, topRadius, topRadius, 0, 0, 0, 0]);
        root.Background = sheetBg;
        root.SetPadding(
            (int)Math.Round(28 * density),
            (int)Math.Round(10 * density),
            (int)Math.Round(28 * density),
            (int)Math.Round(32 * density));

        var handle = new View(activity);
        var handleBg = new GradientDrawable();
        handleBg.SetColor(AndroidUiTheme.SheetHandle);
        handleBg.SetCornerRadius((float)(2 * density));
        handle.Background = handleBg;
        handle.ImportantForAccessibility = ImportantForAccessibility.No;
        root.AddView(handle, new LinearLayout.LayoutParams((int)Math.Round(36 * density), (int)Math.Round(4 * density))
        {
            BottomMargin = (int)Math.Round(24 * density),
        });

        int iconSizePx = (int)Math.Round(80 * density);
        float iconRadiusPx = (float)(18 * density);
        var iconView = new ImageView(activity);
        iconView.SetImageResource(Resource.Drawable.about_app_icon);
        iconView.SetScaleType(ImageView.ScaleType.CenterCrop);
        iconView.OutlineProvider = new RoundedRectOutlineProvider(iconRadiusPx);
        iconView.ClipToOutline = true;
        iconView.ContentDescription = PhotoHintText.EmptyProductTitle;
        root.AddView(iconView, new LinearLayout.LayoutParams(iconSizePx, iconSizePx)
        {
            BottomMargin = (int)Math.Round(18 * density),
        });

        var wordmark = new AndroidWordmarkView(activity, targetHeightDp: 26, fillColor: AndroidUiTheme.TextPrimary);
        root.AddView(wordmark, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)Math.Round(10 * density),
        });

        var version = new TextView(activity)
        {
            Text = FormatVersionText(activity),
            TextSize = 13f,
            Gravity = GravityFlags.Center,
        };
        version.SetIncludeFontPadding(false);
        version.SetTextColor(VersionMuted);
        root.AddView(version, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)Math.Round(24 * density),
        });

        var githubButton = CreateGitHubButton(activity, density);
        root.AddView(githubButton, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, (int)Math.Round(42 * density))
        {
            BottomMargin = (int)Math.Round(18 * density),
        });

        var copyright = new TextView(activity)
        {
            Text = BrandWordmark.Copyright,
            TextSize = 11f,
            Gravity = GravityFlags.Center,
        };
        copyright.SetIncludeFontPadding(false);
        copyright.SetTextColor(CopyrightMuted);
        root.AddView(copyright, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        var scroll = new ScrollView(activity) { FillViewport = false };
        scroll.SetBackgroundColor(Color.Transparent);
        scroll.AddView(root, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        dialog.SetContentView(scroll);
        dialog.Behavior.State = BottomSheetBehavior.StateExpanded;
        dialog.Behavior.SkipCollapsed = true;
        dialog.Show();
    }

    private static View CreateGitHubButton(Activity activity, double density)
    {
        int heightPx = (int)Math.Round(42 * density);
        int padXPx = (int)Math.Round(18 * density);
        int iconPx = (int)Math.Round(16 * density);
        int arrowPx = (int)Math.Round(13 * density);
        int spacingPx = (int)Math.Round(8 * density);

        var button = new LinearLayout(activity)
        {
            Orientation = WidgetOrientation.Horizontal,
            Clickable = true,
            Focusable = true,
            ContentDescription = Strings.Settings.AboutGithub,
        };
        button.SetGravity(GravityFlags.Center);
        button.SetPadding(padXPx, 0, padXPx, 0);
        button.Background = CreateCapsuleBackground(density, heightPx / 2f);
        button.Click += (_, _) => OpenGitHub(activity);

        var mark = new ImageView(activity);
        mark.SetImageResource(Resource.Drawable.ic_github);
        mark.SetColorFilter(AndroidUiTheme.TextSecondary);
        button.AddView(mark, new LinearLayout.LayoutParams(iconPx, iconPx));

        var label = new TextView(activity)
        {
            Text = Strings.Settings.AboutGithub,
            TextSize = 14f,
            Clickable = false,
            Focusable = false,
        };
        label.SetIncludeFontPadding(false);
        label.SetTextColor(AndroidUiTheme.TextSecondary);
        label.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        button.AddView(label, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = spacingPx,
            RightMargin = spacingPx,
        });

        var arrow = new ImageView(activity);
        arrow.SetImageResource(Resource.Drawable.ic_external_link);
        arrow.SetColorFilter(AndroidUiTheme.TextTertiary);
        button.AddView(arrow, new LinearLayout.LayoutParams(arrowPx, arrowPx));

        return button;
    }

    private static Drawable CreateCapsuleBackground(double density, float radiusPx)
    {
        var fill = new GradientDrawable();
        fill.SetColor(CapsuleFill);
        fill.SetCornerRadius(radiusPx);
        fill.SetStroke(Math.Max(1, (int)Math.Round(density)), CapsuleStroke);

        var mask = new GradientDrawable();
        mask.SetColor(Color.White);
        mask.SetCornerRadius(radiusPx);

        return new RippleDrawable(ColorStateList.ValueOf(CapsuleRipple), fill, mask);
    }

    private static string FormatVersionText(Context context)
    {
        try
        {
            var pm = context.PackageManager;
            var pkg = context.PackageName;
            if (pm != null && !string.IsNullOrEmpty(pkg))
            {
                PackageInfo? info = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.GetPackageInfo(pkg, PackageManager.PackageInfoFlags.Of(0L))
#pragma warning disable CA1422
                    : pm.GetPackageInfo(pkg, 0);
#pragma warning restore CA1422
                if (info != null)
                {
                    string version = info.VersionName ?? "0.0.0";
                    long build = OperatingSystem.IsAndroidVersionAtLeast(28)
                        ? info.LongVersionCode
#pragma warning disable CA1422
                        : info.VersionCode;
#pragma warning restore CA1422
                    return Strings.Settings.AboutVersion(version, build.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Native] 读取应用版本号失败");
        }
        return Strings.Settings.AboutVersion("0.0.0", "0");
    }

    private static void OpenGitHub(Activity activity)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(BrandWordmark.GitHubUrl));
            intent.AddFlags(ActivityFlags.NewTask);
            activity.StartActivity(intent);
        }
        catch (ActivityNotFoundException ex)
        {
            Logger.LogWarning(ex, "[Native] 无法打开 GitHub 链接：{Url}", BrandWordmark.GitHubUrl);
        }
    }

    private sealed class RoundedRectOutlineProvider : ViewOutlineProvider
    {
        private readonly float _radiusPx;

        public RoundedRectOutlineProvider(float radiusPx) => _radiusPx = radiusPx;

        public override void GetOutline(View? view, Outline? outline)
        {
            if (view == null || outline == null) return;
            outline.SetRoundRect(0, 0, view.Width, view.Height, _radiusPx);
        }
    }
}
