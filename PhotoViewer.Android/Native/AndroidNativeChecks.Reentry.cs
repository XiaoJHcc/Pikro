using System.Threading.Tasks;
using Android.Content;
using Android.Content.PM;
using PhotoViewer.Android.Core;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Android.Native;

internal static partial class AndroidNativeChecks
{
    private static int _reentryPass;

    /// <summary>每次由宿主重新启动 Activity。保留进程级装配，跨轮核对外部打开与上一轮写入的星级。</summary>
    private static async Task RunReentryChecksAsync()
    {
        await WaitForScreenAsync();
        var activity = _activity!;
        if (activity.PackageManager?.ResolveContentProvider(
                DebugTestDocumentsProvider.TestAuthority, PackageInfoFlags.MatchDefaultOnly) == null)
        {
            Check("reentry 验收 Provider 可用", false, "需要 Debug 构建并启用 PhotoViewerAndroidStorageChecks");
            return;
        }
        var main = _main!;
        int pass = ++_reentryPass;
        int expected = activity.Intent?.GetIntExtra("pv-pass", 1) ?? 1;
        int pid = global::Android.OS.Process.MyPid();
        Check("reentry 同进程重建并恢复写入和内存预算",
            pass == expected && DiskWriteTracker.IsAccepting && MemoryGovernor.BudgetBytes > 0
            && AppBootstrap.IsFrozen && !AppBootstrap.IsAcceptanceIsolationActive,
            $"pid={pid} pass={pass}/{expected} accepting={DiskWriteTracker.IsAccepting} "
            + $"budget={MemoryGovernor.BudgetBytes} frozen={AppBootstrap.IsFrozen} isolation={AppBootstrap.IsAcceptanceIsolationActive}");
        if (pass != expected) return;

        DebugTestDocumentsProvider.EnsureStore(activity);
        const string name = "reentry.jpg";
        if (pass == 1) WriteCheckJpeg(PathForWritable(name), 800, 600, rating: 0);
        var uri = DocumentUri(TreeUri(DebugTestDocumentsProvider.WritableRoot),
            DebugTestDocumentsProvider.WritableRoot + "/" + name);
        var target = new AndroidFileRef(activity.ContentResolver!, uri);
        using var open = new Intent(Intent.ActionView, uri);
        open.SetClass(activity, typeof(AndroidBootstrapActivity));
        open.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        activity.StartActivity(open);
        await WaitAsync(() => main.CurrentFile?.File.StorageId == target.StorageId
            && main.CurrentFile.IsExifLoaded && _session!.Image != null, "重进后外部文档上屏", 20000);

        var file = main.CurrentFile!;
        int previous = pass == 1 ? 0 : (pass - 2) % 5 + 1;
        int rating = (pass - 1) % 5 + 1;
        int before = (await XmpRatingReader.ReadEmbeddedAsync(target)).ValueOrZero;
        Check("reentry 重新打开保留上轮星级", before == previous && file.Rating == previous,
            $"pid={pid} pass={pass} disk={before} model={file.Rating} expected={previous}");
        await main.SetRatingAsync(file, rating);
        int after = (await XmpRatingReader.ReadEmbeddedAsync(target)).ValueOrZero;
        Check("reentry 新评分写回再读盘", after == rating && file.Rating == rating,
            $"pid={pid} pass={pass} disk={after} model={file.Rating} expected={rating}");
    }
}
