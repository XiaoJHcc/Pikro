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
/// 每次展示创建一份共享 <see cref="CameraConnectionViewModel"/> 与原生多级导航协调器，关闭时统一收口。
/// </summary>
internal sealed class iOSCameraConnectPresenter : INativeCameraConnectPresenter
{
    private static readonly ILogger Logger = AppLog.For<iOSCameraConnectPresenter>();

    private readonly ICameraConnectionManager _manager;
    private readonly Func<IFolderRef, Task> _openFolderAsync;
    private iOSCameraConnectNavigationController? _navigation;
    private iOSCameraConnectFlowCoordinator? _coordinator;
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
        iOSCameraConnectNavigationController? navigation = null;
        void OnDismissed()
        {
            if (navigation != null) HandleDismissed(navigation);
        }

        var coordinator = new iOSCameraConnectFlowCoordinator(viewModel, OnDismissed);
        navigation = coordinator.Navigation;
        navigation.ConfigureSheet();

        _viewModel = viewModel;
        _coordinator = coordinator;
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
        iOSCameraConnectFlowCoordinator? coordinator = _coordinator;
        _coordinator = null;
        CameraConnectionViewModel? viewModel = _viewModel;
        _viewModel = null;

        coordinator?.Dispose();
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
/// 多级原生导航流协调器：维护真实 <see cref="UINavigationController"/> 压栈层级
/// （首页 → SONY 连接方式 → 本地局域网 → 访问身份验证 → 选择照片范围），
/// 集中管理取消令牌与原生弹窗（错误、SSH 主机指纹、非 SSH 配对等待）。
/// </summary>
internal sealed class iOSCameraConnectFlowCoordinator : IDisposable
{
    private static readonly ILogger Logger = AppLog.For<iOSCameraConnectFlowCoordinator>();

    private readonly CameraConnectionViewModel _viewModel;
    private readonly Action _onDismissed;
    private readonly iOSCameraConnectNavigationController _navigation;
    private readonly CameraHomeViewController _homeController;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _scopeCts;
    private bool _awaitingScopePush;
    private bool _dismissing;
    private bool _disposed;

    private string? _connectingSavedProfileId;
    private bool _switchingScope;
    private string? _openingScopeKey;

    private UIAlertController? _pairingAlert;
    private UIAlertController? _hostKeyAlert;
    private string? _presentedHostKeySignature;
    private UIAlertController? _errorAlert;
    private string? _presentedErrorMessage;

    internal iOSCameraConnectFlowCoordinator(
        CameraConnectionViewModel viewModel,
        Action onDismissed)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _onDismissed = onDismissed ?? throw new ArgumentNullException(nameof(onDismissed));
        _homeController = new CameraHomeViewController(this);
        _navigation = new iOSCameraConnectNavigationController(_homeController, NotifyDismissed);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    internal CameraConnectionViewModel ViewModel => _viewModel;

    internal iOSCameraConnectNavigationController Navigation => _navigation;

    internal string? ConnectingSavedProfileId => _connectingSavedProfileId;

    internal bool IsSwitchingScope => _switchingScope;

    internal string? OpeningScopeKey => _openingScopeKey;

    internal bool IsLanConnecting
        => _viewModel.IsBusy
            && _connectingSavedProfileId == null
            && !_switchingScope
            && _viewModel.ConnectionState != CameraConnectionState.AwaitingCredentials;

    internal void DismissSheet()
    {
        if (_dismissing || _disposed) return;
        _dismissing = true;
        _navigation.TopViewController?.View?.EndEditing(true);
        _navigation.DismissViewController(true, NotifyDismissed);
    }

    internal void NotifyDismissed()
    {
        if (_disposed) return;
        _dismissing = true;
        _onDismissed();
    }

    internal void PushSonyMode()
    {
        if (_dismissing || _disposed) return;
        _viewModel.OpenSonyMode();
        _navigation.PushViewController(new SonyConnectionModeViewController(this), true);
    }

    internal void PushSonyLan()
    {
        if (_dismissing || _disposed) return;
        _viewModel.OpenSonyGuide();
        _navigation.PushViewController(new SonyLanConnectViewController(this), true);
    }

    internal void ConnectHost(string? host)
    {
        if (_dismissing || _disposed) return;
        string? normalized = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        _connectingSavedProfileId = null;
        _switchingScope = false;
        _awaitingScopePush = true;
        StartConnect(ct => _viewModel.ConnectHostAsync(normalized, ct));
    }

    internal void ConnectSavedProfile(SavedCameraProfile profile)
    {
        if (_dismissing || _disposed) return;
        _connectingSavedProfileId = profile.ProfileId;
        _switchingScope = false;
        _awaitingScopePush = true;
        RefreshVisibleControllers();
        StartConnect(ct => _viewModel.ConnectSavedProfileAsync(profile, ct));
    }

