# AI 相似模型与抖动/失焦分析解耦重构计划

> 状态：执行中 — M0、M1a、M1b 已完成，下一步 M2a / M3（2026-12-31）
> 关联规范：[Design/backend/06-ai-analysis.md](../Design/backend/06-ai-analysis.md) · [Design/backend/02-identity-db.md](../Design/backend/02-identity-db.md) · [Design/backend/05-memory.md](../Design/backend/05-memory.md) · [Design/spec/analysis.md](../Design/spec/analysis.md) · [Design/spec/tools.md](../Design/spec/tools.md) · [Design/spec/editions.md](../Design/spec/editions.md) · [Design/spec/similarity.md](../Design/spec/similarity.md) · [Design/spec/scope.md](../Design/spec/scope.md) · [分发包体积优化计划](distribution-package-size-optimization-plan.md)

## 1. 背景、目标与战略边界

当前 AI 与分析模块存在三类结构性约束：

1. **抖动算法物理根基薄弱且强耦合**：现有 `CvGridExtractor`（结构张量 + Marziliano 边宽）与 `CvHeatmap` / `ShakeClassifier`（基于少量样本拟合的多级阈值树与刚体拟合）难以可靠区分方向性建筑/纹理与相机抖动，且 32×32×7 标量与四端自定义矢量绘制强绑定。
2. **相似模型过重且规格写死**：当前 `dinov3_vits16.onnx`（FP32，518×518，约 31 GMACs，82.6 MiB）单靠一项占据 AI 版绝大部分体积与推理耗时；`518 / 384 / 32` 写死在共享核心、设计令牌与 Web 参考壳中。
3. **ONNX 基础设施为静态单例**：`DinoFeatureExtractor` 的会话、优先级闸、GPU 失败回退标志、加速后端注册与内存客户端均为进程级全局唯一，无法安全承载第二个 ONNX 模型。

**本期目标**：

- **优先题材**：风光 / 扫街 / 建筑（通用高结构区域与对焦点优先，不依赖人脸检测）。
- **产品与训练显式分叉**：`Training/` 独立仓继续追求最高精度（保留 518 及更大骨干探索选片训练目标）；产品 `Pikro AI` 走轻量化产品化路线，拆分为**「轻量视觉相似模型」+「1:1 极轻抖动/失焦模型」**两颗专职小模型，严守算力与体积预算。旧 `CvGridExtractor` / `CvGridResult` 暂冻结保留（或迁入 `Training/DatasetBuilder`），不随本期删改，待训练侧完成迁移后再独立退役。
- **标准版红线**：零 ONNX Runtime、零原生推理库依赖，通过同一解耦分析接口挂载纯 C# 经典方案（或经实测证明收益显著后再启用的 `<1 MiB` 纯 C# SIMD 极简网络）。
- **实测驱动锁型**：离线阶段以公开真实数据集（RealBlur-J / CUHK）做客观门槛过滤，过关候选直接带入真实个人照片库与四端真机验证效果、误报率与耗时，不在 M0 额外发起大规模人工标注。

### 延期备忘（不在本期范围）

- 人脸/眼部检测与多主体 1:1 特写面板（人像/活动向）
- 闭眼/眨眼三态检测（人像/活动向）
- 全文件夹时间+像素级连拍自动折叠（Burst Stacking）与多图并排同步缩放对比（Survey Mode）
- 高光/暗部溢出斑马纹警告（Clipping Overlay）

---

## 2. 硬约束：许可证白名单、四端执行现实与算力预算

### 2.1 许可证白名单（M0 准入门，未过审不得入包）

| 类别 | 可用（允许入产品或训练） | 禁止入包（仅限离线对照或排除） |
|---|---|---|
| **视觉相似模型** | `DINOv3`（沿用仓内 `dinov3-license.md`）、Apache-2.0 架构 | `MobileCLIP 2`（Apple AMLR，仅研究） |
| **抖动模型与骨干** | **完全自有权重定制小型 CNN**（以自有清晰原片合成训练）；`RepViT` / `MobileNetV4`（Apache-2.0，仅在算力达标时考虑） | `ConvNeXt-V2`（CC-BY-NC-4.0）；`QualiCLIP` / `ARNIQA`（非商用受限且仅输出标量质量分） |
| **训练与评测数据** | 训练：自有 `D:\PhotoDB` 清晰原片线性光合成；外部评测：`RealBlur`（CC-BY-4.0） | `CUHK` 模糊数据集（仅限内部评测，不参与训练） |

