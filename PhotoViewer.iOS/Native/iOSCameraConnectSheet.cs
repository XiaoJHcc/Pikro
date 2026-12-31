using System.ComponentModel;
using System.Globalization;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.Logging;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Remote;
using PhotoViewer.Core.Storage;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Camera;
using PhotoViewer.ViewModels.Hosting;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 相机连接浮窗展示器：沿用原生窗口展示器模式由壳层启动期直接注入，不进入 AppBootstrap。
/// 每次展示创建一份共享 <see cref="CameraConnectionViewModel"/>，关闭时统一走浮窗关闭收口。
/// </summary>
internal sealed class iOSCameraConnectPresenter : INativeCameraConnectPresenter
{
    private static readonly ILogger Logger = AppLog.For<iOSCameraConnectPresenter>();

    private readonly ICameraConnectionManager _manager;
    private readonly Func<IFolderRef, Task> _openFolderAsync;
    private iOSCameraConnectNavigationController? _navigation;
    private CameraConnectionViewModel? _viewModel;

    internal iOSCameraConnectPresenter(
        ICameraConnectionManager manager,
        Func<IFolderRef, Task> openFolderAsync)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _openFolderAsync = openFolderAsync ?? throw new ArgumentNullException(nameof(openFolderAsync));
    }

    /// <summary>当前展示中的浮窗导航控制器；未展示时为 null。</summary>
    internal UINavigationController? Navigation => _navigation;

    /// <summary>展示相机连接浮窗；已打开时保持不变。</summary>
    public void ShowCameraConnect()
    {
        if (!NSThread.IsMain)
        {
            UiDispatcher.Post(ShowCameraConnect);
            return;
        }

        if (_navigation?.PresentingViewController != null) return;
        UIViewController? host = iOSViewControllerLocator.GetTopMostViewController();
        if (host == null) return;

        var viewModel = new CameraConnectionViewModel(_manager, _openFolderAsync);
        Action? notifyDismissed = null;
        var root = new iOSCameraConnectSheetController(viewModel, () => notifyDismissed?.Invoke());
        iOSCameraConnectNavigationController navigation = null!;
        navigation = new iOSCameraConnectNavigationController(root, () => notifyDismissed?.Invoke());
        notifyDismissed = () => HandleDismissed(navigation);
        navigation.ConfigureSheet();

        _viewModel = viewModel;
        _navigation = navigation;
        host.PresentViewController(navigation, true, null);
        _ = InitializeViewModelAsync(viewModel);
    }

    private static async Task InitializeViewModelAsync(CameraConnectionViewModel viewModel)
    {
        try
        {
            await viewModel.InitializeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Camera] 初始化相机连接浮窗失败");
        }
    }

    private void HandleDismissed(iOSCameraConnectNavigationController navigation)
    {
        if (!ReferenceEquals(_navigation, navigation)) return;
        _navigation = null;
        CameraConnectionViewModel? viewModel = _viewModel;
        _viewModel = null;
        if (viewModel == null) return;
        _ = CleanupViewModelAsync(viewModel);
    }

    private static async Task CleanupViewModelAsync(CameraConnectionViewModel viewModel)
    {
        try
        {
            await viewModel.OnSheetDismissedAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Camera] 关闭相机连接浮窗收口失败");
        }
        finally
        {
            viewModel.Dispose();
        }
    }
}

/// <summary>相机连接浮窗导航控制器：系统 PageSheet + 固定深色 + 滚动守卫 + 统一关闭代理。</summary>
internal sealed class iOSCameraConnectNavigationController : UINavigationController
{
    private readonly iOSSheetScrollGuard _scrollGuard = new();
    private readonly CameraConnectDismissDelegate _dismissDelegate;

    internal iOSSheetScrollGuard ScrollGuard => _scrollGuard;

    internal iOSCameraConnectNavigationController(UIViewController rootController, Action onDismissed)
        : base(rootController)
    {
        ModalPresentationStyle = UIModalPresentationStyle.PageSheet;
        OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
        Delegate = _scrollGuard;
        _dismissDelegate = new CameraConnectDismissDelegate(this, onDismissed);
    }

    internal void ConfigureSheet()
    {
        iOSNativeSettingsPresenter.ConfigureSheetPresentation(SheetPresentationController);
        BindDismissDelegate();
    }

    internal void BindDismissDelegate()
    {
        if (PresentationController != null) PresentationController.Delegate = _dismissDelegate;
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        _scrollGuard.Attach(TopViewController);
        BindDismissDelegate();
    }

    private sealed class CameraConnectDismissDelegate(
        iOSCameraConnectNavigationController navigation,
        Action onDismissed) : UIAdaptivePresentationControllerDelegate
    {
        public override bool ShouldDismiss(UIPresentationController presentationController)
            => navigation.ScrollGuard.ShouldAllowDismiss(navigation.TopViewController);

        public override void DidDismiss(UIPresentationController presentationController) => onDismissed();
    }
}