    internal void SwitchScopeFromHome()
    {
        if (_dismissing || _disposed) return;
        _connectingSavedProfileId = null;
        _switchingScope = true;
        _awaitingScopePush = true;
        RefreshVisibleControllers();
        StartConnect(async ct =>
        {
            try
            {
                await _viewModel.LoadSlotsAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    _switchingScope = false;
                    SyncFlow();
                });
            }
        });
    }

    internal void DisconnectFromHome()
    {
        if (_dismissing || _disposed) return;
        CancelActiveConnect();
        _awaitingScopePush = false;
        StartDetached(ct => _viewModel.DisconnectAsync(ct));
    }

    internal void SubmitCredentials()
    {
        if (_dismissing || _disposed) return;
        _awaitingScopePush = true;
        if (_viewModel.ConnectionState == CameraConnectionState.AwaitingCredentials)
        {
            StartDetached(ct => _viewModel.SubmitSshCredentialsAsync(ct));
        }
        else
        {
            StartConnect(ct => _viewModel.SubmitSshCredentialsAsync(ct));
        }
    }

    internal void OpenScope(CameraDateBucket? bucket, string scopeKey)
    {
        if (_dismissing || _disposed || _openingScopeKey != null) return;
        CancelScopeOpen();
        _openingScopeKey = scopeKey;
        RefreshVisibleControllers();
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _scopeCts = cts;
        _ = ExecuteScopeOpenAsync(bucket, cts);
    }

    internal void DeleteSavedProfile(string profileId, Action<bool> completion)
    {
        if (_dismissing || _disposed)
        {
            completion(false);
            return;
        }

        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _ = DeleteSavedProfileCoreAsync(profileId, cts, completion);
    }

    internal void OnLanPopped()
    {
        CancelActiveConnect();
        _awaitingScopePush = false;
        _viewModel.ClearError();
    }

    internal void OnCredentialsPopped()
    {
        CancelActiveConnect();
        _awaitingScopePush = false;
        _viewModel.ClearError();
    }

    internal void OnScopePopped()
    {
        CancelScopeOpen();
        _awaitingScopePush = false;
    }

    internal void CancelActiveConnect()
    {
        CancellationTokenSource? previous = _connectCts;
        _connectCts = null;
        _connectingSavedProfileId = null;
        _switchingScope = false;
        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }

        DismissPairingAlertIfNeeded();
        RefreshVisibleControllers();
    }

    private void CancelScopeOpen()
    {
        CancellationTokenSource? previous = _scopeCts;
        _scopeCts = null;
        _openingScopeKey = null;
        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void StartConnect(Func<CancellationToken, Task> operation)
    {
        CancelActiveConnectCore(keepIndicators: true);
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _connectCts = cts;
        _ = ExecuteConnectAsync(operation, cts);
    }

    private void CancelActiveConnectCore(bool keepIndicators)
    {
        CancellationTokenSource? previous = _connectCts;
        _connectCts = null;
        if (!keepIndicators)
        {
            _connectingSavedProfileId = null;
            _switchingScope = false;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void StartDetached(Func<CancellationToken, Task> operation)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _ = ExecuteDetachedAsync(operation, cts);
    }

    private async Task ExecuteConnectAsync(Func<CancellationToken, Task> operation, CancellationTokenSource cts)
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
            Logger.LogWarning(exception, "[Camera] 连接相机操作异常");
        }
        finally
        {
            UiDispatcher.Post(() =>
            {
                if (ReferenceEquals(_connectCts, cts))
                {
                    _connectCts = null;
                    _connectingSavedProfileId = null;
                    _switchingScope = false;
                }

                cts.Dispose();
                if (!_disposed && !_dismissing) SyncFlow();
            });
        }
    }

    private async Task ExecuteDetachedAsync(Func<CancellationToken, Task> operation, CancellationTokenSource cts)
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
            Logger.LogWarning(exception, "[Camera] 相机浮窗操作异常");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task ExecuteScopeOpenAsync(CameraDateBucket? bucket, CancellationTokenSource cts)
    {
        try
        {
            await _viewModel.OpenScopeAsync(bucket, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Camera] 打开照片范围失败");
        }
        finally
        {
            UiDispatcher.Post(() =>
            {
                if (ReferenceEquals(_scopeCts, cts))
                {
                    _scopeCts = null;
                    _openingScopeKey = null;
                }

                cts.Dispose();
                if (!_disposed && !_dismissing) SyncFlow();
            });
        }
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
                RefreshVisibleControllers();
                completion(true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await UiDispatcher.InvokeAsync(() => completion(false)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Camera] 删除已保存相机失败");
            await UiDispatcher.InvokeAsync(() => completion(false)).ConfigureAwait(false);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed) return;
        if (!NSThread.IsMain)
        {
            UiDispatcher.Post(SyncFlow);
            return;
        }

        SyncFlow();
    }

    private void SyncFlow()
    {
        if (_disposed || _dismissing) return;

        if (_viewModel.IsHandedOffToMain)
        {
            DismissSheet();
            return;
        }

        // 1. 瞬态配对等待弹窗（仅非 SSH 明文模式要求相机屏幕确认时触发）
        if (_viewModel.ConnectionState == CameraConnectionState.AwaitingPairingApproval)
        {
            PresentPairingAlertIfNeeded();
        }
        else
        {
            DismissPairingAlertIfNeeded();
        }

        // 2. 自动推进多级导航栈
        if (_viewModel.ConnectionState == CameraConnectionState.AwaitingCredentials)
        {
            EnsureCredentialsPushed();
        }
        else if (_awaitingScopePush
            && _viewModel.IsConnected
            && !_viewModel.IsBusy
            && !_switchingScope
            && _viewModel.Page == CameraConnectPage.ScopeSelect)
        {
            _awaitingScopePush = false;
            _connectingSavedProfileId = null;
            EnsureScopeSelectPushed();
        }

        // 3. SSH 主机密钥指纹确认弹窗（首次连接或指纹变更）
        if (_viewModel.ConnectionState == CameraConnectionState.AwaitingHostKeyTrust
            && _viewModel.PendingHostKeyChallenge is { } challenge)
        {
            PresentHostKeyAlertIfNeeded(challenge);
        }

        // 4. 所有错误一律使用原生弹窗
        if (!string.IsNullOrWhiteSpace(_viewModel.ErrorMessage))
        {
            _awaitingScopePush = false;
            _connectingSavedProfileId = null;
            _switchingScope = false;
            PresentErrorAlertIfNeeded(_viewModel.ErrorMessage);
        }

        RefreshVisibleControllers();
    }

    private void EnsureCredentialsPushed()
    {
        if (_navigation.ViewControllers?.Any(vc => vc is SonyCredentialsViewController) == true)
            return;
        _navigation.TopViewController?.View?.EndEditing(true);
        _navigation.PushViewController(new SonyCredentialsViewController(this), true);
    }

    private void EnsureScopeSelectPushed()
    {
        if (_navigation.ViewControllers?.Any(vc => vc is CameraScopeSelectViewController) == true)
            return;
        _navigation.TopViewController?.View?.EndEditing(true);
        _navigation.PushViewController(new CameraScopeSelectViewController(this), true);
    }

    private void RefreshVisibleControllers()
    {
        UIViewController[]? controllers = _navigation.ViewControllers;
        if (controllers == null) return;
        foreach (UIViewController controller in controllers)
        {
            if (controller is ICameraConnectScreen screen) screen.RefreshFromState();
        }
    }

    private void PresentPairingAlertIfNeeded()
    {
        if (_pairingAlert != null || _hostKeyAlert != null || _errorAlert != null) return;
        var alert = UIAlertController.Create(
            Strings.Camera.Title,
            Strings.Camera.Pairing,
            UIAlertControllerStyle.Alert);
        alert.OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
        alert.AddAction(UIAlertAction.Create(
            Strings.Camera.Cancel,
            UIAlertActionStyle.Cancel,
            _ =>
            {
                _pairingAlert = null;
                CancelActiveConnect();
            }));
        _pairingAlert = alert;
        PresentAlertOnTop(alert);
    }

    private void DismissPairingAlertIfNeeded(Action? afterDismiss = null)
    {
        UIAlertController? alert = _pairingAlert;
        if (alert == null)
        {
            afterDismiss?.Invoke();
            return;
        }

        _pairingAlert = null;
        if (alert.PresentingViewController != null)
        {
            alert.DismissViewController(true, afterDismiss);
        }
        else
        {
            afterDismiss?.Invoke();
        }
    }

    private void PresentHostKeyAlertIfNeeded(CameraHostKeyChallenge challenge)
    {
        string signature = $"{challenge.ProfileId}:{challenge.Sha256Fingerprint}:{challenge.IsChanged}";
        if (_hostKeyAlert != null && string.Equals(_presentedHostKeySignature, signature, StringComparison.Ordinal))
            return;

        _presentedHostKeySignature = signature;
        void Show()
        {
            if (_disposed || _dismissing || _hostKeyAlert != null) return;
            string title = challenge.IsChanged ? Strings.Camera.HostKeyChanged : Strings.Camera.HostKey;
            string message = $"SHA-256\n{challenge.Sha256Fingerprint}";
            var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
            alert.OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
            alert.AddAction(UIAlertAction.Create(
                Strings.Camera.Cancel,
                UIAlertActionStyle.Cancel,
                _ =>
                {
                    _hostKeyAlert = null;
                    _presentedHostKeySignature = null;
                    _awaitingScopePush = false;
                    StartDetached(async ct =>
                    {
                        await _viewModel.ResolveHostKeyAsync(false, ct).ConfigureAwait(false);
                        UiDispatcher.Post(CancelActiveConnect);
                    });
                }));
            alert.AddAction(UIAlertAction.Create(
                Strings.Camera.Trust,
                challenge.IsChanged ? UIAlertActionStyle.Destructive : UIAlertActionStyle.Default,
                _ =>
                {
                    _hostKeyAlert = null;
                    _presentedHostKeySignature = null;
                    StartDetached(ct => _viewModel.ResolveHostKeyAsync(true, ct));
                }));
            _hostKeyAlert = alert;
            PresentAlertOnTop(alert);
        }

        DismissPairingAlertIfNeeded(Show);
    }

    private void PresentErrorAlertIfNeeded(string message)
    {
        if (_errorAlert != null && string.Equals(_presentedErrorMessage, message, StringComparison.Ordinal))
            return;
        if (_hostKeyAlert != null) return;

        _presentedErrorMessage = message;
        void Show()
        {
            if (_disposed || _dismissing || _errorAlert != null) return;
            var alert = UIAlertController.Create(
                Strings.Camera.ConnectFailed,
                message,
                UIAlertControllerStyle.Alert);
            alert.OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
            alert.AddAction(UIAlertAction.Create(
                Strings.Camera.Ok,
                UIAlertActionStyle.Default,
                _ =>
                {
                    _errorAlert = null;
                    _presentedErrorMessage = null;
                    _viewModel.ClearError();
                    RefreshVisibleControllers();
                }));
            _errorAlert = alert;
            PresentAlertOnTop(alert);
        }

        DismissPairingAlertIfNeeded(Show);
    }

    private void PresentAlertOnTop(UIAlertController alert)
    {
        UIViewController presenter = _navigation.PresentedViewController ?? _navigation;
        if (presenter is UIAlertController) return;
        presenter.PresentViewController(alert, true, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        CancelActiveConnectCore(keepIndicators: false);
        CancelScopeOpen();
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        _lifetimeCts.Dispose();
    }
}

