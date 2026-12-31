using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.AI;

/// <summary>
/// <see cref="OnnxSessionHost"/> 的实例化配置（AI-07）。
/// </summary>
/// <param name="Name">会话与内存客户端名称（用于诊断日志与 <see cref="IMemoryClient.Name"/>，如 <c>DinoOnnxSession</c>）。</param>
/// <param name="OpenModelStream">打开模型字节流的委托；返回 null 表示模型资产缺失。</param>
/// <param name="SessionWorkspaceBytes">会话运行时工作区估算字节数，用于批量准入与内存客户端报告。</param>
/// <param name="ValidateAndInspectSession">会话首次创建后在发布前执行的校验与元数据读取回调。</param>
/// <param name="BackendPolicy">该模型的加速与线程策略；缺省取 <see cref="OnnxBackendPolicy.Default"/>。</param>
/// <param name="RegisterMemoryClient">是否向 <see cref="MemoryGovernor"/> 注册本会话的独立内存客户端。</param>
public sealed record OnnxSessionHostOptions(
    string Name,
    Func<Stream?> OpenModelStream,
    long SessionWorkspaceBytes = 128L * 1024 * 1024,
    Action<InferenceSession>? ValidateAndInspectSession = null,
    OnnxBackendPolicy? BackendPolicy = null,
    bool RegisterMemoryClient = true)
{
    /// <summary>仅契约自检用：覆盖推理优先级闸，避免干扰全局推理闸。</summary>
    internal OnnxPriorityGate? RunGateOverride { get; init; }

    /// <summary>仅契约自检用：覆盖平台加速提供器配置委托，用于隔离测试每会话独立回退。</summary>
    internal Func<Action<SessionOptions>?>? AcceleratorOverride { get; init; }

    /// <summary>
    /// 仅契约自检用：在无原生 onnxruntime 二进制的托管测试进程中替代原生 <see cref="InferenceSession"/> 创建，
    /// 复用 <see cref="OnnxSessionHost"/> 全部真实门控、回退与内存状态机。
    /// 参数为 (modelBytes, useAccelerator)，返回会话句柄；加速路径抛非致命异常将触发真实 CPU 回退。
    /// </summary>
    internal Func<byte[], bool, IDisposable>? SessionFactoryOverride { get; init; }
}

/// <summary>
/// 可实例化的 ONNX Runtime 推理会话宿主（AI-02 / AI-07 / MEM-05）。
/// <para>每实例隔离持有 <see cref="InferenceSession"/>、GPU 失败回退标志、内存账本与延迟卸载意图；
/// 所有实例共享进程级 <see cref="OnnxInferenceRuntime.RunGate"/> 与 <see cref="BatchAnalysisContext.CpuExclusiveScheduler"/>，
/// 确保交互请求跨会话优先于批量后台，且不发生多会话并行争抢移动端 CPU。</para>
/// </summary>
public sealed class OnnxSessionHost : IDisposable
{
    private const int UnloadPendingNone = 0;
    private const int UnloadPendingDeferred = 1;
    private const int UnloadPendingCritical = 2;

    private readonly ILogger _log;
    private readonly string _name;
    private readonly Func<Stream?> _openModelStream;
    private readonly long _sessionWorkspaceBytes;
    private readonly Action<InferenceSession>? _validateAndInspectSession;
    private readonly OnnxBackendPolicy _backendPolicy;
    private readonly OnnxPriorityGate _runGate;
    private readonly Func<Action<SessionOptions>?> _acceleratorAccessor;
    private readonly Func<byte[], bool, IDisposable>? _sessionFactoryOverride;
    private readonly IMemoryClient? _memoryClient;

    private readonly object _sessionLock = new();
    private IDisposable? _session;
    private bool _gpuFailed;
    private byte[]? _modelBytesOverride;
    private long _sessionFootprintBytes;
    private int _backgroundRuns;
    private int _unloadPending;
    private int _disposed;

    /// <summary>创建独立的 ONNX 会话宿主实例。</summary>
    public OnnxSessionHost(OnnxSessionHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name);
        ArgumentNullException.ThrowIfNull(options.OpenModelStream);

        _log = AppLog.For(typeof(OnnxSessionHost));
        _name = options.Name;
        _openModelStream = options.OpenModelStream;
        _sessionWorkspaceBytes = Math.Max(0, options.SessionWorkspaceBytes);
        _validateAndInspectSession = options.ValidateAndInspectSession;
        _backendPolicy = options.BackendPolicy ?? OnnxBackendPolicy.Default;
        _runGate = options.RunGateOverride ?? OnnxInferenceRuntime.RunGate;
        _acceleratorAccessor = options.AcceleratorOverride ?? (() => OnnxInferenceRuntime.ConfiguratorOrNull);
        _sessionFactoryOverride = options.SessionFactoryOverride;

