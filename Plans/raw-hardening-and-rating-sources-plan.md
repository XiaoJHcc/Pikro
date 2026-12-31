# RAW 可信度补强与星级来源策略计划

> **文档定位**：本计划基于 2026-12-31 在 `feature/raw-hardening-and-rating-sources`（`main` v1.0.0 + `feature/raw-develop-foundation` M1–M3 合流基座）上完成的 **23 份真实相机 RAW（11 种扩展名）首轮基线实测**，确立主屏 RAW 可信度补强、多品牌稀疏内嵌预览与桌面非原生兜底、可配置星级来源与按需 `.xmp` 写回、以及多品牌连拍身份安全加固的实施路线与量化门禁。
>
> - **规范真源**：[Design/spec/rating.md](../Design/spec/rating.md)（`RATING-01`–`07`）· [Design/spec/settings.md](../Design/spec/settings.md)（`SETTINGS-06/09/14/15`）· [Design/spec/scope.md](../Design/spec/scope.md)（`SCOPE-04/05`）· [Design/architecture.md](../Design/architecture.md)（§4 / §5.3）· [Design/backend/02-identity-db.md](../Design/backend/02-identity-db.md)（`IDEN-01/02`）· [Design/backend/03-exif-rating.md](../Design/backend/03-exif-rating.md)（`EXIF-02`–`06` / `RSYNC-01/03`）· [Design/backend/04-decode-cache.md](../Design/backend/04-decode-cache.md)（`DEC-01/06/07` / `CACHE-02/03/07`）· [Design/backend/07-settings-app.md](../Design/backend/07-settings-app.md)（`CONF-01`）
> - **并行路线衔接**：复用 `feature/raw-develop-foundation` 已落地的 `StorageWriteLock`（`STOR-09`）、受控 XML 保真与原子写核心（`EXIF-06`）及纯 Rust `rawmakase-raw`（含 `partial` 稀疏预览与 13 厂商编解码器），与 [raw-develop-master-plan.md](raw-develop-master-plan.md) 独立调色窗口无冲突。
> - **明确延后/非目标**：Windows 低预算 RAW 代理尺寸策略本轮暂不改动（仅在 `StressFlipDriver` 拆分顶替首帧与正式图到达时间口径）；四端长期统一朝同一套 `pvrawdevelop`（`rawmakase-core`）演进，但本轮 P3 先落地 macOS / Windows 接线，iOS `xcframework` 与 Android NDK `.so` 打包及替换 `1.77 MB` `libpvraw.so`（本轮先修其两个明确缺陷）拆为紧随其后的移动端原生打包步进；主屏临时切看 RAW 与高光死白警告产品形态待定，不入本轮；主屏与星级同步均不开放 `-1`（已拒绝）写入或传播入口。

---

## 1. 23 样本首轮实测基线（事实依据）

首轮探针运行于 macOS arm64（`ApplePresentationDecoder` + `pvrawdevelop` Release + `Core.Exif` / `RatingService` + `ThumbnailService.GetAvailableSourcesAsync` + `exiftool -validate`），全部 23 份真实样本（5 份既有 + 18 份采集自公开测试语料，存放于 gitignore 的 `artifacts/experiments/raw-matrix-corpus/`，覆盖 **11 种不同扩展名**）实测结果如下：

