using System.Buffers.Binary;
using AgsCopy.Core;
using AgsCopy.Core.Sync;
using AgsCopy.Vm;
using AgsCopy.Core.Addons;
using AgsCopy.Core.Models;

namespace AgsCopy.Core.Tests;

public class VmImageTests : IDisposable
{
    internal const long Size = 20L << 20; // 5 blocks of 4 MiB
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agscopy-vm-" + Guid.NewGuid().ToString("N"));
    internal static readonly AzureVmLocation Location = AzureVmLocation.TryParse("azvm://00000000-0000-0000-0000-000000000001/rg-prod/srv01")!;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    /// <summary>Azure with disks in memory: a snapshot is a copy of the disk; a SAS names it.</summary>
    internal sealed class FakeAzure : IAzureCompute
    {
        public readonly Dictionary<string, byte[]> Disks = new() { ["/disks/os"] = new byte[Size] };
        public readonly Dictionary<string, byte[]> Snapshots = [];
        public int FailReadsAfter = int.MaxValue;
        public int Reads;
        public int Grants;
        public readonly HashSet<string> Expired = [];

        public AzureVm GetVm(AzureVmLocation vm) =>
            new("/vms/srv01", "srv01", "westeurope", Disks.Select(d => new VmDisk(d.Key, d.Key.Split('/')[^1], d.Value.Length, d.Key.EndsWith("os") ? null : 0)).ToList(), "{}");

        public string CreateSnapshot(AzureVmLocation vm, VmDisk disk, string name, string jobTag)
        {
            var id = "/snapshots/" + name;
            Snapshots[id] = (byte[])Disks[disk.Id].Clone();
            return id;
        }

        public bool SnapshotExists(string id) => Snapshots.ContainsKey(id);
        public string GrantRead(string id, TimeSpan duration) => $"sas:{id}#{++Grants}";
        public void RevokeRead(string id) { }
        public void DeleteSnapshot(string id) => Snapshots.Remove(id);
        public List<string> JobSnapshots(AzureVmLocation vm, string jobTag) => Snapshots.Keys.ToList();

        public ISnapshotReader Reader(string sas) => new FakeReader(this, sas, Snapshots[Id(sas)]);

        public static string Id(string sas) => sas[4..sas.IndexOf('#')];
    }

    internal sealed class FakeReader(FakeAzure azure, string sas, byte[] data) : ISnapshotReader
    {
        public DiskChanges Changes(long diskSize, string? previousSas)
        {
            var before = previousSas == null ? null : azure.Snapshots[FakeAzure.Id(previousSas)];
            var written = new List<DiskRange>();
            var cleared = new List<DiskRange>();
            for (long s = 0; s < diskSize; s += 512)
            {
                var now = data.AsSpan((int)s, 512);
                var zero = !now.ContainsAnyExcept((byte)0);
                if (before != null ? before.AsSpan((int)s, 512).SequenceEqual(now) : zero) continue;
                var list = zero && before != null ? cleared : written;
                if (list.Count > 0 && list[^1].End == s) list[^1] = new DiskRange(list[^1].Start, list[^1].Length + 512);
                else list.Add(new DiskRange(s, 512));
            }
            return new DiskChanges(written, cleared);
        }

        public void Read(long offset, byte[] buffer, int count)
        {
            if (azure.Expired.Contains(sas)) throw new UnauthorizedAccessException("SAS expired");
            if (Interlocked.Increment(ref azure.Reads) > azure.FailReadsAfter) throw new IOException("network down");
            data.AsSpan((int)offset, count).CopyTo(buffer);
        }
    }

    /// <param name="threads">1 makes the blocks go two at a time, with a checkpoint after each pair.</param>
    private VmBackupResult Run(FakeAzure azure, DateTime now, int retention = 18, VmBackupOptions? schedule = null, int threads = 2) =>
        new VmImageBackup(_ => { }) { Threads = threads, Schedule = schedule ?? new VmBackupOptions(), TimeZone = TimeZoneInfo.Utc, CheckpointEvery = TimeSpan.Zero }
            .Run(new AzureVmPlatform(azure, azure.Reader, Location, "job1", _ => { }), _dir, retention, now, default);

