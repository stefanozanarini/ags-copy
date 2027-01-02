using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.Core.Sync;

public sealed class BackupCopySettings
{
    /// <summary>Folders copied at the same time, each with its own connections.</summary>
    public int Threads { get; init; } = 4;

    /// <summary>
    /// Days the copy keeps what the job it copies no longer has: its folders of versions, the chains of a VM backup,
    /// and (when the job keeps no versions) its own versions of what the copy deletes or replaces. 0 = for ever.
    /// </summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>
    /// The job copied keeps no versions: what it deleted or replaced goes to the copy's own versions folder, for
    /// <see cref="RetentionDays"/>, instead of being deleted from the copy.
    /// </summary>
    public bool OwnVersions { get; init; }

    public DateTime StartLocal { get; init; } = DateTime.Now;

    /// <summary>The copy's own key, when it encrypts a job that does not: every file is written name.agsenc.</summary>
    public CryptKey? Encrypt { get; init; }

    /// <summary>The keys of the job copied: its .agsenc files are authenticated as they are copied. Null: not checked.</summary>
    public Func<byte[], int, IEnumerable<CryptKey>>? Keys { get; init; }

    public LinePolicy Line { get; init; } = LinePolicy.None;
    public Throttle Throttle { get; init; } = Throttle.Off;

    /// <summary>Blocks of a disk image written between two records of where the copy stands (at most 30 s apart too).</summary>
    public int CheckpointBlocks { get; init; } = 64;
}

public sealed class BackupCopyResult
{
    public long FilesCopied;
    public long BytesCopied;
    public long FilesUnchanged;
    /// <summary>Files checked on the way (AGS-Copy's .gz and .agsenc, the blocks of disk images).</summary>
    public long FilesVerified;
    public long FilesDamaged;
    public long Deleted;
    public long Archived;
    public int VersionsRemoved;
    public int VmFolders;
    public long VmBlocksCopied;
    public int ChainsRemoved;
    public List<CopyError> Errors { get; } = [];
    public long ErrorCount;
    public List<string> Notes { get; } = [];
}

/// <summary>
/// The backup copy: what a job wrote in its destination, copied to another destination without going back to the
/// job's sources, and checked on the way.
/// <list type="bullet">
/// <item>The tree is copied as it is (.gz, .agsenc, the versions folder): a file is copied when the copy lacks it
/// or it differs in size or time. An AGS-Copy .gz is checked against its CRC-32 and an .agsenc file part by part as
/// the data passes; a file that fails is not copied and is reported.</item>
/// <item>Folders of versions are copied once and stay until the copy's retention, whatever the job does with
/// them. What the job deleted leaves the copy too, or goes to the copy's own versions when the job keeps none.</item>
/// <item>A VM backup (a folder with agscopy-vm.json) is copied by block: only the 4 MiB blocks of each .vhd whose
/// hash in its .blocks differs from the copy's, each checked against that hash, then the new reverse deltas, the
/// hashes and the manifest last. Until then a marker says the copy of that VM is not complete. A VM whose backup
/// was cut short (a pending point) is left for the next copy. Chains the job removed stay for the copy's retention.</item>
/// </list>
/// The job's destination is only read.
/// </summary>
public static class BackupCopy
{
    public const string VmManifestName = "agscopy-vm.json";

    /// <summary>In a VM's folder of the copy while its blocks are being written: that copy is not whole.</summary>
    public const string VmIncompleteMarker = "agscopy-copy.incomplete";

    private const int BlockSize = 4 << 20;
    private const int MaxLineDrops = 20;
    private static readonly byte[] ZeroBlockHash = SHA256.HashData(new byte[BlockSize]);

