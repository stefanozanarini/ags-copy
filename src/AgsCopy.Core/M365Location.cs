namespace AgsCopy.Core;

/// <summary>
/// m365://drive-id/folder/path: a folder of a OneDrive or of a SharePoint document library, reached
/// through Microsoft Graph. The account is the endpoint's, the library's name for people its DriveName.
/// </summary>
/// <param name="FolderPath">Below the library's root, '/' separated; "" = the root.</param>
public sealed record M365Location(string DriveId, string FolderPath)
{
    public static M365Location? TryParse(string? path)
    {
        if (!PathUtil.IsM365(path)) return null;
        var rest = path!.Trim()[PathUtil.M365Scheme.Length..].Replace('\\', '/');
        var slash = rest.IndexOf('/');
        var drive = slash < 0 ? rest : rest[..slash];
        if (drive.Length == 0 || drive.Any(c => char.IsWhiteSpace(c) || c is '?' or '#' or ':' or '%')) return null;
        var parts = (slash < 0 ? "" : rest[(slash + 1)..]).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".." || p != p.Trim())) return null;
        return new M365Location(drive, string.Join('/', parts));
    }

    /// <summary>Path in the library of an item below this folder ("" = the folder itself).</summary>
    public string Resolve(string relative)
    {
        var r = relative.Replace('\\', '/').Trim('/');
        return r.Length == 0 ? FolderPath : FolderPath.Length == 0 ? r : FolderPath + "/" + r;
    }

    /// <summary>"Finance · Documents › Archive › 2026": the library as people know it, then the folders.</summary>
    public string Describe(string? driveName) =>
        (string.IsNullOrWhiteSpace(driveName) ? DriveId : driveName.Trim())
        + string.Concat(FolderPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => " › " + p));

    public override string ToString() => PathUtil.M365Scheme + DriveId + "/" + FolderPath;
}
