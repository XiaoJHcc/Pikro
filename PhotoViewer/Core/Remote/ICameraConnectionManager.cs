using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Remote;

/// <summary>
/// 相机连接与内容范围管理端口：由协议适配层实现，向上暴露连接状态与事件、
/// 历史档案、单播探测/发现、连接与断连、卡槽/日期桶以及按范围打开目录的能力。
/// </summary>
public interface ICameraConnectionManager
{
    /// <summary>当前连接状态。</summary>
    CameraConnectionState State { get; }

    /// <summary>当前活动连接信息；未连接时为 null。</summary>
    CameraConnectionInfo? CurrentConnection { get; }

    /// <summary>
    /// 等待用户确认的主机密钥质询；仅在 <see cref="CameraConnectionState.AwaitingHostKeyTrust"/> 状态提供。
    /// </summary>
    CameraHostKeyChallenge? PendingHostKeyChallenge { get; }

    /// <summary>连接状态变化事件；可在任意线程触发，订阅方负责封送（ARCH-09）。</summary>
    event EventHandler<CameraConnectionStateChangedEventArgs>? StateChanged;

    /// <summary>读取历史相机档案。</summary>
    Task<IReadOnlyList<SavedCameraProfile>> GetSavedProfilesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>新增或更新历史相机档案。</summary>
    Task SaveProfileAsync(
        SavedCameraProfile profile,
        CancellationToken cancellationToken = default);

    /// <summary>删除历史相机档案。</summary>
    Task DeleteProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default);

    /// <summary>对指定主机（或相机热点网关）执行单播探测；不可达时返回 null。</summary>
    Task<CameraDiscoveredDevice?> ProbeUnicastAsync(
        string host,
        CancellationToken cancellationToken = default);

    /// <summary>执行 SSDP 组播发现；平台不支持组播时返回空集合。</summary>
    Task<IReadOnlyList<CameraDiscoveredDevice>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    /// <summary>按历史档案发起连接，进入对应等待态或 <see cref="CameraConnectionState.Connected"/>。</summary>
    Task<CameraConnectionInfo> ConnectAsync(
        SavedCameraProfile profile,
        CancellationToken cancellationToken = default);

    /// <summary>提交等待中的 SSH 凭据并继续连接。</summary>
    Task SubmitSshCredentialsAsync(
        CameraSshCredentials credentials,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 响应当前主机密钥质询：信任则记录权威指纹并继续，拒绝则中止连接。
    /// </summary>
    Task ResolveHostKeyChallengeAsync(
        bool trust,
        CancellationToken cancellationToken = default);

    /// <summary>断开当前相机会话并释放连接资源。</summary>
    Task DisconnectAsync(
        CancellationToken cancellationToken = default);

    /// <summary>列出当前会话可用的存储卡槽及缓存的拍摄日期桶。</summary>
    Task<IReadOnlyList<CameraSlotInfo>> GetSlotsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>读取指定卡槽的拍摄日期桶。</summary>
    Task<IReadOnlyList<CameraDateBucket>> GetDateBucketsAsync(
        uint slotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按卡槽与拍摄日期桶打开远端目录引用；<paramref name="dateBucket"/> 为 null 表示全部照片。
    /// </summary>
    Task<IFolderRef> OpenFolderAsync(
        uint slotId,
        CameraDateBucket? dateBucket = null,
        CancellationToken cancellationToken = default);
}
