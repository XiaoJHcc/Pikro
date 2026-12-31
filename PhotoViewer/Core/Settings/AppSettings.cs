using System.Collections.Immutable;
using PhotoViewer.Core.Input;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.Core.Settings;

/// <summary>不可变的运行时设置快照。所有集合均为只读，修改通过 <c>with</c> 生成新快照。</summary>
public sealed record AppSettings
{
    public string Language { get; init; } = Design.StringCatalog.SystemLocalePreference;

    public LayoutMode LayoutMode { get; init; } = LayoutMode.Auto;

    public bool ShowNavigationButtons { get; init; } = true;

    public bool ShowZoomIndicator { get; init; } = true;

    public bool ShowRating { get; init; } = true;

    public bool SafeSetRating { get; init; } = true;

    /// <summary>星级来源的启停与排序（SETTINGS-09）；顺序决定展示与筛选取值优先级。</summary>
    public ImmutableArray<RatingSourceSetting> RatingSources { get; init; } =
        SettingsCatalog.DefaultRatingSources;

    /// <summary>是否允许按需自动新建同名 XMP sidecar（SETTINGS-09）；仅外置 XMP 勾选时生效。</summary>
    public bool AutoCreateXmpSidecar { get; init; } = true;

    /// <summary>是否启用本地永久星级库 <c>library.db</c>（SETTINGS-09），与 <see cref="RatingSources"/> 中 database 项保持一致。</summary>
    public bool EnableRatingDatabase { get; init; } = true;

    /// <summary>星级数据库开启时的写入方式；关闭数据库时字段保留但不生效。</summary>
    public RatingDbWriteMode RatingDatabaseWriteMode { get; init; } =
        RatingDbWriteMode.FileAndDatabase;

    /// <summary>按稳定 Id 查询星级来源是否勾选；目录外 Id 视为未勾选。</summary>
    public bool IsRatingSourceEnabled(string id)
    {
        if (RatingSources.IsDefault) return false;
        foreach (var source in RatingSources)
        {
            if (source is not null && string.Equals(source.Id, id, StringComparison.Ordinal))
                return source.IsEnabled;
        }

        return false;
    }

    /// <summary>自动新建 XMP 的实际生效条件：开关打开且外置 XMP 来源已勾选。</summary>
    public bool IsAutoCreateXmpEffective =>
        AutoCreateXmpSidecar && IsRatingSourceEnabled(RatingSourceIds.Sidecar);

    public bool SameNameAsOnePhoto { get; init; } = true;

    public ImmutableArray<FileFormatSetting> FileFormats { get; init; } = SettingsCatalog.DefaultFileFormats;

    public ImmutableArray<ExifFieldSetting> ExifFields { get; init; } = SettingsCatalog.DefaultExifFields;

    public ImmutableArray<HotkeySetting> Hotkeys { get; init; } = SettingsCatalog.DefaultHotkeys;

    public bool UseAppleKeyboard { get; init; }

    public AppleMappingTarget MapCommandTarget { get; init; } = AppleMappingTarget.Ctrl;

    public AppleMappingTarget MapOptionTarget { get; init; } = AppleMappingTarget.Alt;

    public AppleMappingTarget MapControlTarget { get; init; } = AppleMappingTarget.Ctrl;

    public double SimilarityThreshold { get; init; } = 0.85;

    public int SimilarityMaxResults { get; init; } = 8;

    public bool AnalysisImmediateCompute { get; init; }

    public bool AnalysisImmediateCvCompute { get; init; }

    public PerformanceMode PerformanceMode { get; init; } = PerformanceMode.Balanced;

    /// <summary>桌面端用户设定的缓存内存上限（MB，按 1024 MB = 1 GB 对齐，范围 1024–32768 MB）。</summary>
    public int BitmapCacheMaxMemory { get; init; } = 4096;

