using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgsCopy.Vm;

/// <summary>A disk as one week of a VM backup holds it: <see cref="File"/> is its .vhd in the week's folder.</summary>
public sealed class VmDiskFile
{
    public string DiskId { get; set; } = "";
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public long SizeBytes { get; set; }
    public int? Lun { get; set; }
}

/// <summary>One backup of the VM: the state every disk of the week reached then.</summary>
public sealed class VmPoint
{
    public DateTime Utc { get; set; }

    /// <summary>"full" (downloaded whole), "synthetic" (the week before copied, then what changed), "incremental".</summary>
    public string Kind { get; set; } = "";
    public long BytesChanged { get; set; }
}

/// <summary>
/// A week of backups: its own .vhd per disk (the latest point), the blocks' hashes, and for each later point the
/// blocks as they were before it (reverse deltas), to go back to any point of the week.
/// </summary>
public sealed class VmWeek
{
    public string Folder { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public List<VmDiskFile> Disks { get; set; } = [];
    public List<VmPoint> Points { get; set; } = [];
}

/// <summary>How far a run got with one disk, so the next run can go on from there with the same snapshot.</summary>
public sealed class VmDiskProgress
{
    /// <summary>"full", "synthetic" or "incremental", decided when the run started.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The disk's .vhd is there and being written (a synthetic full's copy made and checked).</summary>
    public bool Started { get; set; }

    /// <summary>Every changed block below this one is written, with its hash in .blocks.new and its old content in the journal.</summary>
    public long NextBlock { get; set; }
    public bool Done { get; set; }
    public long BytesChanged { get; set; }

    /// <summary>Blocks of a synthetic full's copy that failed their check: downloaded again whole.</summary>
    public List<long> Refetch { get; set; } = [];
}

/// <summary>
/// A run cut short: taken up where it stopped by the next one while its snapshots are there (Azure), undone
/// otherwise, or finished if it had got to its commit.
/// </summary>
public sealed class VmPending
{
    public string Folder { get; set; } = "";
    public bool NewWeek { get; set; }
    public bool Committing { get; set; }

    /// <summary>A new week: added to the manifest only once its first point is committed.</summary>
    public VmWeek? Week { get; set; }
    public VmPoint Point { get; set; } = new();
    public Dictionary<string, string> Snapshots { get; set; } = [];

    /// <summary>Disk id → what the next run asks the changes since (<see cref="IVmPlatform.BaseOf"/>); empty in points written before it.</summary>
    public Dictionary<string, string> Bases { get; set; } = [];

    /// <summary>Disk id → how far the run got; empty in runs written before they could be resumed (those are undone).</summary>
    public Dictionary<string, VmDiskProgress> Progress { get; set; } = [];
}

/// <summary>agscopy-vm.json in the VM's folder of the destination: what is there and where the next run starts from.</summary>
public sealed class VmManifest
{
    public string Vm { get; set; } = "";
    public string VmId { get; set; } = "";
    public List<VmWeek> Weeks { get; set; } = [];

    /// <summary>Disk id → the base of the last point (<see cref="IVmPlatform.BaseOf"/>): what the next run asks the changes since.</summary>
    public Dictionary<string, string> Base { get; set; } = [];
    public VmPending? Pending { get; set; }
}

/// <summary>
/// The backup of an Azure VM into a folder of the destination, disk by disk, from incremental snapshots:
/// <list type="bullet">
/// <item>the first run downloads what the disks hold into a fixed .vhd each;</item>
/// <item>later runs ask Azure which ranges changed since the last snapshot and download only those. Before a
/// block of the .vhd is overwritten its old content is written to the run's reverse delta, flushed first, so a run
/// cut short is undone at the next one;</item>
/// <item>when the job's <see cref="VmBackupOptions"/> say a full is due, a new chain (a "week" in the manifest, for
/// the files written before) starts: with a synthetic full the last .vhd is copied on the destination (not
/// downloaded again), each block of the copy checked against the hash recorded when it was written, and a block
/// that does not match is downloaded again whole; with an active full every disk is downloaded again;</item>
/// <item>chains whose last point is older than the retention go, a whole folder at a time.</item>
/// </list>
/// The VM and its disks are only read; the platform (<see cref="IVmPlatform"/>) writes only the job's own snapshots.
/// </summary>
public sealed class VmImageBackup(Action<string> log)
{
    public const string ManifestName = "agscopy-vm.json";
    public const int BlockSize = 4 << 20;
    private const string Journal = ".pending.rdelta";

    public int Threads { get; set; } = 8;

    /// <summary>Bytes written to the destination, for the progress bar.</summary>
    public Action<long>? Progress { get; set; }

