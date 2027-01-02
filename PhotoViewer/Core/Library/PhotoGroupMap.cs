using System.Collections.Immutable;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.Core.Library;

public sealed record PhotoFormatRule(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Extensions,
    bool IsEnabled = true)
{
    public bool Contains(string extension) => Extensions.Any(
        item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 星级数据库的当前生效策略来源。组对象只持有该只读来源，属性每次读取当前值，
/// 不做构造期快照；生产实现直接读取设置，测试可用显式快照来源。
/// </summary>
public interface IRatingPolicySource
{
    bool EnableRatingDatabase { get; }

    RatingDatabaseWriteMode RatingDatabaseWriteMode { get; }

    ImmutableArray<RatingSourceSetting> RatingSources =>
        RatingPolicySources.DeriveLegacyRatingSources(EnableRatingDatabase, RatingDatabaseWriteMode);

    bool AutoCreateXmpSidecar => false;
}

/// <summary>星级来源通道归属与旧字段到新来源表的保守映射。</summary>
public static class RatingPolicySources
{
    public static ImmutableArray<RatingSourceSetting> DeriveLegacyRatingSources(
        bool enableRatingDatabase,
        RatingDatabaseWriteMode ratingDatabaseWriteMode)
    {
        bool filesEnabled = !enableRatingDatabase
            || ratingDatabaseWriteMode != RatingDatabaseWriteMode.DatabaseOnly;
        return
        [
            new RatingSourceSetting(RatingSourceIds.Sidecar, filesEnabled),
            new RatingSourceSetting(RatingSourceIds.Raw, filesEnabled),
            new RatingSourceSetting(RatingSourceIds.Standard, filesEnabled),
            new RatingSourceSetting(RatingSourceIds.Database, enableRatingDatabase),
        ];
    }

    public static bool IsEnabled(
        ImmutableArray<RatingSourceSetting> sources,
        string id)
    {
        if (sources.IsDefault) return false;
        foreach (var source in sources)
        {
            if (source is not null && string.Equals(source.Id, id, StringComparison.Ordinal))
                return source.IsEnabled;
        }

        return false;
    }

    public static RatingDatabaseWriteMode DeriveLegacyWriteMode(
        ImmutableArray<RatingSourceSetting> sources)
    {
        if (!IsEnabled(sources, RatingSourceIds.Database))
            return RatingDatabaseWriteMode.FileAndDatabase;
        var anyFile = IsEnabled(sources, RatingSourceIds.Sidecar)
            || IsEnabled(sources, RatingSourceIds.Raw)
            || IsEnabled(sources, RatingSourceIds.Standard);
        return anyFile ? RatingDatabaseWriteMode.FileAndDatabase : RatingDatabaseWriteMode.DatabaseOnly;
    }

    public static string? ChannelForEmbeddedFile(string fileName) =>
        RawFormatCatalog.IsRawFileName(fileName)
            ? RatingSourceIds.Raw
            : RawFormatCatalog.IsStandardEmbeddedWritableFileName(fileName)
                ? RatingSourceIds.Standard
                : null;

    public static string? ChannelForSource(RatingSourceState source) => source.Source switch
    {
        XmpRatingSource.Sidecar => RatingSourceIds.Sidecar,
        XmpRatingSource.Database => RatingSourceIds.Database,
        XmpRatingSource.Protocol => null,
        _ => ChannelForEmbeddedFile(source.File.Name),
    };

    internal static bool SequenceEqual(
        ImmutableArray<RatingSourceSetting> left,
        ImmutableArray<RatingSourceSetting> right)
    {
        if (left.IsDefault || right.IsDefault) return left.IsDefault && right.IsDefault;
        if (left.Length != right.Length) return false;
        for (int index = 0; index < left.Length; index++)
        {
            var a = left[index];
            var b = right[index];
            if (a is null || b is null)
            {
                if (!ReferenceEquals(a, b)) return false;
                continue;
            }

            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal) || a.IsEnabled != b.IsEnabled)
                return false;
        }

        return true;
    }
}

