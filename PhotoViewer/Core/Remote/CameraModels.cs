namespace PhotoViewer.Core.Remote;

/// <summary>相机品牌（首期开放 Sony，后续可扩展更多品牌）。</summary>
public enum CameraBrand
{
    Sony,
}

/// <summary>相机连接会话状态。</summary>
public enum CameraConnectionState
{
    /// <summary>未连接。</summary>
    Disconnected,

    /// <summary>正在探测、认证或建立会话。</summary>
    Connecting,

    /// <summary>等待用户提供 SSH 凭据。</summary>
    AwaitingCredentials,

    /// <summary>等待用户核验并确认相机 SSH 主机密钥。</summary>
    AwaitingHostKeyTrust,

    /// <summary>等待用户在相机屏幕上确认 PTP-IP 配对。</summary>
    AwaitingPairingApproval,

    /// <summary>相机会话已连接。</summary>
    Connected,

    /// <summary>连接中断后正在自动重连。</summary>
    Reconnecting,

    /// <summary>不可恢复的认证/会话故障或自动重连耗尽。</summary>
    Faulted,
}

/// <summary>
/// 历史相机档案；主机密钥指纹唯一真源在 <see cref="ICameraCredentialStore"/>，不在档案中重复保存。
/// </summary>
/// <param name="ProfileId">稳定档案标识（不随相机热点共享 IP 变化）。</param>
/// <param name="Brand">相机品牌。</param>
/// <param name="DisplayName">用户可见名称。</param>
/// <param name="ModelName">相机型号。</param>
/// <param name="SerialNumber">相机序列号。</param>
/// <param name="LastHost">最近一次成功连接的主机地址。</param>
/// <param name="RequiresSsh">该相机是否要求 SSH Access Authentication。</param>
/// <param name="LastSlotId">最近使用的存储卡槽。</param>
/// <param name="LastConnectedUtc">最近一次连接成功的 UTC 时间。</param>
public sealed record SavedCameraProfile(
    string ProfileId,
    CameraBrand Brand,
    string DisplayName,
    string ModelName,
    string SerialNumber,
    string LastHost,
    bool RequiresSsh,
    uint? LastSlotId = null,
    DateTimeOffset? LastConnectedUtc = null);

/// <summary>单个存储卡槽及其缓存的拍摄日期桶。</summary>
/// <param name="SlotId">相机介质槽位编号。</param>
/// <param name="DisplayName">用户可见槽位名称。</param>
/// <param name="DateBuckets">该槽位可用的拍摄日期桶。</param>
public sealed record CameraSlotInfo(
    uint SlotId,
    string DisplayName,
    IReadOnlyList<CameraDateBucket> DateBuckets)
{
    /// <summary>槽位是否没有可用照片。</summary>
    public bool IsEmpty => DateBuckets.Count == 0;
}

/// <summary>
/// 相机墙钟拍摄日期桶（来自 <c>SDIO_GetCapturedDateList (0x923B)</c> 的本地 Unix 毫秒值，不做时区换算）。
/// </summary>
/// <param name="LocalTimeMs">相机墙钟时间对应的 Unix 毫秒值。</param>
public readonly record struct CameraDateBucket(long LocalTimeMs)
{
    /// <summary>相机墙钟日期时间（<see cref="DateTimeKind.Unspecified"/>）。</summary>
    public DateTime LocalWallClock => DateTime.SpecifyKind(
        DateTimeOffset.FromUnixTimeMilliseconds(LocalTimeMs).UtcDateTime,
        DateTimeKind.Unspecified);
}

/// <summary>一次探测或发现得到的相机端信息。</summary>
/// <param name="Brand">相机品牌。</param>
/// <param name="Host">用于建立连接的主机地址。</param>
/// <param name="DisplayName">设备显示名。</param>
/// <param name="ModelName">相机型号。</param>
/// <param name="SerialNumber">相机序列号。</param>
/// <param name="RequiresSsh">设备是否声明要求 SSH Access Authentication。</param>
/// <param name="RequiresPairing">设备是否声明需要 PTP-IP 配对确认。</param>
public sealed record CameraDiscoveredDevice(
    CameraBrand Brand,
    string Host,
    string DisplayName,
    string ModelName,
    string SerialNumber,
    bool RequiresSsh,
    bool RequiresPairing)
{
    /// <summary>设备描述文档的地址（若发现路径经 HTTP 描述文档）。</summary>
    public Uri? DescriptionUri { get; init; }

    /// <summary>设备固件版本（若设备声明）。</summary>
    public string? FirmwareVersion { get; init; }
}

/// <summary>当前活动相机连接的只读描述。</summary>
/// <param name="ProfileId">稳定档案标识。</param>
/// <param name="Brand">相机品牌。</param>
/// <param name="DisplayName">用户可见名称。</param>
/// <param name="ModelName">相机型号。</param>
/// <param name="SerialNumber">相机序列号。</param>
/// <param name="Host">当前连接主机地址。</param>
/// <param name="RequiresSsh">当前连接是否要求 SSH。</param>
/// <param name="IsEncrypted">当前会话是否经 SSH 加密隧道。</param>
public sealed record CameraConnectionInfo(
    string ProfileId,
    CameraBrand Brand,
    string DisplayName,
    string ModelName,
    string SerialNumber,
    string Host,
    bool RequiresSsh,
    bool IsEncrypted);

/// <summary>相机 SSH Access Authentication 凭据。</summary>
/// <param name="Username">SSH 用户名。</param>
/// <param name="Password">SSH 密码或 keyboard-interactive 应答。</param>
public sealed record CameraSshCredentials(string Username, string Password)
{
    public override string ToString()
        => $"CameraSshCredentials {{ Username = {Username}, Password = <redacted> }}";
}

/// <summary>待用户核验的相机 SSH 主机密钥质询。</summary>
/// <param name="ProfileId">相机档案标识。</param>
/// <param name="Host">相机主机地址。</param>
/// <param name="KeyAlgorithm">主机密钥算法。</param>
/// <param name="Sha256Fingerprint">本次会话呈现的主机密钥 SHA-256 指纹。</param>
/// <param name="TrustedSha256Fingerprint">档案已信任的主机密钥 SHA-256 指纹；首次连接为 null。</param>
public sealed record CameraHostKeyChallenge(
    string ProfileId,
    string Host,
    string KeyAlgorithm,
    string Sha256Fingerprint,
    string? TrustedSha256Fingerprint = null)
{
    /// <summary>本次呈现的指纹是否与已信任指纹一致。</summary>
    public bool MatchesTrusted => TrustedSha256Fingerprint is not null
        && string.Equals(TrustedSha256Fingerprint, Sha256Fingerprint, StringComparison.Ordinal);

    /// <summary>已信任指纹是否发生变化（指纹变更必须由用户显式决策，禁止自动覆盖）。</summary>
    public bool IsChanged => TrustedSha256Fingerprint is not null && !MatchesTrusted;
}

/// <summary>相机连接状态变化事件参数。</summary>
public sealed class CameraConnectionStateChangedEventArgs : EventArgs
{
    public CameraConnectionStateChangedEventArgs(
        CameraConnectionState previous,
        CameraConnectionState current,
        Exception? error = null)
    {
        Previous = previous;
        Current = current;
        Error = error;
    }

    /// <summary>变化前状态。</summary>
    public CameraConnectionState Previous { get; }

    /// <summary>变化后状态。</summary>
    public CameraConnectionState Current { get; }

    /// <summary>导致状态变化的错误（若适用）。</summary>
    public Exception? Error { get; }
}