/// <summary>多级导航栈内的子页面刷新契约。</summary>
internal interface ICameraConnectScreen
{
    void RefreshFromState();
}

/// <summary>Level 1 · 连接相机首页（当前连接、已保存相机、添加相机品牌入口）。</summary>
internal sealed class CameraHomeViewController : UITableViewController, ICameraConnectScreen
{
    private const string BasicCellId = "CameraHomeBasicCell";

    private readonly iOSCameraConnectFlowCoordinator _flow;
    private readonly List<SectionData> _sections = [];
    private string _lastSignature = string.Empty;

    internal CameraHomeViewController(iOSCameraConnectFlowCoordinator flow)
        : base(UITableViewStyle.InsetGrouped)
    {
        _flow = flow;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Camera.Title;
        NavigationItem.RightBarButtonItem = iOSCameraSheetUi.CreateCloseButton(_flow.DismissSheet);
        iOSCameraSheetUi.ConfigureInsetGroupedTable(TableView);
        RefreshFromState();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        RefreshFromState();
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsBeingDismissed || NavigationController?.IsBeingDismissed == true)
            _flow.NotifyDismissed();
    }

    public void RefreshFromState()
    {
        if (!IsViewLoaded) return;
        CameraConnectionViewModel vm = _flow.ViewModel;
        string signature = BuildSignature(vm);
        if (string.Equals(signature, _lastSignature, StringComparison.Ordinal)) return;
        _lastSignature = signature;

        _sections.Clear();
        BuildSections(vm);
        TableView.ReloadData();
    }

    private string BuildSignature(CameraConnectionViewModel vm)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(vm.IsConnected ? '1' : '0').Append('|')
            .Append(_flow.IsSwitchingScope ? '1' : '0').Append('|')
            .Append(_flow.ConnectingSavedProfileId ?? string.Empty).Append('|')
            .Append(vm.ConnectionInfo?.ModelName).Append(':')
            .Append(vm.ConnectionInfo?.DisplayName).Append(':')
            .Append(vm.ConnectionInfo?.Host).Append(':')
            .Append(vm.ConnectionInfo?.IsEncrypted == true ? '1' : '0').Append('|');
        foreach (SavedCameraProfile profile in vm.SavedProfiles)
        {
            sb.Append(profile.ProfileId).Append(':')
                .Append(profile.DisplayName).Append(':')
                .Append(profile.ModelName).Append(':')
                .Append(profile.LastHost).Append(';');
        }

        return sb.ToString();
    }

    private void BuildSections(CameraConnectionViewModel vm)
    {
        if (vm.IsConnected && vm.ConnectionInfo is { } info)
        {
            var connected = new SectionData(Strings.Camera.CurrentConnection);
            string model = iOSCameraSheetUi.FirstNonEmpty(info.ModelName, info.DisplayName, info.SerialNumber, info.Host);
            string? subtitle = string.Equals(info.Host, model, StringComparison.Ordinal) ? null : info.Host;
            connected.Rows.Add(new RowData
            {
                Title = model,
                Subtitle = subtitle,
                Symbol = info.IsEncrypted ? "lock.fill" : "lock.open.fill",
                SymbolTint = info.IsEncrypted ? UIColor.SystemGreen : UIColor.SystemOrange,
                AccessibilityValue = info.IsEncrypted ? Strings.Camera.Encrypted : Strings.Camera.Unencrypted,
            });
            connected.Rows.Add(new RowData
            {
                Title = Strings.Camera.SwitchScope,
                Symbol = "calendar",
                ShowDisclosure = !_flow.IsSwitchingScope,
                ShowSpinner = _flow.IsSwitchingScope,
                Enabled = !_flow.IsSwitchingScope,
                Tap = _flow.SwitchScopeFromHome,
            });
            connected.Rows.Add(new RowData
            {
                Title = Strings.Camera.Disconnect,
                TitleColor = UIColor.SystemRed,
                Centered = true,
                Tap = _flow.DisconnectFromHome,
            });
            _sections.Add(connected);
        }

        if (vm.SavedProfiles.Count > 0)
        {
            var saved = new SectionData(Strings.Camera.SavedCameras);
            foreach (SavedCameraProfile profile in vm.SavedProfiles)
            {
                SavedCameraProfile captured = profile;
                string title = iOSCameraSheetUi.FirstNonEmpty(captured.DisplayName, captured.ModelName, captured.LastHost);
                string? subtitle = iOSCameraSheetUi.FirstNonEmpty(captured.ModelName, captured.LastHost);
                if (string.Equals(subtitle, title, StringComparison.Ordinal)) subtitle = null;
                bool isConnectingThis = string.Equals(
                    _flow.ConnectingSavedProfileId,
                    captured.ProfileId,
                    StringComparison.Ordinal);
                bool anyBusy = _flow.ConnectingSavedProfileId != null || _flow.IsSwitchingScope;
                saved.Rows.Add(new RowData
                {
                    Title = title,
                    Subtitle = subtitle,
                    BadgeSymbol = AppleSymbolNames.Menu.ConnectCamera,
                    BadgeColor = UIColor.SystemBlue,
                    ShowDisclosure = !isConnectingThis,
                    ShowSpinner = isConnectingThis,
                    Enabled = !anyBusy,
                    Tap = () => _flow.ConnectSavedProfile(captured),
                    Swipe = () => CreateDeleteSwipe(captured.ProfileId),
                });
            }

            _sections.Add(saved);
        }

        var add = new SectionData(Strings.Camera.AddCamera);
        add.Rows.Add(new RowData
        {
            Title = Strings.Camera.Sony,
            BadgeSymbol = AppleSymbolNames.Menu.ConnectCamera,
            BadgeColor = UIColor.SystemBlue,
            ShowDisclosure = true,
            Tap = _flow.PushSonyMode,
        });
        _sections.Add(add);
    }

    private UISwipeActionsConfiguration CreateDeleteSwipe(string profileId)
    {
        UIContextualAction delete = UIContextualAction.FromContextualActionStyle(
            UIContextualActionStyle.Destructive,
            Strings.Camera.Delete,
            (_, _, completion) => _flow.DeleteSavedProfile(profileId, completed => completion(completed)));
        UISwipeActionsConfiguration config = UISwipeActionsConfiguration.FromActions([delete]);
        config.PerformsFirstActionWithFullSwipe = false;
        return config;
    }

    public override nint NumberOfSections(UITableView tableView) => _sections.Count;

    public override nint RowsInSection(UITableView tableView, nint section)
        => _sections[(int)section].Rows.Count;

    public override string? TitleForHeader(UITableView tableView, nint section)
        => _sections[(int)section].Header;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        RowData row = _sections[(int)indexPath.Section].Rows[(int)indexPath.Row];
        UITableViewCell cell = tableView.DequeueReusableCell(BasicCellId)
            ?? new UITableViewCell(UITableViewCellStyle.Default, BasicCellId);
        iOSCameraSheetUi.ApplyRow(cell, row);
        return cell;
    }

    public override bool CanEditRow(UITableView tableView, NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].Rows[(int)indexPath.Row].Swipe != null;

    public override UITableViewCellEditingStyle EditingStyleForRow(UITableView tableView, NSIndexPath indexPath)
        => UITableViewCellEditingStyle.None;

    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(
        UITableView tableView,
        NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].Rows[(int)indexPath.Row].Swipe?.Invoke();

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        RowData row = _sections[(int)indexPath.Section].Rows[(int)indexPath.Row];
        if (row.Enabled) row.Tap?.Invoke();
    }
}

