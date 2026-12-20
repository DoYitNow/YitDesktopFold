using System.IO;
using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Media;
using YitDesktopFold.Native.Models;
using YitDesktopFold.Native.Services;
using static YitDesktopFold.Native.Services.DisplayPlacementService;

namespace YitDesktopFold.Native.Tests;

internal static partial class Program
{
    private sealed class LayoutTestApp : App
    {
        // Bypass real startup, including single-instance signaling, tray,
        // Shell visibility, catalog watchers and state persistence.
        protected override void OnStartup(StartupEventArgs e) { }
    }

    // Opt-in read-only check with unshown native organizer windows.
    private static int CheckLayout(string path)
    {
        var state = System.Text.Json.JsonSerializer.Deserialize<OrganizerAppState>(File.ReadAllText(path))!;
        var monitors = EnumerateMonitors();
        var snapshot = new DisplayLayout(monitors);
        var preferred = state.Folders.Count(f => monitors.Any(m => m.LegacyId == f.PreferredMonitorId));
        snapshot.RememberKnown(state.Folders);
        var plan = snapshot.Plan(state.Folders);
        var matched = state.Folders.Count(f => snapshot.Resolve(f) is { } target &&
            monitors.Any(m => m.Id == target.Profile.MonitorId || m.LegacyId == target.Profile.MonitorId));
        Console.WriteLine($"Displays: {monitors.Count}, blocks: {state.Folders.Count}, legacy preferred: {preferred}, matching profiles: {matched}");
        var app = new LayoutTestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["UiFont"] = new FontFamily("Segoe UI");
        var icons = new ShellIconService();
        var windows = state.Folders.Select(f => new MainWindow(new OrganizerFolderState
        {
            Id = f.Id, Width = f.Width, Height = f.Height, IconLayoutMode = f.IconLayoutMode
        }, icons)).ToArray();
        try
        {
            foreach (var window in windows)
                new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            for (var iteration = 0; iteration < 100; iteration++)
            {
                foreach (var window in windows)
                {
                    var bounds = plan[window.FolderState.Id];
                    var offset = bounds with { Left = bounds.Left + 1, Right = bounds.Right + 1 };
                    Assert(Apply(window, offset), "Could not simulate a system move.");
                    window.RestorePlacement(bounds);
                    Assert(Bounds(window) == bounds, "Native bounds mismatch.");
                }
            }
            Console.WriteLine($"PASS: {100 * plan.Count} hidden organizer HWND placement round-trips");
        }
        finally
        {
            foreach (var window in windows) window.CloseForRemoval();
            app.Shutdown();
        }
        return plan.Count == state.Folders.Count ? 0 : 1;
    }

