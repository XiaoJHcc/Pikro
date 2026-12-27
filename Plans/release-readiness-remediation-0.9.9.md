# Pikro 正式版前整改与验收记录

> 基线审查报告：[Plans/release-readiness-audit-0.9.9.md](release-readiness-audit-0.9.9.md)（基线提交 `dd0599db`，原报告完整保留未改动）。
> Gemini Neon 通过 T3 统筹两轮整改，DeepSeek V4.1 Flash 实现模块改动与回归用例。Codex 独立复查、修正跨模块问题并复测。以下结论仅覆盖已验证的平台、构建与样本。

## 契约与模块文档更新（规范先行）

- [Design/backend/00-architecture.md](../Design/backend/00-architecture.md)：更新 `ARCH-03`（进程级 `OpenRequestChannel` 与工作区级单消费者卸任交接）与 `ARCH-07`（正式 Release 默认日志级别 `Information`、共享派发边界结构化参数与异常链脱敏、双输出端不泄露路径/客户名/原始内层异常、显式诊断模式保留完整明细、热路径缓冲刷盘）。
- [Design/backend/01-storage.md](../Design/backend/01-storage.md)：更新 `STOR-01`（Android SAF 由目录枚举/`FindFileAsync`/`CreateFileAsync` 产出的文件传递已知真实直接父目录，独立不透明 URI 返回 `null` 不回落树根）、`STOR-02`（`AtomicCreate` 为显式独立三态能力，不得由 `CreateChild`+`AtomicReplace` 自动推导）与 `STOR-06`（`IFolderRef.CreateFileWithContentAsync` 默认实现禁止建可见空文件，仅 `AtomicCreate == Supported` 且实现真实临时文件原子改名的目录可放行，SAF 明确声明 `Unsupported`）。
- [Design/backend/02-identity-db.md](../Design/backend/02-identity-db.md)：更新 `IDEN-01`（原始文件名只去一次扩展名与已规范化 stem 无限次往返幂等分离）、`IDEN-05`（特征指纹前缀升级 `v1` → `v2`，旧缓存隔离与永久库无损保留）与 `DATA-04`（特征库清库路径安全校验、兼容 schema 优先单次 `IMMEDIATE` 事务清空、`PRAGMA wal_checkpoint(TRUNCATE)` `busy` 判定与物理回收、避免对存活库/POSIX 读者 `unlink` 或误删 `-wal`/`-shm`）。
- [Design/backend/03-exif-rating.md](../Design/backend/03-exif-rating.md)：更新 `EXIF-01`（`SessionMetadataCache` 严格归属单次 `FolderLoadSession`）、`EXIF-04`（同组顺序在异步前同步确定、修订校验/预检/写盘/自写确认/写库同处组级串行保护、消费 `PhotoLoadSession.DisplayedRevision` 与缓存/已观察修订零间隙比对 `PrepareAsync`、仅认可有依据的自写确认修订、外部修订拒写后先失效像素再重载恢复、目录 `AccessDenied`/`AccessRevoked` 不静默降级、枚举 `Unsupported` 时写盘保守拒写且读盘兼容可证实来源、整组不可取消写盘区间与关闭准入闸、`Partial` 归类）与 `RSYNC-03`（按实际物理目标校验授权并去重、计划新鲜度与冲突策略执行期复核、失败磁盘真值与失效扇出、显式 `AtomicCreate == Supported` 门控与写库追踪）。
- [Design/backend/04-decode-cache.md](../Design/backend/04-decode-cache.md)：更新 `CACHE-02`（按 `StorageId` 对实际缓存、活动展示/分析与在途解码有界追踪全局单调像素代际，冷路径不滞留不广播，过期记录安全回收且无代际复用回填；本应用纯元数据自写同步更新同代际缓存与活动展示会话修订）、`CACHE-05`（调度去重键 `Ordinal`）与 `CACHE-07`（同身份刷新/外部修订重载保持视口与代际）。
- [Design/backend/07-settings-app.md](../Design/backend/07-settings-app.md)：更新 `APP-01`（进程级通道卸任交接）与 `APP-06`（关闭前先关写盘准入闸，Android 同进程重进恢复）。
- [PhotoViewer/Core/Diagnostics/AGENTS.md](../PhotoViewer/Core/Diagnostics/AGENTS.md)：就地修正旧文「默认最低级别为 `Debug`」与 `ARCH-07` 的冲突，补录 `AppLogRedactor.cs`、共享派发边界双输出端脱敏与缓冲刷盘策略。

## DeepSeek V4.1 Flash 分工与交付状态

### 首轮闭环（R1，已更正审查项 1–9 映射与笔误）

| 批次 | 工作包 | 对应审查项（按 [基线报告](release-readiness-audit-0.9.9.md) §发布判断 1–9） | 结论 |
|---|---|---|---|
| R1 Wave 1 | W1：缓存/展示/导出修订失效、显示后外部修订评分防误写、A→B→A 会话隔离与千张重开有界工作池 | 项 1、4、8（重开分批） | 已落地，R2 继续收敛并发与有界追踪 |
| R1 Wave 1 | W2：大小写敏感 `.XMP` 发现/歧义拒写、Android SAF 独立不透明文档 ID 防误落树根、`DiskWriteTracker` 整组窗口/关闭闸/`Partial` 归类 | 项 2、3 | 已落地，R2 补全已知父目录传递与访问拒绝/枚举不支持策略 |
| R1 Wave 1 | W3：多点文件名 stem/指纹 `v2`、`PhotoDatabase` 并发清库读租约与 `DecodeScheduler` 序数去重键 | 项 6、7 | 已落地，R2 改为兼容 schema 事务清空优先与危险路径拒绝 |
| R1 Wave 2 | W4：Android 进程级打开通道重进与关闭/恢复闸、Windows `CurrentWasCacheHit` 转发、生产日志级别与缓冲刷盘 | 项 3（Android 关闭闸）、5、8（统计与日志） | 已落地，R2 补齐共享派发边界脱敏 |
| R1 Wave 2 | W5：`PhotoGroupMap` 单项快路径、`PhotoListProjection` 位掩码筛选与分组复用、`ThumbnailListViewModel` 分组缓存 | 项 8（全量投影） | 已落地并通过等价与性能基准验证 |
| R1 Wave 2 | W6：矩阵同步严格授权/去重、计划过期与冲突复核、失败真值与失效、`AtomicCreate` 能力与 iOS 转发、写库追踪（产品入口保持关闭） | 项 9 | 已落地，R2 收紧显式 `AtomicCreate` 与默认实现拒绝 |

### 复查返工（R2，针对审阅遗漏逐项收敛）

