# AI 推理、清晰度/抖动分析与特征缓存规范（AI）

**意图**：以统一指纹、解耦模型/引擎契约与受控工作集约束视觉嵌入推理、1:1 清晰度/抖动/失焦分析、批量索引、分析栏派生缓存与多实例推理会话；只持久化版本可追踪的原始特征，派生诊断全部现算，严格按需计算并遵守版别边界。

> **分工**：产品可见行为与版别边界见 [scope.md](../spec/scope.md)、[editions.md](../spec/editions.md)、[analysis.md](../spec/analysis.md) 与 [similarity.md](../spec/similarity.md)；跨模块索引见 [architecture.md](../architecture.md)。

### AI-01 原始特征与派生层分离 · 必须

- **意图**：特征库只存版本可追踪的原始数据，任何派生诊断都可由原始数据确定性重算。
- **规则**：
  - `features.db` 只持久化：
    - `photo_features`：视觉全局特征（主键 `(fingerprint, model_id)`，L2 归一化 `float32` 小端 BLOB）；
    - `photo_patches`：视觉空间 patch tokens（主键 `(fingerprint, model_id)`，元素精度与动态网格尺寸由 `model_id` 对应规格确定，支持 `float16` / `float32`）；
    - `photos.cv_grid`：保守稳定通道（`LegacyCv`，当前默认）的 32×32×7 标量网格与显示朝向尺寸（`cv_grid_spec = cv_grid_v5_contrast`）；
    - `photo_blur`：现代多引擎通道（`PhotoBlur`，按引擎切换）的 1:1 清晰度 / 抖动 / 失焦原始分析载荷（主键 `(fingerprint, engine_id)`，版本化小端二进制载荷 `BLR1`，仅含逐格原始量 `[sharp_prob, motion_prob, defocus_prob, cos2θ, sin2θ, log_extent, valid_weight]`、采样几何与规范像素尺度，附提取时源图显示朝向尺寸 `image_w`、`image_h`）；
    - `photos` 拍摄参数 `focal_length`、`aperture`、`shutter_speed`、`crop_factor` 与训练评分快照 `rating`（`DATA-06`）。
  - 模糊/抖动分析经 `BlurAnalyzerRegistry` 冻结闸路由：`LegacyCv`（默认）读写 `photos.cv_grid`，`PhotoBlur`（挂载 `IBlurShakeAnalyzer` 或外挂 `dev-models/blur/`）读写 `photo_blur`，两表物理隔离，支持切换与无损回退；同通道内按 `model_id` / `engine_id` 精确匹配，不匹配视为未命中。
  - 锐度热力图、抖动/失焦热力图、综合判定、PCA-RGB、参考点 cosine 热力图与徽标标签在读取或展示时由原始特征现算。
- **禁止与故障**：
  - 禁止混用旧版特征或静默回退旧算法；禁止全局聚合分、判定结果与等效焦距或快门比等换算值入库。

### AI-02 有界批量提取流水线 · 必须

- **意图**：批量提取在有限工作集内流水推进，不挤占交互、不因压力波动自锁。
- **规则**：
  - 批量提取（`FolderFeatureIndexer`）只在 AI 版存在（`ARCH-05`）。
  - 按 `PhotoFingerprint` 聚合同次曝光的不同格式文件；每组的**分析源文件**按解码代价升序选择（HEIF → JPG → 其它 → RAW），与展示代表文件（`APP-03`）相互独立；无法计算指纹的文件各自成组。
  - 每组按当前活跃 `model_id` 与活跃模糊后端通道（`LegacyCv` 核对 `photos.cv_grid_spec`，`PhotoBlur` 核对 `photo_blur.engine_id`）评估 `(needCls, needPatch, needBlur)`，全部齐备即跳过；分析源文件解码失败或拿不到全分辨率有效帧时，回退尝试同组其它文件并保留已成功部分（应当）。正式内置视觉模型首次启动批量提取前，静默清理 `photo_features` / `photo_patches` 中非活跃旧 `model_id` 滞留行；外挂调试模型跳过清理以保护正式库。
  - 视觉特征与模糊分析分别以有界队列与有限在途组数推进；批量推理排队优先级低于交互请求，多 ONNX 会话共享进程级优先级推理闸与独占 CPU 调度器。
  - 分析取图优先借用展示缓存中的全分辨率图（或已达源分辨率的代理）；未命中时在后台短命解码，产物不进浏览 LRU，统一转为显示朝向 sRGB8。
  - 批量、单张与诊断入口按同一引擎规格从全分辨率分析图裁取有效 `uint8` 局部块。原生尺度逐像素采样，尺度记为 1。默认规格按长边上限约 `6000 px` 规整，块边长 `256`，长边网格数 `14`。变更采样规格、权重或输出语义须更换 `engine_id`。批量与诊断裁块后**立即释放全分辨率原图租约**，再排队进入推理闸。
  - 工作集准入许可覆盖至取图与裁块/计算完成。准入不足时：有可释放的在途分析 root 则等待其释放后重试；否则定向回收缓冲池空闲与非当前图主缓存（保留当前图与缩略图分区），仍不足则以 `MemoryAdmissionException` 拒绝（`MEM-03`）。
  - 显式批量提取独立持有目录访问租约，用户切换目录时继续推进；前后台行为见 `APP-06`。