| 品牌 / 格式 | 样本（压缩/代际） | 文件头 Magic | 内嵌 Rating 读盘 | 亚秒 / 计数类型（`exiftool` vs 现实现） | `ThumbnailService` 来源枚举 | Apple `CIRawFilter` | `rawmakase`（Full 解码 + Fit 1600 渲染） | 现行无侧车内嵌写回 |
|---|---|---|---|---|---|---|---|---|
| Sony `.ARW` | A7C II (`ori=1`/`6`)、A7 IV | `II:42` | `Rated:0`（3 份） | 亚秒 OK；机身快门数 `32714/32720/678` vs **null** | `Exi:0x0` | 全部成功 | 全部成功（传感器 7028×4688 vs Apple 有效 7008×4672） | **Applied**（0 新增告警） |
| Sony `.ARW` | A700（老机） | `II:42` | `Missing` | 无 | `Exi:0x0` | 成功 | 成功 | `REJ(0B)`（无 XMP） |
| Canon `.CR2` | 70D（新机） | `II:42` | `Rated:0` | 亚秒 `980`；`FileNumber=1000377`（可重置，不进 L1） | `Exi:0x0` | 成功 | 成功 | **Applied**（`validate: OK`） |
| Canon `.CR2` | 400D（老机） | `II:42` | `Missing` | 无亚秒；`FileNumber=1078413`（可重置，不进 L1） | `Exi:0x0` | 成功 | 成功 | `REJ(0B)`（无 XMP） |
| Canon `.CR3` | EOS R6、EOS R3 | `ftyp:crx` | `Rated:0`（2 份） | 亚秒 `920/790`；`FileNumber=397/683`（可重置，不进 L1） | **`NONE`** | 全部成功 | 全部成功 | **Applied**（顶层 UUID 盒） |
| Nikon `.NEF` | Z5 II（8bit 压缩） | `II:42` | `Rated:0` | 亚秒 `660`；机身快门数 `265` vs **null** | **`NONE`** | 成功 | 成功 | **Applied**（0 新增告警） |
| Nikon `.NEF` | D5100、D90（经典） | `MM:42` | `Missing`（2 份） | 亚秒 `100/000`；机身快门数 `250/2659` vs **null** | **`NONE`** | 全部成功 | 全部成功 | `REJ(0B)`（无 XMP） |
| Fujifilm `.RAF` | X-S10（14bit 压缩） | `FUJIFILM` | **`Invalid`（误报）** | 无亚秒；`ImageCount=199`（未证单调，不进 L1） | `Exi:0x0` | 成功 | 成功 | `REJ(0B)`（无适配器） |
| OM/Olympus `.ORF` | OM-1、E-M5 | **`II:0x4F52`** | OM-1 `Rated:0` / E-M5 `Missing` | 无 | **`NONE`** | 全部成功 | 全部成功 | **`REJ(0B)`（magic 硬检 42 误拒）** |
| Panasonic `.RW2` | G1、GF7 | **`II:0x0055`** | `Missing`（2 份） | GF7 亚秒 `530` | `Exi:0x0` | 全部成功 | 全部成功 | **`REJ(0B)`（magic 硬检 42 + 私有布局未保护）** |
| Leica `.RWL` | D-LUX Typ 109 | **`II:0x0055`** | `Missing` | 亚秒 `396` | `Exi:0x0`（Apple QP=null） | 成功 | 成功 | `REJ(0B)`（未注册 + 私有布局未保护） |
| Pentax `.PEF` | K10D (`ori=8`)、K-x | `MM:42` | `Missing`（2 份） | 无亚秒；机身快门数 `9096/3542` vs **null** | 仅 `160x120`（漏 1.2MB Jpg） | 全部成功 | 全部成功 | `REJ(0B)`（未注册） |
| DNG `.DNG` | Leica M8、Ricoh GR、Nexus 5X (`ori=3`) | `II/MM:42` | `Missing`（3 份） | 无 | **`NONE`** | 全部成功（Nexus 5X 报 Gain Map 告警） | 全部成功 | `REJ(0B)`（无 XMP） |
| Samsung `.SRW` | NX500 | `MM:42` | `Missing` | 无 | `Exi:0x0`（Apple QP=null） | **失败（`ERR`）** | **成功（Fit 1600×1067）** | `REJ(0B)`（目录结构拒写） |

> **口径精确汇总（23 样本）**：11 种扩展名；内嵌 Rating 状态为 **8 `Rated` / 14 `Missing` / 1 `Invalid`（RAF 误报）**；`exiftool` 检出 **13** 份含快门数/图像序号的文件（其中 **6** 份同时含机身序列号，仅机身单调快门数具备 L1 资格）；`ThumbnailService.GetAvailableSourcesAsync` 返回 **10** 份 `NONE`；`pvrawdevelop` 完成 23/23 全分辨率解码与 `Fit(1600)` 渲染，但全尺寸有效裁切、方向位编码与色彩契约须在 P3 正式建契约并验收。

### 暴露的 7 类核心事实

