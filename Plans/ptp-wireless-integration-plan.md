# Sony 无线相机接入实施计划（iOS 首发 · Phase 1）

> **分支**：`ptp-connect`  
> **上游调研**：[Sony 相机无线连接规范调研与独立框架架构设计](sony-wireless-research.md) · [Sony 相机连接引导计划草案](sony-camera-connection-guide-plan.md)  
> **协议底座**：平级仓库 `../PtpRemote`（Phase 0–3 核心库已完成，Release 零警告构建通过，1,349 项单测与离线回放用例全部通过）  
> **UI 与规范节奏声明**：核心行为契约（菜单入口语义、SSH 防降级安全策略、方案 A 星级库边界、断线重连语义与星级同步显式授权）在 M0 先行冻结；界面布局、视觉细节与引导文案暂不锁死，允许在 iOS 真机体验后迭代微调，于 M5 定稿回写 `Design/spec/` 与 `Design/platforms.md`。

---

## 1. 目标与已确认的产品边界

本期在 `PhotoViewer` 中打通**基于 Wi-Fi 的 Sony PTP 3 无线看片选片完整闭环**，以 **iOS / iPadOS** 为首个完整交互端，同时保持共享核心（B0–B3）完全平台中立，为后续 macOS / Windows / Android 复用铺平道路。

### 1.1 一期范围（做什么）

| 维度 | 确认口径 |
|---|---|
| **传输链路** | 无线 Wi-Fi（PTP/IP + SSH 2.0 Access Authentication，兼容无 SSH 设备的显式配对/直连回退）；不引入 USB / WPD / BLE |
| **首发平台** | 共享核心跨平台实现；原生网络、Keychain 安全存储与 UI 从 **iOS / iPadOS** 首发 |
| **菜单入口** | 在「更多」菜单与主图长按菜单的「打开」组中，于「打开文件夹…」正下方、「分享」正上方新增固定项「连接相机…」（由能力位控制，一期仅 iOS 启用） |
| **连接引导流程** | 浮窗（iOS `PageSheet`）引导：快速连接历史相机，或选择相机品牌（一期开放 Sony，架构保留多品牌扩展）→ 机身设置指引 → 发现/直连（相机热点单播 `192.168.122.1` + 手动 IP + 预留 SSDP 组播）→ SSH 凭据与主机指纹核对 |
| **内容范围选择** | 连好后选择 **卡槽（多卡槽时展示，单卡槽自动直入）+ 拍摄日期（来自 `0x923B`，按相机墙钟选单日或“全部照片”）**，随后进入常规看片选片流程 |
| **星级策略（方案 A）** | 相机协议只读源**默认启用 `library.db` 读写**（本地可写目录与普通只读本地卷维持既有默认行为不变），看片时读取协议星级并允许打星入库；同步在工具页开放「星级同步」（遵守 `TOOLS-07` / `RSYNC-03` 显式授权），支持插卡/读本地目录后批量写回原片 |
| **导出方式** | 复用既有移动端「分享」（`MENU-09`：原文件 JPG/HIF/ARW 分享与「转换 JPG」分享），优先复用有效本地物化缓存避免同修订重复拉流 |
| **破坏性操作** | **不做相机端删除**（`Capabilities.Delete = Unsupported`） |

### 1.2 明确排除（本期不做）

- USB / WPD / ImageCaptureCore 有线连接与 BLE 配网/唤醒；
- 遥控拍摄、实时取景（Live View）、联机即时回传（Tether，留待 Phase 2）；
- 相机端删图（`0x9250`）、独立「批量导入到本地文件夹」管理界面；
- macOS / Windows / Android 端相机连接 UI（仅保证四端双版构建与门禁零回归）。

---

## 2. 总体架构与分层落点（严格满足 ARCH-01 / APP-04）

### 2.1 命名空间与单向依赖拓扑

```mermaid
flowchart TD
    B4_iOS["B4 PhotoViewer.iOS\niOSCameraNetworkContext · iOSCameraCredentialStore\niOSCameraConnectSheet · iOSRatingSyncView\n(直接装配 NativeCameraConnectPresenter)"]
    B3_VM["B3 ViewModels.*\nViewModels.Camera(连接引导状态机) · ViewModels.Hosting\nViewModels.Main(FolderViewModel/Menu) · ViewModels.Tools(RatingSync)"]
    B3_Boot["B3 PhotoViewer.Bootstrap\nAppBootstrap 可选槽(仅引用 B0-B2，零引用 ViewModels)"]
    B2["B2 Core.Image / Core.Rating / Core.Library\nBitmapLoader(物化) · PhotoLoadSession(QuickPreview)\nPhotoRatingCoordinator & PhotoGroupMap(统一有效策略)"]
    B1_Remote["B1 Core.Remote.Ptp\nPtpCameraConnectionService · PtpCameraFolderRef\nPtpCameraFileRef · PtpContentReadStream · SavedCameraStore"]
    B1_IO["B1 Core.Storage.IO\nMaterializedFileCache(对接 IMaterializeDownloadProvider)"]
    B0_Remote["B0 Core.Remote\nICameraConnectionManager · ICameraNetworkContext\nICameraCredentialStore · CameraModels"]
    B0_Storage["B0 Core.Storage\nIFileRef · IFolderRef · IFileMaterializer · IRemoteFolderSession\nIMaterializeDownloadProvider · ILogicalPhotoGroupProvider\nIPrefetchedMetadataProvider · IEmbeddedThumbnailProvider"]
    PtpLib["外部独立库 PtpRemote\nPtpRemote.Sdi · PtpRemote.Transport.Ssh\n(传递引用 Abstractions / Ptp)"]

    B4_iOS --> B3_VM
    B4_iOS --> B3_Boot
    B4_iOS --> B1_Remote
    B4_iOS --> B0_Remote
    B3_Boot --> B2
    B3_Boot --> B1_Remote
    B3_Boot --> B1_IO
    B3_VM --> B2
    B3_VM --> B0_Remote
    B3_VM --> B0_Storage
    B2 --> B1_IO
    B2 --> B0_Storage
    B1_Remote --> B0_Remote
    B1_Remote --> B0_Storage
    B1_Remote --> PtpLib
```