/// <summary>Level 2 · SONY 连接方式选择（本地局域网 / 相机热点）。</summary>
internal sealed class SonyConnectionModeViewController : UITableViewController, ICameraConnectScreen
{
    private const string CellId = "SonyModeCell";

    private readonly iOSCameraConnectFlowCoordinator _flow;

    internal SonyConnectionModeViewController(iOSCameraConnectFlowCoordinator flow)
        : base(UITableViewStyle.InsetGrouped)
    {
        _flow = flow;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Camera.Sony;
        NavigationItem.RightBarButtonItem = iOSCameraSheetUi.CreateCloseButton(_flow.DismissSheet);
        iOSCameraSheetUi.ConfigureInsetGroupedTable(TableView);
    }

    public void RefreshFromState()
    {
    }

    public override nint NumberOfSections(UITableView tableView) => 1;

    public override nint RowsInSection(UITableView tableView, nint section) => 2;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        UITableViewCell cell = tableView.DequeueReusableCell(CellId)
            ?? new UITableViewCell(UITableViewCellStyle.Default, CellId);
        if (indexPath.Row == 0)
        {
            iOSCameraSheetUi.ApplyRow(cell, new RowData
            {
                Title = Strings.Camera.LocalLan,
                BadgeSymbol = "wifi",
                BadgeColor = UIColor.SystemBlue,
                ShowDisclosure = true,
                Enabled = true,
                Tap = _flow.PushSonyLan,
            });
        }
        else
        {
            iOSCameraSheetUi.ApplyRow(cell, new RowData
            {
                Title = Strings.Camera.Hotspot,
                TrailingValue = Strings.Camera.Unsupported,
                BadgeSymbol = "personalhotspot",
                BadgeColor = UIColor.SystemBlue,
                ShowDisclosure = false,
                Enabled = false,
            });
        }

        return cell;
    }

    public override NSIndexPath? WillSelectRow(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Row == 0 ? indexPath : null;

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        if (indexPath.Row == 0) _flow.PushSonyLan();
    }
}

/// <summary>Level 3 · SONY 本地局域网（电脑遥控）引导与 IP 输入页。</summary>
internal sealed class SonyLanConnectViewController : UITableViewController, ICameraConnectScreen
{
    private readonly iOSCameraConnectFlowCoordinator _flow;
    private UITextField? _ipField;
    private UIButton? _connectButton;
    private UITableViewCell? _guideCell;
    private UITableViewCell? _ipCell;
    private UITableViewCell? _buttonCell;

    internal SonyLanConnectViewController(iOSCameraConnectFlowCoordinator flow)
        : base(UITableViewStyle.InsetGrouped)
    {
        _flow = flow;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Camera.LocalLan;
        NavigationItem.RightBarButtonItem = iOSCameraSheetUi.CreateCloseButton(_flow.DismissSheet);
        iOSCameraSheetUi.ConfigureInsetGroupedTable(TableView, dismissKeyboardOnTap: true, view: View);

        _guideCell = iOSCameraSheetUi.CreateGuideCardCell(
        [
            new GuideItem(0, Strings.Camera.LanGuideWifi),
            new GuideItem(1, Strings.Camera.LanGuideWifiOn),
            new GuideItem(1, Strings.Camera.LanGuideAp),
            new GuideItem(1, Strings.Camera.LanGuideIp),
            new GuideItem(0, Strings.Camera.LanGuidePcRemote),
        ]);
        _ipCell = iOSCameraSheetUi.CreateTextFieldCell(
            placeholder: Strings.Camera.ManualHost,
            initialText: _flow.ViewModel.HostAddress,
            keyboardType: UIKeyboardType.NumbersAndPunctuation,
            returnKeyType: UIReturnKeyType.Go,
            secure: false,
            contentType: null,
            onChanged: value =>
            {
                _flow.ViewModel.HostAddress = value;
                UpdateControls();
            },
            onReturn: SubmitConnect,
            out _ipField);
        _buttonCell = iOSCameraSheetUi.CreatePrimaryButtonCell(
            Strings.Camera.Connect,
            SubmitConnect,
            out _connectButton);

        UpdateControls();
    }

