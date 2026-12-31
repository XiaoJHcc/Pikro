using System.ComponentModel;
using System.Globalization;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.ViewModels.Tools;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 原生「星级同步」页（TOOLS-07）：以 <see cref="UITableViewStyle.InsetGrouped"/> 承载目录作用域、
/// 动态来源列（标准列单选 / 目标列显式勾选）、冲突策略、过滤与 Dry-Run 差异预览。
/// 页面直接绑定共享 <see cref="RatingSyncViewModel"/>，不复制扫描、规划或写入逻辑；
/// 仅在用户点击「同步」后由共享 VM 执行写入。
/// </summary>
internal sealed class iOSRatingSyncView : UITableViewController
{
    private const int ScopeSection = 0;
    private const int ColumnSection = 1;
    private const int OptionSection = 2;
    private const int PreviewSection = 3;
    private const int SectionCount = 4;

    private const int PolicyRowCount = 3;
    private const int SidecarRow = 3;
    private const int FilterRow = 4;
    private const int OptionRowCount = 5;
    private const int StatusRow = 0;
    private const int ExecuteRow = 1;
    private const int DiffRowOffset = 2;

    private const string BasicCellId = "RatingSyncBasic";
    private const string ColumnCellId = "RatingSyncColumn";
    private const string SwitchCellId = "RatingSyncSwitch";
    private const string FilterCellId = "RatingSyncFilter";
    private const string StatusCellId = "RatingSyncStatus";
    private const string ExecuteCellId = "RatingSyncExecute";
    private const string DiffRowCellId = "RatingSyncRow";

    private readonly RatingSyncViewModel _vm;
    private readonly Action? _onClose;
    private RatingSyncScope[] _folderScopes = [];
    private int _reloadPending;
    private int _progressPending;
    private volatile bool _disposed;

    /// <summary>共享星级同步 VM（验收读取状态）。</summary>
    internal RatingSyncViewModel ViewModel => _vm;

    /// <summary>原生表格（验收读取分区、行数与渲染文本）。</summary>
    internal UITableView Table => TableView;

    internal iOSRatingSyncView(RatingSyncViewModel viewModel, Action? onClose = null)
        : base(UITableViewStyle.InsetGrouped)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _onClose = onClose;
        _vm.StateChanged += OnStateChanged;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Tools.SyncTitle;
        if (_onClose != null)
        {
            NavigationItem.RightBarButtonItem = new UIBarButtonItem(
                UIBarButtonSystemItem.Close, (_, _) => _onClose());
        }

