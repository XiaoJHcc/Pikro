using System;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 单个 ONNX 会话的后端运行策略（AI-07）：允许按模型覆盖加速开关、会话选项与线程数。
/// </summary>
/// <param name="AllowAccelerator">是否允许使用平台启动装配注入的加速执行提供器；false 时始终走 CPU。</param>
/// <param name="CustomizeOptions">创建 <see cref="SessionOptions"/> 后的可选模型级补充配置（如 DML 维度覆盖）。</param>
/// <param name="IntraOpThreads">可选的 intra-op 线程数上限；为 null 时使用 <see cref="Environment.ProcessorCount"/>。</param>
public sealed record OnnxBackendPolicy(
    bool AllowAccelerator = true,
    Action<SessionOptions>? CustomizeOptions = null,
    int? IntraOpThreads = null)
{
    /// <summary>默认策略：允许平台加速、全核 intra-op、无额外选项覆盖。</summary>
    public static OnnxBackendPolicy Default { get; } = new();
}

/// <summary>
/// 进程级 ONNX 运行时共享设施（AI-02 / AI-07）：
/// 承载所有 <see cref="OnnxSessionHost"/> 实例共用的优先级推理闸与由启动装配冻结的平台加速配置。
/// </summary>
public static class OnnxInferenceRuntime
{
    private static Action<SessionOptions>? _acceleratorConfigurator;

    /// <summary>进程级共享推理优先级闸：视觉模型与模糊模型跨会话串行竞争，交互请求始终优先于批量后台。</summary>
    internal static OnnxPriorityGate RunGate { get; } = new();

    /// <summary>由启动装配冻结写入的平台加速执行提供器配置委托；未注册表示纯 CPU。</summary>
    internal static Action<SessionOptions>? ConfiguratorOrNull => Volatile.Read(ref _acceleratorConfigurator);

    /// <summary>仅由 <c>AppBootstrap.RegisterInferenceAccelerator</c> 在通过冻结闸后写入。</summary>
    internal static void SetAcceleratorFromBootstrap(Action<SessionOptions>? configure)
        => Volatile.Write(ref _acceleratorConfigurator, configure);
}