    /// <summary>Forces a new week (and so the check of every block) whatever day it is.</summary>
    public bool NewWeekNow { get; set; }

    /// <summary>When a run starts a new chain with a full (every 7 days, synthetic, unless the job says otherwise).</summary>
    public VmBackupOptions Schedule { get; set; } = new();

    /// <summary>A run cut short is taken up with its snapshots for this long; an older one is undone and starts again.</summary>
    public static readonly TimeSpan MaxResumeAge = TimeSpan.FromDays(7);

    /// <summary>How often a disk's progress is saved while it downloads: what a run cut short does again at most.</summary>
    public TimeSpan CheckpointEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The job's bandwidth cap, taken from as the disks' data arrives.</summary>
    public Throttle Throttle { get; set; } = Throttle.Off;

    /// <summary>The calendar the schedule counts days in: the computer's.</summary>
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Local;

    /// <summary>
    /// The VM's folder in the destination. A name that is not a plain folder name (empty, ".", "..", a separator,
    /// a drive, a character Windows refuses, a reserved device name) is refused: the folder must stay inside.
    /// </summary>
    private DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZone);

    public static string VmFolder(string destination, string vmName)
    {
        if (!PathUtil.IsPlainName(vmName)) throw new InvalidDataException($"'{vmName}' cannot be the name of a folder of the destination");
        return Path.Combine(destination, vmName);
    }

    public VmBackupResult Run(IVmPlatform platform, string destination, int retentionDays, DateTime nowUtc, CancellationToken ct)
    {
        var root = VmFolder(destination, platform.FolderName);
        Directory.CreateDirectory(root);
        // The service writes as SYSTEM: not through a link a user made, in the VM's folder or above it.
        if (LinkGuard.Applies(root)) LinkGuard.CheckAll(root);
        var manifest = Load(root) ?? new VmManifest();
        var result = new VmBackupResult();
        var vm = platform.GetVm();
        var resume = Recover(platform, vm, root, manifest, nowUtc, result);
        manifest.Vm = vm.Name;
        manifest.VmId = vm.Id;
        var last = manifest.Weeks.LastOrDefault();

        try
        {
            ct.ThrowIfCancellationRequested();
            VmWeek week;
            if (resume)
            {
                var p = manifest.Pending!;
                week = p.NewWeek ? p.Week! : manifest.Weeks.First(w => w.Folder == p.Folder);
                var left = p.Progress.Values.Count(d => !d.Done);
                result.Notes.Add($"The last run was cut short: taken up where it stopped, with its snapshots of {p.Point.Utc.ToLocalTime():g} ({left} of {p.Progress.Count} disks to finish)");
            }
            else
            {
                var sameDisks = last != null && last.Disks.Count == vm.Disks.Count
                    && vm.Disks.All(d => last.Disks.Any(f => f.DiskId.Equals(d.Id, StringComparison.OrdinalIgnoreCase) && f.SizeBytes == d.SizeBytes));
                var due = last != null && Schedule.FullDue(Local(last.StartUtc), Local(nowUtc));
                var newWeek = last == null || !sameDisks || NewWeekNow || due;
                // An active full downloads every disk again, whatever the chain before holds.
                var active = due && Schedule.ActiveFull;
                // A disk whose last snapshot or copy is gone is downloaded whole: that only goes into a new chain.
                var canDiff = vm.Disks.ToDictionary(d => d.Id, d => !active && CanDiff(platform, root, manifest, last, d), StringComparer.OrdinalIgnoreCase);
                if (!newWeek && canDiff.Values.Any(ok => !ok)) newWeek = true;
                if (active) result.Notes.Add("Active full, as the job's schedule says: every disk downloaded again");
                foreach (var d in vm.Disks.Where(d => !canDiff[d.Id] && !active && manifest.Base.ContainsKey(d.Id)))
                    result.Notes.Add($"{d.Name}: the last snapshot or the last copy is gone, downloaded whole again");

                var snapshots = platform.CreateSnapshots(vm, nowUtc.ToString("yyyyMMdd-HHmmss"));
                week = newWeek ? NewWeek(root, vm, nowUtc) : last!;
                manifest.Pending = new VmPending
                {
                    Folder = week.Folder,
                    NewWeek = newWeek,
                    Week = newWeek ? week : null,
                    Point = new VmPoint { Utc = nowUtc },
                    Snapshots = snapshots,
                    Bases = vm.Disks.ToDictionary(d => d.Id, d => platform.BaseOf(d, snapshots[d.Id]), StringComparer.OrdinalIgnoreCase),
                    Progress = vm.Disks.ToDictionary(d => d.Id,
                        d => new VmDiskProgress { Kind = !canDiff[d.Id] ? "full" : newWeek ? "synthetic" : "incremental" }, StringComparer.OrdinalIgnoreCase),
                };
                Save(root, manifest);
            }
            var pending = manifest.Pending!;
            Directory.CreateDirectory(Guard(root, Path.Combine(root, week.Folder)));
            File.WriteAllText(Guard(root, Path.Combine(root, week.Folder, "vm.json")), vm.Config);

            foreach (var d in vm.Disks)
            {
                ct.ThrowIfCancellationRequested();
                var progress = pending.Progress[d.Id];
                if (progress.Done) continue;
                var file = week.Disks.First(f => f.DiskId.Equals(d.Id, StringComparison.OrdinalIgnoreCase));
                BackupDisk(platform, root, manifest, last, week, d, file, pending.Snapshots[d.Id], progress, result, ct);
            }
            var kinds = pending.Progress.Values.Select(d => d.Kind).ToList();
            var point = pending.Point;
            point.Kind = kinds.Contains("full") ? "full" : kinds.Contains("synthetic") ? "synthetic" : "incremental";
            point.BytesChanged = pending.Progress.Values.Sum(d => d.BytesChanged);
            result.Kind = point.Kind;

            // Commit: from here on a run cut short is finished, not undone.
            pending.Committing = true;
            Save(root, manifest);
            Commit(root, manifest);
        }
        catch
        {
            // Where the platform keeps snapshots cheaply (Azure), those of a run that got going stay for the next
            // run to go on from; elsewhere they are of no use without the point they were for.
            var keep = manifest.Base.Values.ToList();
            if (platform.CanResume && manifest.Pending is { Committing: false, Progress.Count: > 0 } p)
            {
                keep.AddRange(p.Snapshots.Values);
                log("Snapshots kept: the next run goes on from where this one stopped");
            }
            platform.Cleanup(keep);
            throw;
        }

        // The snapshots before are no longer the base of anything.
        platform.Cleanup(manifest.Base.Values.ToList());

        result.WeeksRemoved = Prune(root, manifest, retentionDays, nowUtc);
        Save(root, manifest);
        return result;
    }