        TableView.BackgroundColor = UIColor.SystemGroupedBackground;
        TableView.CellLayoutMarginsFollowReadableWidth = false;
        TableView.RowHeight = UITableView.AutomaticDimension;
        TableView.EstimatedRowHeight = 56;
        TableView.SectionHeaderHeight = UITableView.AutomaticDimension;
        TableView.EstimatedSectionHeaderHeight = 32;
        Refresh();
        _ = _vm.EnsureInitializedAsync();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        Title = Strings.Tools.SyncTitle;
        Refresh();
    }

    /// <summary>按共享 VM 当前状态刷新整页（主线程调用）。</summary>
    internal void Sync() => Refresh();

    public override nint NumberOfSections(UITableView tableView) => SectionCount;

    public override string? TitleForHeader(UITableView tableView, nint section) => (int)section switch
    {
        ScopeSection => Strings.Tools.SyncSectionFolders,
        ColumnSection => Strings.Tools.SyncSectionColumns,
        OptionSection => Strings.Tools.SyncSectionOptions,
        PreviewSection => Strings.Tools.SyncSectionPreview,
        _ => null,
    };

    public override nint RowsInSection(UITableView tableView, nint section) => (int)section switch
    {
        ScopeSection => _folderScopes.Length + 2,
        ColumnSection => _vm.VisibleColumns.Count,
        OptionSection => OptionRowCount,
        PreviewSection => _vm.FilteredRows.Count + DiffRowOffset,
        _ => 0,
    };

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        int section = (int)indexPath.Section;
        int row = (int)indexPath.Row;
        return section switch
        {
            ScopeSection => GetScopeCell(tableView, row),
            ColumnSection => GetColumnCell(tableView, row),
            OptionSection => GetOptionCell(tableView, row),
            PreviewSection => GetPreviewCell(tableView, row),
            _ => DequeueBasicCell(tableView),
        };
    }

    public override NSIndexPath? WillSelectRow(UITableView tableView, NSIndexPath indexPath)
    {
        int section = (int)indexPath.Section;
        int row = (int)indexPath.Row;
        bool selectable = section switch
        {
            ScopeSection => row >= _folderScopes.Length,
            OptionSection => row < PolicyRowCount,
            _ => false,
        };
        return selectable ? indexPath : null;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        int section = (int)indexPath.Section;
        int row = (int)indexPath.Row;
        if (section == ScopeSection)
        {
            if (row == _folderScopes.Length) _ = _vm.PickAndAddFolderAsync();
            else if (row == _folderScopes.Length + 1) _ = _vm.RefreshAsync();
            return;
        }

        if (section == OptionSection && row < PolicyRowCount)
        {
            _vm.ConflictPolicy = PolicyAt(row);
        }
    }

    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(
        UITableView tableView, NSIndexPath indexPath)
    {
        if ((int)indexPath.Section != ScopeSection) return null;
        int row = (int)indexPath.Row;
        if (row < 0 || row >= _folderScopes.Length) return null;
        var scope = _folderScopes[row];
        if (!scope.CanRemove) return null;

        UIContextualAction action = UIContextualAction.FromContextualActionStyle(
            UIContextualActionStyle.Destructive,
            Strings.Tools.SyncRemove,
            (_, _, completion) =>
            {
                _ = _vm.RemoveFolderAsync(scope.Id);
                completion(true);
            });
        var configuration = UISwipeActionsConfiguration.FromActions([action]);
        configuration.PerformsFirstActionWithFullSwipe = false;
        return configuration;
    }

    private UITableViewCell GetScopeCell(UITableView tableView, int row)
    {
        var cell = DequeueBasicCell(tableView);
        ResetAccessibility(cell);
        var config = UIListContentConfiguration.CellConfiguration;
        config.TextProperties.NumberOfLines = 1;

        if (row < _folderScopes.Length)
        {
            var scope = _folderScopes[row];
            config.Text = scope.DisambiguatedName;
            config.TextProperties.Color = UIColor.Label;
            config.Image = iOSSymbols.Symbol(scope.IsCurrentMainFolder ? "folder.fill" : "folder", 18);
            config.ImageProperties.TintColor = scope.IsCurrentMainFolder ? UIColor.SystemBlue : UIColor.SecondaryLabel;
            cell.SelectionStyle = UITableViewCellSelectionStyle.None;
            cell.Accessory = UITableViewCellAccessory.None;
        }
        else if (row == _folderScopes.Length)
        {
            config.Text = Strings.Tools.SyncAddFolder;
            config.TextProperties.Color = UIColor.SystemBlue;
            config.Image = iOSSymbols.Symbol("folder.badge.plus", 18);
            config.ImageProperties.TintColor = UIColor.SystemBlue;
            cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
            cell.Accessory = UITableViewCellAccessory.None;
        }
        else
        {
            config.Text = Strings.Tools.SyncRefresh;
            config.TextProperties.Color = UIColor.Label;
            config.Image = iOSSymbols.Symbol("arrow.clockwise", 18);
            config.ImageProperties.TintColor = UIColor.SecondaryLabel;
            cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
            cell.Accessory = UITableViewCellAccessory.None;
        }

        cell.ContentConfiguration = config;
        cell.AccessibilityLabel = config.Text;
        return cell;
    }

    private UITableViewCell GetColumnCell(UITableView tableView, int row)
    {
        var cell = tableView.DequeueReusableCell(ColumnCellId) as ColumnCell
            ?? new ColumnCell(ColumnCellId);
        if (row < 0 || row >= _vm.VisibleColumns.Count) return cell;
        var column = _vm.VisibleColumns[row];
        bool isStandard = string.Equals(column.Id, _vm.StandardColumnId, StringComparison.Ordinal);
        bool isTarget = _vm.TargetColumnIds.Contains(column.Id);
        cell.Configure(_vm, column, isStandard, isTarget);
        return cell;
    }

    private UITableViewCell GetOptionCell(UITableView tableView, int row)
    {
        if (row < PolicyRowCount)
        {
            var cell = DequeueBasicCell(tableView);
            ResetAccessibility(cell);
            var policy = PolicyAt(row);
            var config = UIListContentConfiguration.CellConfiguration;
            config.Text = PolicyTitle(policy);
            config.TextProperties.Color = UIColor.Label;
            config.TextProperties.NumberOfLines = 0;
            cell.ContentConfiguration = config;
            bool selected = _vm.ConflictPolicy == policy;
            cell.Accessory = selected ? UITableViewCellAccessory.Checkmark : UITableViewCellAccessory.None;
            cell.SelectionStyle = UITableViewCellSelectionStyle.Default;
            if (selected) cell.AccessibilityTraits |= UIAccessibilityTrait.Selected;
            cell.AccessibilityLabel = config.Text;
            return cell;
        }

        if (row == SidecarRow)
        {
            var cell = tableView.DequeueReusableCell(SwitchCellId) as SidecarSwitchCell
                ?? new SidecarSwitchCell(SwitchCellId);
            cell.Configure(_vm);
            return cell;
        }

        var filterCell = tableView.DequeueReusableCell(FilterCellId) as FilterCell
            ?? new FilterCell(FilterCellId);
        filterCell.Configure(_vm);
        return filterCell;
    }

    private UITableViewCell GetPreviewCell(UITableView tableView, int row)
    {
        if (row == StatusRow)
        {
            var cell = tableView.DequeueReusableCell(StatusCellId) as StatusCell
                ?? new StatusCell(StatusCellId);
            cell.Configure(_vm);
            return cell;
        }

        if (row == ExecuteRow)
        {
            var cell = tableView.DequeueReusableCell(ExecuteCellId) as ExecuteCell
                ?? new ExecuteCell(ExecuteCellId);
            cell.Configure(_vm);
            return cell;
        }

        var rowCell = tableView.DequeueReusableCell(DiffRowCellId) as DiffRowCell
            ?? new DiffRowCell(DiffRowCellId);
        int index = row - DiffRowOffset;
        if (index >= 0 && index < _vm.FilteredRows.Count)
        {
            rowCell.Configure(_vm.FilteredRows[index], _vm);
        }
        return rowCell;
    }

    private static UITableViewCell DequeueBasicCell(UITableView tableView) =>
        tableView.DequeueReusableCell(BasicCellId)
        ?? new UITableViewCell(UITableViewCellStyle.Default, BasicCellId);

    private static void ResetAccessibility(UITableViewCell cell)
    {
        cell.AccessibilityTraits &= ~(UIAccessibilityTrait.NotEnabled | UIAccessibilityTrait.Selected);
    }

    private void OnStateChanged()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _reloadPending, 1) != 0) return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _reloadPending, 0);
            if (_disposed) return;
            Refresh();
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed) return;
        if (args.PropertyName is not
            (nameof(RatingSyncViewModel.ProgressFraction) or nameof(RatingSyncViewModel.ProgressText)))
        {
            return;
        }

        if (Interlocked.Exchange(ref _progressPending, 1) != 0) return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _progressPending, 0);
            if (_disposed || !IsViewLoaded) return;
            if (TableView.NumberOfRowsInSection(PreviewSection) <= StatusRow) return;
            var path = NSIndexPath.FromRowSection(StatusRow, PreviewSection);
            if (TableView.CellAt(path) is StatusCell cell) cell.Configure(_vm);
        });
    }

    private void Refresh()
    {
        if (_disposed || !IsViewLoaded) return;
        _folderScopes = _vm.Scopes
            .Where(scope => scope.Kind == RatingSyncScopeKind.Folder)
            .ToArray();
        TableView.ReloadData();
    }

    private static RatingSyncConflictPolicy PolicyAt(int row) => row switch
    {
        1 => RatingSyncConflictPolicy.OverwriteTarget,
        2 => RatingSyncConflictPolicy.KeepHigherRating,
        _ => RatingSyncConflictPolicy.FillMissingOnly,
    };

    private static string PolicyTitle(RatingSyncConflictPolicy policy) => policy switch
    {
        RatingSyncConflictPolicy.OverwriteTarget => Strings.Tools.SyncPolicyOverwrite,
        RatingSyncConflictPolicy.KeepHigherRating => Strings.Tools.SyncPolicyKeepHigher,
        _ => Strings.Tools.SyncPolicyFillMissing,
    };

    private static string StateText(RatingSyncCell? cell)
    {
        if (cell == null || !cell.Exists) return "—";
        var snapshot = cell.Snapshot;
        return snapshot.State switch
        {
            XmpRatingState.Rated => snapshot.Value is { } value && value > 0
                ? "★" + value.ToString(CultureInfo.InvariantCulture)
                : "0",
            XmpRatingState.Rejected => "-1",
            XmpRatingState.Missing => cell.Kind == RatingSyncColumnKind.EmbeddedFormat && cell.NoEmbeddedXmpPacket
                ? Strings.Sync.BadgeNoXmp
                : Strings.Tools.SyncMissingRating,
            _ => Strings.Tools.SyncIssue,
        };
    }

    private static string FormatRowPreview(RatingSyncRow row, RatingSyncViewModel vm)
    {
        var columns = vm.VisibleColumns;
        if (columns.Count == 0) return string.Empty;
        var plan = vm.Plan;
        var parts = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            row.Cells.TryGetValue(column.Id, out var cell);
            parts.Add(FormatCellPreview(column, cell, plan?.GetCellPlan(row.RowId, column.Id)));
        }
        return string.Join(" · ", parts);
    }

    private static string FormatCellPreview(
        RatingSyncColumn column,
        RatingSyncCell? cell,
        RatingSyncPlannedCell? cellPlan)
    {
        string title = column.HeaderTitle;
        string state = StateText(cell);
        if (cellPlan == null) return $"{title} {state}";

        if (cellPlan.IsExecutable)
        {
            string badge = cellPlan.PreviewBadge.Replace(" → ", "→", StringComparison.Ordinal);
            if (column.Kind == RatingSyncColumnKind.SidecarXmp
                && cellPlan.Action is RatingSyncCellActionKind.CreateSidecar
                    or RatingSyncCellActionKind.CreateSidecarFallback)
            {
                return badge;
            }
            return $"{title} {badge}";
        }

        if (cellPlan.Action == RatingSyncCellActionKind.AlreadySynced) return $"{title} {state}";
        return $"{title} {state} {cellPlan.PreviewBadge}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _vm.StateChanged -= OnStateChanged;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        base.Dispose(disposing);
    }

    /// <summary>来源列行：标准列单选 + 目标列显式勾选（标准列与只读列禁用目标开关）。</summary>
    private sealed class ColumnCell : UITableViewCell
    {
        private readonly UIButton _standardButton;
        private readonly UILabel _titleLabel;
        private readonly UILabel _targetLabel;
        private readonly UISwitch _targetSwitch;
        private RatingSyncViewModel? _vm;
        private string? _columnId;
        private bool _suppress;

        internal ColumnCell(string reuseIdentifier) : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;

            _standardButton = new UIButton(UIButtonType.System)
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _standardButton.TouchUpInside += (_, _) =>
            {
                if (_vm == null || _columnId == null) return;
                _vm.SelectStandardColumn(_columnId);
            };

            _titleLabel = new UILabel
            {
                Font = UIFont.PreferredBody!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.Label,
                Lines = 1,
                LineBreakMode = UILineBreakMode.TailTruncation,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            _targetLabel = new UILabel
            {
                Text = Strings.Tools.SyncTarget,
                Font = UIFont.PreferredFootnote!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.SecondaryLabel,
                Lines = 1,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };

            _targetSwitch = new UISwitch { TranslatesAutoresizingMaskIntoConstraints = false };
            _targetSwitch.ValueChanged += (_, _) =>
            {
                if (_suppress || _vm == null || _columnId == null) return;
                _vm.ToggleTargetColumn(_columnId);
            };

            _standardButton.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _standardButton.SetContentCompressionResistancePriority(
                (float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _targetLabel.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _targetLabel.SetContentCompressionResistancePriority(
                (float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _targetSwitch.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _targetSwitch.SetContentCompressionResistancePriority(
                (float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
            _titleLabel.SetContentCompressionResistancePriority(
                (float)UILayoutPriority.DefaultLow, UILayoutConstraintAxis.Horizontal);

            var stack = new UIStackView([_standardButton, _titleLabel, _targetLabel, _targetSwitch])
            {
                Axis = UILayoutConstraintAxis.Horizontal,
                Alignment = UIStackViewAlignment.Center,
                Spacing = 8,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            ContentView.AddSubview(stack);

            var minHeight = ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(48);
            minHeight.Priority = 999;
            NSLayoutConstraint.ActivateConstraints(
            [
                minHeight,
                stack.LeadingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.LeadingAnchor),
                stack.TrailingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.TrailingAnchor),
                stack.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 8),
                stack.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor, -8),
            ]);
        }

        internal void Configure(
            RatingSyncViewModel vm,
            RatingSyncColumn column,
            bool isStandard,
            bool isTarget)
        {
            _vm = vm;
            _columnId = column.Id;
            _suppress = true;
            try
            {
                _titleLabel.Text = column.HeaderTitle;
                _titleLabel.TextColor = column.IsWritable ? UIColor.Label : UIColor.SecondaryLabel;

                var configuration = UIButtonConfiguration.PlainButtonConfiguration;
                configuration.Image = iOSSymbols.Symbol(isStandard ? "checkmark.circle.fill" : "circle", 16);
                configuration.Title = Strings.Tools.SyncStandard;
                configuration.ImagePadding = 4;
                configuration.ButtonSize = UIButtonConfigurationSize.Small;
                configuration.ContentInsets = new NSDirectionalEdgeInsets(4, 2, 4, 4);
                configuration.BaseForegroundColor = isStandard ? UIColor.SystemBlue : UIColor.SecondaryLabel;
                _standardButton.Configuration = configuration;
                _standardButton.AccessibilityLabel = $"{column.HeaderTitle} {Strings.Tools.SyncStandard}";

                bool canTarget = column.IsWritable && !isStandard;
                _targetLabel.TextColor = canTarget ? UIColor.SecondaryLabel : UIColor.TertiaryLabel;
                _targetSwitch.On = isTarget;
                _targetSwitch.Enabled = canTarget;
                _targetSwitch.AccessibilityLabel = $"{column.HeaderTitle} {Strings.Tools.SyncTarget}";
            }
            finally
            {
                _suppress = false;
            }
        }
    }

    /// <summary>显式选项行：无 XMP 时新建 .xmp 开关（默认关闭）。</summary>
    private sealed class SidecarSwitchCell : UITableViewCell
    {
        private readonly UISwitch _toggle;
        private RatingSyncViewModel? _vm;
        private bool _suppress;

        internal SidecarSwitchCell(string reuseIdentifier)
            : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;
            _toggle = new UISwitch();
            _toggle.ValueChanged += (_, _) =>
            {
                if (_suppress || _vm == null) return;
                _vm.AllowCreateSidecar = _toggle.On;
            };
            AccessoryView = _toggle;
        }

        internal void Configure(RatingSyncViewModel vm)
        {
            _vm = vm;
            var configuration = UIListContentConfiguration.CellConfiguration;
            configuration.Text = Strings.Tools.SyncCreateSidecar;
            configuration.TextProperties.Color = UIColor.Label;
            configuration.TextProperties.NumberOfLines = 0;
            ContentConfiguration = configuration;

            _suppress = true;
            _toggle.On = vm.AllowCreateSidecar;
            _toggle.AccessibilityLabel = Strings.Tools.SyncCreateSidecar;
            _suppress = false;
            AccessibilityLabel = Strings.Tools.SyncCreateSidecar;
        }
    }

    /// <summary>行过滤分段：全部 / 仅差异 / 仅冲突 / 异常。</summary>
    private sealed class FilterCell : UITableViewCell
    {
        private readonly UISegmentedControl _segmented;
        private RatingSyncViewModel? _vm;

        internal FilterCell(string reuseIdentifier)
            : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;
            _segmented = new UISegmentedControl(
            [
                Strings.Filter.RatingAll,
                Strings.Tools.SyncFilterDifferences,
                Strings.Tools.SyncFilterConflicts,
                Strings.Tools.SyncFilterIssues,
            ])
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _segmented.ValueChanged += (_, _) =>
            {
                if (_vm == null) return;
                int index = (int)_segmented.SelectedSegment;
                if (index >= (int)RatingSyncRowFilter.All && index <= (int)RatingSyncRowFilter.AnomaliesOnly)
                {
                    _vm.RowFilter = (RatingSyncRowFilter)index;
                }
            };
            ContentView.AddSubview(_segmented);
            NSLayoutConstraint.ActivateConstraints(
            [
                _segmented.LeadingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.LeadingAnchor),
                _segmented.TrailingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.TrailingAnchor),
                _segmented.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 10),
                _segmented.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor, -10),
            ]);
        }

        internal void Configure(RatingSyncViewModel vm)
        {
            _vm = vm;
            _segmented.SelectedSegment = (int)vm.RowFilter;
        }
    }

    /// <summary>状态/摘要行：摘要、进度（扫描/执行）、最近结果与错误信息。</summary>
    private sealed class StatusCell : UITableViewCell
    {
        private readonly UILabel _summaryLabel;
        private readonly UIProgressView _progress;
        private readonly UILabel _progressLabel;
        private readonly UILabel _emptyLabel;
        private readonly UILabel _messageLabel;

        internal StatusCell(string reuseIdentifier)
            : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;

            _summaryLabel = WrappingLabel(UIFont.PreferredBody!, UIColor.Label);
            _progress = new UIProgressView(UIProgressViewStyle.Default)
            {
                Hidden = true,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _progressLabel = new UILabel
            {
                Font = UIFont.PreferredFootnote!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.SecondaryLabel,
                Lines = 1,
                LineBreakMode = UILineBreakMode.TailTruncation,
                Hidden = true,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _emptyLabel = WrappingLabel(UIFont.PreferredFootnote!, UIColor.SecondaryLabel);
            _messageLabel = WrappingLabel(UIFont.PreferredFootnote!, UIColor.SecondaryLabel);

            var stack = new UIStackView([_summaryLabel, _progress, _progressLabel, _emptyLabel, _messageLabel])
            {
                Axis = UILayoutConstraintAxis.Vertical,
                Alignment = UIStackViewAlignment.Fill,
                Spacing = 6,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            ContentView.AddSubview(stack);

            var minHeight = ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44);
            minHeight.Priority = 999;
            NSLayoutConstraint.ActivateConstraints(
            [
                minHeight,
                stack.LeadingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.LeadingAnchor),
                stack.TrailingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.TrailingAnchor),
                stack.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 10),
                stack.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor, -10),
            ]);
        }

        internal void Configure(RatingSyncViewModel vm)
        {
            bool busy = vm.IsBusy;
            _summaryLabel.Hidden = busy || string.IsNullOrEmpty(vm.SummaryText);
            _summaryLabel.Text = vm.SummaryText;

            _progress.Hidden = !busy;
            _progressLabel.Hidden = !busy;
            if (busy)
            {
                _progress.Progress = (float)Math.Clamp(vm.ProgressFraction, 0d, 1d);
                _progressLabel.Text = string.IsNullOrWhiteSpace(vm.ProgressText)
                    ? vm.IsExecuting ? Strings.Tools.SyncExecuting : Strings.Tools.SyncScanning
                    : vm.ProgressText;
            }

            bool showEmpty = !busy && vm.FilteredRows.Count == 0;
            _emptyLabel.Hidden = !showEmpty;
            if (showEmpty)
            {
                bool hasFolder = vm.Scopes.Any(scope => scope.Kind == RatingSyncScopeKind.Folder);
                _emptyLabel.Text = hasFolder
                    ? Strings.Tools.SyncEmptyNoMatches
                    : Strings.Tools.SyncEmptyNoFolder;
            }

            string? message = busy ? null : vm.ErrorMessage ?? vm.LastResultText;
            _messageLabel.Hidden = string.IsNullOrEmpty(message);
            _messageLabel.Text = message ?? string.Empty;
            _messageLabel.TextColor = vm.ErrorMessage != null ? UIColor.SystemRed : UIColor.SecondaryLabel;
        }
    }

    /// <summary>主动作行：同步 / 扫描或执行中切换为取消。</summary>
    private sealed class ExecuteCell : UITableViewCell
    {
        private readonly UIButton _button;
        private RatingSyncViewModel? _vm;

        internal ExecuteCell(string reuseIdentifier)
            : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;
            _button = new UIButton(UIButtonType.System)
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _button.TouchUpInside += (_, _) =>
            {
                if (_vm == null) return;
                if (_vm.IsBusy) _vm.Cancel();
                else if (_vm.CanExecute) _ = _vm.ExecuteAsync();
            };
            ContentView.AddSubview(_button);

            var minHeight = ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(52);
            minHeight.Priority = 999;
            NSLayoutConstraint.ActivateConstraints(
            [
                minHeight,
                _button.LeadingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.LeadingAnchor),
                _button.TrailingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.TrailingAnchor),
                _button.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 8),
                _button.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor, -8),
            ]);
        }

        internal void Configure(RatingSyncViewModel vm)
        {
            _vm = vm;
            bool busy = vm.IsBusy;
            var configuration = busy
                ? UIButtonConfiguration.GrayButtonConfiguration
                : UIButtonConfiguration.FilledButtonConfiguration;
            configuration.Title = busy ? Strings.Dialog.Cancel : Strings.Tools.SyncAction;
            configuration.TitleAlignment = UIButtonConfigurationTitleAlignment.Center;
            _button.Configuration = configuration;
            _button.Enabled = busy || vm.CanExecute;
            _button.AccessibilityLabel = configuration.Title;
        }
    }

    /// <summary>Dry-Run 差异行：逻辑照片名（含身份标记）与各列现状/变更预览，原生复用。</summary>
    private sealed class DiffRowCell : UITableViewCell
    {
        private readonly UILabel _nameLabel;
        private readonly UILabel _previewLabel;

        internal DiffRowCell(string reuseIdentifier)
            : base(UITableViewCellStyle.Default, reuseIdentifier)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None;
            ContentView.BackgroundColor = UIColor.Clear;

            _nameLabel = new UILabel
            {
                Font = UIFont.PreferredSubheadline!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.Label,
                Lines = 1,
                LineBreakMode = UILineBreakMode.TailTruncation,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _previewLabel = new UILabel
            {
                Font = UIFont.PreferredFootnote!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.SecondaryLabel,
                Lines = 0,
                LineBreakMode = UILineBreakMode.WordWrap,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            var stack = new UIStackView([_nameLabel, _previewLabel])
            {
                Axis = UILayoutConstraintAxis.Vertical,
                Alignment = UIStackViewAlignment.Fill,
                Spacing = 2,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            ContentView.AddSubview(stack);

            var minHeight = ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44);
            minHeight.Priority = 999;
            NSLayoutConstraint.ActivateConstraints(
            [
                minHeight,
                stack.LeadingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.LeadingAnchor),
                stack.TrailingAnchor.ConstraintEqualTo(ContentView.LayoutMarginsGuide.TrailingAnchor),
                stack.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 8),
                stack.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor, -8),
            ]);
        }

        internal void Configure(RatingSyncRow row, RatingSyncViewModel vm)
        {
            (string? marker, UIColor markerColor) = row.MatchKind switch
            {
                RatingSyncRowMatchKind.RenamedMatched => (Strings.Tools.SyncRenamed, UIColor.SecondaryLabel),
                RatingSyncRowMatchKind.Ambiguous => (Strings.Sync.BadgeAmbiguous, UIColor.SystemOrange),
                RatingSyncRowMatchKind.Unidentifiable => (Strings.Tools.SyncNoCaptureTime, UIColor.SecondaryLabel),
                _ => (null, UIColor.SecondaryLabel),
            };

            var nameAttributes = new UIStringAttributes
            {
                Font = UIFont.PreferredSubheadline!,
                ForegroundColor = UIColor.Label,
            };
            using var title = new NSMutableAttributedString(row.PrimaryName, nameAttributes);
            if (marker != null)
            {
                using var markerText = new NSAttributedString(
                    $"  {marker}",
                    new UIStringAttributes
                    {
                        Font = UIFont.PreferredFootnote!,
                        ForegroundColor = markerColor,
                    });
                title.Append(markerText);
            }
            _nameLabel.AttributedText = title;

            string preview = FormatRowPreview(row, vm);
            _previewLabel.Text = preview;
            AccessibilityLabel = marker == null ? row.PrimaryName : $"{row.PrimaryName}, {marker}";
            AccessibilityValue = preview;
        }
    }

    private static UILabel WrappingLabel(UIFont font, UIColor color) => new()
    {
        Font = font,
        AdjustsFontForContentSizeCategory = true,
        TextColor = color,
        Lines = 0,
        LineBreakMode = UILineBreakMode.WordWrap,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };
}
