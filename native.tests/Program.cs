using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using YitDesktopFold.Native.Controls;
using YitDesktopFold.Native.Models;
using YitDesktopFold.Native.Services;

namespace YitDesktopFold.Native.Tests;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--check-layout", var path]) return CheckLayout(path);
        var testRoot = Path.Combine(Path.GetTempPath(), "YitDesktopFold.Tests", Guid.NewGuid().ToString("N"));
        var desktopRoot = Path.Combine(testRoot, "Desktop");
        var commonDesktopRoot = Path.Combine(testRoot, "PublicDesktop");
        Environment.SetEnvironmentVariable("YITDESKTOPFOLD_DATA_DIR", testRoot);
        Environment.SetEnvironmentVariable("YITDESKTOPFOLD_DESKTOP_DIR", desktopRoot);
        Environment.SetEnvironmentVariable("YITDESKTOPFOLD_COMMON_DESKTOP_DIR", commonDesktopRoot);
        Directory.CreateDirectory(desktopRoot);
        Directory.CreateDirectory(commonDesktopRoot);

        try
        {
            if (args is ["--benchmark"] or ["--benchmark-startup"])
                return Benchmark(desktopRoot, args[0] == "--benchmark-startup");

            TestDesktopCatalogClassificationAndSync(testRoot, desktopRoot, commonDesktopRoot);
            TestVisibilityOwnershipResetOnPermissionFailure(commonDesktopRoot);
            TestShellNamespaceDragClassification();
            TestLegacyManagedShortcutMigration(desktopRoot);
            TestStateRoundTripAndRecovery();
            TestCombinedSettingsDraftIsolation();
            TestFixedLayoutGeometry();
            TestMagneticSnapGeometry();
            TestDisplayPlacementMapping();
            TestLayoutProfiles();
            TestStateShapeAndCollision(desktopRoot);
            TestVisibilityTransactions(desktopRoot, testRoot);
            TestDirectoryNotifications(desktopRoot);
            Console.WriteLine("PASS: real Windows watcher rename and deletion batches");
            TestMarqueeAndIconCache();
            TestCatalogFastPaths(desktopRoot, commonDesktopRoot);
            TestCollectionChanges();
            TestIconFastPaths();
            Console.WriteLine("PASS: fast catalog recovery, state encodings, minimal UI changes, icon preloading and frame accuracy");
            Console.WriteLine("PASS: 100 topology transitions, DPI, 4K, legacy display mapping, fallback and restart");
            Console.WriteLine("PASS: structural backup recovery and conflicting legacy files");
            Console.WriteLine("PASS: offline roots, incremental rename, write-ahead failure, replacement identity and clean exit");
            Console.WriteLine("PASS: marquee clipping, icon deduplication, invalidation, concurrency and eviction");
            Console.WriteLine("PASS: desktop catalog classification, identity sync, and file safety");
            Console.WriteLine("PASS: denied write-attributes ACL never claims visibility ownership");
            Console.WriteLine("PASS: Shell IDList drag classification for virtual Desktop icons");
            Console.WriteLine("PASS: legacy managed shortcuts migrate transactionally to Desktop");
            Console.WriteLine("PASS: multi-folder state round-trip/v1 migration/recovery");
            Console.WriteLine("PASS: global appearance draft isolation and normalization");
            Console.WriteLine("PASS: combined global/current-organizer settings draft isolation");
            Console.WriteLine("PASS: fixed large/medium/small/list layout geometry and reflow");
            Console.WriteLine("PASS: position and nearby-neighbor size snap geometry");
            Console.WriteLine("PASS: per-monitor proportional placement mapping");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(testRoot))
                {
                    Directory.Delete(testRoot, recursive: true);
                }
            }
            catch
            {
                // The unique temporary directory is safe to leave for diagnosis if locked.
            }
        }
    }

    private static void TestDesktopCatalogClassificationAndSync(
        string testRoot,
        string desktopRoot,
        string commonDesktopRoot)
    {
        var userItem = Path.Combine(desktopRoot, "OpenAI.url");
        var publicItem = Path.Combine(commonDesktopRoot, "Shared tool.txt");
        var outsideItem = Path.Combine(testRoot, "outside.txt");
        var extensionlessItem = Path.Combine(desktopRoot, "README");
        var desktopFolder = Path.Combine(desktopRoot, "Projects");
        File.WriteAllText(userItem, "[InternetShortcut]\nURL=https://openai.com/\n");
        File.WriteAllText(publicItem, "public");
        File.WriteAllText(outsideItem, "outside");
        File.WriteAllText(extensionlessItem, "extensionless");
        Directory.CreateDirectory(desktopFolder);

        using var catalog = new DesktopCatalogService(watchForChanges: false);
        var secondFolder = new OrganizerFolderState { Name = "Second" };
        var state = new OrganizerAppState
        {
            Folders = [new OrganizerFolderState { Name = "Default" }, secondFolder],
        };
        Assert(!catalog.Reconcile(state), "Unassigned Desktop items were unexpectedly auto-classified.");
        Assert(state.Folders.All(folder => folder.Shortcuts.Count == 0),
            "The organizer library must remain explicit rather than mirroring every Desktop item.");
        Assert(!state.Folders.SelectMany(folder => folder.Shortcuts)
                .Any(item => string.Equals(item.LaunchPath, outsideItem, StringComparison.OrdinalIgnoreCase)),
            "An item outside the Desktop roots was incorrectly cataloged.");
        Assert(ShortcutService.IsDesktopItem(extensionlessItem) &&
               ShortcutService.IsDesktopItem(desktopFolder),
            "An extensionless Desktop file or Desktop folder was rejected.");

        var classified = catalog.CreateReference(userItem);
        secondFolder.Shortcuts.Add(classified);
        var visibility = new DesktopNativeVisibilityService();
        Assert(visibility.PrepareHideAssignedItem(classified) &&
               classified.NativeVisibilityManaged &&
               (File.GetAttributes(userItem) & FileAttributes.Hidden) == 0,
            "Native visibility ownership was not recorded before changing Windows state.");
        Assert(visibility.ApplyPreparedHideAssignedItem(classified),
            "Assigned Desktop item could not be suppressed natively.");
        Assert(File.Exists(userItem), "Metadata-only classification moved or deleted the real Desktop item.");
        Assert((File.GetAttributes(userItem) & FileAttributes.Hidden) != 0 &&
               classified.NativeVisibilityManaged,
            "Assigned item remained duplicated in the native Desktop view.");
        Assert((File.GetAttributes(publicItem) & FileAttributes.Hidden) == 0,
            "An unassigned Desktop item lost its native visibility.");
        Assert(!Directory.Exists(AppPaths.LegacyManagedShortcutsDirectory),
            "Normal classification recreated the legacy managed-storage directory.");

        var identityBeforeRename = classified.DesktopIdentity;
        var renamedItem = Path.Combine(desktopRoot, "OpenAI renamed.url");
        File.Move(userItem, renamedItem);
        Assert(catalog.Reconcile(state), "A Desktop rename did not update organizer metadata.");
        Assert(secondFolder.Shortcuts.Single().LaunchPath == renamedItem &&
               secondFolder.Shortcuts.Single().DesktopIdentity == identityBeforeRename,
            "Stable identity did not preserve classification across a rename.");

        secondFolder.Shortcuts.Remove(classified);
        visibility.ShowUnassignedItem(classified);
        Assert((File.GetAttributes(renamedItem) & FileAttributes.Hidden) == 0 &&
               !classified.NativeVisibilityManaged,
            "Moving an organizer item back to Desktop did not restore native visibility.");
        Assert(!catalog.Reconcile(state) && state.Folders.All(folder => folder.Shortcuts.Count == 0),
            "Unassigned items were re-added to the organizer during reconciliation.");

        var originallyHiddenPath = Path.Combine(desktopRoot, "Already hidden.txt");
        File.WriteAllText(originallyHiddenPath, "hidden");
        File.SetAttributes(originallyHiddenPath, FileAttributes.Hidden);
        var originallyHidden = catalog.CreateReference(originallyHiddenPath);
        Assert(visibility.HideAssignedItem(originallyHidden) && !originallyHidden.NativeVisibilityManaged,
            "The organizer claimed ownership of a pre-existing Hidden attribute.");
        visibility.ShowUnassignedItem(originallyHidden);
        Assert((File.GetAttributes(originallyHiddenPath) & FileAttributes.Hidden) != 0,
            "Unassigning changed an item's original Hidden state.");

        var systemHiddenPath = Path.Combine(desktopRoot, "System hidden item.bin");
        File.WriteAllText(systemHiddenPath, "system-hidden");
        File.SetAttributes(systemHiddenPath, FileAttributes.System | FileAttributes.Hidden);
        var systemHidden = catalog.CreateReference(systemHiddenPath);
        state.Folders[0].Shortcuts.Add(systemHidden);
        Assert(!catalog.Reconcile(state) && state.Folders[0].Shortcuts.Contains(systemHidden),
            "A valid System+Hidden Desktop item was discarded from its explicit classification.");
        Assert(visibility.HideAssignedItem(systemHidden) && !systemHidden.NativeVisibilityManaged,
            "The organizer claimed ownership of a System+Hidden item's original visibility.");
    }

    private static void TestVisibilityOwnershipResetOnPermissionFailure(string commonDesktopRoot)
    {
        var sharedItem = Path.Combine(commonDesktopRoot, "Shared read-only shortcut.lnk");
        File.WriteAllText(sharedItem, "shared");
        var currentUser = WindowsIdentity.GetCurrent().User;
        Assert(currentUser is not null, "Could not resolve the current user SID for the ACL test.");
        var denyWriteAttributes = new FileSystemAccessRule(
            currentUser!,
            FileSystemRights.WriteAttributes,
            AccessControlType.Deny);
        var fileInfo = new FileInfo(sharedItem);
        var security = fileInfo.GetAccessControl();
        security.AddAccessRule(denyWriteAttributes);
        fileInfo.SetAccessControl(security);

        try
        {
            using var catalog = new DesktopCatalogService(watchForChanges: false);
            var item = catalog.CreateReference(sharedItem);
            var visibility = new DesktopNativeVisibilityService();
            var hidden = visibility.HideAssignedItem(item);
            Assert(!hidden, "Hide succeeded despite the denied write-attributes ACL.");
            Assert(!item.NativeVisibilityManaged && item.NativeShellVisibilityRestoreValue is null,
                "The organizer claimed visibility ownership it could not apply.");
            Assert((File.GetAttributes(sharedItem) & FileAttributes.Hidden) == 0,
                "The real shared item changed despite the denied ACL.");
        }
        finally
        {
            var restoredFileInfo = new FileInfo(sharedItem);
            var restored = restoredFileInfo.GetAccessControl();
            restored.RemoveAccessRuleAll(denyWriteAttributes);
            restoredFileInfo.SetAccessControl(restored);
            File.Delete(sharedItem);
        }
    }

    private static void TestLegacyManagedShortcutMigration(string desktopRoot)
    {
        Directory.CreateDirectory(AppPaths.LegacyManagedShortcutsDirectory);
        var managedPath = Path.Combine(AppPaths.LegacyManagedShortcutsDirectory, "Legacy.url");
        File.WriteAllText(managedPath, "[InternetShortcut]\nURL=https://example.com/\n");
        var state = new OrganizerAppState
        {
            SchemaVersion = 2,
            Folders =
            [
                new OrganizerFolderState
                {
                    Shortcuts =
                    [
                        new ShortcutItem
                        {
                            Name = "Legacy",
                            LaunchPath = managedPath,
                            OriginalPath = Path.Combine(desktopRoot, "Legacy.url"),
                            IsManaged = true,
                            WasMovedFromDesktop = true,
                        },
                    ],
                },
            ],
        };

        var transaction = LegacyDesktopMigration.Begin(state);
        new StateStore().Save(state);
        transaction.Commit();
        var migrated = state.Folders[0].Shortcuts[0];
        Assert(state.SchemaVersion == 5 && File.Exists(migrated.LaunchPath),
            "Legacy managed shortcut was not restored to the real Desktop.");
        Assert(AppPaths.IsDirectDesktopItem(migrated.LaunchPath) && !File.Exists(managedPath),
            "Legacy shortcut remained in application-managed storage.");
        Assert(!migrated.IsManaged && !migrated.WasMovedFromDesktop && migrated.OriginalPath is null,
            "Legacy storage flags survived current-schema migration.");

        var rollbackPath = Path.Combine(AppPaths.LegacyManagedShortcutsDirectory, "Rollback.url");
        File.WriteAllText(rollbackPath, "[InternetShortcut]\nURL=https://rollback.example/\n");
        var rollbackItem = new ShortcutItem
        {
            Name = "Rollback",
            LaunchPath = rollbackPath,
            OriginalPath = Path.Combine(desktopRoot, "Rollback.url"),
            IsManaged = true,
            WasMovedFromDesktop = true,
        };
        var rollbackState = new OrganizerAppState
        {
            SchemaVersion = 2,
            Folders = [new OrganizerFolderState { Shortcuts = [rollbackItem] }],
        };
        var rollback = LegacyDesktopMigration.Begin(rollbackState);
        Assert(!File.Exists(rollbackPath) && AppPaths.IsDirectDesktopItem(rollbackItem.LaunchPath),
            "Rollback fixture was not moved into its transactional destination.");
        rollback.Rollback();
        Assert(File.Exists(rollbackPath) && rollbackItem.LaunchPath == rollbackPath && rollbackItem.IsManaged,
            "Failed migration could not restore the legacy file and metadata.");
        File.Delete(rollbackPath);
    }

    private static void TestShellNamespaceDragClassification()
    {
        const string recycleBinPath = "shell:::{645FF040-5081-101B-9F08-00AA002F954E}";
        Assert(DesktopShellItemService.TryGetCatalogEntry(recycleBinPath, out var entry) &&
               entry.DisplayName == "回收站" &&
               ShortcutService.IsDesktopItem(entry.Path),
            "Recycle Bin was not recognized as a supported virtual Desktop item.");

        var result = SHParseDisplayName(recycleBinPath, IntPtr.Zero, out var pidl, 0, out _);
        Assert(result >= 0 && pidl != IntPtr.Zero, "Windows could not create a Recycle Bin PIDL for drag testing.");
        try
        {
            var pidlBytes = ReadPidl(pidl);
            var cida = new byte[14 + pidlBytes.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(1u), 0, cida, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(12u), 0, cida, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(14u), 0, cida, 8, 4);
            Buffer.BlockCopy(pidlBytes, 0, cida, 14, pidlBytes.Length);

            var data = new DataObject();
            data.SetData("Shell IDList Array", new MemoryStream(cida), autoConvert: false);
            var droppedPaths = DesktopShellItemService.ExtractDesktopDropPaths(data);
            Assert(droppedPaths.Count == 1 &&
                   string.Equals(droppedPaths[0], recycleBinPath, StringComparison.OrdinalIgnoreCase),
                "Recycle Bin CFSTR_SHELLIDLIST/CIDA drag data was not decoded.");
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }

        using var catalog = new DesktopCatalogService(watchForChanges: false);
        var recycleBin = catalog.CreateReference(recycleBinPath);
        var state = new OrganizerAppState
        {
            Folders = [new OrganizerFolderState { Shortcuts = [recycleBin] }],
        };
        Assert(!catalog.Reconcile(state) && state.Folders[0].Shortcuts.Count == 1,
            "A classified virtual Desktop item was discarded after native suppression.");
    }

    private static byte[] ReadPidl(IntPtr pidl)
    {
        var length = 0;
        while (true)
        {
            var itemLength = unchecked((ushort)Marshal.ReadInt16(pidl, length));
            length += 2;
            if (itemLength == 0)
            {
                break;
            }

            Assert(itemLength >= 2 && length + itemLength - 2 < 65536,
                "Shell returned an invalid PIDL.");
            length += itemLength - 2;
        }

        var bytes = new byte[length];
        Marshal.Copy(pidl, bytes, 0, length);
        return bytes;
    }

    private static void TestStateRoundTripAndRecovery()
    {
        var store = new StateStore();
        var firstFolderId = Guid.NewGuid();
        var secondFolderId = Guid.NewGuid();
        var state = new OrganizerAppState
        {
            StartWithWindows = true,
            Appearance = new OrganizerAppearanceState
            {
                GlassEnabled = true,
                BackgroundOpacity = 0.71,
                BackgroundTone = OrganizerBackgroundTone.Light,
                MagneticSnapEnabled = true,
            },
            Folders =
            [
                new OrganizerFolderState
                {
                    Id = firstFolderId,
                    Name = "常用",
                    ShowName = true,
                    ShowIconNames = true,
                    IconsOnly = true,
                    IconLayoutMode = OrganizerIconLayoutMode.Small,
                    Left = 120,
                    Top = 90,
                    Width = 444,
                    Height = 340,
                    PreferredMonitorId = @"MONITOR\TEST\PRIMARY",
                    DisplayPlacements =
                    [
                        new OrganizerDisplayPlacementState
                        {
                            MonitorId = @"MONITOR\TEST\PRIMARY",
                            LeftRatio = 0.73,
                            TopRatio = 0.18,
                            WidthRatio = 0.24,
                            HeightRatio = 0.31,
                        },
                    ],
                    Shortcuts =
                    [
                        new ShortcutItem
                        {
                            Name = "测试",
                            LaunchPath = "C:\\Windows\\explorer.exe",
                            AccentIndex = 3,
                            IsSelected = true,
                            NativeVisibilityManaged = true,
                            NativeShellVisibilityRestoreValue = 0,
                        },
                    ],
                },
                new OrganizerFolderState
                {
                    Id = secondFolderId,
                    Name = "创作",
                    ShowName = false,
                    ShowIconNames = false,
                    IconLayoutMode = OrganizerIconLayoutMode.List,
                    Left = 640,
                    Top = 130,
                    Width = 360,
                    Height = 260,
                },
            ],
        };

        store.Save(state);
        var loaded = store.Load();
        Assert(loaded.Folders.Count == 2, "Folder count did not round-trip.");
        Assert(loaded.Folders[0].Id == firstFolderId && loaded.Folders[1].Id == secondFolderId,
            "Stable folder IDs did not round-trip.");
        Assert(loaded.Folders[0].Shortcuts.Count == 1, "Folder shortcut count did not round-trip.");
        Assert(!loaded.Folders[0].Shortcuts[0].IsSelected,
            "Transient marquee selection was incorrectly persisted.");
        Assert(loaded.Folders[0].Shortcuts[0].NativeVisibilityManaged,
            "Selective native-visibility ownership did not round-trip.");
        Assert(loaded.Folders[0].Shortcuts[0].NativeShellVisibilityRestoreValue == 0,
            "Shell icon visibility restore state did not round-trip.");
        Assert(loaded.Folders[0].ShowName && !loaded.Folders[1].ShowName,
            "Independent folder name visibility did not round-trip.");
        Assert(loaded.Folders[0].ShowIconNames && !loaded.Folders[1].ShowIconNames,
            "Independent icon-name visibility did not round-trip.");
        Assert(loaded.Folders[0].IconsOnly && !loaded.Folders[1].IconsOnly,
            "Independent icons-only visibility did not round-trip.");
        Assert(loaded.Folders[0].IconLayoutMode is OrganizerIconLayoutMode.Small &&
               loaded.Folders[1].IconLayoutMode is OrganizerIconLayoutMode.List,
            "Independent fixed icon layout modes did not round-trip.");
        Assert(loaded.Folders[1].Left == 640 && loaded.Folders[1].Width == 360,
            "Independent folder placement did not round-trip.");
        Assert(loaded.Folders[0].PreferredMonitorId == @"MONITOR\TEST\PRIMARY" &&
               loaded.Folders[0].DisplayPlacements.Count == 1 &&
               Math.Abs(loaded.Folders[0].DisplayPlacements[0].LeftRatio - 0.73) < 0.001,
            "Per-monitor placement profile did not round-trip.");
        Assert(loaded.Appearance.GlassEnabled &&
               Math.Abs(loaded.Appearance.BackgroundOpacity - 0.71) < 0.001 &&
               loaded.Appearance.BackgroundTone is OrganizerBackgroundTone.Light &&
               loaded.Appearance.MagneticSnapEnabled,
            "Appearance and magnetic-snap settings did not round-trip.");
        var isolatedDraft = loaded.Appearance.Copy();
        isolatedDraft.BackgroundOpacity = 0;
        isolatedDraft.BackgroundTone = OrganizerBackgroundTone.Dark;
        isolatedDraft.MagneticSnapEnabled = false;
        Assert(Math.Abs(loaded.Appearance.BackgroundOpacity - 0.71) < 0.001 &&
               loaded.Appearance.BackgroundTone is OrganizerBackgroundTone.Light &&
               loaded.Appearance.MagneticSnapEnabled,
            "Editing an appearance draft mutated the committed appearance.");
        Assert(!File.Exists(AppPaths.StateFile + ".tmp"), "Atomic save left a temporary file behind.");

        File.WriteAllText(
            AppPaths.StateFile,
            """
            {
              "SchemaVersion": 2,
              "Appearance": {
                "GlassEnabled": true,
                "BackgroundOpacity": 2,
                "GlassStrength": -4,
                "BackgroundTone": 999,
                "MagneticSnapEnabled": false
              },
              "Folders": [
                {
                  "Name": "边界测试",
                  "IconLayoutMode": 999,
                  "Width": 10,
                  "Height": 20
                }
              ]
            }
            """);
        var normalized = store.Load();
        Assert(Math.Abs(normalized.Appearance.BackgroundOpacity - 1) < 0.001 &&
               normalized.Appearance.BackgroundTone is OrganizerBackgroundTone.Dark,
            "Out-of-range appearance values were not normalized.");
        Assert(normalized.Folders[0].Width == 94 && normalized.Folders[0].Height == 120,
            "Organizer dimensions were not normalized to one Medium icon and the minimum height.");
        Assert(normalized.Folders[0].IconLayoutMode is OrganizerIconLayoutMode.Medium,
            "An invalid icon layout mode was not normalized.");

        normalized.Appearance.BackgroundOpacity = 0;
        normalized.Appearance.BackgroundTone = OrganizerBackgroundTone.Light;
        store.Save(normalized);
        var boundary = store.Load();
        Assert(Math.Abs(boundary.Appearance.BackgroundOpacity) < 0.001 &&
               boundary.Appearance.BackgroundTone is OrganizerBackgroundTone.Light,
            "Fully transparent light appearance did not round-trip.");

        File.WriteAllText(
            AppPaths.StateFile,
            """
            {
              "SchemaVersion": 1,
              "Left": 72,
              "Top": 48,
              "Width": 390,
              "Height": 280,
              "StartWithWindows": true,
              "Shortcuts": [
                {
                  "Name": "旧版项目",
                  "LaunchPath": "C:\\Windows\\explorer.exe"
                }
              ]
            }
            """);
        File.Delete(AppPaths.BackupStateFile);
        var migrated = store.Load();
        Assert(migrated.SchemaVersion == 5 && migrated.Folders.Count == 1,
            "Legacy state did not migrate to one schema-v5 folder.");
        Assert(migrated.Folders[0].Left == 72 && migrated.Folders[0].Shortcuts.Count == 1,
            "Legacy placement or shortcuts were not preserved.");
        Assert(!migrated.Folders[0].ShowName &&
               !migrated.Folders[0].ShowIconNames &&
               !migrated.Folders[0].IconsOnly &&
               migrated.Folders[0].IconLayoutMode is OrganizerIconLayoutMode.Medium &&
               migrated.StartWithWindows,
            "Legacy defaults were not migrated correctly.");
        Assert(migrated.Appearance.GlassEnabled && migrated.Appearance.MagneticSnapEnabled,
            "Legacy state did not receive safe appearance defaults.");

        store.Save(state);
        state.Folders[0].Name = "更新后的常用";
        store.Save(state);
        File.WriteAllText(AppPaths.StateFile, "{ invalid json");
        var restoredFromBackup = store.Load();
        Assert(restoredFromBackup.Folders.Count == 2, "Valid backup was not recovered.");
        store.Save(restoredFromBackup);
        Assert(store.Load().Folders.Count == 2, "Saving after backup recovery corrupted state.");

        var orphan = Path.Combine(AppPaths.LegacyManagedShortcutsDirectory, "Recovered.url");
        Directory.CreateDirectory(AppPaths.LegacyManagedShortcutsDirectory);
        File.WriteAllText(orphan, "[InternetShortcut]\nURL=https://example.com/\n");
        File.WriteAllText(AppPaths.StateFile, "{ invalid json");
        File.WriteAllText(AppPaths.BackupStateFile, "{ invalid json");
        var recovered = store.Load();
        Assert(recovered.Folders.Count == 1 &&
               !recovered.Folders[0].ShowIconNames &&
               !recovered.Folders[0].IconsOnly &&
               recovered.Folders[0].Shortcuts.Any(item =>
                   AppPaths.IsDirectDesktopItem(item.LaunchPath) && File.Exists(item.LaunchPath)) &&
               !File.Exists(orphan),
            "Corrupt state did not recover legacy managed shortcuts to Desktop.");
    }

    private static void TestCombinedSettingsDraftIsolation()
    {
        var draft = new OrganizerSettingsDraft
        {
            Appearance = new OrganizerAppearanceState
            {
                GlassEnabled = true,
                BackgroundOpacity = 0.46,
                BackgroundTone = OrganizerBackgroundTone.Light,
                MagneticSnapEnabled = true,
            },
            ShowFolderName = true,
            ShowIconNames = false,
            IconsOnly = true,
            IconLayoutMode = OrganizerIconLayoutMode.List,
            StartWithWindows = true,
        };
        var copy = draft.Copy();
        copy.Appearance.BackgroundOpacity = 0.9;

        Assert(Math.Abs(draft.Appearance.BackgroundOpacity - 0.46) < 0.001,
            "Copying a combined settings draft shared its appearance instance.");
        Assert(copy.ShowFolderName &&
               !copy.ShowIconNames &&
               copy.IconsOnly &&
               copy.IconLayoutMode is OrganizerIconLayoutMode.List &&
               copy.StartWithWindows,
            "Copying a combined settings draft lost current-organizer display flags.");
    }

    private static void TestFixedLayoutGeometry()
    {
        AssertClose(OrganizerLayoutMetrics.GetMinimumWidth(OrganizerIconLayoutMode.Large), 114,
            "Large minimum width does not fit exactly one tile and its padding.");
        AssertClose(OrganizerLayoutMetrics.GetMinimumWidth(OrganizerIconLayoutMode.Medium), 94,
            "Medium minimum width does not fit exactly one tile and its padding.");
        AssertClose(OrganizerLayoutMetrics.GetMinimumWidth(OrganizerIconLayoutMode.Small), 76,
            "Small minimum width does not fit exactly one tile and its padding.");
        AssertClose(OrganizerLayoutMetrics.GetMinimumWidth(OrganizerIconLayoutMode.List), 76,
            "List minimum width does not preserve one usable icon row.");

        var panel = new AdaptiveIconPanel
        {
            ShowLabels = true,
            LayoutMode = OrganizerIconLayoutMode.Large,
        };
        for (var index = 0; index < 12; index++)
        {
            panel.Children.Add(new Button());
        }

        ArrangePanel(panel, 444, 340);
        AssertChildrenHaveSize(panel, 86, 98);
        Assert(GetDistinctColumnCount(panel) == 4, "Large layout did not form four fixed columns at 444 DIP.");
        AssertClose(VisualTreeHelper.GetOffset(panel.Children[0]).X, 14,
            "Large layout did not begin at its fixed left padding.");
        Assert(panel.AreLabelsVisible, "Explicit icon-name visibility was not honored.");

        ArrangePanel(panel, 360, 340);
        AssertChildrenHaveSize(panel, 86, 98);
        Assert(GetDistinctColumnCount(panel) == 3,
            "Resizing should reflow large icons without scaling them.");

        panel.LayoutMode = OrganizerIconLayoutMode.Medium;
        ArrangePanel(panel, 360, 340);
        AssertChildrenHaveSize(panel, 70, 84);
        AssertClose(VisualTreeHelper.GetOffset(panel.Children[0]).X, 12,
            "Medium layout was centered instead of left aligned.");
        panel.Measure(new Size(360, double.PositiveInfinity));
        AssertClose(panel.DesiredSize.Height, 296,
            "Medium layout did not expose its full vertical scroll extent.");

        panel.LayoutMode = OrganizerIconLayoutMode.Small;
        ArrangePanel(panel, 360, 340);
        AssertChildrenHaveSize(panel, 52, 64);

        panel.ShowLabels = false;
        panel.LayoutMode = OrganizerIconLayoutMode.List;
        panel.Measure(new Size(360, double.PositiveInfinity));
        AssertClose(panel.DesiredSize.Height, 570,
            "List layout did not expose its full vertical scroll extent.");
        ArrangePanel(panel, 360, 600);
        AssertChildrenHaveSize(panel, 336, 40);
        Assert(GetDistinctColumnCount(panel) == 1, "List layout must stay in one column.");
        Assert(panel.AreLabelsVisible, "List layout must always expose shortcut names.");

        panel.SuppressLabels = true;
        ArrangePanel(panel, 360, 600);
        Assert(!panel.AreLabelsVisible, "Icons-only mode did not suppress list labels.");
    }

    private static void ArrangePanel(AdaptiveIconPanel panel, double width, double height)
    {
        panel.Measure(new Size(width, height));
        panel.Arrange(new Rect(0, 0, width, height));
    }

    private static int GetDistinctColumnCount(AdaptiveIconPanel panel) =>
        panel.Children.Cast<UIElement>()
            .Select(child => Math.Round(VisualTreeHelper.GetOffset(child).X, 3))
            .Distinct()
            .Count();

    private static void AssertChildrenHaveSize(AdaptiveIconPanel panel, double width, double height)
    {
        foreach (UIElement child in panel.Children)
        {
            AssertClose(child.RenderSize.Width, width, "A fixed layout changed tile width.");
            AssertClose(child.RenderSize.Height, height, "A fixed layout changed tile height.");
        }
    }

    private static void TestMagneticSnapGeometry()
    {
        var target = new Rect(400, 100, 120, 80);

        var snappedLeft = MagneticSnapService.Snap(
            new Rect(277, 103, 100, 80),
            [target]);
        AssertClose(snappedLeft.Bounds.Left, 290, "Left-side movement did not preserve the 10px gap.");
        AssertClose(snappedLeft.Bounds.Top, 100, "Movement did not align the nearby top edge.");
        AssertClose(snappedLeft.Bounds.Width, 100, "Position snapping changed width.");
        AssertClose(snappedLeft.Bounds.Height, 80, "Position snapping changed height.");
        Assert(snappedLeft.SnappedX && snappedLeft.SnappedY,
            "Position snapping did not report both aligned axes.");

        var snappedBelow = MagneticSnapService.Snap(
            new Rect(407, 203, 120, 80),
            [target]);
        AssertClose(snappedBelow.Bounds.Left, 400, "Below movement did not align left edges.");
        AssertClose(snappedBelow.Bounds.Top, 190, "Below movement did not preserve the 10px gap.");

        var rightEdges = MagneticSnapService.Snap(
            new Rect(382, 207, 145, 70),
            [target]);
        AssertClose(rightEdges.Bounds.Left, 375, "Movement did not align nearby right edges.");

        var outsideThreshold = MagneticSnapService.Snap(
            new Rect(271, 300, 100, 80),
            [target]);
        AssertClose(outsideThreshold.Bounds.Left, 271, "A 19px displacement must not snap.");
        Assert(!outsideThreshold.SnappedX, "Position snapping engaged beyond its threshold.");

        var distant = new Rect(1000, 900, 120, 80);
        var unchanged = MagneticSnapService.Snap(
            new Rect(100, 100, 100, 80),
            [distant]);
        AssertClose(unchanged.Bounds.Left, 100, "A distant block caused horizontal attraction.");
        AssertClose(unchanged.Bounds.Top, 100, "A distant block caused vertical attraction.");
        Assert(!unchanged.SnappedX && !unchanged.SnappedY, "A distant block must not engage snapping.");

        var unclamped = MagneticSnapService.Snap(
            new Rect(-123, 100, 100, 80),
            [new Rect(0, 100, 120, 80)]);
        AssertClose(unclamped.Bounds.Left, -110, "Position snapping unexpectedly clamped to a work area.");
        AssertClose(unclamped.Bounds.Width, 100, "Unclamped position snapping changed width.");

        var lowerBounds = new Rect(400, 190, 116, 147);
        var widthSnap = MagneticSnapService.SnapSizeToNearbyNeighbor(lowerBounds, [target]);
        Assert(widthSnap.SnappedWidth && !widthSnap.SnappedHeight,
            "Width-only release did not preserve independent axis matching.");
        AssertClose(widthSnap.Size.Width, 120, "Width did not match the upper neighbor.");
        AssertClose(widthSnap.Size.Height, 147, "Width-only release changed height.");

        var heightSnap = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 190, 145, 87),
            [target]);
        Assert(!heightSnap.SnappedWidth && heightSnap.SnappedHeight,
            "Height-only release did not preserve independent axis matching.");
        AssertClose(heightSnap.Size.Width, 145, "Height-only release changed width.");
        AssertClose(heightSnap.Size.Height, 80, "Height did not match the upper neighbor.");

        var bothSnap = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 190, 110, 90),
            [target]);
        Assert(bothSnap.SnappedWidth && bothSnap.SnappedHeight,
            "Both dimensions did not snap at the release threshold.");
        AssertClose(bothSnap.Size.Width, 120, "Combined release did not match width.");
        AssertClose(bothSnap.Size.Height, 80, "Combined release did not match height.");

        var outsideSizeThreshold = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 190, 109.5, 90.5),
            [target]);
        Assert(!outsideSizeThreshold.Snapped, "Size snapping engaged beyond the release threshold.");
        AssertClose(outsideSizeThreshold.Size.Width, 109.5, "An unsnapped release changed width.");
        AssertClose(outsideSizeThreshold.Size.Height, 90.5, "An unsnapped release changed height.");

        var lowerTarget = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 100, 116, 163),
            [new Rect(400, 190, 120, 80)]);
        Assert(!lowerTarget.Snapped, "A lower organizer incorrectly acted as the upper width target.");

        var horizontallyMisaligned = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(430, 190, 116, 163),
            [target]);
        Assert(!horizontallyMisaligned.Snapped,
            "A horizontally misaligned upper organizer incorrectly attracted width.");

        var leftNeighbor = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 100, 116, 87),
            [new Rect(270, 103, 120, 80)]);
        Assert(leftNeighbor.SnappedWidth && leftNeighbor.SnappedHeight,
            "A nearby left organizer did not provide width and height release snapping.");
        AssertClose(leftNeighbor.Size.Width, 120, "Left-neighbor release did not match width.");
        AssertClose(leftNeighbor.Size.Height, 80, "Left-neighbor release did not match height.");

        var rightNeighbor = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 100, 116, 87),
            [new Rect(526, 102, 120, 80)]);
        Assert(rightNeighbor.SnappedWidth && rightNeighbor.SnappedHeight,
            "A nearby right organizer did not provide width and height release snapping.");
        AssertClose(rightNeighbor.Size.Width, 120, "Right-neighbor release did not match width.");
        AssertClose(rightNeighbor.Size.Height, 80, "Right-neighbor release did not match height.");

        var rightNeighborWithSmallOverlap = MagneticSnapService.SnapSizeToNearbyNeighbor(
            new Rect(400, 100, 130, 87),
            [new Rect(526, 102, 120, 80)]);
        Assert(rightNeighborWithSmallOverlap.SnappedWidth && rightNeighborWithSmallOverlap.SnappedHeight,
            "A small right-edge overshoot incorrectly discarded the right neighbor.");
    }

    private static void TestDisplayPlacementMapping()
    {
        var sourceWorkArea = new DisplayPlacementService.PhysicalRect(0, 0, 1920, 1040);
        var sourceBounds = new DisplayPlacementService.PhysicalRect(122, 72, 602, 412);
        var placement = DisplayPlacementService.CaptureBounds(sourceWorkArea, sourceBounds);
        var sameDisplay = DisplayPlacementService.RestoreBounds(
            sourceWorkArea,
            placement,
            monitorScale: 1,
            minimumWidthDip: 94,
            minimumHeightDip: 120);
        Assert(sameDisplay == sourceBounds,
            "Capturing and restoring on the same display changed organizer bounds.");

        var largerWorkArea = new DisplayPlacementService.PhysicalRect(1920, -120, 4480, 1280);
        var adapted = DisplayPlacementService.RestoreBounds(
            largerWorkArea,
            placement,
            monitorScale: 1,
            minimumWidthDip: 94,
            minimumHeightDip: 120);
        var recaptured = DisplayPlacementService.CaptureBounds(largerWorkArea, adapted);
        Assert(Math.Abs(recaptured.LeftRatio - placement.LeftRatio) < 0.002 &&
               Math.Abs(recaptured.TopRatio - placement.TopRatio) < 0.002 &&
               Math.Abs(recaptured.WidthRatio - placement.WidthRatio) < 0.002 &&
               Math.Abs(recaptured.HeightRatio - placement.HeightRatio) < 0.002,
            "Resolution adaptation did not preserve the organizer's proportional layout.");
        Assert(adapted.Left >= largerWorkArea.Left && adapted.Top >= largerWorkArea.Top &&
               adapted.Right <= largerWorkArea.Right && adapted.Bottom <= largerWorkArea.Bottom,
            "Adapted organizer bounds escaped the target monitor work area.");
    }

    private static void AssertChildrenFit(AdaptiveIconPanel panel, double width, double height)
    {
        var rectangles = panel.Children.Cast<UIElement>()
            .Select(child =>
            {
                var offset = VisualTreeHelper.GetOffset(child);
                return new Rect(new Point(offset.X, offset.Y), child.RenderSize);
            })
            .ToArray();

        Assert(rectangles.All(rect => rect.Left >= 0 && rect.Top >= 0 && rect.Right <= width && rect.Bottom <= height),
            "A shortcut is outside the minimum organizer bounds.");

        for (var first = 0; first < rectangles.Length; first++)
        {
            for (var second = first + 1; second < rectangles.Length; second++)
            {
                Assert(!rectangles[first].IntersectsWith(rectangles[second]),
                    $"Shortcut rectangles {first} and {second} overlap.");
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertClose(double actual, double expected, string message)
    {
        if (Math.Abs(actual - expected) > 0.001)
        {
            throw new InvalidOperationException($"{message} Expected {expected}, got {actual}.");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string name,
        IntPtr bindingContext,
        out IntPtr pidl,
        uint attributesIn,
        out uint attributesOut);
}
