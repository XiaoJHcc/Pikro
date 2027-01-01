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

/// <summary>
/// 当前进程活跃模糊/抖动分析引擎的单一登记点（AI-06 / ARCH-02）：
/// 启动期由装配确定并随 <see cref="PlatformFreezeGate"/> 冻结，运行期不做热切，避免缓存与徽标失步。
/// </summary>
public static class BlurAnalyzerRegistry
{
    private static readonly object Gate = new();
    private static IBlurShakeAnalyzer _active = new ClassicalBlurAnalyzer();

    /// <summary>默认纯 C# 经典模糊分析引擎。</summary>
    public static BlurEngineDescriptor DefaultDescriptor => ClassicalBlurAnalyzer.EngineDescriptor;

    /// <summary>当前活跃模糊分析引擎。</summary>
    public static IBlurShakeAnalyzer ActiveAnalyzer => Volatile.Read(ref _active);

    /// <summary>当前活跃模糊分析引擎描述（其 <c>EngineId</c> 用作 <c>photo_blur</c> 键与空库短路口径）。</summary>
    public static BlurEngineDescriptor ActiveDescriptor => Volatile.Read(ref _active).Descriptor;

    /// <summary>
    /// 在启动装配冻结前替换活跃模糊分析引擎（受 <see cref="PlatformFreezeGate"/> 保护）。
    /// </summary>
    public static void ConfigureAnalyzer(IBlurShakeAnalyzer analyzer)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        IBlurShakeAnalyzer? previous = null;
        lock (Gate)
        {
            if (!PlatformFreezeGate.GuardReplace("BlurShakeAnalyzer", _active, analyzer))
                return;
            previous = _active;
            _active = analyzer;
        }
        if (previous is IDisposable disposable && !ReferenceEquals(previous, analyzer))
            disposable.Dispose();
    }

    /// <summary>仅契约自检用：临时替换活跃分析引擎并在释放时无损还原。</summary>
    internal static IDisposable SwapForTest(IBlurShakeAnalyzer replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        IBlurShakeAnalyzer previous;
        lock (Gate)
        {
            previous = _active;
            _active = replacement;
        }
        return new TestSwapScope(previous, replacement);
    }

    private sealed class TestSwapScope(IBlurShakeAnalyzer previous, IBlurShakeAnalyzer replacement) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (ReferenceEquals(_active, replacement))
                    _active = previous;
            }
        }
    }
}
