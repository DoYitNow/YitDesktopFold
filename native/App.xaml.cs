using System.Security;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using YitDesktopFold.Native.Models;
using YitDesktopFold.Native.Services;

namespace YitDesktopFold.Native;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\YitDesktopFold.Native.Instance";
    private const string ShowRequestEventName = @"Local\YitDesktopFold.Native.ShowRequest";
    private readonly StateStore _stateStore = new();
    private readonly ShellIconService _iconService = new();
    private readonly DesktopNativeVisibilityService _nativeVisibility = new();
    private readonly List<MainWindow> _windows = [];
    private DesktopCatalogService? _desktopCatalog;
    private DesktopMarqueeSelectionService? _desktopMarqueeSelection;
    private HashSet<string> _marqueeSelectionBaseline = new(StringComparer.OrdinalIgnoreCase);
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showRequestEvent;
    private RegisteredWaitHandle? _showRequestRegistration;
    private DispatcherTimer? _saveTimer;
    private NativeTrayIconService? _trayIcon;
    private GlobalHotKeyService? _keyboardHotKey;
    private SettingsWindow? _settingsWindow;
    private DispatcherOperation? _appearancePreviewOperation;
    private OrganizerAppState _state = new();
    private OrganizerAppearanceState? _appearancePreview;
    private OrganizerAppearanceState? _pendingAppearancePreview;
    private OrganizerSettingsDraft? _pendingSettingsDraft;
    private OrganizerSettingsSessionSnapshot? _settingsSession;
    private MainWindow? _lastActiveWindow;
    private int _nativeVisibilityRestoredForExit;
    private bool _ownsMutex;
    private bool _startupLoaded;

    public bool IsExiting { get; private set; }

    public int OrganizerCount => _windows.Count;

    public OrganizerAppearanceState Appearance => _state.Appearance;

    public IReadOnlyList<MainWindow> OrganizerWindows => _windows;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out _ownsMutex);
        if (!_ownsMutex)
        {
            try
            {
                using var showRequest = EventWaitHandle.OpenExisting(ShowRequestEventName);
                showRequest.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The first instance may still be completing startup; exiting is safe.
            }

            Shutdown();
            return;
        }

        base.OnStartup(e);

        _state = _stateStore.Load();
        _startupLoaded = true;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        if (_state.Folders.Count == 0)
        {
            _state.Folders.Add(new OrganizerFolderState());
        }

        _desktopCatalog = new DesktopCatalogService();
        var catalogChanged = _desktopCatalog.Reconcile(_state);
        SynchronizeVisibility(_state.Folders.SelectMany(folder => folder.Shortcuts), catalogChanged);
        _desktopCatalog.CatalogChanged += DesktopCatalog_CatalogChanged;
        _iconService.PrimeStartup(_state.Folders);

        _saveTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            if (!TrySaveAll(out var error))
            {
                _lastActiveWindow?.ShowSaveFailure(error);
            }
        };

        _displays = new DisplayLayout(DisplayPlacementService.EnumerateMonitors());
        _displays.RememberKnown(_state.Folders);
        _startupBounds = _displays.Plan(_state.Folders);
        _displayTimer.Tick += RestoreDisplays;
        foreach (var folder in _state.Folders)
        {
            CreateWindow(folder);
        }

        MainWindow = _windows[0];
        _lastActiveWindow = _windows[0];
        _showRequestEvent = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            ShowRequestEventName);
        _showRequestRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showRequestEvent,
            (_, _) => Dispatcher.BeginInvoke(ShowAllOrganizers),
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);

        CreateTrayIcon();
        _desktopMarqueeSelection = new DesktopMarqueeSelectionService();
        _desktopMarqueeSelection.SelectionStarted += DesktopMarquee_SelectionStarted;
        _desktopMarqueeSelection.SelectionChanged += DesktopMarquee_SelectionChanged;
        _desktopMarqueeSelection.SelectionCompleted += DesktopMarquee_SelectionCompleted;
        _desktopMarqueeSelection.ClearRequested += DesktopMarquee_ClearRequested;
        _desktopMarqueeSelection.PointerPressed += DesktopPointer_Pressed;
        _keyboardHotKey = new GlobalHotKeyService();
        _keyboardHotKey.Pressed += KeyboardHotKey_Pressed;
        foreach (var window in _windows)
        {
            window.Show();
        }
        // Recheck after WPF completes initial layout and Explorer settles.
        QueueDisplayRestore(false);
    }

    private DisplayLayout _displays = new([]);
    private DisplayLayout? _candidate;
    private readonly DispatcherTimer _displayTimer = new(DispatcherPriority.Background);
    private Dictionary<Guid, DisplayPlacementService.PhysicalRect> _startupBounds = [];
    private bool _applyingLayout;
    private int _displayRetries;
    internal int DisplayRevision { get; private set; }

    internal void InitializePlacement(MainWindow window)
    {
        if (_startupBounds.Remove(window.FolderState.Id, out var bounds))
            window.RestorePlacement(bounds);
    }

    internal void QueueDisplayRestore(bool topologyChanged)
    {
        if (IsExiting || _applyingLayout) return;
        if (topologyChanged) DisplayRevision++;
        _candidate = null;
        _displayRetries = 0;
        if (_displayTimer.IsEnabled && !topologyChanged) return;
        ScheduleDisplayCheck(140);
    }

    private void ScheduleDisplayCheck(int milliseconds)
    {
        _displayTimer.Stop();
        _displayTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _displayTimer.Start();
    }

    private void RestoreDisplays(object? sender, EventArgs e)
    {
        _displayTimer.Stop();
        if (IsExiting) return;
        if (_windows.Any(w => w.IsEditingBounds))
        {
            ScheduleDisplayCheck(100);
            return;
        }
        var snapshot = new DisplayLayout(DisplayPlacementService.EnumerateMonitors());
        if (!snapshot.Available || _candidate is null || !snapshot.SameGeometry(_candidate))
        {
            _candidate = snapshot;
            if (++_displayRetries <= 8) ScheduleDisplayCheck(100);
            return;
        }

        _candidate = null;
        _displays = snapshot;
        snapshot.RememberKnown(_state.Folders);
        var plan = snapshot.Plan(_state.Folders);
        _applyingLayout = true;
        try
        {
            foreach (var window in _windows)
            {
                window.RestorePlacement(plan.TryGetValue(window.FolderState.Id, out var bounds) ? bounds : null);
            }
        }
        finally
        {
            _applyingLayout = false;
        }
    }

    internal void CommitPlacement(MainWindow window)
    {
        if (_applyingLayout || IsExiting || DisplayPlacementService.Bounds(window) is not { } bounds) return;
        if (_displayTimer.IsEnabled && !_displays.SameGeometry(new DisplayLayout(DisplayPlacementService.EnumerateMonitors())))
            return;

        var folder = window.FolderState;
        if (!_displays.Commit(folder, DisplayPlacementService.Monitor(window), bounds, _state.Folders))
        {
            QueueDisplayRestore(true);
            return;
        }
        folder.Left = window.Left;
        folder.Top = window.Top;
        folder.Width = window.Width;
        folder.Height = window.Height;
        QueueSave();
    }

    public MainWindow CreateOrganizer(MainWindow? anchor = null)
    {
        anchor ??= GetTargetWindow();
        var folder = new OrganizerFolderState
        {
            Name = GetNextFolderName(),
        };

        if (anchor is not null)
        {
            folder.Width = anchor.Width;
            folder.Height = anchor.Height;
            var workArea = WorkAreaService.GetCurrentWorkArea(anchor);
            var proposedLeft = anchor.Left + 34;
            var proposedTop = anchor.Top + 34;
            folder.Left = proposedLeft + folder.Width + WorkAreaService.EdgeGap <= workArea.Right
                ? proposedLeft
                : Math.Max(workArea.Left + WorkAreaService.EdgeGap, anchor.Left - 34);
            folder.Top = proposedTop + folder.Height + WorkAreaService.EdgeGap <= workArea.Bottom
                ? proposedTop
                : Math.Max(workArea.Top + WorkAreaService.EdgeGap, anchor.Top - 34);
        }

        _state.Folders.Add(folder);
        var window = CreateWindow(folder);
        _lastActiveWindow = window;
        window.Show();
        window.ShowOrganizer(activate: false);
        QueueSave();
        return window;
    }

    public bool RemoveOrganizer(MainWindow window)
    {
        if (_windows.Count <= 1 || !_windows.Contains(window))
        {
            return false;
        }

        if (_settingsSession?.TargetFolderId == window.FolderState.Id)
        {
            _settingsWindow?.CancelAndClose();
            if (_settingsSession is { } lingeringSession)
            {
                CancelSettingsPreview(lingeringSession.Id);
            }
        }

        var folder = window.FolderState;
        var index = _state.Folders.IndexOf(folder);
        try
        {
            foreach (var item in folder.Shortcuts)
            {
                _nativeVisibility.ShowUnassignedItem(item);
            }
            _state.Folders.RemoveAt(index);
            _stateStore.Save(_state);
        }
        catch (Exception e) when (DesktopNativeVisibilityService.IsAccessFailure(e))
        {
            if (!_state.Folders.Contains(folder)) _state.Folders.Insert(index, folder);
            SynchronizeVisibility(folder.Shortcuts, metadataChanged: true);
            GetTargetWindow()?.ShowSaveFailure(e.Message);
            return false;
        }

        _windows.Remove(window);
        _iconService.RetainOnly(_state.Folders.SelectMany(f => f.Shortcuts).Select(item => item.LaunchPath));
        _lastActiveWindow = _windows.LastOrDefault();
        MainWindow = _windows[0];
        window.CloseForRemoval();
        return true;
    }

    public bool RemoveOrganizer(Guid folderId)
    {
        var window = FindWindow(folderId);
        return window is not null && RemoveOrganizer(window);
    }

    public void MarkActive(MainWindow window)
    {
        if (_windows.Contains(window))
        {
            _lastActiveWindow = window;
        }
    }

    public IReadOnlyList<HiddenOrganizerSnapshot> GetHiddenOrganizerSnapshots() =>
        _windows
            .Where(window => window.IsOrganizerHidden)
            .Select(window => new HiddenOrganizerSnapshot(
                window.FolderState.Id,
                window.FolderState.Name,
                window.FolderState.Shortcuts.Count))
            .ToArray();

    public bool ShowHiddenOrganizer(Guid folderId)
    {
        var window = FindWindow(folderId);
        if (window is null)
        {
            return false;
        }

        window.ShowOrganizer(activate: false);
        return true;
    }

    public void NotifyOrganizerVisibilityChanged(MainWindow window)
    {
        if (_windows.Contains(window))
        {
            _settingsWindow?.RefreshHiddenOrganizers();
        }
    }

    public bool PreviewSettings(Guid sessionId, OrganizerSettingsDraft draft)
    {
        if (_settingsSession is not { } session || session.Id != sessionId)
        {
            return false;
        }

        var snapshot = draft.Copy();
        _appearancePreview = snapshot.Appearance.Copy();
        _pendingAppearancePreview = _appearancePreview.Copy();
        _pendingSettingsDraft = snapshot;
        if (_appearancePreviewOperation is { Status: DispatcherOperationStatus.Pending })
        {
            return true;
        }

        _appearancePreviewOperation = Dispatcher.BeginInvoke(() =>
        {
            var appearance = _pendingAppearancePreview;
            _pendingAppearancePreview = null;
            var pendingDraft = _pendingSettingsDraft;
            _pendingSettingsDraft = null;
            _appearancePreviewOperation = null;
            if (_settingsSession?.Id != sessionId || pendingDraft is null)
            {
                return;
            }

            var target = FindWindow(session.TargetFolderId);
            if (target is not null)
            {
                target.ApplyDisplayPreview(
                    pendingDraft.ShowFolderName,
                    pendingDraft.ShowIconNames,
                    pendingDraft.IconsOnly,
                    pendingDraft.IconLayoutMode,
                    animate: false);
            }

            if (appearance is not null)
            {
                ApplyAppearanceToAll(appearance, animate: false);
            }
        }, DispatcherPriority.Render);
        return true;
    }

    public void CancelSettingsPreview(Guid sessionId)
    {
        if (_settingsSession is not { } session || session.Id != sessionId)
        {
            return;
        }

        CancelPendingAppearanceBroadcast();
        _pendingSettingsDraft = null;
        _appearancePreview = null;
        ApplyAppearanceToAll(_state.Appearance, animate: false);
        FindWindow(session.TargetFolderId)?.ClearDisplayPreview(animate: false);
        _settingsSession = null;
    }

    public bool TryCommitSettings(Guid sessionId, OrganizerSettingsDraft draft, out string? error)
    {
        if (_settingsSession is not { } session || session.Id != sessionId)
        {
            error = "设置会话已结束，请重新打开设置。";
            return false;
        }

        var target = FindWindow(session.TargetFolderId);
        if (target is null)
        {
            error = "当前整理块已不存在。";
            return false;
        }

        var previousAppearance = _state.Appearance.Copy();
        var previousShowFolderName = target.FolderState.ShowName;
        var previousShowIconNames = target.FolderState.ShowIconNames;
        var previousIconsOnly = target.FolderState.IconsOnly;
        var previousIconLayoutMode = target.FolderState.IconLayoutMode;
        var previousWidth = target.Width;
        var previousStartWithWindows = StartupService.IsEnabled();
        var snapshot = draft.Copy();
        try
        {
            StartupService.SetEnabled(snapshot.StartWithWindows);
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            SecurityException or
            InvalidOperationException or
            ArgumentException or
            NotSupportedException)
        {
            error = $"无法更改开机启动设置：{exception.Message}";
            return false;
        }

        CancelPendingAppearanceBroadcast();
        _state.Appearance = snapshot.Appearance.Copy();
        _appearancePreview = null;
        target.ApplyCommittedDisplayState(
            snapshot.ShowFolderName,
            snapshot.ShowIconNames,
            snapshot.IconsOnly,
            snapshot.IconLayoutMode,
            animate: false);
        ApplyAppearanceToAll(_state.Appearance, animate: false);
        if (TrySaveAll(out error))
        {
            if (previousIconLayoutMode != snapshot.IconLayoutMode && target.Width > previousWidth)
                QueueDisplayRestore(false);
            _settingsSession = null;
            return true;
        }

        string? startupRollbackError = null;
        try
        {
            StartupService.SetEnabled(previousStartWithWindows);
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            SecurityException or
            InvalidOperationException or
            ArgumentException or
            NotSupportedException)
        {
            startupRollbackError = exception.Message;
        }

        _state.StartWithWindows = StartupService.IsEnabled();
        _state.Appearance = previousAppearance;
        target.ApplyCommittedDisplayState(
            previousShowFolderName,
            previousShowIconNames,
            previousIconsOnly,
            previousIconLayoutMode,
            animate: false);
        target.RestoreWidthAfterFailedSettingsCommit(previousWidth);
        _appearancePreview = snapshot.Appearance.Copy();
        ApplyAppearanceToAll(snapshot.Appearance, animate: false);
        target.ApplyDisplayPreview(
            snapshot.ShowFolderName,
            snapshot.ShowIconNames,
            snapshot.IconsOnly,
            snapshot.IconLayoutMode,
            animate: false);
        if (startupRollbackError is not null)
        {
            error = $"{error} 启动项回滚失败：{startupRollbackError}";
        }

        return false;
    }

    public void ShowAppearanceSettings(MainWindow? source = null)
    {
        source ??= GetSettingsTargetWindow();
        if (source is null)
        {
            return;
        }

        MarkActive(source);

        if (_settingsWindow is not null)
        {
            _settingsWindow.BringForward();
            return;
        }

        var session = new OrganizerSettingsSessionSnapshot(
            Guid.NewGuid(),
            source.FolderState.Id,
            source.FolderState.Name,
            _state.Appearance.Copy(),
            source.FolderState.ShowName,
            source.FolderState.ShowIconNames,
            source.FolderState.IconsOnly,
            source.FolderState.IconLayoutMode,
            StartupService.IsEnabled());
        _settingsSession = session;
        var settings = new SettingsWindow(session);
        settings.PositionNear(source, _windows);
        settings.Closed += (_, _) =>
        {
            if (_settingsSession?.Id == session.Id)
            {
                CancelSettingsPreview(session.Id);
            }

            if (ReferenceEquals(_settingsWindow, settings))
            {
                _settingsWindow = null;
            }
        };
        _settingsWindow = settings;
        settings.Show();
        settings.Activate();
    }

    private void ApplyAppearanceToAll(OrganizerAppearanceState appearance, bool animate)
    {
        var snapshot = appearance.Copy();
        foreach (var window in _windows)
        {
            window.ApplyAppearance(snapshot, animate);
        }
    }

    private void CancelPendingAppearanceBroadcast()
    {
        if (_appearancePreviewOperation is { Status: DispatcherOperationStatus.Pending } pending)
        {
            pending.Abort();
        }

        _appearancePreviewOperation = null;
        _pendingAppearancePreview = null;
        _pendingSettingsDraft = null;
    }

    public void QueueSave()
    {
        if (IsExiting || _saveTimer is null)
        {
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public bool MoveDesktopItem(
        Guid sourceFolderId,
        Guid targetFolderId,
        string desktopIdentity,
        string? beforeDesktopIdentity = null)
    {
        var source = _state.Folders.FirstOrDefault(folder => folder.Id == sourceFolderId);
        var target = _state.Folders.FirstOrDefault(folder => folder.Id == targetFolderId);
        if (source is null || target is null || string.IsNullOrWhiteSpace(desktopIdentity))
        {
            return false;
        }

        var item = source.Shortcuts.FirstOrDefault(candidate =>
            string.Equals(candidate.DesktopIdentity, desktopIdentity, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return false;
        }

        if (sourceFolderId == targetFolderId &&
            string.Equals(desktopIdentity, beforeDesktopIdentity, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        source.Shortcuts.Remove(item);
        var duplicate = target.Shortcuts.FirstOrDefault(candidate =>
            string.Equals(candidate.DesktopIdentity, desktopIdentity, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            target.Shortcuts.Remove(duplicate);
        }

        var insertionIndex = string.IsNullOrWhiteSpace(beforeDesktopIdentity)
            ? -1
            : target.Shortcuts.FindIndex(candidate =>
                string.Equals(candidate.DesktopIdentity, beforeDesktopIdentity, StringComparison.OrdinalIgnoreCase));
        if (insertionIndex < 0)
        {
            target.Shortcuts.Add(item);
        }
        else
        {
            target.Shortcuts.Insert(insertionIndex, item);
        }

        FindWindow(sourceFolderId)?.SynchronizeItemsFromState();
        if (targetFolderId != sourceFolderId)
        {
            FindWindow(targetFolderId)?.SynchronizeItemsFromState();
        }

        QueueSave();
        return true;
    }

    public int MoveDesktopItemsToDesktop(Guid sourceFolderId, string desktopIdentity)
    {
        var source = _state.Folders.FirstOrDefault(folder => folder.Id == sourceFolderId);
        var primaryItem = source?.Shortcuts.FirstOrDefault(candidate => string.Equals(
            candidate.DesktopIdentity,
            desktopIdentity,
            StringComparison.OrdinalIgnoreCase));
        if (source is null || primaryItem is null)
        {
            return 0;
        }

        var items = primaryItem.IsSelected
            ? source.Shortcuts.Where(item => item.IsSelected).ToArray()
            : [primaryItem];
        // Remove only from the view in the release frame. The durable model
        // continues to own the items until the Shell restoration succeeds.
        var view = FindWindow(sourceFolderId);
        foreach (var item in items) view?.Items.Remove(item);
        Dispatcher.BeginInvoke(() =>
        {
            if (IsExiting || !_state.Folders.Contains(source)) return;
            var previous = source.Shortcuts.ToList();
            var failures = 0;
            foreach (var item in items)
            {
                if (!source.Shortcuts.Contains(item)) continue;
                try
                {
                    _nativeVisibility.ShowUnassignedItem(item);
                    source.Shortcuts.Remove(item);
                    _iconService.Forget(item.LaunchPath);
                }
                catch (Exception e) when (DesktopNativeVisibilityService.IsAccessFailure(e))
                {
                    failures++;
                }
            }

            if (!TrySaveAll(out var error))
            {
                source.Shortcuts = previous;
                SynchronizeVisibility(items.Where(previous.Contains), metadataChanged: true);
                view?.ShowSaveFailure(error);
            }
            view?.SynchronizeItemsFromState();
            if (failures > 0)
            {
                view?.ShowToast($"有 {failures} 个项目无法恢复，已保留在整理块中");
            }
        }, DispatcherPriority.Background);
        return items.Length;
    }

    public int AssignDesktopItems(Guid targetFolderId, IEnumerable<string> paths)
    {
        var target = _state.Folders.FirstOrDefault(folder => folder.Id == targetFolderId);
        if (target is null || _desktopCatalog is null)
        {
            return 0;
        }

        var assigned = 0;
        var pendingVisibility = new List<ShortcutItem>();
        foreach (var path in paths
                     .Where(ShortcutService.IsDesktopItem)
                     .Select(path => DesktopShellItemService.IsShellNamespacePath(path)
                         ? path
                         : Path.GetFullPath(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var existing = _state.Folders
                .SelectMany(folder => folder.Shortcuts.Select(item => (Folder: folder, Item: item)))
                .FirstOrDefault(pair => string.Equals(
                    pair.Item.LaunchPath,
                    path,
                    StringComparison.OrdinalIgnoreCase));
            if (existing.Item is not null)
            {
                if (existing.Folder.Id != targetFolderId)
                {
                    MoveDesktopItem(existing.Folder.Id, targetFolderId, existing.Item.DesktopIdentity);
                }

                assigned++;
                continue;
            }

            var item = _desktopCatalog.CreateReference(path, target.Shortcuts.Count);
            target.Shortcuts.Add(item);
            pendingVisibility.Add(item);
            assigned++;
        }

        FindWindow(targetFolderId)?.SynchronizeItemsFromState();
        if (pendingVisibility.Count > 0)
        {
            Dispatcher.BeginInvoke(
                () => SuppressAssignedDesktopItems(targetFolderId, pendingVisibility),
                DispatcherPriority.Background);
        }
        return assigned;
    }

    private void SuppressAssignedDesktopItems(Guid targetFolderId, IReadOnlyList<ShortcutItem> items)
    {
        if (IsExiting) return;
        var assigned = items.Where(item => _state.Folders.Any(folder => folder.Shortcuts.Contains(item))).ToArray();
        if (assigned.Length == 0) return;
        var failed = SynchronizeVisibility(assigned, metadataChanged: true);
        if (failed > 0)
        {
            FindWindow(targetFolderId)?.ShowToast($"已归类，但有 {failed} 个原始图标无法隐藏");
        }
    }

    private int SynchronizeVisibility(IEnumerable<ShortcutItem> items, bool metadataChanged)
    {
        try
        {
            return _nativeVisibility.Synchronize(items, () => _stateStore.Save(_state), metadataChanged);
        }
        catch (Exception e) when (DesktopNativeVisibilityService.IsAccessFailure(e))
        {
            Dispatcher.BeginInvoke(() => GetTargetWindow()?.ShowSaveFailure(e.Message));
            QueueSave();
            return 0;
        }
    }

    public void RefreshDesktopCatalog()
    {
        if (IsExiting || _desktopCatalog is null) return;
        var changed = _desktopCatalog.ReconcilePending(_state, out var paths);
        if (!changed && paths is not null) return;
        if (changed) SynchronizeAllWindows();
        var affected = _state.Folders.SelectMany(folder => folder.Shortcuts)
            .Where(item => paths is null || paths.Contains(item.LaunchPath));
        SynchronizeVisibility(affected, metadataChanged: changed);
    }

    public bool TrySaveAll(out string? error)
    {
        _saveTimer?.Stop();
        try
        {
            _state.StartWithWindows = StartupService.IsEnabled();
            _stateStore.Save(_state);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            error = exception.Message;
            return false;
        }
    }

    public void ToggleAllOrganizers()
    {
        if (_windows.Any(window => !window.IsOrganizerHidden))
        {
            foreach (var window in _windows)
            {
                window.HideOrganizer();
            }

            return;
        }

        ShowAllOrganizers();
    }

    public void ShowAllOrganizers()
    {
        foreach (var window in _windows)
        {
            window.ShowOrganizer(activate: false);
        }

    }

    private MainWindow CreateWindow(OrganizerFolderState folder)
    {
        var window = new MainWindow(folder, _iconService);
        window.ApplyAppearance(_appearancePreview ?? _state.Appearance, animate: false);
        window.Activated += (_, _) => MarkActive(window);
        _windows.Add(window);
        return window;
    }

    private MainWindow? GetTargetWindow() =>
        _lastActiveWindow is { IsOrganizerHidden: false }
            ? _lastActiveWindow
            : _windows.FirstOrDefault(window => !window.IsOrganizerHidden) ?? _windows.FirstOrDefault();

    private MainWindow? GetSettingsTargetWindow() =>
        _lastActiveWindow is not null && _windows.Contains(_lastActiveWindow)
            ? _lastActiveWindow
            : _windows.FirstOrDefault();

    private MainWindow? FindWindow(Guid folderId) =>
        _windows.FirstOrDefault(window => window.FolderState.Id == folderId);

    private string GetNextFolderName()
    {
        var suffix = 1;
        while (_state.Folders.Any(folder =>
                   string.Equals(folder.Name, $"文件夹 {suffix}", StringComparison.OrdinalIgnoreCase)))
        {
            suffix++;
        }

        return $"文件夹 {suffix}";
    }

    private void CreateTrayIcon()
    {
        _trayIcon = new NativeTrayIconService();
        _trayIcon.CommandInvoked += TrayIcon_CommandInvoked;
        _trayIcon.DoubleClicked += TrayIcon_DoubleClicked;
    }

    private void TrayIcon_CommandInvoked(object? sender, NativeTrayCommand command)
    {
        switch (command)
        {
            case NativeTrayCommand.CreateOrganizer:
                CreateOrganizer();
                break;
            case NativeTrayCommand.ToggleAllOrganizers:
                ToggleAllOrganizers();
                break;
            case NativeTrayCommand.KeyboardMode:
                EnterKeyboardMode();
                break;
            case NativeTrayCommand.AssignDesktopItems:
                GetTargetWindow()?.OpenShortcutPicker();
                break;
            case NativeTrayCommand.Settings:
                ShowAppearanceSettings();
                break;
            case NativeTrayCommand.OpenDesktopDirectory:
                ShortcutService.OpenDesktopDirectory();
                break;
            case NativeTrayCommand.Exit:
                RequestExit();
                break;
        }
    }

    private void TrayIcon_DoubleClicked(object? sender, EventArgs e) => ShowAllOrganizers();

    private void KeyboardHotKey_Pressed(object? sender, EventArgs e) => EnterKeyboardMode();

    private void EnterKeyboardMode()
    {
        var target = GetTargetWindow();
        target?.EnterKeyboardMode();
    }

    public void RequestExit()
    {
        if (IsExiting)
        {
            return;
        }

        _settingsWindow?.CancelAndClose();
        if (_settingsSession is { } lingeringSession)
        {
            CancelSettingsPreview(lingeringSession.Id);
        }

        if (!TrySaveAll(out var error))
        {
            GetTargetWindow()?.ShowSaveFailure(error);
            return;
        }

        IsExiting = true;
        foreach (var window in _windows.ToArray())
        {
            window.Close();
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _saveTimer?.Stop();
        _displayTimer.Stop();
        RestoreNativeVisibilityForExit();
        AppDomain.CurrentDomain.UnhandledException -= CurrentDomain_UnhandledException;
        if (_desktopMarqueeSelection is not null)
        {
            _desktopMarqueeSelection.SelectionStarted -= DesktopMarquee_SelectionStarted;
            _desktopMarqueeSelection.SelectionChanged -= DesktopMarquee_SelectionChanged;
            _desktopMarqueeSelection.SelectionCompleted -= DesktopMarquee_SelectionCompleted;
            _desktopMarqueeSelection.ClearRequested -= DesktopMarquee_ClearRequested;
            _desktopMarqueeSelection.PointerPressed -= DesktopPointer_Pressed;
            _desktopMarqueeSelection.Dispose();
            _desktopMarqueeSelection = null;
        }
        if (_desktopCatalog is not null)
        {
            _desktopCatalog.CatalogChanged -= DesktopCatalog_CatalogChanged;
            _desktopCatalog.Dispose();
            _desktopCatalog = null;
        }
        if (_trayIcon is not null)
        {
            _trayIcon.CommandInvoked -= TrayIcon_CommandInvoked;
            _trayIcon.DoubleClicked -= TrayIcon_DoubleClicked;
            _trayIcon.Dispose();
        }

        _showRequestRegistration?.Unregister(null);
        _showRequestEvent?.Dispose();
        if (_keyboardHotKey is not null)
        {
            _keyboardHotKey.Pressed -= KeyboardHotKey_Pressed;
            _keyboardHotKey.Dispose();
        }

        if (_ownsMutex)
        {
            _instanceMutex?.ReleaseMutex();
        }

        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        RestoreNativeVisibilityForExit();

    private void RestoreNativeVisibilityForExit()
    {
        if (!_ownsMutex || !_startupLoaded || Interlocked.Exchange(ref _nativeVisibilityRestoredForExit, 1) != 0)
        {
            return;
        }

        foreach (var item in _state.Folders.SelectMany(folder => folder.Shortcuts))
        {
            try
            {
                _nativeVisibility.ShowUnassignedItem(item);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Classification remains persisted and will be reconciled next launch.
            }
        }
        // Persist released claims as well. A user may hide an item themselves
        // between sessions. Failed restores keep their ownership for retry.
        try
        {
            _stateStore.Save(_state);
        }
        catch (Exception e) when (DesktopNativeVisibilityService.IsAccessFailure(e))
        {
            // The previous write-ahead checkpoint is still intact.
        }
    }

    private void DesktopCatalog_CatalogChanged(object? sender, EventArgs e)
    {
        if (IsExiting)
        {
            return;
        }

        Dispatcher.BeginInvoke(RefreshDesktopCatalog, DispatcherPriority.Background);
    }

    private void DesktopMarquee_SelectionStarted(object? sender, DesktopMarqueeStartedEventArgs e)
    {
        _marqueeUpdate?.Abort();
        foreach (var window in _windows) window.ResetMarqueeBounds();
        _marqueeSelectionBaseline = e.Additive
            ? _state.Folders
                .SelectMany(folder => folder.Shortcuts)
                .Where(item => item.IsSelected)
                .Select(item => item.DesktopIdentity)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!e.Additive)
        {
            ClearDesktopSelection();
        }
    }

    private DispatcherOperation? _marqueeUpdate;
    private Rect _pendingMarquee;
    private readonly HashSet<string> _intersections = new(StringComparer.OrdinalIgnoreCase);

    private void DesktopMarquee_SelectionChanged(object? sender, DesktopMarqueeEventArgs e)
    {
        _pendingMarquee = e.ScreenBounds;
        if (_marqueeUpdate is { Status: DispatcherOperationStatus.Pending }) return;
        _marqueeUpdate = Dispatcher.BeginInvoke(() => ApplyDesktopMarqueeSelection(_pendingMarquee),
            DispatcherPriority.Render);
    }

    private void DesktopMarquee_SelectionCompleted(object? sender, DesktopMarqueeEventArgs e)
    {
        _marqueeUpdate?.Abort();
        ApplyDesktopMarqueeSelection(e.ScreenBounds);
        foreach (var window in _windows) window.ResetMarqueeBounds();
        _marqueeSelectionBaseline.Clear();
    }

    private void ApplyDesktopMarqueeSelection(Rect screenBounds)
    {
        _intersections.Clear();
        foreach (var window in _windows)
        {
            window.CollectMarqueeIntersections(screenBounds, _intersections);
        }

        foreach (var item in _state.Folders.SelectMany(folder => folder.Shortcuts))
        {
            item.IsSelected = _marqueeSelectionBaseline.Contains(item.DesktopIdentity) ||
                              _intersections.Contains(item.DesktopIdentity);
        }
    }

    private void DesktopMarquee_ClearRequested(object? sender, EventArgs e)
    {
        _marqueeSelectionBaseline.Clear();
        ClearDesktopSelection();
    }

    private void DesktopPointer_Pressed(object? sender, DesktopPointerPressedEventArgs e)
    {
        foreach (var window in _windows)
        {
            window.CloseContextMenusOutside(e.ScreenPosition);
        }
    }

    private void ClearDesktopSelection()
    {
        foreach (var item in _state.Folders.SelectMany(folder => folder.Shortcuts))
        {
            item.IsSelected = false;
        }
    }

    private void SynchronizeAllWindows()
    {
        foreach (var window in _windows)
        {
            window.SynchronizeItemsFromState();
        }

        _iconService.RetainOnly(_state.Folders
            .SelectMany(folder => folder.Shortcuts)
            .Select(item => item.LaunchPath));
    }
}