- **禁止与故障**：
  - 等待准入只在取消或进入 `Critical` 时中止，不得在 `Caution` / `Warning` 下无限等待回到 `Normal`；嵌套取图禁止等待外层分析 root。

### AI-03 特征库写入汇聚 · 必须

- **意图**：特征写入单路串行、增量提交，写后进程缓存即时一致。
- **规则**：
  - 批量写入汇聚为单路串行（`PhotoDatabase.WriteIndexedAsync`）：视觉与模糊分析路径各自完成即提交；空 BLOB 不覆写已有项，空的 EXIF 快照与 `rating` 经 `COALESCE` 保留旧值。
  - **单图模糊/CV 分析回写**（两版均有）：分析栏即时计算在当前照片全分辨率源图上完成时（与批量提取同一取图口径与活跃模糊通道：`LegacyCv` 写 `photos.cv_grid`，`PhotoBlur` 写 `photo_blur`），经同一串行写入路径持久化（[scope.md](../spec/scope.md) SCOPE-03）。雾天增强图、非源分辨率图以及无法计算指纹的照片不回写。
  - 批量写入、单图 CLS 回写、单图模糊分析回写与评分快照更新全部受 `DATA-04` 写入代际门控。
  - 批量入库或单图模糊分析回写成功后，经两版共有的特征写入事件发布通知（不绑定仅 AI 版存在的批量索引器）：驱动受影响照片的徽标重判，并使旧的缺失/未提取缓存失效；批量入库驱动分析栏当前图重路由，单图回写不得对刚刚完成展示的同一触发帧产生自触发闪烁或二次重路由。
  - `DinoFeatureCache` 只在数据库命中或持久化成功后写入内存。
- **禁止与故障**：
  - 禁止不受代际门控的即发即忘特征库写入；禁止内存中保留未落盘的孤立向量。

### AI-04 单图懒加载、模型规格与分数标定 · 必须

- **意图**：单图懒加载只在需要时发生，视觉模型规格运行时可解耦替换且跨模型相似度语义一致。
- **规则**：
  - 相似计算只在相似面板展开且文件栏可见时触发单图懒加载与聚类重算（[scope.md](../spec/scope.md) SCOPE-01、SCOPE-02）；面板收起或文件栏隐藏立即取消在途计算。
  - `DinoFeatureCache` 对同一指纹单飞去重，遵循 `ARCH-09` 单飞取消约定。
  - 视觉嵌入默认随包规格为 `DINOv3 ViT-S/16 @ 256`（`dinov3_vits16_fp16w_256_v1`，16×16 FP16 patch、`uint8` 图内归一化、17 点保序回归 `ScoreCalibration`），同时保留 `DinoV3VitS518` 回退预设与 `dev-models/vision/` 启动期外挂覆盖。运行时规格对象 `VisionModelSpec` 经 `IVisionEmbeddingEngine` 屏蔽具体网络结构差异。
  - 批量与单图两路的视觉输入经同一取图与预处理入口（目标短边满足当前规格输入、显示朝向 sRGB8、静态固定尺寸；新模型优先采用 `uint8` 输入与图内归一化），同一照片两路全局特征一致。
  - 相似度计算经当前规格的 `ScoreCalibration` 单调映射将原始余弦校准到统一 `[0, 1]` 展示与阈值区间（[similarity.md](../spec/similarity.md) SIM-08）。

### AI-05 分析栏展示状态机与缓存所有权 · 必须

- **意图**：分析栏切图不阻塞主图，缓存通道互不干扰，位图所有权清晰。
- **规则**：
  - 四端原生分析栏共用位于 B3 `ViewModels.Analysis` 的 `AnalysisPresenter`（及宿主契约 `IAnalysisHost`、`AnalysisTile`）；数据库读取、派生计算与即时重算推迟至后台优先级，不阻塞 `PhotoLoadSession`。
  - 切图：EXIF 已就绪且命中缓存时同步切换；否则异步读库或现算，期间保留旧图展示至新数据就绪（边界见 [analysis.md](../spec/analysis.md) ANALYSIS-10），后台读取展示位图前先取得位图租约。
  - **全分辨率门控**：抖动/锐度即时计算仅在源分辨率原图就绪后执行，直接复用分析栏已加载的全分辨率位图；代理过渡期不抢跑计算，等待 Full 到达后自动重路由；永久无法取得源分辨率的照片保持「未提取」。
  - `AnalysisResultCache` 两条通道：
    1. **指纹 LRU**：按 `PhotoFingerprint` 索引「读库 + 现算」结果，容量 `32` 项；条目随数据携带动态 `(PatchGridW, PatchGridH, Dim)` 与版本化模糊分析结果，切图时按当前条目网格重置 Cosine 参考点；
    2. **即时计算缓存**：按 `StorageId` 索引（雾天增强附 `#enhanced` 后缀并编码当前启用的 DINO/CV 能力），承载增强重算与未提取回退产物；除单图模糊分析回写（`AI-03`）外不写 `features.db`，随对应 `Full` 主图缓存淘汰或清空同步失效，`InvalidateAll` 时整体清空。
  - 缓存条目持有的诊断位图归 `AnalysisResultCache` 所有，展示器与宿主只读引用；`AnalysisPresenter` 自建的位图（直方图、点击重算的 cosine 图）归展示器所有，在切图、还原中心点、替换或释放时显式释放。
  - 增强重算与未提取回退分别受 `AnalysisImmediateCompute`（DINO）与 `AnalysisImmediateCvCompute`（CV）门控；未提取回退先等待防抖（`motion.analysis.fallback.delay`）并等待主图与缩略图解码通道空闲。