- **新增命名空间登记（同步更新 [Design/backend/00-architecture.md](../Design/backend/00-architecture.md) 与 [Tools/CoreContractCheck/ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs)）**：
  - `PhotoViewer.Core.Remote` → **B0**（纯契约与不可变值模型，仅依赖 B0 `Core.Storage` / `Core.Platform`）；
  - `PhotoViewer.Core.Remote.Ptp` → **B1**（Sony PTP 3 适配实现，仅依赖 B0 与外部 `PtpRemote.*`，与 `Core.Storage.IO` 同层无环）；
  - `PhotoViewer.ViewModels.Camera` → **B3**（相机连接引导状态机与列表投影，在 `ArchitectureDependencyChecks` 中追加 `ViewModels.Camera → ViewModels.Main*` 零反向依赖门禁）。
- **严守 `APP-04` 装配边界**：
  - `PhotoViewer.Bootstrap` **禁止引用任何 `PhotoViewer.ViewModels.*` 类型**；因此 `NativeCameraConnectPresenter` 放在 `ViewModels.Hosting`，由 B4 平台壳层直接初始化（沿用 [NativeWindowPresenter.cs](../PhotoViewer/ViewModels/Hosting/NativeWindowPresenter.cs) 的模式），绝不注册到 `AppBootstrap`。
  - `IFileMaterializer` 留在 B0 `Core.Storage`，实例由 B3 `AppBootstrap` 装配后**向下注入** B2（`BitmapLoader` / `PhotoShareJpegExporter`），B2 不反引 B3。

### 2.2 `PtpRemote` 工程定位与双版构建兼容

- **兼容常规克隆与 Worktree**：当前工作树位于 `/Users/xiaojh/Git/PhotoViewer-worktrees/ptp-connect`（`../PtpRemote` 不存在，实际位于 `../../PtpRemote`）。在 [Directory.Build.props](../Directory.Build.props) 中按优先级自动解析 `PtpRemoteRoot`（显式传入参数/环境变量 → `$(MSBuildThisFileDirectory)../PtpRemote` → `$(MSBuildThisFileDirectory)../../PtpRemote`），并新增 `BeforeTargets="Restore;PrepareForBuild"` 的 `Exists` 门禁检查，缺失时给出明确路径与配置指引。
- **精简项目引用**：[PhotoViewer/PhotoViewer.csproj](../PhotoViewer/PhotoViewer.csproj) 仅需引用 `PtpRemote.Sdi.csproj` 与 `PtpRemote.Transport.Ssh.csproj`（自动传递引用 `PtpRemote.Abstractions` 与 `PtpRemote.Ptp`），不引用 USB / WPD 工程。
- **依赖与两版隔离核验**：`SSH.NET 2026.0.1` 传递引入 `BouncyCastle.Cryptography 2.7.0` 与 `Microsoft.Extensions.Logging.Abstractions 8.0.3`（宿主中央版本为 `10.0.5`）。M0 同步核验 `standard` 与 `ai` 两版还原、依赖统一与四端构建，避免 `bin/obj` 污染；后续发布期切为版本化 NuGet 包（锁定 commit/semver）。

### 2.3 `AppBootstrap` 可选装配槽清单

在 [AppPlatformSlot.cs](../PhotoViewer/Bootstrap/AppPlatformSlot.cs) 与 [AppBootstrap.cs](../PhotoViewer/Bootstrap/AppBootstrap.cs) 增补可选槽（不列入 `RequiredSlots`），并同步更新 `AllSlots`、`CaptureSnapshot`、`ImplementationOf`、冻结守卫、验收隔离窗口与 [BootstrapAssemblyChecks.cs](../Tools/CoreContractCheck/BootstrapAssemblyChecks.cs)：
- `FileMaterializer`（可选；未注入时由默认懒初始化兜底，按平台缓存目录规则落盘，见 §4.3）；
- `CameraConnectionManager`（可选；**未接入相机能力的平台保持 `null`，整体视作相机能力不可用**，避免在未接入平台误用默认允许组播的 `DefaultPlatformNetworkContext`）。

---

## 3. 共享层核心改造（B0–B3）

### 3.1 可靠物化下载契约与单次传输管线

针对 `MaterializedFileCache`（仅凭 `.partial` 长度 + `CanSeek` 续传）与 Sony 官方断点续传规范（需核验 `UMID`、`SlotId`、`FileSize`、`DataTime == ContentInfoListRegenerateTime` 与 journal 已提交偏移）的语义差异，采用清晰的职责分离：

1. **B0 契约扩展（[FileMaterializer.cs](../PhotoViewer/Core/Storage/FileMaterializer.cs)）**：
   - `IFileMaterializer` 新增 `IMaterializedFile? TryAcquireCompleted(IFileRef file)`（**零网络下载**查询已完整落地的本地缓存租约，供 EXIF 补全、分享优先命中等只读查缓存场景使用）；
   - 新增可选接口 `IMaterializeDownloadProvider`（由 `PtpCameraFileRef` 实现）：
     ```csharp
     public interface IMaterializeDownloadProvider
     {
         Task DownloadToFileAsync(
             string stagingFilePath,
             string resumeWorkspaceDirectory,
             CancellationToken cancellationToken);
     }
     ```