1. **多品牌容器读写与独占安全缺口**：`TiffXmpContainerAdapter` 硬校验经典 TIFF magic `42` 且 `AddDataRangesAsync` 静默跳过缺项/不等长偏移数组、未保护 Panasonic/Leica 私有 `0x118`/`0x120`/`0x2E`/`0x40–0x48` 与 Olympus 私有目录；`.raf` 因 `MetadataExtractor` 空 `XmpMeta` 在多入口误报 `Invalid`。
2. **原厂 RAW 普遍缺内嵌 Rating**：14/23 真实直出 RAW 为 `Missing`（多无内嵌 XMP 包），且外部 ACR/Lightroom 侧车常缺 `xmp:Rating` 且无局部空白余量；缺少受控按需新建/原子替换 `.xmp` 会导致多品牌 RAW 及同组 JPG 拒写。
3. **非原生兜底价值已实证**：`rawmakase-raw` 对 23/23 样本（100%）解码成功，直接兜住了 macOS `CIRawFilter` + `ImageIO` 双失败的 `Samsung_NX500.srw`，且原生支持 `nikon_he`（HE/HE*）与 `DngJpegXl`；同时实测暴露出传感器尺寸（`7028×4688`）与有效裁切（`7008×4672`）及 `flip` 位编码差异，需先定 ABI 输出契约。
4. **全品牌预览/缩略图效率断层**：10/23 真实 RAW 在缩略图来源枚举返回 `NONE`；Pentax 漏掉 1.2 MB 内嵌 JPEG；Windows `DecodeThumbnailAsync` 漏 RAW 分支；Android 2 MP 硬截断丢弃大预览。
5. **回落预览跨缓存与检焦/CV 污染**：`DecodedImage` 缺 `DecodeSource`，`BitmapCacheStore` 的 `StoreFull` / `TryAcquireFull` / `Supersedes`、`PhotoLoadSession.Loading.cs` 与 `AnalysisImageFacade`（95% 尺寸容差）均无法阻止等尺寸内嵌 JPEG 冒充真 `Full` 并持久化进 `features.db`，且缺少已确认仅回落终态防重解码死循环。
6. **Android 曝光不诚实**：`pvraw.cpp` 的 `kMaxAutoLift = 2.5`（最高 +1.3 EV）会把欠曝/暗调片自动拉亮。
7. **连拍身份安全与扩展名漂移**：现实现 0/23 写入 `PhotoIdentityProbe.ShutterCount`，同时 `PhotoIdentityMatcher` L1 缺少明确事实冲突拒绝（存在同序列号同计数跨日期误归并隐患）；RAW 扩展名在 6 处硬编码且 `RatingSyncWorkspaceBuilder` 漏 `.raf`。

---

## 2. UI 与产品行为改动报审清单

以下为本次全部用户可见 UI 与产品边界决策（遵循零解释性文字原则，已完整落入 `Design/spec/` 与 `Design/backend/` 对应条目）：

| 场景 / 位置 | 规则与显示内容 |
|---|---|
| 设置 → EXIF/星级页（替换原「星级数据库 + 数据库写入方式」） | 两项控件：① **星级来源**（沿用 `SETTINGS-15` 可勾选可排序表，默认全勾、默认顺序：`外置 XMP` → `RAW` → `常规` → `星级数据库`）；② **允许自动新建 XMP**（独立开关，默认开；仅当 `外置 XMP` 勾选时可用，未勾选时禁用并保留配置）。 |
| 设置 → EXIF/星级页 → 星级来源 → `常规` 行 | 行内附带圆圈 `i` 信息图标按钮（复用 `tools.exif` 同源圆圈 `i` 字形 `info.circle` / `ic_fluent_info_20_regular`）；点击弹出轻量浮窗，**仅列出非 RAW 可写内嵌格式清单**（`JPG / HEIF / WebP / TIFF`），无解释性段落；点按按钮不切换行勾选或触发拖拽。 |
| 既有 v2 设置升级（授权不静默放大） | 全新安装默认四项全开 + 自动新建 XMP 开；已有 v2 文档无 `ratingSources` 时按旧 `enableRatingDatabase` / `ratingDatabaseWriteMode` 保守映射且自动新建 XMP 置关（旧 `DatabaseOnly` 仅开 `星级数据库`、三项文件通道关；旧库关则仅开三项文件通道、`星级数据库` 关；旧 `FileAndDatabase` 四项全开但自动新建 XMP 关）。 |
| 四项来源全部取消勾选 | 合法状态：列表与筛选按只读回退展示已有星级；用户尝试改星时报错提示「无可用星级写入来源」且零写入。 |
| 主屏星级展示、冲突红三角与来源浮窗 | 冲突红三角仅在参与集合（已勾选且可写 + 异常失败状态）内判定，排除未勾选与稳定只读来源；展示按用户排序遍历参与集合并跳过缺失与 `0★`（`-1` 为独立非零态，高优先级 `-1` 不被低优先级正星级覆盖），全缺失回退只读/未勾选来源，显式 `0` 不被顶回。**来源浮窗**：单来源无冲突显示单条目；冲突或存在多个实际来源（含未勾选来源差异）时逐条完整列出全部实际来源真值。 |
| 已有 `.xmp` 不可写 / 同名拆组共享 `.xmp` | 已勾选且已存在的 `.xmp` 不可写/损坏/权限被拒时，整组在首次动盘前拒写（不跳过它只写数据库）。关闭同名合并后，同名拆组归属歧义时禁止自动新建共享 `.xmp`；写已有共享 `.xmp` 前校验身份不冲突，写后刷新全部关联逻辑组。 |
| 文件成功、数据库失败 | 不回滚已成功的磁盘写入；按磁盘真值刷新并提示库同步失败；若数据库仍保留旧值且在参与集合中，冲突警示保持可见、不自动关闭冲突弹窗。 |
| RAW 仅能交付回落预览（原生库未交付或双路均不可用时） | 主屏与诊断按 `SCOPE-04` 保持非全分辨率终态（`IsProxy = true`、停止重复 Full 重解码循环、仅显式刷新/修订变化/能力变化重试），细节/100% 诚实使用可用回落像素且禁止将回落预览写入 `features.db` CV 持久化。 |

