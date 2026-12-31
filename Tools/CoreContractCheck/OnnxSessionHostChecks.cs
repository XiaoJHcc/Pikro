using PhotoViewer.Core.Memory;
#if PHOTOVIEWER_DINO
using Microsoft.ML.OnnxRuntime;
using PhotoViewer.Core.AI;
#endif

namespace CoreContractCheck;

/// <summary>
/// ONNX 会话宿主与推理运行契约：分版类型边界、每会话独立加速回退、
/// 跨会话共享优先级闸与取消安全、独立内存客户端及修剪/卸载/释放生命周期。
/// </summary>
internal static class OnnxSessionHostChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly string[] OnnxTypes =
    [
        "PhotoViewer.Core.AI.OnnxSessionHost",
        "PhotoViewer.Core.AI.OnnxInferenceRuntime",
        "PhotoViewer.Core.AI.OnnxPriorityGate",
    ];

    public static async Task RunAsync(Checks c)
    {
        c.Section("ONNX 会话宿主分版与运行契约");
        var assembly = typeof(MemoryGovernor).Assembly;
        foreach (var name in OnnxTypes)
        {
#if PHOTOVIEWER_DINO
            c.True($"AI 版共享程序集包含 {name}", assembly.GetType(name, throwOnError: false) is not null);
#else
            c.True($"标准版共享程序集排除 {name}", assembly.GetType(name, throwOnError: false) is null);
#endif
        }

#if PHOTOVIEWER_DINO
        try
        {
            await RunAcceleratorIsolationChecksAsync(c).ConfigureAwait(false);
            await RunBackendPolicyChecksAsync(c).ConfigureAwait(false);
            await RunPriorityGateChecksAsync(c).ConfigureAwait(false);
            await RunMemoryLifecycleChecksAsync(c).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            c.Fail("ONNX 会话宿主用例执行", "未处理的异常：" + exception);
        }
#endif
    }