2. **职责分工（消除两套 `.partial` 冲突）**：
   - **`MaterializedFileCache`**：负责内容键（`StorageId + Size + Revision`）、单飞去重、等待者引用计数取消、防回收租约、LRU 容量裁剪、专属缓存子目录与完整文件原子改名发布；同时对遗留未完成临时目录设独立过期/容量清理策略（防止大量取消或换卡导致半成品长期占满磁盘）。
   - **`PtpCameraFileRef`（实现 `IMaterializeDownloadProvider`）**：内部直接复用 `PtpRemote` 已验证的 [ResumableContentDownloader](/Users/xiaojh/Git/PtpRemote/src/PtpRemote.Sdi/Contents/ResumableContentDownloader.cs)（含 76 字节 FNV-1a 校验 `.journal`、`UMID`/`SlotId`/`FileSize`/`DataTime == ContentInfoListRegenerateTime` 新鲜度验证、异常截断与跨重连重新定位最新列表），验证完整后交由 `MaterializedFileCache` 原子落位发布。
   - **`PtpContentReadStream`**：仍保留作为 `OpenReadAsync()` 的流式实现，内部改用 **`SdiContentClient.GetContentDataChunkAsync`** 按 2 MiB 分块按需拉取（不误用一口气拉到底的 `DownloadContentFileAsync`），用于确实需要流接口的场景。
3. **区分三种文件引用用途（避免短路完整 EXIF 与重复拉流）**：
   - **原始逻辑引用（`PtpCameraFileRef`）**：保留 `IPrefetchedMetadataProvider` / `IEmbeddedThumbnailProvider`、`Profile = RemoteProtocol`，用于目录列表、缩略图、身份与协议星级；
   - **物化解码引用（`MaterializedFileRef`）**：包装 `(original, lease)`，透传 `StorageId`、`Name`、`Capabilities`、`Profile`，`TryGetLocalPath()` 返回保留原扩展名的 `lease.LocalPath`，**不实现 `IPrefetchedMetadataProvider`**（确保下游解码器/WIC 如需读真实容器方向时读本地文件头而不是被预取信息短路，且 `GetParentAsync` 返回 `null` 防止触发远程 sidecar 目录扫描）；
   - **全链路单次传输保证**：
     - [InflightDecodeCoordinator.cs](../PhotoViewer/Core/Image/InflightDecodeCoordinator.cs)（Proxy/Full 解码及尺寸估算）、[AnalysisImageFacade.cs](../PhotoViewer/Core/Image/AnalysisImageFacade.cs)（`GetLogicalDisplaySizeAsync` 与工作集估算）与 [ExifLoader.cs](../PhotoViewer/Core/Exif/ExifLoader.cs)（`TryGetDimensionsAsync`）：对 `RemoteProtocol` 文件**优先消费预取 `PixelSize` 做尺寸与内存估算**，绝不在解码前额外开远程流；真正需要像素或容器头时统一先 `MaterializeAsync` 再入解码许可（不长期持内存许可空等无线下载）；
     - 同一修订、同一文件在缓存有效期内，看图 → 放大 100% → 开分析栏 → 分享原文件 / 转 JPG 全部命中同一本地缓存文件，**零二次 Wi-Fi 传输**（注：同组 RAW 与 HIF/JPG 为两个独立文件，各自按需物化）。
   - **已物化后的完整 EXIF 补全**：当 `TryAcquireCompleted` 命中且用户查看当前图完整 EXIF 时，从本地缓存文件解析光圈/快门/ISO/镜头/焦距/对焦点并**增量合并**到当前 `ImageFile.ExifData`（不覆盖既有 `Protocol` 星级来源与协议身份，绕开 `IsExifLoaded` 简化短路）。

### 3.2 主图顶替预览（`QuickPreview`）对齐平台渲染与状态机

- **与本地 RAW 顶替预览互斥**：[PhotoLoadSession.cs:325](../PhotoViewer/Core/Image/PhotoLoadSession.cs:325) 判断顺序调整为：**先判断远端 `IEmbeddedThumbnailProvider`**（通过受控的能力解析，确保经 `RevisionFreshFileRef` 包装刷新后仍可取到内层 `IEmbeddedThumbnailProvider`），命中则走协议 Screennail 顶替分支，不再误入本地 `ApplePresentationDecoder.HasQuickPreview`（其 `RequireLocalPath` 会对远端 ARW 失败）。
- **合规色彩与编码（满足 Apple Metal 约束）**：
  - [MetalPhotoRenderer.cs:123](../PhotoViewer.Apple/MetalPhotoRenderer.cs:123) 仅接受 `(RgbaF16, LinearSrgb)` 与 `(Rgba8, DisplayP3)`；
  - 协议 Screennail JPEG 经 `SkiaImageCodec` 解码后，**必须按 `BitmapLoader` 当前展示编码策略经 [ColorEngine.cs](../PhotoViewer/Core/Color/ColorEngine.cs)（`ToScRgb16` / `ToDisplayEncoding`）完成真实色彩空间转换**，不得直接投递 `Bgra32` 或 sRGB `Rgba8`；
  - **方向与源尺寸不双旋转**：保留 Screennail 未旋转像素尺寸（或已按流内 EXIF 方向归正后将 `Orientation` 置为 `1`），并以预取 `PixelSize`（可得时）或解码尺寸作为逻辑源几何，纳入 `MemoryGovernor` 准入记账；
  - **复用既有 `LoadQuickPreviewAsync` 交付框架**：只抽换像素解码委托，完整复用代际检查、`storageEpoch`、`EnhanceDetachedAsync` 原子增强、真图抢先到达丢弃、真图失败撤下与租约释放。