### 2.2 四端执行现实与 ONNX 导出硬规范

依据 0.9.9 真机验收事实（iOS 当前 ORT NuGet 未编入 CoreML EP、Android ORT 1.24.4 注册 NNAPI 报不支持，移动端实际均走 CPU；Mac CoreML MLProgram 遇动态维度建会话失败、首次静态编译约 20.9 秒且缓存约 389 MiB、单会话 IOSurface 约 456 MiB；Windows 此前需做 DirectML 专用 Reshape 后处理且长期路线转向 Windows ML），选型与导出必须遵守以下红线：

1. **按“移动端只有 CPU”定算力上限**：不能把 GPU/NPU 加速当作可用性前提，四端必须满足 `AI-07` CPU 回退一致语义。
2. **全部 ONNX 导出为静态固定 shape**：固定 `B`、固定 `H`、固定 `W`（导出后固化动态维度，杜绝 CoreML/NNAPI/DirectML 动态维与 Reshape `-1` 问题），四端统一同一份跨端导出字节与 SHA-256。
3. **禁止纯 FP16 计算图发布**：ORT CPU 后端 FP16 算子覆盖不全。模型采用 **FP16 权重存储 + 图内 Cast 回 FP32 计算**（ORT 加载期常量折叠，包体减半、四端均以 FP32 数值一致执行）；如需进一步压缩，仅在四端实测通过后再采用 weight-only INT8。
4. **预处理内置图内**：模型输入直接接收 `uint8` RGB 张量，在 ONNX 图内完成 `uint8→float32` 与均值方差归一化，既把主机张量传输体积缩小 4 倍，也根除 C# 与 Python 侧预处理漂移。

### 2.3 算力与内存预算

- **视觉相似模型**：单图 **≤ 7 GMACs**（相对现 DINO@518 的 ~31 GMACs 提速约 5 倍）。
- **抖动/失焦模型**：单图 **≤ 5 GMACs**（按有效采样块合计；单 `256²` 块 **≤ 50 MMACs**，或等价全卷积大裁块预算），确保移动端 CPU 批量不拖垮吞吐。
- **工作集内存纪律**：抖动分析在采样阶段先把有效块裁成 `uint8` 小图（约 15–20 MiB），**立刻释放全分辨率原图租约（24MP 约 96 MiB+）** 后再排队进入推理闸，避免持有整幅原图等待锁导致 `AI-02` 准入卡死；Mac CoreML 双会话同时驻留的原生峰值需实测并在 `MEM-05` 修剪矩阵中为新会话登记独立修剪策略。

---

## 3. 总体解耦架构

### 3.1 共享 ONNX 基础设施重构：`OnnxSessionHost`

将当前静态单例 `DinoFeatureExtractor` 重构为可实例化的 `OnnxSessionHost`（仅 AI 版编译）：

- **每会话隔离状态**：各自持有 `InferenceSession`、独立 GPU 失败回退标志（一模型在 DML/CoreML 失败不拖累另一模型）、独立 `IMemoryClient` 与延迟卸载意图、独立后端策略（例如按规格配置是否允许 CoreML 或 DML 自由维覆盖）。
- **进程级共享调度与推理闸**：所有 ONNX 会话共用同一个进程级优先级闸与独占 CPU 调度器——交互请求跨会话优先于批量后台，且避免视觉与抖动双会话同时按 `ProcessorCount` 开满线程造成移动端 CPU 过度争抢。
- **装配冻结**：平台加速 EP 配置从游离静态 `ConfigureSession` 迁入 `Bootstrap` 启动装配并随容器冻结。
- **Debug 启动期外挂加载**：仅在 Debug 或专用测试编译开关下，允许启动冻结前从应用数据根 `dev-models/{vision,blur}/` 一次性加载外挂 `.onnx + spec.json`，不做运行期动态热切（避免污染 `AnalysisResultCache` / `ShakeFlagService` 状态机）；同时提供按非当前 `model_id` / `engine_id` 清理历史实验数据的维护能力。

---

### 3.2 线一：视觉相似与空间特征框架（仅 AI 版）

1. **模型规格对象 `VisionModelSpec`** + **统一端口 `IVisionEmbeddingEngine`**：
   - 字段：`ModelId`、`AssetPath`、`InputSize`、`FeatureDim`、`PatchGrid`（可空）、`InputName`、`ClsOutputName`、`PatchOutputName`（可空）、`ScoreCalibration`、`BackendPolicy`。
   - 保留现有 `dinov3_vits16_f32_518_v2` 作为 `M1a` 过渡默认，待 `M1b`/`M3` 完成标定与验收后切换主选模型。
