using System.Buffers.Binary;
using AgsCopy.Core;
using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

public class VmImageTests : IDisposable
{
    private const long Size = 20L << 20; // 5 blocks of 4 MiB
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agscopy-vm-" + Guid.NewGuid().ToString("N"));
    private static readonly AzureVmLocation Location = AzureVmLocation.TryParse("azvm://00000000-0000-0000-0000-000000000001/rg-prod/srv01")!;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    /// <summary>Azure with disks in memory: a snapshot is a copy of the disk; a SAS names it.</summary>
    private sealed class FakeAzure : IAzureCompute
    {
        public readonly Dictionary<string, byte[]> Disks = new() { ["/disks/os"] = new byte[Size] };
        public readonly Dictionary<string, byte[]> Snapshots = [];
        public int FailReadsAfter = int.MaxValue;
        public int Reads;

        public AzureVm GetVm(AzureVmLocation vm) =>
            new("/vms/srv01", "srv01", "westeurope", Disks.Select(d => new AzureDisk(d.Key, d.Key.Split('/')[^1], d.Value.Length, d.Key.EndsWith("os") ? null : 0)).ToList(), "{}");

        public string CreateSnapshot(AzureVmLocation vm, AzureDisk disk, string name, string jobTag)
        {
            var id = "/snapshots/" + name;
            Snapshots[id] = (byte[])Disks[disk.Id].Clone();
            return id;
        }

        public bool SnapshotExists(string id) => Snapshots.ContainsKey(id);
        public string GrantRead(string id, TimeSpan duration) => "sas:" + id;
        public void RevokeRead(string id) { }
        public void DeleteSnapshot(string id) => Snapshots.Remove(id);
        public List<string> JobSnapshots(AzureVmLocation vm, string jobTag) => Snapshots.Keys.ToList();

        public ISnapshotReader Reader(string sas) => new FakeReader(this, Snapshots[sas[4..]]);
    }

    private sealed class FakeReader(FakeAzure azure, byte[] data) : ISnapshotReader
    {
        public DiskChanges Changes(long diskSize, string? previousSas)
        {
            var before = previousSas == null ? null : azure.Snapshots[previousSas[4..]];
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
            if (Interlocked.Increment(ref azure.Reads) > azure.FailReadsAfter) throw new IOException("network down");
            data.AsSpan((int)offset, count).CopyTo(buffer);
        }
    }

    private VmBackupResult Run(FakeAzure azure, DateTime now, int retention = 18) =>
        new VmImageBackup(azure, azure.Reader, _ => { }) { Threads = 2 }.Run(Location, _dir, "job1", retention, now, default);

    private string Root => VmImageBackup.VmFolder(_dir, Location);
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
    public void A_run_cut_short_is_undone_by_the_next()
    {
        var azure = new FakeAzure();
        var os = azure.Disks["/disks/os"];
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "block " + b);
        Run(azure, Day1);
        var before = (byte[])os.Clone();
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20) + 100, "changed " + b);
        azure.Reads = 0;
        azure.FailReadsAfter = 3;
        Assert.ThrowsAny<Exception>(() => Run(azure, Day1.AddDays(1)));
        Assert.NotNull(Manifest.Pending);
        Assert.Single(azure.Snapshots); // the cut run's snapshot deleted, the base kept

        azure.FailReadsAfter = int.MaxValue;
        var r = Run(azure, Day1.AddDays(2));
        Assert.Contains(r.Notes, n => n.Contains("cut short"));
        Assert.Null(Manifest.Pending);
        var week = Manifest.Weeks.Single();
        Assert.Equal(os, Disk(week));
        // The point before the crash is still reachable.
        Assert.Equal(before, ReadDifferencing(VmImageBackup.PointDisk(Root, week, week.Disks[0], Day1, Path.Combine(_dir, "w")), Path.Combine(Root, week.Folder, "os-os.vhd")));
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
        Assert.False(Directory.Exists(Path.Combine(Root, "week-" + Day1.ToString("yyyyMMdd-HHmm"))));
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
        Assert.True(PathUtil.IsAbsolute(Location.ToString()));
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
