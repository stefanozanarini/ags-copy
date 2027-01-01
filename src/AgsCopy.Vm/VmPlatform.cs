namespace AgsCopy.Vm;

/// <summary>A disk of a VM. <paramref name="Lun"/> is null for the OS (boot) disk.</summary>
public sealed record VmDisk(string Id, string Name, long SizeBytes, int? Lun);

/// <summary>A VM with its disks; <paramref name="Config"/> is the VM as its platform describes it, kept with each week to rebuild it.</summary>
public sealed record VmInfo(string Id, string Name, List<VmDisk> Disks, string Config);

/// <summary>
/// What <see cref="VmImageBackup"/> needs from the platform a VM runs on (Azure, later VMware): its disks, a
/// point in time of all of them, what changed on each since the point before, and their data. The VM is only
/// read; a platform writes nothing but its own snapshots, tagged or named for the job, and deletes only those.
/// </summary>
public interface IVmPlatform
{
    /// <summary>The name of the VM's folder in the destination; <see cref="VmImageBackup.VmFolder"/> checks it.</summary>
    string FolderName { get; }

    VmInfo GetVm();

    /// <summary>A point in time of every disk, as close together as the platform allows: disk id → snapshot.</summary>
    Dictionary<string, string> CreateSnapshots(VmInfo vm, string stamp);

    /// <summary>
    /// What the next run asks the changes since, for a disk of this point: on Azure the snapshot itself, which
    /// stays; on VMware the disk's change id, as its snapshot is deleted at once.
    /// </summary>
    string BaseOf(VmDisk disk, string snapshot);

    /// <summary>Whether the platform can still tell what changed on the disk since <paramref name="baseRef"/>.</summary>
    bool CanDiff(VmDisk disk, string baseRef);

    /// <summary>
    /// Whether the snapshots of a run cut short are kept for the next run to go on from: on Azure a snapshot
    /// costs only the space it holds; on VMware one left open slows the VM, so the run is undone instead.
    /// </summary>
    bool CanResume { get; }

    bool SnapshotExists(string snapshot);

    /// <summary>The disk as <paramref name="snapshot"/> holds it, with what changed since <paramref name="baseRef"/> (all its data without one).</summary>
    IVmDiskReader OpenDisk(VmDisk disk, string snapshot, string? baseRef);

    /// <summary>
    /// Deletes the job's snapshots but those <paramref name="keep"/> names (the bases of the next run). A snapshot
    /// that cannot be deleted is logged and left for the next run: this never throws for one of them.
    /// </summary>
    void Cleanup(IReadOnlyCollection<string> keep);
}

/// <summary>One disk of a point, open for reading; disposing it gives back whatever access it took.</summary>
public interface IVmDiskReader : IDisposable
{
    /// <summary>The ranges written since the base and those cleared; without a base, every range that holds data.</summary>
    DiskChanges Changes();

    /// <summary>Reads <paramref name="count"/> bytes (at most 4 MiB) at <paramref name="offset"/>, checked as the platform allows.</summary>
    void Read(long offset, byte[] buffer, int count);
}

/// <summary>An Azure VM: incremental snapshots of its managed disks in its resource group, read through SAS URLs.</summary>
public sealed class AzureVmPlatform(IAzureCompute azure, Func<string, ISnapshotReader> reader, AzureVmLocation location, string jobTag, Action<string> log)
    : IVmPlatform
{
    /// <summary>How long a snapshot's SAS URL stays valid: long enough for a whole first download.</summary>
    public static readonly TimeSpan SasDuration = TimeSpan.FromHours(24);

    public string FolderName => location.VmName;

    public VmInfo GetVm()
    {
        var vm = azure.GetVm(location);
        return new VmInfo(vm.Id, vm.Name, vm.Disks, vm.Config);
    }

    public Dictionary<string, string> CreateSnapshots(VmInfo vm, string stamp)
    {
        // One after the other: as close in time as Azure allows.
        var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in vm.Disks)
        {
            var name = Trim($"agscopy-{vm.Name}-{d.Name}", 64) + "-" + stamp;
            log($"Snapshot of {d.Name} ({Fmt.Bytes(d.SizeBytes)})");
            snapshots[d.Id] = azure.CreateSnapshot(location, d, name, jobTag);
        }
        return snapshots;
    }

    public string BaseOf(VmDisk disk, string snapshot) => snapshot;

    public bool CanDiff(VmDisk disk, string baseRef) => azure.SnapshotExists(baseRef);

    public bool CanResume => true;

    public bool SnapshotExists(string snapshot) => azure.SnapshotExists(snapshot);

    /// <summary>A SAS URL is asked again this long before it expires, so a long download never meets an expired one.</summary>
    public static readonly TimeSpan SasRenewBefore = TimeSpan.FromHours(2);

    /// <summary>The clock SAS renewals go by; tests move it.</summary>
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    public IVmDiskReader OpenDisk(VmDisk disk, string snapshot, string? baseRef)
    {
        var sas = azure.GrantRead(snapshot, SasDuration);
        try
        {
            var baseSas = baseRef == null ? null : azure.GrantRead(baseRef, SasDuration);
            return new DiskReader(this, disk, snapshot, baseRef, reader(sas), baseSas, Now());
        }
        catch
        {
            Revoke(snapshot);
            throw;
        }
    }

    public void Cleanup(IReadOnlyCollection<string> keep)
    {
        foreach (var id in azure.JobSnapshots(location, jobTag).Where(id => !keep.Contains(id, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                Revoke(id);
                azure.DeleteSnapshot(id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log($"Snapshot {id} not deleted ({e.Message}): the next run tries again");
            }
        }
    }

    /// <summary>A new SAS URL for a snapshot being read, the old one given back first.</summary>
    private ISnapshotReader Regrant(VmDisk disk, string snapshot)
    {
        log($"{disk.Name}: asking Azure for a new read URL of the snapshot");
        Revoke(snapshot);
        return reader(azure.GrantRead(snapshot, SasDuration));
    }

    private void Revoke(string snapshot)
    {
        try { azure.RevokeRead(snapshot); } catch (IOException) { }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    private sealed class DiskReader(AzureVmPlatform owner, VmDisk disk, string snapshot, string? baseRef, ISnapshotReader first, string? baseSas, DateTime granted)
        : IVmDiskReader
    {
        private readonly object _lock = new();
        private ISnapshotReader _source = first;
        private DateTime _granted = granted;

        public DiskChanges Changes() => Current().Changes(disk.SizeBytes, baseSas);

        public void Read(long offset, byte[] buffer, int count)
        {
            var source = Current();
            try
            {
                source.Read(offset, buffer, count);
            }
            catch (UnauthorizedAccessException)
            {
                // The SAS expired or was revoked (a run taken up long after, another tool): asked again, once.
                Renew(source);
                Current().Read(offset, buffer, count);
            }
        }

        /// <summary>The reader, with its SAS asked again when it is close to expiring.</summary>
        private ISnapshotReader Current()
        {
            lock (_lock)
            {
                if (owner.Now() - _granted > SasDuration - SasRenewBefore) Renew(_source);
                return _source;
            }
        }

        private void Renew(ISnapshotReader stale)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(stale, _source)) return; // another thread renewed it
                _source = owner.Regrant(disk, snapshot);
                _granted = owner.Now();
            }
        }

        public void Dispose()
        {
            owner.Revoke(snapshot);
            if (baseRef != null) owner.Revoke(baseRef);
        }
    }
}