    private static VmWeek NewWeek(string root, VmInfo vm, DateTime nowUtc)
    {
        var folder = "full-" + nowUtc.ToString("yyyyMMdd-HHmm");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new VmWeek
        {
            Folder = folder,
            StartUtc = nowUtc,
            Disks = vm.Disks.Select(d =>
            {
                var name = Safe(d.Lun == null ? "os-" + d.Name : $"lun{d.Lun}-{d.Name}");
                while (!used.Add(name)) name += "_";
                return new VmDiskFile { DiskId = d.Id, Name = d.Name, File = name + ".vhd", SizeBytes = d.SizeBytes, Lun = d.Lun };
            }).ToList(),
        };
    }

    /// <summary>The disk's copy in the last week, when it is there with its hashes.</summary>
    private static string? PreviousVhd(string root, VmWeek? last, VmDisk disk) =>
        last?.Disks.FirstOrDefault(f => f.DiskId.Equals(disk.Id, StringComparison.OrdinalIgnoreCase) && f.SizeBytes == disk.SizeBytes) is { } f
        && Path.Combine(root, last.Folder, f.File) is var vhd && File.Exists(vhd) && File.Exists(vhd + ".blocks") ? vhd : null;

    /// <summary>Whether the platform can tell what changed since the disk's last copy: its base still valid, the copy there.</summary>
    private static bool CanDiff(IVmPlatform platform, string root, VmManifest manifest, VmWeek? last, VmDisk disk) =>
        manifest.Base.GetValueOrDefault(disk.Id) is { } baseRef && PreviousVhd(root, last, disk) != null && platform.CanDiff(disk, baseRef);