    public override void ViewWillDisappear(bool animated)
    {
        View?.EndEditing(true);
        base.ViewWillDisappear(animated);
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsMovingFromParentViewController) _flow.OnLanPopped();
    }

    public void RefreshFromState()
    {
        if (!IsViewLoaded) return;
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool isLoading = _flow.IsLanConnecting;
        if (_ipField != null)
        {
            _ipField.Enabled = !isLoading;
            if (!_ipField.IsFirstResponder
                && !string.Equals(_ipField.Text, _flow.ViewModel.HostAddress, StringComparison.Ordinal))
            {
                _ipField.Text = _flow.ViewModel.HostAddress;
            }
        }

        if (_connectButton != null)
        {
            iOSCameraSheetUi.UpdatePrimaryButton(
                _connectButton,
                Strings.Camera.Connect,
                isLoading: isLoading,
                isEnabled: _flow.ViewModel.CanConnect);
        }
    }

    private void SubmitConnect()
    {
        if (!_flow.ViewModel.CanConnect) return;
        View?.EndEditing(true);
        _flow.ConnectHost(_ipField?.Text ?? _flow.ViewModel.HostAddress);
    }

    public override nint NumberOfSections(UITableView tableView) => 3;

    public override nint RowsInSection(UITableView tableView, nint section) => 1;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Section switch
        {
            0 => _guideCell!,
            1 => _ipCell!,
            _ => _buttonCell!,
        };
}

/// <summary>Level 4 · SONY 访问身份验证（SSH 用户名与密码）页。</summary>
internal sealed class SonyCredentialsViewController : UITableViewController, ICameraConnectScreen
{
    private readonly iOSCameraConnectFlowCoordinator _flow;
    private UITextField? _usernameField;
    private UITextField? _passwordField;
    private UIButton? _connectButton;
    private UITableViewCell? _guideCell;
    private UITableViewCell? _usernameCell;
    private UITableViewCell? _passwordCell;
    private UITableViewCell? _buttonCell;

    internal SonyCredentialsViewController(iOSCameraConnectFlowCoordinator flow)
        : base(UITableViewStyle.InsetGrouped)
    {
        _flow = flow;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Camera.Credentials;
        NavigationItem.RightBarButtonItem = iOSCameraSheetUi.CreateCloseButton(_flow.DismissSheet);
        iOSCameraSheetUi.ConfigureInsetGroupedTable(TableView, dismissKeyboardOnTap: true, view: View);

        _guideCell = iOSCameraSheetUi.CreateGuideCardCell(
        [
            new GuideItem(0, Strings.Camera.AuthGuideMenu),
            new GuideItem(1, Strings.Camera.AuthGuideInfo),
        ]);
        _usernameCell = iOSCameraSheetUi.CreateTextFieldCell(
            placeholder: Strings.Camera.Username,
            initialText: _flow.ViewModel.SshUsername,
            keyboardType: UIKeyboardType.AsciiCapable,
            returnKeyType: UIReturnKeyType.Next,
            secure: false,
            contentType: UITextContentType.Username,
            onChanged: value =>
            {
                _flow.ViewModel.SshUsername = value;
                UpdateControls();
            },
            onReturn: () => _passwordField?.BecomeFirstResponder(),
            out _usernameField);
        _passwordCell = iOSCameraSheetUi.CreateTextFieldCell(
            placeholder: Strings.Camera.Password,
            initialText: _flow.ViewModel.SshPassword,
            keyboardType: UIKeyboardType.AsciiCapable,
            returnKeyType: UIReturnKeyType.Go,
            secure: true,
            contentType: UITextContentType.Password,
            onChanged: value =>
            {
                _flow.ViewModel.SshPassword = value;
                UpdateControls();
            },
            onReturn: SubmitCredentials,
            out _passwordField);
        _buttonCell = iOSCameraSheetUi.CreatePrimaryButtonCell(
            Strings.Camera.Connect,
            SubmitCredentials,
            out _connectButton);

        UpdateControls();
    }

    public override void ViewWillDisappear(bool animated)
    {
        View?.EndEditing(true);
        base.ViewWillDisappear(animated);
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsMovingFromParentViewController) _flow.OnCredentialsPopped();
    }

    public void RefreshFromState()
    {
        if (!IsViewLoaded) return;
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool isLoading = _flow.ViewModel.IsCredentialsSubmitting;
        if (_usernameField != null)
        {
            _usernameField.Enabled = !isLoading;
            if (!_usernameField.IsFirstResponder
                && !string.Equals(_usernameField.Text, _flow.ViewModel.SshUsername, StringComparison.Ordinal))
            {
                _usernameField.Text = _flow.ViewModel.SshUsername;
            }
        }

        if (_passwordField != null)
        {
            _passwordField.Enabled = !isLoading;
            if (!_passwordField.IsFirstResponder
                && !string.Equals(_passwordField.Text, _flow.ViewModel.SshPassword, StringComparison.Ordinal))
            {
                _passwordField.Text = _flow.ViewModel.SshPassword;
            }
        }

        if (_connectButton != null)
        {
            iOSCameraSheetUi.UpdatePrimaryButton(
                _connectButton,
                Strings.Camera.Connect,
                isLoading: isLoading,
                isEnabled: _flow.ViewModel.CanSubmitCredentials);
        }
    }

    private void SubmitCredentials()
    {
        if (!_flow.ViewModel.CanSubmitCredentials) return;
        View?.EndEditing(true);
        _flow.SubmitCredentials();
    }

    public override nint NumberOfSections(UITableView tableView) => 3;

    public override nint RowsInSection(UITableView tableView, nint section)
        => section == 1 ? 2 : 1;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Section switch
        {
            0 => _guideCell!,
            1 => indexPath.Row == 0 ? _usernameCell! : _passwordCell!,
            _ => _buttonCell!,
        };
}

/// <summary>Level 5 · 选择卡槽（多卡槽时）与拍摄日期范围页。</summary>
internal sealed class CameraScopeSelectViewController : UITableViewController, ICameraConnectScreen
{
    private const string BasicCellId = "CameraScopeBasicCell";
    private const string AllPhotosScopeKey = "__all__";

