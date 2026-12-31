using PtpRemote.Sdi.Contents;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>不可变文件定位描述：只携带会话代理与协议定位字段，不缓存过期客户端。</summary>
internal sealed record PtpCameraFileDescriptor(
    string DeviceKey,
    string ProfileId,
    long SessionGeneration,
    string MediaKey,
    string EntryKey,
    string LogicalGroupKey,
    uint SlotId,
    ContentDatabaseInfo DatabaseInfo,
    ContentInfo Content,
    ContentFileInfo File,
    StorageItemId StorageId,
    bool HasStableUmid);

/// <summary>
/// Sony PTP 内容文件引用：只读协议源，带预取元数据、内嵌缩略图、逻辑分组键与专用物化下载契约。
/// 所有 I/O 每次从活动会话代际重新取 <see cref="SdiContentClient"/>，断线重连后自动切到新代际。
/// </summary>
internal sealed class PtpCameraFileRef
    : IFileRef, IPrefetchedMetadataProvider, IEmbeddedThumbnailProvider,
        ILogicalPhotoGroupProvider, IMaterializeDownloadProvider
{
    private static readonly StorageCapabilities ReadOnlyCapabilities = new()
    {
        RandomAccessWrite = StorageCapability.Unsupported,
        AtomicReplace = StorageCapability.Unsupported,
        CreateChild = StorageCapability.Unsupported,
        AtomicCreate = StorageCapability.Unsupported,
        Delete = StorageCapability.Unsupported,
        PersistAccess = StorageCapability.Unsupported,
    };

    /// <summary>1 MiB 分块：平衡单次往返开销与切图取消/缩略图穿插响应延迟。</summary>
    private const int DownloadChunkSize = 1 * 1024 * 1024;

    private readonly IPtpContentAccessProvider _session;
    private readonly PtpCameraFileDescriptor _descriptor;
    private readonly string _name;
    private readonly Uri _path;
    private readonly object _previewFlightGate = new();
    private Task<byte[]>? _listThumbInFlight;
    private Task<byte[]>? _quickPreviewInFlight;

    internal PtpCameraFileRef(
        IPtpContentAccessProvider session,
        PtpCameraFileDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(descriptor);
        _session = session;
        _descriptor = descriptor;
        _name = System.IO.Path.GetFileName(descriptor.File.FilePath);
        _path = new Uri("sony-ptp://item/" + Uri.EscapeDataString(descriptor.StorageId.Value));
    }

    public string Name => _name;

    public Uri Path => _path;

    public StorageItemId StorageId => _descriptor.StorageId;

    public StorageCapabilities Capabilities => ReadOnlyCapabilities;

    public StorageProfile Profile => StorageProfile.RemoteProtocol;

    internal PtpCameraFileDescriptor Descriptor => _descriptor;

    public string? TryGetLocalPath() => null;

    public string? TryGetLogicalPhotoGroupKey() => _descriptor.LogicalGroupKey;

    public PrefetchedPhotoMetadata? TryGetPrefetchedMetadata()
    {
        ContentInfo content = _descriptor.Content;
        ContentFileInfo file = _descriptor.File;
        DateTime? captureWallTime = content.CreationDateTimeLocalTime != 0
            ? PtpCameraIdentity.LocalMillisToWallClock(content.CreationDateTimeLocalTime)
            : null;
        TimeSpan? captureTzOffset = PtpCameraIdentity.ComputeCaptureTzOffset(
            content.CreationDateTime,
            content.CreationDateTimeLocalTime);
        PhotoPixelSize? pixelSize = file.ImageParam is { Width: > 0, Height: > 0 } image
            && image.Width <= int.MaxValue && image.Height <= int.MaxValue
                ? new PhotoPixelSize((int)image.Width, (int)image.Height)
                : null;
        PrefetchedRating? protocolRating = content.Rating switch
        {
            -1 => null,
            >= 0 and <= 5 => new PrefetchedRating(content.Rating),
            _ => null,
        };

        // 协议 ContentInfo 不携带单张拍摄机身字段：CameraMake/Model/Serial 保持 null，
        // 避免把当前连接机身强填到卡内每张照片而在混卡时造成 L2 失配。
        return new PrefetchedPhotoMetadata(
            captureWallTime,
            captureTzOffset,
            CaptureSubSec: null,
            pixelSize,
            CameraMake: null,
            CameraModel: null,
            CameraSerial: null,
            ProtocolUniqueId: PtpCameraIdentity.UmidHex(file),
            ProtocolRating: protocolRating);
    }

    public StorageItemBasicProperties? TryGetEnumeratedBasicProperties()
    {
        ContentDatabaseInfo databaseInfo = _descriptor.DatabaseInfo;
        ContentInfo content = _descriptor.Content;
        DateTimeOffset? modified = content.ModificationDateTimeLocalTime != 0
            ? PtpCameraIdentity.LocalMillisToDateTimeOffset(content.ModificationDateTimeLocalTime)
            : PtpCameraIdentity.LocalMillisToDateTimeOffset(content.ModificationDateTime);
        long? size64 = _descriptor.File.FileSize <= long.MaxValue ? (long)_descriptor.File.FileSize : null;
        var revision = new StorageRevision(
            size64,
            modified,
            PtpCameraIdentity.BuildRevisionVersion(databaseInfo));
        return new StorageItemBasicProperties(
            _descriptor.File.FileSize,
            modified,
            revision);
    }

    public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            TryGetEnumeratedBasicProperties()
            ?? new StorageItemBasicProperties(null, null, exists: false));
    }

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new PtpContentReadStream(
            _session,
            _descriptor.SlotId,
            _descriptor.Content.ContentId,
            _descriptor.File.FileId,
            _descriptor.File.FileSize));
    }

    public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IFolderRef?>(null);

    public async Task<Stream?> OpenThumbnailStreamAsync(
        EmbeddedThumbnailTier tier,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<byte[]> fetchTask;
        lock (_previewFlightGate)
        {
            ref Task<byte[]>? slot = ref tier == EmbeddedThumbnailTier.QuickPreview
                ? ref _quickPreviewInFlight
                : ref _listThumbInFlight;
            if (slot is null || slot.IsCompleted)
            {
                slot = FetchCompressedPreviewAsync(tier);
            }

            fetchTask = slot;
        }

        byte[] data = await fetchTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (data.Length == 0) return null;
        return new MemoryStream(data, 0, data.Length, writable: false, publiclyVisible: true);
    }

    private async Task<byte[]> FetchCompressedPreviewAsync(EmbeddedThumbnailTier tier)
    {
        try
        {
            PtpContentSession session = await _session
                .RequireContentSessionAsync(_descriptor.SlotId, CancellationToken.None)
                .ConfigureAwait(false);
            SdiCompressedDataType type = tier == EmbeddedThumbnailTier.QuickPreview
                ? SdiCompressedDataType.Screennail
                : SdiCompressedDataType.Thumbnail;
            return await session.Contents.GetContentCompressedDataAsync(
                    _descriptor.Content.ContentId,
                    _descriptor.SlotId,
                    _descriptor.File.FileId,
                    type,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_previewFlightGate)
            {
                if (tier == EmbeddedThumbnailTier.QuickPreview) _quickPreviewInFlight = null;
                else _listThumbInFlight = null;
            }
        }
    }

    public async Task DownloadToFileAsync(
        string stagingFilePath,
        string resumeWorkspaceDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);
        cancellationToken.ThrowIfCancellationRequested();

        string? directory = System.IO.Path.GetDirectoryName(stagingFilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (!string.IsNullOrWhiteSpace(resumeWorkspaceDirectory))
            Directory.CreateDirectory(resumeWorkspaceDirectory);

        PtpContentSession session = await _session
            .RequireContentSessionAsync(_descriptor.SlotId, cancellationToken)
            .ConfigureAwait(false);

        if (_descriptor.HasStableUmid && _descriptor.File.FileSize > 0)
        {
            var downloader = new ResumableContentDownloader(session.Contents, DownloadChunkSize);
            await downloader.DownloadAsync(
                    _descriptor.DatabaseInfo,
                    _descriptor.Content,
                    _descriptor.File,
                    session.ContentInfoListRegenerateTime,
                    stagingFilePath,
                    progress: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // 全零 UMID 或大小未知时不做不可靠跨连接续传，直接写入暂存文件。
        await using FileStream destination = new(
            stagingFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await session.Contents.DownloadContentFileAsync(
                _descriptor.Content.ContentId,
                _descriptor.SlotId,
                _descriptor.File.FileId,
                _descriptor.File.FileSize,
                destination,
                startOffset: 0,
                chunkSize: DownloadChunkSize,
                progress: null,
                cancellationToken)
            .ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