/// <summary>固定策略快照：仅供测试与显式快照场景，生产不得用它固化构造期设置。</summary>
public sealed class FixedRatingPolicySource : IRatingPolicySource
{
    public FixedRatingPolicySource(
        bool enableRatingDatabase,
        RatingDatabaseWriteMode ratingDatabaseWriteMode)
        : this(
            RatingPolicySources.DeriveLegacyRatingSources(enableRatingDatabase, ratingDatabaseWriteMode),
            autoCreateXmpSidecar: false)
    {
    }

    public FixedRatingPolicySource(
        ImmutableArray<RatingSourceSetting> ratingSources,
        bool autoCreateXmpSidecar = true)
    {
        RatingSources = ratingSources;
        AutoCreateXmpSidecar = autoCreateXmpSidecar;
        EnableRatingDatabase = RatingPolicySources.IsEnabled(ratingSources, RatingSourceIds.Database);
        RatingDatabaseWriteMode = RatingPolicySources.DeriveLegacyWriteMode(ratingSources);
    }

    public bool EnableRatingDatabase { get; }

    public RatingDatabaseWriteMode RatingDatabaseWriteMode { get; }

    public ImmutableArray<RatingSourceSetting> RatingSources { get; }

    public bool AutoCreateXmpSidecar { get; }
}

public sealed class PhotoGroup
{
    private readonly IRatingPolicySource _ratingPolicy;
    private readonly ImmutableArray<RatingSourceSetting> _ratingPolicySources;
    private readonly bool _ratingPolicyAutoCreateXmpSidecar;
    private readonly bool _ratingPolicyDatabaseAvailable;

    internal PhotoGroup(
        string id,
        ImageFile representative,
        IEnumerable<ImageFile> files,
        IEnumerable<string> formatNames,
        IEnumerable<string> companionFormatNames,
        IRatingPolicySource ratingPolicy)
    {
        Id = id;
        MemberKey = id;
        Representative = representative;
        Files = files.ToImmutableArray();
        Companions = Files.Where(file => !ReferenceEquals(file, representative)).ToImmutableArray();
        FormatNames = formatNames.ToImmutableArray();
        CompanionFormatNames = companionFormatNames.ToImmutableArray();
        _ratingPolicy = ratingPolicy;
        _ratingPolicySources = ratingPolicy.RatingSources;
        _ratingPolicyAutoCreateXmpSidecar = ratingPolicy.AutoCreateXmpSidecar;
        _ratingPolicyDatabaseAvailable = FeatureExposurePolicy.IsRatingDatabaseAvailable;
    }

    internal PhotoGroup(
        string id,
        ImageFile representative,
        ImmutableArray<ImageFile> files,
        ImmutableArray<string> formatNames,
        ImmutableArray<string> companionFormatNames,
        IRatingPolicySource ratingPolicy)
    {
        Id = id;
        MemberKey = id;
        Representative = representative;
        Files = files;
        Companions = CreateCompanions(files, representative);
        FormatNames = formatNames;
        CompanionFormatNames = companionFormatNames;
        _ratingPolicy = ratingPolicy;
        _ratingPolicySources = ratingPolicy.RatingSources;
        _ratingPolicyAutoCreateXmpSidecar = ratingPolicy.AutoCreateXmpSidecar;
        _ratingPolicyDatabaseAvailable = FeatureExposurePolicy.IsRatingDatabaseAvailable;
    }

    private static ImmutableArray<ImageFile> CreateCompanions(
        ImmutableArray<ImageFile> files,
        ImageFile representative)
    {
        int length = files.Length;
        if (length == 0) return ImmutableArray<ImageFile>.Empty;
        if (length == 1)
            return ReferenceEquals(files[0], representative)
                ? ImmutableArray<ImageFile>.Empty
                : files;

        int count = 0;
        for (int i = 0; i < length; i++)
        {
            if (!ReferenceEquals(files[i], representative)) count++;
        }

        if (count == 0) return ImmutableArray<ImageFile>.Empty;
        if (count == length) return files;

        var builder = ImmutableArray.CreateBuilder<ImageFile>(count);
        for (int i = 0; i < length; i++)
        {
            var file = files[i];
            if (!ReferenceEquals(file, representative)) builder.Add(file);
        }

        return builder.MoveToImmutable();
    }