    private readonly iOSCameraConnectFlowCoordinator _flow;
    private string _lastSignature = string.Empty;

    internal CameraScopeSelectViewController(iOSCameraConnectFlowCoordinator flow)
        : base(UITableViewStyle.InsetGrouped)
    {
        _flow = flow;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Camera.SelectScope;
        NavigationItem.RightBarButtonItem = iOSCameraSheetUi.CreateCloseButton(_flow.DismissSheet);
        iOSCameraSheetUi.ConfigureInsetGroupedTable(TableView);
        RefreshFromState();
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsMovingFromParentViewController) _flow.OnScopePopped();
    }

    public void RefreshFromState()
    {
        if (!IsViewLoaded) return;
        string signature = BuildSignature();
        if (string.Equals(signature, _lastSignature, StringComparison.Ordinal)) return;
        _lastSignature = signature;
        TableView.ReloadData();
    }

    private string BuildSignature()
    {
        CameraConnectionViewModel vm = _flow.ViewModel;
        var sb = new System.Text.StringBuilder();
        sb.Append(vm.SelectedSlotId).Append('|')
            .Append(_flow.OpeningScopeKey ?? string.Empty).Append('|');
        foreach (CameraSlotInfo slot in vm.Slots)
        {
            sb.Append(slot.SlotId).Append(':').Append(slot.DisplayName).Append('(');
            foreach (CameraDateBucket bucket in slot.DateBuckets)
                sb.Append(bucket.LocalTimeMs).Append(',');
            sb.Append(");");
        }

        return sb.ToString();
    }

    private bool HasSlotSection => _flow.ViewModel.HasMultipleSlots;

    private int DateSectionIndex => HasSlotSection ? 1 : 0;

    public override nint NumberOfSections(UITableView tableView) => HasSlotSection ? 2 : 1;

    public override string? TitleForHeader(UITableView tableView, nint section)
    {
        if (HasSlotSection && section == 0) return Strings.Camera.Slots;
        return Strings.Camera.Dates;
    }

    public override nint RowsInSection(UITableView tableView, nint section)
    {
        if (HasSlotSection && section == 0) return 1;
        CameraConnectionViewModel vm = _flow.ViewModel;
        if (vm.SelectedSlot is null || vm.DateBuckets.Count == 0) return 1;
        return 1 + vm.DateBuckets.Count;
    }

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        if (HasSlotSection && indexPath.Section == 0)
            return CreateSlotSegmentedCell();

        UITableViewCell cell = tableView.DequeueReusableCell(BasicCellId)
            ?? new UITableViewCell(UITableViewCellStyle.Default, BasicCellId);
        CameraConnectionViewModel vm = _flow.ViewModel;
        bool openingAny = _flow.OpeningScopeKey != null;

        if (vm.SelectedSlot is null || vm.DateBuckets.Count == 0)
        {
            iOSCameraSheetUi.ApplyRow(cell, new RowData
            {
                Title = Strings.Camera.EmptySlot,
                TitleColor = UIColor.SecondaryLabel,
                Symbol = "photo.on.rectangle",
                SymbolTint = UIColor.TertiaryLabel,
                Centered = true,
                Enabled = false,
            });
            return cell;
        }

        if (indexPath.Row == 0)
        {
            bool loading = string.Equals(_flow.OpeningScopeKey, AllPhotosScopeKey, StringComparison.Ordinal);
            iOSCameraSheetUi.ApplyRow(cell, new RowData
            {
                Title = Strings.Camera.AllPhotos,
                Symbol = "photo.on.rectangle",
                ShowSpinner = loading,
                Enabled = !openingAny,
                Tap = () => _flow.OpenScope(null, AllPhotosScopeKey),
            });
            return cell;
        }

        CameraDateBucket bucket = vm.DateBuckets[(int)indexPath.Row - 1];
        string key = bucket.LocalTimeMs.ToString(CultureInfo.InvariantCulture);
        bool bucketLoading = string.Equals(_flow.OpeningScopeKey, key, StringComparison.Ordinal);
        iOSCameraSheetUi.ApplyRow(cell, new RowData
        {
            Title = bucket.LocalWallClock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Symbol = "calendar",
            ShowSpinner = bucketLoading,
            Enabled = !openingAny,
            Tap = () => _flow.OpenScope(bucket, key),
        });
        return cell;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        if (indexPath.Section != DateSectionIndex || _flow.OpeningScopeKey != null) return;
        CameraConnectionViewModel vm = _flow.ViewModel;
        if (vm.SelectedSlot is null || vm.DateBuckets.Count == 0) return;

        if (indexPath.Row == 0)
        {
            _flow.OpenScope(null, AllPhotosScopeKey);
            return;
        }

        int dateIndex = (int)indexPath.Row - 1;
        if (dateIndex >= 0 && dateIndex < vm.DateBuckets.Count)
        {
            CameraDateBucket bucket = vm.DateBuckets[dateIndex];
            _flow.OpenScope(bucket, bucket.LocalTimeMs.ToString(CultureInfo.InvariantCulture));
        }
    }

    private UITableViewCell CreateSlotSegmentedCell()
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        IReadOnlyList<CameraSlotInfo> slots = _flow.ViewModel.Slots;
        var titles = new string[slots.Count];
        int selectedIndex = 0;
        for (int index = 0; index < slots.Count; index++)
        {
            CameraSlotInfo slot = slots[index];
            titles[index] = string.IsNullOrWhiteSpace(slot.DisplayName)
                ? Strings.Camera.Slot((int)slot.SlotId)
                : slot.DisplayName;
            if (_flow.ViewModel.SelectedSlotId == slot.SlotId) selectedIndex = index;
        }

        var control = new UISegmentedControl(titles)
        {
            SelectedSegment = selectedIndex,
            Enabled = _flow.OpeningScopeKey == null,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        control.ValueChanged += (_, _) =>
        {
            int index = (int)control.SelectedSegment;
            if (index >= 0 && index < slots.Count)
            {
                _flow.ViewModel.SelectSlot(slots[index].SlotId);
                RefreshFromState();
            }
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
}

/// <summary>相机连接浮窗共用原生控件构建器与列表样式助手。</summary>
internal static class iOSCameraSheetUi
{
    internal static UIBarButtonItem CreateCloseButton(Action onClose)
        => new(UIBarButtonSystemItem.Close, (_, _) => onClose());

    internal static void ConfigureInsetGroupedTable(
        UITableView tableView,
        bool dismissKeyboardOnTap = false,
        UIView? view = null)
    {
        tableView.BackgroundColor = UIColor.SystemGroupedBackground;
        tableView.CellLayoutMarginsFollowReadableWidth = false;
        tableView.KeyboardDismissMode = UIScrollViewKeyboardDismissMode.Interactive;
        tableView.RowHeight = UITableView.AutomaticDimension;
        tableView.EstimatedRowHeight = (nfloat)iOSNativeSettingsMetrics.ListRowHeight;
        tableView.SectionHeaderHeight = UITableView.AutomaticDimension;
        tableView.SectionFooterHeight = UITableView.AutomaticDimension;

        if (dismissKeyboardOnTap && view != null)
        {
            var tap = new UITapGestureRecognizer(() => view.EndEditing(true)) { CancelsTouchesInView = false };
            tap.Delegate = new iOSNonControlTapDelegate();
            tableView.AddGestureRecognizer(tap);
        }
    }

    internal static void ApplyRow(UITableViewCell cell, RowData row)
    {
        UIListContentConfiguration config = !string.IsNullOrWhiteSpace(row.TrailingValue)
            ? UIListContentConfiguration.ValueCellConfiguration
            : UIListContentConfiguration.SubtitleCellConfiguration;

        config.Text = row.Title ?? string.Empty;
        config.TextProperties.Color = row.TitleColor ?? (row.Enabled ? UIColor.Label : UIColor.TertiaryLabel);
        config.TextProperties.NumberOfLines = 0;
        if (row.Centered) config.TextProperties.Alignment = UIListContentTextAlignment.Center;

        if (!string.IsNullOrWhiteSpace(row.TrailingValue))
        {
            config.SecondaryText = row.TrailingValue;
            config.SecondaryTextProperties.Color = UIColor.TertiaryLabel;
        }
        else if (!string.IsNullOrWhiteSpace(row.Subtitle))
        {
            config.SecondaryText = row.Subtitle;
            config.SecondaryTextProperties.Color = UIColor.SecondaryLabel;
            config.SecondaryTextProperties.NumberOfLines = 0;
        }

        if (!string.IsNullOrWhiteSpace(row.BadgeSymbol))
        {
            config.Image = iOSCategoryIconBadge.Create(
                row.BadgeSymbol,
                row.BadgeColor ?? UIColor.SystemBlue,
                row.Enabled);
            config.ImageProperties.ReservedLayoutSize = new CGSize(iOSCategoryIconBadge.Size, iOSCategoryIconBadge.Size);
        }
        else if (!string.IsNullOrWhiteSpace(row.Symbol))
        {
            config.Image = iOSSymbols.Symbol(row.Symbol, 18);
            config.ImageProperties.TintColor = row.Enabled
                ? row.SymbolTint ?? row.TitleColor ?? UIColor.SecondaryLabel
                : UIColor.TertiaryLabel;
        }
        else
        {
            config.Image = null;
            config.ImageToTextPadding = 0;
        }

        cell.ContentConfiguration = config;
        cell.AccessibilityValue = row.AccessibilityValue ?? string.Empty;

        if (row.ShowSpinner)
        {
            var spinner = new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium);
            spinner.StartAnimating();
            cell.AccessoryView = spinner;
            cell.Accessory = UITableViewCellAccessory.None;
        }
        else
        {
            cell.AccessoryView = null;
            cell.Accessory = row.ShowDisclosure && row.Enabled && row.Tap != null
                ? UITableViewCellAccessory.DisclosureIndicator
                : UITableViewCellAccessory.None;
        }

        cell.SelectionStyle = row.Tap != null && row.Enabled
            ? UITableViewCellSelectionStyle.Default
            : UITableViewCellSelectionStyle.None;
        if (row.Enabled) cell.AccessibilityTraits &= ~UIAccessibilityTrait.NotEnabled;
        else cell.AccessibilityTraits |= UIAccessibilityTrait.NotEnabled;
    }

    internal static UITableViewCell CreateGuideCardCell(IReadOnlyList<GuideItem> items)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        UIFont bodyFont = UIFont.PreferredSubheadline!;
        var rows = new UIView[items.Count];
        for (int index = 0; index < items.Count; index++)
        {
            GuideItem item = items[index];
            rows[index] = CreateGuideRow(item, bodyFont);
        }

        var stack = new UIStackView(rows)
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Alignment = UIStackViewAlignment.Fill,
            Spacing = 8,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        for (int index = 1; index < items.Count; index++)
        {
            if (items[index].IndentLevel == 0 && items[index - 1].IndentLevel > 0)
                stack.SetCustomSpacing(14, rows[index - 1]);
        }

        cell.ContentView.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor, 14),
            stack.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor, -14),
        ]);
        return cell;
    }

    private static UIView CreateGuideRow(GuideItem item, UIFont bodyFont)
    {
        var container = new UIView { TranslatesAutoresizingMaskIntoConstraints = false };
        var bullet = new UILabel
        {
            Text = item.IndentLevel == 0 ? "•" : "◦",
            Font = bodyFont,
            TextColor = item.IndentLevel == 0 ? UIColor.SecondaryLabel : UIColor.TertiaryLabel,
            TextAlignment = UITextAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var content = new UILabel
        {
            AttributedText = BuildGuideAttributedText(item.Template, bodyFont),
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        nfloat indent = item.IndentLevel * 18f;
        container.AddSubview(bullet);
        container.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(
        [
            bullet.LeadingAnchor.ConstraintEqualTo(container.LeadingAnchor, indent),
            bullet.TopAnchor.ConstraintEqualTo(container.TopAnchor, 1),
            bullet.WidthAnchor.ConstraintEqualTo(14),
            content.LeadingAnchor.ConstraintEqualTo(bullet.TrailingAnchor, 4),
            content.TrailingAnchor.ConstraintEqualTo(container.TrailingAnchor),
            content.TopAnchor.ConstraintEqualTo(container.TopAnchor),
            content.BottomAnchor.ConstraintEqualTo(container.BottomAnchor),
        ]);
        return container;
    }

    private static NSAttributedString BuildGuideAttributedText(string template, UIFont bodyFont)
    {
        var paragraph = new NSMutableParagraphStyle { LineSpacing = 5 };
        var baseAttributes = new UIStringAttributes
        {
            Font = bodyFont,
            ForegroundColor = UIColor.SecondaryLabel,
            ParagraphStyle = paragraph,
        };
        UIFont chipFont = UIFont.SystemFontOfSize(Math.Max(11f, (float)bodyFont.PointSize - 0.5f), UIFontWeight.Medium)!;

        var result = new NSMutableAttributedString();
        int cursor = 0;
        while (cursor < template.Length)
        {
            int open = template.IndexOf('`', cursor);
            if (open < 0)
            {
                result.Append(new NSAttributedString(template[cursor..], baseAttributes));
                break;
            }

            int close = template.IndexOf('`', open + 1);
            if (close < 0)
            {
                result.Append(new NSAttributedString(template[cursor..], baseAttributes));
                break;
            }

            if (open > cursor)
                result.Append(new NSAttributedString(template[cursor..open], baseAttributes));

            string chipText = template[(open + 1)..close];
            if (chipText.Length > 0)
            {
                NSTextAttachment attachment = CreateMenuChipAttachment(chipText, chipFont, bodyFont);
                var chipString = new NSMutableAttributedString(NSAttributedString.FromAttachment(attachment));
                chipString.AddAttribute(UIStringAttributeKey.ParagraphStyle, paragraph, new NSRange(0, chipString.Length));
                result.Append(chipString);
            }

            cursor = close + 1;
        }

        return result;
    }

    private static NSTextAttachment CreateMenuChipAttachment(string text, UIFont chipFont, UIFont bodyFont)
    {
        const float padX = 6f;
        const float padY = 2f;
        const float outerMarginX = 2.5f;
        const float cornerRadius = 5f;

        var darkTrait = UITraitCollection.FromUserInterfaceStyle(UIUserInterfaceStyle.Dark);
        UIColor textColor = UIColor.Label.GetResolvedColor(darkTrait);
        UIColor fillColor = UIColor.FromWhiteAlpha(1f, 0.12f);
        UIColor borderColor = UIColor.FromWhiteAlpha(1f, 0.18f);

        var textAttrs = new UIStringAttributes
        {
            Font = chipFont,
            ForegroundColor = textColor,
        };
        var nsText = new NSString(text);
        CGSize textSize = nsText.GetSizeUsingAttributes(textAttrs);

        nfloat pillWidth = (nfloat)Math.Ceiling(textSize.Width) + padX * 2f;
        nfloat pillHeight = (nfloat)Math.Ceiling(textSize.Height) + padY * 2f;
        var canvasSize = new CGSize(pillWidth + outerMarginX * 2f, pillHeight);

        var format = UIGraphicsImageRendererFormat.DefaultFormat;
        format.Opaque = false;
        var renderer = new UIGraphicsImageRenderer(canvasSize, format);
        UIImage image = renderer.CreateImage(_ =>
        {
            var pillRect = new CGRect(outerMarginX + 0.25f, 0.25f, pillWidth - 0.5f, pillHeight - 0.5f);
            using var path = UIBezierPath.FromRoundedRect(pillRect, cornerRadius);
            fillColor.SetFill();
            path.Fill();
            borderColor.SetStroke();
            path.LineWidth = 0.5f;
            path.Stroke();

            var textOrigin = new CGPoint(
                outerMarginX + (pillWidth - textSize.Width) / 2f,
                (pillHeight - textSize.Height) / 2f);
            nsText.DrawString(textOrigin, textAttrs);
        });

        nfloat baselineOffset = chipFont.Descender - padY + (bodyFont.CapHeight - chipFont.CapHeight) / 2f;
        return new NSTextAttachment
        {
            Image = image,
            Bounds = new CGRect(0, baselineOffset, canvasSize.Width, canvasSize.Height),
        };
    }

    internal static UITableViewCell CreateTextFieldCell(
        string placeholder,
        string initialText,
        UIKeyboardType keyboardType,
        UIReturnKeyType returnKeyType,
        bool secure,
        NSString? contentType,
        Action<string> onChanged,
        Action onReturn,
        out UITextField textField)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        var field = new UITextField
        {
            Placeholder = placeholder,
            Text = initialText,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            AutocorrectionType = UITextAutocorrectionType.No,
            AutocapitalizationType = UITextAutocapitalizationType.None,
            KeyboardType = keyboardType,
            ReturnKeyType = returnKeyType,
            SecureTextEntry = secure,
            ClearButtonMode = UITextFieldViewMode.WhileEditing,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        if (contentType != null) field.TextContentType = contentType;
        field.EditingChanged += (_, _) => onChanged(field.Text ?? string.Empty);
        field.ShouldReturn = _ =>
        {
            onReturn();
            return true;
        };

        cell.ContentView.AddSubview(field);
        NSLayoutConstraint.ActivateConstraints(
        [
            field.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            field.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            field.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor, 11),
            field.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor, -11),
            cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
        ]);
        textField = field;
        return cell;
    }

    internal static UITableViewCell CreatePrimaryButtonCell(
        string title,
        Action onTap,
        out UIButton button)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
            BackgroundColor = UIColor.Clear,
            BackgroundConfiguration = UIBackgroundConfiguration.ClearConfiguration,
        };
        cell.ContentView.BackgroundColor = UIColor.Clear;

        UIButtonConfiguration config = UIButtonConfiguration.FilledButtonConfiguration;
        config.Title = title;
        config.ButtonSize = UIButtonConfigurationSize.Large;
        config.CornerStyle = UIButtonConfigurationCornerStyle.Large;
        config.TitleAlignment = UIButtonConfigurationTitleAlignment.Center;

        var primary = UIButton.GetButton(config, null);
        primary.TranslatesAutoresizingMaskIntoConstraints = false;
        primary.TouchUpInside += (_, _) => onTap();

        cell.ContentView.AddSubview(primary);
        NSLayoutConstraint.ActivateConstraints(
        [
            primary.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LeadingAnchor),
            primary.TrailingAnchor.ConstraintEqualTo(cell.ContentView.TrailingAnchor),
            primary.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor),
            primary.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor),
            primary.HeightAnchor.ConstraintGreaterThanOrEqualTo(50),
        ]);
        button = primary;
        return cell;
    }

    internal static void UpdatePrimaryButton(UIButton button, string title, bool isLoading, bool isEnabled)
    {
        UIButtonConfiguration config = button.Configuration ?? UIButtonConfiguration.FilledButtonConfiguration;
        config.ButtonSize = UIButtonConfigurationSize.Large;
        config.CornerStyle = UIButtonConfigurationCornerStyle.Large;
        config.TitleAlignment = UIButtonConfigurationTitleAlignment.Center;
        config.ShowsActivityIndicator = isLoading;
        config.Title = isLoading ? string.Empty : title;
        button.Configuration = config;
        button.Enabled = isLoading || isEnabled;
        button.UserInteractionEnabled = !isLoading && isEnabled;
    }

    internal static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate.Trim();
        }

        return string.Empty;
    }
}

internal readonly record struct GuideItem(int IndentLevel, string Template);

internal sealed class SectionData(string? header)
{
    internal string? Header { get; } = header;
    internal List<RowData> Rows { get; } = [];
}

internal sealed class RowData
{
    internal string? Title { get; init; }
    internal string? Subtitle { get; init; }
    internal string? TrailingValue { get; init; }
    internal string? Symbol { get; init; }
    internal UIColor? SymbolTint { get; init; }
    internal string? BadgeSymbol { get; init; }
    internal UIColor? BadgeColor { get; init; }
    internal UIColor? TitleColor { get; init; }
    internal bool Enabled { get; init; } = true;
    internal bool Centered { get; init; }
    internal bool ShowDisclosure { get; init; }
    internal bool ShowSpinner { get; init; }
    internal string? AccessibilityValue { get; init; }
    internal Action? Tap { get; init; }
    internal Func<UISwipeActionsConfiguration?>? Swipe { get; init; }
}
