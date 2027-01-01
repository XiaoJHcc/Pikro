using PhotoViewer.Core.AI;
using PhotoViewer.Core.Platform;

namespace CoreContractCheck;

/// <summary>
/// AI 版 1:1 神经模糊/抖动 ONNX 引擎契约自检（AI-02 / AI-07 / MEM-05 / EDITION-01）：
/// 校验标准版编译边界排除、BlurModelSpec 外挂解析、静态固定批打包与尾批零填充、
/// 输出解码与数值防御、批间取消、独立 GPU 回退与内存客户端生命周期。
/// </summary>
internal static class OnnxBlurAnalyzerChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("AI 神经模糊 ONNX 引擎契约（OnnxPatchBlurAnalyzer / BlurModelSpec）");

        RunEditionBoundaryChecks(c);

#if PHOTOVIEWER_DINO
        RunSpecDirectoryChecks(c, root);
        RunPackAndDecodeChecks(c);
        await RunBatchExecutionAndLifecycleChecksAsync(c).ConfigureAwait(false);
#else
        await Task.CompletedTask;
#endif
    }

    private static void RunEditionBoundaryChecks(Checks c)
    {
        var sharedAssembly = typeof(IBlurShakeAnalyzer).Assembly;
        string[] aiOnlyTypes =
        [
            "PhotoViewer.Core.AI.BlurModelSpec",
            "PhotoViewer.Core.AI.OnnxPatchBlurAnalyzer",
            "PhotoViewer.Core.AI.OnnxBlurModelLoader",
        ];

#if PHOTOVIEWER_DINO
        foreach (string typeName in aiOnlyTypes)
            c.True($"AI 版包含 {typeName}", sharedAssembly.GetType(typeName) != null);
#else
        foreach (string typeName in aiOnlyTypes)
            c.True($"标准版排除 {typeName}", sharedAssembly.GetType(typeName) == null);
#endif
    }

