using System.Security.AccessControl;
using System.Security.Principal;
using AgsCopy.Core;

namespace AgsCopy.Service;

public static class DataDirectory
{
    /// <summary>
    /// Creates %ProgramData%\AGS-Copy readable only by SYSTEM and Administrators: it holds the
    /// encrypted credentials and the logs, which list every copied path. The portable data folder
    /// keeps the permissions of where it was put (a USB stick may not even have any).
    /// </summary>
    /// <returns>Where a folder found there and not made by the service was moved, or null.</returns>
    public static string? Ensure()
    {
        var moved = AppPaths.Portable ? null : Untrusted(AppPaths.DataDir);
        var dir = Directory.CreateDirectory(AppPaths.DataDir);
        if (!AppPaths.Portable) Protect(dir);

        Directory.CreateDirectory(AppPaths.HistoryDir);
        Directory.CreateDirectory(AppPaths.LogsDir);
        Directory.CreateDirectory(AppPaths.ReportsDir);
        Directory.CreateDirectory(AppPaths.TempDir);
        if (!AppPaths.Portable) Directory.CreateDirectory(AppPaths.ImportDir);
        foreach (var f in Directory.EnumerateFiles(AppPaths.TempDir))
        {
            try { File.Delete(f); } catch (IOException) { }
        }
        return moved;
    }

    /// <summary>
    /// %ProgramData% lets every user create folders, which they then own. One made by a user before AGS-Copy was
    /// installed (a junction, or a folder with a jobs.json or an import file that user may still change, scripts
    /// in them running as SYSTEM) is never used: a link is removed (only the link), a folder moved aside.
    /// </summary>
    private static string? Untrusted(string path)
    {
        try
        {
            return MoveIfUntrusted(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Cannot be moved (a file held open in it): its permissions are reset all the same (Protect), and it
            // is said in the service's log. The service starts in any case.
            return $"{path} could not be moved aside ({e.Message}); its permissions were reset";
        }
    }

    private static string? MoveIfUntrusted(string path)
    {
        if (!Directory.Exists(path)) return null;
        var info = new DirectoryInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && LinkGuard.IsLink(path))
        {
            if (LinkGuard.Untrusted(path) == null) return null; // a link the administrators made: their choice
            Directory.Delete(path);
            return $"the link {path} was removed and the folder made again";
        }
        if (info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && LinkGuard.Trusted(owner))
            return null;
        var aside = $"{path}.untrusted-{DateTime.Now:yyyyMMdd-HHmmss}";
        Directory.Move(path, aside);
        return $"moved to {aside} and made again";
    }

    private static void Protect(DirectoryInfo dir)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        dir.SetAccessControl(security);
    }

    /// <summary>Writes through a temporary file so a crash never leaves half a file.</summary>
    public static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}
