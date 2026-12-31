using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Storage;
using PtpRemote.Sdi.Contents;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>
/// Sony PTP 远端目录引用：按卡槽与可选单日日期桶逐页枚举内容，
/// 保留每页真实的 <see cref="ContentDatabaseInfo"/> 与 <see cref="ContentPage.HasPossibleGap"/>。
/// </summary>
internal sealed class PtpCameraFolderRef : IFolderRef, IRemoteFolderSession
{
    private static readonly ILogger Log = AppLog.For<PtpCameraFolderRef>();
    private const uint PageSize = 200;

    private static readonly StorageCapabilities ReadOnlyCapabilities = new()
    {
        RandomAccessWrite = StorageCapability.Unsupported,
        AtomicReplace = StorageCapability.Unsupported,
        CreateChild = StorageCapability.Unsupported,
        AtomicCreate = StorageCapability.Unsupported,
        Delete = StorageCapability.Unsupported,
        PersistAccess = StorageCapability.Unsupported,
    };

    private readonly IPtpSessionProvider _provider;
    private readonly uint _slotId;
    private readonly CameraDateBucket? _dateBucket;
    private readonly string _deviceKey;
    private readonly string _mediaKey;
    private readonly StorageItemId _storageId;
    private readonly Uri _path;
    private readonly string _name;
    private bool _released;

    internal PtpCameraFolderRef(
        IPtpSessionProvider provider,
        uint slotId,
        CameraDateBucket? dateBucket,
        string deviceKey,
        string mediaKey)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaKey);
        _provider = provider;
        _slotId = slotId;
        _dateBucket = dateBucket;
        _deviceKey = deviceKey;
        _mediaKey = mediaKey;
        _storageId = StorageItemId.FromProvider(
            PtpCameraIdentity.FolderStorageProvider,
            PtpCameraIdentity.FolderStorageKey(deviceKey, mediaKey, slotId, dateBucket));
        _path = new Uri("sony-ptp-folder://item/" + Uri.EscapeDataString(_storageId.Value));
        _name = dateBucket is { } bucket
            ? bucket.LocalWallClock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : Strings.Camera.AllPhotos;
        _provider.SessionTerminated += OnSessionTerminated;
    }

    public string Name => _name;

    public Uri Path => _path;

    public StorageItemId StorageId => _storageId;

    public StorageCapabilities Capabilities => ReadOnlyCapabilities;

    public StorageProfile Profile => StorageProfile.RemoteProtocol;

    public uint SlotId => _slotId;

    public CameraDateBucket? DateBucket => _dateBucket;

    /// <summary>最近一次枚举是否遇到相机在身份无进展时仍返回满页的可疑缺口。</summary>
    public bool HasPossibleGap { get; private set; }

    public string? RemoteSessionIdentity => _deviceKey;

    public bool IsRemoteConnected => _provider.IsAvailable;

    public event Action? Disconnected;

    public string? TryGetLocalPath() => null;

    public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HasPossibleGap = false;
        PtpActiveSession session = await _provider
            .RequireActiveSessionAsync(cancellationToken)
            .ConfigureAwait(false);

        ulong startTimeMs;
        long? upperBoundMs = null;
        if (_dateBucket is { } bucket)
        {
            startTimeMs = bucket.LocalTimeMs > 0 ? (ulong)bucket.LocalTimeMs : 0UL;
            upperBoundMs = PtpCameraIdentity.NextDayBoundaryUtcMilliseconds(bucket.LocalTimeMs);
        }
        else
        {
            IReadOnlyList<CameraDateBucket> buckets = await _provider
                .GetDateBucketsAsync(_slotId, cancellationToken)
                .ConfigureAwait(false);
            long earliest = long.MaxValue;
            foreach (CameraDateBucket candidate in buckets)
            {
                if (candidate.LocalTimeMs > 0 && candidate.LocalTimeMs < earliest)
                    earliest = candidate.LocalTimeMs;
            }

            startTimeMs = earliest == long.MaxValue ? 0UL : (ulong)earliest;
        }

        SdiContentBrowser browser = session.Client.CreateBrowser(_slotId, PageSize, useLocalTime: true);
        ContentPageCursor? cursor = browser.Begin(startTimeMs);
        while (cursor is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ContentPage page = await browser.GetPageAsync(cursor, cancellationToken).ConfigureAwait(false);
            string pageMediaKey = PtpCameraIdentity.MediaKey(page.DatabaseInfo, session.Generation);
            _provider.RecordMediaKey(page.DatabaseInfo.SlotId, session.Generation, pageMediaKey);
            if (page.HasPossibleGap)
            {
                HasPossibleGap = true;
                Log.LogWarning(
                    "[Camera] 卡槽 {SlotId} 内容分页出现可疑缺口（HasPossibleGap），列表可能不完整",
                    _slotId);
            }
            bool reachedUpperBound = false;

            foreach (ContentInfo content in page.Contents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ulong creationLocal = content.CreationDateTimeLocalTime != 0
                    ? content.CreationDateTimeLocalTime
                    : content.CreationDateTime;
                if (upperBoundMs is { } upper && creationLocal >= (ulong)upper)
                {
                    reachedUpperBound = true;
                    break;
                }

                if (creationLocal < startTimeMs) continue;

                ContentDatabaseInfo databaseInfo = page.DatabaseInfo;
                string mediaKey = pageMediaKey;
                string logicalKey = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{mediaKey}/{databaseInfo.SlotId}/{content.DirNumber}/{content.ContentId}");
                foreach (ContentFileInfo file in content.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string entryKey = PtpCameraIdentity.EntryKey(content, file, session.Generation);
                    StorageItemId storageId = PtpCameraIdentity.FileStorageId(
                        session.DeviceKey,
                        mediaKey,
                        databaseInfo.SlotId,
                        entryKey,
                        file.FileId);
                    var descriptor = new PtpCameraFileDescriptor(
                        session.DeviceKey,
                        session.ProfileId,
                        session.Generation,
                        mediaKey,
                        entryKey,
                        logicalKey,
                        databaseInfo.SlotId,
                        databaseInfo,
                        content,
                        file,
                        storageId,
                        PtpCameraIdentity.HasStableUmid(file));
                    yield return new PtpCameraFileRef(_provider, descriptor);
                }
            }

            if (reachedUpperBound) yield break;
            cursor = page.Next;
        }
    }

    public async Task CheckAccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _provider.RequireActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            throw new StorageException(StorageError.Disconnected, Strings.Reason.Disconnected, exception);
        }
    }

    public Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default)
        => _provider.IsAvailable
            ? Task.FromResult(true)
            : _provider.TryReconnectAsync(cancellationToken);

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (_released) return;
        _released = true;
        _provider.SessionTerminated -= OnSessionTerminated;
        await _provider.ReleaseAsync(cancellationToken).ConfigureAwait(false);
    }

    private void OnSessionTerminated() => Disconnected?.Invoke();
}