- **调度目标与并发控制**：胶片栏缩略图与主图 Screennail 均在 L3 `Thumbnail` 通道调度；对同一文件同档位做请求去重、切图/离屏及时取消，验收指标设为**可测量的优先调度与首帧耗时**（记录 Screennail 首帧时间、块耗时、取消残留量）。

### 3.3 `Core.Remote`（B0）与 `Core.Remote.Ptp`（B1）核心模型与身份边界

#### 三类身份严格分离（杜绝跨目录误合并与全零碰撞）

| 身份域 | 构造规则 | 用途 |
|---|---|---|
| **存储身份（`StorageId`）** | `StorageItemId.FromProvider("sony-ptp", $"{deviceKey}/{mediaKey}/{slot}/{entryKey}/{fileId}")`：<br>• `deviceKey`：有效非零 `Serial`（否则取设备档案 ID）；<br>• `mediaKey`：`PhysicalMediaId`/`DatabaseId` 摘要（非全零时，否则绑定当前会话代际）；<br>• `entryKey`：有效非零 32B `UMID`（否则绑定 `sessionEpoch:dirNumber:contentId`，并关闭跨连接断点续传） | 展示缓存键、物化缓存键、去重键（彻底规避全零 `Serial`/`UMID` 碰撞） |
| **逻辑分组键（`ILogicalPhotoGroupProvider`）** | 新增 B0 可选接口，由 `PtpCameraFileRef` 返回 `"{mediaKey}/{slot}/{dirNumber}/{contentId}"`；[PhotoGroupMap.cs:349](../PhotoViewer/Core/Library/PhotoGroupMap.cs:349) 在同名合并开启时**优先按逻辑分组键合并**，未实现该接口的本地文件保持原文件名主干逻辑 | 精准配对同一 `ContentInfo` 下的 `ARW + JPG/HIF`，避免 `100MSDCF/DSC00001` 与 `101MSDCF/DSC00001` 被扁平误合并 |
| **跨介质资产身份（`PhotoIdentityProbe`）** | `CreationDateTimeLocalTime` 作为相机墙钟字面量（`DateTimeKind.Unspecified`，严禁按手机时区转换）；UTC 与 Local 均有效时才计算 `CaptureTzOffset`；`OriginalStem` 经 `PhotoIdentityProbe.StemFromFileName(Path.GetFileName(file.FilePath))` 生成；`PtpUmid` 仅在非全零时填充；**不将当前连接机身型号/序列号强行写入每张卡内照片**（防止混用存储卡造成 L2 机型/序列号不匹配） | `library.db` 资产关联与后续读卡「星级同步」L1–L3 确定性匹配 |

#### 协议星级与日期桶分页语义修正

- **协议星级正确映射**（核对 [ContentInfoModels.cs:129](/Users/xiaojh/Git/PtpRemote/src/PtpRemote.Sdi/Contents/ContentInfoModels.cs:129) 与 [protocol-wire-spec.md:240](/Users/xiaojh/Git/PtpRemote/docs/protocol-wire-spec.md:240)）：
  - Sony `Rating == -1`（N/A 不可用）→ `PrefetchedRating` 为 `null`（`Missing`，**绝不映射为 `Rejected`**）；
  - Sony `Rating == 0`（Unrated）→ `new PrefetchedRating(0)`（按现有未评口径处理）；
  - Sony `Rating` `1..5` → `new PrefetchedRating(value)`（`Rated`）。
- **日期桶与分页精确语义**：
  - `SdiCameraClient.CreateBrowser(slot, pageSize: 200, useLocalTime: true)` **显式启用 `useLocalTime: true`**，与 `0x923B` 返回的 Local Unix 毫秒对齐；
  - 枚举使用 **`GetPageAsync`**（而非隐藏 `DatabaseInfo` 与 `HasPossibleGap` 的 `EnumerateAsync`），把每页真实的 `DatabaseInfo.DataTime`、`PhysicalMediaId`、`DatabaseId` 精确绑定到该页产出的 `PtpCameraFileRef` 上；
  - 选定单日时以日期桶原值为下界，并按相机墙钟设定次日 `00:00:00` 半开上界 `[dayStart, nextDayStart)`，避免跨日多扫；选“全部”从最早有效日期桶开始；
  - 缓存卡槽探测顺带取回的 `0x923B` 日期列表，避免选卡槽后重复发同一轮 `0x923B`。

### 3.4 远端会话状态机、断线重连与目录所有权

- **存储错误与状态转换**：
  - 在 [StorageException.cs](../PhotoViewer/Core/Storage/StorageException.cs) 正式新增 `StorageError.Disconnected` 并纳入 `IsAvailabilityFailure`（与对应 `StatusMessages` 文案），不引用未定义枚举；
  - 建立完整会话代际状态机：
    ```text
    Connected(gen=N)
      → Reconnecting（保留当前画面，静默缓冲/提示重连中，不立即误触 STATE-05）
      → Connected(gen=N+1)（验证介质/槽位与 DataTime，刷新文件引用与浏览器，不长期捕获旧 SdiContentClient）
      → Faulted（自动重连耗尽 / 拔卡 / 不可恢复 → 触发 IRemoteFolderSession.Disconnected → 进入 STATE-05）
    ```
  - 同步响应 `ContentInfoListChanged (0xC234)`、`StoreRemoved (0x4005)`、`StoreAdded (0x4004)`：拔卡立即失效当前范围并提示重选或进入 `STATE-05`。