    public string Id { get; }

    internal string MemberKey { get; }

    public ImageFile Representative { get; }

    public IReadOnlyList<ImageFile> Files { get; }

    public IReadOnlyList<ImageFile> Companions { get; }

    /// <summary>组内全部已启用文件的格式规范标题（全大写，按当前格式优先级排序并去重，供 FILM-05 卡片格式标签使用）。</summary>
    public IReadOnlyList<string> FormatNames { get; }

    public IReadOnlyList<string> CompanionFormatNames { get; }

    public string DisplayName => Companions.Count == 0
        ? Representative.Name
        : $"{Representative.Name}({string.Join('/', CompanionFormatNames)})";

    /// <summary>当前生效的星级数据库开放状态（SETTINGS-09），同时受功能开放策略门控。</summary>
    public bool EnableRatingDatabase =>
        FeatureExposurePolicy.IsRatingDatabaseAvailable &&
        IsChannelEnabled(RatingSourceIds.Database);

    /// <summary>当前生效的数据库写入方式；数据库关闭时保留但不生效。</summary>
    public RatingDbWriteMode RatingDatabaseWriteMode => _ratingPolicy.RatingDatabaseWriteMode;

    /// <summary>当前星级来源配置（实时读取策略来源，不固化构造期快照）。</summary>
    public ImmutableArray<RatingSourceSetting> RatingSourceSettings => _ratingPolicy.RatingSources;

    /// <summary>是否允许按需自动新建同名 XMP sidecar（实时读取策略来源）。</summary>
    public bool AutoCreateXmpSidecar => _ratingPolicy.AutoCreateXmpSidecar;

    public bool IsChannelEnabled(string channelId) =>
        RatingPolicySources.IsEnabled(_ratingPolicy.RatingSources, channelId);

    internal bool MatchesRatingPolicy(IRatingPolicySource ratingPolicy) =>
        RatingPolicySources.SequenceEqual(_ratingPolicySources, ratingPolicy.RatingSources)
        && _ratingPolicyAutoCreateXmpSidecar == ratingPolicy.AutoCreateXmpSidecar
        && _ratingPolicyDatabaseAvailable == FeatureExposurePolicy.IsRatingDatabaseAvailable;

    /// <summary>
    /// 组内全部文件来源只读：随机写入能力不可用，或文件本身是协议只读源。
    /// </summary>
    public bool IsReadOnlySourceGroup => Files.All(file =>
        file.File.Capabilities.RandomAccessWrite == StorageCapability.Unsupported
        || file.RatingSources.Any(source => source.Source == XmpRatingSource.Protocol));

    /// <summary>
    /// 数据库来源快照：星级数据库能力开放时取组内首个非 null 的 <see cref="ImageFile.DatabaseRating"/>（代表优先）；
    /// 未入库的照片保持 null，不因功能开放而凭空产生来源。未勾选时仍保留在实际来源集合供来源浮窗与全未勾选回退只读展示（RATING-01）。
    /// </summary>
    public XmpRatingSnapshot? DatabaseRatingSnapshot
    {
        get
        {
            if (!FeatureExposurePolicy.IsRatingDatabaseAvailable) return null;
            if (Representative.DatabaseRating is { } representativeRating) return representativeRating;
            foreach (var file in Files)
            {
                if (!ReferenceEquals(file, Representative) && file.DatabaseRating is { } rating) return rating;
            }

            return null;
        }
    }

