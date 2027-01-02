using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 1:1 清晰度 / 抖动 / 失焦分析引擎统一端口（AI-01 / AI-06 / EDITION-01）：
/// 双版共用同一输入批次（<see cref="BlurPatchBatch"/>）与同一输出载荷（<see cref="BlurAnalysisResult"/>），
/// 标准版注入零 ONNX Runtime 的纯 C# 经典/极轻引擎，AI 版可在启动装配期替换为定制轻量 ONNX 引擎。
/// </summary>
public interface IBlurShakeAnalyzer
{
    /// <summary>引擎版本与展示描述（<c>EngineId</c> 写入 <c>photo_blur.engine_id</c>）。</summary>
    BlurEngineDescriptor Descriptor { get; }

    /// <summary>所有分析入口按同一引擎规格取样。</summary>
    BlurSamplerOptions SamplerOptions => BlurSamplerOptions.Default;

    /// <summary>对采样后的紧凑局部块批次执行清晰度 / 抖动 / 失焦分析，产出版本化原始结果。</summary>
    Task<BlurAnalysisResult> AnalyzeAsync(BlurPatchBatch batch, CancellationToken ct = default);

    /// <summary>批量提取前预热会话（纯托管引擎为空操作）。</summary>
    Task PrepareBatchSessionAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>进入批量会话作用域（纯托管引擎返回空句柄）。</summary>
    IDisposable EnterBatchSessionScope() => NoopScope.Instance;

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();
        public void Dispose() { }
    }
}

/// <summary>模糊/抖动分析后端通道（AI-01 / AI-06）。</summary>
public enum BlurAnalysisBackend
{
    /// <summary>保守稳定通道：沿用 1.0.0 验证的 CvGridExtractor + photos.cv_grid + CvHeatmap + ShakeClassifier。</summary>
    LegacyCv = 0,

    /// <summary>现代多引擎通道：经 IBlurShakeAnalyzer + photo_blur(BLR1) + BlurVerdictEvaluator + BlurHeatmap 扩展。</summary>
    PhotoBlur = 1,
}

/// <summary>
/// 当前进程活跃模糊/抖动分析后端的单一登记点（AI-06 / ARCH-02）：
/// 默认运行保守稳定的 <see cref="BlurAnalysisBackend.LegacyCv"/>；启动装配冻结前可通过
/// <see cref="ConfigureAnalyzer"/>（或外挂 <c>dev-models/blur/</c>）切换至 <see cref="BlurAnalysisBackend.PhotoBlur"/>
/// 通道，或通过 <see cref="ConfigureLegacyCv"/> 显式回退。冻结后运行期不可变，避免缓存与徽标失步。
/// </summary>
public static class BlurAnalyzerRegistry
{
    private static readonly object Gate = new();
    private static BlurAnalysisBackend _backend = BlurAnalysisBackend.LegacyCv;
    private static IBlurShakeAnalyzer _active = new ClassicalBlurAnalyzer();

    /// <summary>保守稳定通道的引擎描述（对应 <c>photos.cv_grid_spec</c>）。</summary>
    public static BlurEngineDescriptor LegacyCvDescriptor { get; } = new(
        EngineId: CvGridResult.CurrentVersion,
        DisplayName: "Legacy CV v5 (Structure Tensor + Rigid Fit)",
        IsNeural: false);

    /// <summary>PhotoBlur 通道的纯托管经典基线描述（仅显式挂载或测试用，不默认启用）。</summary>
    public static BlurEngineDescriptor DefaultDescriptor => ClassicalBlurAnalyzer.EngineDescriptor;

    /// <summary>当前活跃模糊分析后端通道（默认为 <see cref="BlurAnalysisBackend.LegacyCv"/>）。</summary>
    public static BlurAnalysisBackend ActiveBackend
    {
        get { lock (Gate) return _backend; }
    }

    /// <summary>当前是否运行在 1.0.0 保守稳定通道（读写 <c>photos.cv_grid</c>）。</summary>
    public static bool UsesLegacyCv => ActiveBackend == BlurAnalysisBackend.LegacyCv;