/// <summary>
/// 相机连接浮窗根控制器：单页 InsetGrouped 列表直接映射共享 <see cref="CameraConnectionViewModel"/> 页面状态。
/// 不复制连接业务逻辑，只按页面构建表单、输入行与选择列表。
/// </summary>
internal sealed class iOSCameraConnectSheetController : UITableViewController
{
    private const string BasicCellId = "CameraConnectBasicCell";

    private readonly CameraConnectionViewModel _viewModel;
    private readonly Action _dismissed;
    private readonly List<SectionModel> _sections = [];
    private CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _connectCts;
    private string _lastSignature = string.Empty;
    private bool _dismissing;
    private bool _resourcesDisposed;

    private UITextField? _manualHostField;
    private UIButton? _manualConnectButton;
    private UITextField? _usernameField;
    private UITextField? _passwordField;
    private UIButton? _credentialsSubmitButton;

    internal iOSCameraConnectSheetController(CameraConnectionViewModel viewModel, Action dismissed)
        : base(UITableViewStyle.InsetGrouped)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dismissed = dismissed ?? throw new ArgumentNullException(nameof(dismissed));
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        NavigationItem.RightBarButtonItem = new UIBarButtonItem(UIBarButtonSystemItem.Close, (_, _) => DismissSheet());
        TableView.BackgroundColor = UIColor.SystemGroupedBackground;
        TableView.CellLayoutMarginsFollowReadableWidth = false;
        TableView.KeyboardDismissMode = UIScrollViewKeyboardDismissMode.Interactive;
        TableView.RowHeight = UITableView.AutomaticDimension;
        TableView.EstimatedRowHeight = (nfloat)iOSNativeSettingsMetrics.ListRowHeight;
        TableView.SectionHeaderHeight = UITableView.AutomaticDimension;
        TableView.SectionFooterHeight = UITableView.AutomaticDimension;