    /// <summary>
    /// 组内全部实际评分来源：先收磁盘/协议来源（按存储身份去重），星级数据库开放且有入库记录时再追加数据库来源。
    /// </summary>
    public IReadOnlyList<RatingSourceState> RatingSources
    {
        get
        {
            var seen = new HashSet<(XmpRatingSource Source, string Id)>();
            var sources = new List<RatingSourceState>();
            foreach (var file in Files)
            {
                foreach (var source in file.RatingSources)
                {
                    if (seen.Add((source.Source, source.File.StorageId.Value))) sources.Add(source);
                }
            }

            if (DatabaseRatingSnapshot is { } database)
                sources.Add(new RatingSourceState(XmpRatingSource.Database, Representative.File, database));
            return sources;
        }
    }

    /// <summary>
    /// 展示与冲突参与集合（RATING-01）：已勾选通道内的实际可写来源与异常失败来源；
    /// 稳定不支持项（协议源、只读/不支持内嵌格式/无包）排除，未勾选通道排除。
    /// 返回按用户来源顺序与同通道确定顺序排好的列表。
    /// </summary>
    public IReadOnlyList<RatingSourceState> GetParticipatingSources()
    {
        var all = RatingSources;
        return OrderSources(all.Where(IsParticipating).ToArray());
    }