2. **主选轻量化模型：`DINOv3 ViT-S/16 @ 256`（FP16 存储 + 图内 Cast FP32）**：
   - 算力约 **6.2 GMACs**（vs 现 31 GMACs，提速 ~5×），包体约 **43 MiB**（vs 现 82.6 MiB，减半），保留 **16×16** 空间 patch 网格，且与 `Training/` 同族。（不首选 `DINOv3 ConvNeXt-Tiny`：其输出步长为 32，256 输入仅 8×8 网格，512 输入达 23.5 GMACs 几乎无提速，且参数 29M 反大于 ViT-S 的 21M。）
   - 若后续仍需进一步减重，再实测 `DINOv3 ViT-S/16 @ 256` 的 weight-only INT8（约 22 MiB）。
3. **相似分数标定 `ScoreCalibration`**：
   - 现有设置滑块范围 `0.75–0.95`（默认 `0.85`）与柱条下限 `sim.score.lowerBound = 0.75` 按 518 余弦分布标定。`VisionModelSpec` 携带单调标定曲线（分段线性 / 保序回归，由 `Training/audit/golden_cluster_eval.py` 黄金近重集拟合），把原始余弦映射回统一 UI 分数区间，确保换模型不破坏用户既有阈值和界面语义。
4. **动态网格与 patch 库瘦身**：
   - `PatchHeatmap`、`AnalysisComputer`、`AnalysisResultCache.Entry`、`AnalysisPresenter`、`DinoDiagnosticPresenter` 全链路携带动态 `(PatchGridW, PatchGridH, Dim)`；退役 `Design/tokens.json` 中写死的 `analysis.dino.patchGrid = 32`。
   - 新模型写入 `photo_patches` 改用 **FP16 存储**（在 `model_id` 后缀区分），结合 16×16 网格，单张 patch 库体积由 **1.5 MB 降至 ~196 KB（瘦身 ~8×）**。

---

### 3.3 线二：1:1 清晰度 / 抖动 / 失焦分析框架（双版共用契约）

```text
规范尺度原图(长边上限~6000px) ──▶ [BlurPatchSampler] 裁出有效 256² uint8 块 ──▶ 立即释放全图租约
                                        │
                                        ▼
                       [IBlurShakeAnalyzer]（按 Edition 注入）
              ├── AI 版：OnnxPatchBlurAnalyzer（定制 0.2–0.5M 轻量 CNN，静态 B）
              └── 标准版：S1′ 经典局部模糊特征+轻量分类器（0 MiB，或视实测升级 S2）
                                        │
                                        ▼
               [photo_blur(fingerprint, engine_id)] 只存逐格原始量 + 采样几何
                                        │
                                        ▼
          [BlurHeatmap / BlurVerdictEvaluator] 派生层现算（结合对焦点与全局方向一致性）
```

#### 1) 为什么不做局部区块解码，以及交互路径为何零额外解码负担

- **关于局部解码**：JPG（顺序熵编码）、HEIF（各端原生解码器无统一随机 tile 裁剪接口）与 RAW（全帧去马赛克与镜头校正）均不具备跨平台高效随机块解码能力；而空间热力图需覆盖全图分布的 60–100 个分散块，逐块解码反而慢于一次完整解码后在内存中切片（`< 5 ms`）。
- **交互路径零额外解码开销**：按 `ANALYSIS-06`，分析栏可见时主图本就会自动加载 Full 原图供对焦点/中心 1:1 细节预览。此前代理期抢跑 CV 反而导致“代理期算一次假结果 → Full 到位后再重算一次”的双重浪费。
- **新交互规则**：抖动/锐度即时计算**仅在源分辨率原图就绪后执行**（直接复用 `ANALYSIS-06` 已加载的 Full 位图，不触发额外解码）；代理过渡期内不抢跑、等待 Full 到达自动重路由计算；若照片永久无法取得源分辨率（如受限平台 RAW 回退内嵌预览），抖动/锐度保持「未提取」，绝不在缩小代理图上输出误导性的假“清晰”热力图。

#### 2) 规范像素尺度与通用采样层 `BlurPatchSampler`