- **目录与连接所有权交接**：
  - `PtpCameraFileRef` 只持有设备/会话代理与不可变文件定位描述（`SlotId`/`ContentId`/`FileId`/`Umid`/`DataTime`），每次 I/O 动态取当前活动会话，绝不强引用已过期的 `SdiContentClient`；
  - `FolderAvailabilityMonitor` 收到 `Disconnected` 后取消共享访问令牌并进入 `STATE-05`；用户点「重新连接」成功后，走完整目录恢复流（新建 `FolderLoadSession`、新访问令牌与新文件引用），绝不复用已取消的旧令牌；
  - 切回本地目录时，遵循 `STOR-06` 交接纪律：**仅在新目录成功提交快照后**才优雅关闭并释放被取代的相机会话（打开本地目录失败时保留当前相机浏览态）；同一相机切换日期/卡槽时复用已有会话。
  - `PtpCameraFolderRef.StorageId` 编码包含 `deviceKey / mediaKey / slot / dateScope`，确保切日期/切卡槽被正确识别为不同目录、同范围重复打开遵循 `OpenCoordinator` 原地刷新语义。

### 3.5 星级数据库方案 A（统一策略）与「星级同步」安全作用域

1. **统一有效星级策略（覆盖读写/展示/筛选/补齐/清理全链路）**：
   - 抽离统一判定函数 `EffectiveRatingDatabasePolicy`（按文件/组判定，而非仅改两个布尔属性）：
     - **协议只读源**（`file.Profile.Tier == StorageAccessTier.RemoteProtocol`）：隐式启用 `library.db` 读写与展示优先（即使全局 `IsRatingDatabaseExposed == false` 或用户设置关），普通本地只读 SD 卡与本地可写目录**不受影响**（保持 [SettingsChecks.cs:199](../Tools/CoreContractCheck/SettingsChecks.cs:199) 约束零破坏）；
     - `PhotoRatingCoordinator` 的写入、读取、后台补齐、目录切换清理与刷新全部共用该策略；切回本地目录时立即停止协议源补齐并清理协议态残留；
     - `ResolveRatingOrigin` 直接结合 `file.Profile.Tier == StorageAccessTier.RemoteProtocol` 判定 `RatingOriginKind.PtpRate`，不依赖尚未加载完成的 `RatingSources`；
     - 重连生成新 `ImageFile` 实例或列表刷新时重置对应 `_databaseRatingQueried` 代际，避免新实例被误跳过查询。
2. **「星级同步」安全作用域租约与目录扫描修补（解决 P0-6 & P0-7）**：
   - 在 [IToolsHost](../PhotoViewer/ViewModels/Tools/ToolsHostPorts.cs:12) 新增窄存储访问租约端口 `IStorageAccessSession? AcquireStorageAccess(IStorageItemRef item)`（由 B3 转发给 `AppBootstrap.StorageAccessSessionFactory`）；
   - `RatingSyncViewModel` 为每个已添加的目录作用域持有独立 `IStorageAccessSession` 租约，生命周期覆盖扫描、Dry-Run 规划、批量写入、写后验证与重扫；移除目录/取消/释放工具时在写入结束后成对释放；
   - **DCIM 目录选择与子目录处理**：因现有 [LocalStorageRefs.cs:270](../PhotoViewer/Core/Storage/IO/LocalStorageRefs.cs:270) 与 [RatingSyncWorkspaceBuilder.cs:268](../PhotoViewer/Core/Rating/Sync/RatingSyncWorkspaceBuilder.cs:268) 均为非递归枚举，为兼容摄影师选 SD 卡 `DCIM` 根目录的高频场景，在同步工作区扫描中提供受控的一级子目录展开（保留每个子目录真实直接父 `IFolderRef` 与安全作用域权限，用于正确解析同目录 `.xmp` sidecar），同时保持单照片目录（如 `100MSDCF`）直接可用；
   - **严守 `TOOLS-07` / `RSYNC-03` 显式授权**：`ToolsViewModel` 挂接 `RatingSyncViewModel`；iOS 端提供清晰可控的「从星级数据库写回」交互（可默认将 `DB` 预选为标准列，但**目标格式列勾选、冲突策略选择（仅填补缺失 / 以标准覆盖）与可选 `.xmp` 新建开关必须由用户显式确认**，并先展示 Dry-Run 差异预览再允许执行）。

### 3.6 菜单目录与设计资产同步链

- [PhotoMenuCatalog.cs](../PhotoViewer/ViewModels/Main/PhotoMenuCatalog.cs) 新增 `PhotoMenuItemId.ConnectCamera`，`Build(...)` 增加默认 `false` 的能力参数 `includeConnectCamera`（不破坏其余端与既有 [PhotoMenuCatalogChecks.cs](../Tools/CoreContractCheck/PhotoMenuCatalogChecks.cs) 断言，并新增启用分支测试）。
- 按项目真实生成链同步资源：
  - 文案：`Design/strings/` → [Tools/generate-strings.py](../Tools/generate-strings.py) → `Strings.g.cs`；
  - 图标：`Design/icons.json` → [Tools/generate-icons.py](../Tools/generate-icons.py) → `IconCatalog.g.cs`（并同步 [AppleSymbolNames.cs](../PhotoViewer.Apple/AppleSymbolNames.cs)、[iOSContextMenus.cs](../PhotoViewer.iOS/Native/iOSContextMenus.cs) 与 [iOSNativeRootViewController.Input.cs](../PhotoViewer.iOS/Native/iOSNativeRootViewController.Input.cs)）。

