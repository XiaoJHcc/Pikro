using System.Runtime.InteropServices;

namespace PhotoViewer.Core.RawDevelop;

[StructLayout(LayoutKind.Sequential)]
internal struct PvSparsePreview
{
    public IntPtr Data;
    public ulong Len;
    public ulong Capacity;
    public uint PreviewWidth;
    public uint PreviewHeight;
    public uint SourceWidth;
    public uint SourceHeight;
    public uint ExifOrientation;
    public uint Flags;
    public ulong BytesRead;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PvRawFrameResult
{
    public PvFrame Frame;
    public uint SourceWidth;
    public uint SourceHeight;
    public uint ExifOrientation;
    public int OutputSpec;
}

internal static partial class PvNative
{
    public const int RenderOutputLinearScRgbRgba16Float = 0;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int pv_raw_extract_sparse_preview(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint minLongEdge,
        int allowSmaller,
        ulong maxFileBytes,
        ulong maxPreviewBytes,
        IntPtr cancel,
        out PvSparsePreview outPreview);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int pv_sparse_preview_free(ref PvSparsePreview preview);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int pv_raw_decode_single_frame(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint maxLongEdge,
        int outputSpec,
        int gpuMode,
        IntPtr cancel,
        out PvRawFrameResult outResult);
}
