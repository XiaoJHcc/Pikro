namespace PhotoViewer.Core.Storage;

/// <summary>
/// 可选能力：远端只读目录的会话状态与断线通知契约，由远端目录引用实现。
/// </summary>
public interface IRemoteFolderSession
{
    /// <summary>当前是否处于已连接状态。</summary>
    bool IsRemoteConnected { get; }

    /// <summary>远端会话进入不可恢复断线时触发；订阅方据此进入 STATE-05 或提示重连。</summary>
    event Action? Disconnected;

    /// <summary>尝试重新建立远端会话；成功返回 true。</summary>
    Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 同一相机或同一远端会话下不同目录共享的稳定标识；未知时返回 null。
    /// 切目录时据此区分为同会话内的范围切换还是切离该相机会话。
    /// </summary>
    string? RemoteSessionIdentity => null;

    /// <summary>
    /// 目录被其他来源快照取代后释放其所属远端相机会话；默认无操作。
    /// 只有新目录成功提交后才调用，打开失败时保留原会话。
    /// </summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// 可选能力：由远端只读文件给出逻辑照片分组键（同一 ContentInfo 稳定一致），
/// 同名合并分组优先按该键配对，未实现时回退文件名主干。
/// </summary>
public interface ILogicalPhotoGroupProvider
{
    /// <summary>返回稳定逻辑分组键；返回 null 表示回退文件名主干。</summary>
    string? TryGetLogicalPhotoGroupKey();
}

/// <summary>
/// 可选能力：包装另一份 <see cref="IFileRef"/> 时暴露内层引用，
/// 使物化专用下载提供方等能力不因刷新/修订包装而丢失。
/// </summary>
public interface IFileRefWrapper
{
    /// <summary>被包装的内层文件引用。</summary>
    IFileRef InnerFile { get; }
}