    public static BackupCopyResult Run(Func<ISourceStore> openSource, Func<ITargetStore> openTarget, BackupCopySettings settings,
        Action<string> log, Action<long>? progress, CancellationToken ct)
    {
        var run = new Runner(settings, log, progress, ct);
        using (var check = openTarget())
            check.CreateDirectory("");
        ParallelWalk.Run("", Math.Max(1, settings.Threads), () => new Connections(openSource, openTarget, settings.Line), run.Folder, ct);
        ct.ThrowIfCancellationRequested();
        if (settings.RetentionDays > 0)
        {
            using var target = openTarget();
            run.Result.VersionsRemoved = SyncEngine.RemoveExpiredVersions(target, settings.RetentionDays, log);
        }
        run.Result.Errors.AddRange(run.ErrorsSeen.Take(ErrorCollector.MaxErrors));
        run.Result.ErrorCount = run.ErrorsSeen.Count;
        return run.Result;
    }

    /// <summary>A thread's connections to both destinations: opened again when the line comes back.</summary>
    private sealed class Connections(Func<ISourceStore> openSource, Func<ITargetStore> openTarget, LinePolicy line) : IDisposable
    {
        private ISourceStore? _source;
        private ITargetStore? _target;

        public bool CanWait => line.Outage > TimeSpan.Zero;

        public (ISourceStore Source, ITargetStore Target) Open(string what)
        {
            if (_source == null || _target == null)
                line.Run(() =>
                {
                    _source ??= openSource();
                    _target ??= openTarget();
                }, "connecting for " + what, Drop);
            return (_source!, _target!);
        }

