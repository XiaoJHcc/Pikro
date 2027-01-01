using System;
using System.Buffers.Binary;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 活跃模糊/抖动分析引擎的运行时描述（AI-01 / DATA-02）：
/// 替代编译期常量版本号，供 <c>photo_blur</c> 隔离存储、空库短路与诊断页展示共用。
/// </summary>
/// <param name="EngineId">持久化进 <c>photo_blur.engine_id</c> 的稳定版本标识。</param>
/// <param name="DisplayName">简洁引擎名（诊断页展示用）。</param>
/// <param name="IsNeural">是否为神经推理引擎（标准版恒为 false）。</param>
public sealed record BlurEngineDescriptor(string EngineId, string DisplayName, bool IsNeural = false);

/// <summary>
/// 单个空间网格格子的 7 维原始模糊分析输出（AI-01）：严格只承载原始量，不含任何派生聚合分或换算值。
/// </summary>
/// <param name="SharpProb">清晰概率 ∈ [0, 1]。</param>
/// <param name="MotionProb">运动抖动概率 ∈ [0, 1]。</param>
/// <param name="DefocusProb">散焦虚化概率 ∈ [0, 1]。</param>
/// <param name="Cos2Theta">2θ 方向余弦分量（无极性方向表示）。</param>
/// <param name="Sin2Theta">2θ 方向正弦分量（无极性方向表示）。</param>
/// <param name="LogExtent">模糊尺度对数量 <c>ln(1 + extent_px)</c>。</param>
/// <param name="ValidWeight">该格纹理/结构有效权重 ∈ [0, 1]；0 表示纯平天空/水面/死黑等跳过区域。</param>
public readonly record struct BlurCellRaw(
    float SharpProb,
    float MotionProb,
    float DefocusProb,
    float Cos2Theta,
    float Sin2Theta,
    float LogExtent,
    float ValidWeight);

/// <summary>
/// 1:1 清晰度 / 抖动 / 失焦分析的持久化原始载荷（AI-01，二进制格式 <c>BLR1</c>）。
/// <para>Header 仅保存格式版本、网格维度、块尺寸、规范像素尺度与标志位；Body 按 cell-major 保存
/// <c>GridWidth × GridHeight × 7</c> 个小端 float32 原始量。严禁写入任何派生聚合分或换算值。</para>
/// </summary>
public sealed class BlurAnalysisResult
{
    /// <summary>二进制魔数 ASCII "BLR1"（小端 0x31524C42）。</summary>
    public const uint Magic = 0x31524C42u;

    /// <summary>当前二进制格式版本号。</summary>
    public const ushort FormatVersion = 1;

    /// <summary>每格原始通道数：[sharp, motion, defocus, cos2θ, sin2θ, log_extent, valid_weight]。</summary>
    public const int ChannelsPerCell = 7;

    /// <summary>固定头字节数：Magic(4) + Version(2) + Reserved(2) + GridW(4) + GridH(4) + PatchSize(4) + CanonicalScale(4) + Flags(4) = 28。</summary>
    public const int HeaderBytes = 28;

    public const int ChannelSharp = 0;
    public const int ChannelMotion = 1;
    public const int ChannelDefocus = 2;
    public const int ChannelCos2Theta = 3;
    public const int ChannelSin2Theta = 4;
    public const int ChannelLogExtent = 5;
    public const int ChannelValidWeight = 6;

    /// <summary>空间网格列数。</summary>
    public int GridWidth { get; }

    /// <summary>空间网格行数。</summary>
    public int GridHeight { get; }

    /// <summary>单个局部块边长（像素，通常为 256）。</summary>
    public int PatchSize { get; }

    /// <summary>采样尺度相对于源像素的缩放系数，原生采样为 1。</summary>
    public float CanonicalScale { get; }

    /// <summary>逐格概率来自按图联合监督的分层分类模型（AI-06）。</summary>
    public const uint HierarchicalPooling = 1u;

    /// <summary>原始输出的解释方式，随缓存往返。</summary>
    public uint Flags { get; }

    /// <summary>按 cell-major 连续排布的 <c>GridWidth × GridHeight × 7</c> 原始 float32 数据。</summary>
    public float[] Data { get; }

    /// <summary>总格数。</summary>
    public int CellCount => GridWidth * GridHeight;

