using System.Runtime.InteropServices;
using System.Security;
using YitDesktopFold.Native.Models;

namespace YitDesktopFold.Native.Services;

/// <summary>
/// Selectively suppresses only filesystem items assigned to organizer blocks.
/// The item stays in the real Desktop directory; its original Hidden state is
/// preserved by tracking whether this application added the attribute.
/// </summary>
public sealed class DesktopNativeVisibilityService
{
    private const uint ShcneAttributes = 0x00000800;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfFlushNoWait = 0x2000;

    // Nothing in Explorer is changed until all new claims are durable.
    internal int Synchronize(IEnumerable<ShortcutItem> items, Action checkpoint, bool metadataChanged)
    {
        var prepared = new List<(ShortcutItem Item, bool NewClaim)>();
        var failed = 0;
        foreach (var item in items)
        {
            var wasManaged = item.NativeVisibilityManaged;
            try
            {
                if (PrepareHideAssignedItem(item))
                {
                    prepared.Add((item, !wasManaged && item.NativeVisibilityManaged));
                    continue;
                }
            }
            catch (Exception e) when (IsAccessFailure(e)) { }
            failed++;
        }

        try
        {
            if (metadataChanged || prepared.Any(p => p.NewClaim))
            {
                checkpoint();
            }
        }
        catch
        {
            foreach (var (item, newClaim) in prepared)
            {
                if (newClaim) ReleaseClaim(item);
            }
            throw;
        }

        var changed = false;
        foreach (var (item, newClaim) in prepared)
        {
            try
            {
                if (ApplyPreparedHideAssignedItem(item)) continue;
            }
            catch (Exception e) when (IsAccessFailure(e)) { }

            failed++;
            if (newClaim)
            {
                ReleaseClaim(item);
                changed = true;
            }
        }
        if (changed) checkpoint();
        return failed;
    }

    private static void ReleaseClaim(ShortcutItem item)
    {
        item.NativeVisibilityManaged = false;
        item.NativeShellVisibilityRestoreValue = null;
    }

    internal static bool IsAccessFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or SecurityException;

    public bool HideAssignedItem(ShortcutItem item)
    {
        if (!PrepareHideAssignedItem(item))
        {
            return false;
        }

        try
        {
            var hidden = ApplyPreparedHideAssignedItem(item);
            if (!hidden)
            {
                item.NativeVisibilityManaged = false;
                item.NativeShellVisibilityRestoreValue = null;
            }

            return hidden;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // The real item was never changed (e.g. a shared Public Desktop
            // shortcut whose ACL denies write-attributes). Never claim
            // ownership of a visibility state that belongs to the user.
            item.NativeVisibilityManaged = false;
            item.NativeShellVisibilityRestoreValue = null;
            return false;
        }
    }

    public bool PrepareHideAssignedItem(ShortcutItem item)
    {
        if (DesktopShellItemService.IsShellNamespacePath(item.LaunchPath))
        {
            return DesktopShellItemService.PrepareHideAssignedItem(item);
        }

        using var handle = DesktopItemIdentityService.OpenVerified(item.LaunchPath, item.DesktopIdentity, writable: false);
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.Hidden) != 0)
        {
            return true;
        }

        item.NativeVisibilityManaged = true;
        return true;
    }

    public bool ApplyPreparedHideAssignedItem(ShortcutItem item)
    {
        if (DesktopShellItemService.IsShellNamespacePath(item.LaunchPath))
        {
            return DesktopShellItemService.ApplyPreparedHideAssignedItem(item);
        }

        if (!item.NativeVisibilityManaged) return true;
        using var handle = DesktopItemIdentityService.OpenVerified(item.LaunchPath, item.DesktopIdentity, writable: true);
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.Hidden) == 0)
        {
            File.SetAttributes(handle, attributes | FileAttributes.Hidden);
            NotifyShellAttributesChanged(item.LaunchPath);
        }

        return true;
    }

    public void ShowUnassignedItem(ShortcutItem item)
    {
        if (DesktopShellItemService.IsShellNamespacePath(item.LaunchPath))
        {
            DesktopShellItemService.ShowUnassignedItem(item);
            return;
        }

        if (!item.NativeVisibilityManaged)
        {
            return;
        }

        using var handle = DesktopItemIdentityService.OpenVerified(item.LaunchPath, item.DesktopIdentity, writable: true);
        var attributes = File.GetAttributes(handle);
        if ((attributes & FileAttributes.Hidden) != 0)
        {
            File.SetAttributes(handle, attributes & ~FileAttributes.Hidden);
            NotifyShellAttributesChanged(item.LaunchPath);
        }
        ReleaseClaim(item);
    }

    private static void NotifyShellAttributesChanged(string path) =>
        SHChangeNotify(ShcneAttributes, ShcnfPathW | ShcnfFlushNoWait, path, IntPtr.Zero);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(
        uint eventId,
        uint flags,
        [MarshalAs(UnmanagedType.LPWStr)] string item1,
        IntPtr item2);
}