    private static void TestLayoutProfiles()
    {
        var a = new MonitorDescriptor(1, "EDID:AAA:11", @"MONITOR\AAA\001", new(0, 0, 3840, 2100), 1, true, "port-1");
        var b = new MonitorDescriptor(2, "EDID:BBB:22", @"MONITOR\BBB\002", new(-1920, -240, 0, 800), 1.5, false, "port-2");
        var solo = new DisplayLayout([a]);
        var both = new DisplayLayout([a, b]);
        var block = new OrganizerFolderState();
        var neighbor = new OrganizerFolderState();
        var folders = new[] { block, neighbor };
        var narrow = new PhysicalRect(3724, 50, 3818, 170);
        var onB = new PhysicalRect(-1420, 80, -1120, 260);
        var shifted = new PhysicalRect(610, 610, 910, 810);
        Assert(solo.Commit(block, a.Handle, narrow, folders), "Cannot record single display.");
        solo.Commit(neighbor, a.Handle, shifted, folders);
        both.Commit(block, b.Handle, onB, folders);
        var active = new DisplayLayout([b with { Primary = true }, a with { Primary = false }]);
        Assert(active.Key == both.Key && active.Plan(folders)[block.Id] == onB, "Primary swap lost monitor identity.");
        var moved = new DisplayLayout([a, b with { WorkArea = new(3840, 0, 5760, 1040), LegacyId = "new", InterfacePath = "dock" }]);
        Assert(moved.Plan(folders)[block.Id] == new PhysicalRect(4340, 320, 4640, 500), "Dock/coordinate change lost relative placement.");
        var store = new StateStore();
        store.Save(new OrganizerAppState { Folders = [.. folders] });
        for (var i = 0; i < 100; i++)
        {
            var state = store.Load();
            var scale = new[] { 1d, 1.25, 1.5, 2 }[i % 4];
            var high = new DisplayLayout([a with { Scale = scale }]);
            var scaled = high.Plan(state.Folders)[block.Id];
            Assert(scaled.Height >= 120 * scale && scaled.Width >= 94 * scale, "DPI minimum lost.");
            Assert(solo.Plan(state.Folders)[block.Id] == narrow, "4K or DPI round-trip drifted.");
            Assert(both.Plan(state.Folders)[block.Id] == onB, "Dual layout drifted.");
            Assert(state.Folders[0].PreferredMonitorId == b.Id, "Projection rewrote the preferred monitor.");
            store.Save(state);
        }
        solo.Commit(block, a.Handle, new(22, 22, 252, 252), folders);
        Assert(both.Plan(folders)[block.Id] == onB && both.Plan(folders)[neighbor.Id] == shifted,
            "Editing a single display corrupted the dual profile.");

        var old = CaptureBounds(a.WorkArea, narrow);
        old.MonitorId = a.LegacyId;
        var other = CaptureBounds(b.WorkArea, onB, b.Scale);
        other.MonitorId = b.LegacyId;
        var legacy = new OrganizerFolderState { PreferredMonitorId = b.LegacyId, DisplayPlacements = [other, old] };
        Assert(solo.Plan([legacy])[legacy.Id] == narrow, "Connected fallback profile was ignored.");
        both.RememberKnown([legacy]);
        solo.Commit(legacy, a.Handle, shifted, [legacy]);
        Assert(both.Plan([legacy])[legacy.Id] == onB, "Legacy dual monitor preference was lost.");
        var projected = new DisplayLayout([a with { Id = "unknown", LegacyId = "missing", InterfacePath = "n/a" }]);
        var duplicate = new OrganizerFolderState { DisplayPlacements = [old] };
        var twin = new OrganizerFolderState { DisplayPlacements = [old] };
        var plan = projected.Plan([duplicate, twin]);
        Assert(plan[duplicate.Id] != plan[twin.Id], "Projected blocks fully obscured each other.");
        var portA = a with { Id = @"\\?\DISPLAY#AAA#port1#guid" };
        var oldLayout = new DisplayLayout([portA, b]);
        var docked = new DisplayLayout([portA with { Id = @"\\?\DISPLAY#AAA#port2#guid", LegacyId = @"MONITOR\AAA\002" }, b]);
        var dockBlock = new OrganizerFolderState();
        oldLayout.Commit(dockBlock, a.Handle, narrow, [dockBlock]);
        new DisplayLayout([b]).Commit(dockBlock, b.Handle, onB, [dockBlock]);
        Assert(docked.Plan([dockBlock])[dockBlock.Id] == narrow, "Port change lost a known combination.");
        Assert(!new DisplayLayout([]).Commit(block, a.Handle, shifted, folders), "Accepted an empty topology.");
        var clones = new DisplayLayout([a, b with { Id = a.Id }]);
        Assert(clones.Key == "port-1|port-2", "Duplicate serials weren't disambiguated.");
    }