- **规范尺度**：设定长边上限约 `6000 px`（超过如 61MP / 100MP 机身时按规整比例缩放并记录 `canonical_scale`），拉平不同高像素机身在 1:1 下的抖动像素幅度差异，避免 61MP 机身手持照片系统性偏“抖”。
- **网格与有效块剪枝**：按图像纵横比划定空间网格（如长边 12–16 格，总格数 ~96–176 格，参数化由实测取甜点），每格中心裁取 `256×256` `uint8` 块；依据局部亮度跨度与高频梯度快速跳过纯蓝天、均匀水面、死黑阴影（记 `valid_weight = 0`），不进引擎推理。

#### 3) 统一引擎端口 `IBlurShakeAnalyzer`

- **AI 版 `OnnxPatchBlurAnalyzer`**：
  - **静态协议**：固定批次 `uint8 [B_fixed, 3, 256, 256]` 输入（尾批零填充，每批间检查取消令牌），输出每块 6 维原始量：`[sharp_logit, motion_logit, defocus_logit, cos2θ, sin2θ, log_extent]`。
  - **主选结构（取代超标 ImageNet 骨干）**：**定制 6–10 层深度可分离轻量 CNN（0.2–0.5M 参数，单块 ≤ 50 MMACs，整图 ≤ 5 GMACs）**，算子严格限定在 `Conv / DWConv / ReLU·HardSwish / GAP / Gemm`（BN 全部折叠），兼容全卷积大裁块推理，四端 CoreML / DirectML / XNNPACK / CPU 覆盖率最佳且与标准版可选 S2 共享同一算子集。
  - **保留方向与幅度输出（风光场景刚需）**：输出 `(cos 2θ, sin 2θ, log_extent)`，使派生层可基于**全局方向一致性**区分「全图一致的相机手抖」与「三脚架慢门流水 / 浮云 / 过车等局部有意运动」。
  - **训练与防漂移**：以自有 `D:\PhotoDB` 清晰原片在线性光域合成 6-DoF 手抖 PSF 与光学散景核，并叠加锐化、降噪与多解码器（JPG / HEIF / RAW 去马赛克）退化模拟，缩小跨平台解码器差异。
- **标准版引擎（零 ORT）**：
  - **首期 S1′（0 MiB 增量，纯 C#）**：采用社区公认的局部模糊检测与三分类经典框架 **Liu/Li/Jia (CVPR 2008) / Shi (CVPR 2014)**（梯度直方图跨度、功率谱斜率、导数图自相关各向异性与 Yitzhaky–Kopeika 运动方向/长度估计 + 自写基-2 256×256 FFT，不依赖 MathNet），配 KB 级逻辑回归或小型 GBDT 分类器输出同一 6 维原始量。
  - **条件触发 S2（`< 1 MiB` 纯 C# SIMD CNN）**：仅在实测中 S1′ 显著落后于 AI 版定制轻量 CNN 时启动，复用完全相同的折叠算子集，权重采用非 `.onnx` 专用后缀并加入包扫描白名单，且必须在 `CoreContractCheck` 中纳入与 ONNX 参考输出的逐值对拍门禁。

#### 4) 持久化与派生层契约（严守 `AI-01` / `DATA-04` / `DATA-07`）

- **新增纵表 `photo_blur`**（只增不改，`CREATE TABLE IF NOT EXISTS`）：
  ```sql
  CREATE TABLE IF NOT EXISTS photo_blur (
      fingerprint TEXT NOT NULL,
      engine_id   TEXT NOT NULL,
      blob        BLOB NOT NULL,
      image_w     INTEGER NOT NULL,
      image_h     INTEGER NOT NULL,
      computed_at INTEGER NOT NULL,
      PRIMARY KEY (fingerprint, engine_id),
      FOREIGN KEY (fingerprint) REFERENCES photos(fingerprint) ON DELETE CASCADE
  );
  ```
  - 彻底避免多引擎/实验模型互覆；保留原有 `photos.cv_grid` 不破坏，兼容历史库与 `Training/` 过渡。
  - 同步更新 `PhotoDatabase`：`TryClearFeatureTablesLocked` 纳入 `photo_blur`（同步修订 `DATA-04` 特征表清单）、新增按当前活跃 `engine_id` 精确判断空库短路的 `HasAnyBlurAsync(engineId)`、`EvaluateMissingPartsAsync` 传入 `blurEngineId`；活跃引擎由启动期解析的 `BlurEngineDescriptor` 持有，消除编译期 `const` 比较。