---

## 4. iOS 平台接线（B4 `PhotoViewer.iOS`）

### 4.1 `iOSCameraNetworkContext`、本地网络权限与后台生命周期

- **锁定 Wi-Fi 与回环隔离**：实现 `IosPlatformNetworkContext` 并统一注入 `SsdpCameraDiscoverer`、`SshNetTunnelProvider` 与 `SdiCameraConnector`：
  - 对相机外部目标构造 `NWParameters.CreateTcp()` + `RequiredInterfaceType = NWInterfaceType.Wifi`，严禁回落蜂窝；
  - 对 `127.0.0.1` / `localhost` 本机回环保持正常回环路由（配合 `SshNetworkBridge` 与 `SshNetTunnel` 本地端口转发）；
  - `NWConnection` 封装流完整实现并行读写、EOF、半关闭、背压、取消与错误分类。
- **首次本地网络权限（Apple TN3179）与异步指纹确认**：
  - 区分“权限弹窗等待（`NWConnection` `waiting`）”“网络不可达”“握手超时”“用户取消”；首次授权期放宽等待窗口并支持授权后自动/一键重试；
  - 主机指纹确认回调支持显式取消、页面关闭收口，并在真机实测停留超 15 秒再确认指纹的超时边界（按需调整 `SshTunnelOptions.ConnectTimeout` 或将“获取未验证指纹展示”与“确认后建连”拆步避免阻塞同步回调导致超时）；
  - 补齐非 SSH 设备的 `AwaitingPairingApproval` 等待态与取消路径。
- **进后台与锁屏协同（`ApplicationActivityGate`）**：
  - `PtpCameraConnectionService` 订阅 [ApplicationActivityGate.Changed](../PhotoViewer/Core/Platform/ApplicationActivityGate.cs)：进入后台时立即停止新下载/枚举/交互认证并优雅暂停或关闭 PTP 连接，避免后台白白耗尽自动重连预算或被系统挂起造成脏连接；回到前台后执行一次受控探测/重连，重连失败再转入 `STATE-05`。

### 4.2 安全凭据与防降级策略（Keychain）

- 实现 `iOSCameraCredentialStore`（`Security.SecKeyChain`，`SecAccessible.AfterFirstUnlockThisDeviceOnly`，按 `PhotoViewerPackageId` 隔离标准版/AI 版）：
  - **主键绑定稳定设备档案 ID**（不以相机热点共享 IP `192.168.122.1` 作主键，IP 仅作可更新的连接地址）；
  - **Keychain 为主机密钥指纹唯一权威真源**（历史档案 JSON 不重复存第二份指纹，杜绝双写分歧）；
  - **SSH 防降级铁律**：历史档案一旦通过 SSH 建立信任，后续连接强制传 `SdiSshMode.Require`；若相机报告关闭 SSH、DID 缺失或指纹变更，**一律中止自动连接并向用户明确提示**，严禁静默降级明文 PTP/IP。

### 4.3 缓存目录、权限与 Release AOT 加固

- **可再生缓存脱离 `Documents`（防 iCloud 备份膨胀）**：iOS 应用数据根位于 `Documents`（见 [iOSNativeShell.cs:319](../PhotoViewer.iOS/Native/iOSNativeShell.cs:319)），物化缓存应落于系统可回收缓存位置（`NSCachesDirectory` 下按版别隔离的 `ptp-materialized/` 专属子目录，或在 `AppDataRoot.CacheDirectory` 下显式打 `NSURLIsExcludedFromBackupKey`），默认上限 `512 MB`，并支持低空间收紧与残留临时目录清理。
- **Info.plist / Entitlements / AOT 实证**：
  - [PhotoViewer.iOS/Info.plist](../PhotoViewer.iOS/Info.plist) 增加中英双语 `NSLocalNetworkUsageDescription`；
  - [PhotoViewer.iOS/PhotoViewer.iOS.csproj:25](../PhotoViewer.iOS/PhotoViewer.iOS.csproj:25) Release 构型为 `MtouchLink=SdkOnly` + `MtouchInterpreter=-all`（全量 AOT），因此**不盲猜 `Linker.xml`**：在 **M0.5** 阶段即跑真实 iOS Release（AOT）包验证 `SSH.NET` + `BouncyCastle.Cryptography` 握手、加密与端口转发，按实测证据精确保活；
  - [PhotoViewer.iOS/Entitlements.plist](../PhotoViewer.iOS/Entitlements.plist) 一期无需改动即可跑通单播，预留 `com.apple.developer.networking.multicast`（待 Apple 审批）与可选 `HotspotConfiguration` 扩展位。

### 4.4 `iOSShareService` 生命周期与租约加固

- 分享请求独立持有 `IMaterializedFile` 租约，将原文件复制到隔离分享临时目录后再释放租约，绝不把短命物化路径直接交给 `UIActivityViewController`；
- 「转换 JPG」固定走真实 Full 解码结果；
- 复用已有 `_shareCts`（[iOSNativeRootViewController.Input.cs:326](../PhotoViewer.iOS/Native/iOSNativeRootViewController.Input.cs:326)）：明确切图时取消未完成分享但保留主图自身的单飞下载，弹分享面板前核对当前页面存活态，并展示轻量“正在准备分享…”提示。

---

## 5. UI 与交互行为草案（初版报审 · 视觉可调、行为先定）

