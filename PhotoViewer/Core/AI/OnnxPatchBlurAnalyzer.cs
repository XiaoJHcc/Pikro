using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// AI 版 1:1 局部块 ONNX 模糊/抖动分析引擎（AI-02 / AI-07 / MEM-05）：
/// <para>复用独立的 <see cref="OnnxSessionHost"/>（独立 GPU 回退与 <c>BlurOnnxSession</c> 内存客户端），
/// 共享进程级 <see cref="OnnxInferenceRuntime.RunGate"/> 与独占 CPU 调度器；按静态固定 <c>B_fixed</c>
/// 分批推理并在每批之间响应取消，尾批不足自动零填充并只取真实有效槽位。</para>
/// 仅 AI 版编译；标准版经 <c>PhotoViewer.csproj</c> 排除。
/// </summary>
public sealed class OnnxPatchBlurAnalyzer : IBlurShakeAnalyzer, IDisposable
{
    /// <summary>登记在 <see cref="Core.Memory.MemoryGovernor"/> 与 MEM-05 矩阵中的默认客户端名称。</summary>
    public const string DefaultMemoryClientName = "BlurOnnxSession";

    private static readonly ILogger Log = AppLog.For(typeof(OnnxPatchBlurAnalyzer));

    private readonly OnnxSessionHost _host;
    private readonly Func<byte[], int, float[]>? _batchRunnerOverride;
    private int _disposed;

    /// <summary>按给定模型规格构造 ONNX 模糊/抖动分析引擎。</summary>
    public OnnxPatchBlurAnalyzer(BlurModelSpec spec, string sessionName = DefaultMemoryClientName)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();

