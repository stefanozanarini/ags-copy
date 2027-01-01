using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using AgsCopy.Core.Models;
using AgsCopy.Core.Reports;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.Core.Sync;

public sealed class SyncSettings
{
    public CopyMode Mode { get; init; }
    public bool Compress { get; init; }

    /// <summary>Every file written encrypted with this key (<see cref="AgsCrypt"/>); null for plain copies.</summary>
    public CryptKey? Encryption { get; init; }

    public bool KeepVersions { get; init; }
    public DateTime StartLocal { get; init; } = DateTime.Now;
    /// <summary>Copy threads, each with its own connections.</summary>
    public int Threads { get; init; } = 4;
    public int Retries { get; init; } = 2;
    public int RetryWaitSeconds { get; init; } = 5;

    /// <summary>Mirror: extras are deleted before the copies, to make room on a full destination.</summary>
    public bool ExtrasFirst { get; init; }

    /// <summary>
    /// A connection that drops (SFTP, Microsoft 365) is opened again as long as the line comes back within the
    /// job's outage; the file it was copying goes on from where it stopped when it can. Past the outage the run stops.
    /// </summary>
    public LinePolicy Line { get; init; } = LinePolicy.None;

    /// <summary>The job's bandwidth cap, shared by every copy thread.</summary>
    public Throttle Throttle { get; init; } = Throttle.Off;
}

public sealed class SyncResult
{
    public long FilesCopied { get; set; }
    public long BytesCopied { get; set; }
    public long FilesCompressed { get; set; }
    public long FilesSkipped { get; set; }
    public long FilesFailed { get; set; }
    public long FilesExtra { get; set; }
    public long DirsExtra { get; set; }
    /// <summary>The first <see cref="ErrorCollector.MaxErrors"/>; all of them are in the log.</summary>
    public List<CopyError> Errors { get; } = [];
    /// <summary>Every error, those beyond <see cref="Errors"/> included.</summary>
    public long ErrorCount { get; set; }
    public List<VersionMove> Archived { get; } = [];
    public long ArchivedCount { get; set; }
    public string? VersionsFolder { get; set; }
    public List<string> Deleted { get; } = [];
    public long DeletedCount { get; set; }

    /// <summary>Streaming run: source folders read, and destination folders read rather than taken from the index.</summary>
    public long FoldersRead { get; set; }
    public long DestinationFoldersRead { get; set; }
    /// <summary>Streaming run: the whole destination was read, not taken from the index.</summary>
    public bool DestinationVerified { get; set; }

    /// <summary>The files this run saved as .gz: their size in the source, and what was written.</summary>
    public long CompressedOriginal { get; set; }
    public long CompressedStored { get; set; }
    /// <summary>
    /// Every .gz file AGS-Copy keeps in the destination, measured when a run reads the whole destination
    /// (the index alone does not know what a file takes there); null on other runs.
    /// </summary>
    public CompressionTotal? DestinationCompressed { get; set; }

    /// <summary>The files in the source (exclusions left out), when the walk read every folder; null otherwise.</summary>
    public TreeTotal? SourceTotal { get; set; }
    /// <summary>
    /// The source's files the destination holds after the run (each as large as in the source, and what it takes
    /// there), and the files the source does not have that it keeps (Copy mode), when the walk read every folder.
    /// Unless <see cref="DestinationVerified"/>, the destination's side comes from the index and Stored is not measured.
    /// </summary>
    public TreeTotal? DestinationTotal { get; set; }
    public TreeTotal? DestinationOther { get; set; }

    /// <summary>A copy found the destination full and the run stopped there; the space then left, when known.</summary>
    public bool DestinationFull { get; set; }
    public long? DestinationFree { get; set; }
    /// <summary>When the comparison ended, what was left to copy was more than the destination had free (.gz files may still fit).</summary>
    public SpaceShortfall? SpaceShort { get; set; }
    /// <summary>The source's files the destination does not hold after the run.</summary>
    public long MissingFiles => SourceTotal != null && DestinationTotal != null ? Math.Max(0, SourceTotal.Files - DestinationTotal.Files) : 0;
    public long MissingBytes => SourceTotal != null && DestinationTotal != null ? Math.Max(0, SourceTotal.Bytes - DestinationTotal.Bytes) : 0;
}

/// <summary>Bytes still to copy, and the free space in the destination.</summary>
public sealed record SpaceShortfall(long Needed, long Free);

/// <summary>Files, their size, and what they take where they are kept (smaller for .gz).</summary>
public sealed record TreeTotal(long Files, long Bytes, long Stored);

/// <summary>Files saved as .gz: their size in the source and what they take in the destination.</summary>
public sealed record CompressionTotal(long Files, long Original, long Stored)
{
    public long Saved => Original - Stored;
}

/// <summary>How a streaming run reads the two trees.</summary>
public sealed class SyncWalk
{
    public required Exclusions Exclusions { get; init; }

    /// <summary>Folders read at the same time, each thread with its own connections.</summary>
    public int Threads { get; init; } = 1;

    /// <summary>What the destination held after the last runs; null reads the destination and keeps no index.</summary>
    public DestinationIndex? Index { get; init; }

    /// <summary>Read every folder of the destination even where the index knows it, and rebuild the index.</summary>
    public bool Verify { get; init; }

    public SyncWalkProgress Progress { get; init; } = new();
}

/// <summary>How far a streaming run's walk is, for the activity window.</summary>
public sealed class SyncWalkProgress
{
    private long _folders, _files, _bytes;
    private string? _current;

    public long Folders => Interlocked.Read(ref _folders);
    public long FilesToCopy => Interlocked.Read(ref _files);
    public long BytesToCopy => Interlocked.Read(ref _bytes);
    /// <summary>A folder being read (with many threads, one of them).</summary>
    public string? Current => Volatile.Read(ref _current);
    public volatile bool Done;

    /// <summary>Told of every file the walk hands to the copy, to grow the run's totals.</summary>
    public Action<long>? OnPlanned { get; set; }

    internal void Folder(string path)
    {
        Interlocked.Increment(ref _folders);
        Volatile.Write(ref _current, path);
    }