    /// <summary>PhotoBlur 通道当前绑定的分析引擎实例。</summary>
    public static IBlurShakeAnalyzer ActiveAnalyzer => Volatile.Read(ref _active);

    /// <summary>当前活跃模糊分析后端描述（保守通道返回 <c>cv_grid_v5_contrast</c>，PhotoBlur 通道返回引擎 <c>EngineId</c>）。</summary>
    public static BlurEngineDescriptor ActiveDescriptor
    {
        get
        {
            lock (Gate)
                return _backend == BlurAnalysisBackend.LegacyCv ? LegacyCvDescriptor : _active.Descriptor;
        }
    }

    /// <summary>
    /// 在启动装配冻结前注册 PhotoBlur 通道引擎并激活 <see cref="BlurAnalysisBackend.PhotoBlur"/>（受 <see cref="PlatformFreezeGate"/> 保护）。
    /// </summary>
    public static void ConfigureAnalyzer(IBlurShakeAnalyzer analyzer)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        IBlurShakeAnalyzer? previous = null;
        lock (Gate)
        {
            if (_backend == BlurAnalysisBackend.PhotoBlur && ReferenceEquals(_active, analyzer))
                return;
            if (!PlatformFreezeGate.GuardReplace("BlurShakeAnalyzer", (_backend, _active), (BlurAnalysisBackend.PhotoBlur, analyzer)))
                return;
            previous = _active;
            _active = analyzer;
            _backend = BlurAnalysisBackend.PhotoBlur;
        }
        if (previous is IDisposable disposable && !ReferenceEquals(previous, analyzer))
            disposable.Dispose();
    }

    /// <summary>
    /// 在启动装配冻结前显式回退至保守稳定通道 <see cref="BlurAnalysisBackend.LegacyCv"/>（受 <see cref="PlatformFreezeGate"/> 保护）。
    /// </summary>
    public static void ConfigureLegacyCv()
    {
        lock (Gate)
        {
            if (_backend == BlurAnalysisBackend.LegacyCv)
                return;
            if (!PlatformFreezeGate.GuardReplace("BlurShakeAnalyzer", (_backend, _active), (BlurAnalysisBackend.LegacyCv, _active)))
                return;
            _backend = BlurAnalysisBackend.LegacyCv;
        }
    }

    /// <summary>仅契约自检用：临时切换至 PhotoBlur 通道并替换活跃引擎，释放时无损还原原通道与原引擎。</summary>
    internal static IDisposable SwapForTest(IBlurShakeAnalyzer replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        BlurAnalysisBackend previousBackend;
        IBlurShakeAnalyzer previousAnalyzer;
        lock (Gate)
        {
            previousBackend = _backend;
            previousAnalyzer = _active;
            _backend = BlurAnalysisBackend.PhotoBlur;
            _active = replacement;
        }
        return new TestSwapScope(previousBackend, previousAnalyzer, BlurAnalysisBackend.PhotoBlur, replacement);
    }

    /// <summary>仅契约自检用：临时切换至 LegacyCv 保守通道，释放时无损还原。</summary>
    internal static IDisposable SwapLegacyCvForTest()
    {
        BlurAnalysisBackend previousBackend;
        IBlurShakeAnalyzer previousAnalyzer;
        lock (Gate)
        {
            previousBackend = _backend;
            previousAnalyzer = _active;
            _backend = BlurAnalysisBackend.LegacyCv;
        }
        return new TestSwapScope(previousBackend, previousAnalyzer, BlurAnalysisBackend.LegacyCv, previousAnalyzer);
    }

    private sealed class TestSwapScope(
        BlurAnalysisBackend previousBackend,
        IBlurShakeAnalyzer previousAnalyzer,
        BlurAnalysisBackend installedBackend,
        IBlurShakeAnalyzer installedAnalyzer) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (_backend == installedBackend && ReferenceEquals(_active, installedAnalyzer))
                {
                    _backend = previousBackend;
                    _active = previousAnalyzer;
                }
            }
        }
    }
}