        Spec = spec;
        Descriptor = spec.ToDescriptor();
        _host = new OnnxSessionHost(new OnnxSessionHostOptions(
            Name: sessionName,
            OpenModelStream: spec.OpenModelStream,
            SessionWorkspaceBytes: spec.SessionWorkspaceBytes,
            ValidateAndInspectSession: ValidateSession,
            BackendPolicy: spec.BackendPolicy,
            RegisterMemoryClient: true));
    }

    /// <summary>
    /// 仅契约自检用：在无原生 onnxruntime 二进制的托管进程中通过真实 <see cref="OnnxSessionHost"/>
    /// 验证静态批处理、尾批零填充、批间取消、独立 GPU 回退与内存客户端生命周期。
    /// </summary>
    internal OnnxPatchBlurAnalyzer(
        BlurModelSpec spec,
        OnnxSessionHostOptions hostOptions,
        Func<byte[], int, float[]> batchRunnerOverride)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(hostOptions);
        ArgumentNullException.ThrowIfNull(batchRunnerOverride);
        spec.Validate();

        Spec = spec;
        Descriptor = spec.ToDescriptor();
        _host = new OnnxSessionHost(hostOptions);
        _batchRunnerOverride = batchRunnerOverride;
    }

    /// <summary>当前绑定的神经模糊模型规格。</summary>
    public BlurModelSpec Spec { get; }

    /// <inheritdoc />
    public BlurSamplerOptions SamplerOptions => new(
        Spec.PatchSize, Spec.LongEdgeGrid,
        Spec.NativePixels ? int.MaxValue : BlurPatchSampler.CanonicalMaxLongEdge);

    /// <inheritdoc />
    public BlurEngineDescriptor Descriptor { get; }

    /// <summary>底层会话当前是否成功启用了平台加速执行提供器。</summary>
    public bool UsesGpuExecutionProvider => _host.UsesGpuExecutionProvider;

    /// <summary>当前会话是否已标记 GPU 回退（隔离于视觉模型会话）。</summary>
    internal bool HasAcceleratorFailed => _host.HasAcceleratorFailed;

    /// <summary>当前会话估算内存占用。</summary>
    public long FootprintBytes => _host.FootprintBytes;

    /// <summary>覆盖模型字节来源（调试与故障注入用）。</summary>
    public void ConfigureModelOverride(byte[]? modelBytes) => _host.ConfigureModelOverride(modelBytes);

    /// <summary>卸载底层 ONNX 会话释放原生内存，下次推理惰性重建。</summary>
    public void UnloadSession() => _host.UnloadSession();

    /// <inheritdoc />
    public Task PrepareBatchSessionAsync(CancellationToken ct = default)
        => _host.PrepareBatchSessionAsync(ct);

    /// <inheritdoc />
    public IDisposable EnterBatchSessionScope()
        => _host.EnterBatchSessionScope();

    /// <inheritdoc />
    public async Task<BlurAnalysisResult> AnalyzeAsync(BlurPatchBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        int gridW = Math.Max(1, batch.GridWidth);
        int gridH = Math.Max(1, batch.GridHeight);
        var data = new float[gridW * gridH * BlurAnalysisResult.ChannelsPerCell];
        uint flags = Spec.HierarchicalPooling ? BlurAnalysisResult.HierarchicalPooling : 0;
        var patches = batch.ValidPatches;
        if (patches.Count == 0)
        {
            return new BlurAnalysisResult(gridW, gridH, batch.PatchSize, batch.CanonicalScale, data, flags);
        }

        if (batch.PatchSize != Spec.PatchSize)
        {
            throw new InvalidOperationException(
                $"模糊模型要求块边长 {Spec.PatchSize}，实际收到 {batch.PatchSize}。");
        }

        int batchSize = Spec.BatchSize;
        int patchSize = Spec.PatchSize;
        int pixelsPerChannel = patchSize * patchSize;
        int bytesPerPatch = pixelsPerChannel * 3;
        var inputBuffer = new byte[batchSize * bytesPerPatch];
        bool background = BatchAnalysisContext.IsActive;

        for (int start = 0; start < patches.Count; start += batchSize)
        {
            // 每批之前响应取消，防止切图/退后台时继续排队后续批次
            ct.ThrowIfCancellationRequested();

            int count = Math.Min(batchSize, patches.Count - start);
            PackChunkToNchw(patches, start, count, batchSize, patchSize, inputBuffer);

            float[] rawOutputs = await ExecuteBatchAsync(inputBuffer, count, background, ct).ConfigureAwait(false);
            int expectedFloats = batchSize * BlurModelSpec.OutputChannels;
            if (rawOutputs.Length < count * BlurModelSpec.OutputChannels)
            {
                throw new InvalidDataException(
                    $"模糊模型输出长度不足：期望至少 {expectedFloats}（或 {count * BlurModelSpec.OutputChannels}），实际 {rawOutputs.Length}。");
            }

            for (int i = 0; i < count; i++)
            {
                var patch = patches[start + i];
                if ((uint)patch.CellIndex >= (uint)(gridW * gridH)) continue;

                int srcOff = i * BlurModelSpec.OutputChannels;
                DecodeCellOutput(
                    rawOutputs.AsSpan(srcOff, BlurModelSpec.OutputChannels),
                    Spec.OutputIsLogits,
                    patch.ValidWeight,
                    data.AsSpan(patch.CellIndex * BlurAnalysisResult.ChannelsPerCell, BlurAnalysisResult.ChannelsPerCell));
            }
        }

        return new BlurAnalysisResult(gridW, gridH, batch.PatchSize, batch.CanonicalScale, data, flags);
    }

    private Task<float[]> ExecuteBatchAsync(byte[] inputBuffer, int validCount, bool background, CancellationToken ct)
    {
        if (_batchRunnerOverride != null)
        {
            return _host.RunWithBackendAsync(
                _ => _batchRunnerOverride(inputBuffer, validCount),
                background: background,
                ct: ct);
        }

        var dims = new[] { Spec.BatchSize, 3, Spec.PatchSize, Spec.PatchSize };
        return _host.RunAsync(
            buildInputs: _ =>
            {
                var tensor = new DenseTensor<byte>(inputBuffer, dims);
                return [NamedOnnxValue.CreateFromTensor(Spec.InputName, tensor)];
            },
            readOutputs: (_, outputs) => ReadOutputVector(outputs),
            background: background,
            ct: ct);
    }

    private float[] ReadOutputVector(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs)
    {
        foreach (var item in outputs)
        {
            if (!string.Equals(item.Name, Spec.OutputName, StringComparison.Ordinal)) continue;
            var tensor = item.AsTensor<float>();
            if (tensor is DenseTensor<float> dense)
                return dense.Buffer.ToArray();

            var arr = new float[(int)tensor.Length];
            int idx = 0;
            foreach (float v in tensor) arr[idx++] = v;
            return arr;
        }

        throw new InvalidDataException($"模糊 ONNX 模型未返回期望输出张量：{Spec.OutputName}");
    }

    /// <summary>
    /// 将一组 HWC RGB 局部块打包为静态 <c>[BatchSize, 3, PatchSize, PatchSize]</c> NCHW uint8 缓冲；
    /// 尾批未满的槽位严格清零，避免残留上一批像素干扰静态 batch 推理。
    /// </summary>
    internal static void PackChunkToNchw(
        IReadOnlyList<BlurPatch> patches,
        int startIndex,
        int count,
        int fixedBatchSize,
        int patchSize,
        byte[] dstNchw)
    {
        int hw = patchSize * patchSize;
        int stridePatch = hw * 3;
        int required = fixedBatchSize * stridePatch;
        if (dstNchw.Length < required)
            throw new ArgumentException($"NCHW 缓冲长度至少需要 {required}，实际 {dstNchw.Length}。", nameof(dstNchw));

        for (int b = 0; b < count; b++)
        {
            byte[] src = patches[startIndex + b].RgbBytes;
            if (src.Length < stridePatch)
                throw new InvalidDataException($"局部块像素长度不足：期望 {stridePatch}，实际 {src.Length}。");

            int baseOff = b * stridePatch;
            int rOff = baseOff;
            int gOff = baseOff + hw;
            int bOff = baseOff + hw * 2;

            for (int p = 0; p < hw; p++)
            {
                int s = p * 3;
                dstNchw[rOff + p] = src[s + 0];
                dstNchw[gOff + p] = src[s + 1];
                dstNchw[bOff + p] = src[s + 2];
            }
        }

        // 尾批不足固定 B_fixed 时清零填充槽
        if (count < fixedBatchSize)
        {
            int padStart = count * stridePatch;
            Array.Clear(dstNchw, padStart, (fixedBatchSize - count) * stridePatch);
        }
    }

    /// <summary>
    /// 将单块 6 维网络输出解码写入 7 通道 <c>BLR1</c> 格位（保留原块 <paramref name="validWeight"/>）。
    /// 对 NaN / Inf 做防御夹取，保证跨端数值稳定。
    /// </summary>
    internal static void DecodeCellOutput(
        ReadOnlySpan<float> raw6,
        bool isLogits,
        float validWeight,
        Span<float> dst7)
    {
        float c0 = SanitizeFinite(raw6[0], 0f);
        float c1 = SanitizeFinite(raw6[1], 0f);
        float c2 = SanitizeFinite(raw6[2], 0f);

        float pSharp, pMotion, pDefocus;
        if (isLogits)
        {
            float m = MathF.Max(c0, MathF.Max(c1, c2));
            float e0 = MathF.Exp(c0 - m);
            float e1 = MathF.Exp(c1 - m);
            float e2 = MathF.Exp(c2 - m);
            float inv = 1f / (e0 + e1 + e2);
            pSharp = e0 * inv;
            pMotion = e1 * inv;
            pDefocus = e2 * inv;
        }
        else
        {
            pSharp = Math.Clamp(c0, 0f, 1f);
            pMotion = Math.Clamp(c1, 0f, 1f);
            pDefocus = Math.Clamp(c2, 0f, 1f);
            float sum = pSharp + pMotion + pDefocus;
            if (sum > 1e-6f)
            {
                float inv = 1f / sum;
                pSharp *= inv;
                pMotion *= inv;
                pDefocus *= inv;
            }
            else
            {
                pSharp = 1f / 3f;
                pMotion = 1f / 3f;
                pDefocus = 1f / 3f;
            }
        }

        float cos2 = SanitizeFinite(raw6[3], 0f);
        float sin2 = SanitizeFinite(raw6[4], 0f);
        float dirMag = MathF.Sqrt(cos2 * cos2 + sin2 * sin2);
        if (dirMag > 1f)
        {
            cos2 /= dirMag;
            sin2 /= dirMag;
        }

        float logExtent = Math.Clamp(SanitizeFinite(raw6[5], 0f), 0f, 6f);

        dst7[BlurAnalysisResult.ChannelSharp] = pSharp;
        dst7[BlurAnalysisResult.ChannelMotion] = pMotion;
        dst7[BlurAnalysisResult.ChannelDefocus] = pDefocus;
        dst7[BlurAnalysisResult.ChannelCos2Theta] = cos2;
        dst7[BlurAnalysisResult.ChannelSin2Theta] = sin2;
        dst7[BlurAnalysisResult.ChannelLogExtent] = logExtent;
        dst7[BlurAnalysisResult.ChannelValidWeight] = Math.Clamp(validWeight, 0f, 1f);
    }

    private void ValidateSession(InferenceSession session)
    {
        if (!session.InputMetadata.TryGetValue(Spec.InputName, out var inMeta))
            throw new InvalidDataException($"模糊 ONNX 缺少期望输入张量：{Spec.InputName}");
        if (inMeta.ElementDataType != TensorElementType.UInt8)
            throw new InvalidDataException($"模糊 ONNX 输入 {Spec.InputName} 必须为 uint8（图内归一化），实际 {inMeta.ElementDataType}。");

        int[] inDims = inMeta.Dimensions;
        if (inDims.Length != 4
            || inDims[0] != Spec.BatchSize
            || inDims[1] != 3
            || inDims[2] != Spec.PatchSize
            || inDims[3] != Spec.PatchSize)
        {
            throw new InvalidDataException(
                $"模糊 ONNX 输入 {Spec.InputName} 必须为静态 [{Spec.BatchSize}, 3, {Spec.PatchSize}, {Spec.PatchSize}]，实际 [{string.Join(", ", inDims)}]。");
        }

        if (!session.OutputMetadata.TryGetValue(Spec.OutputName, out var outMeta))
            throw new InvalidDataException($"模糊 ONNX 缺少期望输出张量：{Spec.OutputName}");
        if (outMeta.ElementDataType != TensorElementType.Float)
            throw new InvalidDataException($"模糊 ONNX 输出 {Spec.OutputName} 必须为 float32，实际 {outMeta.ElementDataType}。");

        int[] outDims = outMeta.Dimensions;
        if (outDims.Length != 2
            || outDims[0] != Spec.BatchSize
            || outDims[1] != BlurModelSpec.OutputChannels)
        {
            throw new InvalidDataException(
                $"模糊 ONNX 输出 {Spec.OutputName} 必须为静态 [{Spec.BatchSize}, {BlurModelSpec.OutputChannels}]，实际 [{string.Join(", ", outDims)}]。");
        }

        Log.LogInformation(
            "[OnnxPatchBlurAnalyzer] 会话校验通过：{EngineId} input=[{B},3,{H},{W}] uint8 → output=[{B},6] float32",
            Spec.EngineId, Spec.BatchSize, Spec.PatchSize, Spec.PatchSize, Spec.BatchSize);
    }

    private static float SanitizeFinite(float value, float fallback)
        => float.IsFinite(value) ? value : fallback;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _host.Dispose();
    }
}