#if PHOTOVIEWER_DINO
    private static void RunSpecDirectoryChecks(Checks c, string root)
    {
        string baseDir = Path.Combine(root, "blur-spec-checks");
        string emptyDir = Path.Combine(baseDir, "empty");
        Directory.CreateDirectory(emptyDir);
        c.True("空目录解析 blur spec.json 返回 null", BlurModelSpec.TryLoadFromDirectory(emptyDir) == null);
        c.True("不存在目录返回 null", BlurModelSpec.TryLoadFromDirectory(Path.Combine(baseDir, "missing")) == null);

        string validDir = Path.Combine(baseDir, "valid");
        Directory.CreateDirectory(validDir);
        string onnxPath = Path.Combine(validDir, "blur_net_test.onnx");
        File.WriteAllBytes(onnxPath, [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(validDir, "spec.json"), """
        {
          "engineId": "blur_net_v1_test",
          "displayName": "BlurNet Test",
          "modelFile": "blur_net_test.onnx",
          "batchSize": 8,
          "patchSize": 160,
          "longEdgeGrid": 12,
          "nativePixels": true,
          "inputName": "patches",
          "outputName": "preds",
          "outputIsLogits": false,
          "workspaceBytes": 33554432,
          "allowAccelerator": false,
          "intraOpThreads": 2
        }
        """);

        var spec = BlurModelSpec.TryLoadFromDirectory(validDir);
        c.True("有效 blur spec.json 解析成功", spec != null);
        if (spec != null)
        {
            c.Equal("EngineId 解析正确", "blur_net_v1_test", spec.EngineId);
            c.Equal("DisplayName 解析正确", "BlurNet Test", spec.DisplayName);
            c.Equal("BatchSize 解析正确", 8, spec.BatchSize);
            c.Equal("PatchSize 解析正确", 160, spec.PatchSize);
            using var analyzer = new OnnxPatchBlurAnalyzer(spec);
            c.Equal("神经引擎按模型规格取原像素", new BlurSamplerOptions(160, 12, int.MaxValue),
                ((IBlurShakeAnalyzer)analyzer).SamplerOptions);
            c.Equal("InputName 解析正确", "patches", spec.InputName);
            c.Equal("OutputName 解析正确", "preds", spec.OutputName);
            c.Equal("OutputIsLogits 解析正确", false, spec.OutputIsLogits);
            c.Equal("WorkspaceBytes 解析正确", 33554432L, spec.SessionWorkspaceBytes);
            c.True("BackendPolicy 解析正确",
                spec.BackendPolicy is { AllowAccelerator: false, IntraOpThreads: 2 });
            c.True("Descriptor.IsNeural 为 true", spec.ToDescriptor().IsNeural);
            using var s = spec.OpenModelStream();
            c.True("外挂模型流可打开", s != null && s.Length == 4);
        }

        File.WriteAllText(Path.Combine(validDir, "spec.json"), """
        { "engineId": "legacy", "modelFile": "blur_net_test.onnx" }
        """);
        using var legacy = new OnnxPatchBlurAnalyzer(BlurModelSpec.TryLoadFromDirectory(validDir)!);
        c.Equal("旧版神经模型保留旧采样几何", BlurSamplerOptions.Default, legacy.SamplerOptions);

        File.WriteAllText(Path.Combine(validDir, "spec.json"), """
        { "engineId": "unsupported", "modelFile": "blur_net_test.onnx", "hierarchicalPooling": true }
        """);
        AssertThrows<InvalidDataException>(c, "判决语义不兼容时拒绝挂载模型",
            () => BlurModelSpec.TryLoadFromDirectory(validDir));

        string missingModelDir = Path.Combine(baseDir, "missing-onnx");
        Directory.CreateDirectory(missingModelDir);
        File.WriteAllText(Path.Combine(missingModelDir, "spec.json"), """
        { "engineId": "x", "modelFile": "nope.onnx" }
        """);
        AssertThrows<FileNotFoundException>(c, "缺失模型文件抛 FileNotFoundException",
            () => BlurModelSpec.TryLoadFromDirectory(missingModelDir));

        string badBatchDir = Path.Combine(baseDir, "bad-batch");
        Directory.CreateDirectory(badBatchDir);
        File.WriteAllBytes(Path.Combine(badBatchDir, "m.onnx"), [0]);
        File.WriteAllText(Path.Combine(badBatchDir, "spec.json"), """
        { "engineId": "x", "modelFile": "m.onnx", "batchSize": 128 }
        """);
        AssertThrows<InvalidDataException>(c, "越界 batchSize 抛 InvalidDataException",
            () => BlurModelSpec.TryLoadFromDirectory(badBatchDir));
        AssertThrows<InvalidDataException>(c, "越界网格抛 InvalidDataException",
            () => (BlurModelSpec.DefaultNeuralV1 with { LongEdgeGrid = 33 }).Validate());
    }

    private static void AssertThrows<TException>(Checks c, string name, Action action) where TException : Exception
    {
        try
        {
            action();
            c.Fail(name, $"期望抛出 {typeof(TException).Name}，但未抛出任何异常");
        }
        catch (TException)
        {
            c.True(name, true);
        }
        catch (Exception ex)
        {
            c.Fail(name, $"期望抛出 {typeof(TException).Name}，实际抛出 {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RunPackAndDecodeChecks(Checks c)
    {
        const int patchSize = 2; // 4 pixels/channel, 12 bytes/patch
        const int fixedB = 4;
        var p0 = new byte[12];
        var p1 = new byte[12];
        // pixel 0 of p0: R=10, G=20, B=30; pixel 3 of p0: R=40, G=50, B=60
        p0[0] = 10; p0[1] = 20; p0[2] = 30;
        p0[9] = 40; p0[10] = 50; p0[11] = 60;
        // pixel 1 of p1: R=70, G=80, B=90
        p1[3] = 70; p1[4] = 80; p1[5] = 90;

        BlurPatch[] patches =
        [
            new(0, 0, 0, 0.8f, p0),
            new(1, 1, 0, 0.9f, p1),
        ];

        var nchw = new byte[fixedB * 12];
        Array.Fill(nchw, (byte)0xFF);
        OnnxPatchBlurAnalyzer.PackChunkToNchw(patches, 0, 2, fixedB, patchSize, nchw);

        c.True("NCHW 打包：patch0 RGB 通道排布正确",
            nchw[0] == 10 && nchw[4] == 20 && nchw[8] == 30
            && nchw[3] == 40 && nchw[7] == 50 && nchw[11] == 60);
        c.True("NCHW 打包：patch1 RGB 通道排布正确",
            nchw[12 + 1] == 70 && nchw[12 + 4 + 1] == 80 && nchw[12 + 8 + 1] == 90);
        c.True("NCHW 打包：尾批未满槽位（slot 2..3）严格清零",
            nchw.AsSpan(24, 24).IndexOfAnyExcept((byte)0) < 0);

        // Logits 模式解码 + 方向幅度归一化 + logExtent 夹取
        Span<float> out7 = stackalloc float[BlurAnalysisResult.ChannelsPerCell];
        OnnxPatchBlurAnalyzer.DecodeCellOutput([2.0f, 0.0f, 0.0f, 3.0f, 4.0f, 9.5f], isLogits: true, 0.75f, out7);
        float probSum = out7[0] + out7[1] + out7[2];
        c.True("Logits 解码：softmax 概率和为 1 且 sharp 最大",
            MathF.Abs(probSum - 1f) < 1e-5f && out7[0] > 0.75f && out7[0] > out7[1]);
        c.True("Logits 解码：越界 2θ 向量归约到单位圆（0.6, 0.8）",
            MathF.Abs(out7[3] - 0.6f) < 1e-5f && MathF.Abs(out7[4] - 0.8f) < 1e-5f);
        c.Equal("Logits 解码：logExtent 夹取上限 6.0", 6f, out7[5]);
        c.Equal("Logits 解码：保留 ValidWeight", 0.75f, out7[6]);

        // NaN 防御与非 logit 概率模式
        OnnxPatchBlurAnalyzer.DecodeCellOutput([float.NaN, 0f, 0f, float.PositiveInfinity, float.NaN, -3f],
            isLogits: false, 0.5f, out7);
        c.True("非 logit 全零/NaN 防御回退均匀 1/3 且无 NaN",
            out7.ToArray().All(float.IsFinite)
            && MathF.Abs(out7[0] - (1f / 3f)) < 1e-5f
            && out7[5] == 0f);
    }

    private static async Task RunBatchExecutionAndLifecycleChecksAsync(Checks c)
    {
        var spec = new BlurModelSpec
        {
            EngineId = "blur_test_fixed_b2",
            DisplayName = "BlurTest B2",
            BatchSize = 2,
            PatchSize = 32,
            OutputIsLogits = true,
            SessionWorkspaceBytes = 1024 * 1024,
        };

        int accelAttempts = 0;
        int cpuAttempts = 0;
        int batchCalls = 0;
        var seenValidCounts = new List<int>();
        var isolatedGate = new OnnxPriorityGate();

        var hostOptions = new OnnxSessionHostOptions(
            Name: "BlurOnnxSessionTest",
            OpenModelStream: () => new MemoryStream(new byte[64]),
            SessionWorkspaceBytes: spec.SessionWorkspaceBytes,
            RegisterMemoryClient: false)
        {
            RunGateOverride = isolatedGate,
            AcceleratorOverride = () => _ => { },
            SessionFactoryOverride = (_, useAccel) =>
            {
                if (useAccel)
                {
                    Interlocked.Increment(ref accelAttempts);
                    throw new InvalidOperationException("Simulated EP init failure");
                }
                Interlocked.Increment(ref cpuAttempts);
                return new DummySession();
            },
        };

        using var analyzer = new OnnxPatchBlurAnalyzer(
            spec,
            hostOptions,
            batchRunnerOverride: (inputNchw, validCount) =>
            {
                Interlocked.Increment(ref batchCalls);
                lock (seenValidCounts) seenValidCounts.Add(validCount);
                // 确认静态缓冲尺寸恒等于 B_fixed * 3 * 32 * 32
                if (inputNchw.Length != 2 * 3 * 32 * 32)
                    throw new InvalidOperationException("Unexpected static batch buffer size");
                // 输出 [B_fixed, 6]：slot 0 强 sharp，slot 1 强 motion
                return
                [
                    3f, 0f, 0f, 0f, 0f, 0.2f,
                    0f, 3f, 0f, 1f, 0f, 2.0f,
                ];
            });

        // 1) 空有效块直接短路，不建会话不推理
        var emptyBatch = new BlurPatchBatch(640, 480, 4, 3, 32, 1f, Array.Empty<BlurPatch>());
        var emptyRes = await analyzer.AnalyzeAsync(emptyBatch).ConfigureAwait(false);
        c.Equal("空有效块零推理短路", 0, Volatile.Read(ref batchCalls));
        c.Equal("空有效块返回全零 BLR1 格数", 12, emptyRes.CellCount);

        // 2) 5 个有效块，B_fixed=2 → 3 次静态批（2 + 2 + 1），且独立 GPU 失败后自动回退 CPU
        var validPatches = new List<BlurPatch>(5);
        int[] cellIndices = [0, 2, 5, 7, 11];
        for (int i = 0; i < cellIndices.Length; i++)
        {
            var rgb = new byte[32 * 32 * 3];
            rgb[0] = (byte)(i + 1);
            validPatches.Add(new BlurPatch(cellIndices[i], cellIndices[i] % 4, cellIndices[i] / 4, 0.8f, rgb));
        }
        var batch = new BlurPatchBatch(640, 480, 4, 3, 32, 1f, validPatches);
        var result = await analyzer.AnalyzeAsync(batch).ConfigureAwait(false);

        c.Equal("5 块按 B_fixed=2 拆分 3 批", 3, Volatile.Read(ref batchCalls));
        c.True("每批有效数序列为 [2, 2, 1]", seenValidCounts.SequenceEqual([2, 2, 1]));
        c.True("独立 GPU 初始化失败后自动回退 CPU 且记录失败标记",
            accelAttempts == 1 && cpuAttempts == 1 && analyzer.HasAcceleratorFailed && !analyzer.UsesGpuExecutionProvider);
        c.True("加载后会话占用字节数 > 0", analyzer.FootprintBytes > 0);
        c.True("有效槽位写入预期概率与 ValidWeight，跳过槽位保持 0",
            result.GetCellAt(0).SharpProb > 0.8f
            && result.GetCellAt(2).MotionProb > 0.8f
            && result.GetCellAt(11).SharpProb > 0.8f
            && result.GetCellAt(1).ValidWeight == 0f
            && result.GetCellAt(10).ValidWeight == 0f);

        // 3) 批间取消：在第 1 批回调内触发取消，第 2 批不得继续执行
        using var cts = new CancellationTokenSource();
        int cancelBatchCalls = 0;
        using var cancelAnalyzer = new OnnxPatchBlurAnalyzer(
            spec,
            new OnnxSessionHostOptions("BlurCancelTest", () => new MemoryStream(new byte[32]), RegisterMemoryClient: false)
            {
                RunGateOverride = new OnnxPriorityGate(),
                SessionFactoryOverride = (_, _) => new DummySession(),
            },
            batchRunnerOverride: (_, _) =>
            {
                if (Interlocked.Increment(ref cancelBatchCalls) == 1)
                    cts.Cancel();
                return new float[2 * 6];
            });

        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "批间取消立即中止后续批次",
            () => cancelAnalyzer.AnalyzeAsync(batch, cts.Token));
        c.Equal("批间取消后仅执行 1 批", 1, Volatile.Read(ref cancelBatchCalls));

        // 4) UnloadSession 释放会话并清零占用
        analyzer.UnloadSession();
        c.Equal("UnloadSession 后占用归零", 0L, analyzer.FootprintBytes);
    }

    private sealed class DummySession : IDisposable
    {
        public void Dispose() { }
    }
#endif
}
