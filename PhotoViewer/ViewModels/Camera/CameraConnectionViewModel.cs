using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Remote;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Camera;

/// <summary>相机连接浮窗页面流转。</summary>
public enum CameraConnectPage
{
    Home,
    SonyMode,
    SonyGuide,
    Credentials,
    HostKeyVerify,
    PairingWait,
    ScopeSelect,
}

/// <summary>
/// 相机连接引导状态机：首页/历史相机 → Sony 引导 → 凭据/主机指纹/配对等待 → 卡槽与拍摄日期选择。
/// 通过窄端口持有连接管理器与打开目录回调，零引用主屏命名空间。
/// </summary>
public sealed class CameraConnectionViewModel : ViewModelBase, IDisposable
{
    /// <summary>Sony 相机 Wi-Fi Direct 热点默认网关地址。</summary>
    public const string SonyHotspotAddress = "192.168.122.1";

    private readonly ICameraConnectionManager _manager;
    private readonly Func<IFolderRef, Task> _openFolderAsync;
    private bool _disposed;
    private bool _connectInProgress;
    private bool _handedOffToMain;
    private SavedCameraProfile? _lastAttemptProfile;
    private CameraSshCredentials? _pendingAutoCredentials;

    private CameraConnectPage _page = CameraConnectPage.Home;
    private CameraConnectionState _connectionState;
    private CameraConnectionInfo? _connectionInfo;
    private IReadOnlyList<SavedCameraProfile> _savedProfiles = [];
    private IReadOnlyList<CameraDiscoveredDevice> _discoveredDevices = [];
    private CameraHostKeyChallenge? _pendingHostKeyChallenge;
    private string _hostAddress = string.Empty;
    private string _sshUsername = string.Empty;
    private string _sshPassword = string.Empty;
    private IReadOnlyList<CameraSlotInfo> _slots = [];
    private uint? _selectedSlotId;
    private IReadOnlyList<CameraDateBucket> _dateBuckets = [];
    private CameraDateBucket? _selectedDateBucket;
    private string? _errorMessage;
    private bool _isBusy;

