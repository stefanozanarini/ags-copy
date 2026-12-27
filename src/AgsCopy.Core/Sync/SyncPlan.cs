using AgsCopy.Core.Models;

namespace AgsCopy.Core.Sync;

/// <summary>A source file to write into the destination.</summary>
public sealed record SyncCopy(SyncEntry Source, string Target, bool Compressed, bool Overwrite, bool Encrypted = false);

/// <summary>A destination item the source does not have.</summary>
public sealed record SyncExtra(SyncEntry Entry, long Files, long Bytes);

/// <summary>What a run will do: folders to create, files to write, extras (deleted by a mirror).</summary>
public sealed class SyncPlan
{
    public List<string> Directories { get; } = [];
    public List<SyncCopy> Copies { get; } = [];
    public List<SyncExtra> Extras { get; } = [];
    public long Unchanged { get; set; }
    public long UnchangedBytes { get; set; }
    public bool DestinationExists { get; set; }

    /// <summary>Modification times closer than this are equal: FAT and SFTP keep 1-2 second precision.</summary>
    public static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Compares the two trees. A compressible file is expected as name.gz when <paramref name="compress"/>
    /// is set; it is up to date when its time matches the source (its size differs by design), and a plain
    /// copy of it already there and up to date is kept as it is.
    /// Plain files must also match in size. Extras inside an extra folder are counted on that folder.
    /// </summary>
    /// With <paramref name="encrypt"/> every file is expected as name.agsenc (name.gz.agsenc when compressed), and
    /// no plain copy is kept: the point is that the destination holds nothing readable.
    public static SyncPlan Build(IReadOnlyList<SyncEntry> source, IReadOnlyList<SyncEntry>? destination, bool compress, bool encrypt = false)
    {
        var plan = new SyncPlan { DestinationExists = destination != null };
        var dest = new Dictionary<string, SyncEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in destination ?? []) dest[d.Relative] = d;
        var sourceNames = new HashSet<string>(source.Select(s => s.Relative), StringComparer.OrdinalIgnoreCase);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in source.OrderBy(s => s.Relative, StringComparer.Ordinal))
        {
            if (s.Link)
            {
                expected.Add(s.Relative);
                continue;
            }
            if (s.IsDirectory)
            {
                expected.Add(s.Relative);
                if (!dest.TryGetValue(s.Relative, out var dd) || !dd.IsDirectory) plan.Directories.Add(s.Relative);
                continue;
            }
            var target = TargetOf(s, sourceNames, compress, encrypt, out var gz, out var enc);
            if (!enc && KeptPlain(s, target, gz, dest) is not null)
            {
                expected.Add(s.Relative);
                plan.Unchanged++;
                plan.UnchangedBytes += s.Size;
                continue;
            }
            expected.Add(target);
            if (dest.TryGetValue(target, out var d) && UpToDate(s, d, gz || enc))
            {
                plan.Unchanged++;
                plan.UnchangedBytes += s.Size;
                continue;
            }
            plan.Copies.Add(new SyncCopy(s, target, gz, d != null, enc));
        }

        // Extras: the topmost destination items the source does not explain.
        var extraDirs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var links = source.Where(s => s.Link).Select(s => s.Relative).ToList();
        foreach (var d in (destination ?? []).OrderBy(d => d.Relative, StringComparer.Ordinal))
        {
            if (expected.Contains(d.Relative) || links.Any(l => SyncPath.IsUnder(d.Relative, l))) continue;
            if (ExtraAbove(d.Relative, extraDirs) is { } i)
            {
                if (!d.IsDirectory) plan.Extras[i] = plan.Extras[i] with { Files = plan.Extras[i].Files + 1, Bytes = plan.Extras[i].Bytes + d.Size };
                continue;
            }
            if (d.IsDirectory) extraDirs[d.Relative] = plan.Extras.Count;
            plan.Extras.Add(new SyncExtra(d, d.IsDirectory ? 0 : 1, d.IsDirectory ? 0 : d.Size));
        }
        return plan;
    }

    /// <summary>The extra folder an item sits in, looked up through its parents.</summary>
    private static int? ExtraAbove(string relative, Dictionary<string, int> extraDirs)
    {
        for (var p = SyncPath.Parent(relative); !string.IsNullOrEmpty(p); p = SyncPath.Parent(p))
            if (extraDirs.TryGetValue(p, out var i)) return i;
        return null;
    }

    /// <summary>
    /// Where a source file goes: a.txt is stored as a.txt.gz, unless the source also has an a.txt.gz
    /// or the name is too long to take the suffix.
    /// </summary>
    private static string TargetOf(SyncEntry s, ISet<string> sourceNames, bool compress, bool encrypt, out bool gz, out bool enc)
    {
        gz = compress && Compression.IsCompressible(s.Name) && Compression.SuffixFits(s.Name + (encrypt ? AgsCrypt.Suffix : ""))
            && !sourceNames.Contains(s.Relative + Compression.Suffix);
        var name = gz ? s.Relative + Compression.Suffix : s.Relative;
        // A name too long for the suffix is the only file written readable; the run warns about it.
        enc = encrypt && AgsCrypt.SuffixFits(gz ? s.Name + Compression.Suffix : s.Name) && !sourceNames.Contains(name + AgsCrypt.Suffix);
        return enc ? name + AgsCrypt.Suffix : name;
    }

    /// <summary>
    /// A file to be kept as name.gz that the destination already holds as it is, up to date: a copy made by
    /// robocopy, or before compression was turned on. It is kept, neither copied again as .gz nor deleted
    /// as an extra, so turning compression on never empties a destination to fill it again; the file gets
    /// its .gz when it changes in the source. Null when the .gz is there and up to date, or the plain copy is not.
    /// </summary>
    private static SyncEntry? KeptPlain(SyncEntry s, string target, bool gz, Dictionary<string, SyncEntry> dest) =>
        gz && !(dest.TryGetValue(target, out var z) && UpToDate(s, z, true))
        && dest.TryGetValue(s.Relative, out var plain) && UpToDate(s, plain, false) ? plain : null;

    private static bool UpToDate(SyncEntry s, SyncEntry d, bool gz) =>
        !d.IsDirectory && ((d.ModifiedUtc - s.ModifiedUtc).Duration() <= TimeTolerance || !Storable(s.ModifiedUtc)) && (gz || d.Size == s.Size);

    /// <summary>
    /// Whether every destination keeps this modification time. A NAS stops at 2446 (ext4), SFTP at 2106,
    /// FAT starts at 1980: a source file dated 4501 never gets its own time there, and compared by time
    /// it would be copied again at every run. Such files are compared by size alone.
    /// </summary>
    private static bool Storable(DateTime utc) => utc.Year is >= 1980 and < 2100;

    /// <summary>
    /// One folder of both trees, compared as soon as it is read: what the streaming run copies from it,
    /// which subfolders it reads next and what of the destination the source does not explain.
    /// </summary>
    /// <param name="source">The items directly inside the folder in the source.</param>
    /// <param name="destination">The same folder in the destination (empty when it does not exist).</param>
    public static FolderComparison Compare(IReadOnlyList<SyncEntry> source, IReadOnlyList<SyncEntry> destination, bool compress, bool encrypt = false)
    {
        var c = new FolderComparison();
        var dest = new Dictionary<string, SyncEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in destination) dest[d.Relative] = d;
        var sourceNames = new HashSet<string>(source.Select(s => s.Relative), StringComparer.OrdinalIgnoreCase);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in source)
        {
            if (s.Link)
            {
                expected.Add(s.Relative);
                continue;
            }
            if (s.IsDirectory)
            {
                expected.Add(s.Relative);
                c.Folders.Add((s.Relative, dest.TryGetValue(s.Relative, out var dd) && dd.IsDirectory));
                continue;
            }
            var target = TargetOf(s, sourceNames, compress, encrypt, out var gz, out var enc);
            if (!enc && KeptPlain(s, target, gz, dest) is { } plain)
            {
                expected.Add(s.Relative);
                c.Unchanged++;
                c.UnchangedBytes += s.Size;
                c.UnchangedStored += plain.Size;
                continue;
            }
            expected.Add(target);
            if (dest.TryGetValue(target, out var d) && UpToDate(s, d, gz || enc))
            {
                c.Unchanged++;
                c.UnchangedBytes += s.Size;
                c.UnchangedStored += d.Size;
                if (gz)
                {
                    c.UnchangedCompressed++;
                    c.UnchangedCompressedOriginal += s.Size;
                    c.UnchangedCompressedStored += d.Size;
                }
                continue;
            }
            c.Copies.Add(new SyncCopy(s, target, gz, d != null, enc));
        }
        c.Extras.AddRange(destination.Where(d => !expected.Contains(d.Relative)));
        return c;
    }
}

/// <summary>What <see cref="SyncPlan.Compare"/> found in one folder.</summary>
public sealed class FolderComparison
{
    /// <summary>The source's subfolders, and whether the destination already has each.</summary>
    public List<(string Relative, bool Exists)> Folders { get; } = [];
    public List<SyncCopy> Copies { get; } = [];
    /// <summary>Destination items directly inside the folder that the source does not have.</summary>
    public List<SyncEntry> Extras { get; } = [];
    public long Unchanged { get; set; }
    public long UnchangedBytes { get; set; }
    /// <summary>What the unchanged files take in the destination (less than <see cref="UnchangedBytes"/> for .gz).</summary>
    public long UnchangedStored { get; set; }
    /// <summary>The unchanged files kept as .gz: their size in the source and in the destination (as listed).</summary>
    public long UnchangedCompressed { get; set; }
    public long UnchangedCompressedOriginal { get; set; }
    public long UnchangedCompressedStored { get; set; }
}