#if PHOTOVIEWER_DINO
    /// <summary>建会话期与推理期的加速失败都只回退当前宿主，其他宿主继续使用加速。</summary>
    private static async Task RunAcceleratorIsolationChecksAsync(Checks c)
    {
        c.Section("ONNX 每会话独立加速回退");
        var gate = new OnnxPriorityGate();

        // 建会话期失败：Host A 自动回退 CPU，Host B 仍启用加速且不标记失败。
        var buildFailureFactory = new SessionFactoryProbe(failOnAccelerated: true);
        var healthyFactory = new SessionFactoryProbe();
        using (var hostA = CreateHost("OnnxCheckBuildFailureA", gate, buildFailureFactory.Create()))
        using (var hostB = CreateHost("OnnxCheckBuildFailureB", gate, healthyFactory.Create()))
        {
            int resultA = await hostA.RunWithBackendAsync(_ => 42).WaitAsync(Timeout).ConfigureAwait(false);
            c.Equal("建会话期失败：Host A 回退 CPU 后推理成功", 42, resultA);
            c.True("建会话期失败：Host A 未启用 GPU 执行提供器", !hostA.UsesGpuExecutionProvider);
            c.True("建会话期失败：Host A 标记加速失败", hostA.HasAcceleratorFailed);
            c.True("建会话期失败：Host A 先尝试加速再回退 CPU",
                buildFailureFactory.Requests.Count == 2
                && buildFailureFactory.Requests[0]
                && !buildFailureFactory.Requests[1],
                string.Join(",", buildFailureFactory.Requests));
            c.True("建会话期失败：Host A 保留回退后的 CPU 会话",
                hostA.IsSessionLoaded && buildFailureFactory.Sessions.Count == 1
                && !buildFailureFactory.Sessions[0].IsAccelerated);

            int resultB = await hostB.RunWithBackendAsync(_ => 43).WaitAsync(Timeout).ConfigureAwait(false);
            c.Equal("建会话期失败：Host B 推理成功", 43, resultB);
            c.True("建会话期失败：Host B 仍启用 GPU 执行提供器", hostB.UsesGpuExecutionProvider);
            c.True("建会话期失败：Host B 不标记加速失败", !hostB.HasAcceleratorFailed);
            c.True("建会话期失败：Host B 直接以加速建会话",
                healthyFactory.Requests.Count == 1 && healthyFactory.Requests[0],
                string.Join(",", healthyFactory.Requests));
        }

        // 推理期失败：Host C 释放旧 GPU 会话、标记失败、重建 CPU 会话并重试成功。
        var inferenceFailureFactory = new SessionFactoryProbe();
        var unaffectedFactory = new SessionFactoryProbe();
        using (var hostC = CreateHost("OnnxCheckInferenceFailureC", gate, inferenceFailureFactory.Create()))
        using (var hostD = CreateHost("OnnxCheckInferenceFailureD", gate, unaffectedFactory.Create()))
        {
            int attempts = 0;
            int resultC = await hostC.RunWithBackendAsync(session =>
            {
                attempts++;
                if (((FakeSession)session).IsAccelerated)
                    throw new InvalidOperationException("模拟 GPU 推理失败");
                return 7;
            }).WaitAsync(Timeout).ConfigureAwait(false);

            c.Equal("推理期失败：Host C 重建 CPU 会话后重试成功", 7, resultC);
            c.Equal("推理期失败：Host C 推理回调执行两次", 2, attempts);
            c.True("推理期失败：Host C 标记加速失败", hostC.HasAcceleratorFailed);
            c.True("推理期失败：Host C 回退后未启用 GPU 执行提供器", !hostC.UsesGpuExecutionProvider);
            c.True("推理期失败：Host C 释放旧 GPU 会话并重建 CPU 会话",
                inferenceFailureFactory.Sessions.Count == 2
                && inferenceFailureFactory.Sessions[0].IsAccelerated
                && inferenceFailureFactory.Sessions[0].DisposeCount == 1
                && !inferenceFailureFactory.Sessions[1].IsAccelerated
                && hostC.IsSessionLoaded,
                $"会话数 {inferenceFailureFactory.Sessions.Count}");

            int resultD = await hostD.RunWithBackendAsync(
                session => ((FakeSession)session).IsAccelerated ? 9 : -1).WaitAsync(Timeout).ConfigureAwait(false);
            c.Equal("推理期失败：另一宿主 Host D 仍正常使用加速", 9, resultD);
            c.True("推理期失败：Host D 不标记加速失败", !hostD.HasAcceleratorFailed);
            c.True("推理期失败：Host D 仍启用 GPU 执行提供器", hostD.UsesGpuExecutionProvider);
        }
    }

    /// <summary>策略禁用加速时即使存在加速回调也直接创建 CPU 会话，不标记失败。</summary>
    private static async Task RunBackendPolicyChecksAsync(Checks c)
    {
        c.Section("ONNX 策略禁用加速");
        var gate = new OnnxPriorityGate();
        var factory = new SessionFactoryProbe(failOnAccelerated: true);
        using var host = CreateHost(
            "OnnxCheckPolicy", gate, factory.Create(),
            new OnnxBackendPolicy(AllowAccelerator: false));

        int result = await host.RunWithBackendAsync(_ => 5).WaitAsync(Timeout).ConfigureAwait(false);
        c.Equal("策略禁用加速：推理正常完成", 5, result);
        c.True("策略禁用加速：会话直接以 CPU 创建",
            factory.Requests.Count == 1 && !factory.Requests[0],
            string.Join(",", factory.Requests));
        c.True("策略禁用加速：未启用 GPU 执行提供器", !host.UsesGpuExecutionProvider);
        c.True("策略禁用加速：不标记加速失败", !host.HasAcceleratorFailed);
    }

    /// <summary>共享优先级闸跨会话保持交互优先，排队项取消即出队且闸恢复空闲。</summary>
    private static async Task RunPriorityGateChecksAsync(Checks c)
    {
        c.Section("ONNX 跨会话共享优先级闸与取消安全");
        var gate = new OnnxPriorityGate();
        var factoryA = new SessionFactoryProbe();
        var factoryB = new SessionFactoryProbe();
        using var hostA = CreateHost("OnnxCheckGateA", gate, factoryA.Create());
        using var hostB = CreateHost("OnnxCheckGateB", gate, factoryB.Create());

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();
        void Record(string item)
        {
            lock (executionOrder) executionOrder.Add(item);
        }

        var first = hostA.RunWithBackendAsync(_ =>
        {
            Record("A-background-1");
            firstStarted.TrySetResult();
            releaseFirst.Task.Wait();
            return 1;
        }, background: true);
        await firstStarted.Task.WaitAsync(Timeout).ConfigureAwait(false);

        var second = hostA.RunWithBackendAsync(_ =>
        {
            Record("A-background-2");
            return 2;
        }, background: true);
        using var cancellation = new CancellationTokenSource();
        var cancelled = hostA.RunWithBackendAsync(_ => 3, background: true, ct: cancellation.Token);
        var foreground = hostB.RunWithBackendAsync(_ =>
        {
            Record("B-foreground");
            return 4;
        }, background: false);

        cancellation.Cancel();
        releaseFirst.TrySetResult();

        c.Equal("共享闸：首个后台任务完成", 1, await first.WaitAsync(Timeout).ConfigureAwait(false));
        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "共享闸：取消的后台任务抛出 OperationCanceledException",
            () => cancelled.WaitAsync(Timeout)).ConfigureAwait(false);
        c.Equal("共享闸：Host B 交互任务完成", 4, await foreground.WaitAsync(Timeout).ConfigureAwait(false));
        c.Equal("共享闸：Host A 第二个后台任务完成", 2, await second.WaitAsync(Timeout).ConfigureAwait(false));

        string[] observed;
        lock (executionOrder) observed = executionOrder.ToArray();
        c.True("共享闸：交互任务优先于排在后面的后台任务",
            observed.Length == 3
            && observed[0] == "A-background-1"
            && observed[1] == "B-foreground"
            && observed[2] == "A-background-2",
            string.Join(" → ", observed));

        using var idle = gate.TryAcquireIdle();
        c.True("共享闸：全部任务结束后恢复空闲", idle is not null);
    }

    /// <summary>独立内存客户端：Warning 延迟卸载批量作用域内宿主、Critical 立即卸载、释放幂等。</summary>
    private static async Task RunMemoryLifecycleChecksAsync(Checks c)
    {
        c.Section("ONNX 会话独立内存客户端与修剪/释放生命周期");
        var gate = new OnnxPriorityGate();
        var factoryA = new SessionFactoryProbe();
        var factoryB = new SessionFactoryProbe();
        using var hostA = CreateHost(
            "OnnxCheckMemoryA", gate, factoryA.Create(), registerMemoryClient: true);
        using var hostB = CreateHost(
            "OnnxCheckMemoryB", gate, factoryB.Create(), registerMemoryClient: true);

        c.True("内存客户端：两宿主名称不同且为各自配置",
            hostA.Name == "OnnxCheckMemoryA" && hostB.Name == "OnnxCheckMemoryB"
            && hostA.Name != hostB.Name,
            $"{hostA.Name} / {hostB.Name}");

        await hostA.RunWithBackendAsync(_ => 1).WaitAsync(Timeout).ConfigureAwait(false);
        await hostB.RunWithBackendAsync(_ => 1).WaitAsync(Timeout).ConfigureAwait(false);
        c.True("内存客户端：Host A 创建会话后占用大于 0",
            hostA.IsSessionLoaded && hostA.FootprintBytes > 0, $"占用 {hostA.FootprintBytes}");
        c.True("内存客户端：Host B 创建会话后占用大于 0",
            hostB.IsSessionLoaded && hostB.FootprintBytes > 0, $"占用 {hostB.FootprintBytes}");

        using (hostA.EnterBatchSessionScope())
        {
            hostA.Trim(PressureLevel.Warning);
            hostB.Trim(PressureLevel.Warning);
            c.True("内存修剪：Warning 立即卸载空闲 Host B",
                !hostB.IsSessionLoaded && hostB.FootprintBytes == 0,
                $"loaded={hostB.IsSessionLoaded} footprint={hostB.FootprintBytes}");
            c.True("内存修剪：批量作用域内 Warning 暂不卸载 Host A",
                hostA.IsSessionLoaded && hostA.FootprintBytes > 0,
                $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes}");
        }

        c.True("内存修剪：退出批量作用域后 Host A 自动补卸载",
            !hostA.IsSessionLoaded && hostA.FootprintBytes == 0,
            $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes}");

        await hostA.RunWithBackendAsync(_ => 2).WaitAsync(Timeout).ConfigureAwait(false);
        c.True("内存修剪：Host A 重新加载会话",
            hostA.IsSessionLoaded && hostA.FootprintBytes > 0,
            $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes}");
        using (hostA.EnterBatchSessionScope())
        {
            hostA.Trim(PressureLevel.Critical);
            c.True("内存修剪：Critical 立即卸载批量作用域内 Host A",
                !hostA.IsSessionLoaded && hostA.FootprintBytes == 0,
                $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes}");
        }
        c.True("内存修剪：Critical 卸载后宿主保持空闲",
            !hostA.IsSessionLoaded && hostA.FootprintBytes == 0,
            $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes}");

        await hostA.RunWithBackendAsync(_ => 3).WaitAsync(Timeout).ConfigureAwait(false);
        var sessionsA = factoryA.Sessions;
        var lastSession = sessionsA[sessionsA.Count - 1];
        c.True("释放：Dispose 前会话处于加载态",
            hostA.IsSessionLoaded && lastSession.DisposeCount == 0,
            $"loaded={hostA.IsSessionLoaded} disposed={lastSession.DisposeCount}");

        hostA.Dispose();
        c.True("释放：Dispose 后会话释放且占用归零",
            !hostA.IsSessionLoaded && hostA.FootprintBytes == 0 && lastSession.DisposeCount == 1,
            $"loaded={hostA.IsSessionLoaded} footprint={hostA.FootprintBytes} disposed={lastSession.DisposeCount}");
        c.True("释放：重复 Dispose 幂等", !ThrowsAny(hostA.Dispose), "重复 Dispose 抛出异常");
        c.Equal("释放：重复 Dispose 不重复释放会话", 1, lastSession.DisposeCount);
        await c.ThrowsExactAsync<ObjectDisposedException>(
            "释放：Dispose 后再推理抛出 ObjectDisposedException",
            () => hostA.RunWithBackendAsync(_ => 4)).ConfigureAwait(false);
    }

    private static OnnxSessionHost CreateHost(
        string name,
        OnnxPriorityGate gate,
        Func<byte[], bool, IDisposable> factory,
        OnnxBackendPolicy? policy = null,
        bool registerMemoryClient = false)
        => new(new OnnxSessionHostOptions(
            name,
            OpenModelStream,
            SessionWorkspaceBytes: 1024,
            BackendPolicy: policy,
            RegisterMemoryClient: registerMemoryClient)
        {
            RunGateOverride = gate,
            AcceleratorOverride = () => ConfigureAccelerator,
            SessionFactoryOverride = factory,
        });

    private static Stream? OpenModelStream() => new MemoryStream(new byte[] { 1, 2, 3, 4 });

    private static void ConfigureAccelerator(SessionOptions options)
    {
    }

    private static bool ThrowsAny(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private sealed class FakeSession(bool accelerated) : IDisposable
    {
        private int _disposeCount;

        public bool IsAccelerated { get; } = accelerated;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    /// <summary>记录每次建会话请求的加速开关；可选让加速建会话抛出可回退异常。</summary>
    private sealed class SessionFactoryProbe
    {
        private readonly bool _failOnAccelerated;
        private readonly List<bool> _requests = [];
        private readonly List<FakeSession> _sessions = [];

        public SessionFactoryProbe(bool failOnAccelerated = false) => _failOnAccelerated = failOnAccelerated;

        public IReadOnlyList<bool> Requests
        {
            get { lock (_requests) return _requests.ToArray(); }
        }

        public IReadOnlyList<FakeSession> Sessions
        {
            get { lock (_sessions) return _sessions.ToArray(); }
        }

        public Func<byte[], bool, IDisposable> Create() => (bytes, useAccelerator) =>
        {
            lock (_requests) _requests.Add(useAccelerator);
            if (useAccelerator && _failOnAccelerated)
                throw new InvalidOperationException("模拟加速会话创建失败");
            var session = new FakeSession(useAccelerator);
            lock (_sessions) _sessions.Add(session);
            return session;
        };
    }
#endif
}