- **Blob (`BLR1`) 严格只存原始量（严守 `AI-01`）**：
  - Header：`Magic("BLR1")`、`FormatVersion`、`GridW`、`GridH`、`PatchSize`、`CanonicalScale`、`Flags`（**禁止写入任何全局聚合分或 `ShutterRatio` 等换算值**）。
  - Body：`GridW × GridH × 7` float32 原始平面：`[sharp_prob, motion_prob, defocus_prob, cos2θ, sin2θ, log_extent, valid_weight]`。
- **派生层现算 `BlurHeatmap` & `BlurVerdictEvaluator`**：
  - 读取时基于逐格原始量、Sony 对焦点区域权重与全图方向一致性现算：
    - 锐度热力图（第 6 瓦片：`sharp_prob`）
    - 抖动/失焦热力图（第 7 瓦片：四态配色）
    - 综合判定 `BlurVerdict`（`Insufficient / Sharp / MotionBlur / Defocus / Uncertain`）与置信度。
  - **快门先验处理**：读取时直接消费已加载的 `ImageFile.ExifData`（解决标准版单图回写 `exif: null` 问题）；考虑机身防抖（IBIS）会使 1/f 安全快门存在 5–8 档差异，快门先验**仅作诊断页展示，不参与自动判定**。

---

## 4. UI 行为与视觉变更报审

> 以下列出全部用户可见变更与触发规则，同步落入 [Design/spec/analysis.md](../Design/spec/analysis.md)、[Design/spec/tools.md](../Design/spec/tools.md) 与 [Design/tokens.json](../Design/tokens.json)。

### 4.1 分析栏第 6 张瓦片（锐度）

- 语义从旧 Marziliano 物理边宽（32×32）切换为统一引擎输出的逐格清晰度概率 `sharp_prob`（网格随新采样规格调整，约 16×11），保持最近邻放大热力图、letterbox 比例与共享准星不变。

### 4.2 分析栏第 7 张瓦片（抖动 / 失焦）

- **视觉形态**：废弃压暗原图缩略图 + 32×32 彩色方向矢量线段，改为与锐度/PCA 一致的**最近邻放大热力图**；四态配色（清晰 / 散焦 / 运动抖动 / 无效低纹理暗灰）定义进入 `Design/tokens.json`，四端与 Web 参考壳共用同一令牌源。
- **左上角角标**：显示简洁状态标签（`信息不足` / `清晰` / `抖动` / `失焦` / `不确定`，同步中英文目录）。
- **代理图与占位规则**：非源分辨率期间不抢跑计算，等待 Full 到位自动重路由；无法获取源分辨率时保持「未提取」；`未提取` / `计算中…` / `分析失败` 遵循 `ANALYSIS-09/10`，无新增解释性文案。

### 4.3 缩略图徽标与四端弹出层

- **触发范围**：**「运动抖动」与「失焦」均纳入缩略图徽标触发范围**（由 `BlurVerdictEvaluator` 统一配置开关，若实拍测试中失焦误报偏高可单点关闭，无需重提特征库）。
- **弹出层文案**：四端弹出层（`MacShakePopover`、`WindowsShakeFlyout`、`AndroidShakePopup`、`iOSShakePopover`）随 `ImageFile.ShakeLabel` 同步显示新中英文判定标签（如「运动抖动」「失焦」，替代旧刚体拟合分类）。
- **升级存量数据语义**：切换至 `photo_blur` 后，旧 `cv_grid_v5` 数据按 `AI-01` 不做静默回退——AI 版重新提取后刷新徽标，标准版随浏览（开启即时计算 CV 时）或显式诊断逐步回填，在版本更新说明中如实说明。

### 4.4 工具窗口诊断页与 AI 版 Cosine 瓦片

- **诊断页瓦片**：AI 版 5 张、标准版 3 张排布与等宽几何不变；末位抖动瓦片随分析栏改为热力图。
- **底部整宽结构化文本**：废弃旧 8 行刚体拟合参数，改为纯「标签：数值」结构化读数：
  - 有效区域：`<有效格数>/<总格数>（<占比>%）`
  - 清晰度 / 运动抖动 / 散焦虚化 / 全局方向一致性：百分比或 `[0,1]` 读数
  - 快门参考：当前快门（缺 EXIF 显示 `—`，仅展示不参与判定）
  - 引擎标识：当前 `engine_id`
  - 综合判定：与徽标同源的判定标签