    private static void TestStateShapeAndCollision(string desktop)
    {
        var store = new StateStore();
        var good = new OrganizerAppState { Folders = [new() { Name = "backup" }] };
        foreach (var invalid in new[] { "null", "[]", "{}", """{"Folders":[null]}""",
            """{"Folders":[{"DisplayPlacements":[null]}]}""", """{"Folders":[{"Shortcuts":[null]}]}""",
            """{"Folders":[{"Layouts":{"x":null}}]}""" })
        {
            store.Save(good);
            store.Save(good);
            File.WriteAllText(AppPaths.StateFile, invalid);
            Assert(store.Load().Folders.Single().Name == "backup", $"Backup ignored for {invalid}");
        }

        var managed = Path.Combine(AppPaths.LegacyManagedShortcutsDirectory, "collision.url");
        var original = Path.Combine(desktop, "collision.url");
        File.WriteAllText(managed, "original data");
        File.WriteAllText(original, "unrelated replacement");
        var item = new ShortcutItem { IsManaged = true, LaunchPath = managed, OriginalPath = original };
        var state = new OrganizerAppState { SchemaVersion = 2, Folders = [new() { Shortcuts = [item] }] };
        var transaction = LegacyDesktopMigration.Begin(state);
        store.Save(state);
        transaction.Commit();
        Assert(File.ReadAllText(original) == "unrelated replacement" && File.ReadAllText(item.LaunchPath) == "original data",
            "Migration destroyed one of two conflicting files.");
    }

    private static void TestVisibilityTransactions(string desktop, string root)
    {
        var store = new StateStore();
        using var catalog = new DesktopCatalogService(false);
        var visibility = new DesktopNativeVisibilityService();
        var file = Path.Combine(desktop, "ownership.txt");
        File.WriteAllText(file, "data");
        var item = catalog.CreateReference(file);
        var folder = new OrganizerFolderState { Shortcuts = [item] };
        var state = new OrganizerAppState { Folders = [folder] };
        try
        {
            visibility.Synchronize([item], () => throw new IOException("Simulated failure"), true);
            throw new InvalidOperationException("A failed ownership write was ignored.");
        }
        catch (IOException) { }
        Assert(!item.NativeVisibilityManaged && !Hidden(file), "Failed checkpoint changed native visibility.");
        visibility.Synchronize([item], () =>
        {
            Assert(item.NativeVisibilityManaged && !Hidden(file), "Hidden attribute set before checkpoint.");
            store.Save(state);
        }, true);
        Assert(Hidden(file), "Item did not become hidden.");
        visibility.ShowUnassignedItem(item);
        store.Save(state);
        File.SetAttributes(file, FileAttributes.Hidden);
        var next = store.Load().Folders.Single().Shortcuts.Single();
        visibility.Synchronize([next], () => throw new InvalidOperationException(), false);
        visibility.ShowUnassignedItem(next);
        Assert(Hidden(file), "Clean exit transferred user ownership to the app.");

        var offline = desktop + "-offline";
        Directory.Move(desktop, offline);
        try
        {
            Assert(!catalog.Reconcile(state) && folder.Shortcuts.Contains(item), "Unavailable root lost classification.");
        }
        finally { Directory.Move(offline, desktop); }
        var renamed = Path.Combine(desktop, "renamed.txt");
        File.Move(file, renamed);
        Assert(catalog.Reconcile(state, new(StringComparer.OrdinalIgnoreCase) { file, renamed }) &&
            item.LaunchPath == renamed, "Incremental rename lost the item.");
        File.SetAttributes(renamed, FileAttributes.Normal);
        visibility.Synchronize([item], () => store.Save(state), true);
        File.Move(renamed, Path.Combine(root, "moved.txt"));
        File.WriteAllText(renamed, "new data");
        File.SetAttributes(renamed, FileAttributes.Hidden);
        try
        {
            visibility.ShowUnassignedItem(item);
            throw new InvalidOperationException("A different file inherited ownership.");
        }
        catch (IOException) { }
        Assert(item.NativeVisibilityManaged && Hidden(renamed), "Failed restore discarded its ownership.");
        Assert(catalog.Reconcile(state) && folder.Shortcuts.Count == 0 && Hidden(renamed),
            "Replacement was reclassified or made visible.");
        static bool Hidden(string path) => File.GetAttributes(path).HasFlag(FileAttributes.Hidden);
    }