---

## 3. 分阶段实施路线与验收门禁

### 阶段 0（P0）：规范收口与契约冻结（本轮已完成）
- 完成 `IDEN-01/02`、`EXIF-02/03/04/06`、`RSYNC-01/03`、`DEC-01/06/07`、`CACHE-02/03/07`、`CONF-01`、`RATING-01`–`06`、`SETTINGS-09/14`、`SCOPE-04` 与 `architecture.md §4/§5.3` 全部原地收口与 SSOT 校验通过，消除永久资产误归并、私有 RAW 布局误写、旧设置授权放大、侧车锁重入与回落预览污染等架构隐患。

### 阶段 1（P1）：单一格式真源、原图安全读写、解码来源缓存门禁与明确 Bug 修复
- **交付**：
  1. **RAW 扩展名单一真源**：B0/B1 统一维护 16 个 RAW 扩展名（`.cr2/.cr3/.nef/.nrw/.arw/.sr2/.dng/.raf/.orf/.ori/.rw2/.rwl/.pef/.3fr/.iiq/.srw`），同步收口 `RawLoader`、`SettingsCatalog`、`RatingSyncWorkspaceBuilder`（补回 `.raf` 及扩充格式）、`PhotoMenuCatalog`、`ExifDetailViewModel`、`PhotoShareJpegExporter` 与各端选择器/清单。
  2. **容器读写分离与原图安全证明**：
     - 显式分离 `CanReadEmbedded` 与 `CanWriteEmbedded`；统一 EXIF / 身份探针 / 列表 / 独立读取 / 同步工作区的容器只读 XMP 通道，补齐 Fujifilm `.RAF` 只读容器级 XMP 读取（不再误报 `Invalid`，且永不误开写入）；
     - 修复 `TiffXmpContainerAdapter.AddDataRangesAsync`（偏移/长度数组缺一或长度不等时直接拒写），新增目录循环与厂商私有区间保护：按布局独立验证并开放 Olympus/OM ORF（`0x4F52`/`0x5352` 私有 IFD/子目录保护）与 Panasonic/Leica RW2/RWL（`0x0055` 保护 `0x118`、`0x120` CameraIFD、`0x2E` 预览、`0x40–0x48` 私有条带）；未覆盖私有布局一律保持只读并交由 `.xmp` 兜底。
  3. **解码来源进入缓存、会话终态与分析门禁**：
     - `DecodedImage` 新增不可变 `DecodeSource`（`Standard` / `RawDeveloped` / `EmbeddedFullPreview` / `EmbeddedReducedPreview`）并在缩放/旋转/色彩转换中透传；
     - `BitmapCacheStore`（`StoreFull` / `TryAcquireFull` / `Supersedes`）、`InflightDecodeCoordinator`、`PhotoLoadSession` 与 `AnalysisImageFacade` / `AnalysisPresenter` 统一全分辨率资格判据：回落预览严禁进入 `Full` 槽或满足 `Full` 借用，`Supersedes` 永远让真开发压过同尺寸回落预览，回落预览禁止写入 `features.db` CV 持久化；
     - `PhotoLoadSession` 落地四态（临时顶替 / 正常代理 / 真实 Full / 已确认仅回落终态），防止仅回落预览在视口更新时反复重解码。
  4. **三端明确 Bug 修复与独立首帧压测信号**：
     - Android `pvraw.cpp` 移除 `kMaxAutoLift`（恢复 0 EV 相机白平衡基线）；`AndroidRawDecoder` 取消 2 MP 硬截断，加分配前内存准入并以 `BitmapFactory.Options.InSampleSize` 子采样；
     - Windows `WindowsPresentationDecoder.DecodeThumbnailAsync` 补齐 RAW 分支；
     - `IDisplayLoadSignal` 保留正式完成信号原语义，新增独立顶替预览首帧诊断事件，由 `StressFlipDriver` 拆分统计「顶替首帧到达时间」与「正式图到达时间」。
