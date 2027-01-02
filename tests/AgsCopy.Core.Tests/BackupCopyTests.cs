using System.Text;
using AgsCopy.Core.Models;
using AgsCopy.Core.Sync;
using AgsCopy.Vm;

namespace AgsCopy.Core.Tests;

public class BackupCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-bcopy-" + Guid.NewGuid().ToString("N"));
    private string Job => Path.Combine(_root, "job");
    private string Copy => Path.Combine(_root, "copy");
    private readonly List<string> _log = [];

    public BackupCopyTests()
    {
        Directory.CreateDirectory(Job);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private BackupCopyResult Run(BackupCopySettings? settings = null) =>
        BackupCopy.Run(() => new LocalSource(Job), () => new LocalTarget(Copy), settings ?? new BackupCopySettings { Threads = 2 },
            line => { lock (_log) _log.Add(line); }, null, default);

    private void Put(string relative, string text) => Put(relative, Encoding.UTF8.GetBytes(text));

    private void Put(string relative, byte[] data)
    {
        var path = Path.Combine(Job, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    private static byte[] Gzip(string text)
    {
        using var m = new MemoryStream();
        using (var gz = AgsGzip.Create(m)) gz.Write(Encoding.UTF8.GetBytes(text));
        return m.ToArray();
    }

    private static byte[] Encrypt(byte[] data, CryptKey key)
    {
        using var m = new MemoryStream();
        using (var e = AgsCrypt.Encrypt(m, key)) e.Write(data);
        return m.ToArray();
    }

    private static string Read(Stream s)
    {
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    [Fact]
    public void The_tree_is_copied_as_it_is_then_only_what_changed()
    {
        Put("a.txt", "one");
        Put("docs/b.txt.gz", Gzip("compressed"));
        var stamp = DateTime.Now.AddDays(-1).ToString(Versions.StampFormat);
        Put($"_AGS-Copy-Versions/{stamp}/docs/b.txt.gz", Gzip("older"));
        Put("docs/left.agscopy-tmp", "a copy the job was writing");

        var r1 = Run();
        Assert.Equal(3, r1.FilesCopied);
        Assert.Equal(2, r1.FilesVerified);
        Assert.Empty(r1.Errors);
        Assert.Equal("one", File.ReadAllText(Path.Combine(Copy, "a.txt")));
        Assert.Equal(Gzip("compressed").Length, new FileInfo(Path.Combine(Copy, "docs", "b.txt.gz")).Length);
        Assert.True(File.Exists(Path.Combine(Copy, "_AGS-Copy-Versions", stamp, "docs", "b.txt.gz")));
        Assert.False(File.Exists(Path.Combine(Copy, "docs", "left.agscopy-tmp")));

        var r2 = Run();
        Assert.Equal(0, r2.FilesCopied);
        Assert.Equal(3, r2.FilesUnchanged);

        Put("a.txt", "one, then two");
        var r3 = Run();
        Assert.Equal(1, r3.FilesCopied);
        Assert.Equal("one, then two", File.ReadAllText(Path.Combine(Copy, "a.txt")));
    }

    [Fact]
    public void A_damaged_gz_is_not_copied_and_the_copy_keeps_what_it_had()
    {
        var good = Gzip(new string('x', 5000) + "the content");
        Put("b.txt.gz", good);
        Run();

        var bad = (byte[])good.Clone();
        bad[^6] ^= 0xFF; // the CRC-32 in the trailer
        Put("b.txt.gz", bad);
        File.SetLastWriteTimeUtc(Path.Combine(Job, "b.txt.gz"), DateTime.UtcNow.AddMinutes(5));
        var r = Run();
        Assert.Equal(1, r.FilesDamaged);
        Assert.Equal(0, r.FilesCopied);
        Assert.Single(r.Errors);
        Assert.Equal(good, File.ReadAllBytes(Path.Combine(Copy, "b.txt.gz")));
        Assert.Empty(Directory.GetFiles(Copy, "*.agscopy-tmp"));
    }

    [Fact]
    public void A_gz_that_is_not_ours_is_copied_unchecked()
    {
        using (var m = new MemoryStream())
        {
            using (var gz = new System.IO.Compression.GZipStream(m, System.IO.Compression.CompressionLevel.Fastest, true)) gz.Write("plain gzip"u8);
            Put("other.tar.gz", m.ToArray());
        }
        var r = Run();
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal(0, r.FilesVerified);
        Assert.Equal(0, r.FilesDamaged);
    }

    [Fact]
    public void What_the_job_deleted_leaves_the_copy_or_goes_to_its_versions()
    {
        Put("keep.txt", "k");
        Put("gone.txt", "g");
        Put("olddir/x.txt", "x");
        Run();
        File.Delete(Path.Combine(Job, "gone.txt"));
        Directory.Delete(Path.Combine(Job, "olddir"), true);

        var r = Run();
        Assert.Equal(2, r.Deleted);
        Assert.False(File.Exists(Path.Combine(Copy, "gone.txt")));
        Assert.False(Directory.Exists(Path.Combine(Copy, "olddir")));

        // A job that keeps no versions: the copy keeps what it deleted or replaced, for its own retention.
        Put("gone.txt", "g");
        Run();
        File.Delete(Path.Combine(Job, "gone.txt"));
        Put("keep.txt", "k2");
        var start = new DateTime(2027, 1, 2, 3, 4, 5);
        var r2 = Run(new BackupCopySettings { Threads = 1, OwnVersions = true, StartLocal = start });
        Assert.Equal(2, r2.Archived);
        var versions = Path.Combine(Copy, "_AGS-Copy-Versions", "2027-01-02_030405");
        Assert.Equal("g", File.ReadAllText(Path.Combine(versions, "gone.txt")));
        Assert.Equal("k", File.ReadAllText(Path.Combine(versions, "keep.txt")));
        Assert.Equal("k2", File.ReadAllText(Path.Combine(Copy, "keep.txt")));
    }

    [Fact]
    public void Folders_of_versions_stay_in_the_copy_until_its_retention()
    {
        var old = DateTime.Now.AddDays(-40).ToString(Versions.StampFormat);
        var recent = DateTime.Now.AddDays(-3).ToString(Versions.StampFormat);
        Put($"_AGS-Copy-Versions/{old}/a.txt", "old");
        Put($"_AGS-Copy-Versions/{recent}/a.txt", "recent");
        Run(new BackupCopySettings { RetentionDays = 0 });
        // The job's retention took both away: the copy keeps them by its own.
        Directory.Delete(Path.Combine(Job, "_AGS-Copy-Versions"), true);

        Run(new BackupCopySettings { RetentionDays = 0 });
        Assert.True(File.Exists(Path.Combine(Copy, "_AGS-Copy-Versions", old, "a.txt")));

        var r = Run(new BackupCopySettings { RetentionDays = 30 });
        Assert.Equal(1, r.VersionsRemoved);
        Assert.False(Directory.Exists(Path.Combine(Copy, "_AGS-Copy-Versions", old)));
        Assert.True(File.Exists(Path.Combine(Copy, "_AGS-Copy-Versions", recent, "a.txt")));
    }

    [Fact]
    public void Encrypted_files_are_checked_with_the_job_passwords()
    {
        var key = CryptKey.Derive("password of the job", CryptKey.NewSalt(), 1000);
        var keys = CryptKey.Candidates(["password of the job"]);
        Put("a.txt.agsenc", Encrypt(Encoding.UTF8.GetBytes("secret"), key));
        var bad = Encrypt(Encoding.UTF8.GetBytes(new string('s', 100_000)), key);
        bad[AgsCrypt.HeaderSize + 100] ^= 1;
        Put("b.txt.agsenc", bad);

        var r = Run(new BackupCopySettings { Keys = keys });
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal(1, r.FilesDamaged);
        Assert.True(File.Exists(Path.Combine(Copy, "a.txt.agsenc")));
        Assert.False(File.Exists(Path.Combine(Copy, "b.txt.agsenc")));

        // Without the passwords they are copied as they are.
        var r2 = Run();
        Assert.Equal(1, r2.FilesCopied);
        Assert.Equal(0, r2.FilesDamaged);
    }

    [Fact]
    public void The_copy_can_encrypt_what_the_job_wrote_plain()
    {
        Put("a.txt", "plain in the job");
        var key = CryptKey.Derive("password of the copy", CryptKey.NewSalt(), 1000);
        var r = Run(new BackupCopySettings { Encrypt = key });
        Assert.Equal(1, r.FilesCopied);
        Assert.False(File.Exists(Path.Combine(Copy, "a.txt")));
        using (var f = File.OpenRead(Path.Combine(Copy, "a.txt.agsenc")))
            Assert.Equal("plain in the job", Read(AgsCrypt.Decrypt(f, CryptKey.Candidates(["password of the copy"]))));

        var r2 = Run(new BackupCopySettings { Encrypt = key });
        Assert.Equal(0, r2.FilesCopied);
        Assert.Equal(1, r2.FilesUnchanged);
    }

    // ---- VM backups ----

    private VmImageTests.FakeAzure _azure = new();
    private string VmFolder => VmImageBackup.VmFolder(Job, VmImageTests.Location.VmName);
    private string CopyVmFolder => Path.Combine(Copy, Path.GetRelativePath(Job, VmFolder));

    private void BackupVm(DateTime now, int retention = 18) =>
        new VmImageBackup(_ => { }) { Threads = 2, TimeZone = TimeZoneInfo.Utc, CheckpointEvery = TimeSpan.Zero }
            .Run(new AzureVmPlatform(_azure, _azure.Reader, VmImageTests.Location, "job1", _ => { }), Job, retention, now, default);

    private static readonly DateTime Day1 = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);

    private static void Write(byte[] disk, long offset, string text) => Encoding.ASCII.GetBytes(text).CopyTo(disk, offset);

    private void AssertSameVm()
    {
        foreach (var file in Directory.GetFiles(VmFolder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(VmFolder, file);
            Assert.True(File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(CopyVmFolder, rel))), rel);
        }
        Assert.False(File.Exists(Path.Combine(CopyVmFolder, BackupCopy.VmIncompleteMarker)));
    }

    [Fact]
    public void A_vm_backup_is_copied_then_only_the_blocks_that_changed()
    {
        var os = _azure.Disks["/disks/os"];
        Write(os, 0, "boot sector");
        Write(os, 9L << 20, "block 2");
        BackupVm(Day1);

        var r1 = Run();
        Assert.Equal(1, r1.VmFolders);
        Assert.Equal(2, r1.VmBlocksCopied);
        AssertSameVm();

        Write(os, 9L << 20, "block 2 changed");
        BackupVm(Day1.AddDays(1));
        var r2 = Run();
        Assert.Equal(1, r2.VmBlocksCopied);
        Assert.Empty(r2.Errors);
        AssertSameVm();

        // A new chain (the job's synthetic full) starts from the chain before in the copy: nothing goes over the line.
        BackupVm(Day1.AddDays(8));
        _log.Clear();
        var r3 = Run();
        Assert.Empty(r3.Errors);
        Assert.Equal(0, r3.VmBlocksCopied);
        Assert.Contains(_log, l => l.Contains("started from"));
        Assert.Equal(2, Directory.GetDirectories(CopyVmFolder).Count(d => Directory.GetFiles(d, "*.vhd").Length > 0));
        AssertSameVm();
    }

    [Fact]
    public void A_vm_copy_cut_short_goes_on_from_where_it_stopped()
    {
        var os = _azure.Disks["/disks/os"];
        for (var b = 0; b < 5; b++) Write(os, b * (4L << 20), "block " + b);
        BackupVm(Day1);

        using var cts = new CancellationTokenSource();
        var blocks = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => BackupCopy.Run(() => new LocalSource(Job), () => new LocalTarget(Copy),
            new BackupCopySettings { Threads = 1, CheckpointBlocks = 1 }, _ => { }, n =>
            {
                if (n == 4 << 20 && ++blocks == 3) cts.Cancel();
            }, cts.Token));
        Assert.True(File.Exists(Path.Combine(CopyVmFolder, BackupCopy.VmIncompleteMarker)));

        var r = Run();
        Assert.Equal(2, r.VmBlocksCopied);
        AssertSameVm();
    }

    [Fact]
    public void A_vm_whose_backup_was_cut_short_waits_for_the_next()
    {
        Write(_azure.Disks["/disks/os"], 0, "boot");
        BackupVm(Day1);
        Run();
        var manifest = Path.Combine(VmFolder, BackupCopy.VmManifestName);
        var text = File.ReadAllText(manifest);
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        node["pending"] = new System.Text.Json.Nodes.JsonObject { ["folder"] = "x" };
        File.WriteAllText(manifest, node.ToJsonString());
        var copied = File.ReadAllText(Path.Combine(CopyVmFolder, BackupCopy.VmManifestName));

        var r = Run();
        Assert.Equal(0, r.VmFolders);
        Assert.Single(r.Notes);
        Assert.Equal(copied, File.ReadAllText(Path.Combine(CopyVmFolder, BackupCopy.VmManifestName)));
    }

    [Fact]
    public void A_block_that_does_not_match_its_hash_stops_the_copy_of_the_vm()
    {
        Write(_azure.Disks["/disks/os"], 0, "boot");
        BackupVm(Day1);
        var vhd = Directory.GetFiles(VmFolder, "*.vhd", SearchOption.AllDirectories).Single();
        using (var f = File.OpenWrite(vhd))
        {
            f.Position = 1;
            f.WriteByte(0x42);
        }
        var r = Run();
        Assert.Equal(0, r.VmFolders);
        Assert.Single(r.Errors);
        Assert.True(File.Exists(Path.Combine(CopyVmFolder, BackupCopy.VmIncompleteMarker)));
    }

    [Fact]
    public void Chains_the_job_removed_stay_in_the_copy_for_its_retention()
    {
        Write(_azure.Disks["/disks/os"], 0, "boot");
        BackupVm(Day1, retention: 18);
        Run(new BackupCopySettings { RetentionDays = 0 });
        var first = Directory.GetDirectories(VmFolder).Single();
        // A later full, and the job's retention takes the first chain away.
        BackupVm(Day1.AddDays(8), retention: 18);
        BackupVm(Day1.AddDays(30), retention: 18);
        Assert.False(Directory.Exists(first));

        Run(new BackupCopySettings { RetentionDays = 0 });
        Assert.True(Directory.Exists(Path.Combine(CopyVmFolder, Path.GetFileName(first))));
        var weeks = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(CopyVmFolder, BackupCopy.VmManifestName)))!["weeks"]!.AsArray();
        Assert.Equal(Directory.GetDirectories(VmFolder).Length + 1, weeks.Count);

        var r = Run(new BackupCopySettings { RetentionDays = 10 });
        Assert.True(r.ChainsRemoved >= 1);
        Assert.False(Directory.Exists(Path.Combine(CopyVmFolder, Path.GetFileName(first))));
    }

    [Fact]
    public void A_vm_the_job_no_longer_has_stays_in_the_copy()
    {
        Write(_azure.Disks["/disks/os"], 0, "boot");
        BackupVm(Day1);
        Run();
        Directory.Delete(VmFolder, true);
        var r = Run();
        Assert.Equal(0, r.Deleted);
        Assert.True(File.Exists(Path.Combine(CopyVmFolder, BackupCopy.VmManifestName)));
    }

    [Fact]
    public void The_job_copied_must_be_an_ordinary_one()
    {
        var job = new CopyJob { Name = "copy", Source = new JobEndpoint { Path = @"D:\Backup" }, Destination = new JobEndpoint { Path = @"E:\Copy" } };
        job.CopyOf = new BackupCopyOptions { JobId = job.Id };
        Assert.Contains(JobValidator.Validate(job, "en"), e => e.Contains("not another copy"));
        job.CopyOf = new BackupCopyOptions { JobId = Guid.NewGuid(), RetentionDays = 5000 };
        Assert.Contains(JobValidator.Validate(job, "en"), e => e.Contains("3650"));
        job.CopyOf.RetentionDays = 90;
        Assert.DoesNotContain(JobValidator.Validate(job, "en"), e => e.Contains("3650") || e.Contains("not another copy"));
        Assert.Contains(JobDescriber.Describe(job), l => l.Text.Contains("90"));
    }
}
