using System.Collections.Concurrent;

namespace AgsCopy.Core.Sync;

/// <summary>A local or \\server\share folder (the share already connected by the caller).</summary>
/// <param name="followLinks">Go through junctions and symbolic links; by default they are left out.</param>
/// <param name="reportLinks">List the links it does not go through, marked <see cref="SyncEntry.Link"/>, so a mirror does not take their copies in the destination for extras.</param>
public class LocalSource(string root, bool followLinks = false, bool reportLinks = false) : ISourceStore
{
    /// <summary>The folder as given (the service passes normalized Windows paths; tests pass Linux ones).</summary>
    protected string Root { get; } = root.Length > 3 ? root.TrimEnd('\\', '/') : root;

    protected string Full(string relative) => SyncPath.Local(Root, relative);

    /// <summary>For logs and reports only, never to open anything: shows even a name <see cref="SyncPath.Local"/> refuses.</summary>
    public string Display(string relative) =>
        relative.Length == 0 ? Root : Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public bool Exists() => Directory.Exists(Full(""));

    public virtual IReadOnlyList<SyncEntry> List(string relative)
    {
        // A larger buffer than the default 4 KB: a share then sends hundreds of names per round trip, not about forty.
        var options = new EnumerationOptions { AttributesToSkip = followLinks || reportLinks ? 0 : FileAttributes.ReparsePoint, IgnoreInaccessible = false, RecurseSubdirectories = false, BufferSize = 64 * 1024 };
        var list = new List<SyncEntry>();
        foreach (var i in new DirectoryInfo(Full(relative)).EnumerateFileSystemInfos("*", options))
        {
            var dir = (i.Attributes & FileAttributes.Directory) != 0;
            var link = !followLinks && (i.Attributes & FileAttributes.ReparsePoint) != 0;
            list.Add(new SyncEntry(SyncPath.Join(relative, i.Name), dir, dir || link ? 0 : ((FileInfo)i).Length, i.LastWriteTimeUtc, link));
        }
        return list;
    }

    public Stream OpenRead(string relative) =>
        new FileStream(Full(relative), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    public virtual void Dispose()
    {
    }
}

public sealed class LocalTarget(string root) : LocalSource(root), ITargetStore
{
    private readonly bool _guard = LinkGuard.Applies(root);

    /// <summary>Folders found to be plain folders (or links the administrators made) this run: checked once.</summary>
    private readonly ConcurrentDictionary<string, byte> _checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The path of an item, once the root and every folder between it and the item are known not to be links a user
    /// made (<see cref="LinkGuard"/>); <paramref name="self"/> checks the item too, every time.
    /// </summary>
    private string Guarded(string relative, bool self = false)
    {
        var path = Full(relative);
        if (!_guard) return path;
        if (!_checked.ContainsKey("\0root"))
        {
            LinkGuard.CheckAll(Root);
            _checked.TryAdd("\0root", 0);
        }
        var pending = new Stack<string>();
        for (var p = SyncPath.Parent(relative); !string.IsNullOrEmpty(p) && !_checked.ContainsKey(p); p = SyncPath.Parent(p))
            pending.Push(p);
        while (pending.TryPop(out var p))
        {
            LinkGuard.Check(Full(p));
            _checked.TryAdd(p, 0);
        }
        if (self && relative.Length > 0) LinkGuard.Check(path);
        return path;
    }

    public override IReadOnlyList<SyncEntry> List(string relative)
    {
        // A folder swapped for a link after it was listed (a mirror deletes extras hours later) is not gone through.
        Guarded(relative, self: true);
        return base.List(relative);
    }

    public void CreateDirectory(string relative)
    {
        var path = Guarded(relative);
        Directory.CreateDirectory(path);
        // CreateDirectory does nothing on a link already there.
        if (_guard)
        {
            LinkGuard.Check(path);
            _checked.TryAdd(relative, 0);
        }
    }

    public bool FileExists(string relative) => File.Exists(Full(relative));

    public Stream Create(string relative) =>
        new FileStream(Guarded(relative, self: true), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);

    public void Replace(string from, string to)
    {
        var target = new FileInfo(Guarded(to, self: true));
        if (target.Exists && target.IsReadOnly) target.IsReadOnly = false;
        File.Move(Guarded(from, self: true), target.FullName, overwrite: true);
    }

    public void SetModified(string relative, DateTime utc) => File.SetLastWriteTimeUtc(Guarded(relative, self: true), utc);

    public long? FreeSpace() => DiskSpace.Free(Root);

    public bool CopyWithin(string from, string to)
    {
        File.Copy(Guarded(from, self: true), Guarded(to, self: true), true);
        return true;
    }

    public Stream? OpenRandom(string relative) =>
        new FileStream(Guarded(relative, self: true), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16);

    public Stream? OpenAppend(string relative, out long length)
    {
        // Checked like Create: a temporary file swapped for a user's link is not written through.
        var file = new FileInfo(Guarded(relative, self: true));
        length = file.Exists ? file.Length : 0;
        return file.Exists ? new FileStream(file.FullName, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 16) : null;
    }

    public void Move(string relative, string newRelative)
    {
        var from = Guarded(relative);
        var to = Guarded(newRelative, self: true);
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public void Delete(string relative, bool isDirectory)
    {
        // One request per item when nothing is in the way: over a share every extra one is a round trip.
        // A link itself is deleted (both deletes below remove the link, never what it points to).
        var path = Guarded(relative);
        if (isDirectory)
        {
            try
            {
                Directory.Delete(path);
                return;
            }
            catch (IOException) when (Directory.Exists(path))
            {
                // Not empty: what is left in it goes too.
            }
            // Swapped for a link meanwhile: the link goes, nothing it points to is touched.
            if (LinkGuard.IsLink(path))
            {
                Directory.Delete(path);
                return;
            }
            // Copies keep the read-only attribute, which would stop the delete.
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                if (f.IsReadOnly) f.IsReadOnly = false;
            Directory.Delete(path, recursive: true);
        }
        else
        {
            try
            {
                File.Delete(path);
            }
            catch (UnauthorizedAccessException) when (new FileInfo(path) is { Exists: true, IsReadOnly: true } f)
            {
                f.IsReadOnly = false;
                f.Delete();
            }
        }
    }
}