- **Cosine 参考点网格**：随当前相似模型动态网格 `G×G`（如 `16×16`）自动定位，默认中心 `(G/2, G/2)`，点击坐标范围 `0..(G-1)`；若实验外挂模型不输出 patch，复用既有「未提取」占位，不新增新占位状态。

---

## 5. 分阶段实施路线

```mermaid
flowchart LR
  M0["M0 契约、白名单与规范修订"] --> M1a["M1a OnnxSessionHost 重构"]
  M0 --> M2a["M2a 抖动解耦框架 + S1′ + 热力图 UI"]
  M0 --> M3["M3 离线训练、公开集评测与真机探针（Training 仓并行）"]
  M1a --> M1b["M1b 视觉规格化、动态网格与分数标定"]
  M1a --> M2b["M2b AI 版 OnnxPatchBlurAnalyzer 接入"]
  M2a --> M2b
  M3 --> M1b
  M3 --> M2b
  M1b --> M4["M4 统一模型入包、扫描器升级与全端验收"]
  M2b --> M4
```

### M0：规范真源与门禁准备 *(已完成)*

- 已修订 [Design/backend/06-ai-analysis.md](../Design/backend/06-ai-analysis.md)、[Design/backend/02-identity-db.md](../Design/backend/02-identity-db.md)（`DATA-04` 特征表增列 `photo_blur`）与 [Design/backend/05-memory.md](../Design/backend/05-memory.md)（`MEM-05` 双 ONNX 会话修剪行）。
- 已修订 [Design/spec/analysis.md](../Design/spec/analysis.md)、[Design/spec/tools.md](../Design/spec/tools.md)、[Design/spec/film.md](../Design/spec/film.md)、[Design/spec/similarity.md](../Design/spec/similarity.md)、[Design/spec/scope.md](../Design/spec/scope.md)、[Design/spec/editions.md](../Design/spec/editions.md)、[Design/platforms.md](../Design/platforms.md) 与 [Design/status.md](../Design/status.md)。
- 已在 [Design/tokens.json](../Design/tokens.json) 新增 `color.analysis.blur.{sharp,defocus,motion,invalid}` 色彩令牌，并在 `Design/strings/` 新增新模糊诊断与四态角标双语文案令牌，同步重生成 `DesignTokens.g.cs`、`Strings.g.cs` 与 Web `tokens.g.js` / `strings.g.js`。（既有 `analysis.dino.patchGrid` 与 `analysis.background.alpha` 待 M1b / M2a 移除最后消费方时一并从 `tokens.json` 删清，确保 M0/M1a 期间全仓编译与契约门禁 100% 绿灯。）
- 已固化许可证白名单、静态 shape ONNX 协议与算力上限（视觉 ≤ 7 GMACs、抖动 ≤ 5 GMACs）。

### M1a：ONNX 宿主基础设施重构（零行为变化，独立验收） *(已完成)*

- 已在 `PhotoViewer/Core/AI/` 落地 `OnnxPriorityGate`、`OnnxInferenceRuntime`（进程级共享优先级闸 + 冻结加速回调 + `OnnxBackendPolicy`）与可实例化的 `OnnxSessionHost`（每会话独立 GPU 回退、独立 `IMemoryClient`、批量作用域与修剪/卸载生命周期），并将 `DinoFeatureExtractor` 收敛为薄门面；三份 AI 专属文件纳入标准版 `Compile Remove`。
- 已将四端加速 EP 注册收口至 `AppBootstrap.RegisterInferenceAccelerator(acceleration, configureSession)` 冻结装配，并新增 `OnnxSessionHostChecks` 与 `BootstrapAssemblyChecks` 冻结契约断言，双版 `CoreContractCheck` 及桌面/类型检查构建全部通过。

### M1b：视觉模型规格化、动态网格与分数标定（仅 AI 版） *(已完成)*

- 已落地 `VisionModelSpec`（含 `ScoreCalibration` 单调分段线性标定、`DinoV3VitS518` 与 `DinoV3VitS256Fp16` 预设、FP16/FP32 patch 编解码与 `dev-models/vision/spec.json` 解析）、`IVisionEmbeddingEngine`、`OnnxVisionEmbeddingEngine`（支持 `uint8` 图内归一化、`float32` 兼容与无 patch 优雅退化）及受冻结闸保护的 `VisionModelRegistry`。
- `PatchHeatmap`、`AnalysisComputer`、`AnalysisDataReader`、`AnalysisResultCache.Entry`、`AnalysisPresenter`、`DinoDiagnosticPresenter`、`DinoDebugViewModel`、`SimilarityService`、`DinoFeatureCache` 与 `FolderFeatureIndexer` 全链路接入动态网格、分数标定与 FP16 patch 存库；`PhotoDatabase` 新增 `PruneInactiveVisionModelsAsync` 按非当前 `model_id` 清理实验数据。
- 已从 `Design/tokens.json` 退役 `analysis.dino.patchGrid` 并同步 `PhotoViewer.Web/` 与生成产物；新增 `VisionModelSpecChecks` 契约自检并通过双版 `CoreContractCheck` 与全端编译验证。