        if (options.RegisterMemoryClient)
        {
            _memoryClient = new SessionMemoryClient(this);
            MemoryGovernor.Register(_memoryClient);
        }
    }

    /// <summary>会话名称（同时作为诊断与 <see cref="IMemoryClient.Name"/>）。</summary>
    public string Name => _name;

    /// <summary>当前会话是否成功启用了平台加速执行提供器；未创建、已卸载或已回退 CPU 时为 false。</summary>
    public bool UsesGpuExecutionProvider { get; private set; }

    /// <summary>本会话是否已因加速提供器初始化或推理异常而标记回退 CPU（隔离于其它宿主实例）。</summary>
    internal bool HasAcceleratorFailed
    {
        get { lock (_sessionLock) return _gpuFailed; }
    }

    /// <summary>当前会话估算内存占用（模型字节 + 会话工作区）；未创建或已卸载时为 0。</summary>
    public long FootprintBytes
    {
        get { lock (_sessionLock) return _session != null ? _sessionFootprintBytes : 0; }
    }

    /// <summary>会话当前是否已加载到内存。</summary>
    internal bool IsSessionLoaded
    {
        get { lock (_sessionLock) return _session != null; }
    }

    /// <summary>
    /// 覆盖 ONNX 模型字节来源（训练工具、验收故障注入或 Debug 外挂加载用）。
    /// 传 null 恢复由打包资源流打开。
    /// </summary>
    public void ConfigureModelOverride(byte[]? modelBytes)
    {
        lock (_sessionLock)
        {
            _modelBytesOverride = modelBytes;
        }
    }

    /// <summary>
    /// 在进程级共享优先级推理闸内执行一次完整推理：延迟建会话、构造输入、执行并拷出结果。
    /// GPU 推理异常时仅对本实例标记回退 CPU 并重试一次，不影响其它会话宿主（AI-07）。
    /// </summary>
    public async Task<TResult> RunAsync<TResult>(
        Func<InferenceSession, List<NamedOnnxValue>> buildInputs,
        Func<InferenceSession, IDisposableReadOnlyCollection<DisposableNamedOnnxValue>, TResult> readOutputs,
        bool background = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(buildInputs);
        ArgumentNullException.ThrowIfNull(readOutputs);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        return await RunWithBackendAsync(
            sessionHandle =>
            {
                var session = (InferenceSession)sessionHandle;
                var inputs = buildInputs(session);
                using var outputs = RunSession(session, inputs);
                return readOutputs(session, outputs);
            },
            background,
            ct);
    }

    /// <summary>仅契约自检用：在真实闸、准入与回退状态机内执行自定义会话回调。</summary>
    internal Task<TResult> RunWithBackendAsync<TResult>(
        Func<IDisposable, TResult> execute,
        bool background = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(execute);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return RunWithBackendCoreAsync(execute, background, ct);
    }

    private async Task<TResult> RunWithBackendCoreAsync<TResult>(
        Func<IDisposable, TResult> execute,
        bool background,
        CancellationToken ct)
    {
        if (background) Interlocked.Increment(ref _backgroundRuns);
        try
        {
            using var lease = await _runGate.AcquireAsync(background, ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => RunGated(execute), ct).ConfigureAwait(false);
            }
            finally
            {
                // 持闸处理待卸载，然后才释放：排队项接力时也不会让 Critical 一直等不到空闲。
                int pending = Volatile.Read(ref _unloadPending);
                if (pending == UnloadPendingCritical
                    || (pending == UnloadPendingDeferred && Volatile.Read(ref _backgroundRuns) == 0))
                {
                    if (Interlocked.Exchange(ref _unloadPending, UnloadPendingNone) != UnloadPendingNone)
                        UnloadSessionCore();
                }
            }
        }
        finally
        {
            if (background) ExitBackgroundRun();
            else TryUnloadWhenIdle();
        }
    }

    /// <summary>
    /// 批量首次需要本模型时预热会话：不持有图片与工作集 root，闸内建会话后立即释放。
    /// 准入被拒先放开闸再等一次 root 释放；没有 root 可等就回收缓存后重试一次；Critical 直接失败。
    /// </summary>
    public async Task PrepareBatchSessionAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Interlocked.Increment(ref _backgroundRuns);
        try
        {
            bool waitedForRoot = false;
            bool reclaimed = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var lease = await _runGate.AcquireAsync(background: true, ct).ConfigureAwait(false);
                    if (!IsSessionLoaded)
                        await Task.Run(() => GetSession(), ct).ConfigureAwait(false);
                    if (Interlocked.CompareExchange(ref _unloadPending, UnloadPendingNone, UnloadPendingCritical)
                        == UnloadPendingCritical)
                        UnloadSessionCore();
                    return;
                }
                catch (MemoryAdmissionException ex)
                {
                    // 闸已随 using 释放：等内存与回收缓存都不在推理临界区内进行。
                    if (MemoryGovernor.CurrentLevel == PressureLevel.Critical) throw;

                    if (!waitedForRoot && BatchAnalysisContext.WaitForAnalysisRootRelease() is { } waiter)
                    {
                        waitedForRoot = true;
                        using (waiter) await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (reclaimed) throw;
                    reclaimed = true;
                    BitmapLoader.ReclaimForAnalysis(ex.Bytes);
                }
            }
        }
        finally
        {
            ExitBackgroundRun();
        }
    }

    /// <summary>
    /// 供批量索引器在整段推理阶段持有的后台作用域：避免单组间隙 <see cref="_backgroundRuns"/>
    /// 短暂归零触发非 Critical 的 Warning 误卸载并在下一组立刻重建，批次结束退出作用域时仍立即补卸载。
    /// </summary>
    public IDisposable EnterBatchSessionScope()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Interlocked.Increment(ref _backgroundRuns);
        return new BatchSessionScope(this);
    }

    /// <summary>卸载本会话（非 UI 线程调用）：先取推理闸确保无在途推理再释放，下次推理惰性重建。</summary>
    public void UnloadSession()
    {
        using var lease = _runGate.Acquire(CancellationToken.None);
        Interlocked.Exchange(ref _unloadPending, UnloadPendingNone);
        UnloadSessionCore();
    }

    /// <summary>响应内存压力（MEM-05）：非阻塞登记卸载意图，空闲时立即释放。</summary>
    internal void Trim(PressureLevel level)
    {
        if (level >= PressureLevel.Warning) RequestUnload(level);
    }

    /// <summary>释放会话并注销内存客户端。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_memoryClient != null) MemoryGovernor.Unregister(_memoryClient);
        UnloadSession();
    }

    private TResult RunGated<TResult>(Func<IDisposable, TResult> execute)
    {
        var session = GetSession();
        try
        {
            return execute(session);
        }
        catch (Exception ex) when (UsesGpuExecutionProvider && CanFallbackToCpu(ex))
        {
            _log.LogWarning(ex, "[{SessionName}] GPU 推理失败，回退 CPU 重试", _name);
            lock (_sessionLock) _gpuFailed = true;
            UnloadSessionCore();
            session = GetSession();
            return execute(session);
        }
    }

    /// <summary>
    /// 执行一次 native 推理：批量作用域内的 CPU 后端排到独占调度器，与并行计算段互斥；
    /// 加速后端与交互请求同步直跑。
    /// </summary>
    private IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunSession(
        InferenceSession session,
        List<NamedOnnxValue> inputs)
    {
        if (!BatchAnalysisContext.IsActive || UsesGpuExecutionProvider) return session.Run(inputs);

        return Task.Factory
            .StartNew(
                () => session.Run(inputs),
                BatchAnalysisContext.CancellationToken(),
                TaskCreationOptions.DenyChildAttach,
                BatchAnalysisContext.CpuExclusiveScheduler)
            .GetAwaiter().GetResult();
    }

    private IDisposable GetSession()
    {
        lock (_sessionLock)
        {
            if (_session != null) return _session;
            var (session, usesGpu, modelLength) = CreateSessionLocked();
            try
            {
                // 模型契约与加速后端无关，校验成功后才发布会话及其占用。
                if (session is InferenceSession nativeSession)
                    _validateAndInspectSession?.Invoke(nativeSession);
            }
            catch
            {
                session.Dispose();
                throw;
            }

            UsesGpuExecutionProvider = usesGpu;
            _sessionFootprintBytes = modelLength + _sessionWorkspaceBytes;
            _session = session;
            return session;
        }
    }

    private (IDisposable Session, bool UsesGpu, int ModelLength) CreateSessionLocked()
    {
        if (_modelBytesOverride is { } model)
            return CreateFromBytes(model);

        using var stream = _openModelStream();
        if (stream == null)
        {
            _log.LogError("[{SessionName}] ONNX 模型资产未找到", _name);
            throw new FileNotFoundException(Strings.Reason.AiModelMissing);
        }

        // 流式资源只能读完后计量。可寻址的包内模型在大数组分配前准入，读取沿用同一长度。
        if (DinoModelResources.RemainingLength(stream) is not int length)
            return CreateFromBytes(DinoModelResources.ReadModelBytes(stream, null));

        using var permit = AdmitSession(length);
        return BuildSessionLocked(DinoModelResources.ReadModelBytes(stream, length));

        (IDisposable, bool, int) CreateFromBytes(byte[] bytes)
        {
            using var permit = AdmitSession(bytes.Length);
            return BuildSessionLocked(bytes);
        }
    }

    private (IDisposable Session, bool UsesGpu, int ModelLength) BuildSessionLocked(byte[] bytes)
    {
        if (_sessionFactoryOverride is { } factory)
        {
            if (_backendPolicy.AllowAccelerator && !_gpuFailed && _acceleratorAccessor() != null)
            {
                try
                {
                    return (factory(bytes, true), true, bytes.Length);
                }
                catch (Exception ex) when (CanFallbackToCpu(ex))
                {
                    _log.LogWarning(ex, "[{SessionName}] GPU EP 注册或会话创建失败，回退 CPU", _name);
                    _gpuFailed = true;
                }
            }

            return (factory(bytes, false), false, bytes.Length);
        }

        if (_backendPolicy.AllowAccelerator && !_gpuFailed && _acceleratorAccessor() is { } configure)
        {
            using var options = CreateSessionOptions();
            try
            {
                configure(options);
                return (new InferenceSession(bytes, options), true, bytes.Length);
            }
            catch (Exception ex) when (CanFallbackToCpu(ex))
            {
                _log.LogWarning(ex, "[{SessionName}] GPU EP 注册或会话创建失败，回退 CPU", _name);
                _gpuFailed = true;
            }
        }

        // 加速器可能已改写会话选项。CPU 重试独立配置，复用同一份模型和准入许可。
        using var cpuOptions = CreateSessionOptions();
        return (new InferenceSession(bytes, cpuOptions), false, bytes.Length);
    }

    private SessionOptions CreateSessionOptions()
    {
        int intraOpThreads = _backendPolicy.IntraOpThreads is > 0
            ? _backendPolicy.IntraOpThreads.Value
            : Math.Max(1, Environment.ProcessorCount);

        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = intraOpThreads,
        };
        try
        {
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            _backendPolicy.CustomizeOptions?.Invoke(options);
            return options;
        }
        catch
        {
            options.Dispose();
            throw;
        }
    }

    private MemoryGovernor.AdmissionPermit? AdmitSession(long modelBytes)
    {
        if (!BatchAnalysisContext.IsActive) return null;
        long request = modelBytes + _sessionWorkspaceBytes;
        if (MemoryGovernor.TryAcquire(request, DecodePriority.P3_Background, out var permit) && permit != null)
            return permit;
        throw new MemoryAdmissionException(Strings.Reason.AiSessionOutOfMemory, request);
    }

    private static bool CanFallbackToCpu(Exception ex)
        => ex is not OperationCanceledException
            && ex is not MemoryAdmissionException
            && ex is not OutOfMemoryException
            && ex is not TaskSchedulerException;

    private void UnloadSessionCore()
    {
        lock (_sessionLock)
        {
            _session?.Dispose();
            _session = null;
            _sessionFootprintBytes = 0;
            UsesGpuExecutionProvider = false;
        }
    }

    private void RequestUnload(PressureLevel level)
    {
        bool critical = level >= PressureLevel.Critical;
        if (critical)
            Interlocked.Exchange(ref _unloadPending, UnloadPendingCritical);
        else
            Interlocked.CompareExchange(ref _unloadPending, UnloadPendingDeferred, UnloadPendingNone);

        // 有批量后台推理在途或排队时只保留卸载意图（Critical 例外），待批量彻底结束后再补卸载。
        if (!critical && Volatile.Read(ref _backgroundRuns) > 0) return;
        TryUnloadWhenIdle();
    }

    private void TryUnloadWhenIdle()
    {
        if (Volatile.Read(ref _unloadPending) == UnloadPendingNone) return;
        if (_runGate.TryAcquireIdle() is not { } lease) return;
        using (lease)
        {
            int pending = Volatile.Read(ref _unloadPending);
            if (pending == UnloadPendingNone) return;
            if (pending == UnloadPendingDeferred && Volatile.Read(ref _backgroundRuns) > 0) return;
            Interlocked.Exchange(ref _unloadPending, UnloadPendingNone);
            UnloadSessionCore();
        }
    }

    private void ExitBackgroundRun()
    {
        if (Interlocked.Decrement(ref _backgroundRuns) != 0) return;
        TryUnloadWhenIdle();
    }

    private sealed class BatchSessionScope(OnnxSessionHost host) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) host.ExitBackgroundRun();
        }
    }

    private sealed class SessionMemoryClient(OnnxSessionHost host) : IMemoryClient
    {
        public string Name => host._name;
        public long FootprintBytes => host.FootprintBytes;
        public void Trim(PressureLevel level) => host.Trim(level);
    }
}