- **门禁**：双版 `CoreContractCheck` + `WindowsTypeCheck` 0 FAIL；OM-1 `.orf` 与 70D `.cr2` 内嵌原位写回后通过「编辑区间外逐字节一致 + RAW 传感器主数据摘要一致 + 独立解码成功 + `exiftool -validate` 零新增告警」四重验证；构造私有偏移指向 XMP / 区间重叠 / 目录循环 / 数组不等长负例 100% 拒写且零修改；Fuji `.raf` 全入口读取一致且不误开写；等尺寸内嵌 JPEG 无法进入 `Full` 槽、无法覆写真开发条目、无法持久化 CV、不触发重解码死循环。

### 阶段 2（P2）：身份安全加固、星级来源策略、数据库开放与三类安全写回事务
- **交付**：
  1. **身份契约安全加固（前置门禁，先于开放数据库）**：
     - `PhotoIdentityMatcher` / `PhotoLibraryDatabase.Identity` / `RatingSyncWorkspaceBuilder` 落实 `IDEN-01/02`：L1 强唯一键加入明确事实冲突拒绝（同序列号同计数但不同 `CaptureWallTime` 或不同 `ImageUniqueId`/`PtpUmid` 一律拒绝）；`ExifLoader.BuildIdentityProbe` 仅将经证实的机身单调快门计数（Sony 加密 `ShutterCount2`、Nikon `ShutterCount`、Pentax `ShutterCount`）写入 `ShutterCount`，绝不把 Canon `FileNumber` 或未证单调的 Fuji `ImageCount` 放入 L1；同时补齐多品牌亚秒读取。
  2. **设置模型与保守 v2 升级**：
     - `AppSettings` / `SettingsCatalog` / `SettingsDocumentCodec` 落地四项「星级来源」勾选排序表（`sidecar` / `raw` / `standard` / `database`）+ `AutoCreateXmpSidecar`，严格实现 `SETTINGS-14` 的全新安装 vs 既有 v2 保守升级映射表与新旧字段优先级；
     - 在身份安全负例全部通过后，切换 `FeatureExposurePolicy.IsRatingDatabaseExposed = true`，同步迁移双版契约与数据库不可用时的优雅降级行为。
  3. **三类集合与三类物理写计划**：
     - `PhotoGroup` 与 `PhotoListProjection` 落实 `RATING-01`（三类来源集合、权限/损坏/多包冲突不静默跳过、`-1` 非零优先级、0 星跳过、只读/全未勾选回退、同通道稳定排序）；
     - `RatingService` 与 `PhotoRatingCoordinator` 在组锁内一次性冻结策略快照，按 `EXIF-03/04` 实现三类物理写计划与补偿回执（① 原位最小区间写、② 已有 `.xmp` 缺 Rating/空白不足时复用底层 XML 保真与原子写核心且不二次加锁、③ 不覆盖式原子新建 `<stem>.xmp`），落地同名拆组共享侧车防护、组合结果判定、文件成功/库失败边界，以及 `RatingSyncExecutor` 跨行物理目标全局去重与禁写 `-1`；
     - `XmpDevelopEditor` / `RawDevelopSession` 区分「首次建立调色数据」与「物理侧车首次创建」，确保对主屏创建的纯评分 `.xmp` 首次调色保存时仍写入完整 Camera Raw 基线并保留评分。