| 批次 | 工作包 | 解决的复查问题 | 结论 |
|---|---|---|---|
| R2 Wave 1 | R2-A：有界像素代际追踪、`PhotoLoadSession` 活动注册/展示修订暴露与自写同步、`AnalysisResultCache` 路径二级索引、`ImageFile` 线程安全修订/快速打开首读捕获与 `RefreshMetadataAsync` 复用 `sidecarIndex` | 遗漏 3 + 遗漏 1 基础设施 | 已落地并通过冷路径规模/在途不回填/计数回归 |
| R2 Wave 1 | R2-B：`PhotoDatabase` 路径安全校验、兼容 schema 单次 `IMMEDIATE` 事务清空优先、`PRAGMA wal_checkpoint(TRUNCATE)` `busy` 判定与物理回收、主库未删禁删侧文件 | 遗漏 4 | 已落地并通过长读事务并发与危险路径回归 |
| R2 Wave 1 | R2-C：`StorageCapabilities.AtomicCreate` 显式独立声明、`IFolderRef.CreateFileWithContentAsync` 默认实现禁止建空文件、`RatingSyncPlanner`/`Executor`/`WorkspaceBuilder` 拒绝 `Unknown` 与 `Unsupported`、`StorageException` 安全错误码 | 遗漏 5 + `ARCH-07` 错误码支撑 | 已落地并通过规划/执行/默认实现拒绝回归 |
| R2 Wave 1 | R2-D：`AppLogRedactor`、`AppLogFactory` 共享派发边界双端脱敏、`AppLog.DefaultRedactUserDetails` 与显式诊断模式、`Core/Diagnostics/AGENTS.md` 更新 | 补充项（`ARCH-07` 正式版全路径与内层异常脱敏） | 已落地并通过文件与平台双输出端脱敏/诊断模式回归 |
| R2 Wave 2 | R2-E-1 / R2-E-2：`PhotoRatingCoordinator` 同步顺序与统一组级串行闸、`RatingService` 检查到 `PrepareAsync` 零间隙校验与写后确认修订、失败先失效再重载恢复、消费 `PhotoLoadSession.DisplayedRevision`、双库同步序与 7 组无延时受控并发回归 | 遗漏 1（最高优先） | 已落地并通过确定性屏障并发回归 |
| R2 Wave 2 | R2-F：`AndroidStorageRefs` 枚举/`FindFile`/`CreateDocument` 传递已知真实直接父目录、本地路径透传 `CreateFileWithContentAsync` 与 SAF 声明 `Unsupported`、`XmpSidecarDiscovery` 访问拒绝/撤权不静默降级、枚举不支持写盘保守拒写且读盘兼容 8 种扩展名大小写 | 遗漏 2 + 遗漏 5（Android） | 已落地并通过共享契约回归与 Android 双版编译 |

## 集成复查

- **连续销毁重进**。第一轮仍在退出时取消第二轮等待，第三轮只等待实际持有队列的消费者。新增用例在修复前有 3 项失败，修复后两版都验证了已接收的请求只完成一次。
- **评分同步的生命周期**。主文件与特征库写入共用有引用计数的组状态，各自串行。最后一笔同步完成即释放组状态。并发用例同时断言两库最终星级与活动组计数。
- **清库出错的处理**。注入最后一张表拒绝删除的 SQLite 触发器，验证三表数据全部保留，调用方收到真实错误。事务已提交时，后续空间回收失败仍发布缓存重置通知。只有明确不兼容的表结构或损坏的库才进入重建分支。
- **日志边界**。空格分隔的中文客户名、清单外后缀和异常附加字符串在旧实现的两个输出端共触发 8 项失败。正式模式按结构化字段类型保留数值、枚举和异常类型码。无参数消息、自由文本、作用域与字符串值隐藏，普通日志的文字细节相应减少。诊断构建仍保留明细。证据见[旧实现回归记录](../artifacts/acceptance/rc-review-099/r2-log-before.log)和下方最终日志。

## 评分失败反馈报审

沿用现有评分失败反馈位置，无新增控件或入口。多份同名 XMP 无法唯一归属时整组拒写，中文原因显示“存在多个同名.xmp文件，无法确定写入目标”，英文由同一文案键提供。目录不支持枚举、无法确认全部来源时沿用同名文件无法安全读取的原因。写前发现照片已被替换时沿用外部修改错误，刷新后可对新照片重新评分。

## 四端原生日志与 Apple 实测

在 `5a184e80` 之上，Windows 与 XJH-M5 的 T3 隔离工作区使用相同的 Apple 源码和共享契约测试。两台机器的本轮报告根均为 `artifacts/acceptance/native-log-apple/`，原生套件使用各自的隔离数据根。AI 模型仅使用各机已有的本地文件。

### 日志和构建

- 正式版将平台适配层的解码、存储、评分与异常送到 `AppLog`。参数值与异常链在写私有滚动文件和平台桥之前脱敏。Android 尚未装配时的崩溃兜底只输出固定阶段、异常类型和错误码。WinUI 首次异常钩子与独立启动文件仅编入诊断构建，iOS 启动里程碑不再复制命令行。此次不清理历史版本产生的文件。
- [Windows 与 Android 程序集](../artifacts/acceptance/native-log-apple/native-il.log)及 Mac 与 iOS 模拟器共 8 份正式版头工程 DLL 均通过 `--check-native-logs`。用 [Windows Debug 反例](../artifacts/acceptance/native-log-apple/native-il-debug-negative.log)确认门禁能检出控制台输出、首次异常钩子和直接追加文本。共享契约用合成客户名、路径、启动参数与嵌套异常验证文件与平台桥，另验正式版跳过诊断参数求值。门禁覆盖托管代码，不拦截系统或第三方原生库自行发出的诊断。Windows 验收时 FFmpeg 在硬解回落时输出了设备格式错误，未见夹具路径。
- 标准版与 AI 版的 Debug 和 Release 均通过 Windows 构建、Android `Compile`、macOS 构建和 iOS 模拟器构建。Windows 与 Android 均为 0 警告。方向修复阶段的 Apple Release 裁剪警告基线为 Mac 两版 57、59 条，iOS 模拟器 129、131 条。其中标准版 25 条、AI 版 26 条来自共享 ViewModel 调用 ReactiveUI 的 `WhenAnyValue`（IL2026）。后续核验见下文。
- Windows Release 共享契约为[标准版 4,877 项](../artifacts/acceptance/native-log-apple/final-core-standard.log)、[AI 版 4,962 项](../artifacts/acceptance/native-log-apple/final-core-ai.log)通过，各跳过 2 项。Mac 为标准版 4,884 项、AI 版 4,969 项通过，各跳过 5 项 Windows 路径检查。四轮均 0 失败。Mac 验证了 APFS 实际路径拼写、Unicode 等价身份和活动 WAL 在线迁移后回收旧库。
- 方向修复前，Windows 原生冒烟[标准版 62 项](../artifacts/acceptance/native-log-apple/final-win-standard-smoke/checks.json)、[AI 版 65 项](../artifacts/acceptance/native-log-apple/final-win-ai-smoke/checks.json)通过。方向修复后，两版各通过 26 项色彩、3 项评分，物理显示器校色边界保留。桌面使用中复跑完整冒烟，[标准版](../artifacts/acceptance/native-log-apple/v5-win-standard-smoke/checks.json)在标题栏屏幕取色处失败（实测 `#511C00`，目标 `#323232`），[AI 版](../artifacts/acceptance/native-log-apple/v5-win-ai-smoke/checks.json)在小键盘 3 星映射处失败。两项分别依赖合成屏幕读数和实时修饰键。需在独占桌面复测，尚未判定失败原因。共享 HEIF 工具的 `selftest`、`e2e`、`smoke` 和 `read` 通过。

