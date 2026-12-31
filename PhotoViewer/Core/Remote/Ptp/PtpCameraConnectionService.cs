using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PtpRemote;
using PtpRemote.Ptp;
using PtpRemote.Sdi;
using PtpRemote.Sdi.Contents;
using PtpRemote.Sdi.Discovery;
using PtpRemote.Sdi.Events;
using PtpRemote.Sdi.Session;
using PtpRemote.Transport;
using PtpRemote.Transport.Ssh;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>
/// Sony PTP 无线相机连接管理器：路由与 SSH 防降级、凭据/主机指纹质询、卡槽与日期缓存、
/// 会话代际与终态断线通知，以及应用前后台的受控暂停/恢复。
/// </summary>
public sealed class PtpCameraConnectionService : ICameraConnectionManager, IDisposable, IPtpSessionProvider
{
    private static readonly ILogger Log = AppLog.For<PtpCameraConnectionService>();
    private static readonly uint[] ProbedSlots = [1, 2];

    private readonly IPlatformNetworkContext? _networkContext;
    private readonly ICameraCredentialStore? _credentialStore;
    private readonly ISshTunnelProvider? _sshTunnelProvider;
    private readonly SavedCameraStore _savedCameraStore;
    private readonly Func<SdiConnectionRequest, SdiCameraClient>? _clientFactory;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _activityGate = new(1, 1);
    private readonly Dictionary<uint, IReadOnlyList<CameraDateBucket>> _slotDateCache = [];
    private readonly Dictionary<uint, (long Generation, string MediaKey)> _slotMediaKeys = [];
    private readonly Dictionary<(long Generation, uint SlotId), ulong?> _slotRegenerateTimeCache = [];

    private CameraConnectionState _state = CameraConnectionState.Disconnected;
    private CameraConnectionInfo? _currentConnection;
    private CameraHostKeyChallenge? _pendingHostKeyChallenge;
    private SdiCameraClient? _activeClient;
    private SdiCameraClient? _connectingClient;
    private SavedCameraProfile? _activeProfile;
    private PendingWaiter<CameraSshCredentials>? _pendingCredentials;
    private PendingWaiter<bool>? _pendingHostKey;
    private TaskCompletionSource<bool>? _reconnectWaiter;
    private (string Host, DidDocument Did, long TimestampUtcTicks)? _cachedProbeDid;
    private CameraSshCredentials? _pendingSubmittedCredentials;
    private bool _usedSavedCredentials;
    private bool _ignoreSavedCredentialsForCurrentAttempt;
    private CancellationTokenSource? _connectCts;
    private long _connectOperation;
    private long _sessionGeneration;
    private bool _pausedForBackground;
    private bool _disposed;
    private event Action? SessionTerminatedHandlers;

    /// <summary>默认 SSH 建连超时：预留用户在相机屏幕上核对 SHA-256 主机密钥指纹的交互时间。</summary>
    private static readonly TimeSpan DefaultSshConnectTimeout = TimeSpan.FromSeconds(60);

    /// <summary>底层 TCP 建连超时：与 60s 主机指纹核对窗口解耦，不可达主机快速失败。</summary>
    private static readonly TimeSpan DefaultSshTcpConnectTimeout = TimeSpan.FromSeconds(8);

    /// <summary>瞬时重连期间 I/O 调用等待会话恢复的最长窗口。</summary>
    private static readonly TimeSpan ReconnectWaitTimeout = TimeSpan.FromSeconds(12);

    /// <summary>单播探测到的 DID 缓存有效期，避免 ProbeUnicastAsync 后紧接 ConnectAsync 重复发一遍 HTTP 探测。</summary>
    private static readonly TimeSpan ProbeDidCacheTtl = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 看片会话专用的客户端配置：关闭建连全量 730+ 遥控属性拉取与每 5 秒定时差量轮询，
    /// 避免高优先级 Sync 轮询在单条 PTP 通道上与缩略图/原图传输争抢带宽。
    /// </summary>
    private static readonly SdiCameraClientOptions BrowseClientOptions = new()
    {
        SynchronizePropertiesOnConnect = false,
        EnablePeriodicStateSync = false,
    };

    /// <summary>
    /// 创建相机连接服务。
    /// </summary>
    /// <param name="networkContext">平台网络上下文；未注入时使用桌面默认网络。</param>
    /// <param name="credentialStore">SSH 凭据与主机指纹的唯一权威存储。</param>
    /// <param name="sshTunnelProvider">SSH 隧道实现。</param>
    /// <param name="savedCameraStore">历史相机档案存储；未注入时使用应用数据根。</param>
    /// <param name="clientFactory">可选相机客户端工厂，供离线回放与模拟相机测试注入传输。</param>
    public PtpCameraConnectionService(
        IPlatformNetworkContext? networkContext = null,
        ICameraCredentialStore? credentialStore = null,
        ISshTunnelProvider? sshTunnelProvider = null,
        SavedCameraStore? savedCameraStore = null,
        Func<SdiConnectionRequest, SdiCameraClient>? clientFactory = null)
    {
        _networkContext = networkContext;
        _credentialStore = credentialStore;
        _sshTunnelProvider = sshTunnelProvider ?? new SshNetTunnelProvider(
            new SshTunnelOptions
            {
                ConnectTimeout = DefaultSshConnectTimeout,
                TcpConnectTimeout = DefaultSshTcpConnectTimeout,
            },
            networkContext);
        _savedCameraStore = savedCameraStore ?? new SavedCameraStore();
        _clientFactory = clientFactory;
        ApplicationActivityGate.Changed += OnApplicationActivityChanged;
    }