    internal void Planned(long bytes)
    {
        Interlocked.Increment(ref _files);
        Interlocked.Add(ref _bytes, bytes);
        OnPlanned?.Invoke(bytes);
    }

    private long _extras, _extrasDone, _extraFilesDeleted;
    private string? _extraCurrent;

    /// <summary>A mirror removing from the destination what the source no longer has.</summary>
    public volatile bool RemovingExtras;
    public volatile bool ExtrasRemoved;
    /// <summary>Files and folders the mirror removes (a folder with all it holds), and how many are done.</summary>
    public long Extras => Interlocked.Read(ref _extras);
    public long ExtrasDone => Interlocked.Read(ref _extrasDone);
    /// <summary>Files deleted so far, those inside extra folders included.</summary>
    public long ExtraFilesDeleted => Interlocked.Read(ref _extraFilesDeleted);
    /// <summary>A folder or file being removed (with many threads, one of them).</summary>
    public string? ExtraCurrent => Volatile.Read(ref _extraCurrent);

    internal void StartRemoving(long items)
    {
        Interlocked.Exchange(ref _extras, items);
        RemovingExtras = true;
    }

    internal void Removing(string path) => Volatile.Write(ref _extraCurrent, path);

    internal void FileDeleted() => Interlocked.Increment(ref _extraFilesDeleted);

    internal void Removed() => Interlocked.Increment(ref _extrasDone);

    internal void DoneRemoving()
    {
        RemovingExtras = false;
        ExtrasRemoved = true;
    }
}

/// <summary>
/// The copy engine used where robocopy cannot go: SFTP servers and compressed (.gz) copies.
/// Same rules as a robocopy run: the source is only read (it is reached through
/// <see cref="ISourceStore"/>), Copy never deletes, Mirror removes extras or moves them to the
/// versions folder, and files are written under a temporary name then moved in place, so an
/// interrupted run never leaves half a file under the real name.
/// </summary>
public static class SyncEngine
{
    public const string TempSuffix = ".agscopy-tmp";