### 图像方向、Apple 色彩与文件访问

- [四象限裁剪回归](../artifacts/acceptance/native-log-apple/crop-before-standard.log)在旧实现中复现 EXIF 5 和 7 的 8 项失败。显示坐标回到原始像素时，两种对角镜像互换了，正中心无法暴露这一错误。元数据、细节裁剪和 Apple 整幅绘制统一使用共享方向映射。Windows 和 Mac 双版逐像素核对 8 种方向各 4 个位置，32 项均通过。Mac 修复前的 ImageIO 整幅输出也只在 5 和 7 出错。修复后 Mac 及 iPhone、iPad 模拟器用非正方形 JPEG 核对八方向的缩略图、整图和内存字节输入，四角、尺寸和转正标记均通过。
- 两个头工程共用 `AppleImageIoDecoder`。HEIF 与 RAW 的 ImageIO 缩略和整幅回落使用命名 sRGB 绘制并标记 sRGB BGRA8。只在固定缓冲期间持有 CGContext，异常退出归还池化内存。主图的线性 F16 和 Display P3 输出保持原有契约。
- Mac、iPhone 与 iPad 模拟器的 `--pv-heif-color-check` 均通过。对仓内 Display P3 和 sRGB 两张 HEIF 分别验证主图红色块，再将分析图与平台解码的六个色块和三个灰阶采样点逐通道对照。长边 120、400、560 和全尺寸的最大偏差依次为 2、1、0、1 个 8 位码值。两张色卡没有 `thmb` 项，内嵌缩略图准确性与提速另验。
- 三端 Metal 纹理套件各通过 16 项。Mac 两张 Sony ARW 的全图、代理、ImageIO 回退和方向核对通过，输入 25 项、故障注入 8 项和本地化通过。iPhone 与 iPad 模拟器各通过 RAW 调度 8 项、存储 7 项。存储测试对真实沙盒执行写入、同名拒绝及取消清理，用替身检查系统授权 URL 的传递和成对释放。iPhone 模拟器 AI 版完成 384 维 CPU 推理。
- Mac 标准版完整 JPEG 和 RAW 冒烟通过 38 和 16 项，设置和工具专项通过。评分验收先在临时目录复制照片，选不同于原值的星级写入并重读，另验已有 XMP 侧车。运行前后 14 份仓内素材及对应的 14 份输入副本 SHA-256 均未改变。
- iPhone、iPad 模拟器标准版默认布局主图各通过 13 项，故障各 9 项，分析栏分别通过 18 和 19 项。小图按实际视口生成，代理与全图热替换检查锁定同一缩放目标。分析栏打开会请求原图，原图即时 CV 可入库，禁用后重开能读回。增强图即时 CV 只在内存，代理与顶替预览禁写由共享契约检查。
- AI 批处理按内存阈值注入 Caution 和 Warning，Mac CoreML 和 iPhone 模拟器 CPU 在 8 组样本上均完成 CLS、patch 与 CV 写入，每组仅通知一次。Mac 进程占用从 528 MiB 升至峰值 2,981 MiB，结束采样为 2,619 MiB，峰值预留 243 MiB。模拟器相应进程采样为 86、518、264 MiB。两者执行后端不同，连续批次另测。

Apple 证据放在 XJH-M5 隔离工作区的本轮报告根。评分、设置、故障与 AI 批处理见 `v3/`，冒烟、工具、输入完整性和读屏入口复测见 `v4/`，方向修复前后、色卡、RAW、分析、双版契约与最终构建日志见 `v5/`。

### Apple Release 裁剪与运行复核

基于 `993517bf`，Mac arm64 与 iOS 模拟器 arm64 分别构建正常 Release 和带验收入口的独立包。共 8 个应用通过 [codesign 严格校验与素材复核](../artifacts/acceptance/apple-final/logs/checked.log)。模拟器运行库签名出现 182 秒时钟偏差，重试显式传入 `--timestamp=none` 做本机临时签名。发布配置、链接器保留规则和警告策略保持原样。此项不覆盖真机签名或商店归档。

