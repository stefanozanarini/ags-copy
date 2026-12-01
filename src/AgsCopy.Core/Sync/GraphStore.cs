using System.Collections.Concurrent;

namespace AgsCopy.Core.Sync;

/// <summary>
/// A folder of a OneDrive or SharePoint library as source: it can only list and read. It is built on an
/// <see cref="IGraphReader"/>, which has no call that writes, over a read-only <see cref="GraphApi"/>,
/// which sends nothing but GET: nothing in a source library can be created, changed or deleted.
/// </summary>
public sealed class GraphSource(IGraphReader drive, M365Location location, string display) : ISourceStore
{
    public string Display(string relative) => relative.Length == 0 ? display : display + " › " + relative.Replace("/", " › ");

    public bool Exists() => drive.Get(location.FolderPath) is { IsFolder: true };

    public IReadOnlyList<SyncEntry> List(string relative) =>
        drive.Children(location.Resolve(relative))
            // A OneNote notebook is a folder for Graph that cannot be copied as one: left alone, like a link.
            .Select(i => new SyncEntry(SyncPath.Join(relative, i.Name), i.IsFolder && !i.IsPackage, i.IsFolder ? 0 : i.Size, i.ModifiedUtc, Link: i.IsPackage))
            .ToList();

    public Stream OpenRead(string relative) => drive.Download(location.Resolve(relative));

    public void Dispose()
    {
    }
}

/// <summary>
/// A folder of a OneDrive or SharePoint library as destination of the copy engine (a source is a <see cref="GraphSource"/>).
/// <para>
/// Graph writes a file in one go, not through an open stream: <see cref="Create"/> writes to a local
/// buffer file, <see cref="Replace"/> gives it its final name, and <see cref="SetModified"/>, which the
/// engine calls right after, uploads it with its modified time. Each file is written once, straight to
/// its name: no temporary item in the library, and one version, not two, where the library keeps versions.
/// A file given its name but never its time is uploaded when the store closes.
/// </para>
/// </summary>
public sealed class GraphStore : ITargetStore
{
    private readonly IGraphDrive _drive;
    private readonly M365Location _location;
    private readonly GraphSource _reader;
    private readonly string _bufferDir;

    /// <summary>Written locally, not yet uploaded: relative path → buffer file, and whether it has its final name.</summary>
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Pending(string File, bool Named);

    /// <param name="display">The folder for people ("Finance · Documents › Archive"), in logs and reports.</param>
    /// <param name="bufferDir">Where files wait for their upload; only the service can read it.</param>
    public GraphStore(IGraphDrive drive, M365Location location, string display, string bufferDir)
    {
        _drive = drive;
        _location = location;
        _reader = new GraphSource(drive, location, display);
        _bufferDir = bufferDir;
    }

    private string Remote(string relative) => _location.Resolve(relative);

    public string Display(string relative) => _reader.Display(relative);

    public bool Exists() => _reader.Exists();

    public IReadOnlyList<SyncEntry> List(string relative) => _reader.List(relative);

    public Stream OpenRead(string relative)
    {
        Flush(relative);
        return _reader.OpenRead(relative);
    }

    public void CreateDirectory(string relative)
    {
        var path = Remote(relative);
        if (path.Length == 0) return;
        if (_drive.Get(path) is { } existing)
        {
            if (!existing.IsFolder) throw new IOException($"A file is in the way of folder {Display(relative)}");
            return;
        }
        CreateFolders(path);
    }

    /// <summary>The folder and, first, the levels above it that do not exist yet (the destination root may be several).</summary>
    private void CreateFolders(string path)
    {
        var parent = SyncPath.Parent(path) ?? "";
        if (parent.Length > 0 && _drive.Get(parent) == null) CreateFolders(parent);
        _drive.CreateFolder(parent, path[(path.LastIndexOf('/') + 1)..]);
    }

    public bool FileExists(string relative) =>
        _pending.TryGetValue(relative, out var p) ? p.Named : _drive.Get(Remote(relative)) is { IsFolder: false };

    public Stream Create(string relative)
    {
        Directory.CreateDirectory(_bufferDir);
        var file = Path.Combine(_bufferDir, $"m365-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16);
        Discard(relative);
        _pending[relative] = new Pending(file, false);
        return stream;
    }

    public void Replace(string from, string to)
    {
        if (_pending.TryRemove(from, out var p))
        {
            Discard(to);
            _pending[to] = p with { Named = true };
            return;
        }
        // Both already in the library (not what the engine does): the old one goes, the new one takes its name.
        if (_drive.Get(Remote(to)) != null) _drive.Delete(Remote(to));
        _drive.Update(Remote(from), Remote(to), null);
    }

    public void SetModified(string relative, DateTime utc)
    {
        if (_pending.TryGetValue(relative, out var p) && p.Named)
            Upload(relative, utc);
        else
            _drive.Update(Remote(relative), null, utc);
    }

    public void Move(string relative, string newRelative)
    {
        Flush(relative);
        _drive.Update(Remote(relative), Remote(newRelative), null);
    }

    public void Delete(string relative, bool isDirectory)
    {
        // A file still waiting for its upload is not in the library.
        if (!isDirectory && Discard(relative)) return;
        _drive.Delete(Remote(relative));
    }

    /// <summary>Uploads a file waiting under this name, before something else reads or moves it.</summary>
    private void Flush(string relative)
    {
        if (_pending.TryGetValue(relative, out var p) && p.Named) Upload(relative, null);
    }

    private void Upload(string relative, DateTime? utc)
    {
        if (!_pending.TryRemove(relative, out var p)) return;
        try
        {
            using var content = new FileStream(p.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            _drive.Upload(Remote(relative), content, utc);
        }
        finally
        {
            TryDelete(p.File);
        }
    }

    private bool Discard(string relative)
    {
        if (!_pending.TryRemove(relative, out var p)) return false;
        TryDelete(p.File);
        return true;
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        foreach (var (relative, p) in _pending.ToArray())
        {
            if (!p.Named)
            {
                Discard(relative);
                continue;
            }
            try { Upload(relative, null); }
            catch (Exception e) when (SyncEngine.IsIo(e)) { }
        }
    }
}
