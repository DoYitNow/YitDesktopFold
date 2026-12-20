using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using YitDesktopFold.Native.Models;

namespace YitDesktopFold.Native.Services;

public sealed class StateStore
{
    public OrganizerAppState Load()
    {
        try
        {
            AppPaths.EnsureCreated();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Keep the organizer usable for this session even if policy or a
            // transient profile issue makes its data directory unavailable.
            return new OrganizerAppState
            {
                Folders = [new OrganizerFolderState()],
            };
        }

        var state = TryLoad(AppPaths.StateFile);
        if (state is not null)
        {
            return FinalizeLoadedState(state);
        }

        state = TryLoad(AppPaths.BackupStateFile);
        if (state is not null)
        {
            BackupCorruptState();
            TryRestorePrimaryFromBackup();
            return FinalizeLoadedState(state);
        }

        BackupCorruptState();
        return FinalizeLoadedState(new OrganizerAppState
        {
            Folders =
            [
                new OrganizerFolderState
                {
                    Shortcuts = RecoverManagedShortcuts(),
                },
            ],
        });
    }

    public void Save(OrganizerAppState state)
    {
        AppPaths.EnsureCreated();
        state.SchemaVersion = 5;
        var temporaryPath = AppPaths.StateFile + ".tmp";
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, StateJsonContext.Default.OrganizerAppState);
        }

        if (File.Exists(AppPaths.StateFile))
        {
            File.Replace(temporaryPath, AppPaths.StateFile, AppPaths.BackupStateFile);
        }
        else
        {
            File.Move(temporaryPath, AppPaths.StateFile);
        }
    }

    private static JsonDocument ReadDocument(string path)
    {
        using var stream = File.OpenRead(path);
        // Keep BOM-based UTF-16/32 detection for older, externally edited files.
        var first = stream.ReadByte();
        stream.Position = 0;
        if (first is 0 or 0xFF or 0xFE)
        {
            using var reader = new StreamReader(stream);
            return JsonDocument.Parse(reader.ReadToEnd());
        }
        return JsonDocument.Parse(stream);
    }

    private static OrganizerAppState? TryLoad(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = ReadDocument(path);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var isMultiFolderState = document.RootElement
                .EnumerateObject()
                .Any(property => string.Equals(property.Name, "Folders", StringComparison.OrdinalIgnoreCase));

            if (isMultiFolderState)
            {
                var state = document.RootElement.Deserialize(StateJsonContext.Default.OrganizerAppState);
                if (state?.Folders is not { Count: > 0 } ||
                    state.Folders.Any(folder => folder is null ||
                        folder.Shortcuts?.Any(item => item is null) == true ||
                        folder.DisplayPlacements?.Any(item => item is null) == true ||
                        folder.Layouts?.Values.Any(item => item is null) == true))
                {
                    return null;
                }
                return state;
            }

            var legacy = document.RootElement.Deserialize(StateJsonContext.Default.LegacyOrganizerState);
            if (legacy is null || legacy.Shortcuts?.Any(item => item is null) == true ||
                !document.RootElement.EnumerateObject().Any(property =>
                    property.Name.Equals("Shortcuts", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("Left", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("Width", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return new OrganizerAppState
            {
                SchemaVersion = 1,
                StartWithWindows = legacy.StartWithWindows,
                Folders =
                [
                    new OrganizerFolderState
                    {
                        Name = "文件夹 1",
                        Left = legacy.Left,
                        Top = legacy.Top,
                        Width = legacy.Width,
                        Height = legacy.Height,
                        Shortcuts = legacy.Shortcuts ?? [],
                    },
                ],
            };
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (SecurityException)
        {
            return null;
        }
    }

    private OrganizerAppState FinalizeLoadedState(OrganizerAppState state)
    {
        var requiresMigration = LegacyDesktopMigration.RequiresMigration(state);
        state = Normalize(state);
        if (!requiresMigration)
        {
            return state;
        }

        var transaction = LegacyDesktopMigration.Begin(state);
        try
        {
            Save(state);
            transaction.Commit();
            return state;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static OrganizerAppState Normalize(OrganizerAppState state)
    {
        state.SchemaVersion = 5;
        state.Folders ??= [];
        state.Appearance ??= new OrganizerAppearanceState();
        state.Appearance.BackgroundOpacity = Math.Clamp(
            double.IsFinite(state.Appearance.BackgroundOpacity)
                ? state.Appearance.BackgroundOpacity
                : new OrganizerAppearanceState().BackgroundOpacity,
            0,
            1);
        if (!Enum.IsDefined(state.Appearance.BackgroundTone))
        {
            state.Appearance.BackgroundTone = OrganizerBackgroundTone.Dark;
        }
        var folderIds = new HashSet<Guid>();

        foreach (var folder in state.Folders)
        {
            if (folder.Id == Guid.Empty || !folderIds.Add(folder.Id))
            {
                do
                {
                    folder.Id = Guid.NewGuid();
                }
                while (!folderIds.Add(folder.Id));
            }

            folder.Name = string.IsNullOrWhiteSpace(folder.Name) ? "未命名文件夹" : folder.Name.Trim();
            if (!Enum.IsDefined(folder.IconLayoutMode))
            {
                folder.IconLayoutMode = OrganizerIconLayoutMode.Medium;
            }
            folder.Width = Math.Max(
                OrganizerLayoutMetrics.GetMinimumWidth(folder.IconLayoutMode),
                folder.Width);
            folder.Height = Math.Max(120, folder.Height);
            folder.PreferredMonitorId = string.IsNullOrWhiteSpace(folder.PreferredMonitorId)
                ? null
                : folder.PreferredMonitorId.Trim();
            folder.DisplayPlacements ??= [];
            folder.DisplayPlacements = folder.DisplayPlacements
                .Where(placement => !string.IsNullOrWhiteSpace(placement.MonitorId))
                .GroupBy(placement => placement.MonitorId.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => NormalizePlacement(group.Last()))
                .ToList();
            folder.Layouts = (folder.Layouts ?? [])
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value.MonitorId))
                .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => NormalizePlacement(group.Last().Value),
                    StringComparer.OrdinalIgnoreCase);
            folder.Shortcuts ??= [];
        }

        return state;
    }

    private static OrganizerDisplayPlacementState NormalizePlacement(
        OrganizerDisplayPlacementState placement) => new()
    {
        MonitorId = placement.MonitorId.Trim(),
        LeftRatio = NormalizeRatio(placement.LeftRatio),
        TopRatio = NormalizeRatio(placement.TopRatio),
        WidthRatio = NormalizeRatio(placement.WidthRatio, 0.00001),
        HeightRatio = NormalizeRatio(placement.HeightRatio, 0.00001),
    };

    private static double NormalizeRatio(double value, double minimum = 0) =>
        Math.Clamp(double.IsFinite(value) ? value : minimum, minimum, 1);

    private static void BackupCorruptState()
    {
        if (!File.Exists(AppPaths.StateFile))
        {
            return;
        }

        var corruptPath = Path.Combine(
            AppPaths.RootDirectory,
            $"state.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}.json");

        try
        {
            File.Copy(AppPaths.StateFile, corruptPath, overwrite: false);
        }
        catch (IOException)
        {
            // Recovery still proceeds from the backup or managed shortcut directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Recovery still proceeds from the backup or managed shortcut directory.
        }
        catch (SecurityException)
        {
            // Recovery still proceeds from the backup or managed shortcut directory.
        }
    }

    private static void TryRestorePrimaryFromBackup()
    {
        try
        {
            File.Copy(AppPaths.BackupStateFile, AppPaths.StateFile, overwrite: true);
        }
        catch (IOException)
        {
            // The in-memory backup is still usable for this session.
        }
        catch (UnauthorizedAccessException)
        {
            // The in-memory backup is still usable for this session.
        }
        catch (SecurityException)
        {
            // The in-memory backup is still usable for this session.
        }
    }

    private static List<ShortcutItem> RecoverManagedShortcuts()
    {
        try
        {
            if (!Directory.Exists(AppPaths.LegacyManagedShortcutsDirectory))
            {
                return [];
            }

            return Directory.EnumerateFiles(AppPaths.LegacyManagedShortcutsDirectory)
                .Where(ShortcutService.IsSupportedPath)
                .Select((path, index) => new ShortcutItem
                {
                    Name = Path.GetFileNameWithoutExtension(path),
                    LaunchPath = path,
                    IsManaged = true,
                    AccentIndex = index,
                })
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    internal sealed class LegacyOrganizerState
    {
        public double? Left { get; set; }

        public double? Top { get; set; }

        public double Width { get; set; } = 444;

        public double Height { get; set; } = 340;

        public bool StartWithWindows { get; set; }

        public List<ShortcutItem>? Shortcuts { get; set; }
    }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(OrganizerAppState))]
[JsonSerializable(typeof(StateStore.LegacyOrganizerState))]
internal partial class StateJsonContext : JsonSerializerContext { }