        public void Drop()
        {
            try { _source?.Dispose(); } catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e)) { }
            try { _target?.Dispose(); } catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e)) { }
            _source = null;
            _target = null;
        }

        public void Dispose() => Drop();
    }

    private sealed class Runner(BackupCopySettings settings, Action<string> log, Action<long>? progress, CancellationToken ct)
    {
        public BackupCopyResult Result { get; } = new();
        public ConcurrentQueue<CopyError> ErrorsSeen { get; } = new();
        private readonly string _ownVersions = Versions.FolderName + "/" + settings.StartLocal.ToString(Versions.StampFormat, CultureInfo.InvariantCulture);

        private void Error(string path, Exception e, string action)
        {
            ErrorsSeen.Enqueue(new CopyError(path, e is UnauthorizedAccessException ? 5 : e.HResult & 0xFFFF, action, e.Message));
            log($"ERROR ({action}) {path}: {e.Message}");
        }

        private void Error(string path, string action, string message)
        {
            ErrorsSeen.Enqueue(new CopyError(path, 0, action, message));
            log($"ERROR ({action}) {path}: {message}");
        }

        /// <summary>Runs <paramref name="step"/> with the thread's connections, opening them again when the line drops.</summary>
        private T WithLine<T>(Connections c, string what, Func<ISourceStore, ITargetStore, T> step)
        {
            for (var drops = 0; ; drops++)
            {
                var (source, target) = c.Open(what);
                try
                {
                    return step(source, target);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && c.CanWait && LinePolicy.IsLineDown(e) && drops < MaxLineDrops)
                {
                    log($"The line dropped ({what}): {e.Message}");
                    c.Drop();
                }
            }
        }

        private static bool InVersions(string relative) =>
            relative.Equals(Versions.FolderName, StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith(Versions.FolderName + "/", StringComparison.OrdinalIgnoreCase);

        /// <summary>Written by the engine while it works, or set aside by an archive check: not part of the backup.</summary>
        private static bool Skipped(SyncEntry e) =>
            e.Link || !e.IsDirectory && (e.Name.EndsWith(SyncEngine.TempSuffix, StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(ArchiveCheck.DamagedSuffix, StringComparison.OrdinalIgnoreCase));

        private string TargetName(string relative) => settings.Encrypt != null ? relative + AgsCrypt.Suffix : relative;

        public void Folder(Connections c, string dir, Action<string> add)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<SyncEntry> source, target;
            try
            {
                (source, target) = WithLine(c, dir, (s, t) => (s.List(dir), ListOrEmpty(t, dir)));
            }
            catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e))
            {
                Error(dir.Length == 0 ? "(root)" : dir, e, "Listing");
                return;
            }
            if (source.Any(e => !e.IsDirectory && e.Name.Equals(VmManifestName, StringComparison.OrdinalIgnoreCase)))
            {
                VmFolder(c, dir);
                return;
            }

            var theirs = target.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var immutable = InVersions(dir);
            foreach (var e in source.Where(e => !Skipped(e)))
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsDirectory)
                {
                    matched.Add(e.Name);
                    add(e.Relative);
                    continue;
                }
                var name = TargetName(e.Name);
                matched.Add(name);
                theirs.TryGetValue(name, out var have);
                // A folder of versions does not change once written: copied when missing only.
                var same = have is { IsDirectory: false } && (immutable
                    || Math.Abs((have.ModifiedUtc - e.ModifiedUtc).TotalSeconds) <= 2 && (settings.Encrypt != null || have.Size == e.Size));
                if (same)
                {
                    Interlocked.Increment(ref Result.FilesUnchanged);
                    continue;
                }
                CopyFile(c, e, SyncPath.Join(dir, name), have != null);
            }
            // What the job no longer has: folders of versions stay for the retention, the rest goes (or is kept as a version).
            foreach (var x in target.Where(x => !matched.Contains(x.Name) && !Skipped(x)))
            {
                if (dir.Length == 0 && x.Name.Equals(Versions.FolderName, StringComparison.OrdinalIgnoreCase)) continue;
                if (immutable) continue;
                // A VM backup the job no longer has stays: its chains are what the copy is for.
                if (x.IsDirectory && IsVmFolder(c, x.Relative)) continue;
                Extra(c, x);
            }
        }

        private bool IsVmFolder(Connections c, string relative)
        {
            try
            {
                return WithLine(c, relative, (_, t) => t.FileExists(SyncPath.Join(relative, VmManifestName)));
            }
            catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e))
            {
                return true;
            }
        }

        private static IReadOnlyList<SyncEntry> ListOrEmpty(ITargetStore t, string dir)
        {
            try
            {
                return t.List(dir);
            }
            catch (DirectoryNotFoundException)
            {
                return [];
            }
        }

        private void Extra(Connections c, SyncEntry x)
        {
            try
            {
                WithLine(c, x.Relative, (_, t) =>
                {
                    if (settings.OwnVersions)
                    {
                        var to = _ownVersions + "/" + x.Relative;
                        if (ParentOf(to) is { Length: > 0 } parent) t.CreateDirectory(parent);
                        t.Move(x.Relative, to);
                        Interlocked.Increment(ref Result.Archived);
                        log($"*EXTRA moved to versions\t{x.Relative}");
                    }
                    else
                    {
                        t.Delete(x.Relative, x.IsDirectory);
                        Interlocked.Increment(ref Result.Deleted);
                        log($"*EXTRA deleted\t{x.Relative}");
                    }
                    return 0;
                });
            }
            catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e))
            {
                Error(x.Relative, e, "Deleting");
            }
        }

        private void CopyFile(Connections c, SyncEntry e, string targetRelative, bool replaces)
        {
            try
            {
                var outcome = WithLine(c, e.Relative, (s, t) => CopyOne(s, t, e, targetRelative, replaces));
                if (outcome is { } damage)
                {
                    Interlocked.Increment(ref Result.FilesDamaged);
                    Error(e.Relative, "Checking", damage + ": not copied; the copy keeps what it had");
                    return;
                }
                Interlocked.Increment(ref Result.FilesCopied);
                Interlocked.Add(ref Result.BytesCopied, e.Size);
                progress?.Invoke(e.Size);
                log($"{(replaces ? "Newer" : "New File")}\t{e.Size}\t{e.Relative}");
            }
            catch (Exception x) when (SyncEngine.IsIo(x) || LinePolicy.IsLineDown(x))
            {
                Error(e.Relative, x, "Copying File");
            }
        }

        /// <returns>Null when copied; what is wrong with the file when it failed its check (nothing replaced then).</returns>
        private string? CopyOne(ISourceStore source, ITargetStore target, SyncEntry e, string targetRelative, bool replaces)
        {
            var temp = targetRelative + SyncEngine.TempSuffix;
            if (ParentOf(targetRelative) is { Length: > 0 } parent) target.CreateDirectory(parent);
            var check = Checker(e.Name);
            try
            {
                string? damage;
                using (var input = settings.Throttle.Wrap(source.OpenRead(e.Relative), ct))
                {
                    using var output = target.Create(temp);
                    using (var sealedOutput = settings.Encrypt is { } key ? AgsCrypt.Encrypt(output, key) : null)
                        damage = Tee(input, sealedOutput ?? output, check);
                }
                // "": a file AGS-Copy did not write (a .gz from a source), copied unchecked.
                var plainCopy = damage == "";
                if (plainCopy) damage = null;
                if (damage != null)
                {
                    target.Delete(temp, false);
                    return damage;
                }
                if (check != null && !plainCopy) Interlocked.Increment(ref Result.FilesVerified);
                if (replaces && settings.OwnVersions && target.FileExists(targetRelative))
                {
                    var to = _ownVersions + "/" + targetRelative;
                    if (ParentOf(to) is { Length: > 0 } vp) target.CreateDirectory(vp);
                    target.Move(targetRelative, to);
                    Interlocked.Increment(ref Result.Archived);
                }
                target.Replace(temp, targetRelative);
                target.SetModified(targetRelative, e.ModifiedUtc);
                return null;
            }
            catch (Exception x) when (!LinePolicy.IsLineDown(x))
            {
                try { target.Delete(temp, false); } catch (Exception d) when (SyncEngine.IsIo(d) || LinePolicy.IsLineDown(d)) { }
                throw;
            }
        }

        /// <summary>The check of a file as its data passes: null for files AGS-Copy cannot check.</summary>
        private Func<Stream, string?>? Checker(string name)
        {
            if (name.EndsWith(AgsCrypt.Suffix, StringComparison.OrdinalIgnoreCase))
            {
                if (settings.Keys is not { } keys) return null;
                var gz = name[..^AgsCrypt.Suffix.Length].EndsWith(Compression.Suffix, StringComparison.OrdinalIgnoreCase);
                return s => AgsCrypt.Check(s, keys, gz ? plain => AgsGzip.Check(plain) == GzipDamage.None : null) switch
                {
                    CryptDamage.None => null,
                    CryptDamage.NotEncrypted => "",
                    var d => "encrypted file " + d,
                };
            }
            if (!name.EndsWith(Compression.Suffix, StringComparison.OrdinalIgnoreCase)) return null;
            return s =>
            {
                // A .gz copied as it was from a source is not AGS-Copy's: its contents are not checked.
                var peek = new PeekStream(s);
                if (!AgsGzip.IsMarked(peek)) return "";
                peek.Rewind();
                return AgsGzip.Check(peek) is var d and not GzipDamage.None ? "compressed file " + d : null;
            };
        }

        /// <summary>
        /// Copies <paramref name="input"/> to <paramref name="output"/>; with a check, the same bytes also go through it
        /// on another thread. Returns what the check found wrong, or null.
        /// </summary>
        private string? Tee(Stream input, Stream output, Func<Stream, string?>? check)
        {
            if (check == null)
            {
                input.CopyToAsync(output, 1 << 16, ct).GetAwaiter().GetResult();
                return null;
            }
            using var pipe = new ChunkPipe(64);
            var checking = Task.Run(() =>
            {
                try
                {
                    return check(pipe);
                }
                catch (Exception e)
                {
                    return e.Message;
                }
                finally
                {
                    // What is left unread (a .gz not AGS-Copy's, a check that gave up) is drained, so the copy never waits on it.
                    try { pipe.CopyTo(Stream.Null); } catch (EndOfStreamException) { }
                }
            });
            try
            {
                var buffer = new byte[1 << 16];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, n);
                    pipe.Add(buffer.AsSpan(0, n).ToArray(), ct);
                }
                pipe.Complete();
            }
            catch (Exception)
            {
                pipe.Abort();
                try { checking.GetAwaiter().GetResult(); } catch (Exception) { }
                throw;
            }
            return checking.GetAwaiter().GetResult();
        }

        // ---- VM backups ----

        private void VmFolder(Connections c, string dir)
        {
            try
            {
                var note = WithLine(c, dir, (s, t) => CopyVm(s, t, dir));
                if (note != null)
                {
                    lock (Result.Notes) Result.Notes.Add(note);
                    log(note);
                }
                else Interlocked.Increment(ref Result.VmFolders);
            }
            catch (Exception e) when (SyncEngine.IsIo(e) || LinePolicy.IsLineDown(e) || e is JsonException or InvalidDataException)
            {
                Error(dir, e, "Copying VM backup");
            }
        }

        /// <returns>A note when the VM is left for the next copy; null when it was copied.</returns>
        private string? CopyVm(ISourceStore source, ITargetStore target, string dir)
        {
            JsonObject manifest;
            using (var m = source.OpenRead(SyncPath.Join(dir, VmManifestName)))
                manifest = JsonNode.Parse(m) as JsonObject ?? throw new InvalidDataException("Not a VM backup manifest");
            var display = dir.Length == 0 ? "(root)" : dir;
            if (manifest["pending"] is JsonObject)
                return $"{display}: the VM's last backup did not finish; its copy waits for the next one that does";
            var weeks = manifest["weeks"] as JsonArray ?? [];
            var folders = weeks.Select(w => w?["folder"]?.GetValue<string>() ?? "").ToList();
            if (folders.Any(f => !PathUtil.IsPlainName(f))) throw new InvalidDataException($"{display}: the manifest names a folder outside");

            target.CreateDirectory(dir);
            using (var marker = target.Create(SyncPath.Join(dir, VmIncompleteMarker)))
                marker.Write(System.Text.Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("o")));

            // The chains already in the copy, oldest first: a new chain starts from the one before it.
            var copied = OldWeeks(target, dir).Select(f => SyncPath.Join(dir, f)).ToList();
            foreach (var w in weeks.OfType<JsonObject>())
            {
                ct.ThrowIfCancellationRequested();
                var folder = SyncPath.Join(dir, w["folder"]!.GetValue<string>());
                target.CreateDirectory(folder);
                var files = source.List(folder);
                var disks = (w["disks"] as JsonArray ?? []).Select(d => d?["file"]?.GetValue<string>() ?? "").ToList();
                if (disks.Any(f => !PathUtil.IsPlainName(f))) throw new InvalidDataException($"{folder}: the manifest names a file outside");
                var seed = copied.LastOrDefault(f => !f.Equals(folder, StringComparison.OrdinalIgnoreCase));
                foreach (var disk in disks) CopyDisk(source, target, folder, disk, seed);
                if (!copied.Contains(folder, StringComparer.OrdinalIgnoreCase)) copied.Add(folder);
                // The rest of the chain: the VM's description, and each point's reverse delta (written once).
                foreach (var f in files.Where(f => !f.IsDirectory && !Skipped(f) && !disks.Any(d => f.Name.Equals(d, StringComparison.OrdinalIgnoreCase)
                             || f.Name.StartsWith(d + ".blocks", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith(d + ".pending", StringComparison.OrdinalIgnoreCase))))
                    CopyPlain(source, target, f, false);
                if (files.Any(f => f.IsDirectory && f.Name.Equals("points", StringComparison.OrdinalIgnoreCase)))
                {
                    var points = SyncPath.Join(folder, "points");
                    target.CreateDirectory(points);
                    var have = ListOrEmpty(target, points).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in source.List(points).Where(p => !p.IsDirectory && !Skipped(p) && !have.Contains(p.Name)))
                        CopyPlain(source, target, p, true);
                }
            }

            // Chains the job removed stay in the copy until its retention, then go.
            var kept = new List<JsonNode>();
            var now = DateTime.UtcNow;
            JsonObject? old = null;
            try
            {
                using var m = target.OpenRead(SyncPath.Join(dir, VmManifestName));
                old = JsonNode.Parse(m) as JsonObject;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
            }
            foreach (var w in (old?["weeks"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var f = w["folder"]?.GetValue<string>() ?? "";
                if (!PathUtil.IsPlainName(f) || folders.Contains(f, StringComparer.OrdinalIgnoreCase)) continue;
                var last = (w["points"] as JsonArray ?? []).Select(p => p?["utc"]?.GetValue<DateTime>() ?? default).DefaultIfEmpty(default).Max();
                if (settings.RetentionDays > 0 && last < now.AddDays(-settings.RetentionDays))
                {
                    target.Delete(SyncPath.Join(dir, f), true);
                    Interlocked.Increment(ref Result.ChainsRemoved);
                    log($"Chain {SyncPath.Join(dir, f)} removed: past the copy's retention");
                    continue;
                }
                kept.Add(w.DeepClone());
            }
            var merged = (JsonObject)manifest.DeepClone();
            var all = kept.Concat((merged["weeks"] as JsonArray ?? []).Select(n => n!.DeepClone()))
                .OrderBy(n => n?["startUtc"]?.GetValue<DateTime>() ?? default).ToList();
            merged["weeks"] = new JsonArray([.. all]);
            var temp = SyncPath.Join(dir, VmManifestName + SyncEngine.TempSuffix);
            using (var w = target.Create(temp))
                JsonSerializer.Serialize(w, merged, Json.Indented);
            target.Replace(temp, SyncPath.Join(dir, VmManifestName));
            target.Delete(SyncPath.Join(dir, VmIncompleteMarker), false);
            return null;
        }

        /// <summary>The chains the copy's manifest lists, oldest first.</summary>
        private static List<string> OldWeeks(ITargetStore target, string dir)
        {
            try
            {
                using var m = target.OpenRead(SyncPath.Join(dir, VmManifestName));
                return (JsonNode.Parse(m)?["weeks"] as JsonArray ?? []).OfType<JsonObject>()
                    .OrderBy(w => w["startUtc"]?.GetValue<DateTime>() ?? default)
                    .Select(w => w["folder"]?.GetValue<string>() ?? "").Where(PathUtil.IsPlainName).ToList();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidOperationException)
            {
                return [];
            }
        }

        /// <summary>A file copied whole (no check but the ones of <see cref="Checker"/>); with <paramref name="once"/> only when missing.</summary>
        private void CopyPlain(ISourceStore source, ITargetStore target, SyncEntry f, bool once)
        {
            if (!once && target.List(ParentOf(f.Relative) ?? "").FirstOrDefault(x => x.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase)) is { } have
                && have.Size == f.Size && Math.Abs((have.ModifiedUtc - f.ModifiedUtc).TotalSeconds) <= 2)
            {
                Interlocked.Increment(ref Result.FilesUnchanged);
                return;
            }
            var temp = f.Relative + SyncEngine.TempSuffix;
            using (var input = settings.Throttle.Wrap(source.OpenRead(f.Relative), ct))
            using (var output = target.Create(temp))
                input.CopyToAsync(output, 1 << 16, ct).GetAwaiter().GetResult();
            target.Replace(temp, f.Relative);
            target.SetModified(f.Relative, f.ModifiedUtc);
            Interlocked.Increment(ref Result.FilesCopied);
            Interlocked.Add(ref Result.BytesCopied, f.Size);
            progress?.Invoke(f.Size);
        }

        /// <summary>
        /// One disk image: the blocks whose hash differs from the copy's, each read and checked against the job's
        /// hash before it is written; then the hashes. Which blocks are written is saved as it goes (.blocks.copying),
        /// so a copy cut short goes on from there. A disk new to the copy (a new chain) starts from the same disk of the
        /// copy's chain before, copied within the destination, as the job's synthetic full did.
        /// </summary>
        private void CopyDisk(ISourceStore source, ITargetStore target, string folder, string disk, string? seedFolder)
        {
            var vhd = SyncPath.Join(folder, disk);
            var blocksFile = vhd + ".blocks";
            var partial = blocksFile + PartialSuffix;
            var theirs = ReadAll(source, blocksFile) ?? throw new FileNotFoundException(source.Display(blocksFile));
            var (size, hashes) = ParseBlocks(theirs, blocksFile);
            var ours = ReadAll(target, blocksFile);
            if (ours != null && ours.AsSpan().SequenceEqual(theirs) && target.FileExists(vhd) && !target.FileExists(partial))
            {
                Interlocked.Increment(ref Result.FilesUnchanged);
                return;
            }
            // Where the copy stands: a copy cut short, the image as last copied, or the chain before.
            var start = ReadAll(target, partial) ?? (target.FileExists(vhd) ? ours : null);
            if (start == null && seedFolder != null && target.FileExists(SyncPath.Join(seedFolder, disk))
                && ReadAll(target, SyncPath.Join(seedFolder, disk) + ".blocks") is { } seedBlocks
                && TryParse(seedBlocks)?.Size == size
                && target.CopyWithin(SyncPath.Join(seedFolder, disk), vhd))
            {
                start = seedBlocks;
                WritePartial(target, partial, start);
                log($"Disk image	started from {SyncPath.Join(seedFolder, disk)}	{vhd}");
            }
            var parsed = start != null ? TryParse(start) : null;

            var length = size + 512; // the disk, then the VHD footer
            long copied = 0;
            using (var input = source.OpenRead(vhd))
            using (var output = target.OpenRandom(vhd) ?? throw new IOException($"{target.Display(vhd)}: this destination cannot hold a VM backup"))
            {
                if (!input.CanSeek) throw new IOException($"{source.Display(vhd)} cannot be read at an offset");
                // An image of another size (the disk grew) or of unknown content is written from empty.
                var fresh = parsed?.Size != size || output.Length != length;
                if (fresh) output.SetLength(0);
                output.SetLength(length);
                var have = fresh ? new byte[hashes.Length] : (byte[])parsed!.Value.Hashes.Clone();
                var buffer = new byte[BlockSize];
                long blocks = (size + BlockSize - 1) / BlockSize;
                if (fresh)
                    for (long b = 0; b < blocks; b++)
                    {
                        var n = (int)Math.Min(BlockSize, size - b * BlockSize);
                        (n == BlockSize ? ZeroBlockHash : SHA256.HashData(new byte[n])).CopyTo(have, b * 32);
                    }
                var header = theirs[..20];
                var saved = DateTime.UtcNow;
                var sinceSave = 0;
                for (long b = 0; b < blocks; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    var want = hashes.AsSpan((int)(b * 32), 32);
                    if (want.SequenceEqual(have.AsSpan((int)(b * 32), 32))) continue;
                    var n = (int)Math.Min(BlockSize, size - b * BlockSize);
                    settings.Throttle.Take(n, ct);
                    input.Seek(b * BlockSize, SeekOrigin.Begin);
                    input.ReadExactly(buffer, 0, n);
                    if (!SHA256.HashData(buffer.AsSpan(0, n)).AsSpan().SequenceEqual(want))
                        throw new InvalidDataException($"{source.Display(vhd)}: block {b} does not match its hash; the copy of this disk stopped (run a full check on the job)");
                    output.Seek(b * BlockSize, SeekOrigin.Begin);
                    output.Write(buffer, 0, n);
                    want.CopyTo(have.AsSpan((int)(b * 32), 32));
                    copied++;
                    progress?.Invoke(n);
                    if (++sinceSave >= settings.CheckpointBlocks || DateTime.UtcNow - saved > TimeSpan.FromSeconds(30))
                    {
                        // The blocks first, then the record that they are there.
                        output.Flush();
                        WritePartial(target, partial, [.. header, .. have]);
                        saved = DateTime.UtcNow;
                        sinceSave = 0;
                    }
                }
                // The footer.
                var footer = new byte[512];
                input.Seek(size, SeekOrigin.Begin);
                input.ReadExactly(footer);
                output.Seek(size, SeekOrigin.Begin);
                output.Write(footer);
                output.Flush();
            }
            Interlocked.Add(ref Result.VmBlocksCopied, copied);
            Interlocked.Add(ref Result.BytesCopied, copied * (long)BlockSize);
            Interlocked.Increment(ref Result.FilesVerified);
            log($"Disk image\t{copied} blocks\t{vhd}");
            var temp = blocksFile + SyncEngine.TempSuffix;
            using (var w = target.Create(temp)) w.Write(theirs);
            target.Replace(temp, blocksFile);
            if (target.FileExists(partial)) target.Delete(partial, false);
        }

        private const string PartialSuffix = ".copying";

        private static void WritePartial(ITargetStore target, string partial, byte[] data)
        {
            var temp = partial + SyncEngine.TempSuffix;
            using (var w = target.Create(temp)) w.Write(data);
            target.Replace(temp, partial);
        }

        private static byte[]? ReadAll(ISourceStore store, string relative)
        {
            try
            {
                using var s = store.OpenRead(relative);
                using var m = new MemoryStream();
                s.CopyTo(m);
                return m.ToArray();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }

        private static (long Size, byte[] Hashes)? TryParse(byte[] data)
        {
            try
            {
                return ParseBlocks(data, "");
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        /// <summary>A .blocks file: "AGSBLK1\0", the disk's size, the block size, then the SHA-256 of each block (of its own length).</summary>
        private static (long Size, byte[] Hashes) ParseBlocks(byte[] data, string name)
        {
            if (data.Length < 20 || System.Text.Encoding.ASCII.GetString(data, 0, 8) != "AGSBLK1\0") throw new InvalidDataException(name + " is not a block index");
            var size = BitConverter.ToInt64(data, 8);
            if (BitConverter.ToInt32(data, 16) != BlockSize) throw new InvalidDataException(name + ": another block size");
            var hashes = data[20..];
            if (size < 0 || hashes.Length != (size + BlockSize - 1) / BlockSize * 32) throw new InvalidDataException(name + " does not match its disk's size");
            return (size, hashes);
        }
    }

    private static string? ParentOf(string relative) => relative.LastIndexOf('/') is var i and > 0 ? relative[..i] : null;

    /// <summary>Chunks handed from the copy to the check on another thread; at most a few MiB waiting.</summary>
    private sealed class ChunkPipe(int capacity) : Stream
    {
        private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _chunks = new(capacity);
        private readonly CancellationTokenSource _abort = new();
        private byte[] _current = [];
        private int _at;

        public void Add(byte[] chunk, CancellationToken ct)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _abort.Token);
            _chunks.Add(chunk, both.Token);
        }

        public void Complete() => _chunks.CompleteAdding();

        /// <summary>The copy failed: the check stops reading.</summary>
        public void Abort()
        {
            _abort.Cancel();
            _chunks.CompleteAdding();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_at == _current.Length)
            {
                if (_abort.IsCancellationRequested) throw new EndOfStreamException("The copy stopped");
                if (!_chunks.TryTake(out var next, Timeout.Infinite)) return 0;
                _current = next;
                _at = 0;
            }
            var n = Math.Min(count, _current.Length - _at);
            Buffer.BlockCopy(_current, _at, buffer, offset, n);
            _at += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _chunks.Dispose();
                _abort.Dispose();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stream whose first bytes can be read again once, after a look at its header.</summary>
    private sealed class PeekStream(Stream inner) : Stream
    {
        private readonly MemoryStream _seen = new();
        private bool _replay;

        public void Rewind()
        {
            _seen.Position = 0;
            _replay = true;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_replay && _seen.Position < _seen.Length) return _seen.Read(buffer, offset, count);
            var n = inner.Read(buffer, offset, count);
            if (!_replay) _seen.Write(buffer, offset, n);
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