### M2a：抖动/失焦解耦框架 + S1′ + 四端热力图收敛（纯 C#，不碰 ORT） *(已完成)*

- 已在 `PhotoDatabase` 增量建表 `photo_blur(fingerprint, engine_id, blob, image_w, image_h, computed_at)`，同步更新四表清库、`HasAnyBlurAsync(engineId)`、`EvaluateMissingPartsForBlurAsync`、`PruneInactiveBlurEnginesAsync` 与 `WriteSingleBlurAsync`；冻结保留旧 `CvGridExtractor` / `CvGridResult` / `CvHeatmap` / `ShakeClassifier`（`CvDebugTool` 正常编译）。
- 已实现双版共用纯 C# 模糊/抖动核心：`BlurAnalysisResult`（`BLR1` 原始载荷，无派生聚合分）、`BlurPatchSampler`（规范尺度 6000 px + 纯平天空剪枝 + 裁块即释全图租约）、`IBlurShakeAnalyzer` + 冻结闸 `BlurAnalyzerRegistry`、标准版默认 S1′ 引擎 `ClassicalBlurAnalyzer`（`s1_classical_v1`，自写基-2 2D FFT + Liu/Shi 局部模糊特征 + 方向频谱缺口估计，零原生依赖）、`BlurVerdictEvaluator`（对焦点加权 + 2θ 全局一致性慢门流水保护 + `IncludeDefocusInBadge` 单点开关）与 `BlurHeatmap`。
- 已接线 `AnalysisPresenter`（落实 `ANALYSIS-09` 全分辨率门控，代理/顶替图不抢跑计算）、`ShakeFlagService`、`AnalysisComputer`、`AnalysisDataReader`、`FolderFeatureIndexer`（裁块后立刻释放全分辨率租约）与双诊断呈现器/工具页模型。
- 已退役 `analysis.background.alpha` 令牌，移除 `MacShakeFieldView`、`iOSShakeFieldView`、`WindowsShakeFieldView` 与 Android 矢量场绘制，四端壳层与 `PhotoViewer.Web/` 全部收敛为统一四态热力图，补齐 `BlurAnalysisChecks` 并完成双版 `CoreContractCheck`（AI 5360 PASS / 标准 5115 PASS）、Web（412 PASS）及四端双版编译验收。

### M3：模型导出、训练、公开集基准与真机探针（`Training/` 仓，与 M1/M2a 并行）

- **相似模型**：导出 `DINOv3 ViT-S/16 @ 256`（FP16 存储 + 图内 Cast FP32，uint8 输入，静态 shape；附测 weight-only INT8），用 `golden_cluster_eval.py` 拟合 `ScoreCalibration`，经现有探针实测四端耗时、Mac CoreML 内存与 CPU 回退数值一致度。
- **AI 抖动模型**：基于自有 `D:\PhotoDB` 清晰原片在线性光域合成 6-DoF 手抖 PSF + 散景核 + 多解码器退化增强，训练 0.2–0.5M 参数定制轻量 CNN（`[B_fixed, 3, 256, 256] uint8 → [B_fixed, 6]`）；在 **RealBlur-J（外部）+ CUHK（内部）** 同台评测现行 v5、S1′ 与轻量 CNN。
- **真实库实测与 S2 裁定**：将通过公开集门槛的候选直接装入产品在个人风光/扫街照片库实测徽标准确度（重点检验慢门流水/建筑误报与失焦徽标误报率）；若 S1′ 表现显著落后于 AI 轻量 CNN，再立项实现标准版 S2（`<1 MiB` 纯 C# SIMD 推理器 + `CoreContractCheck` 逐值对拍）。

### M2b：AI 版抖动 ONNX 接入 *(已完成)*

