# Core/AI — 特征提取、相似聚类与派生分析计算（B2）

## 1. 定位与上游链接

`namespace PhotoViewer.Core.AI`

DINOv3 特征提取与相似聚类、CV 网格与抖动判定、分析派生现算与特征缓存；能力按 `PhotoViewerEdition=standard|ai` 在编译期分版。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/06-ai-analysis.md](../../../Design/backend/06-ai-analysis.md)（AI-01–07）· [Design/architecture.md §5.4/§5.5](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引) · [Design/spec/analysis.md](../../../Design/spec/analysis.md) · [Design/spec/similarity.md](../../../Design/spec/similarity.md) · [Design/spec/editions.md](../../../Design/spec/editions.md) · [Design/spec/scope.md](../../../Design/spec/scope.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Imaging`、`Core.Platform`、`Core.Storage`；B1 `Core.Color`、`Core.Database`、`Core.Decoding`、`Core.Exif`、`Core.Memory`；B2 `Core.Library`、`Core.Image`。
- **主要消费方**：B3 `ViewModels.Analysis`、`ViewModels.Main*`、`ViewModels.Tools`；B4 `PhotoViewer.Apple` 与四端原生壳；`Tools/CvDebugTool`、`Tools/CoreContractCheck`。
- **硬边界**：严禁反向引用 `ViewModels*`；`PhotoViewer.csproj` 在标准版（`PhotoViewerEdition=standard`）下移除 DINO 与 ONNX 会话源及 ONNX/MathNet 包，保留 CV、指纹分组与抖动徽标。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [OnnxPriorityGate.cs](OnnxPriorityGate.cs) | **仅 AI 版**：进程级 ONNX 推理优先级闸：交互请求跨会话优先于批量后台，取消安全出队。 |
| [OnnxInferenceRuntime.cs](OnnxInferenceRuntime.cs) | **仅 AI 版**：进程级共享推理闸、由 `AppBootstrap` 冻结写入的平台加速回调与 `OnnxBackendPolicy`。 |
| [OnnxSessionHost.cs](OnnxSessionHost.cs) | **仅 AI 版**：可实例化的 ONNX 会话宿主：每会话隔离 GPU 回退、独立 `IMemoryClient` 与批量准入/卸载生命周期。 |
| [BlurModelSpec.cs](BlurModelSpec.cs) | **仅 AI 版**：1:1 神经模糊模型静态 shape 规格与 `dev-models/blur/spec.json` 外挂解析。 |
| [OnnxPatchBlurAnalyzer.cs](OnnxPatchBlurAnalyzer.cs) | **仅 AI 版**：基于 `OnnxSessionHost` 的 1:1 固定批 ONNX 模糊分析引擎（`BlurOnnxSession`、批间取消与 `OnnxBlurModelLoader`）。 |
| [VisionModelSpec.cs](VisionModelSpec.cs) | **仅 AI 版**：视觉模型运行时规格、`ScoreCalibration` 单调分数标定、FP16/FP32 patch 编解码与 `dev-models/vision/` 外挂解析。 |
| [IVisionEmbeddingEngine.cs](IVisionEmbeddingEngine.cs) | **仅 AI 版**：`IVisionEmbeddingEngine` 端口、`OnnxVisionEmbeddingEngine`（支持 uint8/float32 与无 patch 退化）及 `VisionModelRegistry`。 |
| [DinoModelResources.cs](DinoModelResources.cs) | **仅 AI 版**：默认 256 视觉模型逻辑资源标识（及 518 回退标识）、流读取工具与默认常量。 |
| [DinoFeatureExtractor.cs](DinoFeatureExtractor.cs) | **仅 AI 版**：视觉嵌入提取门面（委托给 `VisionModelRegistry.ActiveEngine`）。 |
| [DinoFeatureCache.cs](DinoFeatureCache.cs) | **仅 AI 版**：CLS 向量缓存：指纹索引、单飞取消隔离、560 分析缩略图入口、代际门控写库与清库失效。 |
| [FolderFeatureIndexer.cs](FolderFeatureIndexer.cs) | **仅 AI 版**：全文件夹有界批量索引：按指纹组补 CLS/patch/CV，单路写库并发布 `FeatureWritten`。 |
| [FolderFeatureIndexSession.cs](FolderFeatureIndexSession.cs) | **仅 AI 版**：批量索引会话编排：目录租赁、退后台取消、批次进度合并与覆盖率统计。 |
| [PatchHeatmap.cs](PatchHeatmap.cs) | **仅 AI 版**：patch 诊断图纯计算：SVD 前 3 主成分 RGB 与参考点 cosine。 |
| [SimilarityService.cs](SimilarityService.cs) | **仅 AI 版**：DINO CLS cosine 聚类：阈值/数量取设置，锚点必算、剔除同次曝光伴侣。 |
| [FingerprintGrouping.cs](FingerprintGrouping.cs) | 只读指纹分组：批量索引与抖动徽标共用，组内按解码代价升序选分析代表。 |
| [BlurAnalysisResult.cs](BlurAnalysisResult.cs) | 1:1 模糊/抖动分析原始载荷：`BlurEngineDescriptor`、`BlurCellRaw` 与 `BLR1` 二进制编解码（只存原始逐格量与规范尺度）。 |
| [BlurPatchSampler.cs](BlurPatchSampler.cs) | 1:1 局部块采样器，按引擎指定的尺度、网格和边长裁取 uint8 RGB 块并剪枝纯平区域，采样后不持有原图引用。 |
| [IBlurShakeAnalyzer.cs](IBlurShakeAnalyzer.cs) | 双版共用模糊/抖动分析端口 `IBlurShakeAnalyzer`、双通道枚举 `BlurAnalysisBackend`（默认保守 `LegacyCv` / 扩展 `PhotoBlur`）与冻结闸登记点 `BlurAnalyzerRegistry`。 |
| [ClassicalBlurAnalyzer.cs](ClassicalBlurAnalyzer.cs) | 纯 C# 零依赖局部模糊经典基线（`s1_classical_v1`）：自写基-2 2D FFT 与频谱/梯度特征；仅作未校准实验参考，不默认挂载。 |
| [BlurVerdictEvaluator.cs](BlurVerdictEvaluator.cs) | `PhotoBlur` 通道派生模糊/抖动综合判定：对焦点加权、2θ 全局方向一致性（慢门流水保护）、`IncludeDefocusInBadge` 开关与双语文案映射。 |
| [BlurHeatmap.cs](BlurHeatmap.cs) | `PhotoBlur` 通道派生热力图：`BuildSharpnessMap`（Viridis）与 `BuildBlurMap`（四态设计令牌配色，放大交原生最近邻）。 |
| [CvGridResult.cs](CvGridResult.cs) | 保守默认通道（`LegacyCv`）CV 网格数据模型：32×32×7 标量与 `cv_grid_v5_contrast` 编解码。 |
| [CvGridExtractor.cs](CvGridExtractor.cs) | 保守默认通道（`LegacyCv`）CV 标量提取：纯托管 Sobel/结构张量、边宽与块对比度计算。 |
| [CvHeatmap.cs](CvHeatmap.cs) | 保守默认通道（`LegacyCv`）派生计算：锐度图、抖动场热力图 `BuildShakeHeatmap` 与加权刚体拟合纯函数。 |
| [ShakeClassifier.cs](ShakeClassifier.cs) | 保守默认通道（`LegacyCv`）刚体拟合分类：`ShakeVerdict` 与判定标签映射。 |
| [ShakeFlagService.cs](ShakeFlagService.cs) | 按活跃模糊通道只读 `photos.cv_grid` 或 `photo_blur` 现算判定并回填 `ImageFile.IsShake`/`ShakeLabel`，订阅 `PhotoDatabase.FeatureWritten`/`DatabaseReset`。 |
| [HeatmapBitmapBuilder.cs](HeatmapBitmapBuilder.cs) | 将 [0,1] 平面或 RGB 渲成 `DecodedImage`，放大交原生最近邻。 |
| [AnalysisDataReader.cs](AnalysisDataReader.cs) | 分析只读门面：指纹与 patch/CV 并行读取，不触发解码或推理。 |
| [AnalysisComputer.cs](AnalysisComputer.cs) | 派生层现算：PCA/中心 cosine/锐度/抖动 → `AnalysisResultCache.Entry`。 |
| [AnalysisResultCache.cs](AnalysisResultCache.cs) | 分析指纹 LRU（32 项）与即时计算缓存；随 `DatabaseReset` 与 `BitmapLoader.CacheStatusChanged` 失效。 |

## 4. 本模块硬约束与延伸文档

- **原始入库、派生现算**：PCA、锐度热力图、四态模糊热力图与模糊/抖动综合判定只进内存；特征库写入只经 `FolderFeatureIndexer` 与 `AnalysisPresenter` 发起的全分辨率原图单图回写，且 `photo_blur` 仅保存原始逐格 7 通道量与规范尺度。
- **事件解耦与缓存失效**：派生缓存各自订阅 `PhotoDatabase.DatabaseReset` 整体失效，即时项随主图缓存淘汰同步移除；`PhotoDatabase.FeatureWritten` 驱动抖动重判，单图 CV 来源由发起者抑制自身重复重路由。
- **输入与准入一致**：视觉嵌入默认走 256 静态 `uint8` 规格（`DecodeShortSide=288`，FP16 权重存储 + 图内 Cast FP32，16×16 FP16 patch 持久化，保留 518 回退规格），正式内置模型首次批量提取自动清理非活跃旧 `model_id` 特征行；索引与推理共用 `BatchAnalysisContext` 与 `MemoryGovernor`，交互请求优先于批量；编排状态只在 `FolderFeatureIndexSession`。
- **延伸文档**：[ViewModels/Analysis](../../ViewModels/Analysis/AGENTS.md) · [Tools/AGENTS.md](../../../Tools/AGENTS.md) · [Training/AGENTS.md](../../../Training/AGENTS.md)