    public BlurAnalysisResult(
        int gridWidth,
        int gridHeight,
        int patchSize,
        float canonicalScale,
        float[] data,
        uint flags = 0)
    {
        if (gridWidth <= 0 || gridHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(gridWidth), "网格尺寸必须为正整数。");
        if (patchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(patchSize), "局部块边长必须为正整数。");
        if (!float.IsFinite(canonicalScale) || canonicalScale <= 0f)
            throw new ArgumentOutOfRangeException(nameof(canonicalScale), "规范像素尺度必须为正有限数。");
        ArgumentNullException.ThrowIfNull(data);
        int expected = checked(gridWidth * gridHeight * ChannelsPerCell);
        if (data.Length != expected)
            throw new ArgumentException($"BLR1 原始数据长度应为 {expected}，实际 {data.Length}。", nameof(data));

        GridWidth = gridWidth;
        GridHeight = gridHeight;
        PatchSize = patchSize;
        CanonicalScale = canonicalScale;
        Flags = flags;
        Data = data;
    }

    /// <summary>读取指定网格坐标的 7 维原始量。</summary>
    public BlurCellRaw GetCell(int gx, int gy)
    {
        int offset = (gy * GridWidth + gx) * ChannelsPerCell;
        return new BlurCellRaw(
            Data[offset + ChannelSharp],
            Data[offset + ChannelMotion],
            Data[offset + ChannelDefocus],
            Data[offset + ChannelCos2Theta],
            Data[offset + ChannelSin2Theta],
            Data[offset + ChannelLogExtent],
            Data[offset + ChannelValidWeight]);
    }

    /// <summary>读取按线性索引定位的 7 维原始量。</summary>
    public BlurCellRaw GetCellAt(int index)
    {
        int offset = index * ChannelsPerCell;
        return new BlurCellRaw(
            Data[offset + ChannelSharp],
            Data[offset + ChannelMotion],
            Data[offset + ChannelDefocus],
            Data[offset + ChannelCos2Theta],
            Data[offset + ChannelSin2Theta],
            Data[offset + ChannelLogExtent],
            Data[offset + ChannelValidWeight]);
    }

    /// <summary>序列化为小端 <c>BLR1</c> 二进制载荷。</summary>
    public byte[] Encode()
    {
        int byteLen = checked(HeaderBytes + Data.Length * sizeof(float));
        var blob = new byte[byteLen];
        var span = blob.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..12], GridWidth);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..16], GridHeight);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], PatchSize);
        BinaryPrimitives.WriteSingleLittleEndian(span[20..24], CanonicalScale);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], Flags);

        for (int i = 0; i < Data.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(HeaderBytes + i * sizeof(float), sizeof(float)), Data[i]);

        return blob;
    }

    /// <summary>从 <c>BLR1</c> 二进制载荷反序列化；魔数、版本、尺寸或字节长度非法时返回 null。</summary>
    public static BlurAnalysisResult? Decode(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < HeaderBytes) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(blob[0..4]) != Magic) return null;
        if (BinaryPrimitives.ReadUInt16LittleEndian(blob[4..6]) != FormatVersion) return null;

        int gridW = BinaryPrimitives.ReadInt32LittleEndian(blob[8..12]);
        int gridH = BinaryPrimitives.ReadInt32LittleEndian(blob[12..16]);
        int patchSize = BinaryPrimitives.ReadInt32LittleEndian(blob[16..20]);
        float canonicalScale = BinaryPrimitives.ReadSingleLittleEndian(blob[20..24]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(blob[24..28]);

        if (gridW <= 0 || gridH <= 0 || gridW > 256 || gridH > 256) return null;
        if (patchSize <= 0 || patchSize > 2048) return null;
        if (!float.IsFinite(canonicalScale) || canonicalScale <= 0f) return null;

        long elementCount = (long)gridW * gridH * ChannelsPerCell;
        long expectedBytes = HeaderBytes + elementCount * sizeof(float);
        if (blob.Length != expectedBytes) return null;

        var data = new float[elementCount];
        for (int i = 0; i < data.Length; i++)
            data[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(HeaderBytes + i * sizeof(float), sizeof(float)));

        return new BlurAnalysisResult(gridW, gridH, patchSize, canonicalScale, data, flags);
    }
}