    public CameraConnectionViewModel(
        ICameraConnectionManager manager,
        Func<IFolderRef, Task> openFolderAsync)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _openFolderAsync = openFolderAsync ?? throw new ArgumentNullException(nameof(openFolderAsync));
        _connectionState = manager.State;
        _connectionInfo = manager.CurrentConnection;
        _pendingHostKeyChallenge = manager.PendingHostKeyChallenge;
        // CAM-02：浮窗打开前主屏已存在活动相机会话时，直接关闭浮窗不得误断开主屏会话；
        // 仅当用户在本次浮窗内发起新试连且尚未向主屏交接时，关闭浮窗才断开试连。
        _handedOffToMain = manager.State is CameraConnectionState.Connected or CameraConnectionState.Reconnecting;
        _manager.StateChanged += OnManagerStateChanged;
    }

    public CameraConnectPage Page
    {
        get => _page;
        private set
        {
            if (_page == value) return;
            this.RaiseAndSetIfChanged(ref _page, value);
            this.RaisePropertyChanged(nameof(IsHomePage));
            this.RaisePropertyChanged(nameof(IsSonyModePage));
            this.RaisePropertyChanged(nameof(IsSonyGuidePage));
            this.RaisePropertyChanged(nameof(IsCredentialsPage));
            this.RaisePropertyChanged(nameof(IsHostKeyVerifyPage));
            this.RaisePropertyChanged(nameof(IsPairingWaitPage));
            this.RaisePropertyChanged(nameof(IsScopeSelectPage));
        }
    }

    public bool IsHomePage => Page == CameraConnectPage.Home;

    public bool IsSonyModePage => Page == CameraConnectPage.SonyMode;

    public bool IsSonyGuidePage => Page == CameraConnectPage.SonyGuide;

    public bool IsCredentialsPage => Page == CameraConnectPage.Credentials;

    public bool IsHostKeyVerifyPage => Page == CameraConnectPage.HostKeyVerify;

    public bool IsPairingWaitPage => Page == CameraConnectPage.PairingWait;

    public bool IsScopeSelectPage => Page == CameraConnectPage.ScopeSelect;

    public CameraConnectionState ConnectionState
    {
        get => _connectionState;
        private set
        {
            if (_connectionState == value) return;
            this.RaiseAndSetIfChanged(ref _connectionState, value);
            this.RaisePropertyChanged(nameof(IsConnected));
            this.RaisePropertyChanged(nameof(IsCredentialsSubmitting));
            this.RaisePropertyChanged(nameof(CanSubmitCredentials));
        }
    }

    public bool IsConnected => ConnectionState == CameraConnectionState.Connected;

    public CameraConnectionInfo? ConnectionInfo
    {
        get => _connectionInfo;
        private set => this.RaiseAndSetIfChanged(ref _connectionInfo, value);
    }

    public IReadOnlyList<SavedCameraProfile> SavedProfiles
    {
        get => _savedProfiles;
        private set => this.RaiseAndSetIfChanged(ref _savedProfiles, value);
    }

    public IReadOnlyList<CameraDiscoveredDevice> DiscoveredDevices
    {
        get => _discoveredDevices;
        private set => this.RaiseAndSetIfChanged(ref _discoveredDevices, value);
    }

    public CameraHostKeyChallenge? PendingHostKeyChallenge
    {
        get => _pendingHostKeyChallenge;
        private set
        {
            this.RaiseAndSetIfChanged(ref _pendingHostKeyChallenge, value);
            this.RaisePropertyChanged(nameof(IsHostKeyChanged));
        }
    }

    public bool IsHostKeyChanged => PendingHostKeyChallenge?.IsChanged == true;

    public string HostAddress
    {
        get => _hostAddress;
        set
        {
            this.RaiseAndSetIfChanged(ref _hostAddress, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(CanConnect));
        }
    }

    public string SshUsername
    {
        get => _sshUsername;
        set
        {
            this.RaiseAndSetIfChanged(ref _sshUsername, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(CanSubmitCredentials));
        }
    }

    public string SshPassword
    {
        get => _sshPassword;
        set
        {
            this.RaiseAndSetIfChanged(ref _sshPassword, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(CanSubmitCredentials));
        }
    }

    public IReadOnlyList<CameraSlotInfo> Slots
    {
        get => _slots;
        private set
        {
            this.RaiseAndSetIfChanged(ref _slots, value);
            this.RaisePropertyChanged(nameof(SelectedSlot));
            this.RaisePropertyChanged(nameof(HasMultipleSlots));
        }
    }

    public bool HasMultipleSlots => Slots.Count > 1;

    public uint? SelectedSlotId
    {
        get => _selectedSlotId;
        private set
        {
            if (_selectedSlotId == value) return;
            this.RaiseAndSetIfChanged(ref _selectedSlotId, value);
            this.RaisePropertyChanged(nameof(SelectedSlot));
        }
    }

    public CameraSlotInfo? SelectedSlot
        => SelectedSlotId is { } id ? Slots.FirstOrDefault(slot => slot.SlotId == id) : null;

    public IReadOnlyList<CameraDateBucket> DateBuckets
    {
        get => _dateBuckets;
        private set
        {
            this.RaiseAndSetIfChanged(ref _dateBuckets, value);
            this.RaisePropertyChanged(nameof(IsAllPhotosSelected));
        }
    }

    public CameraDateBucket? SelectedDateBucket
    {
        get => _selectedDateBucket;
        private set
        {
            if (_selectedDateBucket == value) return;
            this.RaiseAndSetIfChanged(ref _selectedDateBucket, value);
            this.RaisePropertyChanged(nameof(IsAllPhotosSelected));
        }
    }

    public bool IsAllPhotosSelected => SelectedDateBucket is null;

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            this.RaiseAndSetIfChanged(ref _isBusy, value);
            this.RaisePropertyChanged(nameof(CanConnect));
            this.RaisePropertyChanged(nameof(IsCredentialsSubmitting));
            this.RaisePropertyChanged(nameof(CanSubmitCredentials));
        }
    }

    public bool CanConnect => !IsBusy && !string.IsNullOrWhiteSpace(HostAddress);

    public bool IsCredentialsSubmitting
        => IsBusy && ConnectionState != CameraConnectionState.AwaitingCredentials;

    public bool CanSubmitCredentials
        => !string.IsNullOrWhiteSpace(SshUsername) && !IsCredentialsSubmitting;

    public bool IsHandedOffToMain => _handedOffToMain;

    /// <summary>读取历史相机档案并同步当前管理器状态。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SavedCameraProfile>? profiles = null;
        string? error = null;
        try
        {
            profiles = await _manager.GetSavedProfilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = DescribeException(exception);
        }

        await RunOnUiAsync(() =>
        {
            if (_disposed) return;
            if (profiles is not null) SavedProfiles = profiles;
            if (error is not null) ErrorMessage = error;
            ApplyManagerState(_manager.State, _manager.CurrentConnection, _manager.PendingHostKeyChallenge);
        }).ConfigureAwait(false);
    }

    /// <summary>进入 Sony 连接方式选择页。</summary>
    public void OpenSonyMode()
    {
        ErrorMessage = null;
        Page = CameraConnectPage.SonyMode;
    }

    /// <summary>进入 Sony 本地局域网连接引导页。</summary>
    public void OpenSonyGuide()
    {
        ErrorMessage = null;
        Page = CameraConnectPage.SonyGuide;
    }

    /// <summary>返回首页。</summary>
    public void BackToHome()
    {
        ErrorMessage = null;
        _pendingAutoCredentials = null;
        SshPassword = string.Empty;
        Page = CameraConnectPage.Home;
    }

    /// <summary>清除当前待展示错误消息（原生错误弹窗确认后调用）。</summary>
    public void ClearError() => ErrorMessage = null;

    /// <summary>使用指定主机地址发起连接（本地局域网 IP 或相机热点地址）。</summary>
    public async Task ConnectHostAsync(string? host = null, CancellationToken cancellationToken = default)
    {
        string normalizedHost = (host ?? HostAddress).Trim();
        if (string.IsNullOrWhiteSpace(normalizedHost))
        {
            await RunOnUiAsync(() =>
            {
                if (host is not null) HostAddress = host;
                ErrorMessage = Strings.Camera.ConnectFailed;
            }).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<SavedCameraProfile> savedSnapshot = [];
        await RunOnUiAsync(() =>
        {
            HostAddress = normalizedHost;
            ErrorMessage = null;
            _connectInProgress = true;
            _handedOffToMain = false;
            IsBusy = true;
            savedSnapshot = SavedProfiles;
        }).ConfigureAwait(false);

        try
        {
            CameraDiscoveredDevice? discovered = null;
            try
            {
                discovered = await _manager.ProbeUnicastAsync(normalizedHost, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 单播描述探测失败仍可尝试 PTP-IP 直连；路由策略由连接管理器决定。
            }

            SavedCameraProfile? existing = null;
            if (discovered is not null && IsNonZero(discovered.SerialNumber))
            {
                existing = savedSnapshot.FirstOrDefault(profile =>
                    IsNonZero(profile.SerialNumber)
                    && string.Equals(profile.SerialNumber.Trim(), discovered.SerialNumber.Trim(), StringComparison.Ordinal));
            }

            SavedCameraProfile profile;
            if (existing is not null)
            {
                profile = existing with
                {
                    LastHost = normalizedHost,
                    RequiresSsh = existing.RequiresSsh || discovered!.RequiresSsh,
                    DisplayName = string.IsNullOrWhiteSpace(existing.DisplayName) ? discovered!.DisplayName : existing.DisplayName,
                };
            }
            else
            {
                string profileId = discovered is not null && IsNonZero(discovered.SerialNumber)
                    ? "sony-" + discovered.SerialNumber.Trim()
                    : Guid.NewGuid().ToString("N");
                profile = new SavedCameraProfile(
                    profileId,
                    CameraBrand.Sony,
                    discovered?.DisplayName ?? normalizedHost,
                    discovered?.ModelName ?? string.Empty,
                    discovered?.SerialNumber ?? string.Empty,
                    normalizedHost,
                    discovered?.RequiresSsh ?? false);
            }

            await ConnectProfileCoreAsync(profile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _connectInProgress = false;
                IsBusy = false;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>连接历史相机档案。</summary>
    public async Task ConnectSavedProfileAsync(
        SavedCameraProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (_manager.State == CameraConnectionState.Connected
            && string.Equals(_manager.CurrentConnection?.ProfileId, profile.ProfileId, StringComparison.Ordinal))
        {
            await RunOnUiAsync(() => ConnectionInfo = _manager.CurrentConnection).ConfigureAwait(false);
            await LoadSlotsAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await ConnectProfileAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    private async Task ConnectProfileAsync(SavedCameraProfile profile, CancellationToken cancellationToken)
    {
        await RunOnUiAsync(() =>
        {
            ErrorMessage = null;
            _connectInProgress = true;
            _handedOffToMain = false;
            IsBusy = true;
        }).ConfigureAwait(false);
        try
        {
            await ConnectProfileCoreAsync(profile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _connectInProgress = false;
                IsBusy = false;
            }).ConfigureAwait(false);
        }
    }

    private async Task ConnectProfileCoreAsync(SavedCameraProfile profile, CancellationToken cancellationToken)
    {
        _lastAttemptProfile = profile;
        await RunOnUiAsync(() =>
        {
            Slots = [];
            SelectedSlotId = null;
            DateBuckets = [];
        }).ConfigureAwait(false);
        try
        {
            await _manager.ConnectAsync(profile, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<SavedCameraProfile> saved = await _manager
                .GetSavedProfilesAsync(cancellationToken)
                .ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                ConnectionInfo = _manager.CurrentConnection;
                _pendingAutoCredentials = null;
                SshPassword = string.Empty;
                SavedProfiles = saved;
            }).ConfigureAwait(false);
            await LoadSlotsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _pendingAutoCredentials = null;
            throw;
        }
        catch (Exception exception)
        {
            _pendingAutoCredentials = null;
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    /// <summary>执行可选的 SSDP 发现并列出附近相机。</summary>
    public async Task DiscoverAsync(CancellationToken cancellationToken = default)
    {
        await RunOnUiAsync(() =>
        {
            ErrorMessage = null;
            IsBusy = true;
        }).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraDiscoveredDevice> devices = await _manager
                .DiscoverAsync(TimeSpan.FromSeconds(3), cancellationToken)
                .ConfigureAwait(false);
            await RunOnUiAsync(() => DiscoveredDevices = devices).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    /// <summary>提交等待中的 SSH 凭据；若上一次认证已失败结束，则用当前输入重新发起连接。</summary>
    public async Task SubmitSshCredentialsAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(SshUsername))
        {
            await RunOnUiAsync(() => ErrorMessage = Strings.Camera.Credentials).ConfigureAwait(false);
            return;
        }

        await RunOnUiAsync(() => ErrorMessage = null).ConfigureAwait(false);
        var credentials = new CameraSshCredentials(SshUsername.Trim(), SshPassword);
        if (_manager.State == CameraConnectionState.AwaitingCredentials)
        {
            try
            {
                await _manager
                    .SubmitSshCredentialsAsync(credentials, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                string message = DescribeException(exception);
                await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
            }

            return;
        }

        if (_lastAttemptProfile is { } profile)
        {
            _pendingAutoCredentials = credentials;
            await ConnectProfileAsync(profile, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(HostAddress))
        {
            _pendingAutoCredentials = credentials;
            await ConnectHostAsync(HostAddress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>响应主机密钥质询；拒绝将中止连接。</summary>
    public async Task ResolveHostKeyAsync(bool trust, CancellationToken cancellationToken = default)
    {
        await RunOnUiAsync(() => ErrorMessage = null).ConfigureAwait(false);
        try
        {
            await _manager.ResolveHostKeyChallengeAsync(trust, cancellationToken).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                PendingHostKeyChallenge = null;
                if (!trust) Page = CameraConnectPage.Home;
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    /// <summary>断开当前相机会话并回到相机首页。</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await RunOnUiAsync(() =>
        {
            ErrorMessage = null;
            _connectInProgress = false;
            _handedOffToMain = false;
            _pendingAutoCredentials = null;
            SshPassword = string.Empty;
            this.RaisePropertyChanged(nameof(IsHandedOffToMain));
        }).ConfigureAwait(false);
        try
        {
            await _manager.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                ApplyManagerState(_manager.State, _manager.CurrentConnection, _manager.PendingHostKeyChallenge);
                Page = CameraConnectPage.Home;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    /// <summary>删除历史相机档案，并同步清理其 Keychain 凭据与权威主机指纹。</summary>
    public async Task DeleteSavedProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await RunOnUiAsync(() => ErrorMessage = null).ConfigureAwait(false);
        try
        {
            await _manager.DeleteProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<SavedCameraProfile> saved = await _manager
                .GetSavedProfilesAsync(cancellationToken)
                .ConfigureAwait(false);
            await RunOnUiAsync(() => SavedProfiles = saved).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    /// <summary>读取卡槽并进入卡槽与拍摄日期选择页。</summary>
    public async Task LoadSlotsAsync(CancellationToken cancellationToken = default)
    {
        await RunOnUiAsync(() => ErrorMessage = null).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraSlotInfo> slots = await _manager.GetSlotsAsync(cancellationToken).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                Slots = slots;
                CameraSlotInfo? selected = null;
                if (SelectedSlotId is { } previous)
                    selected = slots.FirstOrDefault(slot => slot.SlotId == previous);
                selected ??= slots.FirstOrDefault(slot => !slot.IsEmpty) ?? slots.FirstOrDefault();
                SelectedSlotId = selected?.SlotId;
                ApplySelectedSlot(selected);
                Page = CameraConnectPage.ScopeSelect;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    /// <summary>切换当前卡槽并刷新倒序日期列表。</summary>
    public void SelectSlot(uint slotId)
    {
        CameraSlotInfo? slot = Slots.FirstOrDefault(candidate => candidate.SlotId == slotId);
        if (slot is null) return;
        SelectedSlotId = slotId;
        ApplySelectedSlot(slot);
    }

    /// <summary>打开当前卡槽下“全部照片”或指定单日范围，并交接给主屏。</summary>
    public async Task OpenScopeAsync(
        CameraDateBucket? dateBucket,
        CancellationToken cancellationToken = default)
    {
        if (SelectedSlotId is not { } slotId)
        {
            await RunOnUiAsync(() => ErrorMessage = Strings.Camera.EmptySlot).ConfigureAwait(false);
            return;
        }

        await RunOnUiAsync(() =>
        {
            ErrorMessage = null;
            IsBusy = true;
        }).ConfigureAwait(false);
        try
        {
            IFolderRef folder = await _manager
                .OpenFolderAsync(slotId, dateBucket, cancellationToken)
                .ConfigureAwait(false);
            await _openFolderAsync(folder).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                SelectedDateBucket = dateBucket;
                _handedOffToMain = true;
                this.RaisePropertyChanged(nameof(IsHandedOffToMain));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() =>
            {
                ErrorMessage = message;
                _handedOffToMain = false;
                this.RaisePropertyChanged(nameof(IsHandedOffToMain));
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 浮窗下拉关闭收口：尚未交接给主屏的试连连接自动断开，已在主屏浏览中的活动会话保留。
    /// </summary>
    public async Task OnSheetDismissedAsync(CancellationToken cancellationToken = default)
    {
        _connectInProgress = false;
        if (_handedOffToMain) return;
        try
        {
            await _manager.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_disposed) return Task.CompletedTask;
        if (UiDispatcher.CurrentOrNull is IUiDispatcher dispatcher && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(() => { if (!_disposed) action(); });
        action();
        return Task.CompletedTask;
    }

    private async Task SubmitAutoCredentialsAsync(CameraSshCredentials credentials)
    {
        try
        {
            await _manager.SubmitSshCredentialsAsync(credentials, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    private async Task LoadSlotsInBackgroundAsync()
    {
        try
        {
            await LoadSlotsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            string message = DescribeException(exception);
            await RunOnUiAsync(() => ErrorMessage = message).ConfigureAwait(false);
        }
    }

    private void OnManagerStateChanged(object? sender, CameraConnectionStateChangedEventArgs args)
    {
        if (_disposed) return;
        if (UiDispatcher.CurrentOrNull is IUiDispatcher dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() =>
            {
                if (_disposed) return;
                ApplyManagerState(args.Current, _manager.CurrentConnection, _manager.PendingHostKeyChallenge);
            });
            return;
        }

        ApplyManagerState(args.Current, _manager.CurrentConnection, _manager.PendingHostKeyChallenge);
    }

    private void ApplyManagerState(
        CameraConnectionState state,
        CameraConnectionInfo? connection,
        CameraHostKeyChallenge? challenge)
    {
        ConnectionState = state;
        ConnectionInfo = connection;
        switch (state)
        {
            case CameraConnectionState.AwaitingCredentials:
                PendingHostKeyChallenge = null;
                if (_pendingAutoCredentials is { } autoCredentials)
                {
                    _pendingAutoCredentials = null;
                    _ = SubmitAutoCredentialsAsync(autoCredentials);
                    break;
                }

                Page = CameraConnectPage.Credentials;
                break;

            case CameraConnectionState.AwaitingHostKeyTrust:
                PendingHostKeyChallenge = challenge;
                Page = CameraConnectPage.HostKeyVerify;
                break;

            case CameraConnectionState.AwaitingPairingApproval:
                PendingHostKeyChallenge = null;
                Page = CameraConnectPage.PairingWait;
                break;

            case CameraConnectionState.Connected:
                PendingHostKeyChallenge = null;
                if (_connectInProgress || Page is CameraConnectPage.SonyGuide
                    or CameraConnectPage.Credentials
                    or CameraConnectPage.HostKeyVerify
                    or CameraConnectPage.PairingWait)
                {
                    Page = CameraConnectPage.ScopeSelect;
                    if (!_connectInProgress)
                        _ = LoadSlotsInBackgroundAsync();
                }

                break;

            case CameraConnectionState.Reconnecting:
                break;

            case CameraConnectionState.Faulted:
            case CameraConnectionState.Disconnected:
                PendingHostKeyChallenge = null;
                _connectInProgress = false;
                break;
        }
    }

    private void ApplySelectedSlot(CameraSlotInfo? slot)
    {
        if (slot is null)
        {
            DateBuckets = [];
            SelectedDateBucket = null;
            return;
        }

        DateBuckets = slot.DateBuckets
            .OrderByDescending(bucket => bucket.LocalTimeMs)
            .ToArray();
        SelectedDateBucket = null;
    }

    private static string DescribeException(Exception exception)
        => string.IsNullOrWhiteSpace(exception.Message) ? Strings.Camera.ConnectFailed : exception.Message;

    private static bool IsNonZero(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (char character in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character) && character != '0') return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingAutoCredentials = null;
        _sshPassword = string.Empty;
        _manager.StateChanged -= OnManagerStateChanged;
    }
}