> **说明**：下表先明确各场景的交互行为底线；具体布局、图标与文案可在 iOS 真机体验后迭代微调，M5 定稿后写入 `Design/spec/`。

### 5.1 触发入口与关键边界行为矩阵

| 场景 | 呈现条件与行为规则 |
|---|---|
| **菜单「连接相机…」** | 位于「打开文件夹…」下方、「分享」上方（iOS 启用）；任何状态均可用，点击打开连接浮窗 |
| **浮窗下拉关闭** | 释放浮窗内尚未交接给主屏的试连连接；保留已在主屏浏览中的活动相机会话 |
| **首次本地网络授权** | 展示等待授权提示，支持取消；若用户拒绝则给出前往系统设置开启的恢复路径 |
| **已信任 SSH 设备关闭 SSH / 指纹变更** | 停止自动连接，明确警示（禁止静默回落明文或自动覆盖指纹），由用户显式决策 |
| **非 SSH 设备首次配对** | 展示“请在相机屏幕上确认配对”等待态，支持取消与超时重试 |
| **自动重连期间 vs 最终断线** | 短暂重连期保留当前像素并展示轻量状态；重连耗尽或拔卡后进入 `STATE-05`（不可访问条），点「重新连接」重试相机会话（不再弹本地文件夹选择器） |
| **双卡槽 / 空卡 / 拔卡** | 单卡槽直入日期列表，双卡槽顶部显示分段切换；空卡给出明确空态；浏览期间拔卡使当前范围失效并引导重选或重连 |
| **分享准备期间** | 展示轻量准备状态；切图或重复触发取消本次分享准备（不打断主图单飞下载）；断线按 `STATE-03` 报失败 |
| **星级同步（工具页）** | 固定或默认以 `DB` 为标准列，显式展示目标格式勾选、冲突策略、可选 `.xmp` 新建开关与 Dry-Run 差异预览，用户确认后执行并支持取消 |

### 5.2 相机连接浮窗（`iOSCameraConnectSheet`）页面流转

复用设置与工具页同款深色 `UIModalPresentationStyle.PageSheet`（`UINavigationController` + `InsetGrouped` 原生列表风格）：

```mermaid
flowchart LR
    Home["首页\n· 已连接状态卡(仅已连时)\n· 历史相机快连列表\n· 品牌入口(Sony)"]
    Guide["Sony 连接引导页\n· 精简图标步骤(2-3步)\n· 连接相机热点(192.168.122.1) / 输入IP\n· (获批多播后同步列SSDP发现)"]
    Auth["认证与核验\n· SSH 凭据输入 + 首次/变更指纹核对\n· 非SSH配对等待态"]
    Scope["卡槽与拍摄日期选择\n· 卡槽分段(仅双卡槽显示)\n· 全部照片 + 按拍摄日期倒序"]
    Viewer["关闭浮窗\n进入主屏常规选片"]

    Home -- "历史相机快连" --> Auth
    Home -- "已连:切换范围" --> Scope
    Home -- "选择 Sony" --> Guide
    Guide -- "连接" --> Auth
    Auth -- "凭据已存且指纹匹配可跳过" --> Scope
    Scope -- "选定范围" --> Viewer
```

---

## 6. 分阶段实施路线与验收门（M0 → M5，前置真机排雷）

