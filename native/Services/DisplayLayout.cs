using YitDesktopFold.Native.Models;
using static YitDesktopFold.Native.Services.DisplayPlacementService;

namespace YitDesktopFold.Native.Services;

/// <summary>One immutable display snapshot shared by all organizer windows.</summary>
internal sealed class DisplayLayout
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly MonitorDescriptor[] _monitors;
    internal string Key { get; }
    internal bool Available => _monitors.Length > 0;
    internal bool SameGeometry(DisplayLayout other) => _monitors.SequenceEqual(other._monitors);

    internal DisplayLayout(IReadOnlyList<MonitorDescriptor> monitors)
    {
        _monitors = monitors.Where(m => m.WorkArea.Width > 0 && m.WorkArea.Height > 0)
            .Select(m => monitors.Count(n => Ids.Equals(m.Id, n.Id)) > 1 ? m with { Id = m.InterfacePath } : m)
            .OrderByDescending(m => m.Primary).ThenBy(m => m.Id, Ids).ToArray();
        // Coordinates, resolution, primary flag and scaling are deliberately
        // absent. A topology follows the physical screens when they move.
        Key = string.Join("|", _monitors.Select(m => m.Id).OrderBy(id => id, Ids));
    }

    private static string? Model(string? id)
    {
        if (id is null) return null;
        var parts = id.Split('\\', '#', ':');
        if (id.StartsWith(@"MONITOR\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("EDID:", StringComparison.OrdinalIgnoreCase)) return parts[1];
        return id.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase) ? parts[4] : null;
    }

    private MonitorDescriptor? Match(string? id) =>
        _monitors.FirstOrDefault(m => Ids.Equals(m.Id, id) ||
            Ids.Equals(m.LegacyId, id) || Ids.Equals(m.InterfacePath, id));

    private MonitorDescriptor? UniqueModel(string? id)
    {
        var model = Model(id);
        if (model is null) return null;
        var matches = _monitors.Where(m => Ids.Equals(Model(m.LegacyId), model)).ToArray();
        if (matches.Length != 1) return null;
        // Different usable serials are distinct monitors, even of the same model.
        if (id!.StartsWith("EDID:", StringComparison.OrdinalIgnoreCase) &&
            matches[0].Id.StartsWith("EDID:", StringComparison.OrdinalIgnoreCase) &&
            !Ids.Equals(matches[0].Id, id)) return null;
        return matches[0];
    }

    private bool EquivalentTopology(string key)
    {
        var ids = key.Split('|');
        return ids.Length == _monitors.Length && ids.Select(id => Match(id) ?? UniqueModel(id))
            .OfType<MonitorDescriptor>().Distinct().Count() == _monitors.Length;
    }

    internal sealed record Target(MonitorDescriptor Monitor, OrganizerDisplayPlacementState Profile, bool Exact);

    internal Target? Resolve(OrganizerFolderState folder)
    {
        if (!Available) return null;
        if (folder.Layouts.TryGetValue(Key, out var layout) && Match(layout.MonitorId) is { } screen)
            return new Target(screen, layout, true);

        var profiles = folder.DisplayPlacements;
        var preferred = profiles.FirstOrDefault(p => Ids.Equals(p.MonitorId, folder.PreferredMonitorId));
        // A dock can change an interface instance without changing the screen.
        // Only reuse a single unambiguous historical combination.
        var similar = folder.Layouts.Where(p => EquivalentTopology(p.Key)).Take(2).ToArray();
        if (similar.Length == 1)
        {
            var prior = similar[0].Value;
            if ((Match(prior.MonitorId) ?? UniqueModel(prior.MonitorId)) is { } previous)
                return new Target(previous, prior, false);
        }
        if (preferred is not null && Match(preferred.MonitorId) is { } preferredScreen)
            return new Target(preferredScreen, preferred, false);
        if (preferred is not null && UniqueModel(preferred.MonitorId) is { } reconnected &&
            !profiles.Any(p => Match(p.MonitorId) == reconnected))
            return new Target(reconnected, preferred, false);

        foreach (var monitor in _monitors)
        {
            var profile = profiles.FirstOrDefault(p => Ids.Equals(p.MonitorId, monitor.Id)) ??
                          profiles.FirstOrDefault(p => Match(p.MonitorId) == monitor);
            if (profile is not null) return new Target(monitor, profile, false);
        }

        // Older states only had a port-specific MONITOR\model\...\index.
        // Never guess between multiple same-model screens or profiles.
        foreach (var monitor in _monitors)
        {
            var candidates = profiles.Where(p => UniqueModel(p.MonitorId) == monitor).ToArray();
            if (candidates.Length == 1) return new Target(monitor, candidates[0], false);
        }

        var projected = preferred ?? profiles.FirstOrDefault();
        return projected is null ? null : new Target(_monitors[0], projected, false);
    }

    // Migrate only known ratios. Never turn a fallback projection into an
    // authoritative placement by reading Windows' temporary coordinates.
    internal void RememberKnown(IEnumerable<OrganizerFolderState> folders)
    {
        foreach (var folder in folders)
        {
            if (Resolve(folder) is { Exact: false } target && Match(target.Profile.MonitorId) is not null)
                folder.Layouts.TryAdd(Key, Copy(target.Profile, target.Monitor.Id));
        }
    }

    // Snapshot the whole group on an explicit edit, including temporary
    // projections of other blocks. Keep their original monitor profiles intact.
    internal bool Commit(OrganizerFolderState folder, IntPtr handle, PhysicalRect rect,
        IEnumerable<OrganizerFolderState> folders)
    {
        var monitor = _monitors.FirstOrDefault(m => m.Handle == handle);
        if (monitor is null || rect.Width <= 0 || rect.Height <= 0) return false;
        var blocks = folders as IReadOnlyList<OrganizerFolderState> ?? folders.ToList();
        Dictionary<Guid, PhysicalRect>? projected = null;
        foreach (var other in blocks)
        {
            if (other == folder || other.Layouts.ContainsKey(Key) || Resolve(other) is not { } target) continue;
            if (Match(target.Profile.MonitorId) is not null)
            {
                other.Layouts[Key] = Copy(target.Profile, target.Monitor.Id);
            }
            else
            {
                projected ??= Plan(blocks);
                var temp = CaptureBounds(target.Monitor.WorkArea, projected[other.Id], target.Monitor.Scale);
                temp.MonitorId = target.Monitor.Id;
                other.Layouts[Key] = temp;
            }
        }

        var profile = CaptureBounds(monitor.WorkArea, rect, monitor.Scale);
        profile.MonitorId = monitor.Id;
        folder.DisplayPlacements.RemoveAll(p => Ids.Equals(p.MonitorId, monitor.Id));
        folder.DisplayPlacements.Add(profile);
        folder.Layouts[Key] = Copy(profile, monitor.Id);
        folder.PreferredMonitorId = monitor.Id;
        return true;
    }

    private static OrganizerDisplayPlacementState Copy(OrganizerDisplayPlacementState p, string id) => new()
    {
        MonitorId = id, LeftRatio = p.LeftRatio, TopRatio = p.TopRatio,
        WidthRatio = p.WidthRatio, HeightRatio = p.HeightRatio,
    };

    internal Dictionary<Guid, PhysicalRect> Plan(IEnumerable<OrganizerFolderState> folders)
    {
        var result = new Dictionary<Guid, PhysicalRect>();
        var targets = folders.Select(f => (Folder: f, Target: Resolve(f)))
            .Where(pair => pair.Target is not null)
            .OrderByDescending(pair => pair.Target!.Exact)
            .ThenByDescending(pair => Match(pair.Target!.Profile.MonitorId) is not null);
        foreach (var (folder, target) in targets)
        {
            var monitor = target!.Monitor;
            var bounds = RestoreBounds(monitor.WorkArea, target.Profile, monitor.Scale,
                OrganizerLayoutMetrics.GetMinimumWidth(folder.IconLayoutMode), 120);
            // Existing placements win. Only displace blocks that were projected
            // from another screen or expanded by a new minimum size.
            if (!target.Exact ||
                bounds.Width > Math.Round(monitor.WorkArea.Width * target.Profile.WidthRatio) ||
                bounds.Height > Math.Round(monitor.WorkArea.Height * target.Profile.HeightRatio))
            {
                bounds = AvoidOverlap(bounds, monitor, result.Values);
            }
            result[folder.Id] = bounds;
        }
        return result;
    }

    private static PhysicalRect AvoidOverlap(PhysicalRect desired, MonitorDescriptor monitor,
        IEnumerable<PhysicalRect> placed)
    {
        var area = monitor.WorkArea;
        var margin = (int)Math.Round(WorkAreaService.EdgeGap * monitor.Scale);
        var gap = (int)Math.Round(10 * monitor.Scale);
        var occupied = placed.ToArray();
        bool Free(PhysicalRect r) => !occupied.Any(b =>
            r.Left < b.Right && r.Right > b.Left && r.Top < b.Bottom && r.Bottom > b.Top);
        if (Free(desired)) return desired;
        var xs = occupied.SelectMany(b => new[] { b.Right + gap, b.Left - desired.Width - gap })
            .Append(desired.Left).Append(area.Left + margin).Append(area.Right - margin - desired.Width).Distinct();
        var ys = occupied.SelectMany(b => new[] { b.Bottom + gap, b.Top - desired.Height - gap })
            .Append(desired.Top).Append(area.Top + margin).Append(area.Bottom - margin - desired.Height).Distinct().ToArray();
        return (from x in xs from y in ys
                let r = new PhysicalRect(x, y, x + desired.Width, y + desired.Height)
                where x >= area.Left + margin && y >= area.Top + margin &&
                      r.Right <= area.Right - margin && r.Bottom <= area.Bottom - margin && Free(r)
                orderby Math.Pow(x - desired.Left, 2) + Math.Pow(y - desired.Top, 2)
                select r).FirstOrDefault(desired);
    }
}