        var dismissKeyboard = new UITapGestureRecognizer(() => View?.EndEditing(true)) { CancelsTouchesInView = false };
        dismissKeyboard.Delegate = new iOSNonControlTapDelegate();
        TableView.AddGestureRecognizer(dismissKeyboard);
        ReloadContent(force: true);
    }

    public override void ViewWillDisappear(bool animated)
    {
        View?.EndEditing(true);
        base.ViewWillDisappear(animated);
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsBeingDismissed || NavigationController?.IsBeingDismissed == true) _dismissed();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_resourcesDisposed)
        {
            _resourcesDisposed = true;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            CancelConnectOperation();
            try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
            _lifetimeCts.Dispose();
        }

        base.Dispose(disposing);
    }

    public override nint NumberOfSections(UITableView tableView) => _sections.Count;

    public override nint RowsInSection(UITableView tableView, nint section)
        => section >= 0 && section < _sections.Count ? _sections[(int)section].Rows.Count : 0;

    public override string? TitleForHeader(UITableView tableView, nint section)
    {
        if (section < 0 || section >= _sections.Count) return null;
        string? header = _sections[(int)section].Header;
        return string.IsNullOrWhiteSpace(header) ? null : header;
    }

    public override nfloat EstimatedHeightForHeader(UITableView tableView, nint section)
        => section >= 0 && section < _sections.Count && !string.IsNullOrWhiteSpace(_sections[(int)section].Header)
            ? 32
            : 0;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        RowModel row = _sections[(int)indexPath.Section].Rows[(int)indexPath.Row];
        if (row.CustomCell != null)
        {
            UITableViewCell custom = row.CustomCell();
            custom.SelectionStyle = row.Tap != null && row.Enabled
                ? UITableViewCellSelectionStyle.Default
                : UITableViewCellSelectionStyle.None;
            return custom;
        }

        var cell = tableView.DequeueReusableCell(BasicCellId)
            ?? new UITableViewCell(UITableViewCellStyle.Default, BasicCellId);
        ApplyBasicCell(cell, row);
        return cell;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        if (indexPath.Section < 0 || indexPath.Section >= _sections.Count) return;
        IReadOnlyList<RowModel> rows = _sections[(int)indexPath.Section].Rows;
        if (indexPath.Row < 0 || indexPath.Row >= rows.Count) return;
        RowModel row = rows[(int)indexPath.Row];
        if (row.Enabled) row.Tap?.Invoke();
    }

    public override bool CanEditRow(UITableView tableView, NSIndexPath indexPath)
        => GetRow(indexPath)?.Swipe != null;

    public override UITableViewCellEditingStyle EditingStyleForRow(UITableView tableView, NSIndexPath indexPath)
        => UITableViewCellEditingStyle.None;

    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(
        UITableView tableView,
        NSIndexPath indexPath)
        => GetRow(indexPath)?.Swipe?.Invoke();

    private RowModel? GetRow(NSIndexPath indexPath)
    {
        if (indexPath.Section < 0 || indexPath.Section >= _sections.Count) return null;
        IReadOnlyList<RowModel> rows = _sections[(int)indexPath.Section].Rows;
        return indexPath.Row >= 0 && indexPath.Row < rows.Count ? rows[(int)indexPath.Row] : null;
    }

    private void DismissSheet()
    {
        if (_dismissing) return;
        _dismissing = true;
        View?.EndEditing(true);
        UIViewController host = (UIViewController?)NavigationController ?? this;
        host.DismissViewController(true, null);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!NSThread.IsMain)
        {
            string? propertyName = args.PropertyName;
            UiDispatcher.Post(() => HandleViewModelPropertyChanged(propertyName));
            return;
        }

        HandleViewModelPropertyChanged(args.PropertyName);
    }

    private void HandleViewModelPropertyChanged(string? propertyName)
    {
        if (_dismissing || IsBeingDismissed || NavigationController?.IsBeingDismissed == true) return;
        if (propertyName == nameof(CameraConnectionViewModel.IsHandedOffToMain)
            && _viewModel.IsHandedOffToMain)
        {
            DismissSheet();
            return;
        }

        if (!IsViewLoaded) return;
        if (!string.Equals(BuildSignature(), _lastSignature, StringComparison.Ordinal))
        {
            ReloadContent(force: true);
        }
        else
        {
            UpdateInlineStates();
        }
    }

    private string BuildSignature()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append((int)_viewModel.Page).Append('|')
            .Append((int)_viewModel.ConnectionState).Append('|')
            .Append(_viewModel.IsConnected ? '1' : '0').Append('|')
            .Append(_viewModel.IsBusy ? '1' : '0').Append('|')
            .Append(_viewModel.ErrorMessage ?? string.Empty).Append('|');
        CameraConnectionInfo? info = _viewModel.ConnectionInfo;
        builder.Append(info?.ProfileId).Append(':')
            .Append(info?.ModelName).Append(':')
            .Append(info?.DisplayName).Append(':')
            .Append(info?.Host).Append(':')
            .Append(info?.IsEncrypted == true ? '1' : '0').Append('|');
        foreach (SavedCameraProfile profile in _viewModel.SavedProfiles)
        {
            builder.Append(profile.ProfileId).Append(':')
                .Append(profile.DisplayName).Append(':')
                .Append(profile.ModelName).Append(':')
                .Append(profile.LastHost).Append(';');
        }

        builder.Append('|');
        foreach (CameraDiscoveredDevice device in _viewModel.DiscoveredDevices)
        {
            builder.Append(device.Host).Append(':')
                .Append(device.DisplayName).Append(':')
                .Append(device.ModelName).Append(';');
        }

        CameraHostKeyChallenge? challenge = _viewModel.PendingHostKeyChallenge;
        builder.Append('|')
            .Append(challenge?.ProfileId).Append(':')
            .Append(challenge?.Sha256Fingerprint).Append(':')
            .Append(challenge?.KeyAlgorithm).Append(':')
            .Append(challenge?.IsChanged == true ? '1' : '0').Append(':')
            .Append(_viewModel.IsHostKeyChanged ? '1' : '0').Append('|');
        foreach (CameraSlotInfo slot in _viewModel.Slots)
        {
            builder.Append(slot.SlotId).Append(':').Append(slot.DisplayName).Append('(');
            foreach (CameraDateBucket bucket in slot.DateBuckets)
                builder.Append(bucket.LocalTimeMs).Append(',');
            builder.Append(");");
        }

        builder.Append('|').Append(_viewModel.SelectedSlotId);
        return builder.ToString();
    }

    private void ReloadContent(bool force)
    {
        if (!IsViewLoaded) return;
        string signature = BuildSignature();
        if (!force && string.Equals(signature, _lastSignature, StringComparison.Ordinal))
        {
            UpdateInlineStates();
            return;
        }

        _lastSignature = signature;
        _manualHostField = null;
        _manualConnectButton = null;
        _usernameField = null;
        _passwordField = null;
        _credentialsSubmitButton = null;
        _sections.Clear();
        BuildSections();
        UpdateNavigation();
        TableView.ReloadData();
        TableView.LayoutIfNeeded();
        UpdateInlineStates();
    }

    private void BuildSections()
    {
        if (!string.IsNullOrWhiteSpace(_viewModel.ErrorMessage))
        {
            SectionModel errorSection = AddSection(null);
            errorSection.Rows.Add(new RowModel
            {
                Title = _viewModel.ErrorMessage,
                Symbol = "exclamationmark.triangle.fill",
                SymbolColor = UIColor.SystemRed,
                TitleColor = UIColor.SystemRed,
                Enabled = false,
            });
        }

        switch (_viewModel.Page)
        {
            case CameraConnectPage.Home:
                BuildHomeSections();
                break;
            case CameraConnectPage.SonyGuide:
                BuildSonyGuideSections();
                break;
            case CameraConnectPage.Credentials:
                BuildCredentialsSections();
                break;
            case CameraConnectPage.HostKeyVerify:
                BuildHostKeyVerifySections();
                break;
            case CameraConnectPage.PairingWait:
                BuildPairingWaitSections();
                break;
            case CameraConnectPage.ScopeSelect:
                BuildScopeSelectSections();
                break;
        }
    }

    private void BuildHomeSections()
    {
        if (_viewModel.IsConnected && _viewModel.ConnectionInfo is { } info)
        {
            SectionModel connected = AddSection(Strings.Camera.CurrentConnection);
            string model = FirstNonEmpty(info.ModelName, info.DisplayName, info.SerialNumber, info.Host);
            string? subtitle = string.Equals(info.Host, model, StringComparison.Ordinal) ? null : info.Host;
            connected.Rows.Add(new RowModel
            {
                Title = model,
                Subtitle = subtitle,
                Symbol = info.IsEncrypted ? "lock.fill" : "lock.open.fill",
                SymbolColor = info.IsEncrypted ? UIColor.SystemGreen : UIColor.SystemOrange,
                AccessibilityValue = info.IsEncrypted ? Strings.Camera.Encrypted : Strings.Camera.Unencrypted,
            });
            connected.Rows.Add(BasicRow(
                Strings.Camera.SwitchScope,
                null,
                "calendar",
                () => StartOperation(ct => _viewModel.LoadSlotsAsync(ct)),
                showDisclosure: true));
            connected.Rows.Add(ActionRow(
                Strings.Camera.Disconnect,
                () => StartOperation(ct => _viewModel.DisconnectAsync(ct)),
                UIColor.SystemRed));
        }

        if (_viewModel.SavedProfiles.Count > 0)
        {
            SectionModel saved = AddSection(Strings.Camera.SavedCameras);
            foreach (SavedCameraProfile profile in _viewModel.SavedProfiles)
            {
                SavedCameraProfile captured = profile;
                string title = FirstNonEmpty(captured.DisplayName, captured.ModelName, captured.LastHost);
                string? subtitle = FirstNonEmpty(captured.ModelName, captured.LastHost);
                if (string.Equals(subtitle, title, StringComparison.Ordinal)) subtitle = null;
                saved.Rows.Add(BasicRow(
                    title,
                    subtitle,
                    AppleSymbolNames.Menu.ConnectCamera,
                    () => StartConnect(ct => _viewModel.ConnectSavedProfileAsync(captured, ct)),
                    swipe: () => CreateSavedProfileSwipe(captured.ProfileId)));
            }
        }

        SectionModel add = AddSection(Strings.Camera.AddCamera);
        add.Rows.Add(BasicRow(
            Strings.Camera.Sony,
            null,
            AppleSymbolNames.Menu.ConnectCamera,
            _viewModel.OpenSonyGuide,
            showDisclosure: true));
    }

    private void BuildSonyGuideSections()
    {
        if (_viewModel.IsBusy)
        {
            SectionModel busy = AddSection(null);
            busy.Rows.Add(ActivityRow(Strings.Camera.Connecting));
            busy.Rows.Add(ActionRow(Strings.Camera.Cancel, CancelConnect, UIColor.SystemRed));
            return;
        }

        SectionModel steps = AddSection(null);
        steps.Rows.Add(BasicRow(Strings.Camera.GuideWifi, null, "wifi", null));
        steps.Rows.Add(BasicRow(Strings.Camera.GuideAuth, null, "checkmark.shield", null));

        SectionModel hotspot = AddSection(null);
        hotspot.Rows.Add(BasicRow(
            Strings.Camera.ConnectHotspot,
            CameraConnectionViewModel.SonyHotspotAddress,
            "wifi",
            () => StartConnect(ct => _viewModel.ConnectHostAsync(
                CameraConnectionViewModel.SonyHotspotAddress, ct)),
            showDisclosure: true));
        hotspot.Rows.Add(CustomRow("CameraConnectManualHost", CreateManualHostCell));

        if (_viewModel.DiscoveredDevices.Count > 0)
        {
            SectionModel discovered = AddSection(Strings.Camera.Discover);
            foreach (CameraDiscoveredDevice device in _viewModel.DiscoveredDevices)
            {
                CameraDiscoveredDevice captured = device;
                discovered.Rows.Add(BasicRow(
                    FirstNonEmpty(captured.DisplayName, captured.ModelName, captured.Host),
                    captured.Host,
                    AppleSymbolNames.Menu.ConnectCamera,
                    () => StartConnect(ct => _viewModel.ConnectHostAsync(captured.Host, ct))));
            }
        }
    }

    private void BuildCredentialsSections()
    {
        if (_viewModel.ConnectionState == CameraConnectionState.Connecting)
        {
            SectionModel connecting = AddSection(null);
            connecting.Rows.Add(ActivityRow(Strings.Camera.Connecting));
        }

        SectionModel form = AddSection(Strings.Camera.Credentials);
        form.Rows.Add(CustomRow("CameraConnectUsername", () => CreateCredentialsFieldCell(password: false)));
        form.Rows.Add(CustomRow("CameraConnectPassword", () => CreateCredentialsFieldCell(password: true)));
        form.Rows.Add(CustomRow("CameraConnectCredentialsSubmit", CreateCredentialsSubmitCell));
    }

    private void BuildHostKeyVerifySections()
    {
        CameraHostKeyChallenge? challenge = _viewModel.PendingHostKeyChallenge;
        if (challenge is null)
        {
            SectionModel waiting = AddSection(Strings.Camera.HostKey);
            waiting.Rows.Add(ActivityRow(Strings.Camera.Connecting));
            waiting.Rows.Add(ActionRow(Strings.Camera.Cancel, CancelConnect, UIColor.SystemRed));
            return;
        }

        if (_viewModel.IsHostKeyChanged)
        {
            SectionModel changed = AddSection(null);
            changed.Rows.Add(new RowModel
            {
                Title = Strings.Camera.HostKeyChanged,
                Symbol = "exclamationmark.triangle.fill",
                SymbolColor = UIColor.SystemOrange,
                TitleColor = UIColor.SystemOrange,
                Enabled = false,
            });
        }

        SectionModel verify = AddSection(Strings.Camera.HostKey);
        verify.Rows.Add(CustomRow("CameraConnectHostKey", () => CreateHostKeyCell(challenge)));
        verify.Rows.Add(ActionRow(
            Strings.Camera.Trust,
            () => StartOperation(ct => _viewModel.ResolveHostKeyAsync(true, ct)),
            UIColor.SystemBlue));
        verify.Rows.Add(ActionRow(
            Strings.Camera.Cancel,
            () => StartOperation(ct => _viewModel.ResolveHostKeyAsync(false, ct)),
            UIColor.SystemRed));
    }

    private void BuildPairingWaitSections()
    {
        SectionModel waiting = AddSection(null);
        string text = _viewModel.ConnectionState == CameraConnectionState.AwaitingPairingApproval
            ? Strings.Camera.Pairing
            : Strings.Camera.Connecting;
        waiting.Rows.Add(ActivityRow(text));
        waiting.Rows.Add(ActionRow(Strings.Camera.Cancel, CancelConnect, UIColor.SystemRed));
    }

    private void BuildScopeSelectSections()
    {
        if (_viewModel.HasMultipleSlots)
        {
            SectionModel slots = AddSection(Strings.Camera.Slots);
            slots.Rows.Add(CustomRow("CameraConnectSlots", CreateSlotSegmentedCell));
        }

        SectionModel dates = AddSection(Strings.Camera.Dates);
        if (_viewModel.IsBusy)
        {
            dates.Rows.Add(ActivityRow(Strings.Camera.Connecting));
        }

        if (_viewModel.SelectedSlot is null || _viewModel.DateBuckets.Count == 0)
        {
            dates.Rows.Add(new RowModel
            {
                Title = Strings.Camera.EmptySlot,
                Symbol = "photo.on.rectangle",
                SymbolColor = UIColor.TertiaryLabel,
                TitleColor = UIColor.SecondaryLabel,
                Enabled = false,
                Centered = true,
            });
            return;
        }

        dates.Rows.Add(BasicRow(
            Strings.Camera.AllPhotos,
            null,
            "photo.on.rectangle",
            () => OpenScope(null),
            enabled: !_viewModel.IsBusy));
        foreach (CameraDateBucket bucket in _viewModel.DateBuckets
                     .OrderByDescending(candidate => candidate.LocalTimeMs))
        {
            CameraDateBucket captured = bucket;
            dates.Rows.Add(BasicRow(
                captured.LocalWallClock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                null,
                "calendar",
                () => OpenScope(captured),
                enabled: !_viewModel.IsBusy));
        }
    }

    private void UpdateNavigation()
    {
        Title = _viewModel.Page switch
        {
            CameraConnectPage.Home => Strings.Camera.Title,
            CameraConnectPage.SonyGuide => Strings.Camera.Sony,
            CameraConnectPage.Credentials => Strings.Camera.Credentials,
            CameraConnectPage.HostKeyVerify => Strings.Camera.HostKey,
            CameraConnectPage.PairingWait => Strings.Camera.Pairing,
            CameraConnectPage.ScopeSelect => Strings.Camera.SelectScope,
            _ => Strings.Camera.Title,
        };
        if (_viewModel.Page == CameraConnectPage.SonyGuide)
        {
            NavigationItem.LeftBarButtonItem = new UIBarButtonItem(
                Strings.Camera.Back,
                UIBarButtonItemStyle.Plain,
                (_, _) =>
                {
                    CancelConnectOperation();
                    _viewModel.BackToHome();
                });
        }
        else
        {
            NavigationItem.LeftBarButtonItem = null;
        }
    }

    private void UpdateInlineStates()
    {
        if (_manualConnectButton != null) _manualConnectButton.Enabled = _viewModel.CanConnect;
        if (_credentialsSubmitButton != null) _credentialsSubmitButton.Enabled = _viewModel.CanSubmitCredentials;
        if (_manualHostField != null && !_manualHostField.IsFirstResponder
            && !string.Equals(_manualHostField.Text, _viewModel.HostAddress, StringComparison.Ordinal))
        {
            _manualHostField.Text = _viewModel.HostAddress;
        }

        if (_usernameField != null && !_usernameField.IsFirstResponder
            && !string.Equals(_usernameField.Text, _viewModel.SshUsername, StringComparison.Ordinal))
        {
            _usernameField.Text = _viewModel.SshUsername;
        }

        if (_passwordField != null && !_passwordField.IsFirstResponder
            && !string.Equals(_passwordField.Text, _viewModel.SshPassword, StringComparison.Ordinal))
        {
            _passwordField.Text = _viewModel.SshPassword;
        }
    }

    private SectionModel AddSection(string? header)
    {
        var section = new SectionModel(header);
        _sections.Add(section);
        return section;
    }

    private static RowModel BasicRow(
        string title,
        string? subtitle,
        string? symbol,
        Action? tap,
        bool enabled = true,
        bool showDisclosure = false,
        Func<UISwipeActionsConfiguration?>? swipe = null)
        => new()
        {
            Title = title,
            Subtitle = subtitle,
            Symbol = symbol,
            Enabled = enabled,
            ShowDisclosure = showDisclosure,
            Tap = tap,
            Swipe = swipe,
        };

    private static RowModel ActionRow(string title, Action tap, UIColor color)
        => new()
        {
            Title = title,
            TitleColor = color,
            Centered = true,
            Tap = tap,
        };

    private static RowModel ActivityRow(string text)
        => new()
        {
            CustomCell = () => CreateActivityCell(text),
            Enabled = false,
        };

    private static RowModel CustomRow(string cellId, Func<UITableViewCell> factory)
        => new()
        {
            CustomCell = factory,
            CellIdentifier = cellId,
        };

    private static void ApplyBasicCell(UITableViewCell cell, RowModel row)
    {
        var configuration = UIListContentConfiguration.SubtitleCellConfiguration;
        configuration.Text = row.Title ?? string.Empty;
        configuration.TextProperties.Color = row.TitleColor ?? (row.Enabled ? UIColor.Label : UIColor.TertiaryLabel);
        configuration.TextProperties.NumberOfLines = 0;
        if (row.Centered) configuration.TextProperties.Alignment = UIListContentTextAlignment.Center;
        if (!string.IsNullOrWhiteSpace(row.Subtitle))
        {
            configuration.SecondaryText = row.Subtitle;
            configuration.SecondaryTextProperties.Color = UIColor.SecondaryLabel;
            configuration.SecondaryTextProperties.NumberOfLines = 0;
        }

        if (!string.IsNullOrWhiteSpace(row.Symbol))
        {
            configuration.Image = iOSSymbols.Symbol(row.Symbol, 18);
            configuration.ImageProperties.TintColor = row.Enabled
                ? row.SymbolColor ?? row.TitleColor ?? UIColor.SecondaryLabel
                : UIColor.TertiaryLabel;
        }
        else
        {
            configuration.Image = null;
            configuration.ImageToTextPadding = 0;
        }

        cell.ContentConfiguration = configuration;
        cell.AccessibilityValue = row.AccessibilityValue ?? string.Empty;
        cell.Accessory = row.ShowDisclosure && row.Enabled && row.Tap != null
            ? UITableViewCellAccessory.DisclosureIndicator
            : UITableViewCellAccessory.None;
        cell.SelectionStyle = row.Tap != null && row.Enabled
            ? UITableViewCellSelectionStyle.Default
            : UITableViewCellSelectionStyle.None;
        if (row.Enabled) cell.AccessibilityTraits &= ~UIAccessibilityTrait.NotEnabled;
        else cell.AccessibilityTraits |= UIAccessibilityTrait.NotEnabled;
    }

    private static UITableViewCell CreateActivityCell(string text)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        var spinner = new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        spinner.StartAnimating();
        var label = new UILabel
        {
            Text = text,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var stack = new UIStackView([spinner, label])
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = 12,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        cell.ContentView.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            stack.BottomAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
        ]);
        return cell;
    }

    private UITableViewCell CreateManualHostCell()
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        var field = new UITextField
        {
            Placeholder = Strings.Camera.ManualHost,
            Text = _viewModel.HostAddress,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            AutocorrectionType = UITextAutocorrectionType.No,
            AutocapitalizationType = UITextAutocapitalizationType.None,
            KeyboardType = UIKeyboardType.NumbersAndPunctuation,
            ClearButtonMode = UITextFieldViewMode.WhileEditing,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        field.EditingChanged += (_, _) => _viewModel.HostAddress = field.Text ?? string.Empty;
        field.EditingDidEndOnExit += (_, _) =>
        {
            if (_viewModel.CanConnect) ConnectFromManualField(field.Text);
        };

        var button = new UIButton(UIButtonType.System);
        button.SetTitle(Strings.Camera.Connect, UIControlState.Normal);
        button.TitleLabel.Font = UIFont.PreferredBody!;
        button.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.SetContentCompressionResistancePriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.Enabled = _viewModel.CanConnect;
        button.TouchUpInside += (_, _) => ConnectFromManualField(field.Text);

        var stack = new UIStackView([field, button])
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = 12,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        cell.ContentView.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            stack.BottomAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
        ]);
        _manualHostField = field;
        _manualConnectButton = button;
        return cell;
    }

    private void ConnectFromManualField(string? host)
    {
        View?.EndEditing(true);
        string? normalized = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        StartConnect(ct => _viewModel.ConnectHostAsync(normalized, ct));
    }

    private UITableViewCell CreateCredentialsFieldCell(bool password)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        var field = new UITextField
        {
            Placeholder = password ? Strings.Camera.Password : Strings.Camera.Username,
            Text = password ? _viewModel.SshPassword : _viewModel.SshUsername,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            AutocorrectionType = UITextAutocorrectionType.No,
            AutocapitalizationType = UITextAutocapitalizationType.None,
            SecureTextEntry = password,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        if (password)
        {
            field.EditingChanged += (_, _) => _viewModel.SshPassword = field.Text ?? string.Empty;
            _passwordField = field;
        }
        else
        {
            field.EditingChanged += (_, _) => _viewModel.SshUsername = field.Text ?? string.Empty;
            _usernameField = field;
        }

        cell.ContentView.AddSubview(field);
        NSLayoutConstraint.ActivateConstraints(
        [
            field.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            field.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            field.TopAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            field.BottomAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
        ]);
        return cell;
    }

    private UITableViewCell CreateCredentialsSubmitCell()
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        var button = new UIButton(UIButtonType.System);
        button.SetTitle(Strings.Camera.Connect, UIControlState.Normal);
        button.TitleLabel.Font = UIFont.PreferredBody!;
        button.Enabled = _viewModel.CanSubmitCredentials;
        button.TranslatesAutoresizingMaskIntoConstraints = false;
        button.TouchUpInside += (_, _) =>
        {
            View?.EndEditing(true);
            StartOperation(ct => _viewModel.SubmitSshCredentialsAsync(ct));
        };
        cell.ContentView.AddSubview(button);
        NSLayoutConstraint.ActivateConstraints(
        [
            button.CenterXAnchor.ConstraintEqualTo(cell.ContentView.CenterXAnchor),
            button.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor, 10),
            button.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor, -10),
            cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
        ]);
        _credentialsSubmitButton = button;
        return cell;
    }

    private static UITableViewCell CreateHostKeyCell(CameraHostKeyChallenge challenge)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        var caption = new UILabel
        {
            Text = "SHA-256",
            Font = UIFont.PreferredFootnote!,
            TextColor = UIColor.SecondaryLabel,
            TextAlignment = UITextAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var fingerprint = new UILabel
        {
            Text = challenge.Sha256Fingerprint,
            Font = UIFont.GetMonospacedSystemFont(15, UIFontWeight.Medium) ?? UIFont.SystemFontOfSize(15)!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 0,
            LineBreakMode = UILineBreakMode.CharacterWrap,
            TextAlignment = UITextAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var stack = new UIStackView([caption, fingerprint])
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Alignment = UIStackViewAlignment.Fill,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        cell.ContentView.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor, 6),
            stack.BottomAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor, -6),
        ]);
        return cell;
    }

    private UITableViewCell CreateSlotSegmentedCell()
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null);
        IReadOnlyList<CameraSlotInfo> slots = _viewModel.Slots;
        var titles = new string[slots.Count];
        int selectedIndex = 0;
        for (int index = 0; index < slots.Count; index++)
        {
            CameraSlotInfo slot = slots[index];
            titles[index] = string.IsNullOrWhiteSpace(slot.DisplayName)
                ? Strings.Camera.Slot((int)slot.SlotId)
                : slot.DisplayName;
            if (_viewModel.SelectedSlotId == slot.SlotId) selectedIndex = index;
        }

        var control = new UISegmentedControl(titles)
        {
            SelectedSegment = selectedIndex,
            Enabled = !_viewModel.IsBusy,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        control.ValueChanged += (_, _) =>
        {
            int index = (int)control.SelectedSegment;
            if (index >= 0 && index < slots.Count) _viewModel.SelectSlot(slots[index].SlotId);
        };
        cell.ContentView.AddSubview(control);
        NSLayoutConstraint.ActivateConstraints(
        [
            control.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            control.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            control.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor, 10),
            control.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor, -10),
        ]);
        return cell;
    }

    private UISwipeActionsConfiguration CreateSavedProfileSwipe(string profileId)
    {
        UIContextualAction action = UIContextualAction.FromContextualActionStyle(
            UIContextualActionStyle.Destructive,
            Strings.Camera.Delete,
            (_, _, completion) => DeleteSavedProfile(profileId, completed => completion(completed)));
        UISwipeActionsConfiguration configuration = UISwipeActionsConfiguration.FromActions([action]);
        configuration.PerformsFirstActionWithFullSwipe = false;
        return configuration;
    }

    private void DeleteSavedProfile(string profileId, Action<bool> completion)
    {
        if (_dismissing)
        {
            completion(false);
            return;
        }

        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _ = DeleteSavedProfileCoreAsync(profileId, cts, completion);
    }

    private async Task DeleteSavedProfileCoreAsync(
        string profileId,
        CancellationTokenSource cts,
        Action<bool> completion)
    {
        try
        {
            await _viewModel.DeleteSavedProfileAsync(profileId, cts.Token).ConfigureAwait(false);
            await UiDispatcher.InvokeAsync(() =>
            {
                ReloadContent(force: true);
                completion(false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await UiDispatcher.InvokeAsync(() => completion(false)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.For<iOSCameraConnectSheetController>().LogWarning(exception, "[Camera] 删除已保存相机失败");
            await UiDispatcher.InvokeAsync(() => completion(false)).ConfigureAwait(false);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void OpenScope(CameraDateBucket? bucket)
    {
        StartOperation(ct => _viewModel.OpenScopeAsync(bucket, ct));
    }

    private void CancelConnect()
    {
        CancelConnectOperation();
        _viewModel.BackToHome();
    }

    private void StartConnect(Func<CancellationToken, Task> connect)
    {
        if (_dismissing) return;
        CancelConnectOperation();
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _connectCts = cts;
        _ = ExecuteOperationAsync(connect, cts, isConnect: true);
    }

    private void StartOperation(Func<CancellationToken, Task> operation)
    {
        if (_dismissing) return;
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _ = ExecuteOperationAsync(operation, cts, isConnect: false);
    }

    private async Task ExecuteOperationAsync(
        Func<CancellationToken, Task> operation,
        CancellationTokenSource cts,
        bool isConnect)
    {
        try
        {
            await operation(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            AppLog.For<iOSCameraConnectSheetController>().LogWarning(exception, "[Camera] 浮窗操作失败");
        }
        finally
        {
            if (isConnect && ReferenceEquals(_connectCts, cts)) _connectCts = null;
            cts.Dispose();
        }
    }

    private void CancelConnectOperation()
    {
        CancellationTokenSource? previous = _connectCts;
        _connectCts = null;
        if (previous == null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate.Trim();
        }

        return string.Empty;
    }

    private sealed class SectionModel(string? header)
    {
        internal string? Header { get; } = header;
        internal List<RowModel> Rows { get; } = [];
    }

    private sealed class RowModel
    {
        internal string CellIdentifier { get; init; } = BasicCellId;
        internal string? Title { get; init; }
        internal string? Subtitle { get; init; }
        internal string? Symbol { get; init; }
        internal UIColor? TitleColor { get; init; }
        internal UIColor? SymbolColor { get; init; }
        internal bool Enabled { get; init; } = true;
        internal bool Centered { get; init; }
        internal bool ShowDisclosure { get; init; }
        internal string? AccessibilityValue { get; init; }
        internal Action? Tap { get; init; }
        internal Func<UISwipeActionsConfiguration?>? Swipe { get; init; }
        internal Func<UITableViewCell>? CustomCell { get; init; }
    }
}
