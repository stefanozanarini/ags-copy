namespace AgsCopy.Core.Sync;

/// <summary>A file or folder below a store's root. <see cref="Relative"/> uses '/' on every store.</summary>
/// <param name="Link">A junction or link the source does not go through: nothing is copied from it, and a mirror leaves its namesake in the destination alone.</param>
public sealed record SyncEntry(string Relative, bool IsDirectory, long Size, DateTime ModifiedUtc, bool Link = false)
{
    public string Name => Relative[(Relative.LastIndexOf('/') + 1)..];
}

/// <summary>
/// What the engine may do with the source: list and read, nothing else. The source is handed to
/// the engine only through this interface, so no code path of the engine can change it.
/// </summary>
public interface ISourceStore : IDisposable
{
    /// <summary>Full path of an item, for logs and reports.</summary>
    string Display(string relative);

    bool Exists();

    /// <summary>Items directly inside a folder ("" = the root). Links and reparse points are left out, unless the store follows them.</summary>
    IReadOnlyList<SyncEntry> List(string relative);

    Stream OpenRead(string relative);
}

/// <summary>The destination: everything the copy needs to write, replace, archive and delete.</summary>
public interface ITargetStore : ISourceStore
{
    void CreateDirectory(string relative);

    /// <summary>A file there (not a folder).</summary>
    bool FileExists(string relative);

    /// <summary>A new file (overwritten if it exists), to be moved in place with <see cref="Replace"/>.</summary>
    Stream Create(string relative);

    /// <summary>Moves <paramref name="from"/> onto <paramref name="to"/>, replacing a file already there.</summary>
    void Replace(string from, string to);

    void SetModified(string relative, DateTime utc);

    /// <summary>Moves a file or folder elsewhere in the store (versions); the parent of the target must exist.</summary>
    void Move(string relative, string newRelative);

    void Delete(string relative, bool isDirectory);

    /// <summary>Bytes this account may still write there, or null when the store cannot tell (SFTP, Microsoft 365).</summary>
    long? FreeSpace() => null;

    /// <summary>
    /// A file already there, opened to add to its end (a copy the line cut short); null when it is not there or
    /// the store cannot append (Microsoft 365, whose uploads go on by themselves).
    /// </summary>
    Stream? OpenAppend(string relative, out long length)
    {
        length = 0;
        return null;
    }

    /// <summary>
    /// A file opened to write at any offset, made if it is not there (a backup copy writes only the blocks of a
    /// disk image that changed); null when the store cannot (Microsoft 365).
    /// </summary>
    Stream? OpenRandom(string relative) => null;

    /// <summary>
    /// Copies a file to another name within the store, without the data going through this computer where the store
    /// can (a disk, a share); false when it cannot, and the caller does without.
    /// </summary>
    bool CopyWithin(string from, string to) => false;
}

public static class SyncPath
{
    public static string Join(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    private static readonly char[] Reserved = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Why Windows would not read <paramref name="name"/> as a plain file or folder name, or null when it would.
    /// A name from an SFTP server may hold "..\\" or "C:\\" (both legal on Linux): joined to a local folder it
    /// would point elsewhere, so such names are never used to build a local path.
    /// </summary>
    /// <param name="devices">Device names count too: on a local disk, not on a share, where Windows does not read them as devices.</param>
    public static string? Unsafe(string name, bool devices = true)
    {
        if (name.Length == 0) return "empty name";
        if (name is "." or "..") return "a relative folder";
        if (name.IndexOfAny(Reserved) >= 0) return "a character Windows does not allow in names (\\ / : * ? \" < > |)";
        if (name.Any(c => c < ' ')) return "a control character";
        if (name[^1] is '.' or ' ') return "a trailing dot or space";
        var dot = name.IndexOf('.');
        if (devices && Devices.Contains((dot < 0 ? name : name[..dot]).TrimEnd(' '))) return "a device name";
        return null;
    }

    /// <summary>
    /// The local path of an item below <paramref name="root"/>, each name checked with <see cref="Unsafe"/>:
    /// <see cref="UnsafeNameException"/> for one Windows would read otherwise, so nothing is ever read, written or
    /// deleted outside the folder.
    /// </summary>
    public static string Local(string root, string relative)
    {
        if (relative.Length == 0) return root;
        var local = !root.StartsWith(@"\\", StringComparison.Ordinal);
        foreach (var name in relative.Split('/'))
            if (Unsafe(name, local) is { } why) throw new UnsafeNameException(relative, why);
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var full = Path.GetFullPath(path);
        var top = Path.GetFullPath(root);
        if (!full.StartsWith(Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnsafeNameException(relative, "outside the folder");
        return path;
    }

    /// <summary>
    /// <paramref name="relative"/> for a store that takes '/' paths (SFTP, Microsoft 365): '\\' read as '/',
    /// as before, and "." or ".." refused, so a name cannot climb out of the configured folder.
    /// </summary>
    public static string Remote(string relative)
    {
        var r = relative.Replace('\\', '/').Trim('/');
        if (r.Split('/').Any(p => p is "." or ".." || p.Any(c => c < ' ')))
            throw new UnsafeNameException(relative, "a relative folder or a control character");
        return r;
    }

    public static string? Parent(string relative)
    {
        var i = relative.LastIndexOf('/');
        return i < 0 ? (relative.Length == 0 ? null : "") : relative[..i];
    }

    /// <summary>Whether <paramref name="relative"/> lies inside the folder <paramref name="folder"/>.</summary>
    public static bool IsUnder(string relative, string folder) =>
        relative.Length > folder.Length + 1 && relative[folder.Length] == '/' && relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A name read from a listing that cannot be used as is: the item is reported and skipped.</summary>
public sealed class UnsafeNameException(string relative, string why)
    : IOException($"Unsafe name, skipped: \"{relative}\" ({why}).", unchecked((int)0x8007007B)) // ERROR_INVALID_NAME
{
    public string Relative { get; } = relative;
}