    public CameraConnectionState State
    {
        get { lock (_gate) return _state; }
    }

    public CameraConnectionInfo? CurrentConnection
    {
        get { lock (_gate) return _currentConnection; }
    }

    public CameraHostKeyChallenge? PendingHostKeyChallenge
    {
        get { lock (_gate) return _pendingHostKeyChallenge; }
    }

    public event EventHandler<CameraConnectionStateChangedEventArgs>? StateChanged;

    bool IPtpContentAccessProvider.IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _state is CameraConnectionState.Connected or CameraConnectionState.Reconnecting;
            }
        }
    }

    string IPtpSessionProvider.DeviceKey
    {
        get
        {
            lock (_gate)
            {
                return _activeProfile is { } profile
                    ? PtpCameraIdentity.DeviceKey(profile.SerialNumber, profile.ProfileId)
                    : string.Empty;
            }
        }
    }

    string IPtpSessionProvider.ProfileId
    {
        get
        {
            lock (_gate) return _activeProfile?.ProfileId ?? string.Empty;
        }
    }

    event Action? IPtpContentAccessProvider.SessionTerminated
    {
        add { lock (_gate) SessionTerminatedHandlers += value; }
        remove { lock (_gate) SessionTerminatedHandlers -= value; }
    }

    // ------------------------------------------------------------ 历史档案与发现

    public Task<IReadOnlyList<SavedCameraProfile>> GetSavedProfilesAsync(CancellationToken cancellationToken = default)
        => _savedCameraStore.LoadAsync(cancellationToken);

    public Task SaveProfileAsync(SavedCameraProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _savedCameraStore.UpsertAsync(profile, cancellationToken);
    }

    public async Task DeleteProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await _savedCameraStore.DeleteAsync(profileId, cancellationToken).ConfigureAwait(false);
        if (_credentialStore is null) return;
        try
        {
            await _credentialStore.DeleteSshCredentialsAsync(profileId, cancellationToken).ConfigureAwait(false);
            await _credentialStore.DeleteHostKeySha256Async(profileId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Camera] 清理相机凭据失败：{ProfileId}", profileId);
        }
    }

    public async Task<CameraDiscoveredDevice?> ProbeUnicastAsync(
        string host,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        string normalizedHost = host.Trim();
        using var discoverer = new SsdpCameraDiscoverer(_networkContext);
        CameraDiscoveryResult? result = await discoverer
            .TryProbeUnicastAsync(normalizedHost, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result is null) return null;
        lock (_gate)
        {
            _cachedProbeDid = (normalizedHost, result.Did, DateTimeOffset.UtcNow.UtcTicks);
        }

        return ToDiscoveredDevice(normalizedHost, result);
    }

    public async Task<IReadOnlyList<CameraDiscoveredDevice>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var discoverer = new SsdpCameraDiscoverer(_networkContext);
        IReadOnlyList<CameraDiscoveryResult> results = await discoverer
            .DiscoverAsync(timeout, cancellationToken)
            .ConfigureAwait(false);
        if (results.Count == 0) return [];
        var devices = new List<CameraDiscoveredDevice>(results.Count);
        foreach (CameraDiscoveryResult result in results)
            devices.Add(ToDiscoveredDevice(result.Address.ToString(), result));
        return devices;
    }

    private static CameraDiscoveredDevice ToDiscoveredDevice(string host, CameraDiscoveryResult result)
    {
        DidDocument did = result.Did;
        string displayName = !string.IsNullOrWhiteSpace(result.DeviceDescription?.FriendlyName)
            ? result.DeviceDescription!.FriendlyName
            : did.ModelName;
        return new CameraDiscoveredDevice(
            CameraBrand.Sony,
            host,
            displayName,
            did.ModelName,
            did.SerialVersion,
            did.SshSupport,
            did.PairingNecessity)
        {
            DescriptionUri = result.DescriptionUri,
            FirmwareVersion = did.FirmwareVersion,
        };
    }

    // ------------------------------------------------------------ 连接状态机

    public Task<CameraConnectionInfo> ConnectAsync(
        SavedCameraProfile profile,
        CancellationToken cancellationToken = default)
        => ConnectCoreAsync(profile, allowInteractive: true, cancellationToken);

    private async Task<CameraConnectionInfo> ConnectCoreAsync(
        SavedCameraProfile profile,
        bool allowInteractive,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        await CloseActiveSessionForReplacementAsync().ConfigureAwait(false);

        CancellationTokenSource connectCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long operationId;
        lock (_gate)
        {
            if (_disposed)
            {
                connectCts.Dispose();
                throw new ObjectDisposedException(nameof(PtpCameraConnectionService));
            }

            _connectOperation++;
            operationId = _connectOperation;
            CancellationTokenSource? previousCts = _connectCts;
            if (previousCts is not null)
            {
                try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            _pendingCredentials?.Completion.TrySetCanceled();
            _pendingHostKey?.Completion.TrySetCanceled();
            _connectCts = connectCts;
            _activeProfile = profile;
            _currentConnection = null;
            _pendingHostKeyChallenge = null;
            _pendingCredentials = null;
            _pendingHostKey = null;
            _pendingSubmittedCredentials = null;
            _usedSavedCredentials = false;
            _ignoreSavedCredentialsForCurrentAttempt = false;
            _pausedForBackground = false;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
            CompleteReconnectWaiterLocked(succeeded: false);
        }

        SetState(CameraConnectionState.Connecting);
        SdiCameraClient? client = null;
        try
        {
            string host = string.IsNullOrWhiteSpace(profile.LastHost)
                ? SsdpCameraDiscoverer.DefaultCameraApHost
                : profile.LastHost.Trim();
            string? trustedFingerprint = null;
            if (_credentialStore is not null)
            {
                trustedFingerprint = await _credentialStore
                    .GetHostKeySha256Async(profile.ProfileId, connectCts.Token)
                    .ConfigureAwait(false);
            }

            bool requireSsh = profile.RequiresSsh || !string.IsNullOrWhiteSpace(trustedFingerprint);
            Guid initiatorGuid = await _savedCameraStore
                .GetOrCreateInitiatorGuidAsync(connectCts.Token)
                .ConfigureAwait(false);
            DidDocument? knownDid = TryConsumeCachedProbeDid(host);
            var request = new SdiConnectionRequest
            {
                Host = host,
                SshMode = requireSsh ? SdiSshMode.Require : SdiSshMode.Auto,
                KnownDid = knownDid,
                InitiatorGuid = initiatorGuid,
                FriendlyName = "Pikro",
                RequestSshCredentialsAsync = (_, token) =>
                    RequestSshCredentialsCoreAsync(profile, operationId, allowInteractive, token),
                VerifySshHostKeyAsync = (hostKey, token) =>
                    VerifyHostKeyCoreAsync(profile, operationId, allowInteractive, hostKey, token),
                OnStageChanged = stage => OnStageChanged(operationId, stage),
            };

            bool retriedStaleCredentials = false;
            while (true)
            {
                client = _clientFactory is not null
                    ? _clientFactory(request)
                    : new SdiCameraConnector(_networkContext, _sshTunnelProvider)
                        .CreateClient(request, BrowseClientOptions);

                AttachClient(client);
                lock (_gate)
                {
                    if (_disposed || operationId != _connectOperation)
                        throw new OperationCanceledException(connectCts.Token);
                    _connectingClient = client;
                }

                try
                {
                    await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                    break;
                }
                catch (Exception authException) when (allowInteractive
                    && !retriedStaleCredentials
                    && ConsumeUsedSavedCredentials(operationId)
                    && IsSshAuthenticationFailure(authException))
                {
                    retriedStaleCredentials = true;
                    DetachClient(client);
                    await DisposeClientQuietlyAsync(client).ConfigureAwait(false);
                    client = null;
                    lock (_gate)
                    {
                        if (_disposed || operationId != _connectOperation)
                            throw new OperationCanceledException(connectCts.Token);
                        _connectingClient = null;
                        _pendingSubmittedCredentials = null;
                        _ignoreSavedCredentialsForCurrentAttempt = true;
                    }

                    if (_credentialStore is not null)
                    {
                        try
                        {
                            await _credentialStore
                                .DeleteSshCredentialsAsync(profile.ProfileId, connectCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception deleteException)
                        {
                            Log.LogWarning(deleteException, "[Camera] 清理失效 SSH 凭据失败：{ProfileId}", profile.ProfileId);
                        }
                    }
                }
            }

            connectCts.Token.ThrowIfCancellationRequested();

            CameraConnectionInfo info = BuildConnectionInfo(profile, host, requireSsh, client);
            SavedCameraProfile updatedProfile = BuildUpdatedProfile(profile, info);
            CameraSshCredentials? submittedCredentials;
            lock (_gate)
            {
                if (_disposed || operationId != _connectOperation)
                    throw new OperationCanceledException(connectCts.Token);
                submittedCredentials = _pendingSubmittedCredentials;
                _pendingSubmittedCredentials = null;
                _usedSavedCredentials = false;
                _ignoreSavedCredentialsForCurrentAttempt = false;
                _connectingClient = null;
                _activeClient = client;
                _activeProfile = updatedProfile;
                _sessionGeneration++;
                _slotDateCache.Clear();
                _slotMediaKeys.Clear();
                _slotRegenerateTimeCache.Clear();
                _pendingHostKeyChallenge = null;
                _pendingHostKey = null;
                _pendingCredentials = null;
                _currentConnection = info;
                _pausedForBackground = false;
                CompleteReconnectWaiterLocked(succeeded: true);
            }

            if (submittedCredentials is not null && _credentialStore is not null)
            {
                try
                {
                    await _credentialStore
                        .SaveSshCredentialsAsync(updatedProfile.ProfileId, submittedCredentials, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Log.LogWarning(exception, "[Camera] 保存 SSH 凭据失败：{ProfileId}", updatedProfile.ProfileId);
                }
            }

            SetState(CameraConnectionState.Connected);
            try
            {
                await _savedCameraStore.UpsertAsync(updatedProfile, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "[Camera] 保存相机档案失败：{ProfileId}", updatedProfile.ProfileId);
            }

            return info;
        }
        catch (Exception exception)
        {
            if (client is not null)
            {
                DetachClient(client);
                await DisposeClientQuietlyAsync(client).ConfigureAwait(false);
            }

            bool isCurrent;
            lock (_gate)
            {
                isCurrent = operationId == _connectOperation;
                if (isCurrent)
                {
                    _connectingClient = null;
                    _activeClient = null;
                    _currentConnection = null;
                    _pendingHostKeyChallenge = null;
                    _pendingCredentials = null;
                    _pendingHostKey = null;
                    _pendingSubmittedCredentials = null;
                    _usedSavedCredentials = false;
                    _ignoreSavedCredentialsForCurrentAttempt = false;
                }
            }

            if (isCurrent && !_disposed)
            {
                bool canceled = exception is OperationCanceledException
                    && (cancellationToken.IsCancellationRequested || connectCts.IsCancellationRequested);
                SetState(canceled ? CameraConnectionState.Disconnected : CameraConnectionState.Faulted,
                    canceled ? null : exception);
            }

            if (exception is OperationCanceledException) throw;
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connectCts, connectCts))
                    _connectCts = null;
            }

            connectCts.Dispose();
        }
    }

    public Task SubmitSshCredentialsAsync(
        CameraSshCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        cancellationToken.ThrowIfCancellationRequested();
        PendingWaiter<CameraSshCredentials>? waiter;
        long operationId;
        lock (_gate)
        {
            if (_disposed || _state != CameraConnectionState.AwaitingCredentials || _pendingCredentials is null)
                return Task.CompletedTask;
            waiter = _pendingCredentials;
            operationId = _connectOperation;
            _pendingCredentials = null;
            _pendingSubmittedCredentials = credentials;
        }

        SetStateIfCurrent(operationId, CameraConnectionState.Connecting);
        waiter.Completion.TrySetResult(credentials);
        return Task.CompletedTask;
    }

    public async Task ResolveHostKeyChallengeAsync(
        bool trust,
        CancellationToken cancellationToken = default)
    {
        PendingWaiter<bool>? waiter;
        CameraHostKeyChallenge? challenge;
        long operationId;
        lock (_gate)
        {
            waiter = _pendingHostKey;
            challenge = _pendingHostKeyChallenge;
            operationId = _connectOperation;
        }

        if (waiter is null || challenge is null) return;
        if (!trust)
        {
            waiter.Completion.TrySetResult(false);
            return;
        }

        try
        {
            if (_credentialStore is not null)
            {
                await _credentialStore
                    .SaveHostKeySha256Async(challenge.ProfileId, challenge.Sha256Fingerprint, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            waiter.Completion.TrySetException(exception);
            throw;
        }

        lock (_gate)
        {
            if (operationId != _connectOperation || !ReferenceEquals(_pendingHostKey, waiter)) return;
            _pendingHostKey = null;
            _pendingHostKeyChallenge = null;
        }

        SetStateIfCurrent(operationId, CameraConnectionState.Connecting);
        waiter.Completion.TrySetResult(true);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        SdiCameraClient? active;
        bool hadActiveSession;
        long operationId;
        lock (_gate)
        {
            _connectOperation++;
            operationId = _connectOperation;
            CancellationTokenSource? cts = _connectCts;
            _connectCts = null;
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
            _pendingCredentials?.Completion.TrySetCanceled();
            _pendingCredentials = null;
            _pendingHostKey?.Completion.TrySetCanceled();
            _pendingHostKey = null;
            _pendingHostKeyChallenge = null;
            _pendingSubmittedCredentials = null;
            _usedSavedCredentials = false;
            _ignoreSavedCredentialsForCurrentAttempt = false;
            active = _activeClient;
            hadActiveSession = active is not null;
            _activeClient = null;
            _connectingClient = null;
            _currentConnection = null;
            _activeProfile = null;
            _pausedForBackground = false;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
            CompleteReconnectWaiterLocked(succeeded: false);
        }

        if (active is not null)
        {
            DetachClient(active);
            await DisposeClientQuietlyAsync(active).ConfigureAwait(false);
        }

        await SetStateIfCurrentAsync(operationId, CameraConnectionState.Disconnected).ConfigureAwait(false);
        if (hadActiveSession) RaiseSessionTerminated();
    }

    public async Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;
        SavedCameraProfile? profile;
        lock (_gate)
        {
            if (_state == CameraConnectionState.Connected && _activeClient is not null) return true;
            profile = _activeProfile;
        }

        if (profile is null) return false;
        try
        {
            await ConnectCoreAsync(profile, allowInteractive: false, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Camera] 相机重连失败：{ProfileId}", profile.ProfileId);
            return false;
        }
    }

    // ------------------------------------------------------------ 卡槽与内容范围

    public async Task<IReadOnlyList<CameraSlotInfo>> GetSlotsAsync(CancellationToken cancellationToken = default)
    {
        PtpActiveSession session = await RequireActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        SdiContentClient contents = session.Client.Contents
            ?? throw DisconnectedException();
        var slots = new List<CameraSlotInfo>();
        foreach (uint slot in ProbedSlots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<CameraDateBucket>? cached;
            lock (_gate)
            {
                _slotDateCache.TryGetValue(slot, out cached);
            }

            if (cached is null)
            {
                try
                {
                    IReadOnlyList<ulong> dates = await contents
                        .GetCapturedDateListAsync(slot, cancellationToken)
                        .ConfigureAwait(false);
                    cached = ConvertBuckets(dates);
                    lock (_gate) _slotDateCache[slot] = cached;
                }
                catch (PtpResponseException exception) when (IsUnavailableSlotResponse(exception.ResponseCode))
                {
                    continue;
                }
            }

            slots.Add(new CameraSlotInfo(
                slot,
                Strings.Camera.Slot(checked((int)slot)),
                cached));
        }

        return slots;
    }

    public async Task<IReadOnlyList<CameraDateBucket>> GetDateBucketsAsync(
        uint slotId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_slotDateCache.TryGetValue(slotId, out IReadOnlyList<CameraDateBucket>? cached))
                return cached;
        }

        PtpContentSession session = await RequireContentSessionAsync(slotId, cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<ulong> dates = await session.Contents
                .GetCapturedDateListAsync(slotId, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<CameraDateBucket> buckets = ConvertBuckets(dates);
            lock (_gate) _slotDateCache[slotId] = buckets;
            return buckets;
        }
        catch (PtpResponseException exception) when (IsUnavailableSlotResponse(exception.ResponseCode))
        {
            return [];
        }
    }

    public async Task<IFolderRef> OpenFolderAsync(
        uint slotId,
        CameraDateBucket? dateBucket = null,
        CancellationToken cancellationToken = default)
    {
        PtpActiveSession session = await RequireActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        string mediaKey = GetMediaKey(slotId, session.Generation);
        return new PtpCameraFolderRef(this, slotId, dateBucket, session.DeviceKey, mediaKey);
    }

    private static IReadOnlyList<CameraDateBucket> ConvertBuckets(IReadOnlyList<ulong> dates)
        => dates.Select(value => new CameraDateBucket(unchecked((long)value))).ToArray();

    private static bool IsUnavailableSlotResponse(ushort responseCode)
        => responseCode is (ushort)PtpResponseCode.InvalidParameter
            or (ushort)PtpResponseCode.InvalidStorageId
            or (ushort)PtpResponseCode.StoreNotAvailable
            or (ushort)PtpResponseCode.OperationNotSupported;

    // ------------------------------------------------------------ 会话提供者

    async Task<PtpActiveSession> IPtpSessionProvider.RequireActiveSessionAsync(
        CancellationToken cancellationToken)
        => await RequireActiveSessionAsync(cancellationToken).ConfigureAwait(false);

    async Task<PtpContentSession> IPtpContentAccessProvider.RequireContentSessionAsync(
        uint slotId,
        CancellationToken cancellationToken)
        => await RequireContentSessionAsync(slotId, cancellationToken).ConfigureAwait(false);

    string IPtpSessionProvider.GetMediaKey(uint slotId, long generation)
        => GetMediaKey(slotId, generation);

    void IPtpSessionProvider.RecordMediaKey(uint slotId, long generation, string mediaKey)
    {
        if (string.IsNullOrWhiteSpace(mediaKey)) return;
        lock (_gate)
        {
            if (_disposed || generation != _sessionGeneration) return;
            _slotMediaKeys[slotId] = (generation, mediaKey);
        }
    }

    Task<bool> IPtpContentAccessProvider.TryReconnectAsync(CancellationToken cancellationToken)
        => TryReconnectAsync(cancellationToken);

    Task IPtpContentAccessProvider.ReleaseAsync(CancellationToken cancellationToken)
        => DisconnectAsync(cancellationToken);

    private async Task<PtpActiveSession> RequireActiveSessionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Task<bool>? reconnectTask = null;
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(PtpCameraConnectionService));
                if (_pausedForBackground || !ApplicationActivityGate.IsActive)
                    throw DisconnectedException();

                if (_state == CameraConnectionState.Connected
                    && _activeClient is not null
                    && _activeClient.Contents is not null
                    && _activeProfile is not null)
                {
                    return new PtpActiveSession(
                        _activeClient,
                        _sessionGeneration,
                        PtpCameraIdentity.DeviceKey(_activeProfile.SerialNumber, _activeProfile.ProfileId),
                        _activeProfile.ProfileId);
                }

                if (attempt == 0 && _state == CameraConnectionState.Reconnecting)
                {
                    _reconnectWaiter ??= new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    reconnectTask = _reconnectWaiter.Task;
                }
                else
                {
                    throw DisconnectedException();
                }
            }

            // 瞬时重连期间等待恢复窗口，避免短暂 Wi-Fi 抖动立刻把在途请求打成硬断线。
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(ReconnectWaitTimeout);
            bool recovered;
            try
            {
                recovered = await reconnectTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw DisconnectedException();
            }

            if (!recovered) throw DisconnectedException();
        }

        throw DisconnectedException();
    }

    private async Task<PtpContentSession> RequireContentSessionAsync(
        uint slotId,
        CancellationToken cancellationToken)
    {
        PtpActiveSession active = await RequireActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        SdiContentClient contents = active.Client.Contents ?? throw DisconnectedException();
        ulong? regenerateTime = null;
        try
        {
            regenerateTime = active.Client.Properties.GetContentInfoListRegenerateTime(slotId);
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        if (regenerateTime is null && slotId is 1 or 2)
        {
            bool cached;
            lock (_gate)
            {
                cached = _slotRegenerateTimeCache.TryGetValue((active.Generation, slotId), out regenerateTime);
            }

            if (!cached)
            {
                ushort propCode = slotId == 1
                    ? (ushort)SdiPropertyCode.ContentInfoListRegenerateTimeSlot1
                    : (ushort)SdiPropertyCode.ContentInfoListRegenerateTimeSlot2;
                try
                {
                    var prop = await active.Client
                        .GetExtDevicePropAsync(propCode, cancellationToken)
                        .ConfigureAwait(false);
                    if (prop.CurrentValue.TryGetUnsigned(out ulong value))
                        regenerateTime = value;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 部分机型不支持该属性，缓存 null 避免每次下载重复探测。
                    regenerateTime = null;
                }

                lock (_gate)
                {
                    if (_sessionGeneration == active.Generation)
                        _slotRegenerateTimeCache[(active.Generation, slotId)] = regenerateTime;
                }
            }
        }

        return new PtpContentSession(contents, regenerateTime);
    }

    private DidDocument? TryConsumeCachedProbeDid(string host)
    {
        lock (_gate)
        {
            if (_cachedProbeDid is not { } cached) return null;
            _cachedProbeDid = null;
            if (!string.Equals(cached.Host, host, StringComparison.OrdinalIgnoreCase)) return null;
            long ageTicks = DateTimeOffset.UtcNow.UtcTicks - cached.TimestampUtcTicks;
            return ageTicks >= 0 && ageTicks <= ProbeDidCacheTtl.Ticks ? cached.Did : null;
        }
    }

    private void CompleteReconnectWaiterLocked(bool succeeded)
    {
        TaskCompletionSource<bool>? waiter = _reconnectWaiter;
        _reconnectWaiter = null;
        waiter?.TrySetResult(succeeded);
    }

    private string GetMediaKey(uint slotId, long generation)
    {
        lock (_gate)
        {
            if (_slotMediaKeys.TryGetValue(slotId, out var cached) && cached.Generation == generation)
                return cached.MediaKey;
        }

        return $"s{generation}";
    }

    private static StorageException DisconnectedException()
        => new(StorageError.Disconnected, Strings.Reason.Disconnected);

    // ------------------------------------------------------------ SSH 凭据与主机指纹

    private async ValueTask<SdiSshCredentials> RequestSshCredentialsCoreAsync(
        SavedCameraProfile profile,
        long operationId,
        bool allowInteractive,
        CancellationToken cancellationToken)
    {
        bool skipSaved;
        lock (_gate)
        {
            skipSaved = _ignoreSavedCredentialsForCurrentAttempt;
        }

        if (!skipSaved && _credentialStore is not null)
        {
            CameraSshCredentials? saved = await _credentialStore
                .GetSshCredentialsAsync(profile.ProfileId, cancellationToken)
                .ConfigureAwait(false);
            if (saved is not null)
            {
                lock (_gate)
                {
                    if (operationId == _connectOperation) _usedSavedCredentials = true;
                }

                return new SdiSshCredentials(saved.Username, saved.Password);
            }
        }

        if (!allowInteractive)
            throw new InvalidOperationException("相机 SSH 凭据缺失，受控恢复不会弹出交互认证。");

        var waiter = new PendingWaiter<CameraSshCredentials>();
        lock (_gate)
        {
            if (_disposed || operationId != _connectOperation)
                throw new OperationCanceledException(cancellationToken);
            _pendingCredentials = waiter;
        }

        SetStateIfCurrent(operationId, CameraConnectionState.AwaitingCredentials);
        try
        {
            CameraSshCredentials credentials = await waiter.Completion.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return new SdiSshCredentials(credentials.Username, credentials.Password);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingCredentials, waiter))
                    _pendingCredentials = null;
            }
        }
    }

    private bool ConsumeUsedSavedCredentials(long operationId)
    {
        lock (_gate)
        {
            if (_disposed || operationId != _connectOperation || !_usedSavedCredentials)
                return false;
            _usedSavedCredentials = false;
            return true;
        }
    }

    private static bool IsSshAuthenticationFailure(Exception exception)
    {
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        int visited = 0;
        while (queue.Count > 0 && visited < 16)
        {
            Exception current = queue.Dequeue();
            visited++;
            if (current.GetType().Name.Contains("SshAuthentication", StringComparison.OrdinalIgnoreCase))
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    queue.Enqueue(inner);
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return false;
    }

    private async ValueTask<bool> VerifyHostKeyCoreAsync(
        SavedCameraProfile profile,
        long operationId,
        bool allowInteractive,
        SshHostKeyInfo hostKey,
        CancellationToken cancellationToken)
    {
        string presented = NormalizeFingerprint(hostKey.Sha256Fingerprint);
        string? trusted = null;
        if (_credentialStore is not null)
        {
            trusted = await _credentialStore
                .GetHostKeySha256Async(profile.ProfileId, cancellationToken)
                .ConfigureAwait(false);
        }

        string? normalizedTrusted = string.IsNullOrWhiteSpace(trusted)
            ? null
            : NormalizeFingerprint(trusted);
        if (normalizedTrusted is not null
            && string.Equals(normalizedTrusted, presented, StringComparison.Ordinal))
        {
            return true;
        }

        if (!allowInteractive) return false;

        var challenge = new CameraHostKeyChallenge(
            profile.ProfileId,
            hostKey.Host,
            hostKey.KeyAlgorithm,
            presented,
            normalizedTrusted);
        var waiter = new PendingWaiter<bool>();
        lock (_gate)
        {
            if (_disposed || operationId != _connectOperation)
                throw new OperationCanceledException(cancellationToken);
            _pendingHostKey = waiter;
            _pendingHostKeyChallenge = challenge;
        }

        SetStateIfCurrent(operationId, CameraConnectionState.AwaitingHostKeyTrust);
        try
        {
            bool decision = await waiter.Completion.Task
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(_pendingHostKey, waiter))
                {
                    _pendingHostKey = null;
                    _pendingHostKeyChallenge = null;
                }
            }

            if (decision) SetStateIfCurrent(operationId, CameraConnectionState.Connecting);
            return decision;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingHostKey, waiter))
                {
                    _pendingHostKey = null;
                    _pendingHostKeyChallenge = null;
                }
            }
        }
    }

    private static string NormalizeFingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string normalized = value.Trim();
        const string prefix = "SHA256:";
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[prefix.Length..].Trim();
        return normalized;
    }

    private void OnStageChanged(long operationId, SdiConnectionStage stage)
    {
        lock (_gate)
        {
            if (_disposed || operationId != _connectOperation) return;
        }

        if (stage == SdiConnectionStage.AwaitingPairingApproval)
        {
            SetStateIfCurrent(operationId, CameraConnectionState.AwaitingPairingApproval);
            return;
        }

        if (stage == SdiConnectionStage.Connected) return;
        lock (_gate)
        {
            if (_state is CameraConnectionState.AwaitingCredentials
                or CameraConnectionState.AwaitingHostKeyTrust
                or CameraConnectionState.AwaitingPairingApproval)
            {
                // 等待态之后的后续阶段回到 Connecting。
            }
            else
            {
                return;
            }
        }

        SetStateIfCurrent(operationId, CameraConnectionState.Connecting);
    }

    // ------------------------------------------------------------ 相机客户端事件与前后台

    private void AttachClient(SdiCameraClient client)
    {
        client.StateChanged += OnClientStateChanged;
        client.ContentInfoListChanged += OnContentInfoListChanged;
        client.StoreRemoved += OnStoreRemoved;
    }

    private void DetachClient(SdiCameraClient client)
    {
        client.StateChanged -= OnClientStateChanged;
        client.ContentInfoListChanged -= OnContentInfoListChanged;
        client.StoreRemoved -= OnStoreRemoved;
    }

    private void OnClientStateChanged(object? sender, SdiConnectionStateChangedEventArgs args)
    {
        if (sender is not SdiCameraClient client) return;
        bool isActive;
        lock (_gate)
        {
            isActive = !_disposed && ReferenceEquals(_activeClient, client);
        }

        if (!isActive) return;
        switch (args.Current)
        {
            case SdiConnectionState.Reconnecting:
                lock (_gate)
                {
                    _reconnectWaiter ??= new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }

                SetState(CameraConnectionState.Reconnecting, args.Error);
                break;

            case SdiConnectionState.Connected:
                lock (_gate)
                {
                    if (!ReferenceEquals(_activeClient, client)) return;
                    _sessionGeneration++;
                    _slotDateCache.Clear();
                    _slotMediaKeys.Clear();
                    _slotRegenerateTimeCache.Clear();
                    _pausedForBackground = false;
                    CompleteReconnectWaiterLocked(succeeded: true);
                }

                SetState(CameraConnectionState.Connected);
                break;

            case SdiConnectionState.Faulted:
                HandleTerminalFault(client, args.Error);
                break;

            case SdiConnectionState.Disconnected:
            case SdiConnectionState.Disposed:
                HandleTerminalFault(client, args.Error);
                break;
        }
    }

    private void HandleTerminalFault(SdiCameraClient client, Exception? error)
    {
        SdiCameraClient? active;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_activeClient, client)) return;
            active = _activeClient;
            _activeClient = null;
            _currentConnection = null;
            _pendingHostKeyChallenge = null;
            _pausedForBackground = false;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
            CompleteReconnectWaiterLocked(succeeded: false);
        }

        DetachClient(client);
        _ = DisposeClientQuietlyAsync(client);
        SetState(CameraConnectionState.Faulted, error);
        RaiseSessionTerminated();
    }

    private void OnContentInfoListChanged(object? sender, SdiContentInfoListChangedEventArgs args)
    {
        lock (_gate)
        {
            _slotDateCache.Remove(args.Slot);
            _slotMediaKeys.Remove(args.Slot);
            _slotRegenerateTimeCache.Remove((_sessionGeneration, args.Slot));
        }
    }

    private void OnStoreRemoved(object? sender, SdiStoreEventArgs args)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_activeClient, sender)) return;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
        }

        RaiseSessionTerminated();
    }

    private void OnApplicationActivityChanged(bool active)
    {
        if (_disposed) return;
        _ = HandleApplicationActivityChangedAsync(active);
    }

    private async Task HandleApplicationActivityChangedAsync(bool active)
    {
        try
        {
            await _activityGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed) return;
            if (!active) await PauseForBackgroundAsync().ConfigureAwait(false);
            else await ResumeFromBackgroundAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Camera] 处理应用前后台切换失败");
        }
        finally
        {
            _activityGate.Release();
        }
    }

    private async Task PauseForBackgroundAsync()
    {
        SdiCameraClient? active;
        SdiCameraClient? connecting;
        PendingWaiter<CameraSshCredentials>? pendingCredentials;
        PendingWaiter<bool>? pendingHostKey;
        CancellationTokenSource? cts;
        bool hadSession;
        lock (_gate)
        {
            if (_disposed) return;
            hadSession = _activeClient is not null
                || _connectingClient is not null
                || _state is CameraConnectionState.Connected
                    or CameraConnectionState.Connecting
                    or CameraConnectionState.Reconnecting
                    or CameraConnectionState.AwaitingCredentials
                    or CameraConnectionState.AwaitingHostKeyTrust
                    or CameraConnectionState.AwaitingPairingApproval;
            if (!hadSession) return;

            _pausedForBackground = true;
            _connectOperation++;
            cts = _connectCts;
            _connectCts = null;
            pendingCredentials = _pendingCredentials;
            _pendingCredentials = null;
            pendingHostKey = _pendingHostKey;
            _pendingHostKey = null;
            _pendingHostKeyChallenge = null;
            _pendingSubmittedCredentials = null;
            _usedSavedCredentials = false;
            _ignoreSavedCredentialsForCurrentAttempt = false;
            active = _activeClient;
            connecting = _connectingClient;
            _activeClient = null;
            _connectingClient = null;
            _currentConnection = null;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
            CompleteReconnectWaiterLocked(succeeded: false);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        pendingCredentials?.Completion.TrySetCanceled();
        pendingHostKey?.Completion.TrySetCanceled();

        if (connecting is not null && !ReferenceEquals(connecting, active))
        {
            DetachClient(connecting);
            await DisposeClientQuietlyAsync(connecting).ConfigureAwait(false);
        }

        if (active is not null)
        {
            DetachClient(active);
            await DisposeClientQuietlyAsync(active).ConfigureAwait(false);
        }

        SetState(hadSession ? CameraConnectionState.Reconnecting : CameraConnectionState.Disconnected);
    }

    private async Task ResumeFromBackgroundAsync()
    {
        SavedCameraProfile? profile;
        bool resume;
        lock (_gate)
        {
            resume = _pausedForBackground;
            _pausedForBackground = false;
            profile = _activeProfile;
        }

        if (!resume || profile is null || _disposed) return;
        if (!ApplicationActivityGate.IsActive) return;
        try
        {
            await ConnectCoreAsync(profile, allowInteractive: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Camera] 回前台受控恢复失败：{ProfileId}", profile.ProfileId);
            if (State != CameraConnectionState.Connected)
                RaiseSessionTerminated();
        }
    }

    private async Task CloseActiveSessionForReplacementAsync()
    {
        SdiCameraClient? active;
        bool hadActive;
        lock (_gate)
        {
            active = _activeClient;
            hadActive = active is not null;
            _activeClient = null;
            if (active is not null)
            {
                _connectOperation++;
                CancellationTokenSource? cts = _connectCts;
                _connectCts = null;
                try { cts?.Cancel(); } catch (ObjectDisposedException) { }
                _pendingCredentials?.Completion.TrySetCanceled();
                _pendingCredentials = null;
                _pendingHostKey?.Completion.TrySetCanceled();
                _pendingHostKey = null;
                _pendingHostKeyChallenge = null;
                _pendingSubmittedCredentials = null;
                _usedSavedCredentials = false;
                _ignoreSavedCredentialsForCurrentAttempt = false;
                _currentConnection = null;
            }
        }

        if (active is not null)
        {
            DetachClient(active);
            await DisposeClientQuietlyAsync(active).ConfigureAwait(false);
        }

        if (hadActive) RaiseSessionTerminated();
    }

    private static async Task DisposeClientQuietlyAsync(SdiCameraClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    // ------------------------------------------------------------ 状态与事件辅助

    private void SetState(CameraConnectionState state, Exception? error = null)
    {
        CameraConnectionState previous;
        lock (_gate)
        {
            if (_state == state && error is null) return;
            previous = _state;
            _state = state;
        }

        EventHandler<CameraConnectionStateChangedEventArgs>? handlers = StateChanged;
        if (handlers is null) return;
        var args = new CameraConnectionStateChangedEventArgs(previous, state, error);
        foreach (EventHandler<CameraConnectionStateChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "[Camera] 状态变化订阅方异常");
            }
        }
    }

    private void SetStateIfCurrent(long operationId, CameraConnectionState state, Exception? error = null)
    {
        lock (_gate)
        {
            if (operationId != _connectOperation || _disposed) return;
        }

        SetState(state, error);
    }

    private Task SetStateIfCurrentAsync(long operationId, CameraConnectionState state)
    {
        SetStateIfCurrent(operationId, state);
        return Task.CompletedTask;
    }

    private void RaiseSessionTerminated()
    {
        Action? handlers;
        lock (_gate)
        {
            handlers = SessionTerminatedHandlers;
        }

        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "[Camera] 远端会话终止订阅方异常");
            }
        }
    }

    private static CameraConnectionInfo BuildConnectionInfo(
        SavedCameraProfile profile,
        string host,
        bool requireSsh,
        SdiCameraClient client)
    {
        SdiSession? session = client.Session;
        var capabilities = session?.Capabilities;
        string modelName = FirstNonEmpty(capabilities?.ModelName, profile.ModelName);
        string serialNumber = FirstNonEmpty(capabilities?.SerialNumber, profile.SerialNumber);
        string displayName = FirstNonEmpty(profile.DisplayName, modelName, host);
        bool requiresSsh = requireSsh
            || profile.RequiresSsh
            || capabilities?.RequiresSsh == true
            || client.IsEncrypted;
        return new CameraConnectionInfo(
            profile.ProfileId,
            profile.Brand,
            displayName,
            modelName,
            serialNumber,
            host,
            requiresSsh,
            client.IsEncrypted);
    }

    private static SavedCameraProfile BuildUpdatedProfile(
        SavedCameraProfile profile,
        CameraConnectionInfo info)
        => profile with
        {
            DisplayName = info.DisplayName,
            ModelName = info.ModelName,
            SerialNumber = info.SerialNumber,
            LastHost = info.Host,
            RequiresSsh = info.RequiresSsh,
            LastConnectedUtc = DateTimeOffset.UtcNow,
        };

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return string.Empty;
    }

    public void Dispose()
    {
        SdiCameraClient? active;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connectOperation++;
            CancellationTokenSource? cts = _connectCts;
            _connectCts = null;
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
            _pendingCredentials?.Completion.TrySetCanceled();
            _pendingCredentials = null;
            _pendingHostKey?.Completion.TrySetCanceled();
            _pendingHostKey = null;
            _pendingHostKeyChallenge = null;
            _pendingSubmittedCredentials = null;
            _usedSavedCredentials = false;
            _ignoreSavedCredentialsForCurrentAttempt = false;
            active = _activeClient;
            _activeClient = null;
            _connectingClient = null;
            _currentConnection = null;
            _activeProfile = null;
            _slotDateCache.Clear();
            _slotMediaKeys.Clear();
            _slotRegenerateTimeCache.Clear();
            CompleteReconnectWaiterLocked(succeeded: false);
            SessionTerminatedHandlers = null;
        }

        ApplicationActivityGate.Changed -= OnApplicationActivityChanged;

        if (active is not null)
        {
            DetachClient(active);
            try
            {
                active.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }
    }

    private sealed class PendingWaiter<T>
    {
        public TaskCompletionSource<T> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
