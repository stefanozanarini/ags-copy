namespace AgsCopy.Core;

/// <summary>
/// Windows path helpers written on strings, so they behave the same when the tests run on Linux.
/// sftp://host[:port]/path and m365://drive/path locations keep their forward slashes and are compared as written.
/// </summary>
public static class PathUtil
{
    public const string SftpScheme = "sftp://";
    public const string M365Scheme = "m365://";

    public static bool IsSftp(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Trim().StartsWith(SftpScheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder of a OneDrive or of a SharePoint document library.</summary>
    public static bool IsM365(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Trim().StartsWith(M365Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>SFTP and Microsoft 365 locations: '/' separated, reached only by the copy engine.</summary>
    public static bool IsUrl(string? path) => IsSftp(path) || IsM365(path);

    public static bool IsUnc(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Trim().Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>\\server\share\a\b → \\server\share; null when the path is not a valid UNC path.</summary>
    public static string? ShareRoot(string? path)
    {
        if (!IsUnc(path)) return null;
        var parts = path!.Trim().Replace('/', '\\').TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        return @"\\" + parts[0] + @"\" + parts[1];
    }

    /// <summary>
    /// The machine a path's credentials go to: the server of a UNC path, host and port of an SFTP one; null for a
    /// local folder (or Microsoft 365, whose accounts sign in on their own).
    /// </summary>
    public static string? HostOf(string? path) =>
        IsSftp(path) ? SftpLocation.TryParse(path) is { } s ? $"{s.Host}:{s.Port}".ToLowerInvariant() : null
        : Server(path)?.ToLowerInvariant();

    /// <summary>Whether a password saved for <paramref name="saved"/> may be sent where <paramref name="path"/> points.</summary>
    public static bool SameHost(string? saved, string? path) => string.Equals(HostOf(saved), HostOf(path), StringComparison.OrdinalIgnoreCase);

    /// <summary>Server name of a UNC path.</summary>
    public static string? Server(string? path) =>
        ShareRoot(path) is { } root ? root[2..root.IndexOf('\\', 2)] : null;

    /// <summary>
    /// The path with the \\?\ prefix Windows APIs called directly need beyond 260 characters
    /// (.NET adds it by itself). A path that already has it is left as it is.
    /// </summary>
    public static string LongPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : IsUnc(path) ? @"\\?\UNC\" + NormalizeDir(path).TrimStart('\\') : @"\\?\" + NormalizeDir(path);

    /// <summary>
    /// Trims spaces and trailing separators, which robocopy misreads before a closing quote
    /// ("D:\data\" ends up as D:\data"). Drive roots keep theirs: D:\.
    /// </summary>
    public static string NormalizeDir(string path)
    {
        if (IsUrl(path))
        {
            var u = path.Trim().Replace('\\', '/');
            var rootEnd = u.IndexOf('/', u.IndexOf("://", StringComparison.Ordinal) + 3);
            while (u.EndsWith('/') && rootEnd >= 0 && u.Length > rootEnd + 1) u = u[..^1];
            return u;
        }
        var p = path.Trim().Replace('/', '\\');
        while (p.Length > 3 && p.EndsWith('\\')) p = p[..^1];
        if (p.Length == 2 && p[1] == ':') p += "\\";
        return p;
    }

    public static string WithSlash(string path)
    {
        var n = NormalizeDir(path);
        var sep = IsUrl(n) ? '/' : '\\';
        return n.EndsWith(sep) ? n : n + sep;
    }

    public static string Combine(string root, string name) => IsUrl(root)
        ? WithSlash(root) + name.Replace('\\', '/').Trim('/')
        : WithSlash(root) + name.Trim('\\');

    /// <summary>True when path is root itself or inside it.</summary>
    public static bool IsUnder(string path, string root) =>
        WithSlash(path).StartsWith(WithSlash(root), StringComparison.OrdinalIgnoreCase);

    public static bool Overlaps(string a, string b) => IsUnder(a, b) || IsUnder(b, a);

    /// <summary>Accepts D:\..., \\server\share\..., sftp://host/path, m365://drive/path; rejects relative paths.</summary>
    public static bool IsAbsolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsSftp(path)) return SftpLocation.TryParse(path) != null;
        if (IsM365(path)) return M365Location.TryParse(path) != null;
        var p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\")) return ShareRoot(p) != null;
        return p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';
    }

    /// <summary>Last component of a folder path.</summary>
    public static string LastName(string path)
    {
        var sep = IsUrl(path) ? '/' : '\\';
        var n = NormalizeDir(path).TrimEnd(sep);
        var i = n.LastIndexOf(sep);
        return i >= 0 ? n[(i + 1)..] : n;
    }
}