    private static void TestDirectoryNotifications(string desktop)
    {
        var path = Path.Combine(desktop, "watcher.txt");
        File.WriteAllText(path, "probe");
        using var signal = new AutoResetEvent(false);
        using var catalog = new DesktopCatalogService();
        catalog.CatalogChanged += (_, _) => signal.Set();
        var reference = catalog.CreateReference(path);
        var folder = new OrganizerFolderState { Shortcuts = [reference] };
        var state = new OrganizerAppState { Folders = [folder] };
        var next = Path.Combine(desktop, "watcher-renamed.txt");
        File.Move(path, next);
        Assert(signal.WaitOne(TimeSpan.FromSeconds(5)), "Rename notification not received.");
        Assert(catalog.ReconcilePending(state, out var batch) && batch is not null &&
            batch.Contains(path) && batch.Contains(next) && reference.LaunchPath == next,
            "Rename notification did not include both names or lost the item.");
        File.Delete(next);
        Assert(signal.WaitOne(TimeSpan.FromSeconds(5)), "Delete notification not received.");
        Assert(catalog.ReconcilePending(state, out batch) && batch?.Contains(next) == true &&
            folder.Shortcuts.Count == 0, "Confirmed deletion did not remove the item.");
    }

    private static void TestCatalogFastPaths(string desktop, string shared)
    {
        using var catalog = new DesktopCatalogService(false);
        var old = Path.Combine(desktop, "tracked.txt");
        File.WriteAllText(old, "original");
        var item = catalog.CreateReference(old);
        var folder = new OrganizerFolderState { Shortcuts = [item] };
        var state = new OrganizerAppState { Folders = [folder] };
        var identity = item.DesktopIdentity;
        var moved = Path.Combine(shared, "归类.txt");
        File.Move(old, moved);
        File.SetAttributes(moved, FileAttributes.Hidden | FileAttributes.System);
        File.WriteAllText(old, "replacement");
        Assert(!catalog.Reconcile(state, new(StringComparer.OrdinalIgnoreCase) { moved }) &&
            item.LaunchPath == old, "Unrelated event changed an assignment.");
        Assert(catalog.Reconcile(state) && folder.Shortcuts.Single() == item &&
            item.LaunchPath == moved && item.DesktopIdentity == identity && item.Name == "归类",
            "Offline move to the other root was missed or a replacement inherited the assignment.");
        Assert(!catalog.Reconcile(state), "Hidden item did not survive the fast path.");
        var renamed = Path.Combine(shared, "CASE.txt");
        File.Move(moved, renamed);
        Assert(catalog.Reconcile(state) && item.Name == "CASE", "Missing item did not trigger identity search.");
        File.Move(renamed, Path.Combine(shared, "case.txt"));
        Assert(catalog.Reconcile(state) && item.Name == "case", "Lost case-only rename.");
        File.SetAttributes(renamed, FileAttributes.Normal);

        foreach (var encoding in new System.Text.Encoding[] { System.Text.Encoding.Unicode,
                     System.Text.Encoding.UTF8, System.Text.Encoding.BigEndianUnicode, System.Text.Encoding.UTF32 })
        {
            File.WriteAllText(AppPaths.StateFile, """{"folders":[{"NAME":"配置"}]}""", encoding);
            Assert(new StateStore().Load().Folders.Single().Name == "配置", "State encoding or property casing changed.");
        }
    }

    private static void TestCollectionChanges()
    {
        var desired = Enumerable.Range(0, 1000).Select(_ => new ShortcutItem()).ToList();
        var view = new ObservableCollection<ShortcutItem>(desired);
        var events = 0;
        view.CollectionChanged += (_, _) => events++;
        desired.Add(desired[0]);
        desired.RemoveAt(0);
        MainWindow.SynchronizeCollection(view, desired);
        Assert(events == 1 && view.SequenceEqual(desired), "Moving first to last rebuilt the view.");
        desired.RemoveAt(0);
        MainWindow.SynchronizeCollection(view, desired);
        Assert(events == 2 && view.SequenceEqual(desired), "Deletion moved unaffected items.");
        var random = new Random(17);
        var pool = desired.Take(45).ToList();
        for (var i = 0; i < 250; i++)
        {
            var subset = pool.OrderBy(_ => random.Next()).Take(random.Next(pool.Count + 1)).ToList();
            MainWindow.SynchronizeCollection(view, subset);
            Assert(view.SequenceEqual(subset), "Collection order differs after mixed edits.");
        }
    }