    /// <summary>One disk into its .vhd of the chain, as its <paramref name="progress"/> says: from the start, or from where a run cut short stopped.</summary>
    private void BackupDisk(IVmPlatform platform, string root, VmManifest manifest, VmWeek? last, VmWeek week, VmDisk disk,
        VmDiskFile file, string snapshot, VmDiskProgress progress, VmBackupResult result, CancellationToken ct)
    {
        var vhd = Guard(root, Path.Combine(root, week.Folder, file.File));
        var blocksFile = Guard(root, vhd + ".blocks");
        var blocksNew = Guard(root, blocksFile + ".new");
        var previousVhd = PreviousVhd(root, last, disk);
        var resumed = progress.Started && File.Exists(vhd);
        if (!resumed) progress.NextBlock = 0;

        using var source = platform.OpenDisk(disk, snapshot, progress.Kind == "full" ? null : manifest.Base.GetValueOrDefault(disk.Id));
        BlockIndex index;
        if (resumed)
        {
            log($"{disk.Name}: going on from block {progress.NextBlock}");
            index = File.Exists(blocksNew) ? BlockIndex.Load(blocksNew)
                : progress.Kind == "full" ? BlockIndex.Zeros(disk.SizeBytes)
                : BlockIndex.Load(progress.Kind == "synthetic" ? previousVhd! + ".blocks" : blocksFile);
        }
        else if (progress.Kind == "full")
        {
            // Downloaded whole: a sparse file of zeros, then what the disk holds.
            using (var f = new FileStream(vhd, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.SetLength(disk.SizeBytes + Vhd.FooterSize);
                f.Seek(disk.SizeBytes, SeekOrigin.Begin);
                f.Write(Vhd.FixedFooter(disk.SizeBytes, Guid.NewGuid(), DateTime.UtcNow));
            }
            index = BlockIndex.Zeros(disk.SizeBytes);
        }
        else if (progress.Kind == "synthetic")
        {
            // Synthetic full: the last chain's disk copied on the destination, then checked block by block.
            log($"{disk.Name}: copying the last chain's disk on the destination");
            File.Copy(previousVhd!, vhd, true);
            index = BlockIndex.Load(previousVhd + ".blocks");
            progress.Refetch = index.Verify(vhd, ct);
            if (progress.Refetch.Count > 0)
            {
                result.BlocksRepaired += progress.Refetch.Count;
                result.Notes.Add($"{disk.Name}: {progress.Refetch.Count} blocks of the copy on the destination did not match their check and were downloaded again; points of the chain before may be damaged in those blocks");
            }
        }
        else
        {
            index = BlockIndex.Load(blocksFile);
        }
        progress.Started = true;
        Save(root, manifest);

        log($"{disk.Name}: asking what changed");
        var changes = source.Changes();
        var journal = progress.Kind == "incremental" ? Guard(root, Path.Combine(root, week.Folder, file.File + Journal)) : null;
        Apply(vhd, disk.SizeBytes, source, changes, [.. progress.Refetch], index, journal, progress.Kind == "full", resumed, progress, () =>
        {
            index.Save(blocksNew);
            Save(root, manifest);
        }, result, ct);
        progress.Done = true;
        index.Save(blocksNew);
        Save(root, manifest);
    }

    /// <summary>
    /// Writes the changes into the .vhd block by block, downloads done many at a time, from
    /// <see cref="VmDiskProgress.NextBlock"/> on. With a journal, the old content of each block goes there (and to
    /// the disk) before the block is overwritten. Every <see cref="CheckpointEvery"/> the blocks written so far are
    /// flushed and <paramref name="checkpoint"/> records how far it got.
    /// </summary>
    private void Apply(string vhd, long size, IVmDiskReader source, DiskChanges changes, HashSet<long> refetch, BlockIndex index,
        string? journal, bool fresh, bool resumed, VmDiskProgress progress, Action checkpoint, VmBackupResult result, CancellationToken ct)
    {
        var touched = new SortedDictionary<long, List<(DiskRange Range, bool Clear)>>();
        void Add(DiskRange r, bool clear)
        {
            for (var b = r.Start / BlockSize; b * BlockSize < r.End; b++)
            {
                if (b < progress.NextBlock) continue;
                var s = Math.Max(r.Start, b * BlockSize);
                var e = Math.Min(r.End, (b + 1) * BlockSize);
                if (!touched.TryGetValue(b, out var list)) touched[b] = list = [];
                list.Add((new DiskRange(s, e - s), clear));
            }
        }
        foreach (var r in changes.Cleared) Add(r, true);
        foreach (var r in changes.Written) Add(r, false);
        // A block that failed its check comes again whole.
        foreach (var b in refetch.Where(b => b >= progress.NextBlock))
            touched[b] = [(new DiskRange(b * BlockSize, Math.Min(BlockSize, size - b * BlockSize)), false)];

        using var f = new FileStream(vhd, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // A run taken up adds to the journal it left, past its last whole record.
        using var delta = journal == null ? null : resumed ? ReverseDelta.Append(journal, size) : ReverseDelta.Create(journal, size);
        var saved = System.Diagnostics.Stopwatch.StartNew();
        foreach (var chunk in touched.Keys.Chunk(Math.Max(1, Threads) * 2))
        {
            ct.ThrowIfCancellationRequested();
            var news = new byte[chunk.Length][];
            var olds = new byte[chunk.Length][];
            for (var i = 0; i < chunk.Length; i++)
            {
                var b = chunk[i];
                var length = (int)Math.Min(BlockSize, size - b * BlockSize);
                olds[i] = new byte[length];
                if (!fresh)
                {
                    f.Seek(b * BlockSize, SeekOrigin.Begin);
                    f.ReadExactly(olds[i]);
                }
            }
            long downloaded = 0;
            Parallel.For(0, chunk.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Threads), CancellationToken = ct }, i =>
            {
                var block = (byte[])olds[i].Clone();
                var start = chunk[i] * BlockSize;
                foreach (var (r, clear) in touched[chunk[i]].OrderBy(x => x.Clear ? 0 : 1))
                {
                    if (clear)
                    {
                        Array.Clear(block, (int)(r.Start - start), (int)r.Length);
                        continue;
                    }
                    var buffer = new byte[r.Length];
                    Throttle.Take((int)r.Length, ct);
                    source.Read(r.Start, buffer, (int)r.Length);
                    buffer.CopyTo(block, (int)(r.Start - start));
                    Interlocked.Add(ref downloaded, r.Length);
                }
                news[i] = block;
            });
            result.BytesDownloaded += downloaded;
            for (var i = 0; i < chunk.Length; i++)
            {
                var b = chunk[i];
                var hash = SHA256.HashData(news[i]);
                if (!fresh && hash.AsSpan().SequenceEqual(SHA256.HashData(olds[i])) && !refetch.Contains(b))
                {
                    // Already as it should be: written by the run cut short after its last checkpoint, say.
                    if (!index.Matches(b, hash)) index.Set(b, hash);
                    continue;
                }
                delta?.Add(b * BlockSize, olds[i]);
                f.Seek(b * BlockSize, SeekOrigin.Begin);
                f.Write(news[i]);
                index.Set(b, hash);
                result.BytesChanged += news[i].Length;
                progress.BytesChanged += news[i].Length;
                Progress?.Invoke(news[i].Length);
            }
            f.Flush(true);
            if (saved.Elapsed >= CheckpointEvery)
            {
                progress.NextBlock = chunk[^1] + 1;
                checkpoint();
                saved.Restart();
            }
        }
        f.Flush(true);
    }

