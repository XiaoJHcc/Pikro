using System.ComponentModel;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace CoreContractCheck;

/// <summary>验证单层属性通知、组合与切换语义，并从实际程序集检查反射订阅入口。</summary>
internal static class PropertyObservationChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("强类型属性观察与裁剪兼容");
        PrefetchHarness.EnsureUi();
        CheckNotifications(c);
        CheckLifetime(c);
        CheckSwitch(c);
        CheckScheduling(c);
        CheckSettings(c);
        await CheckCurrentFileAsync(c, root);
#if PHOTOVIEWER_DINO
        CheckSimilarity(c);
#endif
        CheckAssembly(c);
    }

    private static void CheckNotifications(Checks c)
    {
        var source = new Source();
        var values = new List<string?>();
        var text = source.ObserveProperty(nameof(Source.Text), static s => s.Text);
        using var first = text.Subscribe(values.Add);
        source.Text = "one";
        source.Notify(nameof(Source.Number));
        c.True("初值可为 null，忽略其他属性", values.SequenceEqual([null]));
        source.Notify(nameof(Source.Text));
        source.Notify(nameof(Source.Text));
        source.Text = "two";
        source.Notify(null);
        source.Text = null;
        source.Notify("");
        c.True("同值去重，空名与 null 名均刷新", values.SequenceEqual([null, "one", "two", null]));

        var tuples = new List<(int, string?)>();
        using var pair = source.ObserveProperties(
                nameof(Source.Number), static s => s.Number,
                nameof(Source.Text), static s => s.Text)
            .Subscribe(tuples.Add);
        source.SetNumber(1);
        source.SetNumber(1);
        source.Text = "three";
        source.Notify(nameof(Source.Text));
        c.True("双属性只发一次初值，变更保留另一侧最新值",
            tuples.SequenceEqual([(0, (string?)null), (1, null), (1, "three")]));
        pair.Dispose();
        c.Equal("双属性解除两个处理器，独立订阅保留", 1, source.SubscriberCount);
        using var late = text.Take(1).Subscribe(values.Add);
        c.Equal("新订阅读取当下值", "three", values[^1]);
        c.Equal("初值即完成时解除处理器", 1, source.SubscriberCount);
    }

    private static void CheckLifetime(Checks c)
    {
        var source = new Source();
        var numbers = source.ObserveProperty(nameof(Source.Number), static s => s.Number);
        var seen = new List<int>();
        var sub = numbers.Subscribe(value =>
        {
            seen.Add(value);
            if (value == 0) source.SetNumber(1);
        });
        source.SetNumber(2);
        sub.Dispose();
        sub.Dispose();
        source.SetNumber(3);
        c.True("初值回调可重入，退订后停止通知", seen.SequenceEqual([0, 1, 2]));
        c.Equal("重复退订后无残留", 0, source.SubscriberCount);
        c.ThrowsExact<InvalidOperationException>("初值订阅异常向外传递",
            () => numbers.Subscribe(_ => throw new InvalidOperationException()));
        c.Equal("初值订阅异常解除事件", 0, source.SubscriberCount);
        Exception? error = null;
        using var failed = source.ObserveProperty(nameof(Source.Number),
                static s => s.Number == 4 ? throw new FormatException() : s.Number)
            .Subscribe(_ => { }, ex => error = ex);
        source.SetNumber(4);
        c.True("取值异常终止观察并解除事件", error is FormatException && source.SubscriberCount == 0);
    }

    private static void CheckSwitch(Checks c)
    {
        var old = new Source();
        var current = new Source();
        var host = new Source { Child = old };
        var seen = new List<int?>();
        using var sub = host.ObserveProperty(nameof(Source.Child), static s => s.Child)
            .Select(child => child == null ? Observable.Return<int?>(null)
                : child.ObserveProperty(nameof(Source.Number), static s => (int?)s.Number))
            .Switch().Subscribe(seen.Add);
        old.SetNumber(1);
        host.Child = current;
        host.Notify(nameof(Source.Child));
        c.Equal("切换后立即解除旧对象", 0, old.SubscriberCount);
        old.SetNumber(2);
        current.SetNumber(3);
        host.Child = null;
        host.Notify(nameof(Source.Child));
        c.True("只收当前对象的通知，置空后解除订阅",
            seen.SequenceEqual([0, 1, 0, 3, null]) && current.SubscriberCount == 0);
    }

    private static void CheckScheduling(Checks c)
    {
        var source = new Source();
        int caller = Environment.CurrentManagedThreadId;
        int receiver = 0, poster = 0;
        var changes = source.ObserveProperty(nameof(Source.Number), static s => s.Number);
        using var direct = changes.Subscribe(_ => receiver = Environment.CurrentManagedThreadId);
        c.Equal("初值同步到达订阅线程", caller, receiver);
        using var scheduler = new EventLoopScheduler();
        using var delivered = new ManualResetEventSlim();
        int scheduled = 0;
        using var posted = changes.Skip(1).ObserveOn(scheduler).Subscribe(_ =>
        {
            scheduled = Environment.CurrentManagedThreadId;
            delivered.Set();
        });
        var worker = new Thread(() =>
        {
            poster = Environment.CurrentManagedThreadId;
            source.SetNumber(1);
        });
        worker.Start();
        worker.Join();
        c.Equal("默认在通知线程执行", poster, receiver);
        c.True("调用方可显式指定调度线程", delivered.Wait(TimeSpan.FromSeconds(5)) && scheduled != poster);
    }

    private static void CheckSettings(Checks c)
    {
        using var main = TestPlatform.CreateMainViewModel();
        var settings = main.Settings;
        settings.LayoutMode = LayoutMode.Row;
        c.True("行布局传至主屏、控制栏与文件栏", main.IsRowLayout && main.ControlVM.IsRowLayout && main.FileVM.IsRowLayout);
        settings.LayoutMode = LayoutMode.Col;
        c.True("列布局传至主屏、控制栏与文件栏", !main.IsRowLayout && !main.ControlVM.IsRowLayout && !main.FileVM.IsRowLayout);
        var controls = new List<string?>();
        main.ControlVM.PropertyChanged += (_, args) => controls.Add(args.PropertyName);
        settings.ShowRating = !settings.ShowRating;
        settings.SafeSetRating = !settings.SafeSetRating;
        c.True("控制栏转发评分显示与写入保护", controls.Contains(nameof(ControlViewModel.ShowRating))
            && controls.Contains(nameof(ControlViewModel.SafeSetRating)));

        var folder = (IFolderSource)main.FolderVM;
        var names = new List<string>();
        using var nameChanges = folder.FolderNameChanged.Skip(1).Subscribe(names.Add);
        main.FolderVM.FolderName = "album";
        main.FolderVM.FolderName = "album";
        c.True("目录名只通知一次", names.SequenceEqual(["album"]));
        using var ratings = folder.RatingsLoadedChanged.Take(1).Subscribe(ready =>
            c.Equal("目录首个评分就绪状态", main.FolderVM.AreRatingsLoaded, ready));

        var filter = main.FileVM.FilterBar;
        int sorts = 0, filters = 0;
        filter.SortChanged += () => sorts++;
        filter.FilterChanged += () => filters++;
        filter.SortMode = SortMode.Name;
        filter.SortOrder = SortOrder.Descending;
        filter.SortMode = SortMode.Name;
        filter.SelectedRatingFilters = new HashSet<string> { "Eq3" };
        filter.SelectedRatingFilters = new HashSet<string> { "Eq3" };
        c.Equal("排序字段与方向各触发一次", 2, sorts);
        c.Equal("相同星级筛选只触发一次", 1, filters);
        settings.SimilarityPanelExpanded = true;
        c.Equal("相似面板开关遵守版别", EditionCapabilities.HasDino, filter.IsSimilarityPanelOpen);
        settings.SimilarityPanelExpanded = false;
        c.True("设置收起后面板关闭", !filter.IsSimilarityPanelOpen);

        using var source = new PrefetchSettingsSource(settings);
        int changes = 0;
        source.PerformanceSettingsChanged += () => changes++;
        settings.PerformanceMode = PerformanceMode.HighPerformance;
        settings.PerformanceMode = PerformanceMode.PowerSaver;
        source.Dispose();
        settings.PerformanceMode = PerformanceMode.Balanced;
        c.Equal("预取设置跳过初值，释放后停止通知", 2, changes);
    }

    private static async Task CheckCurrentFileAsync(Checks c, string root)
    {
        using var main = TestPlatform.CreateMainViewModel();
        var photo = new ImageFile(new LocalFileRef("Fixtures/jpeg/color-srgb.jpg"));
        var first = await photo.LoadExifDataAsync();
        main.CurrentFile = photo;
        c.True("切入已加载照片时工具页采用元数据快照", first != null
            && ReferenceEquals(main.Tools.ExifDetail?.Formats[0].Groups, first.AllMetadata));
        await photo.ForceReloadExifDataAsync();
        c.True("同一照片刷新元数据后工具页更新", photo.ExifData != null && !ReferenceEquals(first, photo.ExifData)
            && ReferenceEquals(main.Tools.ExifDetail?.Formats[0].Groups, photo.ExifData.AllMetadata));

        // 控制栏在切换时也会异步加载。用同一读取闸确保先观测到加载中，再放行真实的文件缺失。
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missing = new ImageFile(new MetadataSessionChecks.GatedFileRef(
            new LocalFileRef(Path.Combine(root, "missing-exif.jpg")), gate.Task));
        try
        {
            main.CurrentFile = missing;
            c.Equal("新照片尚未读取时保留详情", "missing-exif", main.Tools.ExifDetail?.BaseFileName);
        }
        finally
        {
            gate.TrySetResult();
        }
        await missing.LoadExifDataAsync();
        c.True("元数据始终为空时，加载完成通知仍清空详情",
            missing.IsExifLoaded && missing.ExifData == null && main.Tools.ExifDetail == null);
        await photo.ForceReloadExifDataAsync();
        c.True("切走后旧照片变化不恢复详情", main.Tools.ExifDetail == null);
        main.CurrentFile = photo;
        c.True("重新切入已加载照片后恢复详情", main.Tools.ExifDetail != null);
        main.CurrentFile = null;
        c.True("清除当前照片时清除详情", main.Tools.ExifDetail == null);
    }