- 已在 `PhotoViewer/Core/AI/` 实现仅 AI 版编译的 `BlurModelSpec`（静态 `[B_fixed, 3, 256, 256] uint8 → [B_fixed, 6] float32` 协议与 `dev-models/blur/spec.json` 解析）、`OnnxPatchBlurAnalyzer`（复用独立 `OnnxSessionHost`、`BlurOnnxSession` 内存客户端、静态固定批与尾批零填充、批间取消、独立 GPU 回退及数值防御解码）与 `OnnxBlurModelLoader`（`DEBUG || PHOTOVIEWER_ACCEPTANCE` 下随 `AppBootstrap.VerifyAssemblyComplete` 在冻结前自动探测 `dev-models/blur/`）。
- 已将 `BlurModelSpec.cs` 与 `OnnxPatchBlurAnalyzer.cs` 纳入标准版 `Compile Remove`，新增 `OnnxBlurAnalyzerChecks` 并通过双版 `CoreContractCheck`（AI 5397 PASS / 标准 5118 PASS）及四端双版编译验证。

### M4：统一模型入包、扫描器升级与全端收尾

- 将锁定的视觉与抖动两份**跨端统一字节** ONNX 合入 AI 版随包资产，同步许可证文件；若启用标准版 S2，同步非 `.onnx` 权重白名单。
- 升级四端发布包扫描器（`Tools/check-*-package.py` 及 Windows bundle 扫描器），由单模型断言改为**多模型清单 + SHA-256 校验**，并核验标准版继续保持零 ORT / 零原生推理依赖。
- 全量验收：四端加速后端与 CPU 回退数值对拍、双版 `CoreContractCheck` 0 FAIL、`PhotoViewer.Web` 差分自检、Mac CoreML 双会话内存峰值核查，以及双版包体最终对账。
- *后续独立提交*：`Training/` 完成迁移后，从主仓移除冻结的旧 `CvGridExtractor` / `CvGridResult`。

---

## 6. 主要影响面与验收门槛

| 模块 | 改动范围 |
|---|---|
| `Design/` | `backend/06-ai-analysis.md`、`02-identity-db.md`、`05-memory.md`、`spec/analysis.md`、`spec/tools.md`、`platforms.md`、`tokens.json` |
| `PhotoViewer/PhotoViewer.csproj` | 标准版 `Compile Remove` 补齐 `OnnxSessionHost`、`VisionModelSpec`、`OnnxVisionEmbeddingEngine`、`OnnxPatchBlurAnalyzer` |
| `PhotoViewer/Core/AI/` & `Database/` & `Bootstrap/` | `OnnxSessionHost`、视觉规格与标定、抖动采样/引擎/派生、`photo_blur` 纵表与清库/查询接口、EP 装配冻结 |
| `PhotoViewer/ViewModels/` | `AnalysisTile`、`AnalysisPresenter`、`DinoDiagnosticPresenter`、`CvDiagnosticPresenter`、`DiagnosticTextFormatter`、`*DebugViewModel` |
| 四端原生壳 & `PhotoViewer.Web/` | 删除 4 端矢量视图、收敛热力图瓦片、更新 4 端徽标弹出层与约 20 份原生验收用例、同步 Web 参考壳与令牌 |
| `Tools/` | `CoreContractCheck`（重写模糊与双版契约检查）、`CvDebugTool`、四端发布包扫描器（多模型清单校验） |
| `Training/` *(独立仓)* | 新相似模型导出与标定、定制轻量抖动 CNN 训练与 RealBlur/CUHK 评测、保留旧 `Cv*` 兼容直至训练侧独立迁移 |

### 验收标准

- **合规与边界**：入包模型与数据 100% 通过许可证白名单；标准版维持 0 ONNX Runtime、0 原生推理库（S1′ 为 0 MiB 增量，S2 若启用 ≤ 1.5 MiB 且通过 ONNX 逐值对拍）。
- **算力与包体**：视觉 ≤ 7 GMACs/图、抖动 ≤ 5 GMACs/图；AI 版总模型体积低于现行 82.6 MiB、四端下载包净瘦身且批量吞吐较 1.0.0 提升。
- **跨端一致性**：四端加速后端与 CPU 回退数值一致（`AI-07`），`photo_blur` 与 `photo_features`/`photo_patches` 严格按 `engine_id`/`model_id` 隔离，清库与单图回写代际门控无回归。
- **实拍效果**：公开集（RealBlur-J + CUHK）显著优于旧 v5 基线，真实风光/扫街照片库实测下建筑线条与慢门流水误报可控，失焦徽标可按实测结果单点开关。