    /// <summary>Makes the pending point the last one: journals become the point's deltas, the new hashes replace the old.</summary>
    private static void Commit(string root, VmManifest manifest)
    {
        var p = manifest.Pending!;
        var week = manifest.Weeks.FirstOrDefault(w => w.Folder == p.Folder);
        var dir = Path.Combine(root, p.Folder);
        var stamp = p.Point.Utc.ToString("yyyyMMdd-HHmmss");
        foreach (var journal in Directory.GetFiles(dir, "*" + Journal))
        {
            var points = Guard(root, Path.Combine(dir, "points"));
            Directory.CreateDirectory(points);
            var disk = Path.GetFileName(journal)[..^Journal.Length];
            File.Move(Guard(root, journal), Guard(root, Path.Combine(points, $"{stamp}.{disk}.rdelta")), true);
        }
        foreach (var hashes in Directory.GetFiles(dir, "*.blocks.new")) File.Move(Guard(root, hashes), Guard(root, hashes[..^4]), true);
        if (week == null)
        {
            week = p.Week ?? throw new InvalidDataException("The pending point names no week");
            manifest.Weeks.Add(week);
        }
        week.Points.Add(p.Point);
        manifest.Base = new Dictionary<string, string>(p.Bases.Count > 0 ? p.Bases : p.Snapshots, StringComparer.OrdinalIgnoreCase);
        manifest.Pending = null;
    }

    /// <summary>
    /// A run cut short: finished if it got to its commit; taken up (true) if the platform kept its snapshots and
    /// the VM's disks are as they were; else its blocks put back and its new chain removed.
    /// </summary>
    private bool Recover(IVmPlatform platform, VmInfo vm, string root, VmManifest manifest, DateTime nowUtc, VmBackupResult result)
    {
        if (manifest.Pending is not { } p) return false;
        var dir = Path.Combine(root, p.Folder);
        if (p.Committing)
        {
            Commit(root, manifest);
            result.Notes.Add("The last run was cut short while it finished: finished now");
            Save(root, manifest);
            return false;
        }
        if (CanResume(platform, vm, manifest, p, nowUtc)) return true;
        if (p.NewWeek)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            manifest.Weeks.RemoveAll(w => w.Folder == p.Folder);
            manifest.Pending = null;
            result.Notes.Add("The last run was cut short: its new chain removed");
        }
        else
        {
            var week = manifest.Weeks.First(w => w.Folder == p.Folder);
            foreach (var journal in Directory.Exists(dir) ? Directory.GetFiles(dir, "*" + Journal) : [])
            {
                var vhd = Guard(root, journal[..^Journal.Length]);
                var n = ReverseDelta.Undo(Guard(root, journal), vhd);
                log($"{Path.GetFileName(vhd)}: {n} blocks put back as they were before the run cut short");
                File.Delete(journal);
            }
            foreach (var hashes in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.blocks.new") : []) File.Delete(hashes);
            manifest.Pending = null;
            result.Notes.Add($"The last run was cut short: the disks of {week.Folder} put back to its last point");
        }
        // Its snapshots are deleted with the others the manifest does not name.
        Save(root, manifest);
        return false;
    }

