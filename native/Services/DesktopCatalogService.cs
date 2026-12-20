using System.Security;
using System.Threading;
using YitDesktopFold.Native.Models;

namespace YitDesktopFold.Native.Services;

/// <summary>
/// Mirrors the two real Windows Desktop directories into organizer metadata.
/// The service never copies, moves, or deletes a desktop item.
/// </summary>
public sealed class DesktopCatalogService : IDisposable
{
    private readonly object _sync = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private Timer? _debounceTimer;
    private bool _disposed;
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private bool _needsRescan;
    private bool _restartWatchers;
    private readonly bool _watch;
    private static readonly string[] Roots = new[] { AppPaths.DesktopDirectory, AppPaths.CommonDesktopDirectory }
        .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public DesktopCatalogService(bool watchForChanges = true)
    {
        _watch = watchForChanges;
        if (_watch)
        {
            foreach (var root in Roots)
            {
                AddWatcher(root);
            }
        }
    }

    public event EventHandler? CatalogChanged;

    public bool Reconcile(OrganizerAppState state) => Reconcile(state, null);

    public bool ReconcilePending(OrganizerAppState state, out HashSet<string>? paths)
    {
        bool restart;
        lock (_sync)
        {
            restart = _restartWatchers;
            _restartWatchers = false;
            paths = _needsRescan ? null : new HashSet<string>(_pending, StringComparer.OrdinalIgnoreCase);
            _needsRescan = false;
            _pending.Clear();
        }
        if (restart)
        {
            foreach (var watcher in _watchers) watcher.Dispose();
            _watchers.Clear();
        }
        return Reconcile(state, paths);
    }