    private static void TestIconFastPaths()
    {
        // At 128px the 3px perimeter has 1500 pixels. Exactly 120 empty
        // samples are permitted, and a single opaque sample must veto cleanup.
        const int size = 128;
        foreach (var format in new[] { PixelFormats.Pbgra32, PixelFormats.Bgra32 })
        foreach (var empty in new[] { 0, 120, 121, 128 })
        foreach (var opaque in new[] { false, true })
        {
            var data = new byte[size * size * 4];
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                data[(y * size + x) * 4 + 3] = (byte)(y == 0 && x < empty ? 0 :
                    x >= 3 && y >= 3 && x < 125 && y < 125 ? 255 : 80);
            if (opaque) data[^1] = 81;
            var original = BitmapSource.Create(size, size, 96, 96, format, null, data, size * 4);
            var result = ShellIconService.RemoveLowAlphaCanvasFrame(original);
            Assert(ReferenceEquals(original, result) == (opaque || empty > 120), "Icon frame threshold changed.");
            if (result != original)
            {
                result.CopyPixels(data, size * 4, 0);
                Assert(data[^1] == 0 && data[(size * 64 + 64) * 4 + 3] == 255, "Frame or artwork changed.");
            }
        }

        var image = new DrawingImage();
        image.Freeze();
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var icons = new ShellIconService(path =>
        {
            seen.AddOrUpdate(path, 1, (_, count) => count + 1);
            return image;
        });
        var many = new OrganizerFolderState
        {
            Shortcuts = Enumerable.Range(0, 120).Select(i => new ShortcutItem { LaunchPath = $"big{i}" }).ToList()
        };
        var small = new OrganizerFolderState { Shortcuts = [new() { LaunchPath = "small" }] };
        icons.PrimeStartup([many, small]);
        Assert(SpinWait.SpinUntil(() => seen.Count >= 96, TimeSpan.FromSeconds(5)), "Preload never completed.");
        Assert(icons.GetIconAsync("small").Result == image && seen.Count == 96 &&
            seen["small"] == 1 && seen.ContainsKey("big94") && !seen.ContainsKey("big95"),
            "Preload exceeded the cache or starved a later organizer.");
    }

    private static void TestMarqueeAndIconCache()
    {
        var viewport = new Rect(10, 10, 100, 100);
        Assert(MainWindow.VisibleItemBounds(viewport, new Rect(20, 120, 50, 50)).IsEmpty,
            "Offscreen item can be selected.");
        Assert(MainWindow.VisibleItemBounds(viewport, new Rect(20, 100, 50, 50)).Height == 10,
            "Partially visible icon was not clipped.");
        using var gate = new ManualResetEventSlim();
        var calls = 0;
        var active = 0;
        var exceeded = false;
        var image = new DrawingImage();
        image.Freeze();
        var service = new ShellIconService(_ =>
        {
            Interlocked.Increment(ref calls);
            if (Interlocked.Increment(ref active) > 2) exceeded = true;
            gate.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Decrement(ref active);
            return image;
        });
        var first = service.GetIconAsync("file");
        Assert(service.GetIconAsync("FILE") == first, "In-flight icon duplicated.");
        service.Forget("file");
        var batch = Enumerable.Range(0, 100).Select(i => service.GetIconAsync(i.ToString())).ToArray();
        gate.Set();
        Task.WaitAll(batch);
        Assert(first.Result is null && calls == 101 && !exceeded, "Stale image or excess extraction concurrency.");
        foreach (var key in Enumerable.Range(0, 100)) service.GetIconAsync(key.ToString()).GetAwaiter().GetResult();
        Assert(calls >= 105, "Bounded cache retained over 96 icons.");
        service.RetainOnly([]);
        var before = calls;
        service.GetIconAsync("99").GetAwaiter().GetResult();
        Assert(calls == before + 1, "Removed icon retained.");
    }
}