| 阶段 | 核心交付 | 验收门 |
|---|---|---|
| **M0：工程定位、架构门禁与行为定调** | • 修复 `PtpRemoteRoot`（支持普通克隆与 worktree + `Exists` 强校验），仅引 `PtpRemote.Sdi` 与 `PtpRemote.Transport.Ssh`<br>• 在 [00-architecture.md](../Design/backend/00-architecture.md) 与 [ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs) 登记 `Core.Remote`(B0)、`Core.Remote.Ptp`(B1)、`ViewModels.Camera`(B3)，补 `ViewModels.Camera → ViewModels.Main` 零反向依赖门禁<br>• 补齐 `AppBootstrap` 可选槽（`AllSlots`/`CaptureSnapshot`/`BootstrapAssemblyChecks`） | • `standard` 与 `ai` 双版还原与编译零错误<br>• `Tools/CoreContractCheck` 全绿（`ARCH-01` / `APP-03` / `APP-04` / `APP-05`） |
| **M0.5：iOS 最小真机技术验证（关键排雷）** | • 最小化 `iOSCameraNetworkContext`（`NWConnection` 锁定 Wi-Fi + 回环豁免）与最小验证入口<br>• `Info.plist` 加 `NSLocalNetworkUsageDescription` | • **iOS Debug 与 Release（`MtouchInterpreter=-all` 全量 AOT）双构型真机实测**：确认 `SSH.NET` + `BouncyCastle` 握手、主机密钥校验、首次本地网络弹窗、`keyboard-interactive`、15s+ 指纹停留边界、无外网相机热点不回落蜂窝，以及读 `0x923B`/`0x923C`/下载单张 ARW 均稳定通过；按实测证据最小化写入 `Linker.xml` |
| **M1：共享层契约、物化、顶替预览与方案 A** | • 落地 `IMaterializeDownloadProvider`、`ILogicalPhotoGroupProvider`、`IRemoteFolderSession`、`StorageError.Disconnected`、`IFileMaterializer.TryAcquireCompleted`<br>• `MaterializedFileCache` 对接专用下载契约与隔离缓存/半成品清理<br>• `InflightDecodeCoordinator`、`AnalysisImageFacade`、`PhotoShareJpegExporter` 接入物化租约与零额外开流尺寸估算<br>• `PhotoLoadSession` 接入远端 `QuickPreview`（`ColorEngine` 合规编码 + `MemoryGovernor` + 复用交付帧 + `RevisionFreshFileRef` 能力透传）<br>• 方案 A 统一有效星级策略 + `IToolsHost` 安全作用域端口 + 同步工作区子目录支持 | • `CoreContractCheck` 新增模拟协议源全套契约测试：覆盖同卡同文件名跨目录不误合并、全零 UMID 安全回退、单次物化复用与网络读取次数验证、Metal 合规色彩与方向 1–8、增强开启切图、断线重连新令牌、方案 A 读写/回读/切本地不污染与普通只读卷不变 |
| **M2：`Core.Remote.Ptp` 适配器与三层测试** | • 实现 `PtpCameraConnectionService`、`PtpCameraFolderRef`、`PtpCameraFileRef`、`PtpContentReadStream`（`GetContentDataChunkAsync`）、`ResumableContentDownloader` 接线、历史档案与防降级策略<br>• 实现 `useLocalTime: true` + `GetPageAsync` 分页与单日半开区间、`Rating == -1 → Missing` 映射、`ApplicationActivityGate` 后台响应<br>• 接入 `PhotoMenuCatalog.ConnectCamera` 与 `CameraConnectionViewModel` | • **三层自动化验证通过**：<br>  1. `RealCameraMode2.ptpcap` 验证协议握手与解析；<br>  2. 基于 `SdiTestHarness` 的模拟相机验证分页、断点续传、换卡/内容重号、无 regenerate 属性、断网重连、取消与 `HasPossibleGap`；<br>  3. 真实样本照片验证方向、色彩、L2 墙钟身份与跨介质星级同步零误写 |
| **M3：iOS 正式网络/Keychain、连接引导与菜单分享** | • 正式装配 `iOSCameraNetworkContext`、`iOSCameraCredentialStore`（Keychain 为指纹真源）、缓存脱离 `Documents` 备份<br>• 同步 `icons.json`/`strings` 生成链、`AppleSymbolNames`、`iOSContextMenus`<br>• 实现 `iOSCameraConnectSheet`（首页/引导/凭据与指纹/配对态/卡槽与日期）与 `iOSFolderUnavailableBar` 相机重连<br>• 加固 `iOSShareService` 独立租约、取消代际与准备状态提示 | • iPhone（竖/横）与 iPad（宽形态）真机跑通完整连接、快速重连、切日期、后台恢复、断线重连、浏览选片、打星入库、分享原片与转 JPG |
| **M4：iOS 工具页「星级同步」独立交付** | • `ToolsViewModel` 挂接 `RatingSyncViewModel`（带 `IToolsHost` 租约管理）<br>• 实现 `iOSRatingSyncView` 并接入 `iOSNativeToolsPresenter`（标准列 `DB`、目标格式显式勾选、冲突策略、可选 `.xmp` 开关、Dry-Run 预览与执行进度/取消） | • iOS 真机插 USB-C 读卡器选择 SD 卡（含 `DCIM` 与子目录），安全作用域全流程无权限失败，Dry-Run 准确，写回原片后通过读盘校验与主屏刷新 |
| **M5：真机跨介质闭环验收与正式规范回写** | • 真机全场景验收：相机热点 + 同局域网 IP、RAW+HIF/JPG 混合卡、大卡首屏耗时与取消、下载 ARW 期间滑胶片栏缩略图延迟、断网/熄屏恢复、**无线打星 → 拔卡插读卡器「星级同步」写回原片**、分享原片与转 JPG<br>• 四端两版编译与 `CoreContractCheck` 回归<br>• 将定稿交互与后台条款回写 `Design/spec/`、`Design/backend/` 与 `Design/platforms.md` | • 全部真机验收门通过、四端双版零回归、文档与代码一致 |

---

## 7. 关键风险与验证清单

| 风险项 | 缓解与验收判据 |
|---|---|
| **iOS Release 全量 AOT（`MtouchInterpreter=-all`）下 `SSH.NET` / `BouncyCastle` 异常** | 通过 **M0.5** 最早实机排雷，覆盖 `standard` 与 `ai` 两版真实 Release 包，按实测日志决定 `Linker.xml` 最小保留集 |
| **断点续传脏文件或换卡误恢复** | 放弃流长度猜测，通过 `IMaterializeDownloadProvider` 复用 `ResumableContentDownloader`（UMID + `SlotId` + `FileSize` + `DataTime == ContentInfoListRegenerateTime` + FNV-1a journal），并在 M2 跑换卡/重号/断电模拟测试 |
| **Metal 主图渲染不接受 Skia 输出编码** | 远端 Screennail 经 `ColorEngine` 明确转换至 `(RgbaF16, LinearSrgb)` 或 `(Rgba8, DisplayP3)`，互斥于本地 RAW 顶替并在 M1 契约测试中覆盖方向 1–8 与增强切换 |
| **跨介质打星同步身份漏匹配或误写** | 严格用 `CreationDateTimeLocalTime` 字面墙钟 + `StemFromFileName`，不强写当前机身型号/序列号到卡内照片；验证口径为「可确定身份样本全命中、歧义及不足样本零误写」 |
| **已信任 SSH 设备降级明文** | 历史 SSH 档案强制 `SdiSshMode.Require`，Keychain 为指纹唯一真源，任何降级/指纹不符立即阻断并提示 |
| **iOS 缓存膨胀进 iCloud 备份 & 后台断连假死** | 物化缓存落 `NSCachesDirectory` 或标记排除备份 + 独立半成品清理；订阅 `ApplicationActivityGate` 进后台暂停、回前台受控恢复 |