    /// <summary>Every item below the root, skipping excluded ones (and, at the root, the versions folder).</summary>
    public static List<SyncEntry> Scan(ISourceStore store, Exclusions exclusions, bool isDestination, CancellationToken ct)
    {
        var all = new List<SyncEntry>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            foreach (var e in Clean(store.List(dir), dir, isDestination))
            {
                if (exclusions.Excludes(e.Relative, e.IsDirectory)) continue;
                all.Add(e);
                if (e.IsDirectory && !e.Link) pending.Push(e.Relative);
            }
        }
        return all;
    }

    /// <summary>Like <see cref="Scan(ISourceStore, Exclusions, bool, CancellationToken)"/>, reading several folders at a time, each thread with its own connection.</summary>
    public static List<SyncEntry> Scan(Func<ISourceStore> open, int threads, Exclusions exclusions, bool isDestination, CancellationToken ct)
    {
        var all = new ConcurrentQueue<SyncEntry>();
        ParallelWalk.Run("", threads, open, (store, dir, add) =>
        {
            ct.ThrowIfCancellationRequested();
            foreach (var e in Clean(store.List(dir), dir, isDestination))
            {
                if (exclusions.Excludes(e.Relative, e.IsDirectory)) continue;
                all.Enqueue(e);
                if (e.IsDirectory && !e.Link) add(e.Relative);
            }
        }, ct);
        return [.. all];
    }

    /// <summary>Leaves out what the engine itself keeps in a destination: the versions folder at the root, files being written.</summary>
    private static IEnumerable<SyncEntry> Clean(IEnumerable<SyncEntry> items, string dir, bool isDestination) =>
        !isDestination ? items : items.Where(e =>
            !(dir.Length == 0 && e.IsDirectory && e.Name.Equals(Versions.FolderName, StringComparison.OrdinalIgnoreCase))
            && !(!e.IsDirectory && e.Name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Copies a plan made beforehand (the whole of both trees scanned).</summary>
    /// <param name="openSource">Opens a source connection; called once per worker (SFTP sessions are not shared).</param>
    /// <param name="openTarget">Opens a destination connection, likewise.</param>
    public static async Task<SyncResult> RunAsync(SyncPlan plan, Func<ISourceStore> openSource, Func<ITargetStore> openTarget,
        SyncSettings settings, ProgressCounter progress, Action<string> log, CancellationToken ct)
    {
        var run = new Runner(openSource, openTarget, settings, progress, log, null, ct);

        // On a full destination the extras go first; otherwise after, so a failed copy never costs the old copy.
        if (settings.ExtrasFirst) run.HandleExtras(plan.Extras);

        using (var target = openTarget())
        {
            if (!plan.DestinationExists) target.CreateDirectory("");
            foreach (var d in plan.Directories)
            {
                ct.ThrowIfCancellationRequested();
                run.CreateDirectory(target, d);
            }
        }

        // Copies, in parallel, one connection pair per worker.
        var queue = Channel.CreateUnbounded<SyncCopy>();
        foreach (var c in plan.Copies.OrderByDescending(c => c.Source.Size)) queue.Writer.TryWrite(c);
        queue.Writer.Complete();
        await run.CopyAsync(queue.Reader, Math.Clamp(settings.Threads, 1, Math.Max(1, plan.Copies.Count))).ConfigureAwait(false);

        if (!settings.ExtrasFirst) run.HandleExtras(plan.Extras);
        run.Result.FilesSkipped = plan.Unchanged;
        return run.Finish();
    }

    /// <summary>Copies queued at most while the walk runs ahead of the copy (about 300 bytes each).</summary>
    private const int MaxQueued = 100_000;

    /// <summary>
    /// Reads both trees folder by folder and copies while it reads: each folder is compared as soon as
    /// both sides are listed and what it has to copy goes to the copy threads at once. The destination
    /// is read from <see cref="SyncWalk.Index"/> where the index knows the folder (unless the run checks
    /// it in full), and the index is kept up to date with what the run writes and deletes.
    /// With <see cref="SyncSettings.ExtrasFirst"/> the copies wait for the walk, which deleted the extras.
    /// </summary>
    public static async Task<SyncResult> RunAsync(SyncWalk walk, Func<ISourceStore> openSource, Func<ITargetStore> openTarget,
        SyncSettings settings, ProgressCounter progress, Action<string> log, CancellationToken ct)
    {
        // A full destination stops the walk and the copies, as a cancel would, but the run ends normally.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = ct;
        ct = stop.Token;
        var index = walk.Index;
        var extras = new ConcurrentQueue<SyncExtra>();
        var visited = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var queue = settings.ExtrasFirst ? Channel.CreateUnbounded<SyncCopy>() : Channel.CreateBounded<SyncCopy>(MaxQueued);
        long unchanged = 0, destinationRead = 0, listErrors = 0, gzFiles = 0, gzOriginal = 0, gzStored = 0;
        long sourceFiles = 0, sourceBytes = 0, unchangedBytes = 0, unchangedStored = 0, keptFiles = 0, keptBytes = 0;
        // Folders a dropped connection kept from being read: read again once the rest is done.
        var unread = new ConcurrentQueue<(string Dir, bool New)>();
        var lastChance = false;

        var verify = index == null || walk.Verify;
        bool rootExists;
        using (var target = openTarget())
        {
            rootExists = target.Exists();
            if (!rootExists) target.CreateDirectory("");
            else if (!verify && !SameRoot(target))
            {
                // Something changed the destination behind the index (emptied, another disk): check it all.
                verify = true;
                log("Destination index out of date: reading the whole destination");
            }
        }
        var run = new Runner(openSource, openTarget, settings, progress, log, index, ct, trusted: !verify, stop: stop);
        var result = run.Result;
        result.DestinationVerified = verify;

        var walking = Task.Factory.StartNew(() =>
        {
            try
            {
                ParallelWalk.Run(("", !rootExists), walk.Threads, () => new StorePair(openSource(), openTarget()), Visit, ct);
                if (!unread.IsEmpty)
                {
                    // A share or DFS server that dropped its connections for a moment (a snapshot, a restart)
                    // is usually back by now: each folder gets one more go, with new connections.
                    var again = unread.ToArray();
                    unread.Clear();
                    Volatile.Write(ref lastChance, true);
                    log($"Reading again {again.Length} folders that could not be read, in {settings.RetryWaitSeconds}s");
                    Task.Delay(TimeSpan.FromSeconds(settings.RetryWaitSeconds), ct).Wait(ct);
                    foreach (var folder in again)
                        ParallelWalk.Run(folder, walk.Threads, () => new StorePair(openSource(), openTarget()), Visit, ct);
                }
            }
            finally
            {
                queue.Writer.TryComplete();
                walk.Progress.Done = true;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            if (settings.ExtrasFirst)
            {
                await walking.ConfigureAwait(false);
                CheckSpace();
                run.HandleExtras(extras, walk.Progress);
                await run.CopyAsync(queue.Reader, settings.Threads).ConfigureAwait(false);
            }
            else
            {
                var copying = run.CopyAsync(queue.Reader, settings.Threads);
                try
                {
                    await walking.ConfigureAwait(false);
                    CheckSpace();
                }
                finally
                {
                    // A walk that stopped half-way: the copies already queued still finish before the error is told.
                    await copying.ConfigureAwait(false);
                }
                run.HandleExtras(extras, walk.Progress);
            }
        }
        catch (Exception e) when (result.DestinationFull && !cancelled.IsCancellationRequested && (e is OperationCanceledException || IsIo(e)))
        {
            // Told in the result (a copy failing on the full disk as the run stops is not retried, it ends
            // its thread); extras are left alone on a run that did not finish.
        }

        result.FilesSkipped = unchanged;
        result.FoldersRead = walk.Progress.Folders;
        result.DestinationFoldersRead = destinationRead;
        // Only a walk that saw every folder can tell which ones the index should forget.
        if (index != null && listErrors == 0 && !ct.IsCancellationRequested)
        {
            index.Retain(visited.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (verify) index.VerifiedUtc = DateTime.UtcNow;
        }
        run.Finish();
        // A full read that went everywhere: the .gz files found there and those this run wrote.
        if (verify && listErrors == 0 && !ct.IsCancellationRequested)
            result.DestinationCompressed = new CompressionTotal(gzFiles + result.FilesCompressed, gzOriginal + result.CompressedOriginal, gzStored + result.CompressedStored);
        if (listErrors == 0 && !ct.IsCancellationRequested)
        {
            result.SourceTotal = new TreeTotal(sourceFiles, sourceBytes, sourceBytes);
            // What the destination held of the source's files, and what this run wrote there: read from the
            // destination on a full check, taken from the index otherwise (where a .gz counts as large as its
            // source, so what the files take there is known only on a full check).
            var written = result.BytesCopied - result.CompressedOriginal + result.CompressedStored;
            result.DestinationTotal = new TreeTotal(unchanged + result.FilesCopied, unchangedBytes + result.BytesCopied, unchangedStored + written);
            result.DestinationOther = new TreeTotal(keptFiles, keptBytes, keptBytes);
        }
        return result;

        // Once the comparison is done: what is left to copy against the space the destination has.
        void CheckSpace()
        {
            long? free;
            try
            {
                using var target = openTarget();
                free = FreeSpace(target);
            }
            catch (Exception e) when (IsIo(e))
            {
                return;
            }
            var left = walk.Progress.BytesToCopy - run.BytesCopied;
            if (free is not { } f || left <= f) return;
            result.SpaceShort = new SpaceShortfall(left, f);
            log($"Not enough space in the destination: {left} bytes left to copy, {f} free");
        }

        // A listing that fails on a dropped connection is tried again at once, as a copy is.
        IReadOnlyList<SyncEntry> Listed(Func<IReadOnlyList<SyncEntry>> list, string display)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return list();
                }
                catch (Exception e) when (IsTransient(e) && attempt < settings.Retries && !ct.IsCancellationRequested)
                {
                    log($"Retry {attempt + 1} after {settings.RetryWaitSeconds}s: listing {display}: {e.Message}");
                    Task.Delay(TimeSpan.FromSeconds(settings.RetryWaitSeconds), ct).Wait(ct);
                }
            }
        }

        // Still unreadable: kept for the second go at the end of the walk, or reported after it.
        // Nothing below the folder is copied or deleted this run.
        void Unread(Exception e, string display, (string Dir, bool New) folder)
        {
            if (IsTransient(e) && !Volatile.Read(ref lastChance))
            {
                unread.Enqueue(folder);
                return;
            }
            Interlocked.Increment(ref listErrors);
            run.Error(new CopyError(display, Code(e), "Listing Directory", e.Message));
        }

        bool SameRoot(ITargetStore target)
        {
            if (index!.Folder("") is not { } known) return false;
            var now = Clean(target.List(""), "", true).Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return now.SetEquals(known.Select(e => e.Name));
        }

        IReadOnlyList<SyncEntry> ReadDestination(ITargetStore target, string dir)
        {
            visited[dir] = true;
            if (!verify && index?.Folder(dir) is { } known) return known;
            var items = Clean(target.List(dir), dir, true).ToList();
            Interlocked.Increment(ref destinationRead);
            index?.SetFolder(dir, items);
            return items;
        }

        void Visit(StorePair pair, (string Dir, bool New) folder, Action<(string, bool)> add)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, isNew) = folder;
            walk.Progress.Folder(pair.Source.Display(dir));
            IReadOnlyList<SyncEntry> source, destination;
            try
            {
                source = Listed(() => pair.Source.List(dir), pair.Source.Display(dir)).Where(e => !walk.Exclusions.Excludes(e.Relative, e.IsDirectory)).ToList();
            }
            catch (Exception e) when (IsIo(e) && dir.Length > 0)
            {
                Unread(e, pair.Source.Display(dir), folder);
                return;
            }
            try
            {
                if (isNew)
                {
                    visited[dir] = true;
                    index?.SetFolder(dir, []);
                    destination = [];
                }
                else
                {
                    destination = Listed(() => ReadDestination(pair.Target, dir), pair.Target.Display(dir)).Where(e => !walk.Exclusions.Excludes(e.Relative, e.IsDirectory)).ToList();
                }
            }
            catch (Exception e) when (IsIo(e) && dir.Length > 0)
            {
                // Without the destination's side nothing in this folder can be told apart.
                Unread(e, pair.Target.Display(dir), folder);
                return;
            }

            var c = SyncPlan.Compare(source, destination, settings.Compress, settings.Encryption != null);
            Interlocked.Add(ref unchanged, c.Unchanged);
            Interlocked.Add(ref unchangedBytes, c.UnchangedBytes);
            Interlocked.Add(ref unchangedStored, c.UnchangedStored);
            foreach (var f in source)
            {
                if (f.IsDirectory || f.Link) continue;
                Interlocked.Increment(ref sourceFiles);
                Interlocked.Add(ref sourceBytes, f.Size);
            }
            if (verify && c.UnchangedCompressed > 0)
            {
                // Read from the destination itself: what each .gz takes there.
                Interlocked.Add(ref gzFiles, c.UnchangedCompressed);
                Interlocked.Add(ref gzOriginal, c.UnchangedCompressedOriginal);
                Interlocked.Add(ref gzStored, c.UnchangedCompressedStored);
            }
            foreach (var x in c.Extras)
            {
                // A folder the mirror deletes is counted while it is deleted, not read twice.
                var (files, bytes) = !x.IsDirectory ? (1, x.Size) : run.DeletesExtras ? (0, 0) : CountTree(pair.Target, x.Relative);
                extras.Enqueue(new SyncExtra(x, files, bytes));
                if (settings.Mode != CopyMode.Mirror)
                {
                    // Copy mode keeps them.
                    Interlocked.Add(ref keptFiles, files);
                    Interlocked.Add(ref keptBytes, bytes);
                }
            }
            foreach (var (sub, exists) in c.Folders)
            {
                if (!exists && !run.CreateDirectory(pair.Target, sub)) continue;
                add((sub, !exists));
            }
            foreach (var copy in c.Copies)
            {
                walk.Progress.Planned(copy.Source.Size);
                queue.Writer.WriteAsync(copy, ct).AsTask().GetAwaiter().GetResult();
            }
        }

        // What an extra folder holds, for the report (a mirror deletes all of it).
        (long Files, long Bytes) CountTree(ITargetStore target, string dir)
        {
            long files = 0, bytes = 0;
            var pending = new Stack<string>();
            pending.Push(dir);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var d = pending.Pop();
                IReadOnlyList<SyncEntry> items;
                try
                {
                    items = ReadDestination(target, d);
                }
                catch (Exception e) when (IsIo(e))
                {
                    continue; // counted short; the delete reports what it cannot reach
                }
                foreach (var e in items.Where(e => !walk.Exclusions.Excludes(e.Relative, e.IsDirectory)))
                {
                    if (e.IsDirectory) pending.Push(e.Relative);
                    else
                    {
                        files++;
                        bytes += e.Size;
                    }
                }
            }
            return (files, bytes);
        }
    }

    private sealed class StorePair(ISourceStore source, ITargetStore target) : IDisposable
    {
        public ISourceStore Source { get; } = source;
        public ITargetStore Target { get; } = target;

        public void Dispose()
        {
            Source.Dispose();
            Target.Dispose();
        }
    }

    /// <summary>One run's copies, versions and extras, shared by the planned and the streaming run.</summary>
    /// <param name="trusted">The destination is read from the index, which may miss a file put there since.</param>
    private sealed class Runner(Func<ISourceStore> openSource, Func<ITargetStore> openTarget, SyncSettings settings, ProgressCounter progress,
        Action<string> log, DestinationIndex? index, CancellationToken ct, bool trusted = false, CancellationTokenSource? stop = null)
    {
        private readonly string _versionsRoot = Versions.FolderName + "/" + settings.StartLocal.ToString(Versions.StampFormat, CultureInfo.InvariantCulture);
        private readonly ConcurrentQueue<CopyError> _errors = new();
        private readonly ConcurrentQueue<VersionMove> _archived = new();
        private readonly ConcurrentDictionary<string, Lazy<bool>> _archiveDirs = new(StringComparer.OrdinalIgnoreCase);
        private long _copied, _bytes, _compressed, _compressedOriginal, _compressedStored, _failed, _archivedCount;
        private int _full;

        public long BytesCopied => Interlocked.Read(ref _bytes);

        public SyncResult Result { get; } = new();

        /// <summary>The destination is full: told once, and the run stops.</summary>
        private void Full(ITargetStore target)
        {
            if (Interlocked.Exchange(ref _full, 1) == 1) return;
            var free = FreeSpace(target);
            Result.DestinationFree = free;
            Result.DestinationFull = true;
            log($"Destination full{(free is { } f ? $" ({f} bytes free)" : "")}: the run stops");
            stop?.Cancel();
        }

        /// <summary>Kept for the report and written in the log, which has them all.</summary>
        public void Error(CopyError e)
        {
            _errors.Enqueue(e);
            log($"ERROR {e.Code} ({e.Action}) {e.Path}: {e.Message}");
        }

        public bool CreateDirectory(ITargetStore target, string relative)
        {
            try
            {
                target.CreateDirectory(relative);
                index?.Put(new SyncEntry(relative, true, 0, default));
                return true;
            }
            catch (Exception e) when (IsIo(e))
            {
                Error(new CopyError(target.Display(relative), Code(e), "Creating Directory", e.Message));
                return false;
            }
        }

        /// <summary>Copies what the queue holds until it is completed, on <paramref name="threads"/> connection pairs.</summary>
        public Task CopyAsync(ChannelReader<SyncCopy> queue, int threads) =>
            Task.WhenAll(Enumerable.Range(0, Math.Max(1, threads)).Select(_ => Task.Factory.StartNew(() =>
            {
                var stores = new Connections(openSource, openTarget, settings.Line);
                try
                {
                    while (queue.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
                    {
                        while (queue.TryRead(out var c))
                        {
                            ct.ThrowIfCancellationRequested();
                            // Found full by another thread, which is still asking for the free space before it
                            // stops the run: no further copy is started meanwhile.
                            if (Volatile.Read(ref _full) == 1) throw new OperationCanceledException(ct);
                            CopyOne(stores, c);
                        }
                    }
                }
                finally
                {
                    stores.Dispose();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        private void CopyOne(Connections stores, SyncCopy c)
        {
            bool ok = false, remade = false, resume = false;
            long stored = 0;
            var drops = 0;
            var shown = c.Source.Relative;
            for (var attempt = 0; ; attempt++)
            {
                // Connections are opened by the threads that get work, not before; again after the line dropped.
                var (source, target) = stores.Open(c.Source.Relative);
                shown = source.Display(c.Source.Relative);
                try
                {
                    // A file the index does not know is still kept as a version before it is replaced.
                    var overwrite = c.Overwrite || (trusted && settings.KeepVersions && target.FileExists(c.Target));
                    if (overwrite && settings.KeepVersions && !Archive(target, c.Target, VersionReason.Overwritten, false))
                        break; // never overwrite what could not be kept
                    stored = Copy(source, target, c, settings.Encryption, settings.Throttle, resume, log, ct);
                    ok = true;
                    break;
                }
                // A line that keeps dropping during the same file: after so many times the file is an error like any other.
                catch (Exception e) when (!ct.IsCancellationRequested && stores.CanWait && LinePolicy.IsLineDown(e) && ++drops <= MaxLineDrops)
                {
                    // The connection went with the line: opened again when the line is back (the wait stops the
                    // run once the job's outage has passed), then the file goes on from where it stopped.
                    log($"The line dropped while copying {source.Display(c.Source.Relative)}: {e.Message}");
                    stores.Drop();
                    resume = true;
                    attempt--;
                }
                catch (Exception e) when (IsIo(e) && !ct.IsCancellationRequested)
                {
                    // The index has the folder, the destination no longer (a run stopped before saving the
                    // index, a folder deleted by hand): made again, and the file tried again at once.
                    if (IsGone(e) && !remade && SyncPath.Parent(c.Target) is { Length: > 0 })
                    {
                        remade = true;
                        try
                        {
                            EnsureParent(target, c.Target);
                            attempt--;
                            continue;
                        }
                        catch (Exception x) when (IsIo(x))
                        {
                            // reported as the copy's error below
                        }
                    }
                    // No room left: every other copy would fail the same way, retries and all.
                    if (IsFull(e, target))
                    {
                        Error(new CopyError(source.Display(c.Source.Relative), Code(e), "Copying File", e.Message));
                        Full(target);
                        break;
                    }
                    // A file another program keeps open stays so for longer than the retries wait, and one
                    // moved or deleted from the source does not come back.
                    if (attempt >= settings.Retries || IsLocked(e) || IsGone(e) || IsRefused(e))
                    {
                        Error(new CopyError(source.Display(c.Source.Relative), Code(e), "Copying File", e.Message));
                        break;
                    }
                    log($"Retry {attempt + 1} after {settings.RetryWaitSeconds}s: {source.Display(c.Source.Relative)}: {e.Message}");
                    Task.Delay(TimeSpan.FromSeconds(settings.RetryWaitSeconds), ct).Wait(ct);
                }
            }
            // The index was wrong about this folder, maybe about others: the next run reads the whole destination.
            if (ok && remade) index?.Distrust();
            if (ok)
            {
                Interlocked.Increment(ref _copied);
                Interlocked.Add(ref _bytes, c.Source.Size);
                if (c.Compressed)
                {
                    Interlocked.Increment(ref _compressed);
                    Interlocked.Add(ref _compressedOriginal, c.Source.Size);
                    Interlocked.Add(ref _compressedStored, stored);
                }
                index?.Put(new SyncEntry(c.Target, false, c.Source.Size, c.Source.ModifiedUtc));
                progress.AddFile(c.Source.Size);
                log($"{(c.Overwrite ? "Newer" : "New File")}\t{c.Source.Size}\t{shown}{(c.Compressed || c.Encrypted ? "\t→ " + (c.Compressed ? Compression.Suffix : "") + (c.Encrypted ? AgsCrypt.Suffix : "") : "")}");
            }
            else
            {
                Interlocked.Increment(ref _failed);
            }
        }

        /// <summary>A mirror that deletes its extras rather than keeping them as versions.</summary>
        public bool DeletesExtras => settings.Mode == CopyMode.Mirror && !settings.KeepVersions;

        /// <summary>
        /// Counts the extras and, in a mirror, deletes them or moves them to the versions folder. Over a
        /// network share each request waits on the server, and a run removing years of leftovers would take
        /// days one item at a time: the extras are shared among as many threads as the copy, and so are the
        /// folders inside an extra folder, each read once, its files deleted, then the folder when it is empty.
        /// </summary>
        public void HandleExtras(IEnumerable<SyncExtra> extras, SyncWalkProgress? shown = null)
        {
            var all = extras.ToList();
            foreach (var x in all)
            {
                if (x.Entry.IsDirectory) Result.DirsExtra++;
                // What a deleted folder held is counted below, while it is deleted.
                if (!(x.Entry.IsDirectory && DeletesExtras)) Result.FilesExtra += x.Files;
            }
            if (settings.Mode != CopyMode.Mirror || all.Count == 0) return;
            shown?.StartRemoving(all.Count);
            var deleted = new ConcurrentQueue<string>();
            long deletedCount = 0, filesInFolders = 0;

            // A whole extra done: told in the log, the report and the index.
            void Done(ITargetStore target, Removal root)
            {
                var x = root.Extra;
                if (!root.Failed)
                {
                    log($"*EXTRA {(x.Entry.IsDirectory ? "Dir" : "File")}\t{(x.Entry.IsDirectory ? root.Bytes : x.Bytes)}\t{target.Display(x.Entry.Relative)}\tdeleted");
                    index?.Remove(x.Entry.Relative, x.Entry.IsDirectory);
                    if (Interlocked.Increment(ref deletedCount) <= RunReport.MaxListedItems) deleted.Enqueue(target.Display(x.Entry.Relative));
                }
                shown?.Removed();
            }

            // One listing or one subfolder less to wait for: the folder goes once it has none.
            void Finish(ITargetStore target, Removal node)
            {
                while (Interlocked.Decrement(ref node.Pending) == 0)
                {
                    if (!node.Failed)
                    {
                        try
                        {
                            target.Delete(node.Relative, true);
                        }
                        catch (Exception e) when (IsGone(e))
                        {
                            // gone already: what the mirror wanted
                        }
                        catch (Exception e) when (IsIo(e))
                        {
                            Failed(target, node, node.Relative, e);
                        }
                    }
                    if (node.Parent is not { } parent)
                    {
                        Done(target, node);
                        return;
                    }
                    if (node.Failed) parent.Failed = true;
                    node = parent;
                }
            }

            void Failed(ITargetStore target, Removal node, string relative, Exception e)
            {
                node.Failed = true;
                Error(new CopyError(target.Display(relative), Code(e), "Deleting Extra", e.Message));
            }

            void Visit(LazyTarget state, Removal? item, Action<Removal?> add)
            {
                ct.ThrowIfCancellationRequested();
                if (item == null)
                {
                    foreach (var x in all) add(new Removal(x, null, x.Entry.Relative));
                    return;
                }
                var target = state.Target;
                shown?.Removing(target.Display(item.Relative));
                if (item.Parent == null && !(item.Extra.Entry.IsDirectory && DeletesExtras))
                {
                    // A file, or anything moved whole to the versions folder.
                    item.Failed = !RemoveExtra(target, item.Extra);
                    if (!item.Failed && !settings.KeepVersions) shown?.FileDeleted();
                    if (settings.KeepVersions) shown?.Removed();
                    else Done(target, item);
                    return;
                }

                IReadOnlyList<SyncEntry> items;
                try
                {
                    items = target.List(item.Relative);
                }
                catch (DirectoryNotFoundException)
                {
                    items = []; // gone already
                }
                catch (Exception e) when (IsIo(e))
                {
                    Failed(target, item, item.Relative, e);
                    items = [];
                }
                var root = item.Root;
                var folders = items.Where(e => e.IsDirectory).ToList();
                Interlocked.Add(ref item.Pending, folders.Count);
                foreach (var f in items.Where(e => !e.IsDirectory))
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref filesInFolders);
                    Interlocked.Add(ref root.Bytes, f.Size);
                    try
                    {
                        target.Delete(f.Relative, false);
                        shown?.FileDeleted();
                    }
                    catch (Exception e) when (IsGone(e))
                    {
                        // gone already
                    }
                    catch (Exception e) when (IsIo(e))
                    {
                        Failed(target, item, f.Relative, e);
                    }
                }
                foreach (var d in folders) add(new Removal(item.Extra, item, d.Relative));
                Finish(target, item);
            }

            try
            {
                ParallelWalk.Run<LazyTarget, Removal?>(null, settings.Threads, () => new LazyTarget(openTarget), Visit, ct);
            }
            finally
            {
                Result.FilesExtra += filesInFolders;
                Result.DeletedCount += deletedCount;
                Result.Deleted.AddRange(deleted.Take(RunReport.MaxListedItems - Result.Deleted.Count));
                shown?.DoneRemoving();
            }
        }

        /// <summary>Deletes one extra file, or moves a file or folder to the versions folder.</summary>
        private bool RemoveExtra(ITargetStore target, SyncExtra x)
        {
            try
            {
                if (settings.KeepVersions)
                {
                    if (!Archive(target, x.Entry.Relative, VersionReason.Deleted, x.Entry.IsDirectory)) return false;
                }
                else
                {
                    target.Delete(x.Entry.Relative, x.Entry.IsDirectory);
                }
                if (settings.KeepVersions) index?.Remove(x.Entry.Relative, x.Entry.IsDirectory);
                return true;
            }
            catch (Exception e) when (IsGone(e))
            {
                // Gone already (the index still had it): nothing left to delete.
                if (settings.KeepVersions) index?.Remove(x.Entry.Relative, x.Entry.IsDirectory);
                return true;
            }
            catch (Exception e) when (IsIo(e))
            {
                Error(new CopyError(target.Display(x.Entry.Relative), Code(e), "Deleting Extra", e.Message));
                return false;
            }
        }

        /// <summary>An extra, or a folder inside an extra folder, being deleted.</summary>
        private sealed class Removal(SyncExtra extra, Removal? parent, string relative)
        {
            public SyncExtra Extra { get; } = extra;
            public Removal? Parent { get; } = parent;
            public string Relative { get; } = relative;
            public Removal Root => Parent?.Root ?? this;
            /// <summary>Its own listing, then one per subfolder still to delete.</summary>
            public int Pending = 1;
            public volatile bool Failed;
            /// <summary>Root only: what the deleted folder held.</summary>
            public long Bytes;
        }

        /// <summary>A thread's own connection, opened when it first gets work.</summary>
        private sealed class LazyTarget(Func<ITargetStore> open) : IDisposable
        {
            private ITargetStore? _target;
            public ITargetStore Target => _target ??= open();
            public void Dispose() => _target?.Dispose();
        }

        private bool Archive(ITargetStore target, string relative, VersionReason reason, bool isDirectory)
        {
            var to = _versionsRoot + "/" + relative;
            try
            {
                EnsureParent(target, to);
                try
                {
                    target.Move(relative, to);
                }
                catch (Exception e) when (IsIo(e) && !IsGone(e) && Taken(target, to))
                {
                    // The name is taken in this run's versions: a share that tells case apart (a NAS) can hold
                    // "Word" and "word" side by side, and Windows sees both as one name. The next free "Word (2)".
                    for (var n = 2; ; n++)
                    {
                        var numbered = Numbered(to, n, isDirectory);
                        if (Taken(target, numbered)) continue;
                        target.Move(relative, numbered);
                        to = numbered;
                        break;
                    }
                }
                Interlocked.Increment(ref _archivedCount);
                if (_archived.Count < RunReport.MaxListedItems) _archived.Enqueue(new VersionMove(target.Display(relative), relative, isDirectory, reason));
                log($"Archived\t\t{target.Display(relative)}\t→ {target.Display(to)}");
                return true;
            }
            catch (Exception e) when (IsGone(e) && Missing(target, relative, isDirectory))
            {
                return true; // nothing there to keep
            }
            catch (Exception e) when (IsIo(e))
            {
                Error(new CopyError(target.Display(relative), Code(e), "→ " + Versions.FolderName, e.Message));
                return false;
            }
        }

        /// <summary>Whether a file or a folder already has this name.</summary>
        private static bool Taken(ITargetStore target, string relative) => target.FileExists(relative) || !Missing(target, relative, true);

        /// <summary>"a/Word" → "a/Word (2)", "a/y.txt" → "a/y (2).txt".</summary>
        private static string Numbered(string relative, int n, bool isDirectory)
        {
            var parent = SyncPath.Parent(relative);
            var name = relative[(string.IsNullOrEmpty(parent) ? 0 : parent.Length + 1)..];
            var dot = isDirectory ? -1 : name.LastIndexOf('.');
            name = dot > 0 ? $"{name[..dot]} ({n}){name[dot..]}" : $"{name} ({n})";
            return SyncPath.Join(parent ?? "", name);
        }

        private static bool Missing(ITargetStore target, string relative, bool isDirectory)
        {
            if (!isDirectory) return !target.FileExists(relative);
            try
            {
                target.List(relative);
                return false;
            }
            catch (Exception e) when (IsGone(e))
            {
                return true;
            }
        }

        private void EnsureParent(ITargetStore target, string relative)
        {
            var parent = SyncPath.Parent(relative);
            if (string.IsNullOrEmpty(parent)) return;
            // Create each level once; CreateDirectory is a no-op on folders that exist. A thread moving into
            // the same folder waits for the one creating it, and one that failed lets the next try again.
            var created = _archiveDirs.GetOrAdd(parent, p => new Lazy<bool>(() =>
            {
                var path = "";
                foreach (var part in p.Split('/'))
                {
                    path = SyncPath.Join(path, part);
                    target.CreateDirectory(path);
                }
                return true;
            }));
            try
            {
                _ = created.Value;
            }
            catch
            {
                _archiveDirs.TryRemove(new KeyValuePair<string, Lazy<bool>>(parent, created));
                throw;
            }
        }

        public SyncResult Finish()
        {
            Result.FilesCopied = _copied;
            Result.BytesCopied = _bytes;
            Result.FilesCompressed = _compressed;
            Result.CompressedOriginal = _compressedOriginal;
            Result.CompressedStored = _compressedStored;
            Result.FilesFailed = _failed;
            Result.ArchivedCount = _archivedCount;
            Result.Archived.AddRange(_archived.Take(RunReport.MaxListedItems));
            Result.Errors.AddRange(_errors.Take(ErrorCollector.MaxErrors));
            Result.ErrorCount = _errors.Count;
            if (_archivedCount > 0) Result.VersionsFolder = _versionsRoot;
            return Result;
        }
    }

    private const int MaxLineDrops = 20;

    /// <summary>
    /// One copy thread's connections: opened when first needed, dropped when the line goes, opened again when it
    /// comes back within the job's outage (the wait throws once it has passed, which stops the run).
    /// </summary>
    private sealed class Connections(Func<ISourceStore> openSource, Func<ITargetStore> openTarget, LinePolicy line) : IDisposable
    {
        private ISourceStore? _source;
        private ITargetStore? _target;

        public bool CanWait => line.Outage > TimeSpan.Zero;

        public (ISourceStore Source, ITargetStore Target) Open(string what)
        {
            if (_source == null || _target == null)
            {
                line.Run(() =>
                {
                    _source ??= openSource();
                    _target ??= openTarget();
                }, "connecting for " + what, Drop);
            }
            return (_source!, _target!);
        }

        public void Drop()
        {
            try { _source?.Dispose(); } catch (Exception e) when (IsIo(e) || LinePolicy.IsLineDown(e)) { }
            try { _target?.Dispose(); } catch (Exception e) when (IsIo(e) || LinePolicy.IsLineDown(e)) { }
            _source = null;
            _target = null;
        }

        public void Dispose() => Drop();
    }

    /// <param name="resume">The line dropped during this file: what its temporary file holds is kept and the rest added, where that can be done.</param>
    /// <returns>The bytes written to the destination.</returns>
    private static long Copy(ISourceStore source, ITargetStore target, SyncCopy c, CryptKey? key, Throttle throttle, bool resume, Action<string> log, CancellationToken ct)
    {
        var temp = c.Target + TempSuffix;
        try
        {
            // Plain copies only: a compressed or encrypted file is written again whole.
            if (resume && !c.Compressed && !c.Encrypted && ResumeCopy(source, target, c, temp, throttle, log, ct) is { } resumed)
            {
                target.Replace(temp, c.Target);
                target.SetModified(c.Target, c.Source.ModifiedUtc);
                return resumed;
            }
            long written;
            using (var input = throttle.Wrap(source.OpenRead(c.Source.Relative), ct))
            using (var output = new CountingStream(target.Create(temp)))
            {
                // Compressed first, then encrypted: encrypted data does not compress.
                using (var sealedOutput = c.Encrypted ? AgsCrypt.Encrypt(output, key ?? throw new InvalidOperationException("No encryption key.")) : null)
                {
                    var plain = sealedOutput ?? output;
                    if (c.Compressed)
                    {
                        using (var gzip = AgsGzip.Create(plain))
                            input.CopyToAsync(gzip, 1 << 16, ct).GetAwaiter().GetResult();
                    }
                    else
                    {
                        input.CopyToAsync(plain, 1 << 16, ct).GetAwaiter().GetResult();
                    }
                }
                written = output.Written;
            }
            target.Replace(temp, c.Target);
            target.SetModified(c.Target, c.Source.ModifiedUtc);
            return written;
        }
        catch (Exception e) when (!LinePolicy.IsLineDown(e))
        {
            // With the line down the temporary file stays, for the copy to go on from it.
            try { target.Delete(temp, false); } catch (Exception d) when (IsIo(d) || LinePolicy.IsLineDown(d)) { }
            throw;
        }
    }

    /// <summary>
    /// Adds to a temporary file a dropped line left what the source has past it; null when that cannot be done
    /// (no such file, a store that cannot append, a source that cannot seek), and the copy starts again.
    /// </summary>
    private static long? ResumeCopy(ISourceStore source, ITargetStore target, SyncCopy c, string temp, Throttle throttle, Action<string> log, CancellationToken ct)
    {
        var output = target.OpenAppend(temp, out var have);
        if (output == null) return null;
        using (output)
        {
            if (have <= 0 || have > c.Source.Size) return null;
            using var input = source.OpenRead(c.Source.Relative);
            if (!input.CanSeek) return null;
            input.Seek(have, SeekOrigin.Begin);
            log($"Going on from {have} bytes: {source.Display(c.Source.Relative)}");
            using var capped = throttle.Wrap(input, ct);
            capped.CopyToAsync(output, 1 << 16, ct).GetAwaiter().GetResult();
            return have + (output.CanSeek ? output.Length - have : c.Source.Size - have);
        }
    }

    /// <summary>Deletes version folders older than the retention; returns how many.</summary>
    public static int RemoveExpiredVersions(ITargetStore target, int retentionDays, Action<string> log)
    {
        IReadOnlyList<SyncEntry> folders;
        try
        {
            folders = target.List(Versions.FolderName);
        }
        catch (Exception e) when (IsIo(e))
        {
            return 0; // no versions yet
        }
        var removed = 0;
        foreach (var name in Versions.Expired(folders.Where(f => f.IsDirectory).Select(f => f.Name), DateTime.Now, retentionDays))
        {
            try
            {
                target.Delete(Versions.FolderName + "/" + name, true);
                removed++;
            }
            catch (Exception e) when (IsIo(e))
            {
                log($"Cannot delete old versions {name}: {e.Message}");
            }
        }
        return removed;
    }

    /// <summary>Errors of a single item, which the run reports and goes on from (SFTP errors included).</summary>
    public static bool IsIo(Exception e) =>
        e is IOException or UnauthorizedAccessException || e.GetType().Namespace?.StartsWith("Renci.SshNet", StringComparison.Ordinal) == true;

    /// <summary>
    /// A failure that may pass: a dropped or refused connection, a busy server. A folder that is not there
    /// or that the account may not read fails again the same way, at once.
    /// </summary>
    public static bool IsTransient(Exception e) =>
        IsIo(e) && !IsRefused(e) && e is not (UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException or PathTooLongException);

    /// <summary>A name or a link refused on purpose: the same at every attempt, reported at once.</summary>
    public static bool IsRefused(Exception e) => e is UnsafeNameException or UntrustedLinkException;

    /// <summary>A stream written through, counting the bytes; closes the one it wraps.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Written { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Written += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            Written += buffer.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await inner.WriteAsync(buffer, ct).ConfigureAwait(false);
            Written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Disk full or quota used up (codes 112, 39, 1295), or another write error with no room left in the
    /// destination: a NAS that is full may answer 1450 (insufficient system resources) instead.
    /// </summary>
    private static bool IsFull(Exception e, ITargetStore target) =>
        e is IOException && ((e.HResult & 0xFFFF) is 112 or 39 or 1295 || FreeSpace(target) is < DiskSpace.FullBelow);

    private static long? FreeSpace(ITargetStore target)
    {
        try
        {
            return target.FreeSpace();
        }
        catch (Exception e) when (IsIo(e))
        {
            return null;
        }
    }

    /// <summary>Not there: the file, or a folder on the way to it (codes 2 and 3).</summary>
    public static bool IsGone(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 2 or 3;

    private static int Code(Exception e) => e is UnauthorizedAccessException ? 5 : e.HResult & 0xFFFF;

    /// <summary>Sharing or lock violation: another program has the file open.</summary>
    private static bool IsLocked(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 32 or 33;
}
