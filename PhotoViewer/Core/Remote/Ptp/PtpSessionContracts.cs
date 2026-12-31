using PtpRemote.Sdi.Contents;
using PtpRemote.Sdi.Session;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>当前活动相机会话快照；每次重连成功都会推进代际。</summary>
/// <param name="Client">当前活动会话的相机客户端。</param>
/// <param name="Generation">会话代际，用于无稳定标识文件的存储身份与续传边界。</param>
/// <param name="DeviceKey">设备稳定标识（有效序列号或历史档案 ID）。</param>
/// <param name="ProfileId">当前相机档案 ID。</param>
internal sealed record PtpActiveSession(
    SdiCameraClient Client,
    long Generation,
    string DeviceKey,
    string ProfileId);

/// <summary>一次内容访问所需的活动会话代际快照。</summary>
/// <param name="Contents">当前会话的内容客户端；断线重连后自动指向新会话。</param>
/// <param name="ContentInfoListRegenerateTime">对应卡槽的 <c>0xD1D6/0xD1D7</c> 值，属性不可用时为 null。</param>
internal sealed record PtpContentSession(
    SdiContentClient Contents,
    ulong? ContentInfoListRegenerateTime);

/// <summary>远端文件引用对当前活动会话的窄依赖；绝不长期缓存过期 <see cref="SdiContentClient"/>。</summary>
internal interface IPtpContentAccessProvider
{
    /// <summary>会话是否处于可用状态（连接中或可恢复重连暂态）。</summary>
    bool IsAvailable { get; }

    /// <summary>会话进入不可恢复终态或拔卡时触发。</summary>
    event Action? SessionTerminated;

    /// <summary>取得当前代际的内容客户端与断点续传基准时间。</summary>
    Task<PtpContentSession> RequireContentSessionAsync(uint slotId, CancellationToken cancellationToken);

    /// <summary>尝试重新建立会话。</summary>
    Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>释放会话（例如切回本地目录）。</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);
}

/// <summary>远端目录引用对连接服务的窄依赖。</summary>
internal interface IPtpSessionProvider : IPtpContentAccessProvider
{
    /// <summary>当前设备稳定标识。</summary>
    string DeviceKey { get; }

    /// <summary>当前相机档案 ID。</summary>
    string ProfileId { get; }

    /// <summary>取得目录枚举所需的活动客户端与会话代际。</summary>
    Task<PtpActiveSession> RequireActiveSessionAsync(CancellationToken cancellationToken);

    /// <summary>读取或按代会话代际回退的卡槽介质短标识。</summary>
    string GetMediaKey(uint slotId, long generation);

    /// <summary>记录目录枚举中观测到的真实卡槽介质短标识，使重连后目录身份保持稳定。</summary>
    void RecordMediaKey(uint slotId, long generation, string mediaKey);

    /// <summary>读取指定卡槽的日期桶（复用卡槽探测缓存或按需拉取）。</summary>
    Task<IReadOnlyList<CameraDateBucket>> GetDateBucketsAsync(
        uint slotId,
        CancellationToken cancellationToken = default);
}
