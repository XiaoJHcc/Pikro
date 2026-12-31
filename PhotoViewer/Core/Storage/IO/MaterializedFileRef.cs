namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 已物化本地缓存文件的只读引用包装：存储身份与介质画像透传原始引用，
/// 读流与本地路径指向完整缓存文件；刻意不实现预取元数据与内嵌缩略图能力，
/// 迫使下游解码器与完整 EXIF 读取本地文件，且父目录固定为 null 以免触发远端目录 sidecar 扫描。
/// </summary>
public sealed class MaterializedFileRef : IFileRef
{
    private readonly IFileRef _original;
    private readonly IMaterializedFile _lease;

    public MaterializedFileRef(IFileRef original, IMaterializedFile lease)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(lease);
        _original = original;
        _lease = lease;
    }

    public string Name => _original.Name;

    public Uri Path => _original.Path;

    public StorageItemId StorageId => _original.StorageId;

    public StorageCapabilities Capabilities => _original.Capabilities;

    public StorageProfile Profile => _original.Profile;

    public string? TryGetLocalPath() => _lease.LocalPath;

    public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
        => _original.TryGetEnumeratedBasicProperties();

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        => _lease.OpenReadAsync(cancellationToken);

    public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        => _original.GetBasicPropertiesAsync(cancellationToken);

    public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IFolderRef?>(null);
}