- **门禁**：身份负例（同序列号同计数跨日期 / 冲突 ImageUniqueId / 可重置 FileNumber / 无序列号）零误归并；v2 升级表 4 档（含旧 `DatabaseOnly`）+ 全未勾选 + 无线 PTP + 关闭 RAW 写建 `.xmp` + 已有 `.xmp` 只读拒写 + 同名拆组共享 `.xmp` + 文件成功/库失败 + 先评分后调色 / 先调色后评分全绿。

### 阶段 3（P3）：`rawmakase` 稀疏预览与桌面非原生兜底（契约先行、预算受控）
- **交付**：
  1. **定义窄 C ABI 输出与内存契约（接线前先行）**：
     - 在 B1 `Core.RawDevelop` 定义独立无 UI 的稀疏预览端口与单帧兜底解码端口（B3/B4 装配，不引入反向依赖，不复用常驻 1 GiB 调色 Renderer）；
     - `pvrawdevelop` 暴露稀疏预览接口（`rawmakase-raw::partial`）与单帧兜底接口，显式输出有效成像区裁切尺寸（如 A7C II `7008×4672` 而非 `7028×4688`）、正确转换 `flip` 位编码至 EXIF 1–8 且仅应用一次方向、明确色彩原色/传递函数/编码/ICC，固定相机白平衡 + 0 EV 浏览基线（绝不自动套用调色 `.xmp` 配方）；
     - 为稀疏读取缓冲（非无界 4 GiB）、候选 JPEG、单帧兜底工作集建立分配前 `MemoryGovernor` 准入、硬上限、取消令牌、压力降级与并发限制；补齐桌面应用包内原生库发现与缺库优雅降级。
  2. **平台预览与兜底接线**：
     - 桌面端 `ThumbnailService` 与 `QuickPreview` 优先走稀疏预览端口（明晰短边/长边换算与小预览策略；严禁缩略图为远端/非本地存储隐式触发整份 RAW 物化）；
     - macOS（`CIRawFilter` 失败时，如 `Samsung_NX500.srw`）与 Windows（未装 WIC 扩展或 WIC 失败时）接入单帧 `rawmakase` 兜底，仅原生库缺失或双路均失败时降级为诚实回落预览。
- **门禁**：23 样本在 macOS 端 23/23 `能看预览` + `能完整开发`（含 `Samsung_NX500.srw`），全尺寸输出通过跨引擎有效画幅/8 方向/角点/0 EV 曝光与色彩核验；稀疏预览实测记录实际读取字节量、分片次数与全尺寸 RAW 开发调用次数（含内嵌预览的 CR3/NEF/ORF/PEF/RAF 不触发全图开发）；缺原生库不崩溃；非本地存储缩略图零整份 RAW 物化；Windows 2048 MB 压测验证峰值私有提交与取消/翻图回收稳定。

### 阶段 4（P4）：四端设置 UI、生产打包与第三方往返交付
- **交付**：
  1. 更新 `Design/icons.json`（新增 `settings.info`）、`Design/strings/`（中英文文案）并运行 `generate-icons.py`、`generate-strings.py`、`generate-design-tokens.py`；
  2. macOS / Windows / iOS / Android 四端 `SETTINGS-09` 页面落地「星级来源」勾选排序表、`常规` 圆圈 `i` 格式浮窗与「允许自动新建 XMP」开关；来源浮窗落实多实际来源非冲突展示；
  3. 桌面打包脚本纳入 `pvrawdevelop` 原生库交付与缺库自检；在 23+ 真实样本及 8 方向衍生副本上复跑完整四档结果矩阵与全量回归。
  4. **需用户侧补齐的最终实机/闭源签字清单**：
     - Windows 实机（含 / 不含微软 Raw Image Extension 的 WIC + `rawmakase` 兜底，以及拆出顶替首帧/正式图到达时间后的 2048 MB 峰值压测）；
     - Android 真机（LibRaw 0 EV 曝光与准入子采样预览实测）；
     - 商业软件往返签字（Lightroom Classic / Camera Raw / Capture One / 原厂 DPP · NX Studio · Imaging Edge 打开 Pikro 内嵌写回与侧车写回样本，核对星级识别、无损坏告警、再编辑导出）。