    /// <summary>按字段内容比较两份快照（ImmutableArray 的默认相等性只比较底层数组引用）。</summary>
    public bool ContentEquals(AppSettings? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;

        return string.Equals(Language, other.Language, StringComparison.Ordinal)
            && LayoutMode == other.LayoutMode
            && ShowNavigationButtons == other.ShowNavigationButtons
            && ShowZoomIndicator == other.ShowZoomIndicator
            && ShowRating == other.ShowRating
            && SafeSetRating == other.SafeSetRating
            && EnableRatingDatabase == other.EnableRatingDatabase
            && RatingDatabaseWriteMode == other.RatingDatabaseWriteMode
            && SequenceEquals(RatingSources, other.RatingSources)
            && AutoCreateXmpSidecar == other.AutoCreateXmpSidecar
            && SameNameAsOnePhoto == other.SameNameAsOnePhoto
            && SequenceEquals(FileFormats, other.FileFormats)
            && SequenceEquals(ExifFields, other.ExifFields)
            && HotkeysEqual(Hotkeys, other.Hotkeys)
            && UseAppleKeyboard == other.UseAppleKeyboard
            && MapCommandTarget == other.MapCommandTarget
            && MapOptionTarget == other.MapOptionTarget
            && MapControlTarget == other.MapControlTarget
            && SimilarityThreshold.Equals(other.SimilarityThreshold)
            && SimilarityMaxResults == other.SimilarityMaxResults
            && AnalysisImmediateCompute == other.AnalysisImmediateCompute
            && AnalysisImmediateCvCompute == other.AnalysisImmediateCvCompute
            && PerformanceMode == other.PerformanceMode
            && BitmapCacheMaxMemory == other.BitmapCacheMaxMemory;
    }

    private static bool SequenceEquals<T>(ImmutableArray<T> left, ImmutableArray<T> right)
    {
        if (left.IsDefault || right.IsDefault) return left.IsDefault && right.IsDefault;
        return left.SequenceEqual(right);
    }

    private static bool HotkeysEqual(ImmutableArray<HotkeySetting> left, ImmutableArray<HotkeySetting> right)
    {
        if (left.IsDefault || right.IsDefault) return left.IsDefault && right.IsDefault;
        if (left.Length != right.Length) return false;

        for (int index = 0; index < left.Length; index++)
        {
            var a = left[index];
            var b = right[index];
            if (a.CommandId != b.CommandId || a.IsDisplay != b.IsDisplay) return false;
            if (!GestureEquals(a.PrimaryGesture, b.PrimaryGesture)) return false;
            if (!GestureEquals(a.SecondaryGesture, b.SecondaryGesture)) return false;
        }

        return true;
    }

    private static bool GestureEquals(AppGesture? left, AppGesture? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;

        if (left.Key is { } leftKey && right.Key is { } rightKey)
            return leftKey.Key == rightKey.Key && leftKey.Modifiers == rightKey.Modifiers;

        if (left.Mouse is { } leftMouse && right.Mouse is { } rightMouse)
            return leftMouse.Action == rightMouse.Action && leftMouse.Modifiers == rightMouse.Modifiers;

        return false;
    }
}

/// <summary>文件格式的启停状态；显示名与扩展名由 <see cref="SettingsCatalog"/> 按 Id 派生。</summary>
public sealed record FileFormatSetting(string Id, bool IsEnabled);

/// <summary>EXIF 字段的展示开关；显示名由 <see cref="SettingsCatalog"/> 按 Id 派生。</summary>
public sealed record ExifFieldSetting(string Id, bool IsEnabled);

/// <summary>星级来源的启停与排序项；显示名与信息入口由 <see cref="SettingsCatalog"/> 按 Id 派生。</summary>
public sealed record RatingSourceSetting(string Id, bool IsEnabled);

/// <summary>命令的主/次手势与显隐；名称、图标、提示由 <see cref="SettingsCatalog"/> 按命令 Id 派生。</summary>
public sealed record HotkeySetting(
    string CommandId,
    bool IsDisplay,
    AppGesture? PrimaryGesture = null,
    AppGesture? SecondaryGesture = null);