#if PHOTOVIEWER_DINO
    private static void CheckSimilarity(Checks c)
    {
        using var main = TestPlatform.CreateMainViewModel();
        var panel = main.FileVM.SimilarityPanel;
        main.IsThumbnailViewVisible = true;
        main.Settings.SimilarityPanelExpanded = true;
        // 当前照片为空时重算提交空列表，HasItems 随结果通知，避免把无关调度误当成重算。
        using var refreshed = new AutoResetEvent(false);
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(panel.HasItems)) refreshed.Set();
        }
        panel.PropertyChanged += Changed;
        try
        {
            main.Settings.SimilarityThreshold = SettingsViewModel.SimilarityThresholdMin;
            c.True("相似阈值变化触发重算", refreshed.WaitOne(TimeSpan.FromSeconds(5)));
            main.Settings.SimilarityMaxResults++;
            c.True("相似数量变化触发重算", refreshed.WaitOne(TimeSpan.FromSeconds(5)));
            panel.Dispose();
            main.Settings.SimilarityPanelExpanded = false;
            main.Settings.SimilarityPanelExpanded = true;
            c.True("已释放的相似面板不响应重新展开", !refreshed.WaitOne(0));
        }
        finally
        {
            panel.PropertyChanged -= Changed;
        }
    }
#endif

    private static void CheckAssembly(Checks c)
    {
        using var file = File.OpenRead(typeof(MainViewModel).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var reactive = metadata.TypeReferences.Select(metadata.GetTypeReference)
            .Where(type => metadata.GetString(type.Namespace) == "ReactiveUI")
            .Select(type => metadata.GetString(type.Name)).ToHashSet();
        c.True("共享程序集包含 ReactiveUI 类型引用", reactive.Count > 0);
        c.True("共享程序集无反射属性观察入口",
            !reactive.Contains("WhenAnyMixin") && !reactive.Contains("ReactiveNotifyPropertyChangedMixin"));
    }

    private sealed class Source : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public int SubscriberCount => PropertyChanged?.GetInvocationList().Length ?? 0;
        public string? Text { get; set; }
        public Source? Child { get; set; }
        public int Number { get; private set; }
        public void Notify(string? name) => PropertyChanged?.Invoke(this, new(name));
        public void SetNumber(int value)
        {
            Number = value;
            Notify(nameof(Number));
        }
    }
}