    /// <summary>
    /// 胶片栏、控制栏与星级筛选的展示快照（RATING-01）：
    /// 按用户来源顺序遍历参与集合，跳过 0 星与失败/缺失态；
    /// 高优先级 -1 为独立非零态，参与集合显式 0 不被只读/未勾选原值顶回；
    /// 全部参与来源缺失或参与集合为空时按同通道顺序回退只读/未勾选实际来源。
    /// </summary>
    public XmpRatingSnapshot DisplayRatingSnapshot
    {
        get
        {
            var all = RatingSources;
            if (all.Count == 0)
                return XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);

            var orderedAll = OrderSources(all);
            var participating = orderedAll.Where(IsParticipating).ToArray();
            var participatingKeys = new HashSet<(XmpRatingSource, string)>(
                participating.Select(SourceIdentity));

            foreach (var source in participating)
            {
                if (IsNonZeroChoice(source)) return source.Snapshot;
            }

            foreach (var source in participating)
            {
                if (IsExplicitZero(source)) return source.Snapshot;
            }

            bool canFallback = participating.Length == 0 ||
                participating.All(source => source.State == XmpRatingState.Missing);
            if (canFallback)
            {
                foreach (var source in orderedAll)
                {
                    if (participatingKeys.Contains(SourceIdentity(source))) continue;
                    if (IsNonZeroChoice(source)) return source.Snapshot;
                }

                foreach (var source in orderedAll)
                {
                    if (IsExplicitZero(source)) return source.Snapshot;
                }

                foreach (var source in orderedAll)
                {
                    if (IsFailureState(source)) return source.Snapshot;
                }

                return XmpRatingSnapshot.Missing(all[0].Source);
            }

            foreach (var source in participating)
            {
                if (IsFailureState(source)) return source.Snapshot;
            }

            foreach (var source in orderedAll)
            {
                if (IsExplicitZero(source)) return source.Snapshot;
            }

            return XmpRatingSnapshot.Missing(all[0].Source);
        }
    }

    /// <summary>
    /// 是否存在评分冲突：组内实际来源不处于“全部可读、全部带值且取值相同”的状态。
    /// 任一来源 Invalid/Unreadable/Conflict，多来源中有 Missing，或带值来源取值不同都为冲突；
    /// 只有单个来源且该来源只是 Missing/带值时不算冲突（没有可比较的第二份事实）。
    /// 数据库开启且组内来源全部只读时，数据库与只读来源的取值差异不构成错误冲突。
    /// </summary>
    public bool HasRatingConflict
    {
        get
        {
            var participating = GetParticipatingSources();
            if (participating.Count == 0) return false;
            if (participating.Any(IsFailureState))
            {
                return true;
            }

            if (participating.Count <= 1) return false;
            if (participating.Any(source => source.State == XmpRatingState.Missing)) return true;
            var first = participating[0];
            return participating.Any(source =>
                source.State != first.State || source.Value != first.Value);
        }
    }

    private bool IsParticipating(RatingSourceState source)
    {
        var channel = RatingPolicySources.ChannelForSource(source);
        if (channel is null) return false;
        if (!IsChannelEnabled(channel)) return false;
        if (channel == RatingSourceIds.Database &&
            !FeatureExposurePolicy.IsRatingDatabaseAvailable)
        {
            return false;
        }

        if (source.Source == XmpRatingSource.Embedded)
        {
            if (source.File.Capabilities.RandomAccessWrite == StorageCapability.Unsupported)
                return false;
            if (!XmpRatingStoreFactory.CanWriteEmbedded(source.File.Name))
                return false;
            if (source.IsStableUnsupported)
                return false;
        }
        else if (source.Source == XmpRatingSource.Sidecar)
        {
            if (source.File.Capabilities.RandomAccessWrite == StorageCapability.Unsupported &&
                source.File.Capabilities.AtomicReplace == StorageCapability.Unsupported)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNonZeroChoice(RatingSourceState source) =>
        source.State == XmpRatingState.Rejected ||
        (source.State == XmpRatingState.Rated && source.Value is >= 1 and <= 5);

    private static bool IsExplicitZero(RatingSourceState source) =>
        source.State == XmpRatingState.Rated && source.Value == 0;

    private static bool IsFailureState(RatingSourceState source) =>
        source.State is XmpRatingState.Invalid
            or XmpRatingState.Unreadable
            or XmpRatingState.Conflict;

    private static (XmpRatingSource Source, string Id) SourceIdentity(RatingSourceState source) =>
        (source.Source, source.File.StorageId.Value);

    /// <summary>按用户来源顺序（同通道：代表优先 → 组内文件顺序 → 文件名序数）稳定排序实际来源。</summary>
    private IReadOnlyList<RatingSourceState> OrderSources(IReadOnlyList<RatingSourceState> sources)
    {
        if (sources.Count <= 1) return sources;
        var channelRank = new Dictionary<string, int>(StringComparer.Ordinal);
        var configured = _ratingPolicy.RatingSources;
        if (!configured.IsDefault)
        {
            for (int index = 0; index < configured.Length; index++)
            {
                var item = configured[index];
                if (item is not null) channelRank[item.Id] = index;
            }
        }

        var ordered = sources.ToArray();
        Array.Sort(ordered, (left, right) =>
        {
            int leftRank = ChannelRank(left, channelRank);
            int rightRank = ChannelRank(right, channelRank);
            if (leftRank != rightRank) return leftRank.CompareTo(rightRank);

            var leftKey = SourceFileKey(left);
            var rightKey = SourceFileKey(right);
            int compare = leftKey.CompareTo(rightKey);
            if (compare != 0) return compare;

            compare = SortSourceKind(left.Source).CompareTo(SortSourceKind(right.Source));
            if (compare != 0) return compare;
            compare = StringComparer.Ordinal.Compare(left.DisplayName, right.DisplayName);
            return compare != 0
                ? compare
                : StringComparer.Ordinal.Compare(left.File.StorageId.Value, right.File.StorageId.Value);
        });
        return ordered;
    }

    private static int ChannelRank(RatingSourceState source, Dictionary<string, int> channelRank)
    {
        var channel = RatingPolicySources.ChannelForSource(source);
        return channel is not null && channelRank.TryGetValue(channel, out var rank)
            ? rank
            : int.MaxValue;
    }

    private (int NotRepresentative, int MemberIndex, string FileName) SourceFileKey(RatingSourceState source)
    {
        if (source.Source == XmpRatingSource.Database)
            return FileKeyFor(Representative);
        if (source.Source == XmpRatingSource.Sidecar)
        {
            var stem = Path.GetFileNameWithoutExtension(source.File.Name);
            foreach (var file in Files)
            {
                if (string.Equals(file.FileStem, stem, StringComparison.OrdinalIgnoreCase))
                    return FileKeyFor(file);
            }
        }

        foreach (var file in Files)
        {
            if (file.File.StorageId == source.File.StorageId)
                return FileKeyFor(file);
        }

        return FileKeyFor(Representative);
    }

    private (int NotRepresentative, int MemberIndex, string FileName) FileKeyFor(ImageFile file)
    {
        int index = 0;
        for (int i = 0; i < Files.Count; i++)
        {
            if (ReferenceEquals(Files[i], file))
            {
                index = i;
                break;
            }
        }

        return ReferenceEquals(file, Representative)
            ? (0, index, file.Name)
            : (1, index, file.Name);
    }

    private static int SortSourceKind(XmpRatingSource source) => source switch
    {
        XmpRatingSource.Embedded => 0,
        XmpRatingSource.Sidecar => 1,
        XmpRatingSource.Database => 2,
        _ => 3,
    };
}

public sealed class PhotoGroupMap
{
    private readonly Dictionary<StorageItemId, PhotoGroup> _groupsByFile;

    private PhotoGroupMap(
        ImmutableArray<PhotoGroup> groups,
        Dictionary<StorageItemId, PhotoGroup> groupsByFile)
    {
        Groups = groups;
        _groupsByFile = groupsByFile;
    }

    public static PhotoGroupMap Empty { get; } = new(
        ImmutableArray<PhotoGroup>.Empty,
        new Dictionary<StorageItemId, PhotoGroup>());

    public IReadOnlyList<PhotoGroup> Groups { get; }

    internal int Count => Groups.Count;

    public IEnumerable<ImageFile> Representatives
    {
        get
        {
            for (int i = 0; i < Groups.Count; i++)
                yield return Groups[i].Representative;
        }
    }

    public static PhotoGroupMap Build(
        IEnumerable<ImageFile> source,
        bool mergeSameName,
        IEnumerable<PhotoFormatRule> formatRules,
        bool enableRatingDatabase = false,
        RatingDbWriteMode ratingDatabaseWriteMode = RatingDbWriteMode.FileAndDatabase)
        => Build(source, mergeSameName, formatRules,
            new FixedRatingPolicySource(enableRatingDatabase, ratingDatabaseWriteMode));

    /// <summary>
    /// 按当前生效策略源构建分组；组对象保留来源引用，切换写入方式或开放策略后属性立即生效。
    /// </summary>
    public static PhotoGroupMap Build(
        IEnumerable<ImageFile> source,
        bool mergeSameName,
        IEnumerable<PhotoFormatRule> formatRules,
        IRatingPolicySource ratingPolicy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(formatRules);
        ArgumentNullException.ThrowIfNull(ratingPolicy);
        var enabledFormats = new List<PhotoFormatRule>();
        foreach (var rule in formatRules)
        {
            if (rule.IsEnabled) enabledFormats.Add(rule);
        }

        int formatCount = enabledFormats.Count;
        var formatNames = new string[formatCount];
        var singleFormatArrays = new ImmutableArray<string>[formatCount];
        var extPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < formatCount; i++)
        {
            var rule = enabledFormats[i];
            var displayName = rule.DisplayName.ToUpperInvariant();
            formatNames[i] = displayName;
            singleFormatArrays[i] = displayName.Length == 0
                ? ImmutableArray<string>.Empty
                : ImmutableArray.Create(displayName);
            foreach (var extension in rule.Extensions)
                extPriority.TryAdd(extension, i);
        }

        IReadOnlyList<ImageFile> allFiles;
        if (source is IReadOnlyList<ImageFile> sourceList)
        {
            allFiles = sourceList;
        }
        else
        {
            var collected = new List<ImageFile>();
            foreach (var file in source) collected.Add(file);
            allFiles = collected;
        }

        int allCount = allFiles.Count;
        var matchedFiles = new List<MatchedFile>(allCount);
        List<ImageFile>? ungrouped = null;
        var priorityLookup = extPriority.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < allCount; i++)
        {
            var file = allFiles[i];
            if (priorityLookup.TryGetValue(Path.GetExtension(file.Name.AsSpan()), out var priority))
            {
                matchedFiles.Add(new MatchedFile(file, priority));
            }
            else
            {
                (ungrouped ??= new List<ImageFile>()).Add(file);
            }
        }

        if (matchedFiles.Count == 0)
        {
            for (int i = 0; i < allCount; i++) allFiles[i].Group = null;
            return Empty;
        }

        List<PhotoGroup> groups;
        if (mergeSameName)
        {
            var byName = new Dictionary<string, int>(matchedFiles.Count, StringComparer.OrdinalIgnoreCase);
            var entries = new List<GroupEntry>(matchedFiles.Count);
            for (int i = 0; i < matchedFiles.Count; i++)
            {
                var matched = matchedFiles[i];
                var stem = Path.GetFileNameWithoutExtension(matched.File.Name);
                if (byName.TryGetValue(stem, out var entryIndex))
                {
                    var entry = entries[entryIndex];
                    if (entry.Members is null)
                    {
                        entry.Members = new List<MatchedFile>(4)
                        {
                            new(entry.First, entry.FirstPriority),
                            matched,
                        };
                    }
                    else
                    {
                        entry.Members.Add(matched);
                    }

                    entries[entryIndex] = entry;
                }
                else
                {
                    byName.Add(stem, entries.Count);
                    entries.Add(new GroupEntry
                    {
                        First = matched.File,
                        FirstPriority = matched.Priority,
                    });
                }
            }

            groups = new List<PhotoGroup>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Members is null)
                {
                    groups.Add(CreateSingleGroup(entry.First, entry.FirstPriority, singleFormatArrays, ratingPolicy));
                    continue;
                }

                var ordered = OrderMembersStable(entry.Members, formatCount);
                groups.Add(CreateGroup(ordered, formatNames, ratingPolicy));
            }
        }
        else
        {
            groups = new List<PhotoGroup>(matchedFiles.Count);
            for (int i = 0; i < matchedFiles.Count; i++)
            {
                var matched = matchedFiles[i];
                groups.Add(CreateSingleGroup(matched.File, matched.Priority, singleFormatArrays, ratingPolicy));
            }
        }

        var byFile = new Dictionary<StorageItemId, PhotoGroup>(matchedFiles.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var groupFiles = group.Files;
            for (int j = 0; j < groupFiles.Count; j++)
                byFile.Add(groupFiles[j].File.StorageId, group);
        }

        // 先回填新组，再把本次参与但已不在任何组里的文件清空：原先"先全清再回填"期间，
        // 列表投影与后台刷新并发读取会看到 Group == null（重复激活判同组、显示名都会误判）。
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var groupFiles = group.Files;
            for (int j = 0; j < groupFiles.Count; j++)
                groupFiles[j].Group = group;
        }

        if (ungrouped != null)
        {
            for (int i = 0; i < ungrouped.Count; i++)
                ungrouped[i].Group = null;
        }

        return new PhotoGroupMap(ImmutableArray.CreateRange(groups), byFile);
    }

    public PhotoGroup? GroupFor(ImageFile? file) =>
        file != null && _groupsByFile.TryGetValue(file.File.StorageId, out var group) ? group : null;

    public ImageFile? RepresentativeFor(ImageFile? file) => GroupFor(file)?.Representative;

    private static PhotoGroup CreateSingleGroup(
        ImageFile file,
        int formatIndex,
        ImmutableArray<string>[] singleFormatArrays,
        IRatingPolicySource ratingPolicy)
    {
        var formatNames = singleFormatArrays[formatIndex];
        var memberId = file.File.StorageId.Value ?? string.Empty;
        var existing = file.Group;
        if (existing != null
            && ReferenceEquals(existing.Representative, file)
            && existing.Files.Count == 1
            && existing.CompanionFormatNames.Count == 0
            && existing.MatchesRatingPolicy(ratingPolicy)
            && existing.FormatNames.Count == formatNames.Length
            && (formatNames.Length == 0
                || string.Equals(existing.FormatNames[0], formatNames[0], StringComparison.Ordinal))
            && string.Equals(existing.MemberKey, memberId, StringComparison.Ordinal))
        {
            return existing;
        }

        return new PhotoGroup(
            memberId,
            file,
            ImmutableArray.Create(file),
            formatNames,
            ImmutableArray<string>.Empty,
            ratingPolicy);
    }

    private static PhotoGroup CreateGroup(
        MatchedFile[] orderedMembers,
        string[] formatNames,
        IRatingPolicySource ratingPolicy)
    {
        int memberCount = orderedMembers.Length;
        var representative = orderedMembers[0].File;

        var allFormatNames = new List<string>(memberCount);
        for (int i = 0; i < memberCount; i++)
        {
            var name = formatNames[orderedMembers[i].Priority];
            if (string.IsNullOrEmpty(name) || ContainsName(allFormatNames, name)) continue;
            allFormatNames.Add(name);
        }

        var companionNames = new List<string>(memberCount);
        for (int i = 0; i < memberCount; i++)
        {
            var member = orderedMembers[i];
            if (ReferenceEquals(member.File, representative)) continue;
            var name = formatNames[member.Priority];
            if (string.IsNullOrEmpty(name) || ContainsName(companionNames, name)) continue;
            companionNames.Add(name);
        }

        var memberIds = new string[memberCount];
        for (int i = 0; i < memberCount; i++)
            memberIds[i] = orderedMembers[i].File.File.StorageId.Value;
        Array.Sort(memberIds, StringComparer.Ordinal);
        var memberKey = string.Join("\n", memberIds);
        var displayName = companionNames.Count == 0
            ? representative.Name
            : $"{representative.Name}({string.Join('/', companionNames)})";
        var existing = representative.Group;
        if (existing != null
            && ReferenceEquals(existing.Representative, representative)
            && existing.MemberKey == memberKey
            && existing.Files.Count == memberCount
            && SameMembers(existing.Files, orderedMembers)
            && existing.DisplayName == displayName
            && NamesEqual(existing.FormatNames, allFormatNames)
            && NamesEqual(existing.CompanionFormatNames, companionNames)
            && existing.MatchesRatingPolicy(ratingPolicy))
        {
            return existing;
        }

        var files = new ImageFile[memberCount];
        for (int i = 0; i < memberCount; i++) files[i] = orderedMembers[i].File;
        return new PhotoGroup(
            memberKey,
            representative,
            ImmutableArray.CreateRange(files),
            ImmutableArray.CreateRange(allFormatNames),
            ImmutableArray.CreateRange(companionNames),
            ratingPolicy);
    }

    private static MatchedFile[] OrderMembersStable(List<MatchedFile> members, int formatCount)
    {
        var ordered = new MatchedFile[members.Count];
        int index = 0;
        for (int priority = 0; priority < formatCount; priority++)
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].Priority != priority) continue;
                ordered[index++] = members[i];
            }
        }

        return ordered;
    }

    private static bool ContainsName(List<string> names, string candidate)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], candidate, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static bool NamesEqual(IReadOnlyList<string> existing, List<string> expected)
    {
        if (existing.Count != expected.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(existing[i], expected[i], StringComparison.Ordinal)) return false;
        }

        return true;
    }

    private static bool SameMembers(IReadOnlyList<ImageFile> existingFiles, MatchedFile[] orderedMembers)
    {
        for (int i = 0; i < orderedMembers.Length; i++)
        {
            if (!ReferenceEquals(existingFiles[i], orderedMembers[i].File)) return false;
        }

        return true;
    }

    private readonly struct MatchedFile
    {
        public MatchedFile(ImageFile file, int priority)
        {
            File = file;
            Priority = priority;
        }

        public ImageFile File { get; }

        public int Priority { get; }
    }

    private struct GroupEntry
    {
        public ImageFile First;
        public int FirstPriority;
        public List<MatchedFile>? Members;
    }
}