- 共享层用静态取值函数与属性通知替代 26 处表达式反射观察，保持初值、去重、组合、切图与调用方指定调度的语义。主屏、列表、相似面板与设置释放时解除相关订阅。Mac 标准版与 AI 版分别余 31、32 条 ILLink 警告，iOS 模拟器余 104、105 条，均来自依赖及系统库。四份正式头程序集通过[原生日志检查](../artifacts/acceptance/apple-final/logs/native-log-check.log)。
- Mac 使用 partial，iOS 使用 SdkOnly，并显式保留共享程序集。两个平台同版的[构建、链接与包内共享 DLL](../artifacts/acceptance/apple-final/logs/formal-assemblies.log)逐字节一致。用包内 DLL 替换隔离契约程序的共享程序集后，[标准版 4,919 项](../artifacts/acceptance/apple-final/logs/linked-standard.log)、[AI 版 5,016 项](../artifacts/acceptance/apple-final/logs/linked-ai.log)通过，各跳过 5 项 Windows 路径检查。结论仅适用于现行裁剪策略。
- 原生运行使用独立验收包。iPhone 标准版主图、评分、分析通过 13、36、19 项，iPad AI 版对应 13、31、18 项，另通过相似聚类 10 项、384 维 CPU 推理与 8 组批量写入。Mac 标准版输入 25 项、故障 8 项、JPEG 与 ARW 评分回读通过，AI 版 CoreML 通过 8 组批量写入。仓内 18 份素材校验一致。
- Mac 分析验收原先在同一张原图上依次切换即时计算开关，要求关闭后显示未提取。两版的隔离库都已有对应的 1,200 × 800 CV 记录。按 AI-03 和 EDITION-03，增强图用来验证独立计算和内存隔离，原图另验尺寸、规格与写库，清空瓦片和内存缓存后关闭计算重读。[标准版](../artifacts/acceptance/apple-final/mac/standard-analysis-functional-cv/artifacts/acceptance/native-p2-acceptance/native-analysis-checks.txt)和 [AI 版](../artifacts/acceptance/apple-final/mac/ai-analysis-functional-activity/artifacts/acceptance/native-p2-acceptance/native-analysis-checks.txt)均通过。此次调整只涉及验收用例。
- 本机处于锁屏状态。原套件系统窗口捕获失败，SwiftUI 回退图只有背景。独立诊断副本排除依赖窗口合成器的检查后，两版设置、分析和 AI 相似面板的功能断言通过。工具栏命中正确的星级按钮，投递鼠标事件后[等待 3 星写回超时](../artifacts/acceptance/apple-final/mac/standard-toolbar-functional-fixtures/artifacts/acceptance/native-p2-acceptance/native-smoke-error.txt)，原因未定。原版截图和真实指针链路均保留待验。
- 桌面解锁后在真实 WindowServer 下以独立隔离包与素材副本复测六组未裁剪原版套件（全部 `ok: true`，仓内与副本素材 SHA-256 均无改动）：设置页[标准版](../artifacts/acceptance/apple-099-p2/runs/standard-settings/artifacts/acceptance/native-p2-acceptance/settings-ui-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/standard-settings/run-meta.json)）与 [AI 版](../artifacts/acceptance/apple-099-p2/runs/ai-settings/artifacts/acceptance/native-p2-acceptance/settings-ui-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/ai-settings/run-meta.json)）各 34 条记录通过，四分类真实窗口捕获、勾选与缩放指示器开关的 SwiftUI 重绘差异、快捷键录制、排序及英文切换提交均生效；分析栏[标准版](../artifacts/acceptance/apple-099-p2/runs/standard-analysis/artifacts/acceptance/native-p2-acceptance/native-analysis-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/standard-analysis/run-meta.json)，18 条）与 [AI 版](../artifacts/acceptance/apple-099-p2/runs/ai-analysis/artifacts/acceptance/native-p2-acceptance/native-analysis-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/ai-analysis/run-meta.json)，23 条）及相似面板 [AI 版](../artifacts/acceptance/apple-099-p2/runs/ai-similarity/artifacts/acceptance/native-p2-acceptance/native-similarity-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/ai-similarity/run-meta.json)，11 条）均通过真实主窗截图与完整交互断言；工具栏[标准版](../artifacts/acceptance/apple-099-p2/runs/standard-toolbar-final-rerun/artifacts/acceptance/native-p2-acceptance/toolbar-ui-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/standard-toolbar-final-rerun/run-meta.json)）与 [AI 版](../artifacts/acceptance/apple-099-p2/runs/ai-toolbar-final/artifacts/acceptance/native-p2-acceptance/toolbar-ui-checks.txt)（[元数据](../artifacts/acceptance/apple-099-p2/meta/ai-toolbar-final/run-meta.json)）各 44 条记录通过，覆盖真实窗口/玻璃按钮截图、行/列双方向真实指针评分写回（仅写本轮副本）、增删同名伴侣来源浮窗实时跟随、失败/冲突保留、Esc 与切图/锚点失效关闭及顶部向下/底部向上展开方向。
- 实测中定位并修复一处共享层来源通知遗漏：`FolderViewModel.Session` 阶段 3 后台元数据完成回调原先只触发 `Rating`/`PhotoDate`，同目录刷新新增同名伴侣时复用组不会再次换组，导致已打开的来源浮窗未刷出新伴侣；现统一触发 `NotifyRatingSourcesChanged()` 并对复用代表补发通知。在 `PhotoGroupChecks` 新增 9 条确定性回归，主仓复跑 Release 共享契约：[标准版](../artifacts/acceptance/apple-099-p2/logs/core-standard-final.log) 4,939 PASS / 6 SKIP / 0 FAIL、[AI 版](../artifacts/acceptance/apple-099-p2/logs/core-ai-final.log) 5,036 PASS / 6 SKIP / 0 FAIL。
- 共享契约新增 23 项真实本地文件系统 `.XMP` 侧车读写、大小写双侧车歧义拒写与原字节不变验证，并在临时 4 GiB 区分大小写 APFS（APFSX）稀疏镜像（卷内 `TMPDIR`，探针 `case_sensitive_ok`，用后正常卸载清理）复跑 Release 双版：[标准版](../artifacts/acceptance/apple-099-storage/rating-local/run-standard-case-sensitive.log) 4,931 项通过、[AI 版](../artifacts/acceptance/apple-099-storage/rating-local/run-ai-case-sensitive.log) 5,028 项通过，均 0 失败、各跳过 9 项（5 项非 Windows、1 项不区分大小写卷专属、3 项区分大小写卷不适用），新增 23 项全部通过（真卷上 `DSC.XMP` 写回 5 星仅改值区间；`DSC.XMP` 与 `DSC.xmp` 真实并存枚举出不同 `StorageId`、预检整组拒写且照片与两份侧车原字节不变），同时验证 `a.jpg`/`A.JPG` 身份区分与 `CACHE-05` 序数去重键。本机默认不区分大小写 APFS 对照跑[标准版](../artifacts/acceptance/apple-099-storage/rating-local/run-standard-default-apfs.log)为 4,930 PASS / 6 SKIP / 0 FAIL（新增段 11 项通过，双侧车歧义 1 项因同卷指向同一文件预期跳过且不覆盖）。目录枚举不支持等故障注入分支仍由虚拟区分大小写目录替身覆盖。

### Mac AI 批处理与内存

