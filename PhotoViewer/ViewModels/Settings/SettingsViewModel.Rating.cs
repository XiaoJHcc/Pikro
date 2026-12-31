using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using ReactiveUI;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    //////////////
    /// 星级设置
    //////////////

    private bool _showRating = true;
    public bool ShowRating
    {
        get => _showRating;
        set => this.RaiseAndSetIfChanged(ref _showRating, value);
    }

    private bool _safeSetRating = true;
    public bool SafeSetRating
    {
        get => _safeSetRating;
        set => this.RaiseAndSetIfChanged(ref _safeSetRating, value);
    }

    //////////////
    /// 星级来源
    //////////////

    private ObservableCollection<RatingSourceItem> _ratingSources = new();
    public ObservableCollection<RatingSourceItem> RatingSources
    {
        get => _ratingSources;
        set => this.RaiseAndSetIfChanged(ref _ratingSources, value);
    }

    private bool _autoCreateXmpSidecar = true;
    /// <summary>是否允许按需自动新建同名 XMP sidecar；未勾选外置 XMP 时禁用但保留已存配置。</summary>
    public bool AutoCreateXmpSidecar
    {
        get => _autoCreateXmpSidecar;
        set => this.RaiseAndSetIfChanged(ref _autoCreateXmpSidecar, value);
    }

    private bool _canEditAutoCreateXmpSidecar = true;
    /// <summary>自动新建 XMP 开关是否可编辑：仅外置 XMP 来源勾选时为 true。</summary>
    public bool CanEditAutoCreateXmpSidecar
    {
        get => _canEditAutoCreateXmpSidecar;
        private set => this.RaiseAndSetIfChanged(ref _canEditAutoCreateXmpSidecar, value);
    }

    private void InitializeRatingSources()
    {
        MoveRatingSourceCommand = ReactiveCommand.Create<MoveCommandParameter>(OnMoveRatingSource);

        RatingSources = new ObservableCollection<RatingSourceItem>(
            SettingsCatalog.RatingSources.Select(definition => new RatingSourceItem(
                definition.Id,
                definition.DisplayName,
                definition.IsEnabledByDefault,
                definition.HasInfoButton)));

        RatingSources.CollectionChanged += OnRatingSourcesChanged;
        foreach (var item in RatingSources)
            item.PropertyChanged += OnRatingSourceItemChanged;

        UpdateRatingSourceState();
    }

    private void OnRatingSourcesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (RatingSourceItem item in e.NewItems)
                item.PropertyChanged += OnRatingSourceItemChanged;
        }

        if (e.OldItems != null)
        {
            foreach (RatingSourceItem item in e.OldItems)
                item.PropertyChanged -= OnRatingSourceItemChanged;
        }

        UpdateRatingSourceState();
        RequestSave();
    }

    private void OnRatingSourceItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RatingSourceItem.IsEnabled)) return;
        UpdateRatingSourceState();
        RequestSave();
    }

    private string _ratingSourcesKey = string.Empty;

    private void UpdateRatingSourceState()
    {
        var sidecarEnabled = RatingSources.Any(item =>
            item.Id == RatingSourceIds.Sidecar && item.IsEnabled);
        CanEditAutoCreateXmpSidecar = sidecarEnabled;
        SyncRatingSourcesToLegacy();

        var key = string.Join(
            "\u001f",
            RatingSources.Select(item => item.Id + "\u001e" + item.IsEnabled));
        if (key == _ratingSourcesKey) return;

        _ratingSourcesKey = key;
        PublishPresentationImpact(SettingsChangeImpact.Rating | SettingsChangeImpact.FileProjection);
    }

    public ReactiveCommand<MoveCommandParameter, Unit> MoveRatingSourceCommand { get; private set; } = null!;

    private void OnMoveRatingSource(MoveCommandParameter parameter)
    {
        MoveRatingSource(parameter.FromIndex, parameter.ToIndex);
    }

    public void MoveRatingSource(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= RatingSources.Count ||
            newIndex < 0 || newIndex >= RatingSources.Count ||
            oldIndex == newIndex)
            return;

        RunInPresentationBatch(() =>
        {
            var item = RatingSources[oldIndex];
            RatingSources.RemoveAt(oldIndex);
            RatingSources.Insert(newIndex, item);
        });
        RequestSave();
    }

    public class RatingSourceItem : ReactiveObject
    {
        private string _id;
        private string _displayName;
        private bool _isEnabled;

        public string Id
        {
            get => _id;
            set => this.RaiseAndSetIfChanged(ref _id, value);
        }

        public string DisplayName
        {
            get => _displayName;
            set => this.RaiseAndSetIfChanged(ref _displayName, value);
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set => this.RaiseAndSetIfChanged(ref _isEnabled, value);
        }

        public bool HasInfoButton { get; }

        public RatingSourceItem(string id, string displayName, bool isEnabled = true, bool hasInfoButton = false)
        {
            _id = id;
            _displayName = displayName;
            _isEnabled = isEnabled;
            HasInfoButton = hasInfoButton;
        }
    }

    private bool _syncingRatingSources;

    private bool _enableRatingDatabase = true;
    /// <summary>是否启用本地永久星级库（SETTINGS-09），与星级来源表中的 database 项双向同步。</summary>
    public bool EnableRatingDatabase
    {
        get => _enableRatingDatabase;
        set
        {
            if (_enableRatingDatabase == value) return;
            this.RaiseAndSetIfChanged(ref _enableRatingDatabase, value);
            if (_syncingRatingSources) return;
            SyncLegacyToRatingSources(value, _ratingDatabaseWriteMode, updateFiles: false);
        }
    }

    private RatingDbWriteMode _ratingDatabaseWriteMode = RatingDbWriteMode.FileAndDatabase;
    /// <summary>星级数据库开启时的写入方式（兼容桥，与星级来源表双向同步）。</summary>
    public RatingDbWriteMode RatingDatabaseWriteMode
    {
        get => _ratingDatabaseWriteMode;
        set
        {
            if (_ratingDatabaseWriteMode == value) return;
            this.RaiseAndSetIfChanged(ref _ratingDatabaseWriteMode, value);
            if (_syncingRatingSources) return;
            SyncLegacyToRatingSources(_enableRatingDatabase, value, updateFiles: true);
        }
    }

    private void SyncLegacyToRatingSources(bool dbEnabled, RatingDbWriteMode mode, bool updateFiles)
    {
        _syncingRatingSources = true;
        try
        {
            RunInPresentationBatch(() =>
            {
                foreach (var item in RatingSources)
                {
                    if (item.Id == RatingSourceIds.Database)
                    {
                        item.IsEnabled = dbEnabled;
                    }
                    else if (updateFiles)
                    {
                        item.IsEnabled = mode != RatingDbWriteMode.DatabaseOnly;
                    }
                }
            });
        }
        finally
        {
            _syncingRatingSources = false;
        }
    }

    private void SyncRatingSourcesToLegacy()
    {
        if (_syncingRatingSources) return;
        bool dbEnabled = RatingSources.Any(item => item.Id == RatingSourceIds.Database && item.IsEnabled);
        bool anyFileEnabled = RatingSources.Any(item => item.Id != RatingSourceIds.Database && item.IsEnabled);
        var mode = dbEnabled && !anyFileEnabled
            ? RatingDbWriteMode.DatabaseOnly
            : RatingDbWriteMode.FileAndDatabase;

        _syncingRatingSources = true;
        try
        {
            this.RaiseAndSetIfChanged(ref _enableRatingDatabase, dbEnabled, nameof(EnableRatingDatabase));
            this.RaiseAndSetIfChanged(ref _ratingDatabaseWriteMode, mode, nameof(RatingDatabaseWriteMode));
        }
        finally
        {
            _syncingRatingSources = false;
        }
    }

    /// <summary>数据库写入方式的统一展示项（四端设置页共用同一选项文案与顺序）。</summary>
    public sealed record RatingDatabaseWriteModeOption(RatingDbWriteMode Value)
    {
        public string DisplayName => GetRatingDatabaseWriteModeDisplayName(Value);
    }

    /// <summary>数据库写入方式可选列表。</summary>
    public IReadOnlyList<RatingDatabaseWriteModeOption> RatingDatabaseWriteModes { get; } =
    [
        new(RatingDbWriteMode.FileAndDatabase),
        new(RatingDbWriteMode.DatabaseOnly),
    ];

    /// <summary>读取指定数据库写入方式的统一展示文案。</summary>
    public static string GetRatingDatabaseWriteModeDisplayName(RatingDbWriteMode mode) => mode switch
    {
        RatingDbWriteMode.DatabaseOnly => Strings.Settings.ExifRatingDatabaseWriteModeDatabaseOnly,
        _ => Strings.Settings.ExifRatingDatabaseWriteModeFileAndDatabase,
    };
}
