using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AgsCopy.Core;

/// <summary>
/// The service writes and deletes as SYSTEM. A junction or symbolic link that a user who is not an administrator
/// put in a destination (mklink /J needs no privilege) would make it write or delete wherever the link points,
/// System32 included: such links are refused, never gone through. Links that SYSTEM, the administrators or
/// TrustedInstaller own (a disk mounted in a folder, a link an administrator made) are fine.
/// </summary>
public static class LinkGuard
{
    /// <summary>
    /// Whether paths below <paramref name="root"/> need the check: local folders. On a share the file server
    /// resolves its own links, with the rights of the account the job connects as, not SYSTEM's.
    /// </summary>
    public static bool Applies(string root) => !root.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>The link at <paramref name="path"/> may not be gone through, or null when it is fine (or not a link, or not there).</summary>
    public static string? Untrusted(string path)
    {
        FileAttributes a;
        try
        {
            a = File.GetAttributes(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        if ((a & FileAttributes.ReparsePoint) == 0) return null;
        return TrustedOwner(path) ? null : path;
    }

    /// <summary><see cref="IOException"/> when <paramref name="path"/> is a link that may not be gone through.</summary>
    public static void Check(string path)
    {
        if (Untrusted(path) is { } link) throw new UntrustedLinkException(link);
    }

    /// <summary>Checks <paramref name="path"/> and every folder above it, up to the root of its volume.</summary>
    public static void CheckAll(string path)
    {
        var full = Path.GetFullPath(path);
        var top = Path.GetPathRoot(full) ?? "";
        for (var p = full; p.Length > top.Length; p = Path.GetDirectoryName(p) ?? top)
            Check(p);
    }

    /// <summary>
    /// Checks every folder between <paramref name="root"/> (excluded) and <paramref name="path"/> (included),
    /// for paths the service took from a listing of the destination (robocopy's).
    /// </summary>
    public static void CheckBelow(string root, string path)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{path} is not inside {root}.");
        for (var p = full; p.Length > top.Length; p = Path.GetDirectoryName(p) ?? top)
            Check(p);
    }

    /// <summary>
    /// Checks paths below one folder, each folder between it and the items once: for writes that go straight to
    /// the disk (restores).
    /// </summary>
    public sealed class Below(string root)
    {
        private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        private readonly HashSet<string> _checked = new(StringComparer.OrdinalIgnoreCase);
        private bool _rootChecked;

        /// <summary><paramref name="path"/> once the root, the folders above <paramref name="path"/> and (with <paramref name="self"/>) the path itself are checked.</summary>
        public string Check(string path, bool self)
        {
            if (!Applies(_root)) return path;
            if (!_rootChecked)
            {
                CheckAll(_root);
                _rootChecked = true;
            }
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{path} is not inside {_root}.");
            var pending = new Stack<string>();
            for (var p = Path.GetDirectoryName(full); p != null && p.Length > _root.Length && !_checked.Contains(p); p = Path.GetDirectoryName(p))
                pending.Push(p);
            while (pending.TryPop(out var p))
            {
                LinkGuard.Check(p);
                _checked.Add(p);
            }
            if (self) LinkGuard.Check(full);
            return path;
        }
    }

    /// <summary>
    /// The owner of the link itself, opened without going through it: asking by name would answer for its target
    /// (System32 is TrustedInstaller's).
    /// </summary>
    private static bool TrustedOwner(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = CreateFileW(path, ReadControl, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        if (GetSecurityInfo(handle, FileObject, OwnerInformation, out var owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
            return false;
        try
        {
            return Trusted(new SecurityIdentifier(owner));
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    private const uint ReadControl = 0x00020000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileObject = 1; // SE_FILE_OBJECT
    private const uint OwnerInformation = 1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeHandle handle, int type, uint information, out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>SYSTEM, the Administrators group, TrustedInstaller.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool Trusted(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
        || sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
}

/// <summary>A junction or link that a user who is not an administrator made: the item behind it is reported and skipped.</summary>
public sealed class UntrustedLinkException(string path)
    : IOException($"{path} is a junction or link made by a user who is not an administrator: not followed.", unchecked((int)0x80070780)) // ERROR_CANT_ACCESS_FILE
{
    public string Path { get; } = path;
}