/// <summary>
/// AI 版神经模糊模型外挂加载器（仅 AI 版编译）：
/// 在启动冻结前从指定目录或 <c>dev-models/blur/</c> 读取 <c>spec.json</c> + <c>.onnx</c> 并注册到
/// <see cref="BlurAnalyzerRegistry"/>，缺失时静默保持默认引擎。
/// </summary>
public static class OnnxBlurModelLoader
{
    private static readonly ILogger Log = AppLog.For(typeof(OnnxBlurModelLoader));

    /// <summary>尝试从指定目录加载外挂神经模糊模型并注册为活跃分析引擎。</summary>
    public static bool TryConfigureFromDirectory(string directory)
    {
        var spec = BlurModelSpec.TryLoadFromDirectory(directory);
        if (spec == null) return false;
        BlurAnalyzerRegistry.ConfigureAnalyzer(new OnnxPatchBlurAnalyzer(spec));
        Log.LogInformation(
            "[OnnxBlurModelLoader] 已加载外挂模糊模型：{EngineId}（B={BatchSize}, patch={PatchSize}px, logits={Logits}）",
            spec.EngineId, spec.BatchSize, spec.PatchSize, spec.OutputIsLogits);
        return true;
    }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>
    /// 启动冻结前自动探测应用数据根 <c>dev-models/blur/</c> 外挂神经模糊模型；
    /// 缺失或加载失败只记录诊断并保持默认引擎，不阻塞启动。
    /// </summary>
    public static bool TryLoadDevModelOverride()
    {
        if (!AppDataRoot.IsInitialized) return false;
        string devDir = Path.Combine(AppDataRoot.Root, "dev-models", "blur");
        try
        {
            return TryConfigureFromDirectory(devDir);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[OnnxBlurModelLoader] 读取外挂模糊模型失败，回退默认引擎");
            return false;
        }
    }
#endif
}
