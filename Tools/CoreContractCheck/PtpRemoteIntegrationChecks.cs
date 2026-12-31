using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Remote;
using PhotoViewer.Core.Remote.Ptp;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Camera;
using PhotoViewer.ViewModels.Main;
using PtpRemote;
using PtpRemote.Ptp;
using PtpRemote.Ptp.Recording;
using PtpRemote.Sdi;
using PtpRemote.Sdi.Contents;
using PtpRemote.Sdi.Discovery;
using PtpRemote.Sdi.Events;
using PtpRemote.Sdi.Session;
using PtpRemote.Transport;
using PtpRemote.Transport.Ssh;

namespace CoreContractCheck;

/// <summary>
/// M2 Sony 无线相机三层自动化验证：
/// 1）真实报文回放；2）模拟相机 PTP 传输全链路；3）真实样本跨介质身份与星级同步。
/// </summary>
internal static class PtpRemoteIntegrationChecks
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("M2 Sony 无线相机三层自动化验证");
        var workRoot = Path.Combine(root, "ptp-remote-m2");
        Directory.CreateDirectory(workRoot);
        try
        {
            await CheckLayer1RealCaptureReplayAsync(c, Path.Combine(workRoot, "layer1")).ConfigureAwait(false);
            await CheckLayer2PaginationAndMetadataAsync(c, Path.Combine(workRoot, "layer2-pagination")).ConfigureAwait(false);
            await CheckLayer2DownloadAndStreamAsync(c, Path.Combine(workRoot, "layer2-download")).ConfigureAwait(false);
            await CheckLayer2SshPolicyAsync(c, Path.Combine(workRoot, "layer2-ssh")).ConfigureAwait(false);
            await CheckLayer2FaultAndLifecycleAsync(c, Path.Combine(workRoot, "layer2-lifecycle")).ConfigureAwait(false);
            await CheckLayer2CameraViewModelAsync(c, Path.Combine(workRoot, "layer2-vm")).ConfigureAwait(false);
            await CheckLayer3RealFixtureIdentityAndSyncAsync(c, Path.Combine(workRoot, "layer3")).ConfigureAwait(false);
        }
        finally
        {
            ApplicationActivityGate.SetActive(true);
        }
    }

    // ------------------------------------------------------------ 层 1：真实报文回放

    private static async Task CheckLayer1RealCaptureReplayAsync(Checks c, string root)
    {
        c.Section("M2-1 真实报文回放（RealCameraMode2.ptpcap）");
        Directory.CreateDirectory(root);
        string? capturePath = FindRealCameraCapturePath();
        if (capturePath is null)
        {
            c.Fail("定位 RealCameraMode2.ptpcap", "未在上级/PtpRemote 测试夹具中找到 RealCameraMode2.ptpcap");
            return;
        }

        IReadOnlyList<PtpWireCaptureRecord> records = PtpWireCaptureReader.ReadAll(capturePath);
        List<ReplayExchange> exchanges = ParseReplayExchanges(records);
        c.Equal("真实捕获解析出完整握手与内容交换序列", 10, exchanges.Count);

        // 未修改捕获：验证真实握手、卡槽日期缓存、HIF+ARW 逻辑分组与全零序列号身份回退。
        {
            var store = new SavedCameraStore(Path.Combine(root, "store-1"));
            var replay = new ReplayPtpTransport(exchanges, patchFirstRatingToMinusOne: false);
            var clientFactory = CreateReplayClientFactory(replay, out ReplayPtpTransport replayRef);
            using var service = new PtpCameraConnectionService(
                savedCameraStore: store,
                clientFactory: clientFactory);
            var profile = new SavedCameraProfile(
                "layer1-profile",
                CameraBrand.Sony,
                "Real Camera",
                string.Empty,
                string.Empty,
                "127.0.0.1",
                RequiresSsh: false);
            CameraConnectionInfo info = await service.ConnectAsync(profile)
                .WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("真实捕获握手得到 ILCE-6700", "ILCE-6700", info.ModelName);
            c.Equal("真实捕获全零序列号保留原值", "00000000", info.SerialNumber);

            IReadOnlyList<CameraSlotInfo> slots = await service.GetSlotsAsync()
                .WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("真实捕获仅探测到单卡槽", 1, slots.Count);
            c.Equal("真实捕获卡槽 1 有 11 个日期桶", 11, slots[0].DateBuckets.Count);
            int dateRequestsBefore = replayRef.CountOperation((ushort)SdiOperationCode.GetCapturedDateList);
            IReadOnlyList<CameraDateBucket> cachedBuckets = await service.GetDateBucketsAsync(1)
                .WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("日期桶复用卡槽探测缓存", dateRequestsBefore,
                replayRef.CountOperation((ushort)SdiOperationCode.GetCapturedDateList));
            c.Equal("缓存日期桶数量一致", 11, cachedBuckets.Count);

            IFolderRef folder = await service.OpenFolderAsync(1, dateBucket: null)
                .WaitAsync(DefaultTimeout).ConfigureAwait(false);
            var items = new List<IStorageItemRef>();
            await foreach (IStorageItemRef item in folder.GetItemsAsync().WithCancellation(CancellationToken.None))
                items.Add(item);
            c.Equal("真实捕获枚举出 HIF + ARW 两个文件", 2, items.Count);
            IFileRef hif = items.OfType<IFileRef>().Single(file => file.Name == "TEST0001.HIF");
            IFileRef arw = items.OfType<IFileRef>().Single(file => file.Name == "TEST0001.ARW");
            c.True("真实捕获文件均为 PTP 适配引用",
                hif is PtpCameraFileRef && arw is PtpCameraFileRef);
            c.True("真实捕获全零序列号回退档案 ID",
                !hif.StorageId.Value.Contains("00000000", StringComparison.Ordinal)
                && !arw.StorageId.Value.Contains("00000000", StringComparison.Ordinal)
                && hif.StorageId.Value.StartsWith("sony-ptp:layer1-profile/", StringComparison.Ordinal)
                && arw.StorageId.Value.StartsWith("sony-ptp:layer1-profile/", StringComparison.Ordinal));
            c.True("同内容不同 FileId 的存储身份不碰撞", hif.StorageId != arw.StorageId);
            c.True("HIF 与 ARW 逻辑分组键一致",
                hif is ILogicalPhotoGroupProvider hifGroup
                && arw is ILogicalPhotoGroupProvider arwGroup
                && !string.IsNullOrEmpty(hifGroup.TryGetLogicalPhotoGroupKey())
                && hifGroup.TryGetLogicalPhotoGroupKey() == arwGroup.TryGetLogicalPhotoGroupKey());
            c.Equal("同内容 HIF+ARW 聚合为一组", 1, BuildGroups([hif, arw]).Count);
            c.Equal("聚合组包含 HIF 与 ARW", 2, BuildGroups([hif, arw])[0].Files.Count);
            PrefetchedPhotoMetadata? metadata = (hif as IPrefetchedMetadataProvider)?.TryGetPrefetchedMetadata();
            c.True("真实捕获 Rating 0 映射为 PrefetchedRating(0)",
                metadata?.ProtocolRating == new PrefetchedRating(0));
            c.Equal("真实捕获 PixelSize 来自 ImageParam", new PhotoPixelSize(6192, 4128), metadata?.PixelSize);
            c.True("真实捕获协议不填单张机身字段",
                metadata is { CameraMake: null, CameraModel: null, CameraSerial: null });
            c.True("真实捕获非零 UMID 填 ProtocolUniqueId",
                !string.IsNullOrEmpty(metadata?.ProtocolUniqueId)
                && metadata!.ProtocolUniqueId == metadata.ProtocolUniqueId!.ToLowerInvariant());
            c.Equal("真实捕获文件存储修订绑定 DataTime",
                "dt:1700000000000", hif.TryGetEnumeratedBasicProperties()?.Revision?.Version);
            service.Dispose();
        }

        // 将回放内容列表的 Rating 改为 -1：验证映射为 Missing 而非 Rejected。
        {
            var store = new SavedCameraStore(Path.Combine(root, "store-2"));
            ReplayPtpTransport replay = new(exchanges, patchFirstRatingToMinusOne: true);
            var clientFactory = CreateReplayClientFactory(replay, out _);
            using var service = new PtpCameraConnectionService(
                savedCameraStore: store,
                clientFactory: clientFactory);
            var profile = new SavedCameraProfile(
                "layer1-profile-minus1",
                CameraBrand.Sony,
                "Real Camera",
                string.Empty,
                string.Empty,
                "127.0.0.1",
                RequiresSsh: false);
            await service.ConnectAsync(profile).WaitAsync(DefaultTimeout).ConfigureAwait(false);
            IFolderRef folder = await service.OpenFolderAsync(1, null).WaitAsync(DefaultTimeout).ConfigureAwait(false);
            var files = new List<IFileRef>();
            await foreach (IStorageItemRef item in folder.GetItemsAsync())
            {
                if (item is IFileRef file) files.Add(file);
            }

            IFileRef hif = files.Single(file => file.Name == "TEST0001.HIF");
            PrefetchedPhotoMetadata? metadata = (hif as IPrefetchedMetadataProvider)?.TryGetPrefetchedMetadata();
            c.True("Sony Rating == -1 映射为 null（Missing）", metadata?.ProtocolRating is null);
            ExifData? exif = await ExifLoader.LoadExifDataAsync(hif).ConfigureAwait(false);
            c.Equal("Rating == -1 在协议来源中为 Missing",
                XmpRatingState.Missing, exif?.EmbeddedRating?.State);
            c.True("Rating == -1 不映射为 Rejected",
                exif?.EmbeddedRating?.State != XmpRatingState.Rejected);
        }
    }

    private static Func<SdiConnectionRequest, SdiCameraClient> CreateReplayClientFactory(
        ReplayPtpTransport replay,
        out ReplayPtpTransport transport)
    {
        transport = replay;
        return _ => new SdiCameraClient(
            token =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(new SdiTransportLease(replay));
            },
            new SdiSessionOptions
            {
                SessionId = 1,
                Mode = PtpSessionMode.RemoteControlWithTransfer,
                InitiatorVersion = 0x012C,
                EnableExtendedCodeRange = true,
                ExtDeviceInfoRetryDelay = TimeSpan.Zero,
                ProbeStandardDeviceInfo = true,
                FetchDidViaProtocolIfMissing = true,
                AllowModeFallback = false,
            },
            new SdiCameraClientOptions
            {
                StateSyncInterval = TimeSpan.FromHours(1),
                EnableAutomaticReconnect = false,
                SynchronizePropertiesOnConnect = false,
            });
    }

    private static string? FindRealCameraCapturePath()
    {
        string? explicitRoot = Environment.GetEnvironmentVariable("PtpRemoteRoot");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            candidates.Add(Path.Combine(explicitRoot, "tests", "PtpRemote.Tests", "Fixtures", "RealCameraMode2.ptpcap"));

        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            candidates.Add(Path.GetFullPath(Path.Combine(
                repoRoot, "..", "PtpRemote", "tests", "PtpRemote.Tests", "Fixtures", "RealCameraMode2.ptpcap")));
            candidates.Add(Path.GetFullPath(Path.Combine(
                repoRoot, "..", "..", "PtpRemote", "tests", "PtpRemote.Tests", "Fixtures", "RealCameraMode2.ptpcap")));
        }

        candidates.Add(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "PtpRemote", "tests", "PtpRemote.Tests", "Fixtures", "RealCameraMode2.ptpcap")));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PhotoViewer", "PhotoViewer.csproj")))
                return directory.FullName;
        }

        return File.Exists(Path.Combine("PhotoViewer", "PhotoViewer.csproj"))
            ? Path.GetFullPath(".")
            : null;
    }

    private static List<ReplayExchange> ParseReplayExchanges(IReadOnlyList<PtpWireCaptureRecord> records)
    {
        var commandRecords = records.Where(record => record.Channel == PtpChannelKind.Command).ToList();
        var exchanges = new List<ReplayExchange>();
        int index = 0;
        while (index < commandRecords.Count)
        {
            PtpWireCaptureRecord record = commandRecords[index];
            if (record.Direction != PtpPacketDirection.Outbound) { index++; continue; }
            PtpIpPacketType packetType = ReadPacketType(record.RawFrame);
            if (packetType != PtpIpPacketType.OperationRequest) { index++; continue; }
            ushort operationCode = BinaryPrimitives.ReadUInt16LittleEndian(record.RawFrame.AsSpan(12));
            int parameterCount = Math.Max(0, (record.RawFrame.Length - 18) / 4);
            var requestParameters = new uint[parameterCount];
            for (int i = 0; i < parameterCount; i++)
                requestParameters[i] = BinaryPrimitives.ReadUInt32LittleEndian(record.RawFrame.AsSpan(18 + i * 4));
            index++;

            var data = new MemoryStream();
            ushort responseCode = 0;
            uint[] responseParameters = [];
            while (index < commandRecords.Count)
            {
                PtpWireCaptureRecord inbound = commandRecords[index];
                if (inbound.Direction != PtpPacketDirection.Inbound) break;
                PtpIpPacketType inboundType = ReadPacketType(inbound.RawFrame);
                if (inboundType is PtpIpPacketType.Data or PtpIpPacketType.EndData)
                {
                    data.Write(inbound.RawFrame, 12, inbound.RawFrame.Length - 12);
                }
                else if (inboundType == PtpIpPacketType.OperationResponse)
                {
                    responseCode = BinaryPrimitives.ReadUInt16LittleEndian(inbound.RawFrame.AsSpan(8));
                    int count = Math.Max(0, (inbound.RawFrame.Length - 14) / 4);
                    responseParameters = new uint[count];
                    for (int i = 0; i < count; i++)
                        responseParameters[i] = BinaryPrimitives.ReadUInt32LittleEndian(inbound.RawFrame.AsSpan(14 + i * 4));
                    index++;
                    break;
                }

                index++;
            }

            exchanges.Add(new ReplayExchange(
                operationCode,
                requestParameters,
                responseCode,
                responseParameters,
                data.ToArray()));
        }

        return exchanges;
    }

    private static PtpIpPacketType ReadPacketType(byte[] rawFrame)
        => (PtpIpPacketType)BinaryPrimitives.ReadUInt32LittleEndian(rawFrame.AsSpan(4));

    private sealed record ReplayExchange(
        ushort OperationCode,
        uint[] RequestParameters,
        ushort ResponseCode,
        uint[] ResponseParameters,
        byte[] InboundData);

    /// <summary>本地内存回放传输：按序应答捕获中的真实协议帧，不建立任何 socket。</summary>
    private sealed class ReplayPtpTransport : IPtpTransport
    {
        private readonly object _gate = new();
        private readonly List<ReplayExchange> _exchanges;
        private readonly bool _patchFirstRatingToMinusOne;
        private readonly Channel<PtpEventPacket> _events = Channel.CreateUnbounded<PtpEventPacket>();
        private readonly List<ushort> _operations = [];
        private int _next;
        private int _connected = 1;
        private int _disposed;

        public ReplayPtpTransport(IReadOnlyList<ReplayExchange> exchanges, bool patchFirstRatingToMinusOne)
        {
            _exchanges = exchanges.ToList();
            _patchFirstRatingToMinusOne = patchFirstRatingToMinusOne;
        }

        public bool IsConnected => Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _disposed) == 0;

        public int CountOperation(ushort operationCode)
        {
            lock (_gate) return _operations.Count(code => code == operationCode);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _connected, 1);
            return ValueTask.CompletedTask;
        }

        public ValueTask<PtpOperationResponse> ExecuteAsync(
            PtpOperationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReplayExchange exchange;
            lock (_gate)
            {
                if (_next >= _exchanges.Count)
                    throw new InvalidOperationException($"回放捕获已耗尽，收到未记录的操作 0x{request.OperationCode:X4}");
                exchange = _exchanges[_next];
                if (exchange.OperationCode != request.OperationCode)
                {
                    // 单槽真实捕获只记录了一次 0x923B；槽位探测的第二个槽位按相机语义返回不可用。
                    if (request.OperationCode == (ushort)SdiOperationCode.GetCapturedDateList)
                        return ValueTask.FromResult(new PtpOperationResponse(
                            (ushort)PtpResponseCode.InvalidStorageId, 1, [], []));
                    throw new InvalidOperationException(
                        $"回放顺序不符：期望 0x{exchange.OperationCode:X4}，实际 0x{request.OperationCode:X4}");
                }

                _next++;
                _operations.Add(request.OperationCode);
            }

            byte[] inbound = exchange.InboundData;
            if (_patchFirstRatingToMinusOne && request.OperationCode == (ushort)SdiOperationCode.GetContentInfoList)
            {
                inbound = inbound.ToArray();
                // ContentInfoList 头部 148 字节；首条 ContentInfo 的 Rating 偏移 60 字节。
                BinaryPrimitives.WriteInt32LittleEndian(inbound.AsSpan(148 + 60), -1);
            }

            return ValueTask.FromResult(new PtpOperationResponse(
                exchange.ResponseCode,
                1,
                exchange.ResponseParameters,
                inbound));
        }

        public ValueTask<PtpOperationResponse[]> ExecuteBatchAsync(
            ReadOnlyMemory<PtpOperationRequest> requests,
            CancellationToken cancellationToken = default)
        {
            if (requests.IsEmpty) throw new ArgumentException("empty batch", nameof(requests));
            var responses = new PtpOperationResponse[requests.Length];
            for (int i = 0; i < requests.Length; i++)
            {
                PtpOperationResponse response = ExecuteAsync(requests.Span[i], cancellationToken).GetAwaiter().GetResult();
                responses[i] = response;
                if (!response.IsOk) return ValueTask.FromResult(responses[..(i + 1)]);
            }

            return ValueTask.FromResult(responses);
        }

        public async IAsyncEnumerable<PtpEventPacket> ReadEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (PtpEventPacket packet in _events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return packet;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref _connected, 0);
                _events.Writer.TryComplete();
            }

            return ValueTask.CompletedTask;
        }
    }

    // ------------------------------------------------------------ 层 2：模拟相机分页与元数据

    private static async Task CheckLayer2PaginationAndMetadataAsync(Checks c, string root)
    {
        c.Section("M2-2 模拟相机分页、日期区间、逻辑分组与评级映射");
        Directory.CreateDirectory(root);

        // (a) 槽位探测顺带缓存日期桶 + 多页 all photos 分页 + 每页 DatabaseInfo.DataTime 绑定。
        {
            var state = new FakeCameraState
            {
                SerialNumber = "SIM-SERIAL-0001",
                DataTimeStep = 1,
            };
            ulong day1 = WallClockMs(2025, 3, 10, 8, 0, 0);
            ulong day2 = WallClockMs(2025, 3, 11, 9, 0, 0);
            state.CapturedDates[1] = [day1, day2];
            for (int i = 0; i < 205; i++)
            {
                ulong time = (i < 120 ? day1 : day2) + (ulong)i * 1000UL;
                state.AddContent(1, MakeContent(
                    contentId: (uint)(1000 + i),
                    dirNumber: 100,
                    fileNumber: (uint)(i + 1),
                    localTimeMs: time,
                    utcTimeMs: time,
                    rating: 0,
                    MakeFile((ushort)(i + 1), $"/DCIM/100MSDCF/DSC{i:D5}.JPG", ContentFileFormat.Jpeg, (ulong)(1000 + i),
                        FilledBytes(32, (byte)(i + 1)), new ContentImageParam(6000, 4000))));
            }

            using var harness = CameraHarness.Create(Path.Combine(root, "paging"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IReadOnlyList<CameraSlotInfo> slots = await harness.Service.GetSlotsAsync().WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("单槽相机探测到 1 个卡槽", 1, slots.Count);
            c.Equal("卡槽 1 缓存两个日期桶", 2, slots[0].DateBuckets.Count);
            int dateListRequests = harness.TransportFor(0).CountOperation((ushort)SdiOperationCode.GetCapturedDateList);
            c.Equal("槽位探测对 1 与 2 各发一次 0x923B", 2, dateListRequests);
            _ = await harness.Service.GetDateBucketsAsync(1).ConfigureAwait(false);
            c.Equal("GetDateBucketsAsync 复用探测缓存", dateListRequests,
                harness.TransportFor(0).CountOperation((ushort)SdiOperationCode.GetCapturedDateList));

            IFolderRef allFolder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            var allFiles = new List<IFileRef>();
            await foreach (IStorageItemRef item in allFolder.GetItemsAsync())
            {
                if (item is IFileRef file) allFiles.Add(file);
            }

            c.Equal("全部照片跨页枚举 205 个文件", 205, allFiles.Count);
            var contentRequests = harness.TransportFor(0)
                .RequestsOf((ushort)SdiOperationCode.GetContentInfoList);
            c.Equal("205 条内容分两页请求", 2, contentRequests.Length);
            c.True("每页请求显式 useLocalTime=true",
                contentRequests.All(request => (request.Parameters[4] & 1u) == 1u));
            c.Equal("全部照片从最早日期桶开始",
                (uint)(day1 & 0xFFFFFFFF), contentRequests[0].Parameters[0]);
            c.Equal("全部照片请求高位时间", (uint)(day1 >> 32), contentRequests[0].Parameters[1]);
            c.Equal("第一页文件修订绑定第一页 DataTime",
                "dt:" + state.BaseDataTime.ToString(CultureInfo.InvariantCulture),
                allFiles[0].TryGetEnumeratedBasicProperties()?.Revision?.Version);
            c.Equal("第二页文件修订绑定第二页 DataTime",
                "dt:" + (state.BaseDataTime + 1).ToString(CultureInfo.InvariantCulture),
                allFiles[^1].TryGetEnumeratedBasicProperties()?.Revision?.Version);
            c.True("文件 StorageId 使用介质短摘要",
                allFiles[0].StorageId.Value.StartsWith("sony-ptp:SIM-SERIAL-0001/", StringComparison.Ordinal)
                && !allFiles[0].StorageId.Value.Contains("s1/", StringComparison.Ordinal));
        }

        // (b) 单日半开区间 [dayStart, nextDayStart)，翻页到越界页后停止且不继续请求下一页。
        {
            var state = new FakeCameraState { SerialNumber = "SIM-SERIAL-0002" };
            ulong bucketStart = WallClockMs(2025, 4, 2, 8, 0, 0);
            ulong nextDayStart = WallClockMs(2025, 4, 3, 0, 0, 0);
            state.CapturedDates[1] = [bucketStart];
            const int day1Count = 398;
            for (int i = 0; i < day1Count; i++)
            {
                ulong time = bucketStart + (ulong)i * 1000UL;
                state.AddContent(1, MakeContent(
                    2000u + (uint)i, 100, (uint)(i + 1), time, time, 0,
                    MakeFile(1, $"/DCIM/100MSDCF/DSC{i:D5}.JPG", ContentFileFormat.Jpeg, 1000,
                        FilledBytes(32, (byte)(i + 1)), new ContentImageParam(1000, 1000))));
            }

            for (int i = 0; i < 250; i++)
            {
                ulong time = nextDayStart + (ulong)i * 1000UL;
                state.AddContent(1, MakeContent(
                    3000u + (uint)i, 101, (uint)(i + 1), time, time, 0,
                    MakeFile(1, $"/DCIM/101MSDCF/DSC{i:D5}.JPG", ContentFileFormat.Jpeg, 1000,
                        FilledBytes(32, (byte)(i + 1)), new ContentImageParam(1000, 1000))));
            }

            using var harness = CameraHarness.Create(Path.Combine(root, "single-day"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IReadOnlyList<CameraSlotInfo> slots = await harness.Service.GetSlotsAsync().ConfigureAwait(false);
            CameraDateBucket bucket = slots[0].DateBuckets.Single();
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, bucket).ConfigureAwait(false);
            var files = new List<IFileRef>();
            await foreach (IStorageItemRef item in folder.GetItemsAsync())
            {
                if (item is IFileRef file) files.Add(file);
            }

            c.Equal("单日半开区间只返回当日 398 个文件", day1Count, files.Count);
            c.True("单日结果不含次日 00:00:00 边界内容",
                files.All(file =>
                    ((PtpCameraFileRef)file).Descriptor.Content.CreationDateTimeLocalTime < nextDayStart));
            var contentRequests = harness.TransportFor(0)
                .RequestsOf((ushort)SdiOperationCode.GetContentInfoList);
            c.Equal("越过上界后停止翻页（共两页请求）", 2, contentRequests.Length);
            c.Equal("单日下界取日期桶原值",
                (uint)(bucketStart & 0xFFFFFFFF), contentRequests[0].Parameters[0]);
            c.True("单日翻页同样显式 useLocalTime=true",
                contentRequests.All(request => (request.Parameters[4] & 1u) == 1u));
        }

        // (c) 预取元数据映射、逻辑分组键与全零 UMID/序列号安全回退。
        {
            var state = new FakeCameraState { SerialNumber = "00000000" };
            ulong time = WallClockMs(2025, 5, 1, 12, 30, 0);
            ulong utc = time - 8 * 3600 * 1000UL;
            state.CapturedDates[1] = [time];
            ContentInfo contentMinusOne = MakeContent(
                1, 100, 1, time, utc, -1,
                MakeFile(3, "/DCIM/100MSDCF/DSC00001.HIF", ContentFileFormat.Heif, 100,
                    FilledBytes(32, 0x31), new ContentImageParam(6000, 4000)),
                MakeFile(2, "/DCIM/100MSDCF/DSC00001.ARW", ContentFileFormat.Raw, 200,
                    FilledBytes(32, 0x32), new ContentImageParam(6000, 4000)));
            ContentInfo contentSameNameOtherDir = MakeContent(
                2, 101, 1, time + 1000, utc + 1000, 0,
                MakeFile(3, "/DCIM/101MSDCF/DSC00001.HIF", ContentFileFormat.Heif, 100,
                    FilledBytes(32, 0x41), new ContentImageParam(6000, 4000)),
                MakeFile(2, "/DCIM/101MSDCF/DSC00001.ARW", ContentFileFormat.Raw, 200,
                    FilledBytes(32, 0x42), new ContentImageParam(6000, 4000)));
            ContentInfo contentZeroUmid = MakeContent(
                3, 100, 2, time + 2000, utc + 2000, 5,
                MakeFile(1, "/DCIM/100MSDCF/DSC00002.JPG", ContentFileFormat.Jpeg, 50,
                    new byte[32], new ContentImageParam(1200, 800)),
                MakeFile(2, "/DCIM/101MSDCF/DSC00002.JPG", ContentFileFormat.Jpeg, 50,
                    new byte[32], new ContentImageParam(1200, 800)));
            state.AddContent(1, contentMinusOne);
            state.AddContent(1, contentSameNameOtherDir);
            state.AddContent(1, contentZeroUmid);

            using var harness = CameraHarness.Create(Path.Combine(root, "identity"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            var files = new List<IFileRef>();
            await foreach (IStorageItemRef item in folder.GetItemsAsync())
            {
                if (item is IFileRef file) files.Add(file);
            }

            c.Equal("三个内容条目共 6 个文件", 6, files.Count);
            IFileRef hif100 = files.Single(file => file.Name == "DSC00001.HIF"
                && file is PtpCameraFileRef left && ((PtpCameraFileRef)left).Descriptor.Content.DirNumber == 100);
            IFileRef arw100 = files.Single(file => file.Name == "DSC00001.ARW"
                && file is PtpCameraFileRef left && ((PtpCameraFileRef)left).Descriptor.Content.DirNumber == 100);
            IFileRef hif101 = files.Single(file => file.Name == "DSC00001.HIF"
                && file is PtpCameraFileRef left && ((PtpCameraFileRef)left).Descriptor.Content.DirNumber == 101);
            IFileRef arw101 = files.Single(file => file.Name == "DSC00001.ARW"
                && file is PtpCameraFileRef left && ((PtpCameraFileRef)left).Descriptor.Content.DirNumber == 101);
            IFileRef zero1 = files.Single(file => file.Name == "DSC00002.JPG"
                && ((PtpCameraFileRef)file).Descriptor.File.FileId == 1);
            IFileRef zero2 = files.Single(file => file.Name == "DSC00002.JPG"
                && ((PtpCameraFileRef)file).Descriptor.File.FileId == 2);

            c.True("全零序列号回退档案 ID", files.All(file =>
                !file.StorageId.Value.Contains("00000000", StringComparison.Ordinal)
                && file.StorageId.Value.StartsWith("sony-ptp:", StringComparison.Ordinal)));
            c.True("全零 UMID 文件仍按目录/内容/文件区分不碰撞",
                zero1.StorageId != zero2.StorageId && zero1.StorageId != arw100.StorageId);
            c.Equal("同内容 HIF 与 ARW 逻辑分组键一致",
                ((ILogicalPhotoGroupProvider)hif100).TryGetLogicalPhotoGroupKey(),
                ((ILogicalPhotoGroupProvider)arw100).TryGetLogicalPhotoGroupKey());
            c.True("不同目录同文件名逻辑分组键不同",
                ((ILogicalPhotoGroupProvider)hif100).TryGetLogicalPhotoGroupKey()
                != ((ILogicalPhotoGroupProvider)hif101).TryGetLogicalPhotoGroupKey());

            IReadOnlyList<PhotoGroup> groups = BuildGroups(files);
            c.Equal("同卡不同目录同名文件不误合并（3 组：两目录各一组 + 全零 UMID 组）", 3, groups.Count);
            var group100 = groups.Single(group => group.Files.Any(file => file.File.StorageId == hif100.StorageId));
            var group101 = groups.Single(group => group.Files.Any(file => file.File.StorageId == hif101.StorageId));
            c.Equal("100MSDCF 的 HIF+ARW 成对合并", 2, group100.Files.Count);
            c.Equal("101MSDCF 的 HIF+ARW 成对合并", 2, group101.Files.Count);
            c.True("两目录组互不合并", !ReferenceEquals(group100, group101));

            PrefetchedPhotoMetadata? hifMeta = ((IPrefetchedMetadataProvider)hif100).TryGetPrefetchedMetadata();
            c.Equal("墙钟字面量取 CreationDateTimeLocalTime",
                new DateTime(2025, 5, 1, 12, 30, 0, DateTimeKind.Unspecified),
                hifMeta?.CaptureWallTime);
            c.Equal("UTC 与 Local 有效时计算 +08:00 时区偏移",
                TimeSpan.FromHours(8), hifMeta?.CaptureTzOffset);
            c.Equal("PixelSize 取 ImageParam", new PhotoPixelSize(6000, 4000), hifMeta?.PixelSize);
            c.True("协议元数据不填单张机身字段",
                hifMeta is { CameraMake: null, CameraModel: null, CameraSerial: null });
            c.Equal("非零 UMID 输出小写十六进制",
                Convert.ToHexString(FilledBytes(32, 0x31)).ToLowerInvariant(),
                hifMeta?.ProtocolUniqueId);
            c.True("Rating == -1 映射为 null（Missing）", hifMeta?.ProtocolRating is null);
            PrefetchedPhotoMetadata? ratingZeroMeta =
                ((IPrefetchedMetadataProvider)hif101).TryGetPrefetchedMetadata();
            c.True("Rating == 0 映射为 PrefetchedRating(0)",
                ratingZeroMeta?.ProtocolRating == new PrefetchedRating(0));
            PrefetchedPhotoMetadata? ratingFiveMeta =
                ((IPrefetchedMetadataProvider)zero1).TryGetPrefetchedMetadata();
            c.True("Rating == 5 映射为 PrefetchedRating(5)",
                ratingFiveMeta?.ProtocolRating == new PrefetchedRating(5));
            c.True("全零 UMID 不填 ProtocolUniqueId", ratingFiveMeta?.ProtocolUniqueId is null);
            StorageItemBasicProperties? basic = hif100.TryGetEnumeratedBasicProperties();
            c.Equal("枚举基本属性大小取 FileSize", (ulong)100, basic?.Size);
            c.Equal("枚举基本属性修订版本绑定 DataTime",
                "dt:" + state.BaseDataTime.ToString(CultureInfo.InvariantCulture), basic?.Revision?.Version);
            c.True("枚举基本属性携带相机修改时间", basic?.DateModified is not null);

            ExifData? minusOneExif = await ExifLoader.LoadExifDataAsync(hif100).ConfigureAwait(false);
            c.Equal("Rating -1 预取摘要为 Missing", XmpRatingState.Missing, minusOneExif?.EmbeddedRating?.State);
        }
    }

    // ------------------------------------------------------------ 层 2：下载、续传与只读流

    private static async Task CheckLayer2DownloadAndStreamAsync(Checks c, string root)
    {
        c.Section("M2-3 模拟相机分块下载、断点续传、只读流与重下边界");
        Directory.CreateDirectory(root);
        byte[] payload = BuildPatternBytes(5 * 1024 * 1024 + 123);
        ulong baseTime = WallClockMs(2025, 6, 1, 10, 0, 0);

        FakeCameraState CreateState(byte[] umid, bool includeRegenerate, ulong regenerateTime)
        {
            var state = new FakeCameraState { SerialNumber = "SIM-DOWNLOAD-001" };
            state.CapturedDates[1] = [baseTime];
            state.BaseDataTime = baseTime;
            if (includeRegenerate) state.RegenerateTimes[1] = regenerateTime;
            state.AddContent(1, MakeContent(
                10, 100, 1, baseTime, baseTime, 3,
                MakeFile(1, "/DCIM/100MSDCF/DSC00010.ARW", ContentFileFormat.Raw, (ulong)payload.Length,
                    umid, new ContentImageParam(6000, 4000))));
            state.Files[(1, 10, 1)] = payload;
            state.Compressed[(1, 10, 1, SdiCompressedDataType.Thumbnail)] = [0xFF, 0xD8, 0x01, 0xFF, 0xD9];
            state.Compressed[(1, 10, 1, SdiCompressedDataType.Screennail)] = [0xFF, 0xD8, 0x02, 0x03, 0xFF, 0xD9];
            return state;
        }

        // (a) PtpContentReadStream 按需拉取任意 64 位偏移，不触发整文件下载。
        {
            var state = CreateState(FilledBytes(32, 0x5A), includeRegenerate: true, regenerateTime: baseTime);
            using var harness = CameraHarness.Create(Path.Combine(root, "stream"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            IFileRef file = await FirstFileAsync(folder).ConfigureAwait(false);
            await using Stream stream = await file.OpenReadAsync().ConfigureAwait(false);
            c.True("PtpContentReadStream 可读可寻址", stream.CanRead && stream.CanSeek && !stream.CanWrite);
            c.Equal("PtpContentReadStream 长度等于 FileSize", (long)payload.Length, stream.Length);
            long offset = 2L * 1024 * 1024 + 321;
            stream.Position = offset;
            byte[] buffer = new byte[256];
            int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            c.Equal("按任意 64 位偏移读取完整字节数", buffer.Length, read);
            c.Bytes("高偏移读取内容正确", payload.AsSpan((int)offset, buffer.Length).ToArray(), buffer);
            var chunkRequests = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData);
            c.Equal("小范围读取仅按需发起一次 0x923D", 1, chunkRequests.Length);
            ulong requestOffset = chunkRequests[0].Parameters[2]
                | ((ulong)chunkRequests[0].Parameters[3] << 32);
            c.Equal("0x923D 请求偏移等于查询位置", (ulong)offset, requestOffset);
            c.True("0x923D 块大小不超过 2 MiB", (chunkRequests[0].Parameters[4] & 0x7FFF_FFFFu) <= 2u * 1024 * 1024);

            Stream? thumbnail = await ((IEmbeddedThumbnailProvider)file)
                .OpenThumbnailStreamAsync(EmbeddedThumbnailTier.ListThumb).ConfigureAwait(false);
            c.True("内嵌列表缩略流来自 0x923E", thumbnail is not null);
            if (thumbnail is not null)
            {
                using (thumbnail)
                {
                    using var ms = new MemoryStream();
                    await thumbnail.CopyToAsync(ms).ConfigureAwait(false);
                    c.Bytes("缩略流字节与协议响应一致", [0xFF, 0xD8, 0x01, 0xFF, 0xD9], ms.ToArray());
                }
            }
        }

        // (b) 取消后断点续传：.part + .journal 保留在暂存工作区，第二次从已提交偏移继续。
        {
            var state = CreateState(FilledBytes(32, 0x5B), includeRegenerate: true, regenerateTime: baseTime);
            var cacheDir = Path.Combine(root, "resume-cache");
            using var cache = new MaterializedFileCache(cacheDir, capacityBytes: 32L * 1024 * 1024);
            using var harness = CameraHarness.Create(Path.Combine(root, "resume"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFileRef file = await FirstFileAsync(
                await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false)).ConfigureAwait(false);
            using var cancel = new CancellationTokenSource();
            var firstChunkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.ChunkHook = (_, _) => { };
            state.ChunkGate = releaseFirstChunk.Task;
            state.ChunkEntered = firstChunkEntered;

            Task<IMaterializedFile> firstAttempt = cache.MaterializeAsync(file, cancel.Token);
            await firstChunkEntered.Task.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            cancel.Cancel();
            releaseFirstChunk.TrySetResult();
            bool canceled = false;
            try
            {
                using IMaterializedFile ignored = await firstAttempt.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            c.True("首次物化下载被取消", canceled);
            string? stagingPartial = await WaitForStagingPartialAsync(cacheDir, 1L * 1024 * 1024).ConfigureAwait(false);
            c.True("取消后保留 1 MiB 断点半包", stagingPartial is not null,
                string.Join(",", Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories)));
            c.True("首次下载只提交了首个 1 MiB 块",
                harness.TransportFor(0).CountOperation((ushort)SdiOperationCode.GetContentData) == 1);

            state.ChunkGate = null;
            int resumeStartRequestIndex = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData).Length;
            using (IMaterializedFile materialized = await cache.MaterializeAsync(file).WaitAsync(DefaultTimeout).ConfigureAwait(false))
            {
                c.Bytes("续传完成内容逐字节一致", payload, await File.ReadAllBytesAsync(materialized.LocalPath).ConfigureAwait(false));
                c.True("租约大小等于原文件大小", materialized.Size == payload.Length);
            }

            var allChunkRequests = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData);
            c.True("续传发起后续分块请求", allChunkRequests.Length > resumeStartRequestIndex);
            ulong resumedOffset = allChunkRequests[resumeStartRequestIndex].Parameters[2]
                | ((ulong)allChunkRequests[resumeStartRequestIndex].Parameters[3] << 32);
            c.Equal("续传从 journal 已提交偏移（1 MiB）继续", 1UL * 1024 * 1024, resumedOffset);
        }

        // (c) ContentInfoListRegenerateTime 变更：丢弃半包从零重下。
        {
            var state = CreateState(FilledBytes(32, 0x5C), includeRegenerate: true, regenerateTime: baseTime);
            var cacheDir = Path.Combine(root, "regenerate-cache");
            using var cache = new MaterializedFileCache(cacheDir, capacityBytes: 32L * 1024 * 1024);
            using var harness = CameraHarness.Create(Path.Combine(root, "regenerate"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFileRef file = await FirstFileAsync(
                await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false)).ConfigureAwait(false);
            bool canceled = await CancelAfterFirstChunkAsync(state, cache, file, cancel =>
            {
                state.ChunkGate = null;
            }).ConfigureAwait(false);
            c.True("regenerate 场景首次下载取消", canceled);
            c.True("regenerate 场景保留半包",
                await WaitForStagingPartialAsync(cacheDir, 1L * 1024 * 1024).ConfigureAwait(false) is not null);

            state.RegenerateTimes[1] = baseTime + 50;
            await harness.LastClient!.RefreshPropertiesAsync().ConfigureAwait(false);
            int startIndex = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData).Length;
            using (IMaterializedFile materialized = await cache.MaterializeAsync(file).WaitAsync(DefaultTimeout).ConfigureAwait(false))
            {
                c.Bytes("regenerate 变更后重下内容完整", payload,
                    await File.ReadAllBytesAsync(materialized.LocalPath).ConfigureAwait(false));
            }

            var chunkRequests = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData);
            ulong restartOffset = chunkRequests[startIndex].Parameters[2]
                | ((ulong)chunkRequests[startIndex].Parameters[3] << 32);
            c.Equal("regenerate 变更后丢弃半包从零重下", 0UL, restartOffset);
        }

        // (d) 无 regenerate 属性：无法确认新鲜度时安全从零重下。
        {
            var state = CreateState(FilledBytes(32, 0x5D), includeRegenerate: false, regenerateTime: 0);
            var cacheDir = Path.Combine(root, "no-regenerate-cache");
            using var cache = new MaterializedFileCache(cacheDir, capacityBytes: 32L * 1024 * 1024);
            using var harness = CameraHarness.Create(Path.Combine(root, "no-regenerate"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFileRef file = await FirstFileAsync(
                await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false)).ConfigureAwait(false);
            bool canceled = await CancelAfterFirstChunkAsync(state, cache, file, cancel => { }).ConfigureAwait(false);
            c.True("无 regenerate 属性场景首次下载取消", canceled);
            int startIndex = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData).Length;
            using (IMaterializedFile materialized = await cache.MaterializeAsync(file).WaitAsync(DefaultTimeout).ConfigureAwait(false))
            {
                c.Bytes("无 regenerate 属性安全重下内容完整", payload,
                    await File.ReadAllBytesAsync(materialized.LocalPath).ConfigureAwait(false));
            }

            var chunkRequests = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData);
            ulong restartOffset = chunkRequests[startIndex].Parameters[2]
                | ((ulong)chunkRequests[startIndex].Parameters[3] << 32);
            c.Equal("无 regenerate 属性从零重下", 0UL, restartOffset);
        }

        // (e) 全零 UMID：关闭跨连接续传，直接写入暂存文件。
        {
            var state = CreateState(new byte[32], includeRegenerate: true, regenerateTime: baseTime);
            var cacheDir = Path.Combine(root, "zero-umid-cache");
            using var cache = new MaterializedFileCache(cacheDir, capacityBytes: 32L * 1024 * 1024);
            using var harness = CameraHarness.Create(Path.Combine(root, "zero-umid"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFileRef file = await FirstFileAsync(
                await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false)).ConfigureAwait(false);
            using (IMaterializedFile materialized = await cache.MaterializeAsync(file).WaitAsync(DefaultTimeout).ConfigureAwait(false))
            {
                c.Bytes("全零 UMID 文件直接下载完整", payload,
                    await File.ReadAllBytesAsync(materialized.LocalPath).ConfigureAwait(false));
            }

            var chunkRequests = harness.TransportFor(0).RequestsOf((ushort)SdiOperationCode.GetContentData);
            ulong firstOffset = chunkRequests[0].Parameters[2]
                | ((ulong)chunkRequests[0].Parameters[3] << 32);
            c.Equal("全零 UMID 首次下载从零写入", 0UL, firstOffset);
            c.True("全零 UMID 不生成断点 journal",
                !Directory.EnumerateFiles(cacheDir, "*.journal", SearchOption.AllDirectories).Any());
        }
    }

    private static async Task<bool> CancelAfterFirstChunkAsync(
        FakeCameraState state,
        MaterializedFileCache cache,
        IFileRef file,
        Action<CancellationTokenSource> onCancel)
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.ChunkEntered = entered;
        state.ChunkGate = release.Task;
        Task<IMaterializedFile> attempt = cache.MaterializeAsync(file, cancel.Token);
        await entered.Task.WaitAsync(DefaultTimeout).ConfigureAwait(false);
        cancel.Cancel();
        onCancel(cancel);
        release.TrySetResult();
        try
        {
            using IMaterializedFile ignored = await attempt.ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException)
        {
            state.ChunkEntered = null;
            state.ChunkGate = null;
            return true;
        }
    }

    private static async Task<string?> WaitForStagingPartialAsync(string cacheDir, long expectedLength)
    {
        var deadline = DateTime.UtcNow + DefaultTimeout;
        string staging = Path.Combine(cacheDir, ".staging");
        while (DateTime.UtcNow < deadline)
        {
            if (!Directory.Exists(staging))
            {
                await Task.Delay(20).ConfigureAwait(false);
                continue;
            }

            foreach (string path in Directory.EnumerateFiles(
                         staging, "*.part", SearchOption.AllDirectories))
            {
                try
                {
                    if (new FileInfo(path).Length >= expectedLength) return path;
                }
                catch (IOException)
                {
                }
            }

            await Task.Delay(20).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<IFileRef> FirstFileAsync(IFolderRef folder)
    {
        await foreach (IStorageItemRef item in folder.GetItemsAsync().ConfigureAwait(false))
        {
            if (item is IFileRef file) return file;
        }

        throw new InvalidOperationException("目录没有文件");
    }

    // ------------------------------------------------------------ 层 2：SSH 防降级与指纹质询

    private static async Task CheckLayer2SshPolicyAsync(Checks c, string root)
    {
        c.Section("M2-4 SSH 防降级、指纹匹配放行与变更阻断");
        Directory.CreateDirectory(root);

        // 已信任指纹（即使档案 RequiresSsh=false）强制 Require；匹配指纹自动放行。
        {
            var credentials = new MemoryCameraCredentialStore();
            await credentials.SaveHostKeySha256Async("ssh-profile", "fp-trusted").ConfigureAwait(false);
            await credentials.SaveSshCredentialsAsync("ssh-profile", new CameraSshCredentials("camera", "pw"))
                .ConfigureAwait(false);
            var state = new FakeCameraState { SerialNumber = "SSH-001", SshHostKeyFingerprint = "fp-trusted" };
            state.CapturedDates[1] = [WallClockMs(2025, 7, 1, 8, 0, 0)];
            var requests = new List<SdiConnectionRequest>();
            var states = new List<CameraConnectionState>();
            using var harness = CameraHarness.Create(
                Path.Combine(root, "trusted"), state, credentials, requests, simulateSsh: true);
            harness.Service.StateChanged += (_, args) => states.Add(args.Current);
            var profile = new SavedCameraProfile(
                "ssh-profile", CameraBrand.Sony, "SSH Camera", "ILCE-7CM2", "SSH-001", "192.168.122.1", RequiresSsh: false);
            await harness.Service.ConnectAsync(profile).WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("已信任 SSH 设备强制 SdiSshMode.Require", SdiSshMode.Require, requests[0].SshMode);
            c.True("已信任指纹匹配时自动放行不进入质询态",
                !states.Contains(CameraConnectionState.AwaitingHostKeyTrust)
                && !states.Contains(CameraConnectionState.AwaitingCredentials));
            c.True("SSH 会话标记为加密", harness.Service.CurrentConnection?.IsEncrypted == true);
            c.Equal("匹配指纹保持权威存储不变", "fp-trusted",
                await credentials.GetHostKeySha256Async("ssh-profile").ConfigureAwait(false));
            Guid guid1 = await harness.Store.GetOrCreateInitiatorGuidAsync().ConfigureAwait(false);
            Guid guid2 = await new SavedCameraStore(Path.Combine(root, "trusted"))
                .GetOrCreateInitiatorGuidAsync().ConfigureAwait(false);
            c.True("InitiatorGuid 跨实例稳定且非空", guid1 != Guid.Empty && guid1 == guid2);
            string savedText = await File.ReadAllTextAsync(harness.Store.FilePath).ConfigureAwait(false);
            c.True("saved-cameras.json 保存历史档案条目但不含密码与指纹",
                savedText.Contains("ssh-profile", StringComparison.Ordinal)
                && !savedText.Contains("pw", StringComparison.Ordinal)
                && !savedText.Contains("fp-trusted", StringComparison.Ordinal));
        }

        // RequiresSsh=true 且指纹未保存：进入 AwaitingHostKeyTrust，用户信任后写入指纹并继续。
        {
            var credentials = new MemoryCameraCredentialStore();
            await credentials.SaveSshCredentialsAsync("ssh-first", new CameraSshCredentials("camera", "pw"))
                .ConfigureAwait(false);
            var state = new FakeCameraState { SerialNumber = "SSH-002", SshHostKeyFingerprint = "SHA256:fp-first" };
            state.CapturedDates[1] = [WallClockMs(2025, 7, 1, 8, 0, 0)];
            var requests = new List<SdiConnectionRequest>();
            using var harness = CameraHarness.Create(
                Path.Combine(root, "first-trust"), state, credentials, requests, simulateSsh: true);
            var profile = new SavedCameraProfile(
                "ssh-first", CameraBrand.Sony, "SSH First", "ILCE-7CM2", "SSH-002", "192.168.122.1", RequiresSsh: true);
            Task<CameraConnectionInfo> connect = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingHostKeyTrust)
                .ConfigureAwait(false);
            c.Equal("RequiresSsh=true 强制 SdiSshMode.Require", SdiSshMode.Require, requests[0].SshMode);
            CameraHostKeyChallenge? challenge = harness.Service.PendingHostKeyChallenge;
            c.True("首次连接展示主机密钥质询且无已信任指纹",
                challenge is { TrustedSha256Fingerprint: null, MatchesTrusted: false, IsChanged: false });
            c.Equal("质询指纹规范化去除 SHA256: 前缀", "fp-first", challenge?.Sha256Fingerprint);
            await harness.Service.ResolveHostKeyChallengeAsync(trust: true).ConfigureAwait(false);
            CameraConnectionInfo info = await connect.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("信任后连接成功", CameraConnectionState.Connected, harness.Service.State);
            c.Equal("信任后写入权威指纹", "fp-first",
                await credentials.GetHostKeySha256Async("ssh-first").ConfigureAwait(false));
            c.True("信任后清除待确认质询", harness.Service.PendingHostKeyChallenge is null);
            c.Equal("信任后会话保持加密", "SSH-002", info.SerialNumber);
        }

        // 指纹变更：进入质询且 IsChanged=true；拒绝阻断连接，权威指纹不被覆盖。
        {
            var credentials = new MemoryCameraCredentialStore();
            await credentials.SaveHostKeySha256Async("ssh-changed", "fp-old").ConfigureAwait(false);
            await credentials.SaveSshCredentialsAsync("ssh-changed", new CameraSshCredentials("camera", "pw"))
                .ConfigureAwait(false);
            var state = new FakeCameraState { SerialNumber = "SSH-003", SshHostKeyFingerprint = "fp-new" };
            var requests = new List<SdiConnectionRequest>();
            using var harness = CameraHarness.Create(
                Path.Combine(root, "changed"), state, credentials, requests, simulateSsh: true);
            var profile = new SavedCameraProfile(
                "ssh-changed", CameraBrand.Sony, "SSH Changed", "ILCE-7CM2", "SSH-003", "192.168.122.1", RequiresSsh: true);
            Task<CameraConnectionInfo> connect = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingHostKeyTrust)
                .ConfigureAwait(false);
            CameraHostKeyChallenge? challenge = harness.Service.PendingHostKeyChallenge;
            c.True("指纹变更质询标记 IsChanged 并给出旧指纹",
                challenge is { IsChanged: true, TrustedSha256Fingerprint: "fp-old", Sha256Fingerprint: "fp-new" });
            await harness.Service.ResolveHostKeyChallengeAsync(trust: false).ConfigureAwait(false);
            bool rejected = false;
            try
            {
                await connect.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
                rejected = true;
            }

            c.True("拒绝变更指纹阻断连接", rejected);
            c.Equal("阻断后进入 Faulted", CameraConnectionState.Faulted, harness.Service.State);
            c.Equal("指纹变更阻断不覆盖权威指纹", "fp-old",
                await credentials.GetHostKeySha256Async("ssh-changed").ConfigureAwait(false));
            c.Equal("指纹变更阻断不降级明文", SdiSshMode.Require, requests[0].SshMode);
        }

        // 无凭据：进入 AwaitingCredentials 等待提交；提交后保存凭据并继续连接。
        {
            var credentials = new MemoryCameraCredentialStore();
            await credentials.SaveHostKeySha256Async("ssh-cred", "fp-cred").ConfigureAwait(false);
            var state = new FakeCameraState { SerialNumber = "SSH-004", SshHostKeyFingerprint = "fp-cred" };
            var requests = new List<SdiConnectionRequest>();
            using var harness = CameraHarness.Create(
                Path.Combine(root, "credentials"), state, credentials, requests, simulateSsh: true);
            var profile = new SavedCameraProfile(
                "ssh-cred", CameraBrand.Sony, "SSH Cred", "ILCE-7CM2", "SSH-004", "192.168.122.1", RequiresSsh: true);
            Task<CameraConnectionInfo> connect = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingCredentials)
                .ConfigureAwait(false);
            c.Equal("无缓存凭据时进入 AwaitingCredentials", CameraConnectionState.AwaitingCredentials,
                harness.Service.State);
            await harness.Service
                .SubmitSshCredentialsAsync(new CameraSshCredentials("camera", "secret"))
                .ConfigureAwait(false);
            await connect.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("提交凭据后连接成功", CameraConnectionState.Connected, harness.Service.State);
            CameraSshCredentials? saved = await credentials.GetSshCredentialsAsync("ssh-cred").ConfigureAwait(false);
            c.True("提交的 SSH 凭据写入权威存储", saved is { Username: "camera", Password: "secret" });
        }

        // 等待凭据时断开：连接任务响应取消并回到 Disconnected。
        {
            var credentials = new MemoryCameraCredentialStore();
            var state = new FakeCameraState { SerialNumber = "SSH-005" };
            using var harness = CameraHarness.Create(
                Path.Combine(root, "cancel"), state, credentials, [], simulateSsh: true);
            var profile = new SavedCameraProfile(
                "ssh-cancel", CameraBrand.Sony, "SSH Cancel", "ILCE-7CM2", "SSH-005", "192.168.122.1", RequiresSsh: true);
            Task<CameraConnectionInfo> connect = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingCredentials)
                .ConfigureAwait(false);
            await harness.Service.DisconnectAsync().ConfigureAwait(false);
            bool canceled = false;
            try
            {
                await connect.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            catch (Exception)
            {
            }

            c.True("等待凭据时断开使连接任务取消", canceled);
            c.Equal("断开后状态回到 Disconnected", CameraConnectionState.Disconnected, harness.Service.State);
        }

        // 错误密码不写入权威存储；历史密码失效时自动清除并重新进入 AwaitingCredentials。
        {
            var credentials = new MemoryCameraCredentialStore();
            await credentials.SaveHostKeySha256Async("ssh-auth-retry", "fp-retry").ConfigureAwait(false);
            var state = new FakeCameraState
            {
                SerialNumber = "SSH-006",
                SshHostKeyFingerprint = "fp-retry",
                ExpectedSshPassword = "correct-password",
            };
            using var harness = CameraHarness.Create(
                Path.Combine(root, "auth-retry"), state, credentials, [], simulateSsh: true);
            var profile = new SavedCameraProfile(
                "ssh-auth-retry", CameraBrand.Sony, "SSH Retry", "ILCE-7CM2", "SSH-006", "192.168.1.50", RequiresSsh: true);

            // (1) 提交错误密码失败后，权威存储保持为空。
            Task<CameraConnectionInfo> badAttempt = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingCredentials)
                .ConfigureAwait(false);
            await harness.Service
                .SubmitSshCredentialsAsync(new CameraSshCredentials("camera", "wrong-password"))
                .ConfigureAwait(false);
            bool badFailed = false;
            try
            {
                await badAttempt.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            }
            catch (FakeSshAuthenticationException)
            {
                badFailed = true;
            }

            c.True("错误 SSH 密码连接失败", badFailed);
            c.True("错误密码不会污染权威凭据存储",
                await credentials.GetSshCredentialsAsync("ssh-auth-retry").ConfigureAwait(false) is null);

            // (2) 已保存的过期密码认证失败后自动清除并回退交互式 AwaitingCredentials。
            await credentials.SaveSshCredentialsAsync("ssh-auth-retry", new CameraSshCredentials("camera", "stale-password"))
                .ConfigureAwait(false);
            Task<CameraConnectionInfo> staleAttempt = harness.Service.ConnectAsync(profile);
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.AwaitingCredentials)
                .ConfigureAwait(false);
            c.True("过期缓存密码失败后自动清除",
                await credentials.GetSshCredentialsAsync("ssh-auth-retry").ConfigureAwait(false) is null);
            await harness.Service
                .SubmitSshCredentialsAsync(new CameraSshCredentials("camera", "correct-password"))
                .ConfigureAwait(false);
            await staleAttempt.WaitAsync(DefaultTimeout).ConfigureAwait(false);
            c.Equal("重新输入正确密码后连接成功", CameraConnectionState.Connected, harness.Service.State);
            CameraSshCredentials? updated = await credentials.GetSshCredentialsAsync("ssh-auth-retry").ConfigureAwait(false);
            c.True("认证通过后新密码写入权威存储",
                updated is { Username: "camera", Password: "correct-password" });
        }
    }

    private static async Task CheckLayer2FaultAndLifecycleAsync(Checks c, string root)
    {
        c.Section("M2-5 重连暂态、Faulted 终态、后台响应与目录释放");
        Directory.CreateDirectory(root);

        // (a) Reconnecting 暂态不触发 Disconnected；重连成功后代际刷新，旧文件引用走新会话。
        {
            var state = new FakeCameraState { SerialNumber = "LIFE-001" };
            ulong time = WallClockMs(2025, 8, 1, 9, 0, 0);
            state.CapturedDates[1] = [time];
            byte[] payload = BuildPatternBytes(128 * 1024);
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 2,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, (ulong)payload.Length,
                    FilledBytes(32, 0x61), new ContentImageParam(100, 100))));
            state.Files[(1, 1, 1)] = payload;
            var options = new SdiCameraClientOptions
            {
                StateSyncInterval = TimeSpan.FromHours(1),
                ReconnectInitialDelay = TimeSpan.FromMilliseconds(10),
                ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
                MaxReconnectAttempts = 2,
                EnableAutomaticReconnect = true,
                SynchronizePropertiesOnConnect = true,
            };
            using var harness = CameraHarness.Create(
                Path.Combine(root, "transient"), state, clientOptions: options);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            IRemoteFolderSession remote = (IRemoteFolderSession)folder;
            IFileRef file = await FirstFileAsync(folder).ConfigureAwait(false);
            int disconnectedCount = 0;
            remote.Disconnected += () => Interlocked.Increment(ref disconnectedCount);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.NextConnectGate = gate.Task;
            state.Transports[0].Fail(new IOException("simulated drop"));
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.Reconnecting)
                .ConfigureAwait(false);
            c.Equal("断线进入 Reconnecting 暂态", CameraConnectionState.Reconnecting, harness.Service.State);
            c.True("Reconnecting 暂态保留当前画面不立即触发 Disconnected",
                Volatile.Read(ref disconnectedCount) == 0 && remote.IsRemoteConnected);
            gate.TrySetResult();
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.Connected)
                .ConfigureAwait(false);
            c.Equal("自动重连成功回到 Connected", CameraConnectionState.Connected, harness.Service.State);
            c.Equal("自动重连成功仍不触发终端断线事件", 0, Volatile.Read(ref disconnectedCount));
            c.Equal("重连建立新传输会话", 2, state.Transports.Count);
            await using Stream stream = await file.OpenReadAsync().ConfigureAwait(false);
            byte[] sample = new byte[64];
            int read = await stream.ReadAsync(sample, 0, sample.Length).ConfigureAwait(false);
            c.Equal("旧文件引用重连后自动走新会话代际", sample.Length, read);
            c.Bytes("重连后读取内容正确", payload.AsSpan(0, sample.Length).ToArray(), sample);
            c.True("重连后新传输通道承载内容请求",
                state.Transports[1].CountOperation((ushort)SdiOperationCode.GetContentData) == 1);
        }

        // (b) Faulted 终态触发 IRemoteFolderSession.Disconnected，CheckAccess 抛 Disconnected。
        {
            var state = new FakeCameraState { SerialNumber = "LIFE-002" };
            ulong time = WallClockMs(2025, 8, 2, 9, 0, 0);
            state.CapturedDates[1] = [time];
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 0,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, 16,
                    FilledBytes(32, 0x62), new ContentImageParam(10, 10))));
            state.Files[(1, 1, 1)] = new byte[16];
            var options = new SdiCameraClientOptions
            {
                StateSyncInterval = TimeSpan.FromHours(1),
                EnableAutomaticReconnect = false,
                SynchronizePropertiesOnConnect = true,
            };
            using var harness = CameraHarness.Create(
                Path.Combine(root, "faulted"), state, clientOptions: options);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            IRemoteFolderSession remote = (IRemoteFolderSession)folder;
            int disconnectedCount = 0;
            remote.Disconnected += () => Interlocked.Increment(ref disconnectedCount);
            state.Transports[0].Fail(new IOException("terminal drop"));
            await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.Faulted)
                .ConfigureAwait(false);
            c.Equal("不可恢复断线进入 Faulted 终态", CameraConnectionState.Faulted, harness.Service.State);
            c.True("Faulted 触发 IRemoteFolderSession.Disconnected",
                Volatile.Read(ref disconnectedCount) == 1 && !remote.IsRemoteConnected);
            bool disconnectedError = false;
            try
            {
                await folder.CheckAccessAsync().ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Error == StorageError.Disconnected)
            {
                disconnectedError = true;
            }

            c.True("断线后 CheckAccessAsync 抛 StorageError.Disconnected", disconnectedError);
        }

        // (c) ApplicationActivityGate 后台上报暂停并拒绝新拉流，回前台受控恢复。
        {
            ApplicationActivityGate.SetActive(true);
            var state = new FakeCameraState { SerialNumber = "LIFE-003" };
            ulong time = WallClockMs(2025, 8, 3, 9, 0, 0);
            state.CapturedDates[1] = [time];
            byte[] payload = BuildPatternBytes(64 * 1024);
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 0,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, (ulong)payload.Length,
                    FilledBytes(32, 0x63), new ContentImageParam(100, 100))));
            state.Files[(1, 1, 1)] = payload;
            using var harness = CameraHarness.Create(Path.Combine(root, "background"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef folder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            IRemoteFolderSession remote = (IRemoteFolderSession)folder;
            IFileRef file = await FirstFileAsync(folder).ConfigureAwait(false);
            Stream stream = await file.OpenReadAsync().ConfigureAwait(false);
            int disconnectedCount = 0;
            remote.Disconnected += () => Interlocked.Increment(ref disconnectedCount);

            try
            {
                ApplicationActivityGate.SetActive(false);
                await WaitUntilAsync(() => harness.Service.State != CameraConnectionState.Connected)
                    .ConfigureAwait(false);
                c.True("进入后台自动暂停会话（Reconnecting）",
                    harness.Service.State == CameraConnectionState.Reconnecting);
                c.Equal("后台暂停不触发终端断线事件", 0, Volatile.Read(ref disconnectedCount));
                bool blocked = false;
                try
                {
                    byte[] buffer = new byte[16];
                    await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                }
                catch (StorageException exception) when (exception.Error == StorageError.Disconnected)
                {
                    blocked = true;
                }

                c.True("后台期间拒绝新拉流", blocked);
                await stream.DisposeAsync().ConfigureAwait(false);
                ApplicationActivityGate.SetActive(true);
                await WaitUntilAsync(() => harness.Service.State == CameraConnectionState.Connected)
                    .ConfigureAwait(false);
                c.Equal("回前台后受控恢复连接", CameraConnectionState.Connected, harness.Service.State);
                c.Equal("受控恢复建立新传输会话", 2, state.Transports.Count);
                c.Equal("回前台恢复仍不误触终端断线事件", 0, Volatile.Read(ref disconnectedCount));
            }
            finally
            {
                ApplicationActivityGate.SetActive(true);
            }
        }

        // (d) FolderViewModel 新目录成功提交后才释放旧相机会话；打开本地目录失败不提前断开。
        {
            var state = new FakeCameraState { SerialNumber = "LIFE-004" };
            ulong time = WallClockMs(2025, 8, 4, 9, 0, 0);
            state.CapturedDates[1] = [time];
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 0,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, 16,
                    FilledBytes(32, 0x64), new ContentImageParam(10, 10))));
            state.Files[(1, 1, 1)] = new byte[16];
            using var harness = CameraHarness.Create(Path.Combine(root, "folder-release"), state);
            await harness.ConnectAsync().ConfigureAwait(false);
            IFolderRef remoteFolder = await harness.Service.OpenFolderAsync(1, null).ConfigureAwait(false);
            using var main = TestPlatform.CreateMainViewModel();
            var failures = new List<string>();
            main.OpenFailed += failures.Add;
            await main.FolderVM.OpenFolderAsync(remoteFolder).ConfigureAwait(false);
            c.True("主屏已打开远端目录", main.FolderVM.IsCurrentFolderRemote);

            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(Path.Combine(root, "missing-local")))
                .ConfigureAwait(false);
            await Task.Delay(80).ConfigureAwait(false);
            c.Equal("打开本地目录失败不提前断开相机会话", CameraConnectionState.Connected,
                harness.Service.State);

            string localDir = Path.Combine(root, "valid-local");
            Directory.CreateDirectory(localDir);
            await File.WriteAllBytesAsync(Path.Combine(localDir, "local.jpg"), new byte[] { 1, 2, 3 })
                .ConfigureAwait(false);
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(localDir)).ConfigureAwait(false);
            await WaitUntilAsync(() => !main.FolderVM.IsCurrentFolderRemote
                && harness.Service.State == CameraConnectionState.Disconnected).ConfigureAwait(false);
            c.True("本地目录成功提交后释放旧相机会话",
                !main.FolderVM.IsCurrentFolderRemote
                && harness.Service.State == CameraConnectionState.Disconnected);
            c.True("切回本地目录有可读失败/空状态记录不崩溃", failures.Count >= 1);
        }
    }

    private static async Task CheckLayer2CameraViewModelAsync(Checks c, string root)
    {
        c.Section("M2-6 CameraConnectionViewModel 状态流转与浮窗关闭收口");
        Directory.CreateDirectory(root);

        // 未交接关闭：自动断开试连连接。
        {
            var state = new FakeCameraState { SerialNumber = "VM-001" };
            ulong time = WallClockMs(2025, 9, 1, 8, 0, 0);
            state.CapturedDates[1] = [time];
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 0,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, 16,
                    FilledBytes(32, 0x65), new ContentImageParam(10, 10))));
            state.Files[(1, 1, 1)] = new byte[16];
            using var harness = CameraHarness.Create(Path.Combine(root, "vm-unhanded"), state);
            using var vm = new CameraConnectionViewModel(harness.Service, _ => Task.CompletedTask);
            await vm.InitializeAsync().ConfigureAwait(false);
            c.Equal("初始页为首页", CameraConnectPage.Home, vm.Page);
            vm.OpenSonyMode();
            c.Equal("进入 Sony 连接方式页", CameraConnectPage.SonyMode, vm.Page);
            vm.OpenSonyGuide();
            c.Equal("进入 Sony 引导页", CameraConnectPage.SonyGuide, vm.Page);
            c.Equal("本地局域网模式默认主机地址为空", string.Empty, vm.HostAddress);
            var profile = new SavedCameraProfile(
                "vm-profile", CameraBrand.Sony, "VM Camera", "ILCE-7CM2", "VM-001", "192.168.122.1", RequiresSsh: false);
            await vm.ConnectSavedProfileAsync(profile).WaitAsync(DefaultTimeout).ConfigureAwait(false);
            await WaitUntilAsync(() => vm.Page == CameraConnectPage.ScopeSelect
                && vm.Slots.Count == 1).ConfigureAwait(false);
            c.Equal("连接成功进入卡槽日期页", CameraConnectPage.ScopeSelect, vm.Page);
            c.Equal("读取到 1 个卡槽", 1, vm.Slots.Count);
            c.True("默认选中全部照片", vm.IsAllPhotosSelected && vm.DateBuckets.Count == 1);
            await vm.OnSheetDismissedAsync().ConfigureAwait(false);
            c.Equal("未交接给主屏关闭浮窗自动断开", CameraConnectionState.Disconnected, harness.Service.State);
        }

        // 已交接主屏：关闭浮窗保留活动会话。
        {
            var state = new FakeCameraState { SerialNumber = "VM-002" };
            ulong time = WallClockMs(2025, 9, 2, 8, 0, 0);
            state.CapturedDates[1] = [time];
            state.AddContent(1, MakeContent(
                1, 100, 1, time, time, 0,
                MakeFile(1, "/DCIM/100MSDCF/DSC00001.JPG", ContentFileFormat.Jpeg, 16,
                    FilledBytes(32, 0x66), new ContentImageParam(10, 10))));
            state.Files[(1, 1, 1)] = new byte[16];
            using var harness = CameraHarness.Create(Path.Combine(root, "vm-handed"), state);
            IFolderRef? opened = null;
            using var vm = new CameraConnectionViewModel(harness.Service, folder =>
            {
                opened = folder;
                return Task.CompletedTask;
            });
            await vm.InitializeAsync().ConfigureAwait(false);
            var profile = new SavedCameraProfile(
                "vm-profile-2", CameraBrand.Sony, "VM Camera 2", "ILCE-7CM2", "VM-002", "192.168.122.1", RequiresSsh: false);
            await vm.ConnectSavedProfileAsync(profile).WaitAsync(DefaultTimeout).ConfigureAwait(false);
            await WaitUntilAsync(() => vm.Slots.Count == 1).ConfigureAwait(false);
            await vm.OpenScopeAsync(null).ConfigureAwait(false);
            c.True("打开范围回调拿到远端目录", opened is PtpCameraFolderRef);
            c.True("范围打开后标记已交接", vm.IsHandedOffToMain);
            await vm.OnSheetDismissedAsync().ConfigureAwait(false);
            c.Equal("已交接主屏后关闭浮窗保留会话", CameraConnectionState.Connected, harness.Service.State);

            // CAM-02 回归：已连接主屏浏览期间重开新浮窗后直接关闭，不得误断主屏活动相机会话。
            using var reopenedVm = new CameraConnectionViewModel(harness.Service, _ => Task.CompletedTask);
            await reopenedVm.InitializeAsync().ConfigureAwait(false);
            c.True("重开浮窗识别已有活动连接并标记保留", reopenedVm.IsHandedOffToMain);
            await reopenedVm.OnSheetDismissedAsync().ConfigureAwait(false);
            c.Equal("已连接状态重开浮窗直接关闭仍保持连接", CameraConnectionState.Connected, harness.Service.State);
        }
    }

    // ------------------------------------------------------------ 层 3：真实样本跨介质身份与星级同步

    private static async Task CheckLayer3RealFixtureIdentityAndSyncAsync(Checks c, string root)
    {
        c.Section("M2-7 真实样本跨介质 L2 身份与星级同步");
        Directory.CreateDirectory(root);

        // 真实 RAW 样本 A7C01489 的 EXIF 墙钟：2026-08-03 22:42:35。
        DateTime captureWallTime = new(2026, 8, 3, 22, 42, 35, DateTimeKind.Unspecified);
        ulong localMs = WallClockMs(2026, 8, 3, 22, 42, 35);
        ulong utcMs = localMs - 8UL * 3600UL * 1000UL;
        ContentInfo content = MakeContent(
            77, 100, 1, localMs, utcMs, 0,
            MakeFile(1, "/DCIM/100MSDCF/A7C01489.ARW", ContentFileFormat.Raw, 100,
                new byte[32], new ContentImageParam(7008, 4672)));
        var databaseInfo = new ContentDatabaseInfo(
            0x18F3C2A0000UL,
            FilledBytes(64, 0x71),
            FilledBytes(64, 0x72),
            1);
        var provider = new StubContentProvider();
        var storageId = PtpCameraIdentity.FileStorageId(
            "SYNTH-SERIAL",
            PtpCameraIdentity.MediaKey(databaseInfo, 1),
            1,
            PtpCameraIdentity.EntryKey(content, content.Files[0], 1),
            1);
        var fileRef = new PtpCameraFileRef(
            provider,
            new PtpCameraFileDescriptor(
                "SYNTH-SERIAL",
                "layer3-profile",
                1,
                PtpCameraIdentity.MediaKey(databaseInfo, 1),
                PtpCameraIdentity.EntryKey(content, content.Files[0], 1),
                PtpCameraIdentity.LogicalGroupKey(databaseInfo, content, 1),
                1,
                databaseInfo,
                content,
                content.Files[0],
                storageId,
                HasStableUmid: false));
        PrefetchedPhotoMetadata? metadata = fileRef.TryGetPrefetchedMetadata();
        c.Equal("模拟 PTP 墙钟字面量与真实 EXIF DateTimeOriginal 一致",
            captureWallTime, metadata?.CaptureWallTime);
        c.Equal("模拟 PTP 时区偏移与真实 EXIF OffsetTimeOriginal 一致",
            TimeSpan.FromHours(8), metadata?.CaptureTzOffset);
        c.True("模拟 PTP 全零 UMID 不填协议唯一标识", metadata?.ProtocolUniqueId is null);

        var remoteImage = new ImageFile(fileRef);
        await remoteImage.LoadSortAndRatingAsync(CancellationToken.None, null, null).ConfigureAwait(false);
        PhotoIdentityProbe identity = remoteImage.Identity
            ?? throw new InvalidOperationException("协议照片缺少身份");
        PhotoAssetResolution resolved =
            await PhotoLibraryDatabase.ResolveAssetAsync(identity).ConfigureAwait(false);
        c.True("无线协议身份写入 library.db 资产", resolved.HasAsset);
        await PhotoLibraryDatabase
            .SetRatingAsync(resolved.AssetId!, 5, RatingOriginKind.PtpRate)
            .ConfigureAwait(false);
        PhotoRatingRecord? stored = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!).ConfigureAwait(false);
        c.Equal("无线打星写入 5 星", 5, stored?.Value);
        c.Equal("无线打星来源为 PtpRate", RatingOriginKind.PtpRate, stored?.Origin);

        // 本地真实样本目录：A7C01489 与 A7C01495。
        string dcim = Path.Combine(root, "DCIM");
        string dir100 = Path.Combine(dcim, "100MSDCF");
        Directory.CreateDirectory(dir100);
        string localA = Path.Combine(dir100, "A7C01489.ARW");
        string localB = Path.Combine(dir100, "A7C01495.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", localA, overwrite: true);
        File.Copy("Fixtures/raw/A7C01495.ARW", localB, overwrite: true);
        PhotoIdentityProbeResult? localBProbe = await ExifLoader
            .LoadIdentityProbeAsync(new LocalFileRef(localB)).ConfigureAwait(false);
        c.True("本地样本 B 具备真实 EXIF 身份", localBProbe is not null);
        var resolvedB = await PhotoLibraryDatabase
            .ResolveAssetAsync(localBProbe!.Value.Identity).ConfigureAwait(false);
        c.True("本地样本 B 资产可解析", resolvedB.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(resolvedB.AssetId!, 0, RatingOriginKind.Manual)
            .ConfigureAwait(false);

        IFolderRef dcimFolder = new LocalFolderRef(dcim);
        RatingSyncWorkspace workspace = await RatingSyncWorkspaceBuilder
            .BuildAsync([dcimFolder]).ConfigureAwait(false);
        c.Equal("同步工作区扫描出两张真实照片", 2, workspace.Rows.Count);
        RatingSyncRow rowA = workspace.Rows.Single(row =>
            row.PrimaryName.Contains("A7C01489", StringComparison.OrdinalIgnoreCase));
        RatingSyncRow rowB = workspace.Rows.Single(row =>
            row.PrimaryName.Contains("A7C01495", StringComparison.OrdinalIgnoreCase));
        c.Equal("L2 墙钟+同名精确命中协议资产", resolved.AssetId, rowA.AssetId);
        c.Equal("L2 命中行为唯一匹配", RatingSyncRowMatchKind.UniqueMatched, rowA.MatchKind);
        var dbColumn = workspace.AllColumns.Single(column => column.Id == RatingSyncScope.DatabaseColumnId);
        c.Equal("L2 命中行读取库内 5 星", 5, rowA.Cells[dbColumn.Id].Snapshot.ValueOrNull);
        c.True("另一张真实照片不误命中 5 星", rowB.AssetId != resolved.AssetId
            && rowB.Cells[dbColumn.Id].Snapshot.ValueOrNull != 5);

        var sidecarColumn = workspace.AllColumns.Single(column =>
            column.ScopeId == dcimFolder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.SidecarXmp);
        RatingSyncPlan plan = RatingSyncPlanner.BuildPlan(workspace, new RatingSyncPlanOptions(
            dbColumn.Id,
            new HashSet<string>(StringComparer.Ordinal) { sidecarColumn.Id },
            RatingSyncConflictPolicy.FillMissingOnly,
            AllowCreateSidecar: true));
        RatingSyncPlannedCell? planA = plan.GetCellPlan(rowA.RowId, sidecarColumn.Id);
        RatingSyncPlannedCell? planB = plan.GetCellPlan(rowB.RowId, sidecarColumn.Id);
        c.True("L2 精确命中行获可执行写回 5 星计划",
            planA is { IsExecutable: true, TargetRating: 5 });
        c.True("未命中/歧义样本不获得写回 5 星计划",
            planB is null || (!planB.IsExecutable || planB.TargetRating != 5));
        RatingSyncExecutionResult execution = await RatingSyncExecutor
            .ExecuteAsync(plan, safeMode: true).ConfigureAwait(false);
        c.True("L2 目标写回成功", execution.SucceededCount >= 1);
        string sidecarA = Path.Combine(dir100, "A7C01489.xmp");
        c.True("命中样本生成 5 星同名.xmp", File.Exists(sidecarA)
            && (await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarA)).ConfigureAwait(false))
                .Snapshot.Value == 5);
        c.True("未命中样本不被误写同名.xmp", !File.Exists(Path.Combine(dir100, "A7C01495.xmp")));

        // 歧义样本：同目录树出现两份相同身份样本时整行标记歧义，规划器必须拒绝自动写入。
        string ambiguousDcim = Path.Combine(root, "ambiguous", "DCIM");
        string ambiguous100 = Path.Combine(ambiguousDcim, "100MSDCF");
        string ambiguous101 = Path.Combine(ambiguousDcim, "101MSDCF");
        Directory.CreateDirectory(ambiguous100);
        Directory.CreateDirectory(ambiguous101);
        File.Copy("Fixtures/raw/A7C01489.ARW", Path.Combine(ambiguous100, "A7C01489.ARW"), overwrite: true);
        File.Copy("Fixtures/raw/A7C01489.ARW", Path.Combine(ambiguous101, "A7C01489.ARW"), overwrite: true);
        IFolderRef ambiguousFolder = new LocalFolderRef(ambiguousDcim);
        RatingSyncWorkspace ambiguousWorkspace = await RatingSyncWorkspaceBuilder
            .BuildAsync([ambiguousFolder]).ConfigureAwait(false);
        c.True("重复身份样本被标记为歧义行",
            ambiguousWorkspace.Rows.Any(row => row.MatchKind == RatingSyncRowMatchKind.Ambiguous));
        var ambiguousSidecar = ambiguousWorkspace.AllColumns.Single(column =>
            column.ScopeId == ambiguousFolder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.SidecarXmp);
        RatingSyncPlan ambiguousPlan = RatingSyncPlanner.BuildPlan(ambiguousWorkspace, new RatingSyncPlanOptions(
            dbColumn.Id,
            new HashSet<string>(StringComparer.Ordinal) { ambiguousSidecar.Id },
            RatingSyncConflictPolicy.FillMissingOnly,
            AllowCreateSidecar: true));
        c.True("歧义行写回计划全部不可执行",
            ambiguousWorkspace.Rows
                .Where(row => row.MatchKind == RatingSyncRowMatchKind.Ambiguous)
                .All(row => ambiguousPlan.GetCellPlan(row.RowId, ambiguousSidecar.Id)
                    is null or { IsExecutable: false }));
        _ = await RatingSyncExecutor.ExecuteAsync(ambiguousPlan, safeMode: true).ConfigureAwait(false);
        c.True("歧义行不产生任何同名.xmp误写",
            !File.Exists(Path.Combine(ambiguous100, "A7C01489.xmp"))
            && !File.Exists(Path.Combine(ambiguous101, "A7C01489.xmp")));
    }

    // ------------------------------------------------------------ 模拟相机与辅助

    private sealed class CameraHarness : IDisposable
    {
        private CameraHarness(
            FakeCameraState state,
            SavedCameraStore store,
            List<SdiConnectionRequest> requests,
            List<SdiCameraClient> clients,
            PtpCameraConnectionService service)
        {
            State = state;
            Store = store;
            Requests = requests;
            Clients = clients;
            Service = service;
        }

        public FakeCameraState State { get; }

        public SavedCameraStore Store { get; }

        public List<SdiConnectionRequest> Requests { get; }

        public List<SdiCameraClient> Clients { get; }

        public PtpCameraConnectionService Service { get; }

        public SdiCameraClient? LastClient => Clients.Count == 0 ? null : Clients[^1];

        public static CameraHarness Create(
            string rootDirectory,
            FakeCameraState state,
            ICameraCredentialStore? credentials = null,
            List<SdiConnectionRequest>? capturedRequests = null,
            bool simulateSsh = false,
            SdiCameraClientOptions? clientOptions = null)
        {
            Directory.CreateDirectory(rootDirectory);
            var store = new SavedCameraStore(rootDirectory);
            var requests = capturedRequests ?? [];
            var clients = new List<SdiCameraClient>();
            Func<SdiConnectionRequest, SdiCameraClient> factory = request =>
            {
                requests.Add(request);
                SdiCameraClientOptions options = clientOptions ?? new SdiCameraClientOptions
                {
                    StateSyncInterval = TimeSpan.FromHours(1),
                    ReconnectInitialDelay = TimeSpan.FromMilliseconds(10),
                    ReconnectMaxDelay = TimeSpan.FromMilliseconds(20),
                    MaxReconnectAttempts = 2,
                    EnableAutomaticReconnect = true,
                    SynchronizePropertiesOnConnect = true,
                };
                var client = new SdiCameraClient(
                    token => CreateTransportLeaseAsync(request, state, simulateSsh, token),
                    CreateSessionOptions(state),
                    options);
                clients.Add(client);
                return client;
            };
            var service = new PtpCameraConnectionService(
                credentialStore: credentials,
                savedCameraStore: store,
                clientFactory: factory);
            return new CameraHarness(state, store, requests, clients, service);
        }

        public async Task ConnectAsync(string profileId = "sim-profile")
        {
            var profile = new SavedCameraProfile(
                profileId,
                CameraBrand.Sony,
                "Simulated Camera",
                State.ModelName,
                State.SerialNumber,
                "127.0.0.1",
                RequiresSsh: false);
            await Service.ConnectAsync(profile).WaitAsync(DefaultTimeout).ConfigureAwait(false);
        }

        public FakePtpTransport TransportFor(int index) => State.Transports[index];

        public void Dispose()
        {
            Service.Dispose();
        }

        private static async ValueTask<SdiTransportLease> CreateTransportLeaseAsync(
            SdiConnectionRequest request,
            FakeCameraState state,
            bool simulateSsh,
            CancellationToken token)
        {
            if (simulateSsh)
            {
                SdiSshCredentials? supplied = null;
                if (request.RequestSshCredentialsAsync is not null)
                {
                    supplied = await request.RequestSshCredentialsAsync(
                        new SdiSshCredentialRequest(request.Host, request.SshPort, null), token)
                        .ConfigureAwait(false);
                }

                if (request.VerifySshHostKeyAsync is not null)
                {
                    var hostKey = new SshHostKeyInfo(
                        request.Host,
                        "ssh-ed25519",
                        new byte[] { 1, 2, 3 },
                        state.SshHostKeyFingerprint ?? "SHADOW");
                    bool accepted = await request.VerifySshHostKeyAsync(hostKey, token).ConfigureAwait(false);
                    if (!accepted) throw new SshHostKeyRejectedException(hostKey);
                }

                if (state.ExpectedSshPassword is not null
                    && !string.Equals(supplied?.Password, state.ExpectedSshPassword, StringComparison.Ordinal))
                {
                    throw new FakeSshAuthenticationException("simulated ssh authentication failed");
                }
            }

            FakePtpTransport transport = state.CreateTransport();
            await transport.ConnectAsync(token).ConfigureAwait(false);
            return new SdiTransportLease(transport, isEncrypted: simulateSsh);
        }

        private static SdiSessionOptions CreateSessionOptions(FakeCameraState state)
            => new()
            {
                SessionId = 1,
                Mode = PtpSessionMode.RemoteControlWithTransfer,
                InitiatorVersion = 0x012C,
                EnableExtendedCodeRange = true,
                ExtDeviceInfoRetryDelay = TimeSpan.Zero,
                ProbeStandardDeviceInfo = false,
                FetchDidViaProtocolIfMissing = false,
                InitialDid = new DidDocument(
                    state.ModelName,
                    state.SerialNumber,
                    state.FirmwareVersion,
                    "3.10",
                    ["3.10"],
                    SshSupport: state.SshHostKeyFingerprint is not null,
                    PairingNecessity: false,
                    RemoteControlSupport: true,
                    MediaServerSupport: true,
                    ContentsTransferSupport: true,
                    RawXml: "<scpd/>"),
            };
    }

    private sealed class FakeCameraState
    {
        private readonly object _gate = new();
        private readonly List<FakePtpTransport> _transports = [];

        public string ModelName { get; set; } = "ILCE-7CM2";
        public string SerialNumber { get; set; } = "SIM-SERIAL";
        public string FirmwareVersion { get; set; } = "2.00";
        public string? SshHostKeyFingerprint { get; set; }
        public string? ExpectedSshPassword { get; set; }
        public Dictionary<uint, List<ulong>> CapturedDates { get; } = [];
        public Dictionary<uint, List<ContentInfo>> Contents { get; } = [];
        public Dictionary<uint, ulong> RegenerateTimes { get; } = [];
        public Dictionary<(uint Slot, uint ContentId, ushort FileId), byte[]> Files { get; } = [];
        public Dictionary<(uint Slot, uint ContentId, ushort FileId, SdiCompressedDataType Type), byte[]> Compressed { get; } = [];
        public byte[] PhysicalMediaId { get; set; } = FilledBytes(64, 0x11);
        public byte[] DatabaseId { get; set; } = FilledBytes(64, 0x22);
        public ulong BaseDataTime { get; set; } = 0x18F3C2A0000UL;
        public ulong DataTimeStep { get; set; }
        public Task? NextConnectGate { get; set; }
        public Task? ChunkGate { get; set; }
        public TaskCompletionSource? ChunkEntered { get; set; }
        public Action<int, ulong>? ChunkHook { get; set; }
        public bool FailConnect { get; set; }
        private int _contentInfoRequestCount;
        private int _chunkRequestCount;

        public IReadOnlyList<FakePtpTransport> Transports
        {
            get { lock (_gate) return _transports.ToArray(); }
        }

        public void AddContent(uint slot, ContentInfo content)
        {
            lock (_gate)
            {
                if (!Contents.TryGetValue(slot, out var list))
                {
                    list = [];
                    Contents[slot] = list;
                }

                list.Add(content);
            }
        }

        public FakePtpTransport CreateTransport()
        {
            lock (_gate)
            {
                Task? gate = NextConnectGate;
                NextConnectGate = null;
                var transport = new FakePtpTransport(this, gate);
                _transports.Add(transport);
                return transport;
            }
        }

        public bool TakeFailConnect()
        {
            lock (_gate) return FailConnect;
        }

        public int NextContentInfoRequest()
        {
            lock (_gate) return _contentInfoRequestCount++;
        }

        public int NextChunkRequest()
        {
            lock (_gate) return _chunkRequestCount++;
        }
    }

    private sealed class FakeSshAuthenticationException(string message) : Exception(message);

    private sealed class FakePtpTransport : IPtpTransport
    {
        private readonly FakeCameraState _state;
        private readonly Task? _connectGate;
        private readonly object _gate = new();
        private readonly Channel<PtpEventPacket> _events = Channel.CreateUnbounded<PtpEventPacket>();
        private readonly List<FakeRequest> _requests = [];
        private int _connected;
        private int _disposed;

        public FakePtpTransport(FakeCameraState state, Task? connectGate)
        {
            _state = state;
            _connectGate = connectGate;
        }

        public bool IsConnected => Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _disposed) == 0;

        public IReadOnlyList<FakeRequest> Requests
        {
            get { lock (_gate) return _requests.ToArray(); }
        }

        public FakeRequest[] RequestsOf(ushort operationCode)
        {
            lock (_gate) return _requests.Where(request => request.OperationCode == operationCode).ToArray();
        }

        public int CountOperation(ushort operationCode)
        {
            lock (_gate) return _requests.Count(request => request.OperationCode == operationCode);
        }

        public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_state.TakeFailConnect())
                throw new IOException("simulated transport connect failure");
            if (_connectGate is not null)
                await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _connected, 1);
        }

        public async ValueTask<PtpOperationResponse> ExecuteAsync(
            PtpOperationRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            uint[] parameters = request.Parameters.ToArray();
            lock (_gate)
                _requests.Add(new FakeRequest(request.OperationCode, parameters));

            switch (request.OperationCode)
            {
                case (ushort)SdiOperationCode.OpenSession:
                case (ushort)SdiOperationCode.Connect:
                case (ushort)PtpOperationCode.CloseSession:
                    return Ok();

                case (ushort)SdiOperationCode.GetExtDeviceInfo:
                    return Ok(BuildExtDeviceInfo(), 310u);

                case (ushort)SdiOperationCode.GetAllExtDevicePropInfo:
                    return Ok(BuildPropertiesPayload());

                case (ushort)SdiOperationCode.GetCapturedDateList:
                {
                    uint slot = parameters.Length > 0 ? parameters[0] : 0;
                    lock (_state)
                    {
                        if (_state.CapturedDates.TryGetValue(slot, out List<ulong>? dates))
                            return Ok(BuildUInt64Array(dates));
                    }

                    return new PtpOperationResponse((ushort)PtpResponseCode.InvalidStorageId, 1, [], []);
                }

                case (ushort)SdiOperationCode.GetContentInfoList:
                    return Ok(BuildContentInfoListPage(parameters));

                case (ushort)SdiOperationCode.GetContentData:
                    return await BuildContentDataAsync(parameters).ConfigureAwait(false);

                case (ushort)SdiOperationCode.GetContentCompressedData:
                {
                    uint contentId = parameters[0];
                    uint slot = parameters[1] >> 24;
                    ushort fileId = (ushort)(parameters[1] & 0xFF);
                    var type = (SdiCompressedDataType)parameters[2];
                    lock (_state)
                    {
                        if (_state.Compressed.TryGetValue((slot, contentId, fileId, type), out byte[]? data))
                            return Ok(data);
                    }

                    return new PtpOperationResponse((ushort)PtpResponseCode.InvalidParameter, 1, [], []);
                }

                default:
                    throw new InvalidOperationException(
                        $"模拟相机未实现操作 0x{request.OperationCode:X4}");
            }
        }

        public async ValueTask<PtpOperationResponse[]> ExecuteBatchAsync(
            ReadOnlyMemory<PtpOperationRequest> requests,
            CancellationToken cancellationToken = default)
        {
            if (requests.IsEmpty) throw new ArgumentException("empty batch", nameof(requests));
            var responses = new PtpOperationResponse[requests.Length];
            for (int i = 0; i < requests.Length; i++)
            {
                PtpOperationResponse response = await ExecuteAsync(requests.Span[i], cancellationToken)
                    .ConfigureAwait(false);
                responses[i] = response;
                if (!response.IsOk) return responses[..(i + 1)];
            }

            return responses;
        }

        public async IAsyncEnumerable<PtpEventPacket> ReadEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (PtpEventPacket packet in _events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return packet;
        }

        public void PublishEvent(ushort eventCode, uint transactionId, params uint[] parameters)
            => _events.Writer.TryWrite(new PtpEventPacket(eventCode, transactionId, parameters));

        public void Fail(Exception error)
        {
            Volatile.Write(ref _connected, 0);
            _events.Writer.TryComplete(error);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref _connected, 0);
                _events.Writer.TryComplete();
            }

            return ValueTask.CompletedTask;
        }

        private static PtpOperationResponse Ok(byte[]? data = null, params uint[] parameters)
            => new((ushort)PtpResponseCode.Ok, 1, parameters, data ?? []);

        private byte[] BuildExtDeviceInfo()
        {
            var writer = new PtpBinaryWriter();
            writer.WriteUInt16(0x012C);
            writer.WriteUInt16Array([]);
            writer.WriteUInt16Array([]);
            return writer.ToArray();
        }

        private byte[] BuildPropertiesPayload()
        {
            var entries = new List<(ushort Code, ulong Value, SdiDataType Type)>();
            lock (_state)
            {
                if (_state.RegenerateTimes.TryGetValue(1, out ulong slot1))
                    entries.Add(((ushort)SdiPropertyCode.ContentInfoListRegenerateTimeSlot1, slot1, SdiDataType.UInt64));
                if (_state.RegenerateTimes.TryGetValue(2, out ulong slot2))
                    entries.Add(((ushort)SdiPropertyCode.ContentInfoListRegenerateTimeSlot2, slot2, SdiDataType.UInt64));
            }

            var writer = new PtpBinaryWriter();
            writer.WriteUInt64((ulong)entries.Count);
            foreach ((ushort code, ulong value, SdiDataType type) in entries)
            {
                byte[] encoded = SdiPropValue.FromUnsigned(type, value).Encode();
                writer.WriteUInt16(code);
                writer.WriteUInt16((ushort)type);
                writer.WriteByte(0);
                writer.WriteByte((byte)SdiPropEnableStatus.Enabled);
                writer.WriteBytes(encoded);
                writer.WriteBytes(encoded);
                writer.WriteByte((byte)SdiPropFormFlag.None);
            }

            return writer.ToArray();
        }

        private byte[] BuildContentInfoListPage(uint[] parameters)
        {
            uint slot = parameters.Length > 3 ? parameters[3] & 0xFF : 0;
            ulong createTime = parameters.Length > 1
                ? parameters[0] | ((ulong)parameters[1] << 32)
                : 0UL;
            uint limit = parameters.Length > 2 ? parameters[2] : 200;
            List<ContentInfo> page;
            lock (_state)
            {
                if (!_state.Contents.TryGetValue(slot, out List<ContentInfo>? all))
                    return BuildContentListPayload(slot, [], _state.BaseDataTime);
                ulong localTime(ContentInfo content)
                    => content.CreationDateTimeLocalTime != 0
                        ? content.CreationDateTimeLocalTime
                        : content.CreationDateTime;
                page = all
                    .Where(content => localTime(content) >= createTime)
                    .OrderBy(localTime)
                    .ThenBy(content => content.ContentId)
                    .Take((int)Math.Min(limit, (uint)all.Count))
                    .ToList();
            }

            int requestIndex = _state.NextContentInfoRequest();
            ulong dataTime;
            lock (_state)
                dataTime = _state.BaseDataTime + (ulong)requestIndex * _state.DataTimeStep;
            return BuildContentListPayload(slot, page, dataTime);
        }

        private async ValueTask<PtpOperationResponse> BuildContentDataAsync(uint[] parameters)
        {
            uint contentId = parameters[0];
            uint slot = parameters[1] >> 24;
            ushort fileId = (ushort)(parameters[1] & 0xFF);
            ulong offset = parameters[2] | ((ulong)parameters[3] << 32);
            uint maxBytes = parameters[4] & 0x7FFF_FFFFu;
            byte[] payload;
            lock (_state)
            {
                if (!_state.Files.TryGetValue((slot, contentId, fileId), out payload!))
                    throw new InvalidOperationException(
                        $"模拟相机缺少文件负载 slot={slot} content={contentId} file={fileId}");
            }

            int chunkIndex = _state.NextChunkRequest();
            _state.ChunkHook?.Invoke(chunkIndex, offset);
            Task? gate = _state.ChunkGate;
            TaskCompletionSource? entered = _state.ChunkEntered;
            if (gate is not null && entered is not null)
            {
                entered.TrySetResult();
                await gate.ConfigureAwait(false);
            }

            if (offset >= (ulong)payload.Length)
                return Ok([]);
            int count = (int)Math.Min(maxBytes, (ulong)payload.Length - offset);
            byte[] chunk = payload.AsSpan((int)offset, count).ToArray();
            return Ok(chunk, 0, 0);
        }
    }

    private sealed record FakeRequest(ushort OperationCode, uint[] Parameters);

    private static byte[] BuildContentListPayload(uint slot, IReadOnlyList<ContentInfo> contents, ulong dataTime)
    {
        var writer = new PtpBinaryWriter();
        writer.WriteUInt16(100);
        writer.WriteUInt16(0);
        writer.WriteUInt64(dataTime);
        writer.WriteBytes(FilledBytes(64, 0x11));
        writer.WriteBytes(FilledBytes(64, 0x22));
        writer.WriteUInt32(slot);
        writer.WriteUInt32((uint)contents.Count);
        foreach (ContentInfo content in contents)
        {
            writer.WriteUInt32(content.ContentType);
            writer.WriteUInt32(content.ContentId);
            writer.WriteUInt32(content.DirNumber);
            writer.WriteUInt32(content.FileNumber);
            writer.WriteUInt32(content.GroupType);
            writer.WriteUInt32(content.GroupId);
            writer.WriteUInt32(content.Representative);
            writer.WriteUInt64(content.CreationDateTime);
            writer.WriteUInt64(content.ModificationDateTime);
            writer.WriteUInt64(content.CreationDateTimeLocalTime);
            writer.WriteUInt64(content.ModificationDateTimeLocalTime);
            writer.WriteInt32(content.Rating);
            writer.WriteUInt32(content.ProtectionStatus);
            writer.WriteUInt32(content.DummyContent);
            writer.WriteUInt32((uint)content.Shotmarks.Length);
            writer.WriteBytes(content.Shotmarks);
            writer.WriteUInt32((uint)content.Files.Count);
            foreach (ContentFileInfo file in content.Files)
            {
                byte[] path = Encoding.UTF8.GetBytes(file.FilePath);
                writer.WriteUInt16(file.FileId);
                writer.WriteUInt16(0);
                writer.WriteUInt32((uint)path.Length);
                writer.WriteBytes(path);
                writer.WriteUInt32(file.FileFormat);
                writer.WriteUInt64(file.FileSize);
                writer.WriteBytes(file.Umid);
                if (file.ImageParam is null)
                {
                    writer.WriteUInt32(0);
                }
                else
                {
                    writer.WriteUInt32(1);
                    writer.WriteUInt32(file.ImageParam.Width);
                    writer.WriteUInt32(file.ImageParam.Height);
                }

                writer.WriteUInt32(0);
                writer.WriteUInt32(0);
            }
        }

        return writer.ToArray();
    }

    private static ContentInfo MakeContent(
        uint contentId,
        uint dirNumber,
        uint fileNumber,
        ulong localTimeMs,
        ulong utcTimeMs,
        int rating,
        params ContentFileInfo[] files)
        => new(
            ContentType: 1,
            ContentId: contentId,
            DirNumber: dirNumber,
            FileNumber: fileNumber,
            GroupType: 0,
            GroupId: 0,
            Representative: 0,
            CreationDateTime: utcTimeMs,
            ModificationDateTime: utcTimeMs,
            CreationDateTimeLocalTime: localTimeMs,
            ModificationDateTimeLocalTime: localTimeMs,
            Rating: rating,
            ProtectionStatus: 0,
            DummyContent: 0,
            Shotmarks: [],
            Files: files);

    private static ContentFileInfo MakeFile(
        ushort fileId,
        string filePath,
        ContentFileFormat format,
        ulong size,
        byte[] umid,
        ContentImageParam? imageParam)
        => new(fileId, filePath, (uint)format, size, umid, imageParam, null, null);

    private static byte[] FilledBytes(int length, byte value)
    {
        byte[] bytes = new byte[length];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static byte[] BuildPatternBytes(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)((i * 37 + 11) & 0xFF);
        return bytes;
    }

    private static ulong WallClockMs(
        int year, int month, int day, int hour, int minute, int second)
        => (ulong)new DateTimeOffset(
            DateTime.SpecifyKind(new DateTime(year, month, day, hour, minute, second), DateTimeKind.Utc))
            .ToUnixTimeMilliseconds();

    private static byte[] BuildUInt64Array(IReadOnlyList<ulong> values)
    {
        var writer = new PtpBinaryWriter();
        writer.WriteUInt32((uint)values.Count);
        foreach (ulong value in values)
            writer.WriteUInt64(value);
        return writer.ToArray();
    }

    private static IReadOnlyList<PhotoGroup> BuildGroups(IReadOnlyList<IFileRef> files)
    {
        var rules = new[]
        {
            new PhotoFormatRule("raw", "RAW", [".arw"], true),
            new PhotoFormatRule("hif", "HIF", [".hif"], true),
            new PhotoFormatRule("jpg", "JPG", [".jpg"], true),
        };
        var images = files.Select(file => new ImageFile(file)).ToList();
        var map = PhotoGroupMap.Build(images, mergeSameName: true, rules);
        return map.Groups.ToArray();
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(15).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("等待条件超时");
            await Task.Delay(15).ConfigureAwait(false);
        }

        return true;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MemoryCameraCredentialStore : ICameraCredentialStore
    {
        private readonly Dictionary<string, CameraSshCredentials> _credentials = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _fingerprints = new(StringComparer.Ordinal);

        public Task<CameraSshCredentials?> GetSshCredentialsAsync(
            string profileId, CancellationToken cancellationToken = default)
            => Task.FromResult(_credentials.TryGetValue(profileId, out var value) ? value : null);

        public Task SaveSshCredentialsAsync(
            string profileId, CameraSshCredentials credentials, CancellationToken cancellationToken = default)
        {
            _credentials[profileId] = credentials;
            return Task.CompletedTask;
        }

        public Task DeleteSshCredentialsAsync(string profileId, CancellationToken cancellationToken = default)
        {
            _credentials.Remove(profileId);
            return Task.CompletedTask;
        }

        public Task<string?> GetHostKeySha256Async(string profileId, CancellationToken cancellationToken = default)
            => Task.FromResult(_fingerprints.TryGetValue(profileId, out string? value) ? value : null);

        public Task SaveHostKeySha256Async(
            string profileId, string sha256Fingerprint, CancellationToken cancellationToken = default)
        {
            _fingerprints[profileId] = sha256Fingerprint;
            return Task.CompletedTask;
        }

        public Task DeleteHostKeySha256Async(string profileId, CancellationToken cancellationToken = default)
        {
            _fingerprints.Remove(profileId);
            return Task.CompletedTask;
        }
    }

    private sealed class StubContentProvider : IPtpContentAccessProvider
    {
        public bool IsAvailable => true;

        public event Action? SessionTerminated
        {
            add { }
            remove { }
        }

        public Task<PtpContentSession> RequireContentSessionAsync(uint slotId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("层 3 元数据用例不应访问内容客户端");

        public Task<bool> TryReconnectAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
