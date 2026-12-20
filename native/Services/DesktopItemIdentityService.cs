using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace YitDesktopFold.Native.Services;

/// <summary>
/// Builds an identity that survives a rename or move within the same volume.
/// A normalized path is retained only as a fallback for providers that do not
/// expose a Win32 file ID (some cloud and virtual filesystem implementations).
/// </summary>
public static class DesktopItemIdentityService
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileWriteAttributes = 0x0100;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    internal static bool IsStable(string identity) =>
        identity.StartsWith("win32:", StringComparison.OrdinalIgnoreCase);

    public static string GetIdentity(string path)
    {
        var fullPath = Path.GetFullPath(path);
        using var handle = Open(fullPath, false);
        return Identity(handle) ?? GetPathFallbackIdentity(fullPath);
    }

    private static SafeFileHandle Open(string fullPath, bool writable) => CreateFile(
        fullPath, FileReadAttributes | (writable ? FileWriteAttributes : 0),
        FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting,
        FileFlagBackupSemantics | OpenReparsePoint, IntPtr.Zero);

    // Validate identity and mutate attributes through the same handle. The path
    // may be replaced between watcher callbacks, including during a checkpoint.
    internal static SafeFileHandle OpenVerified(string path, string identity, bool writable)
    {
        if (!AppPaths.IsDirectDesktopItem(path) || !IsStable(identity))
            throw new IOException("无法确认桌面项目的身份。");
        var handle = Open(path, writable);
        if (!string.Equals(Identity(handle), identity, StringComparison.OrdinalIgnoreCase))
        {
            handle.Dispose();
            throw new IOException("桌面项目已变化或无法访问。");
        }
        return handle;
    }

    private static string? Identity(SafeFileHandle handle)
    {
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var information))
        {
            var fileIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
            if (fileIndex == 0) return null;
            return $"win32:{information.VolumeSerialNumber:x8}:{fileIndex:x16}";
        }

        return null;
    }

    public static string GetPathFallbackIdentity(string path) =>
        "path:" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);
}