    // A watcher batch includes both sides of renames. Only these paths need
    // identity lookups. On overflow/startup scan the entire root instead.
    internal bool Reconcile(OrganizerAppState state, HashSet<string>? paths)
    {
        var byIdentity = new Dictionary<string, DesktopCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, DesktopCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in Roots)
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    foreach (var watcher in _watchers.Where(w => w.Path.Equals(root, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        watcher.Dispose();
                        _watchers.Remove(watcher);
                    }
                    incomplete.Add(root);
                    continue;
                }
                if (_watch && paths is null && !_watchers.Any(w => w.Path.Equals(root, StringComparison.OrdinalIgnoreCase)))
                {
                    AddWatcher(root);
                }

                var candidates = paths is null ? Directory.EnumerateFileSystemEntries(root) :
                    paths.Where(path => string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase));
                foreach (var path in candidates)
                {
                    if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        var entry = new DesktopCatalogEntry(DesktopItemIdentityService.GetIdentity(path), path,
                            (attributes & FileAttributes.Directory) != 0 ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path));
                        byIdentity.TryAdd(entry.Identity, entry);
                        byPath[path] = entry;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) when (Directory.Exists(root)) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                incomplete.Add(root);
            }
        }

        if (_watch && (incomplete.Count > 0 || _watchers.Count < Roots.Length))
        {
            ScheduleChanged(null, 5000);
        }
        var changed = false;
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in state.Folders)
        {
            for (var index = folder.Shortcuts.Count - 1; index >= 0; index--)
            {
                var item = folder.Shortcuts[index];
                if (paths is not null && !paths.Contains(item.LaunchPath))
                {
                    continue;
                }

                byIdentity.TryGetValue(item.DesktopIdentity, out var entry);
                if (entry is null && DesktopShellItemService.IsShellNamespacePath(item.LaunchPath))
                {
                    if (DesktopShellItemService.TryGetCatalogEntry(item.LaunchPath, out var shellEntry))
                    {
                        entry = shellEntry;
                    }
                }
                else if (entry is null)
                {
                    if (incomplete.Contains(Path.GetDirectoryName(item.LaunchPath) ?? string.Empty))
                    {
                        continue;
                    }

                    if (byPath.TryGetValue(item.LaunchPath, out var samePath))
                    {
                        // A valid file ID must not follow a replacement at the same path.
                        if (!DesktopItemIdentityService.IsStable(item.DesktopIdentity))
                        {
                            entry = samePath;
                        }
                        else if (!DesktopItemIdentityService.IsStable(samePath.Identity))
                        {
                            continue; // temporarily unable to verify the file
                        }
                    }
                }

                if (entry is null || !claimed.Add(entry.Identity))
                {
                    folder.Shortcuts.RemoveAt(index);
                    changed = true;
                    continue;
                }
                changed |= UpdateReference(item, entry);
            }
        }
        return changed;
    }

    public ShortcutItem CreateReference(string path, int accentIndex = 0)
    {
        if (DesktopShellItemService.IsShellNamespacePath(path))
        {
            if (!DesktopShellItemService.TryGetCatalogEntry(path, out var shellEntry))
            {
                throw new InvalidOperationException("这个 Shell 桌面项目暂不受支持。");
            }

            return CreateReference(shellEntry, accentIndex);
        }

        var fullPath = NormalizePath(path);
        if (!AppPaths.IsDirectDesktopItem(fullPath) || !ShortcutService.IsSupportedPath(fullPath))
        {
            throw new InvalidOperationException("只能整理用户桌面或公共桌面根目录中的项目。");
        }

        var entry = new DesktopCatalogEntry(
            DesktopItemIdentityService.GetIdentity(fullPath),
            fullPath,
            GetDisplayName(fullPath));
        return CreateReference(entry, accentIndex);
    }

    private static ShortcutItem CreateReference(DesktopCatalogEntry entry, int accentIndex) => new()
    {
        Name = entry.DisplayName,
        LaunchPath = entry.Path,
        DesktopIdentity = entry.Identity,
        AccentIndex = accentIndex,
    };

    private static bool UpdateReference(ShortcutItem item, DesktopCatalogEntry entry)
    {
        var changed = false;
        if (!string.Equals(item.DesktopIdentity, entry.Identity, StringComparison.OrdinalIgnoreCase))
        {
            item.DesktopIdentity = entry.Identity;
            changed = true;
        }

        if (!string.Equals(item.LaunchPath, entry.Path, StringComparison.OrdinalIgnoreCase))
        {
            item.LaunchPath = entry.Path;
            changed = true;
        }

        if (!string.Equals(item.Name, entry.DisplayName, StringComparison.Ordinal))
        {
            item.Name = entry.DisplayName;
            changed = true;
        }

        if (item.IsManaged || item.WasMovedFromDesktop || item.OriginalPath is not null)
        {
            item.IsManaged = false;
            item.WasMovedFromDesktop = false;
            item.OriginalPath = null;
            changed = true;
        }

        return changed;
    }

    private void AddWatcher(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            watcher.Created += Watcher_Changed;
            watcher.Deleted += Watcher_Changed;
            watcher.Renamed += Watcher_Changed;
            watcher.Error += Watcher_Error;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            ScheduleChanged(null, 5000);
        }
    }

    private void Watcher_Changed(object sender, FileSystemEventArgs e)
    {
        if (e is RenamedEventArgs rename)
        {
            ScheduleChanged(rename.OldFullPath);
        }
        ScheduleChanged(e.FullPath);
    }

    private void Watcher_Error(object sender, ErrorEventArgs e)
    {
        lock (_sync) _restartWatchers = true;
        ScheduleChanged(null);
    }

    private void ScheduleChanged(string? path, int delay = 180)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            if (path is null || _pending.Count >= 512)
            {
                _needsRescan = true;
            }
            else if (!_needsRescan)
            {
                _pending.Add(path);
            }

            _debounceTimer ??= new Timer(
                _ => CatalogChanged?.Invoke(this, EventArgs.Empty),
                null,
                Timeout.Infinite,
                Timeout.Infinite);
            _debounceTimer.Change(delay, Timeout.Infinite);
        }
    }

    private static string NormalizePath(string path) =>
        DesktopShellItemService.IsShellNamespacePath(path)
            ? path
            : Path.GetFullPath(path);

    private static string GetDisplayName(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).Name
        : Path.GetFileNameWithoutExtension(path);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        _watchers.Clear();
    }
}

public sealed record DesktopCatalogEntry(string Identity, string Path, string DisplayName);