    /// <summary>Whether a run cut short can go on: recent, its snapshots there, the VM with the same disks, the chain it wrote to still there.</summary>
    private static bool CanResume(IVmPlatform platform, VmInfo vm, VmManifest manifest, VmPending p, DateTime nowUtc)
    {
        if (!platform.CanResume || p.Progress.Count == 0 || nowUtc - p.Point.Utc > MaxResumeAge || nowUtc < p.Point.Utc) return false;
        var week = p.NewWeek ? p.Week : manifest.Weeks.FirstOrDefault(w => w.Folder == p.Folder);
        if (week == null || week.Disks.Count != vm.Disks.Count) return false;
        foreach (var d in vm.Disks)
        {
            if (!week.Disks.Any(f => f.DiskId.Equals(d.Id, StringComparison.OrdinalIgnoreCase) && f.SizeBytes == d.SizeBytes)) return false;
            if (!p.Progress.TryGetValue(d.Id, out var progress) || !p.Snapshots.TryGetValue(d.Id, out var snapshot)) return false;
            if (!progress.Done && !platform.SnapshotExists(snapshot)) return false;
            if (!progress.Done && progress.Kind != "full" && manifest.Base.GetValueOrDefault(d.Id) is not { } b) return false;
        }
        return true;
    }

    /// <summary>Whole weeks go when their last point is older than the retention; the latest week always stays.</summary>
    private static int Prune(string root, VmManifest manifest, int retentionDays, DateTime nowUtc)
    {
        if (retentionDays <= 0) return 0;
        var removed = 0;
        foreach (var w in manifest.Weeks.SkipLast(1).ToList())
        {
            var lastPoint = w.Points.Count > 0 ? w.Points.Max(p => p.Utc) : w.StartUtc;
            if (nowUtc - lastPoint < TimeSpan.FromDays(retentionDays)) continue;
            var dir = Path.Combine(root, w.Folder);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            manifest.Weeks.Remove(w);
            removed++;
        }
        return removed;
    }

    public static VmManifest? Load(string root)
    {
        var file = Path.Combine(root, ManifestName);
        if (!File.Exists(file)) return null;
        var manifest = JsonSerializer.Deserialize<VmManifest>(File.ReadAllText(file), Json.Options) ?? new VmManifest();
        // The manifest sits on the destination, where others may write: its names are joined to paths that the service
        // writes and deletes, so each must be a plain name that stays inside the VM's folder.
        var names = manifest.Weeks.Select(w => w.Folder)
            .Concat(manifest.Weeks.SelectMany(w => w.Disks.Select(d => d.File)))
            .Concat(manifest.Pending is { } p ? [p.Folder, .. p.Week?.Disks.Select(d => d.File) ?? []] : []);
        if (names.FirstOrDefault(n => !PathUtil.IsPlainName(n)) is { } bad)
            throw new InvalidDataException($"{file} names '{bad}', which is not a plain file or folder name: the manifest was changed by hand");
        return manifest;
    }

    /// <summary>
    /// <paramref name="path"/>, once it and every folder between it and the VM's folder are known not to be links a
    /// user made (<see cref="LinkGuard"/>): what the service writes, moves or puts back.
    /// </summary>
    private static string Guard(string root, string path)
    {
        if (LinkGuard.Applies(root)) LinkGuard.CheckBelow(root, path);
        return path;
    }