    private string Root => VmImageBackup.VmFolder(_dir, Location.VmName);
    private VmManifest Manifest => VmImageBackup.Load(Root)!;

    private byte[] Disk(VmWeek week, string file = "os-os.vhd")
    {
        var bytes = File.ReadAllBytes(Path.Combine(Root, week.Folder, file));
        Assert.Equal(Size + Vhd.FooterSize, bytes.Length);
        return bytes[..(int)Size];
    }

    private static void Write(byte[] disk, long offset, string text) => System.Text.Encoding.ASCII.GetBytes(text).CopyTo(disk, offset);

    private static readonly DateTime Day1 = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void First_run_downloads_the_disk_then_only_what_changed()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        Write(os, 0, "boot sector");
        Write(os, 9L << 20, "a file in block 2");

        var r1 = Run(azure, Day1);
        Assert.Equal("full", r1.Kind);
        var week = Assert.Single(Manifest.Weeks);
        Assert.Equal(os, Disk(week));
        Assert.Equal(Size, Vhd.ReadFooter(Path.Combine(Root, week.Folder, "os-os.vhd")).Size);

        Write(os, 9L << 20, "the file changed");
        Array.Clear(os, 0, 512);
        azure.Reads = 0;
        var r2 = Run(azure, Day1.AddDays(1));
        Assert.Equal("incremental", r2.Kind);
        // One sector rewritten, one cleared: only the first comes from Azure.
        Assert.Equal(512, r2.BytesDownloaded);
        Assert.Equal(os, Disk(Manifest.Weeks.Single()));
        Assert.Equal(2, Manifest.Weeks.Single().Points.Count);
        // Only the last snapshot stays in Azure: the base of the next run.
        Assert.Single(azure.Snapshots);
        Assert.Equal(azure.Snapshots.Keys.Single(), Manifest.Base["/disks/os"]);
    }

    [Fact]
    public void An_earlier_point_reads_back_through_a_differencing_disk()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        Write(os, 5L << 20, "monday");
        Run(azure, Day1);
        var monday = (byte[])os.Clone();
        Write(os, 5L << 20, "tuesday");
        Write(os, 17L << 20, "new on tuesday");
        Run(azure, Day1.AddDays(1));
        Write(os, 5L << 20, "wednesday");
        Run(azure, Day1.AddDays(2));

        var week = Manifest.Weeks.Single();
        var work = Path.Combine(_dir, "work");
        Assert.Equal(Path.Combine(Root, week.Folder, "os-os.vhd"), VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1.AddDays(2), work));
        var child = VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1, work);
        Assert.Equal(monday, ReadDifferencing(child, Path.Combine(Root, week.Folder, "os-os.vhd")));
    }

    [Fact]
    public void A_run_cut_short_goes_on_from_where_it_stopped_with_its_snapshot()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "block " + b);
        Run(azure, Day1);
        var before = (byte[])os.Clone();
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "changed " + b);
        var atCut = (byte[])os.Clone();
        azure.Reads = 0;
        // Blocks 0-1 written and saved, block 2 read, block 3 fails.
        azure.FailReadsAfter = 3;
        Assert.ThrowsAny<Exception>(() => Run(azure, Day1.AddDays(1), threads: 1));
        Assert.NotNull(Manifest.Pending);
        Assert.Equal(2, Manifest.Pending!.Progress["/disks/os"].NextBlock);
        Assert.Equal(2, azure.Snapshots.Count); // the base and the cut run's snapshot, kept to go on from

        // The VM goes on changing: the run taken up still writes the point as it was when it started.
        Write(os, 100, "changed again");
        azure.FailReadsAfter = int.MaxValue;
        azure.Reads = 0;
        var r = Run(azure, Day1.AddDays(2), threads: 1);
        Assert.Contains(r.Notes, n => n.Contains("taken up"));
        Assert.Equal(3, azure.Reads); // blocks 2, 3 and 4 only
        Assert.Equal("incremental", r.Kind);
        Assert.Null(Manifest.Pending);
        var week = Manifest.Weeks.Single();
        Assert.Equal(atCut, Disk(week));
        Assert.Equal([Day1, Day1.AddDays(1)], week.Points.Select(p => p.Utc));
        Assert.Equal(5 * (4L << 20), week.Points[1].BytesChanged);
        Assert.Single(azure.Snapshots);
        // The point before the cut is still reachable.
        Assert.Equal(before, ReadDifferencing(VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1, Path.Combine(_dir, "w")), Path.Combine(Root, week.Folder, "os-os.vhd")));

        // The next run takes what changed since.
        Run(azure, Day1.AddDays(3));
        Assert.Equal(os, Disk(Manifest.Weeks.Single()));
        week = Manifest.Weeks.Single();
        Assert.Equal(atCut, ReadDifferencing(VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1.AddDays(1), Path.Combine(_dir, "w2")), Path.Combine(Root, week.Folder, "os-os.vhd")));
    }

    [Fact]
    public void A_first_full_cut_short_goes_on_without_downloading_again()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 7, "data " + b);
        azure.FailReadsAfter = 3;
        Assert.ThrowsAny<Exception>(() => Run(azure, Day1, threads: 1));
        Assert.Single(azure.Snapshots);
        var atCut = (byte[])os.Clone();
        Write(os, 7, "later");

        azure.FailReadsAfter = int.MaxValue;
        azure.Reads = 0;
        var r = Run(azure, Day1.AddHours(5), threads: 1);
        Assert.Equal("full", r.Kind);
        Assert.Equal(3, azure.Reads);
        var week = Manifest.Weeks.Single();
        Assert.Equal("full-20261201-0200", week.Folder);
        Assert.Equal(atCut, Disk(week));
        // The hashes cover the blocks written before the cut too: the next full is a clean synthetic copy.
        var full = Run(azure, Day1.AddDays(7));
        Assert.Equal("synthetic", full.Kind);
        Assert.Equal(0, full.BlocksRepaired);
    }

    [Fact]
    public void A_run_cut_short_long_ago_is_undone_by_the_next()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "block " + b);
        Run(azure, Day1);
        var before = (byte[])os.Clone();
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "changed " + b);
        azure.Reads = 0;
        azure.FailReadsAfter = 3;
        Assert.ThrowsAny<Exception>(() => Run(azure, Day1.AddDays(1), threads: 1));

        azure.FailReadsAfter = int.MaxValue;
        var r = Run(azure, Day1.AddDays(1) + VmImageBackup.MaxResumeAge + TimeSpan.FromHours(1), schedule: new VmBackupOptions { FullDays = 30 });
        Assert.Contains(r.Notes, n => n.Contains("put back"));
        Assert.Null(Manifest.Pending);
        var week = Manifest.Weeks.Single();
        Assert.Equal(os, Disk(week));
        Assert.Equal(before, ReadDifferencing(VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1, Path.Combine(_dir, "w")), Path.Combine(Root, week.Folder, "os-os.vhd")));
        Assert.Single(azure.Snapshots);
    }

    [Fact]
    public void A_run_whose_snapshot_went_is_undone()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        Write(os, 100, "block 0");
        Run(azure, Day1);
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "changed " + b);
        azure.FailReadsAfter = 3;
        Assert.ThrowsAny<Exception>(() => Run(azure, Day1.AddDays(1), threads: 1));
        // Someone deletes the kept snapshot in the portal.
        azure.Snapshots.Remove(Manifest.Pending!.Snapshots["/disks/os"]);

        azure.FailReadsAfter = int.MaxValue;
        var r = Run(azure, Day1.AddDays(2));
        Assert.Contains(r.Notes, n => n.Contains("put back"));
        Assert.Equal(os, Disk(Manifest.Weeks.Single()));
    }

    [Fact]
    public void A_read_url_is_asked_again_before_it_expires_and_when_refused()
    {
        var azure = new FakeAzure();
        Write(azure.Disks["/disks/os"], 0, "data");
        var disk = azure.GetVm(Location).Disks[0];
        var snapshot = azure.CreateSnapshot(Location, disk, "s", "job1");
        var now = Day1;
        var platform = new AzureVmPlatform(azure, azure.Reader, Location, "job1", _ => { }) { Now = () => now };
        var buffer = new byte[512];
        using var reader = platform.OpenDisk(disk, snapshot, null);
        reader.Read(0, buffer, 512);
        Assert.Equal(1, azure.Grants);

        now += AzureVmPlatform.SasDuration - AzureVmPlatform.SasRenewBefore + TimeSpan.FromMinutes(1);
        reader.Read(0, buffer, 512);
        Assert.Equal(2, azure.Grants);

        azure.Expired.Add($"sas:{snapshot}#2");
        reader.Read(0, buffer, 512);
        Assert.Equal(3, azure.Grants);
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(buffer, 0, 4));
    }

    [Fact]
    public void A_delta_taken_up_drops_the_record_left_half_written()
    {
        var file = Path.Combine(_dir, "d.rdelta");
        Directory.CreateDirectory(_dir);
        var one = Enumerable.Repeat((byte)1, 4096).ToArray();
        using (var d = ReverseDelta.Create(file, Size)) d.Add(0, one);
        using (var f = new FileStream(file, FileMode.Append)) f.Write(new byte[30]); // cut in the middle of a record head
        using (var d = ReverseDelta.Append(file, Size)) d.Add(4L << 20, one);
        Assert.Equal([0L, 4L << 20], ReverseDelta.Read(file).Select(r => r.Offset));
    }

    [Fact]
    public void A_new_week_is_a_checked_copy_and_damaged_blocks_come_again()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        Write(os, 1L << 20, "week one");
        Write(os, 13L << 20, "stays the same");
        Run(azure, Day1);
        var first = Manifest.Weeks.Single();
        // Bit rot on the destination, in a block that does not change.
        using (var f = new FileStream(Path.Combine(Root, first.Folder, "os-os.vhd"), FileMode.Open))
        {
            f.Seek((13L << 20) + 2, SeekOrigin.Begin);
            f.WriteByte((byte)'X');
        }
        Write(os, 1L << 20, "week two");
        var r = Run(azure, Day1.AddDays(7));
        Assert.Equal("synthetic", r.Kind);
        Assert.Equal(1, r.BlocksRepaired);
        Assert.Equal(2, Manifest.Weeks.Count);
        Assert.Equal(os, Disk(Manifest.Weeks[1]));
    }

    [Fact]
    public void Weeks_go_once_their_last_point_is_past_the_retention()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        for (var d = 0; d < 28; d++)
        {
            Write(os, 0, "day " + d);
            Run(azure, Day1.AddDays(d), retention: 18);
        }
        var weeks = Manifest.Weeks;
        // Days 0-6, 7-13, 14-20, 21-27: the first week's last point (day 6) is 21 days old.
        Assert.Equal(3, weeks.Count);
        Assert.Equal(Day1.AddDays(7), weeks[0].StartUtc);
        Assert.False(Directory.Exists(Path.Combine(Root, "full-" + Day1.ToString("yyyyMMdd-HHmm"))));
        Assert.Equal(os, Disk(weeks[^1]));
    }

    [Fact]
    public void A_disk_added_to_the_vm_starts_a_new_week()
    {
        var azure = new FakeAzure();
        Write(azure.Disks["/disks/os"], 0, "os");
        Run(azure, Day1);
        azure.Disks["/disks/data"] = new byte[Size];
        Write(azure.Disks["/disks/data"], 4096, "data");
        var r = Run(azure, Day1.AddDays(1));
        Assert.Equal("full", r.Kind);
        Assert.Equal(2, Manifest.Weeks.Count);
        Assert.Equal(azure.Disks["/disks/data"], Disk(Manifest.Weeks[1], "lun0-data.vhd"));
        Assert.Equal(azure.Disks["/disks/os"], Disk(Manifest.Weeks[1]));
    }

    [Fact]
    public void Azure_vm_locations_parse()
    {
        Assert.Equal("rg-prod", Location.ResourceGroup);
        Assert.Null(AzureVmLocation.TryParse("azvm://not-a-guid/rg/vm"));
        Assert.Null(AzureVmLocation.TryParse("azvm://00000000-0000-0000-0000-000000000001/rg"));
        Assert.Null(AzureVmLocation.TryParse("azvm://00000000-0000-0000-0000-000000000001/rg/.."));
        Assert.True(PathUtil.IsAbsolute(Location.ToString()));
    }

    /// <summary>
    /// A platform like VMware: one snapshot for every disk, deleted as soon as the point is written; the base of the
    /// next run is a change id, and the platform keeps the disk's state for each id it gave (as CBT does).
    /// </summary>
    private sealed class ChangeIdPlatform : IVmPlatform
    {
        public readonly byte[] Disk = new byte[Size];
        public readonly Dictionary<string, byte[]> Snapshots = [];
        public readonly Dictionary<string, byte[]> ChangeIds = [];
        private int _n;

        public string FolderName => "vm01";
        public VmInfo GetVm() => new("vm-42", "vm01", [new VmDisk("2000", "Hard disk 1", Size, null)], "{}");

        public Dictionary<string, string> CreateSnapshots(VmInfo vm, string stamp)
        {
            var id = "snapshot-" + ++_n;
            Snapshots[id] = (byte[])Disk.Clone();
            return vm.Disks.ToDictionary(d => d.Id, _ => id);
        }

        public string BaseOf(VmDisk disk, string snapshot)
        {
            var id = $"52 {snapshot}/{disk.Id}";
            ChangeIds[id] = Snapshots[snapshot];
            return id;
        }

        public bool CanDiff(VmDisk disk, string baseRef) => ChangeIds.ContainsKey(baseRef);

        public bool CanResume => false;

        public bool SnapshotExists(string snapshot) => Snapshots.ContainsKey(snapshot);

        public IVmDiskReader OpenDisk(VmDisk disk, string snapshot, string? baseRef) =>
            new Reader(Snapshots[snapshot], baseRef == null ? null : ChangeIds[baseRef]);

        public void Cleanup(IReadOnlyCollection<string> keep)
        {
            foreach (var id in Snapshots.Keys.Where(id => !keep.Contains(id)).ToList()) Snapshots.Remove(id);
        }

        private sealed class Reader(byte[] data, byte[]? before) : IVmDiskReader
        {
            public DiskChanges Changes()
            {
                var written = new List<DiskRange>();
                for (long s = 0; s < data.Length; s += 512)
                    if (before != null ? !before.AsSpan((int)s, 512).SequenceEqual(data.AsSpan((int)s, 512)) : data.AsSpan((int)s, 512).ContainsAnyExcept((byte)0))
                        written.Add(new DiskRange(s, 512));
                return new DiskChanges(written, []);
            }

            public void Read(long offset, byte[] buffer, int count) => data.AsSpan((int)offset, count).CopyTo(buffer);
            public void Dispose() { }
        }
    }

    [Fact]
    public void A_platform_with_change_ids_keeps_no_snapshot_between_runs()
    {
        var vmware = new ChangeIdPlatform();
        Write(vmware.Disk, 0, "boot");
        var backup = new VmImageBackup(_ => { }) { Threads = 2 };
        Assert.Equal("full", backup.Run(vmware, _dir, 18, Day1, default).Kind);
        Assert.Empty(vmware.Snapshots);

        Write(vmware.Disk, 13L << 20, "changed");
        var r = backup.Run(vmware, _dir, 18, Day1.AddDays(1), default);
        Assert.Equal("incremental", r.Kind);
        Assert.Equal(512, r.BytesDownloaded);
        Assert.Empty(vmware.Snapshots);
        var manifest = VmImageBackup.Load(Path.Combine(_dir, "vm01"))!;
        Assert.StartsWith("52 snapshot-2/", manifest.Base["2000"]);
        var vhd = File.ReadAllBytes(Path.Combine(_dir, "vm01", manifest.Weeks.Single().Folder, "os-Hard_disk_1.vhd"));
        Assert.Equal(vmware.Disk, vhd[..(int)Size]);
    }

    [Theory]
    [InlineData("srv01", true)]
    [InlineData("web.prod-01", true)]
    [InlineData("SQL (old)", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("..\\x", false)]
    [InlineData("a/b", false)]
    [InlineData("C:x", false)]
    [InlineData("trailing.", false)]
    [InlineData("CON", false)]
    [InlineData("nul.txt", false)]
    public void Vm_folder_names_stay_inside_the_destination(string name, bool ok)
    {
        Assert.Equal(ok, PathUtil.IsPlainName(name));
        if (!ok) Assert.Throws<InvalidDataException>(() => VmImageBackup.VmFolder(_dir, name));
    }

    [Fact]
    public void A_manifest_naming_a_folder_outside_is_refused()
    {
        var azure = new FakeAzure();
        Run(azure, Day1);
        var file = Path.Combine(Root, VmImageBackup.ManifestName);
        var text = File.ReadAllText(file);
        var folder = Manifest.Weeks.Single().Folder;
        File.WriteAllText(file, text.Replace($"\"{folder}\"", "\"..\\\\..\\\\elsewhere\""));
        Assert.Throws<InvalidDataException>(() => VmImageBackup.Load(Root));
        Assert.Throws<InvalidDataException>(() => Run(azure, Day1.AddDays(1)));
    }

    [Theory]
    // Every 7 calendar days: a run a few seconds later than the chain's start still counts the 7th day.
    [InlineData(VmFullEvery.Days, 7, "2026-12-01 02:00:30", "2026-12-08 02:00:05", true)]
    [InlineData(VmFullEvery.Days, 7, "2026-12-01 02:00", "2026-12-07 23:59", false)]
    [InlineData(VmFullEvery.Days, 1, "2026-12-01 02:00", "2026-12-02 01:00", true)]
    // Weekly on Sunday (2026-12-06): due on that day, or at the first run after it when it was missed.
    [InlineData(VmFullEvery.Weekly, 0, "2026-12-01 02:00", "2026-12-05 02:00", false)]
    [InlineData(VmFullEvery.Weekly, 0, "2026-12-01 02:00", "2026-12-06 02:00", true)]
    [InlineData(VmFullEvery.Weekly, 0, "2026-12-01 02:00", "2026-12-08 02:00", true)]
    [InlineData(VmFullEvery.Weekly, 0, "2026-12-06 02:00", "2026-12-12 02:00", false)]
    // Monthly on the 1st; and on day 31, which is the last day in shorter months.
    [InlineData(VmFullEvery.Monthly, 1, "2026-12-01 02:00", "2026-12-31 02:00", false)]
    [InlineData(VmFullEvery.Monthly, 1, "2026-12-01 02:00", "2027-01-01 02:00", true)]
    [InlineData(VmFullEvery.Monthly, 1, "2026-12-15 02:00", "2027-01-03 02:00", true)]
    [InlineData(VmFullEvery.Monthly, 31, "2027-02-01 02:00", "2027-02-28 02:00", true)]
    [InlineData(VmFullEvery.Monthly, 31, "2027-02-28 02:00", "2027-03-30 02:00", false)]
    public void Fulls_follow_the_schedule(VmFullEvery every, int value, string chainStart, string now, bool due)
    {
        var o = new VmBackupOptions { FullEvery = every, FullDays = value, FullWeekDay = (DayOfWeek)value, FullMonthDay = value };
        Assert.Equal(due, o.FullDue(DateTime.Parse(chainStart), DateTime.Parse(now)));
    }

    [Fact]
    public void Runs_stay_incremental_until_the_schedule_asks_for_a_full()
    {
        var azure = new FakeAzure();
        var monthly = new VmBackupOptions { FullEvery = VmFullEvery.Monthly, FullMonthDay = 1 };
        Write(azure.Disks["/disks/os"], 0, "boot");
        Assert.Equal("full", Run(azure, Day1, schedule: monthly).Kind);
        for (var d = 1; d < 30; d++)
        {
            Write(azure.Disks["/disks/os"], 4096, "day " + d);
            Assert.Equal("incremental", Run(azure, Day1.AddDays(d), retention: 0, schedule: monthly).Kind);
        }
        Assert.Single(Manifest.Weeks);
        Assert.Equal(30, Manifest.Weeks.Single().Points.Count);
        Assert.Equal("synthetic", Run(azure, Day1.AddDays(31), retention: 0, schedule: monthly).Kind);
        Assert.Equal(2, Manifest.Weeks.Count);
        Assert.StartsWith("full-", Manifest.Weeks[1].Folder);
    }

    [Fact]
    public void An_active_full_downloads_every_disk_again()
    {
        var azure = new FakeAzure();
        var active = new VmBackupOptions { FullDays = 2, ActiveFull = true };
        Write(azure.Disks["/disks/os"], 0, "boot");
        Write(azure.Disks["/disks/os"], 9L << 20, "data");
        Run(azure, Day1, schedule: active);
        Write(azure.Disks["/disks/os"], 4096, "changed");
        Assert.Equal("incremental", Run(azure, Day1.AddDays(1), schedule: active).Kind);
        var r = Run(azure, Day1.AddDays(2), schedule: active);
        Assert.Equal("full", r.Kind);
        // Everything the disk holds comes again, not only what changed.
        Assert.True(r.BytesDownloaded >= 3 * 512, $"downloaded {r.BytesDownloaded}");
        Assert.Contains(r.Notes, n => n.StartsWith("Active full"));
        Assert.Equal(azure.Disks["/disks/os"], Disk(Manifest.Weeks[1]));
    }

    /// <summary>Reads a differencing VHD the way Windows would: blocks from the child, the rest from the parent.</summary>
    private static byte[] ReadDifferencing(string child, string parent)
    {
        var c = File.ReadAllBytes(child);
        Assert.Equal("conectix", System.Text.Encoding.ASCII.GetString(c, 0, 8));
        Assert.Equal("conectix", System.Text.Encoding.ASCII.GetString(c, c.Length - 512, 8));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(60)));
        Assert.Equal("cxsparse", System.Text.Encoding.ASCII.GetString(c, 512, 8));
        var (parentId, _, _) = Vhd.ReadFooter(parent);
        Assert.Equal(parentId, new Guid(c.AsSpan(512 + 40, 16), bigEndian: true));
        var bat = BinaryPrimitives.ReadInt64BigEndian(c.AsSpan(512 + 16));
        var entries = BinaryPrimitives.ReadInt32BigEndian(c.AsSpan(512 + 28));
        var data = File.ReadAllBytes(parent)[..(int)Size];
        for (var i = 0; i < entries; i++)
        {
            var sector = BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan((int)bat + i * 4));
            if (sector == uint.MaxValue) continue;
            c.AsSpan((int)(sector * 512L + 512), Vhd.DiffBlockSize).CopyTo(data.AsSpan(i * Vhd.DiffBlockSize));
        }
        return data;
    }
}
