using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using YitDesktopFold.Native.Models;
using YitDesktopFold.Native.Services;

namespace YitDesktopFold.Native.Tests;

internal static partial class Program
{
    // Always run against disposable roots. No tray, registry, real desktop or visibility writes.
    private static int Benchmark(string desktop, bool startupOnly)
    {
        Assert(!AppPaths.UsesRealWindowsDesktop && AppPaths.DesktopDirectory == desktop, "Expected test roots.");
        var start = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        var app = new LayoutTestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["UiFont"] = new FontFamily("Segoe UI");
        var store = new StateStore();
        using var catalog = new DesktopCatalogService(false);
        var fixture = new OrganizerAppState { Folders = Enumerable.Range(0, 8).Select(_ => new OrganizerFolderState()).ToList() };
        for (var i = 0; i < 43; i++)
        {
            var path = Path.Combine(desktop, $"test{i}.txt");
            File.WriteAllText(path, "");
            fixture.Folders[i % 8].Shortcuts.Add(catalog.CreateReference(path));
        }
        store.Save(fixture);
        var state = store.Load();
        Assert(!catalog.Reconcile(state), "Fixture changed during reconcile.");
        var items = state.Folders.SelectMany(f => f.Shortcuts).ToArray();
        Assert(items.Length == 43, "Missing fixture items.");
        var icons = new ShellIconService();
        icons.PrimeStartup(state.Folders);
        var windows = state.Folders.Select(f => new MainWindow(f, icons)).ToArray();
        try
        {
            foreach (var window in windows)
                new WindowInteropHelper(window).EnsureHandle();
            var handles = (DateTime.UtcNow - start).TotalMilliseconds;
            LoadIcons(icons, items);
            var ready = (DateTime.UtcNow - start).TotalMilliseconds;
            Console.WriteLine(FormattableString.Invariant($"handles_ms={handles:F2} ready_ms={ready:F2}"));
            if (startupOnly) return 0;
            Measure("load_state", () => Assert(store.Load().Folders.Count == 8, "State lost."), 31);
            Measure("icons_43", () => LoadIcons(new ShellIconService(), items), 11);
            Measure("catalog_43", () => Assert(!catalog.Reconcile(state), "Unexpected change."), 31);
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < 5000; i++)
            {
                var file = Path.Combine(desktop, $"other{i}.txt");
                File.WriteAllText(file, "");
                if (i < 500) pending.Add(file);
            }
            var empty = new OrganizerAppState { Folders = [new OrganizerFolderState()] };
            Measure("unrelated_batch_500", () => Assert(!catalog.Reconcile(state, pending), "Unexpected assignment."));
            Measure("catalog_5043", () => Assert(!catalog.Reconcile(state), "Unexpected change."));
            Measure("empty_5043", () => Assert(!catalog.Reconcile(empty), "Unexpected change."));
            var block = windows[0];
            block.FolderState.Shortcuts = Enumerable.Range(0, 1000).Select(_ => new ShortcutItem()).ToList();
            block.SynchronizeItemsFromState();
            Measure("remove_restore_first_1000", () =>
            {
                var first = block.Items[0];
                block.FolderState.Shortcuts.RemoveAt(0);
                block.SynchronizeItemsFromState();
                block.FolderState.Shortcuts.Insert(0, first);
                block.SynchronizeItemsFromState();
                Assert(block.Items.SequenceEqual(block.FolderState.Shortcuts), "Order mismatch.");
            });
            return 0;
        }
        finally
        {
            foreach (var window in windows) window.CloseForRemoval();
            app.Shutdown();
        }
    }

    private static void LoadIcons(ShellIconService icons, ShortcutItem[] items)
    {
        var results = Task.WhenAll(items.Select(i => icons.GetIconAsync(i.LaunchPath))).GetAwaiter().GetResult();
        Assert(results.All(image => image is { IsFrozen: true }), "Expected frozen Shell icons.");
    }

    private static void Measure(string label, Action operation, int repetitions = 9)
    {
        operation();
        var times = new double[repetitions];
        var allocations = new long[repetitions];
        for (var i = 0; i < repetitions; i++)
        {
            var bytes = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            operation();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocations[i] = GC.GetTotalAllocatedBytes(true) - bytes;
        }
        Array.Sort(times);
        Array.Sort(allocations);
        Console.WriteLine(FormattableString.Invariant($"{label} median_ms={times[repetitions / 2]:F4} bytes={allocations[repetitions / 2]}"));
    }
}