    private static void Save(string root, VmManifest manifest)
    {
        var file = Guard(root, Path.Combine(root, ManifestName));
        Guard(root, file + ".tmp");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(manifest, Json.Indented));
        File.Move(file + ".tmp", file, true);
    }

    private static string Safe(string name) =>
        new(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());

    /// <summary>
    /// A point of the backup as a disk Windows can mount: the week's .vhd itself for its latest point; for an
    /// earlier one, a differencing .vhd (in <paramref name="workDir"/>) holding the blocks as they were then.
    /// </summary>
    public static string PointDisk(string root, VmWeek week, VmDiskFile disk, DateTime pointUtc, string workDir)
    {
        var vhd = Path.Combine(root, week.Folder, disk.File);
        var later = week.Points.Where(p => p.Utc > pointUtc).OrderByDescending(p => p.Utc).ToList();
        if (later.Count == 0) return vhd;
        // Going back from the latest: each later point's delta holds the blocks as they were before it, the
        // one closest to the point wins.
        var blocks = new Dictionary<long, byte[]>();
        foreach (var p in later)
        {
            var file = Path.Combine(root, week.Folder, "points", $"{p.Utc:yyyyMMdd-HHmmss}.{disk.File}.rdelta");
            if (!File.Exists(file)) continue;
            // In one delta the first record of a block is its state before that point (a run taken up may add a later one).
            var seen = new HashSet<long>();
            foreach (var (offset, data) in ReverseDelta.Read(file))
                if (seen.Add(offset)) blocks[offset] = data;
        }
        Directory.CreateDirectory(workDir);
        var child = Path.Combine(workDir, $"{Path.GetFileNameWithoutExtension(disk.File)}-{pointUtc:yyyyMMdd-HHmmss}.vhd");
        Vhd.WriteDifferencing(child, vhd, blocks.OrderBy(b => b.Key).Select(b => (b.Key, b.Value)));
        return child;
    }
}

/// <summary>SHA-256 of every 4 MiB block of a disk, recorded as the blocks are written; checks a copy of the disk.</summary>
public sealed class BlockIndex
{
    private const string Magic = "AGSBLK1\0";
    private static readonly byte[] ZeroHash = SHA256.HashData(new byte[VmImageBackup.BlockSize]);

    private readonly byte[] _hashes;
    public long Size { get; }

    private BlockIndex(long size, byte[] hashes)
    {
        Size = size;
        _hashes = hashes;
    }

    public long Blocks => (Size + VmImageBackup.BlockSize - 1) / VmImageBackup.BlockSize;

    public static BlockIndex Zeros(long size)
    {
        var index = new BlockIndex(size, new byte[(size + VmImageBackup.BlockSize - 1) / VmImageBackup.BlockSize * 32]);
        for (long b = 0; b < index.Blocks; b++) index.Set(b, index.ZeroHashOf(b));
        return index;
    }

    private byte[] ZeroHashOf(long block)
    {
        var length = Math.Min(VmImageBackup.BlockSize, Size - block * VmImageBackup.BlockSize);
        return length == VmImageBackup.BlockSize ? ZeroHash : SHA256.HashData(new byte[length]);
    }

    public void Set(long block, byte[] hash) => hash.CopyTo(_hashes, block * 32);

    public bool Matches(long block, byte[] hash) => _hashes.AsSpan((int)(block * 32), 32).SequenceEqual(hash);

    /// <summary>The blocks of <paramref name="vhd"/> whose content does not match its hash.</summary>
    public List<long> Verify(string vhd, CancellationToken ct)
    {
        var bad = new List<long>();
        using var f = new FileStream(vhd, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        var buffer = new byte[VmImageBackup.BlockSize];
        for (long b = 0; b < Blocks; b++)
        {
            ct.ThrowIfCancellationRequested();
            var length = (int)Math.Min(VmImageBackup.BlockSize, Size - b * VmImageBackup.BlockSize);
            f.ReadExactly(buffer, 0, length);
            if (!Matches(b, SHA256.HashData(buffer.AsSpan(0, length)))) bad.Add(b);
        }
        return bad;
    }

    public void Save(string path)
    {
        using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new BinaryWriter(f);
        w.Write(System.Text.Encoding.ASCII.GetBytes(Magic));
        w.Write(Size);
        w.Write(VmImageBackup.BlockSize);
        w.Write(_hashes);
        w.Flush();
        f.Flush(true);
    }

    public static BlockIndex Load(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (System.Text.Encoding.ASCII.GetString(r.ReadBytes(8)) != Magic) throw new InvalidDataException(path + " is not a block index");
        var size = r.ReadInt64();
        if (r.ReadInt32() != VmImageBackup.BlockSize) throw new InvalidDataException(path + ": another block size");
        var index = new BlockIndex(size, new byte[(size + VmImageBackup.BlockSize - 1) / VmImageBackup.BlockSize * 32]);
        r.BaseStream.ReadExactly(index._hashes);
        return index;
    }
}

/// <summary>
/// The blocks of a disk as they were before a run overwrote them: a header, then records of offset, length,
/// SHA-256 and the data (deflated when that is smaller), each flushed to the disk before its block is overwritten.
/// A record cut short at the end is the run's crash, and is left out.
/// </summary>
public sealed class ReverseDelta : IDisposable
{
    private const string Magic = "AGSRDL1\0";
    private readonly FileStream _f;