- 对同一份 86,594,677 字节的模型连续读取三次。可寻址流按剩余长度一次分配并读满，单次读取的当前线程累计分配中位数由 [338.58 MiB](../artifacts/acceptance/apple-audit/pre-read.log) 降至 [82.58 MiB](../artifacts/acceptance/apple-audit/post-read.log)，字节完全一致。批量会话在读取前申请许可，不可寻址流仍需读完再计量。预热期间注入 [Warning](../artifacts/acceptance/apple-audit/post-warn.log) 与 [Critical](../artifacts/acceptance/apple-audit/post-critical.log) 后会话都被卸载，预算恢复后重新建立。
- 加速器注册或会话构造失败时使用独立选项和同一份模型重试一次 CPU。取消、内存不足、准入拒绝和调度异常保留原错误。用不支持动态输入维度的 [CoreML MLProgram 配置](../artifacts/acceptance/apple-audit/post-mlprogram.log)复现构造失败，回退后 12 张夹具的 CLS 和 patch 输出与 CPU 对照逐字节相同。实验性固定批次 MLProgram 热推理更快，首次建会话约 20.9 秒，持久缓存另占约 389 MiB。产品继续使用现有 CoreML 配置。
- 用同一 JPEG 的独立指纹副本，每批 8 组。[常规 30 批](../artifacts/acceptance/apple-final/mac/ai-measure-long-normal-30/artifacts/acceptance/native-p2-acceptance/native-batch-memory-long-normal.txt)共 240 组，CLS、patch、CV 全部写入，进度每组一次。全程只建 1 个会话，批末预留均归零。进程峰值 3,535.6 MiB，第 30 批结束 3,038.3 MiB，显式卸载后 1,986.8 MiB，诊断 GC 后 1,930.8 MiB，其中托管堆约 129 MiB。批末占用有回落，样本不足以排除长期泄漏。另做 [6 批压力测试](../artifacts/acceptance/apple-final/mac/ai-measure-pressure-6/artifacts/acceptance/native-p2-acceptance/native-batch-memory-pressure.txt)，每批从 Caution 升到 Warning，结束并显式卸载后共创建和释放各 7 次。模型加载分配的下降不能推导为进程峰值同比下降。
- 锁屏下[独立复测](../artifacts/acceptance/apple-final/mac/ai-measure-solo-normal-16/artifacts/acceptance/native-p2-acceptance/native-batch-memory-solo-normal.txt)约 30 秒后明显降速。按 Apple 的[用户发起活动语义](https://developer.apple.com/documentation/foundation/processinfo/activityoptions/userinitiatedallowingidlesystemsleep)，只在用户明确启动整批提取时登记活动，允许系统空闲休眠，提取结束或窗口释放时归还。[同机 20 批对照](../artifacts/acceptance/apple-final/mac/ai-measure-activity-normal-20/artifacts/acceptance/native-p2-acceptance/native-batch-memory-activity-normal.txt)第 13 到 16 批耗时中位数由每批 12.78 秒降至 2.23 秒，峰值仍为 3,679.7 MiB。[实际提取命令](../artifacts/acceptance/apple-final/mac/ai-similarity-live/run.log)启动后立即收起面板，128 组用时 40.1 秒，三类结果各 128 条，任务结束活动已释放。以上均为本机合成负载，尚未覆盖真实混合图库。
- **Mac CoreML 原生内存归属排查**（[报告](../artifacts/acceptance/apple-memory-audit/report.md)）：在独立进程对 CoreML EP、CPU-only、每轮 `NSAutoreleasePool` 及卸载后调用 `malloc_zone_pressure_relief(NULL, 0)` 做 7 组 128 次提取对照并用 `vmmap -summary` 分解。卸载后 `IOSurface`（456 MiB）、`owned unmapped (graphics)`（85.8 MiB）与 `owned unmapped (neural)`（54.1 MiB）全部归零，活跃 `MALLOC_LARGE` 回到与 CPU 组一致的 74.6 MiB，托管堆 0.55 MiB，**确认无内存泄漏**；卸载 5 秒后残留的 1,532.4 MiB 中约 90%（1,384.8 MiB）为 macOS `libmalloc` 待内核异步回收的空块缓存（`MALLOC_LARGE (empty)` 929.6 MiB + `MALLOC_SMALL (empty)` 455.2 MiB）。`NSAutoreleasePool` 与 `malloc_zone_pressure_relief(NULL, 0)` 均无实质改善（[g7 对照](../artifacts/acceptance/apple-memory-audit/g7-coreml-malloc-relief.md)），故不引入无效调用。

### iPad 真机验收（XJH-mini7，iPad mini A17 Pro / iPadOS 27.2.1）

续期含 `com.apple.developer.kernel.increased-memory-limit` 权限的 `cc.xiaojh.pikro.ai` 开发预配资料后，在不影响已装标准版的前提下对 AI 版（0.9.9 / 99）完成 11 项真机专项验收（[首轮汇总](../artifacts/acceptance/ipad-mini7-real/summary-v2.md)、[复测汇总](../artifacts/acceptance/ipad-mini7-real/reverify-v4/summary-v4.md)，仓内 22 份 `Fixtures/` SHA-256 前后未变）：

- **11 / 11 项全部通过**：DINO 单次推理（384 维，523.8 ms；实证当前 iOS ONNX Runtime NuGet 构建未编入 CoreML EP，按回退契约走 CPU）、批量吞吐（Caution 起跑、首组后进 Warning，8/8 组 CLS/patch/CV 全部落库，`wallMs=3047.7`，`footprintMB=186→452→343`，批次结束随作用域退出会话归零，[报告](../artifacts/acceptance/ipad-mini7-real/reverify-v4/reports/native-batch-throughput.txt)）、HEIF 色彩与 ImageIO 八方向（16/16）、Metal 纹理缓存（16/16）、RAW 调度（8/8）、沙盒存储与安全作用域（7/7）、主图链路（13/13）、分析栏（18/18，含 iPadOS 27.2.1 真实硬件遮挡下的 row `side=173 / cross=191`、col `side=114 / cross=132` 与增强预览可见区平均差 10.78 / 最大差 49，[报告](../artifacts/acceptance/ipad-mini7-real/reverify-v4/reports/native-analysis-checks.txt)）、相似聚类（10/10）、评分控件（31/31）、失败路径（9/9）。
- **真机实测定位并修复的三项问题**：
  1. `ImageOrientationInfo.FromExifDirectories` 补齐无 `ExifSubIFD` 尺寸标签时的 JPEG SOF / PNG IHDR / IFD0 帧头尺寸回退，消除 1200×800 JPEG 被高估成 451 MB 工作集而在低内存 Warning 压力下误拒 OOM 的缺陷；
  2. `DinoFeatureExtractor.EnterBatchSessionScope()` + `FolderFeatureIndexer.InferDinoAsync` 在整段批量 DINO 推理期间持有后台作用域，消除单组间隙 `_backgroundRuns` 短暂归零触发 Warning 误卸载并立刻重建撞上限的问题，批次结束退出时仍立即补卸载；
  3. `iOSNativeRootViewController.LayoutWide` 在存在 iPadOS 27.1+ 真实硬件遮挡时先按分析栏条带扣除遮挡再求交叉轴尺寸，同步校准 `iOSNativeAnalysisCheck` 的遮挡几何与增强预览可见区测差。

## 多品牌 RAW 兼容与极端写回故障（第三期）

- **四品牌 5 份真实 RAW 实测矩阵**（[报告](../artifacts/acceptance/raw-matrix-099/raw-matrix-report.md)、[CR3 修复后复测](../artifacts/acceptance/raw-matrix-099/out-after-cr3-fix/raw-matrix-results.json)，5 份原始样本 SHA-256 运行前后逐字节未变）：
  - **解码**：Sony A7C01489/A7C01495（`.ARW`）、Canon EOS R6（`.CR3`）、Nikon Z5_2（`.NEF`）、Fujifilm X-S10（`.RAF`）共 5 × 7 = 35 项 Apple 原生解码（缩略图/代理/整幅 F16 与 Display P3）全部成功且非全黑。
  - **评分安全写回**：`HeifXmpContainerAdapter` 补齐 ISO 16684-3 顶层 XMP `uuid` 盒（`BE7ACFCB-97A9-42E8-9C71-999491E3AFAC`）原位定位与多候选/重叠防护后，Sony ARW、Nikon NEF、Canon CR3 三品牌在无 sidecar（4★/2★）与带 `.xmp` sidecar（冲突写 4★）场景下全部 `Applied`，每文件仅原位改动 1 字节、总长不变、复读与写后重解码完好。
  - **诚实边界**：Fujifilm `.RAF` 无内嵌写入适配器，写盘按 `StorageError.Unsupported` 整组拒写、原文件与 sidecar 均零字节改动；另记录 `MetadataExtractor` 对该 X-S10 `.RAF` 内嵌 XMP 返回空 `XmpMeta` 导致读盘报 `Invalid` 的上游解析边界。
- **极端写回故障与容器安全回归**：在 `ContainerSafetyRegressionChecks` 与 `RatingChecks` 新增 45 项确定性回归（CR3 顶层 XMP `uuid` 盒正反与多候选拒写、无 EXIF 尺寸标签 JPEG 的 SOF 尺寸读取、多文件组第 2 成员 `WriteAsync` 抛 `IOException(ENOSPC)` 的逆序补偿与补偿双失败 `Partial`、只读内嵌文件预检拒写、预检取消），本机复跑 Release 共享契约：[标准版](../artifacts/acceptance/p3-fixes/core-standard.log) 4,984 PASS / 6 SKIP / 0 FAIL、[AI 版](../artifacts/acceptance/p3-fixes/core-ai.log) 5,081 PASS / 6 SKIP / 0 FAIL。

## Windows 独占桌面收尾（第四期）

在 `DOUDOU-PC`（RTX 4080、双 4K 150% SDR、基于 `15ff774e`，证据位于该机 `artifacts/acceptance/win-final-099/`，21 份 `Fixtures/` SHA-256 前后未变）完成双版完整回归：
- Release 共享契约：标准版 4,932 PASS / 3 SKIP / 0 FAIL、AI 版 5,029 PASS / 3 SKIP / 0 FAIL。
- 独占桌面原生回归（全部使用独立隔离数据根，未改动用户进程或电源方案）：标准版冒烟 62/62 通过（此前受桌面干扰的标题栏屏幕取色实测 `#333333`，目标 `#323232` ±3 通过）、AI 版冒烟 65/65 通过（此前受干扰的小键盘 3 星映射通过）、双版色彩各 26/26（各含 1 项物理校色边界说明）、评分各 3/3。
- 正式 Release 构建双版均 0 错误 0 警告，`--check-native-logs` 门禁、`ColorTestTool`（68/68）与 `HeifFastDecodeTest`（`selftest`/`e2e`/`smoke`/`read`）全通过。

### UI 行为报审

- **照片细节**。有对角镜像标记的照片（EXIF 5 或 7）在非中心位置查看细节时，预览取样位置与主图对齐。Apple ImageIO 的整幅与缩略输出也按同一显示方向处理。其他标记的行为保持原样。
- **iOS 与 iPadOS 读屏**。按 RATING-07@ios，胶片栏已有的选片按钮显式成为读屏元素。由卡片打开评分弹窗，关闭且原入口仍有效可见时，VoiceOver 可回到该按钮。无新增控件、文案、手势或视觉布局。模拟器评分套件 iPhone 36 项、iPad 31 项通过。真机 VoiceOver 朗读仍待实听。

## Android 真机验收

在小米 13（Android 13 / API 33，arm64）上用独立应用数据和样片副本验证标准版与 AI 版。主屏综合套件通过标准版 144 项、AI 版 145 项，异常场景分别通过 51 项、49 项。标准版另用临时验收包锁定横屏，设置页 94 项通过。收起态滚动到底时按扣除尾部留白后的实际空间选取末项，检查整张末尾卡片未被裁剪。构建使用 .NET 10 和 Android SDK 工作负载 36.1.135。macOS 宿主机复跑 Release 共享契约，[标准版](../artifacts/acceptance/android-099/core-standard.log) 4,919 项通过、[AI 版](../artifacts/acceptance/android-099/core-ai.log) 5,016 项通过，均 0 失败、各跳过 5 项 Windows 本地路径与身份检查。原始报告保存在本机 [Android 验收目录](../artifacts/acceptance/android-099/)。

### 文件访问、写回与生命周期

- 仅释放托管 JNI 引用时，随机读写会话关闭后仍有两个文件描述符存活，管道写端也不能及时送达 EOF。改为显式关闭 Java 资源后再释放引用，覆盖查询游标、读写通道、打开中断、EXIF 描述符及验收管道。两版各 51 项存储检查通过，同一文件的读写句柄从 2 降至 0，只读句柄从 1 降至 0。验收 Provider 的不透明文档 ID、已知父目录、根目录与子目录同名大写 XMP、撤权回滚、无原子新建能力均已覆盖。
- 用 Sony ARW、HEIC、JPEG 和已有 XMP 的副本按同名组成三组，两版各通过 11 项连续改星、转场首写及跨组并行检查。逐来源读回一致，没有出现瞬时假冲突。样片来自不同文件，组关系由验收夹具构造。
- 标准版另用临时验收包从系统 DocumentsUI 选择本轮独立目录，操作系统授予持久读写权限。改为 4 星后强停重启，三个内嵌评分、已有 XMP 和主屏均读回 4 星。将四个副本拉回主机逐字节比对，每个文件只有一处评分数字发生变化，长度相同。释放持久授权并再启后枚举返回 `AccessDenied`。样片核对后已清理。见[首写](../artifacts/acceptance/android-099/saf-10.txt)、[重启](../artifacts/acceptance/android-099/saf-11.txt)、[字节差异](../artifacts/acceptance/android-099/saf-diff.txt)与[撤权结果](../artifacts/acceptance/android-099/saf-13.txt)。
- 跨 UID 验证通过。标准版用 `ACTION_VIEW` 临时只读授权发送独立 JPEG，AI 版冷启动经入口 Activity 转发，未取得持久权限仍可正确显示 960×640 图像，首卡绑定目标照片。验收采用同机两个应用 ID，未测试第三方相册的批量分享。
- 连续退出暴露了两个独立崩溃。系统分离窗口时仍回调已释放的胶片栏视图，状态提示到期后又会对旧根视图请求布局。现先完成视图分离，延迟刷新在根视图释放后退出。双版均在同一 PID 内完成三轮 Activity 销毁重建，保持平台装配冻结，逐次经 launcher 转发内容 URI，读回上次评分并写回 1、2、3 星。末次退出再等 5 秒，进程仍存活。
- 普通 Release 包各完成 4 次冷启动及 4 次同进程恢复（Home 返回一次、Back 退出再启动三次）。[标准版](../artifacts/acceptance/android-099/standard-release-cycle.log)安装后首次冷启动 865 ms，随后三次冷启动 668–672 ms，同进程恢复 591–605 ms。[AI 版](../artifacts/acceptance/android-099/ai-release-cycle.log)分别为 904 ms、687–702 ms 和 587–608 ms。用时取 Android 的 `TotalTime`。
- 两版均经系统投递前台低内存、严重低内存和后台回收通知，实测进入 Caution、Warning、Critical，回前台后逐级回到 Normal。手机由外接电源供电，未模拟系统实际耗尽内存。

### 大图解码与翻页

24 MP 的 4:2:0 HEIF 由仓内 P3 大图转码，另用 6192×4128 合成纹理验证上传。原硬解路径用 `ByteBuffer.Get(byte[], offset, length)` 逐行传入整幅暂存数组。现在只在持有 MediaCodec 输出 Image 时读取直接缓冲区，按平面 limit、行距、裁剪及像素步长验证范围，逐行复制有效像素，继续沿用原有软件回落和超时。硬解改动前，两版色彩专项各通过 121 项。改动后两版缩放检查各通过 45 项，均命中硬解。6000×4000 全图与软件解码的像素、方向、色彩标签均一致。完整色彩专项尚待复跑。

可调试的标准版 Release AOT 压测使用 18 个文件（JPEG、ARW、HEIF 各一份样片的 6 个副本），`browse` 模式、种子 42、每翻停留 160 ms，三次逐项核对文件及动作顺序一致。计时截止于像素就绪，总时长含停留时间，P95 仅统计成功样本。

| 60 次翻页 | 超过 15 秒 | 总时长 | 成功样本 P95 | 进程峰值 RSS |
|---|---:|---:|---:|---:|
| [修复前](../artifacts/acceptance/android-099/standard-before-stress.jsonl) | 6 次，均为 HEIF | 118.1 秒 | 1471.0 ms | 1476 MiB |
| [修复后](../artifacts/acceptance/android-099/standard-after-stress.jsonl) | 0 | 14.9 秒 | 688.4 ms | 1092 MiB |
| [复跑](../artifacts/acceptance/android-099/standard-repeat-stress.jsonl) | 0 | 14.5 秒 | 676.8 ms | 1030 MiB |

AI 版两轮 Release AOT 的 60 次连翻分别用时 16.3 秒、15.3 秒，P95 为 699.7 ms、730.9 ms，均无超时。相同样本和停留时间下，[600 次连续翻页](../artifacts/acceptance/android-099/ai-soak-stress.jsonl)用时 107.8 秒，0 次超时，像素就绪 P95 为 10.6 ms，进程峰值 RSS 为 1173 MiB。压测关闭了后台相似索引。600 次翻页在 18 个文件间循环，缓存命中率 98.8%，首次显示均为代理图。该结果仅反映小样本重复浏览，无法推断大图库冷解码速度或界面帧率。

### 版本隔离和推理

- 两版均验证原图即时 CV 写入并可从库恢复，增强和诊断未覆盖原图 CV 或改变源文件。AI 版即时计算未写 CLS 或 patch，显式提取后才有完整记录。设备上的 ONNX Runtime 1.24.4 在注册 NNAPI 时报告不支持，实测走 CPU 回落。标准版发行 APK 未包含 DINO 模型或 ONNX 运行时。
- Debug 启用程序集预加载，标准版使用 Assembly Store，AI 版使用独立程序集。AI Debug 开启 Assembly Store 时反复在启动阶段因 Mono 的 `FileNotFoundException` 断言退出。使用独立程序集后，两次直接启动混合目录压测仍收到 SIGSEGV，缺少定位原因的调用栈，见[首次](../artifacts/acceptance/android-099/ai-after-stress-exit.log)和[再次退出记录](../artifacts/acceptance/android-099/ai-direct-exit.txt)。AI Release AOT 翻页压测与普通 Release 冷启动、返回重进均未复现。正式 Release 沿用原有 AOT 和 Assembly Store 配置，两版构建均 0 警告、0 错误，原生日志门禁通过。

## 先前集成验收证据

### 共享层整改复测

证据保存于 `artifacts/acceptance/rc-review-099/`。共享检查使用独立的构建输出目录，Windows 原生专项各自使用隔离的数据根。

| 验证项 | 结果 |
|---|---|
| Release 共享契约 | [标准版](../artifacts/acceptance/rc-review-099/final-core-standard.log) 4,839 项通过，[AI 版](../artifacts/acceptance/rc-review-099/final-core-ai.log) 4,924 项通过，均 0 失败。各跳过 macOS 路径拼写与活动 WAL 迁移的旧库删除分支，Windows 已验证后者的保留旧库路径。 |
| Windows Debug 原生冒烟 | [标准版](../artifacts/acceptance/rc-review-099/lit-win-standard-smoke/checks.json) 62 项、[AI 版](../artifacts/acceptance/rc-review-099/lit-win-ai-smoke/checks.json) 65 项全部通过。 |
| Windows Debug 评分专项 | [标准版](../artifacts/acceptance/rc-review-099/final-win-standard-rating/rating-checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-rating/rating-checks.json)各 3 项通过。 |
| Windows Debug 色彩专项 | [标准版](../artifacts/acceptance/rc-review-099/final-win-standard-color/color-checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-color/color-checks.json)各 26 项通过，各有 1 项物理显示验证范围说明。 |
| Android Debug Compile | [标准版](../artifacts/acceptance/rc-review-099/final-android-standard.log)和 [AI 版](../artifacts/acceptance/rc-review-099/final-android-ai.log)均 0 警告、0 错误。本机没有连接设备。 |
| 文案生成校验 | 中英文 548 条令牌和 62 份受护文件通过 `python Tools/generate-strings.py --check`。 |

**屏幕取色条件**。Windows 标题栏使用合成材质，冒烟检查从实际屏幕取色。显示器关闭时，[标准版](../artifacts/acceptance/rc-review-099/final-win-standard-smoke/checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-smoke/checks.json)在灰度 0 样本读到 `#000000`。保持构建和阈值不变，测试窗口出现后用一次零位移鼠标事件唤醒显示器，[确认屏幕开启](../artifacts/acceptance/rc-review-099/lit-sampling.log)后两版均通过。未修改系统电源方案。

**标准版 Release 性能复测**。沿用[首轮基准程序](../artifacts/acceptance/remediation-099/perf-bench/Program.cs)，[最终结果](../artifacts/acceptance/rc-review-099/final-perf.log)中 3 万条合成记录全量投影的 7 次中位数为 20.17 ms、当前线程分配 19.82 MiB，筛选 4–5 星为 23.93 ms、19.13 MiB。用同一 JPEG 的 1,000 份副本重开目录并完成全部 EXIF 加载耗时 432.1 ms，进程累计分配 384.0 MiB。累计分配量不能当作常驻内存。完整重读仍有优化空间，真实混合图库和慢介质需另测。

### 第二轮集成证据

证据目录为 `artifacts/acceptance/remediation-099-r2/`。全部使用隔离目录与 `Fixtures/` 只读输入或隔离副本。

| 验证项 | 命令 / 路径 | 实测结果 |
|---|---|---|
| Standard Release `CoreContractCheck` | `dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=standard`（[日志](../artifacts/acceptance/remediation-099-r2/core-contract-standard.log)） | **4826 PASS / 2 SKIP / 0 FAIL**（较 R1 新增 390 项，较基线 3931 新增 895 项） |
| AI Release `CoreContractCheck` | `dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=ai`（[日志](../artifacts/acceptance/remediation-099-r2/core-contract-ai.log)） | **4907 PASS / 2 SKIP / 0 FAIL**（较 R1 新增 416 项，较基线 3967 新增 940 项） |
| Windows Standard 原生冒烟 | `artifacts/acceptance/remediation-099-r2/win-std-smoke/checks.json` | **62 PASS / 0 FAIL** |
| Windows Standard 色彩专项 | `artifacts/acceptance/remediation-099-r2/win-std-color/color-checks.json` | **26 PASS / 0 FAIL**（另 1 项物理显示边界） |
| Windows AI 原生冒烟 | `artifacts/acceptance/remediation-099-r2/win-ai-smoke/checks.json` | **65 PASS / 0 FAIL** |
| Windows AI 色彩专项 | `artifacts/acceptance/remediation-099-r2/win-ai-color/color-checks.json` | **26 PASS / 0 FAIL**（另 1 项物理显示边界） |
| Android Debug 编译（Standard / AI） | `dotnet msbuild PhotoViewer.Android/PhotoViewer.Android.csproj -restore -t:Compile -v:m -p:Configuration=Debug -p:PhotoViewerEdition=standard\|ai`（[standard](../artifacts/acceptance/remediation-099-r2/android-compile-standard.log) / [ai](../artifacts/acceptance/remediation-099-r2/android-compile-ai.log)） | **双版均 0 警告 0 错误** |

R2 新增的重点确定性回归（全部包含在上述双版 `CoreContractCheck` 实测中）：
- **受控并发评分与修订一致（无 `Task.Delay` 猜测）**：旧请求人为延迟被 `Superseded` 不覆盖新请求；`3→4→5` 突发与前笔写完到解除闸之间排队连续 `Applied` 不误拒；检查与 `PrepareAsync` 之间外部替换被拒且不作为新基线；提交与写后校验之间外部修改被捕获不标自写；失败先失效再重载恢复后重试 `Applied`；热缓存 `PhotoLoadSession.DisplayedRevision`（`ObservedContentRevision == null`）与快速打开阶段一防误写；`library.db` 与 `features.db` 同步单调顺序验证。
- **侧车来源与不透明父目录**：不透明 ID 目录已知直接父目录传递成功写回双来源，独立不透明 URI 不猜树根；目录 `AccessDenied`/`AccessRevoked` 写盘拒写、严格读抛出、宽松读报 `Unreadable` 不静默漏源；目录枚举 `Unsupported` 读盘兼容 `.XMP`/`.Xmp`、写盘保守拒写零修改。
- **有界代际追踪、O(1) 分析失效与无 EXIF 刷新计数**：5×500 冷路径不污染 `_storageEpochs` 且零无效广播，热缓存/活动会话/在途解码/含 `#` 即时分析项失效并安全回收归零、晚到旧代际不回填；10 张无 EXIF 文件带有效 `RatingSidecarIndex` 刷新时父目录 `GetItemsAsync`/`FindFileAsync` 计数均为 `0`。
- **特征库并发清库与危险路径**：长读事务保持 WAL 读标记期间 `DeleteDatabaseAsync()` 事务清空成功（`checkpoint busy` 安全处理不删主库与侧文件、读者快照不损坏、新连接见 0 行、`library.db`/`io_cache.db` 未动），读者关闭后再次清库完成物理回收；拒绝 `library.db`/`io_cache.db`/`-wal`/`-shm`/`-journal`/目录/空路径。
- **显式原子新建能力**：`Unknown`、仅声明 `CreateChild+AtomicReplace` 及 `Unsupported` 目录在 `IFolderRef.CreateFileWithContentAsync` 默认实现、`RatingSyncPlanner`、`RatingSyncExecutor` 均被拒绝且零空文件/零 `CreateFileAsync` 调用。
- **`ARCH-07` 双输出端脱敏与诊断模式**：含真实格式化 Windows/Unix/`content://` 路径及多层含路径内层异常的日志，在文件与平台双输出端均零客户名/路径泄露且保留级别、类别、阶段、安全数值与 `StorageException(ObjectGone)`/`IOException`/`FileNotFoundException` 类型码；显式诊断模式完整保留明细。

### 首轮专项证据

证据目录：`artifacts/acceptance/remediation-099/`。
- Windows Release 压测命中率（`ab` 20 翻）：`cacheHitRate = 0.950`（基线 `0.000`）、`texHitRate = 0.900`、`p50Ms = 2.3`、`timeouts = 0`。
- 列表投影与千张重开基准（Standard Release）：`Project` 中位耗时/分配 1k `1.27ms / 0.67MiB`、10k `18.96ms / 6.61MiB`、30k `38.71ms / 19.82MiB`（分配降 ~76%）；千张重开 `444.1ms / 384.4MiB`。
- `ColorTestTool`（Release）：`68 PASS / 0 FAIL`；`HeifFastDecodeTest`（Release）：`selftest` / `e2e` / `smoke` / `read` 4 套件全部 PASS。

## 未闭环、未验项与保留待验范围

- **发布前复核**。Mac AI 版在 8 GB 低内存设备与真实混合图库的长期耗电/体验复核。HEIF 内嵌小图需使用带 `thmb` 的实拍样本。
- **无本机运行/真机条件的未验项（明确未验）**：
  - **macOS / iOS / iPadOS**。Mac 外置盘、跨屏和多进程长事务仍需专项验证（区分大小写 APFS 卷的存储身份与真实本地侧车读写/歧义拒写已通过共享契约双版实测）。iPad 真机（XJH-mini7）已完成 11 项核心套件与 CPU 推理/批量验证，当前 iOS ONNX Runtime NuGet 未编入 CoreML EP；Files 与第三方文件提供器的实际授权、后台执行时间耗尽、系统强杀恢复及 VoiceOver 实听仍待专项验证。
  - **Android**。还需其他厂商与低内存机型、外置慢介质及第三方云盘、实拍 10 位与 4:2:2 HIF、息屏恢复、写回中断电或强杀、长时间发热和耗电测试。AI 版需核实 NNAPI 支持及 CPU 回落下的长期性能，另查 Debug 直接启动混合图库压测时的原生退出。
  - **Windows 真多屏/HDR/ACM 切换与硬件设备恢复**：需物理显示器与系统配置实测（双 4K SDR 独占桌面双版完整回归已闭环）。
- **按口径保留的有证据待验项（未擅自改算法、UI 或阈值）**：
  - 其余品牌实拍 RAW 样本矩阵（CR2/DNG/ORF/RW2/SRW，ARW/CR3/NEF/RAF 已完成首轮实测，RAF 内嵌解析与写入边界已记录）与低预算 RAW 首帧/正式图策略取舍；
  - HDR（PQ/HLG）支持评估（当前保持明确拒绝，不做隐式 tone map）；
  - 抖动判断算法（独立盲测集评估后再决定是否换算法）；
  - 跨端 DINO 模型导出数值一致性比对与重训；
  - 十万级大库相似检索索引改造；
  - 真实断电、操作系统强杀与多软件并发写回长稳测试。
- **产品范围**。`FeatureExposurePolicy.IsRatingDatabaseAvailable` 保持 `false`，矩阵同步入口保持关闭。验收使用隔离数据，未改动训练仓库、用户照片或配置。