- **禁止与故障**：
  - 禁止对缓存所有的位图调用 `Dispose`；快速翻页期间不得产生推理或模糊分析开销；禁止在缩小代理图上输出模糊/锐度即时结果。

### AI-06 诊断只读与抖动/失焦徽标 · 必须

- **意图**：诊断页与缩略图徽标只消费已有数据，不产生隐式写入。
- **规则**：
  - DINO 诊断页与 CV 诊断页命中 `features.db` 时直接现算派生层；未命中时只对当前照片显式现算并保留在页面内存。
  - `ShakeFlagService` 按当前活跃模糊后端通道只读特征库（`LegacyCv` 读 `photos.cv_grid` 现算刚体拟合与 `ShakeClassifier`；`PhotoBlur` 读 `photo_blur` 现算 `BlurVerdictEvaluator`）并回填 `ImageFile.IsShake` 与 `ImageFile.ShakeLabel`；空库或无匹配记录时直接短路，全部归为未判定。快门参考直接消费已加载的 `ImageFile.ExifData`，仅作诊断展示、不参与自动判定。
  - 标准版与 AI 版共用同一双通道端口（默认零 ORT 的 `LegacyCv`，并在 `PhotoBlur` 通道支持挂载纯 C# 或 AI 版 ONNX 引擎），保留模糊/CV 现算、诊断页与单图回写（[editions.md](../spec/editions.md) EDITION-04、EDITION-05）。
- **禁止与故障**：
  - 诊断页禁止回写 `features.db`；徽标判定全程零解码、零推理；标准版禁止隐式空写或清理视觉特征表（`DATA-07`）。

### AI-07 推理会话、导出规范与许可证准入 · 必须

- **意图**：多模型推理在任何平台上都以同一算法与数值语义稳定运行，加速能力只是可选优化，且入包模型合规可控。
- **规则**：
  - 推理基础设施采用可实例化的 `OnnxSessionHost`（仅 AI 版编译）：每个模型会话隔离持有 `InferenceSession`、独立 GPU 失败回退标志、独立 `IMemoryClient` 与可选后端策略；全部会话共用进程级优先级推理闸与独占 CPU 调度器，防止并发会话争抢移动端 CPU。
  - 平台加速提供器注册在启动装配期注入并随容器冻结（`APP-04`、`APP-05`），冻结后不可变。
  - 加速提供器初始化失败或推理期抛错时，记录诊断并仅将该会话切换为 CPU 会话重试，保持同一算法与数值语义，不影响其它已实例化会话。
  - 推理会话延迟创建，首次创建时校验输入/输出张量名与静态维度；受压卸载按独立会话遵循 `MEM-05`。
  - 随包 ONNX 模型资产由各平台随包分发并经 `IAppResourceProvider` 按逻辑资源标识加载，且必须满足以下硬约束：
    1. **许可证白名单**：模型权重、架构与训练/评测数据须满足商用许可合规（禁止 CC-BY-NC / 仅研究许可权重入包）；
    2. **静态固定 shape 与跨端统一字节**：固定 batch 与空间维度（无动态维与 Reshape `-1`），四端使用同一份跨端导出字节与 SHA-256；
    3. **移动端纯 CPU 算力预算**：按移动端仅 CPU 执行确定预算上限（单图视觉模型 `≤ 7 GMACs`，单图模糊模型 `≤ 5 GMACs`）；
    4. **数值格式与图内预处理**：禁止以纯 FP16 计算图发布（避免 CPU 后端算子覆盖缺失破坏跨端一致），采用 FP16 权重存储 + 图内 Cast 回 FP32 计算（或经四端实测数值一致的 weight-only INT8），预处理归一化优先内置于图内。
- **禁止与故障**：
  - 禁止静默吞错或因加速失败中止服务；禁止单个模型加速失败连带拖垮其它会话；禁止依赖已退役 UI 框架的资源 URI 语义。