    private ReverseDelta(FileStream f) => _f = f;

    public static ReverseDelta Create(string path, long diskSize)
    {
        var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        var header = new byte[20];
        System.Text.Encoding.ASCII.GetBytes(Magic).CopyTo(header, 0);
        BitConverter.TryWriteBytes(header.AsSpan(8), diskSize);
        BitConverter.TryWriteBytes(header.AsSpan(16), VmImageBackup.BlockSize);
        f.Write(header);
        f.Flush(true);
        return new ReverseDelta(f);
    }

    /// <summary>A delta a run cut short left, opened to go on: a record it did not finish writing is cut off.</summary>
    public static ReverseDelta Append(string path, long diskSize)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < 20) return Create(path, diskSize);
        var end = 20L;
        using (var r = File.OpenRead(path))
        {
            var header = new byte[20];
            r.ReadExactly(header);
            if (System.Text.Encoding.ASCII.GetString(header, 0, 8) != Magic || BitConverter.ToInt64(header, 8) != diskSize)
                throw new InvalidDataException(path + " is not a reverse delta of this disk");
            var head = new byte[48];
            while (r.ReadAtLeast(head, 48, false) == 48)
            {
                var length = BitConverter.ToInt32(head, 8);
                var stored = BitConverter.ToInt32(head, 12);
                if (length is < 0 or > VmImageBackup.BlockSize || stored < 0 || stored > length || r.Position + stored > r.Length) break;
                r.Seek(stored, SeekOrigin.Current);
                end = r.Position;
            }
        }
        var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        f.SetLength(end);
        f.Seek(end, SeekOrigin.Begin);
        return new ReverseDelta(f);
    }

    public void Add(long offset, byte[] data)
    {
        var packed = Deflate(data);
        var stored = packed.Length < data.Length ? packed : data;
        var head = new byte[8 + 4 + 4 + 32];
        BitConverter.TryWriteBytes(head.AsSpan(0), offset);
        BitConverter.TryWriteBytes(head.AsSpan(8), data.Length);
        BitConverter.TryWriteBytes(head.AsSpan(12), stored.Length);
        SHA256.HashData(data).CopyTo(head, 16);
        _f.Write(head);
        _f.Write(stored);
        _f.Flush(true);
    }

    public void Dispose() => _f.Dispose();

    private static byte[] Deflate(byte[] data)
    {
        using var m = new MemoryStream();
        using (var d = new DeflateStream(m, CompressionLevel.Fastest, true)) d.Write(data);
        return m.ToArray();
    }

    /// <summary>The complete, intact records of a delta, in the order they were written.</summary>
    public static IEnumerable<(long Offset, byte[] Data)> Read(string path)
    {
        using var f = File.OpenRead(path);
        var header = new byte[20];
        if (f.ReadAtLeast(header, 20, false) < 20 || System.Text.Encoding.ASCII.GetString(header, 0, 8) != Magic) throw new InvalidDataException(path + " is not a reverse delta");
        var head = new byte[48];
        while (f.ReadAtLeast(head, 48, false) == 48)
        {
            var offset = BitConverter.ToInt64(head, 0);
            var length = BitConverter.ToInt32(head, 8);
            var stored = BitConverter.ToInt32(head, 12);
            if (length is < 0 or > VmImageBackup.BlockSize || stored < 0 || stored > length) yield break;
            var buffer = new byte[stored];
            if (f.ReadAtLeast(buffer, stored, false) < stored) yield break;
            byte[] data;
            if (stored == length) data = buffer;
            else
            {
                data = new byte[length];
                using var d = new DeflateStream(new MemoryStream(buffer), CompressionMode.Decompress);
                d.ReadExactly(data);
            }
            if (!SHA256.HashData(data).AsSpan().SequenceEqual(head.AsSpan(16, 32))) throw new InvalidDataException($"{path}: block at {offset} damaged");
            yield return (offset, data);
        }
    }

    /// <summary>Puts the recorded blocks back into the disk; returns how many.</summary>
    public static int Undo(string path, string vhd)
    {
        var n = 0;
        using var f = new FileStream(vhd, FileMode.Open, FileAccess.Write, FileShare.None);
        // The first record of a block is its state before the run (a block is written once per run anyway).
        var done = new HashSet<long>();
        foreach (var (offset, data) in Read(path))
        {
            if (!done.Add(offset)) continue;
            f.Seek(offset, SeekOrigin.Begin);
            f.Write(data);
            n++;
        }
        f.Flush(true);
        return n;
    }
}
