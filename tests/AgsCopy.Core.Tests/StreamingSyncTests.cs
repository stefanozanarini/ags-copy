using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;
using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

/// <summary>The copy engine reading both trees while it copies, with the destination index.</summary>
public sealed class StreamingSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-stream-" + Guid.NewGuid().ToString("N"));
    private string Src => Path.Combine(_root, "src");
    private string Dst => Path.Combine(_root, "dst");
    private string IndexFile => Path.Combine(_root, "index.gz");
    private static readonly DateTime T0 = new(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);

    public StreamingSyncTests() => Directory.CreateDirectory(Src);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static void Write(string root, string rel, string text, DateTime? time = null)
    {
        var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        File.SetLastWriteTimeUtc(p, time ?? T0);
    }

    private CopyJob Job(CopyMode mode = CopyMode.Copy, bool compress = false) => new()
    {
        Source = new JobEndpoint { Path = Src },
        Destination = new JobEndpoint { Path = Dst },
        Mode = mode,
        Options = new CopyOptions { Compress = compress, Retries = 0 },
    };

    /// <summary>A run as the service makes it: the index loaded, used (or checked in full) and saved.</summary>
    private async Task<SyncResult> Run(CopyJob job, bool extrasFirst = false, Func<ISourceStore>? source = null, DateTime? now = null, bool versions = false,
        int retries = 0, List<string>? log = null, SyncWalkProgress? progress = null, Func<ITargetStore>? target = null, CryptKey? key = null)
    {
        var index = DestinationIndex.Load(IndexFile) ?? new DestinationIndex();
        var walk = new SyncWalk { Exclusions = new Exclusions(job), Threads = 4, Index = index, Verify = index.NeedsVerify(now ?? DateTime.UtcNow), Progress = progress ?? new() };
        var result = await SyncEngine.RunAsync(walk, source ?? (() => new LocalSource(Src)), target ?? (() => new LocalTarget(Dst)), new SyncSettings
        {
            Mode = job.Mode, Compress = job.Options.Compress, Encryption = key, Threads = 3, Retries = retries, RetryWaitSeconds = 0, ExtrasFirst = extrasFirst, KeepVersions = versions,
            StartLocal = new DateTime(2026, 2, 1, 22, 0, 0),
        }, new ProgressCounter("x"), line => { if (log != null) lock (log) log.Add(line); }, default);
        Assert.True(walk.Progress.Done);
        index.Save(IndexFile);
        return result;
    }

    private void Tree(int folders, int files)
    {
        for (var d = 0; d < folders; d++)
            for (var f = 0; f < files; f++)
                Write(Src, $"d{d % 5}/sub{d}/f{f}.txt", $"{d}-{f}");
    }

    [Fact]
    public async Task Encrypted_backups_hold_nothing_readable_and_come_back_whole()
    {
        var key = CryptKey.Derive("una password lunga", CryptKey.NewSalt(), 1000);
        var big = string.Concat(Enumerable.Repeat("riga di un documento riservato\n", 20000));
        Write(Src, "doc/contratto.txt", big);
        Write(Src, "doc/foto.jpg", "jpeg bytes");
        Write(Src, "note.txt", "segreto");
        // A plain copy left by an earlier unencrypted backup: a mirror must not keep it.
        Write(Dst, "note.txt", "segreto");

        var r = await Run(Job(CopyMode.Mirror, compress: true), key: key);
        Assert.Equal(3, r.FilesCopied);
        var files = Directory.GetFiles(Dst, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Dst, f).Replace('\\', '/')).Order().ToList();
        Assert.Equal(["doc/contratto.txt.gz.agsenc", "doc/foto.jpg.agsenc", "note.txt.gz.agsenc"], files);
        foreach (var f in Directory.GetFiles(Dst, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("segret", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(f)));
        Assert.True(new FileInfo(Path.Combine(Dst, "doc", "contratto.txt.gz.agsenc")).Length < big.Length / 10); // compressed before

        // Unchanged: nothing copied again, though the sizes differ.
        r = await Run(Job(CopyMode.Mirror, compress: true), key: key, now: DateTime.UtcNow.AddDays(30));
        Assert.Equal(0, r.FilesCopied);
        Assert.Equal(3, r.FilesSkipped);

        // Restore with the key gives back the names and the bytes.
        var browser = new RestoreBrowser(new LocalSource(Dst), (_, _) => [key]);
        Assert.Equal(["doc", "note.txt"], browser.List(RestorePoint.Current, "").Select(i => i.Name).ToList());
        var back = Path.Combine(_root, "back");
        var restored = browser.Restore(RestorePoint.Current, ["doc", "note.txt"], back, false, new ProgressCounter("r"), _ => { }, default);
        Assert.Empty(restored.Errors);
        Assert.Equal(big, File.ReadAllText(Path.Combine(back, "doc", "contratto.txt")));
        Assert.Equal("jpeg bytes", File.ReadAllText(Path.Combine(back, "doc", "foto.jpg")));
        Assert.Equal(T0, File.GetLastWriteTimeUtc(Path.Combine(back, "note.txt")));

        // Without the password nothing comes back, and nothing half-written is left.
        var noKey = new RestoreBrowser(new LocalSource(Dst));
        var failed = noKey.Restore(RestorePoint.Current, ["note.txt"], Path.Combine(_root, "nokey"), false, new ProgressCounter("r"), _ => { }, default);
        Assert.Single(failed.Errors);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "nokey"), "*", SearchOption.AllDirectories));

        // The archive check authenticates every file and finds the one changed on the disk.
        var check = ArchiveCheck.Run(() => new LocalTarget(Dst), 2, d => d.ToString(), (_, _) => { }, _ => { }, default, (_, _) => [key]);
        Assert.Equal(3, check.Checked);
        Assert.Equal(0, check.Damaged);
        var stored = Path.Combine(Dst, "doc", "foto.jpg.agsenc");
        var bytes = File.ReadAllBytes(stored);
        bytes[^3] ^= 0x40;
        File.WriteAllBytes(stored, bytes);
        check = ArchiveCheck.Run(() => new LocalTarget(Dst), 2, d => d.ToString(), (_, _) => { }, _ => { }, default, (_, _) => [key]);
        Assert.Equal(1, check.Damaged);
        Assert.True(File.Exists(stored + ArchiveCheck.DamagedSuffix));
    }

    [Fact]
    public async Task Turning_compression_on_keeps_the_plain_copies_already_there()
    {
        // A destination filled by robocopy: the same files, without .gz. A mirror that deletes extras first
        // must neither delete them nor copy them all again.
        Write(Src, "a/one.ai", "one");
        Write(Src, "a/two.ai", "two");
        Write(Src, "a/changed.ai", "new text");
        Write(Dst, "a/one.ai", "one");
        Write(Dst, "a/two.ai", "two");
        Write(Dst, "a/changed.ai", "old", T0.AddDays(-1));
        Write(Dst, "a/gone.ai", "gone");

        var r = await Run(Job(CopyMode.Mirror, compress: true), extrasFirst: true);
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal(2, r.FilesSkipped);
        Assert.Equal("one", File.ReadAllText(Path.Combine(Dst, "a", "one.ai")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(Dst, "a", "two.ai")));
        Assert.False(File.Exists(Path.Combine(Dst, "a", "one.ai" + Compression.Suffix)));
        // A file changed in the source gets its .gz, and its old plain copy goes; one the source lost goes too.
        Assert.True(File.Exists(Path.Combine(Dst, "a", "changed.ai" + Compression.Suffix)));
        Assert.False(File.Exists(Path.Combine(Dst, "a", "changed.ai")));
        Assert.False(File.Exists(Path.Combine(Dst, "a", "gone.ai")));

        // From the index as well, the next run keeps them.
        var again = await Run(Job(CopyMode.Mirror, compress: true), extrasFirst: true);
        Assert.Equal(0, again.FilesCopied);
        Assert.Equal(3, again.FilesSkipped);
        Assert.True(File.Exists(Path.Combine(Dst, "a", "one.ai")));
    }

    [Fact]
    public async Task Copies_everything_then_reads_the_destination_from_the_index()
    {
        Tree(30, 4);
        Write(Src, "docs/report.txt", new string('a', 5000));

        var first = await Run(Job(compress: true));
        Assert.Equal(121, first.FilesCopied);
        Assert.True(first.DestinationVerified);
        Assert.True(File.Exists(Path.Combine(Dst, "docs", "report.txt" + Compression.Suffix)));

        var second = await Run(Job(compress: true));
        Assert.Equal(0, second.FilesCopied);
        Assert.Equal(121, second.FilesSkipped);
        Assert.False(second.DestinationVerified);
        Assert.Equal(0, second.DestinationFoldersRead);
        Assert.Equal(first.FoldersRead, second.FoldersRead);

        // A file changed in the source is copied again from the index alone.
        Write(Src, "d1/sub1/f0.txt", "changed", T0.AddHours(1));
        Write(Src, "new/one.txt", "1");
        var third = await Run(Job(compress: true));
        Assert.Equal(2, third.FilesCopied);
        Assert.Equal("changed", Gunzip(Path.Combine(Dst, "d1", "sub1", "f0.txt" + Compression.Suffix)));
    }

    [Fact]
    public async Task Space_saved_by_compression_per_run_and_at_the_full_check()
    {
        Write(Src, "a/one.txt", new string('a', 20000));
        Write(Src, "a/two.txt", new string('b', 30000));
        Write(Src, "a/photo.jpg", "jpeg"); // not compressed

        long OnDisk() => Directory.EnumerateFiles(Dst, "*" + Compression.Suffix, SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        var first = await Run(Job(compress: true));
        Assert.Equal(2, first.FilesCompressed);
        Assert.Equal(50000, first.CompressedOriginal);
        Assert.Equal(OnDisk(), first.CompressedStored);
        Assert.True(first.CompressedStored < 1000);
        // The first run reads the whole destination: the total is there.
        Assert.Equal(new CompressionTotal(2, 50000, OnDisk()), first.DestinationCompressed);

        Write(Src, "a/three.txt", new string('c', 10000));
        var trusted = await Run(Job(compress: true));
        Assert.Equal(10000, trusted.CompressedOriginal);
        Assert.Null(trusted.DestinationCompressed);

        // At the full check: what was there, measured in the destination, and what this run writes.
        Write(Src, "a/four.txt", new string('d', 5000));
        var check = await Run(Job(compress: true), now: DateTime.UtcNow.AddDays(DestinationIndex.VerifyDays + 1));
        Assert.True(check.DestinationVerified);
        Assert.Equal(new CompressionTotal(4, 65000, OnDisk()), check.DestinationCompressed);
        Assert.Equal(65000 - OnDisk(), check.DestinationCompressed!.Saved);
    }

    private static string Gunzip(string path)
    {
        using var z = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
        return new StreamReader(z).ReadToEnd();
    }

    [Fact]
    public async Task A_file_deleted_from_the_destination_comes_back_at_the_full_check()
    {
        Write(Src, "a/x.txt", "x");
        Write(Src, "a/y.txt", "y");
        await Run(Job());
        File.Delete(Path.Combine(Dst, "a", "x.txt"));

        var trusted = await Run(Job());
        Assert.Equal(0, trusted.FilesCopied);

        var check = await Run(Job(), now: DateTime.UtcNow.AddDays(DestinationIndex.VerifyDays + 1));
        Assert.True(check.DestinationVerified);
        Assert.Equal(1, check.FilesCopied);
        Assert.True(File.Exists(Path.Combine(Dst, "a", "x.txt")));
    }

    [Fact]
    public async Task An_emptied_destination_is_read_in_full()
    {
        Write(Src, "a/x.txt", "x");
        Write(Src, "b.txt", "b");
        await Run(Job());
        Directory.Delete(Dst, true);
        Directory.CreateDirectory(Dst);

        var r = await Run(Job());
        Assert.True(r.DestinationVerified);
        Assert.Equal(2, r.FilesCopied);
    }

    [Fact]
    public async Task Mirror_deletes_extras_and_the_index_forgets_them()
    {
        Write(Src, "a.txt", "a");
        Write(Src, "keep/k.txt", "k");
        Write(Dst, "old.txt", "old");
        Write(Dst, "gone/x.txt", "x");
        Write(Dst, "gone/deep/y.txt", "y");

        var copy = await Run(Job(CopyMode.Copy));
        Assert.Equal(3, copy.FilesExtra);
        Assert.Equal(1, copy.DirsExtra);
        Assert.True(File.Exists(Path.Combine(Dst, "old.txt")));

        // From the index this time: the extras are still known.
        var mirror = await Run(Job(CopyMode.Mirror));
        Assert.False(mirror.DestinationVerified);
        Assert.Equal(2, mirror.DeletedCount);
        Assert.Equal(3, mirror.FilesExtra);
        Assert.False(File.Exists(Path.Combine(Dst, "old.txt")));
        Assert.False(Directory.Exists(Path.Combine(Dst, "gone")));

        var again = await Run(Job(CopyMode.Mirror));
        Assert.False(again.DestinationVerified);
        Assert.Equal(0, again.FilesExtra + again.DeletedCount + again.FilesCopied);
    }

    [Fact]
    public async Task A_file_the_index_does_not_know_is_kept_as_a_version()
    {
        Write(Src, "a/x.txt", "x");
        await Run(Job(), versions: true);
        Write(Dst, "a/y.txt", "put there by hand");
        Write(Src, "a/y.txt", "from the source", T0.AddHours(1));

        var r = await Run(Job(), versions: true);
        Assert.False(r.DestinationVerified);
        Assert.Equal(1, r.ArchivedCount);
        Assert.Equal("put there by hand", File.ReadAllText(Path.Combine(Dst, Versions.FolderName, "2026-02-01_220000", "a", "y.txt")));
        Assert.Equal("from the source", File.ReadAllText(Path.Combine(Dst, "a", "y.txt")));
    }

    [Fact]
    public async Task Source_and_destination_totals()
    {
        var text = new string('a', 10_000);
        Write(Src, "a/x.txt", text);
        Write(Src, "a/b/y.txt", text);
        Write(Src, "z.bin", "12345");
        Write(Dst, "kept/old.txt", "123");

        var first = await Run(Job(compress: true));
        Assert.True(first.DestinationVerified);
        Assert.Equal(new TreeTotal(3, 20_005, 20_005), first.SourceTotal);
        Assert.Equal(3, first.DestinationTotal!.Files);
        Assert.Equal(20_005, first.DestinationTotal.Bytes);
        Assert.True(first.DestinationTotal.Stored < 1_000);
        Assert.Equal(new TreeTotal(1, 3, 3), first.DestinationOther);
        Assert.Equal(0, first.MissingFiles);

        // Trusting the index: the destination's side comes from it, with what this run wrote.
        Write(Src, "c.bin", "1234567");
        var again = await Run(Job(compress: true));
        Assert.False(again.DestinationVerified);
        Assert.Equal(new TreeTotal(4, 20_012, 20_012), again.SourceTotal);
        Assert.Equal(4, again.DestinationTotal!.Files);
        Assert.Equal(20_012, again.DestinationTotal.Bytes);
        Assert.Equal(new TreeTotal(1, 3, 3), again.DestinationOther);
        Assert.Equal(0, again.MissingFiles);

        var check = await Run(Job(compress: true), now: DateTime.UtcNow.AddDays(8));
        Assert.True(check.DestinationVerified);
        Assert.Equal(4, check.DestinationTotal!.Files);
        Assert.Equal(20_012, check.DestinationTotal.Bytes);
        Assert.True(check.DestinationTotal.Stored > first.DestinationTotal.Stored);
    }

    /// <summary>The destination, with the free space it reports and a write error after some files.</summary>
    private sealed class FullTarget(string root, long? free, int failCode, int writesBeforeFull = 0) : ITargetStore
    {
        private readonly LocalTarget _inner = new(root);
        private static int _writes;

        public static void Reset() => _writes = 0;

        public Stream Create(string relative) =>
            Interlocked.Increment(ref _writes) > writesBeforeFull ? throw new IOException("full", unchecked((int)0x80070000) | failCode) : _inner.Create(relative);

        public long? FreeSpace() => free;
        public string Display(string relative) => _inner.Display(relative);
        public bool Exists() => _inner.Exists();
        public IReadOnlyList<SyncEntry> List(string relative) => _inner.List(relative);
        public Stream OpenRead(string relative) => _inner.OpenRead(relative);
        public void CreateDirectory(string relative) => _inner.CreateDirectory(relative);
        public bool FileExists(string relative) => _inner.FileExists(relative);
        public void Replace(string from, string to) => _inner.Replace(from, to);
        public void SetModified(string relative, DateTime utc) => _inner.SetModified(relative, utc);
        public void Move(string relative, string newRelative) => _inner.Move(relative, newRelative);
        public void Delete(string relative, bool isDirectory) => _inner.Delete(relative, isDirectory);
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public async Task A_full_destination_stops_the_run_without_retries()
    {
        Tree(20, 10);
        FullTarget.Reset();
        var log = new List<string>();
        var r = await Run(Job(), retries: 5, log: log, target: () => new FullTarget(Dst, null, 112, writesBeforeFull: 5));
        Assert.True(r.DestinationFull);
        Assert.Null(r.DestinationFree);
        // Copies still under way when another thread finds the destination full stop with the run.
        Assert.InRange(r.FilesCopied, 1, 5);
        Assert.InRange(r.FilesFailed, 1, 3); // one per copy thread at most
        Assert.DoesNotContain(log, l => l.StartsWith("Retry"));
        Assert.Contains(log, l => l.StartsWith("Destination full"));
    }

    [Fact]
    public async Task A_nas_answering_1450_with_no_room_left_is_full()
    {
        Tree(5, 4);
        FullTarget.Reset();
        var r = await Run(Job(), retries: 5, target: () => new FullTarget(Dst, 1_000, 1450));
        Assert.True(r.DestinationFull);
        Assert.Equal(1_000, r.DestinationFree);

        // With room left the same error is retried, and the run goes on to the other files.
        FullTarget.Reset();
        var log = new List<string>();
        var again = await Run(Job(), retries: 1, log: log, target: () => new FullTarget(Dst, 10L << 30, 1450), now: DateTime.UtcNow.AddDays(8));
        Assert.False(again.DestinationFull);
        Assert.Equal(20, again.FilesFailed);
        Assert.Contains(log, l => l.StartsWith("Retry"));
    }

    [Fact]
    public async Task Less_space_than_left_to_copy_is_told()
    {
        Tree(3, 3);
        FullTarget.Reset();
        var r = await Run(Job(), extrasFirst: true, target: () => new FullTarget(Dst, 2, 112, writesBeforeFull: int.MaxValue));
        Assert.False(r.DestinationFull);
        Assert.Equal(9, r.FilesCopied);
        Assert.Equal(new SpaceShortfall(r.BytesCopied, 2), r.SpaceShort);
    }

    [Fact]
    public async Task A_name_taken_in_the_versions_gets_a_number()
    {
        // A NAS can hold "Word" and "word" side by side; over Windows the second one finds the first in the versions.
        Write(Src, "a/x.txt", "x");
        await Run(Job(CopyMode.Mirror), versions: true);
        Write(Dst, "a/old/f.txt", "folder");
        Write(Dst, "a/y.txt", "file");
        var stamp = Path.Combine(Dst, Versions.FolderName, "2026-02-01_220000", "a");
        Write(stamp, "old/first.txt", "already there");
        Write(stamp, "y.txt", "already there");

        var r = await Run(Job(CopyMode.Mirror), versions: true, now: DateTime.UtcNow.AddDays(8)); // the full check finds them
        Assert.Empty(r.Errors);
        Assert.Equal(2, r.ArchivedCount);
        Assert.Equal("folder", File.ReadAllText(Path.Combine(stamp, "old (2)", "f.txt")));
        Assert.Equal("file", File.ReadAllText(Path.Combine(stamp, "y (2).txt")));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(stamp, "y.txt")));
        Assert.False(Directory.Exists(Path.Combine(Dst, "a", "old")));
    }

    [Fact]
    public async Task Extras_first_deletes_before_copying()
    {
        Tree(10, 2);
        Write(Dst, "old/big.bin", "old");
        var r = await Run(Job(CopyMode.Mirror), extrasFirst: true);
        Assert.Equal(20, r.FilesCopied);
        Assert.Equal(1, r.DeletedCount);
        Assert.False(Directory.Exists(Path.Combine(Dst, "old")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Many_extras_are_removed_on_several_threads(bool extrasFirst)
    {
        Write(Src, "keep.txt", "k");
        for (var i = 0; i < 40; i++) Write(Dst, $"old/f{i}.txt", "x");
        for (var i = 0; i < 10; i++) Write(Dst, $"gone{i}/a/b.txt", "x");
        var progress = new SyncWalkProgress();
        var log = new List<string>();
        var r = await Run(Job(CopyMode.Mirror), extrasFirst, log: log, progress: progress);

        Assert.Equal(["keep.txt"], Directory.EnumerateFileSystemEntries(Dst).Select(Path.GetFileName));
        Assert.Equal(11, r.DeletedCount); // the folder old and the ten gone folders
        Assert.Equal(50, r.FilesExtra);
        Assert.Equal(11, log.Count(l => l.EndsWith("\tdeleted")));
        Assert.Equal(11, progress.Extras);
        Assert.Equal(11, progress.ExtrasDone);
        Assert.Equal(50, progress.ExtraFilesDeleted);
        Assert.True(progress is { ExtrasRemoved: true, RemovingExtras: false });
        Assert.Empty(r.Errors);
    }

    [Fact]
    public async Task A_mirror_leaves_the_folders_a_NAS_makes()
    {
        Write(Src, "docs/a.txt", "a");
        Write(Dst, "docs/@eaDir/a.txt@SynoEAStream", "x");
        Write(Dst, "#recycle/old.txt", "x");

        var r = await Run(Job(CopyMode.Mirror));

        Assert.True(File.Exists(Path.Combine(Dst, "docs", "@eaDir", "a.txt@SynoEAStream")));
        Assert.True(File.Exists(Path.Combine(Dst, "#recycle", "old.txt")));
        Assert.Equal(0, r.DeletedCount);
        Assert.Equal(1, r.FilesCopied);
    }

    [Fact]
    public async Task A_deep_extra_folder_is_deleted_whole_with_its_size()
    {
        Write(Src, "keep.txt", "k");
        for (var a = 0; a < 6; a++)
            for (var b = 0; b < 5; b++)
                for (var f = 0; f < 3; f++)
                    Write(Dst, $"old/a{a}/b{b}/c/f{f}.txt", "12345");
        File.SetAttributes(Path.Combine(Dst, "old", "a0", "b0", "c", "f0.txt"), FileAttributes.ReadOnly);
        var log = new List<string>();
        var progress = new SyncWalkProgress();

        var r = await Run(Job(CopyMode.Mirror), log: log, progress: progress);

        Assert.Empty(r.Errors);
        Assert.False(Directory.Exists(Path.Combine(Dst, "old")));
        Assert.Equal(90, r.FilesExtra);
        Assert.Equal(1, r.DeletedCount);
        Assert.Equal(90, progress.ExtraFilesDeleted);
        Assert.Contains(log, l => l.StartsWith("*EXTRA Dir\t450\t") && l.EndsWith("\tdeleted"));
    }

    [Fact]
    public async Task Extras_moved_by_several_threads_into_one_versions_folder()
    {
        Write(Src, "deep/er/keep.txt", "k");
        for (var i = 0; i < 60; i++) Write(Dst, $"deep/er/f{i}.txt", "x");

        var r = await Run(Job(CopyMode.Mirror), versions: true);

        Assert.Empty(r.Errors);
        Assert.Equal(60, r.ArchivedCount);
        Assert.Equal(60, Directory.EnumerateFiles(Path.Combine(Dst, r.VersionsFolder!.Replace('/', Path.DirectorySeparatorChar), "deep", "er")).Count());
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_is_reported_and_the_rest_copied()
    {
        Write(Src, "ok/a.txt", "a");
        Write(Src, "broken/b.txt", "b");
        Write(Dst, "broken/keep.txt", "keep");
        var r = await Run(Job(CopyMode.Mirror), source: () => new FailingSource(Src, "broken"));
        Assert.Equal(1, r.FilesCopied);
        Assert.Contains(r.Errors, e => e.Action == "Listing Directory");
        // Never taken for an extra: what the source could not show stays.
        Assert.True(File.Exists(Path.Combine(Dst, "broken", "keep.txt")));
        Assert.Equal(0, r.DeletedCount);
    }

    private sealed class FailingSource(string root, string broken) : LocalSource(root), ISourceStore
    {
        public new IReadOnlyList<SyncEntry> List(string relative) => relative == broken ? throw new IOException("Access denied") : base.List(relative);
    }

    /// <summary>Lists <c>flaky</c> with an error the first <c>failures</c> times (counted across connections).</summary>
    private sealed class FlakySource(string root, string flaky, int[] failures, Exception error) : LocalSource(root), ISourceStore
    {
        public new IReadOnlyList<SyncEntry> List(string relative)
        {
            if (relative == flaky && Interlocked.Decrement(ref failures[0]) >= 0) throw error;
            return base.List(relative);
        }
    }

    /// <summary>A file deleted from the source between the listing and the copy.</summary>
    private sealed class VanishingSource(string root, string gone, int[] reads) : LocalSource(root), ISourceStore
    {
        public new Stream OpenRead(string relative)
        {
            if (relative != gone) return base.OpenRead(relative);
            Interlocked.Increment(ref reads[0]);
            throw new FileNotFoundException("Could not find file", relative);
        }
    }

    [Fact]
    public async Task A_file_gone_from_the_source_is_not_tried_again()
    {
        Write(Src, "a/gone.txt", "g");
        Write(Src, "a/ok.txt", "o");
        var reads = new[] { 0 };
        var log = new List<string>();
        var r = await Run(Job(), source: () => new VanishingSource(Src, "a/gone.txt", reads), retries: 5, log: log);
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal(1, r.FilesFailed);
        Assert.Equal(1, r.ErrorCount);
        Assert.True(reads[0] <= 2, $"read {reads[0]} times"); // at most once more, after making its folder again
        Assert.DoesNotContain(log, l => l.StartsWith("Retry", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("ERROR 2 (Copying File)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Folders_gone_from_the_destination_behind_the_index_are_no_errors()
    {
        // A run stopped before it saved its index, or folders deleted by hand: the index still has them.
        Write(Src, "a/old/x.txt", "x");
        Write(Src, "a/keep/y.txt", "y");
        await Run(Job(CopyMode.Mirror));
        Directory.Delete(Path.Combine(Dst, "a", "old"), true);
        Directory.Delete(Path.Combine(Dst, "a", "keep"), true);
        Directory.Delete(Path.Combine(Src, "a", "old"), true);
        Write(Src, "a/keep/new.txt", "n");

        // The mirror would delete a/old, already gone; a/keep/new.txt goes into a folder that is not there.
        var r = await Run(Job(CopyMode.Mirror));
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.ErrorCount);
        Assert.Equal(1, r.FilesCopied);
        Assert.True(File.Exists(Path.Combine(Dst, "a", "keep", "new.txt")));
        Assert.True(DestinationIndex.Load(IndexFile)!.NeedsVerify(DateTime.UtcNow));

        // The next run reads the whole destination and brings back what the index wrongly had.
        var next = await Run(Job(CopyMode.Mirror));
        Assert.True(next.DestinationVerified);
        Assert.Equal(1, next.FilesCopied);
        Assert.True(File.Exists(Path.Combine(Dst, "a", "keep", "y.txt")));
        Assert.False(DestinationIndex.Load(IndexFile)!.NeedsVerify(DateTime.UtcNow));
    }

    [Fact]
    public async Task An_extra_gone_already_is_no_error_when_versions_are_kept()
    {
        Write(Src, "a/x.txt", "x");
        Write(Src, "a/y.txt", "y");
        await Run(Job(CopyMode.Mirror), versions: true);
        File.Delete(Path.Combine(Src, "a", "y.txt"));
        File.Delete(Path.Combine(Dst, "a", "y.txt"));

        var r = await Run(Job(CopyMode.Mirror), versions: true);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.ArchivedCount);
    }

    [Fact]
    public async Task A_dropped_connection_is_retried_at_once()
    {
        Write(Src, "Verona/a.txt", "a");
        Write(Src, "Rivoli/b.txt", "b");
        var failures = new[] { 1 };
        var log = new List<string>();
        var r = await Run(Job(CopyMode.Mirror), source: () => new FlakySource(Src, "Verona", failures, new IOException("The specified network name is no longer available.")), retries: 1, log: log);
        Assert.Empty(r.Errors);
        Assert.Equal(2, r.FilesCopied);
        Assert.Contains(log, l => l.StartsWith("Retry 1 after 0s: listing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_still_unreadable_gets_a_second_go_at_the_end()
    {
        Write(Src, "Verona/a.txt", "a");
        Write(Src, "Verona/deep/c.txt", "c");
        Write(Src, "Rivoli/b.txt", "b");
        Write(Dst, "Verona/old.txt", "old");
        // Fails the first pass and its retry; read fine at the end of the walk.
        var failures = new[] { 2 };
        var log = new List<string>();
        var r = await Run(Job(CopyMode.Mirror), source: () => new FlakySource(Src, "Verona", failures, new IOException("The specified network name is no longer available.")), retries: 1, log: log);
        Assert.Empty(r.Errors);
        Assert.Equal(3, r.FilesCopied);
        Assert.Contains(log, l => l.StartsWith("Reading again 1 folders", StringComparison.Ordinal));
        // Read in full at last, the folder's extras go as in any mirror.
        Assert.False(File.Exists(Path.Combine(Dst, "Verona", "old.txt")));
        Assert.True(File.Exists(Path.Combine(Dst, "Verona", "deep", "c.txt")));
    }

    [Fact]
    public async Task Access_denied_is_not_retried()
    {
        Write(Src, "Secret/a.txt", "a");
        Write(Src, "Open/b.txt", "b");
        var failures = new[] { 100 };
        var r = await Run(Job(), source: () => new FlakySource(Src, "Secret", failures, new UnauthorizedAccessException("Access denied")), retries: 3);
        Assert.Equal(99, failures[0]); // listed once
        Assert.Single(r.Errors, e => e.Action == "Listing Directory");
        Assert.Equal(1, r.FilesCopied);
    }

    [Fact]
    public async Task A_DFS_link_that_does_not_answer_keeps_its_copy()
    {
        Write(Src, "readme.txt", "root");
        Write(Dst, "Milano/old.pdf", "backup of Milano");
        Write(Dst, "Milano/sub/deep.pdf", "deep");
        // The link's target is gone (server offline, access denied): reading it fails, nothing is deleted.
        ISourceStore Open() => new MountedSource(new LocalSource(Src, false, true),
            new Dictionary<string, ISourceStore> { ["Milano"] = new LocalSource(Path.Combine(_root, "offline"), false, true) });

        var r = await Run(Job(CopyMode.Mirror), source: Open);
        Assert.Contains(r.Errors, e => e.Action == "Listing Directory");
        Assert.Equal(0, r.DeletedCount);
        Assert.True(File.Exists(Path.Combine(Dst, "Milano", "old.pdf")));
        Assert.True(File.Exists(Path.Combine(Dst, "Milano", "sub", "deep.pdf")));
    }

    [Fact]
    public async Task A_link_the_source_does_not_follow_keeps_its_copy()
    {
        Write(Src, "readme.txt", "root");
        Write(_root, "elsewhere/x.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(Src, "Verona"), Path.Combine(_root, "elsewhere"));
        Write(Dst, "Verona/old.pdf", "backup of Verona");

        var r = await Run(Job(CopyMode.Mirror), source: () => new LocalSource(Src, false, true));
        Assert.Equal(0, r.DeletedCount);
        Assert.Equal(1, r.FilesCopied);
        Assert.True(File.Exists(Path.Combine(Dst, "Verona", "old.pdf")));
        Assert.False(File.Exists(Path.Combine(Dst, "Verona", "x.txt")));
    }

    [Fact]
    public void A_planned_mirror_leaves_what_is_under_an_unfollowed_link()
    {
        var source = new List<SyncEntry> { new("a.txt", false, 1, T0), new("Verona", true, 0, default, Link: true) };
        var destination = new List<SyncEntry>
        {
            new("a.txt", false, 1, T0), new("Verona", true, 0, default), new("Verona/old.pdf", false, 5, T0), new("gone.txt", false, 1, T0),
        };
        var plan = SyncPlan.Build(source, destination, false);
        Assert.Equal(["gone.txt"], plan.Extras.Select(e => e.Entry.Relative));
        Assert.Empty(plan.Copies);
        Assert.Empty(plan.Directories);
    }

    [Fact]
    public void Index_survives_a_round_trip_and_rejects_garbage()
    {
        var index = new DestinationIndex { VerifiedUtc = T0 };
        index.SetFolder("", [new SyncEntry("a", true, 0, default), new SyncEntry("b.txt", false, 12, T0)]);
        index.SetFolder("a", [new SyncEntry("a/c.txt", false, 3, T0.AddSeconds(1))]);
        index.SetFolder("bad", [new SyncEntry("bad/x\ny", false, 1, T0)]);
        index.Put(new SyncEntry("a/d.txt", false, 4, T0));
        index.Save(IndexFile);

        var loaded = DestinationIndex.Load(IndexFile)!;
        Assert.Equal(T0, loaded.VerifiedUtc);
        Assert.Equal(2, loaded.FolderCount);
        Assert.Null(loaded.Folder("bad"));
        Assert.Equal(["a/c.txt", "a/d.txt"], loaded.Folder("a")!.Select(e => e.Relative).Order());
        Assert.Equal(12, loaded.Folder("")!.Single(e => e.Name == "b.txt").Size);

        loaded.Remove("a", true);
        Assert.Null(loaded.Folder("a"));
        Assert.Equal(["b.txt"], loaded.Folder("")!.Select(e => e.Relative));

        File.WriteAllText(IndexFile, "not an index");
        Assert.Null(DestinationIndex.Load(IndexFile));
    }

    [Fact]
    public void Parallel_walk_visits_every_folder_and_tells_the_first_error()
    {
        Tree(40, 1);
        var all = SyncEngine.Scan(() => new LocalSource(Src), 8, new Exclusions(Job()), false, default);
        using (var s = new LocalSource(Src))
            Assert.Equal(SyncEngine.Scan(s, new Exclusions(Job()), false, default).Select(e => e.Relative).Order(), all.Select(e => e.Relative).Order());

        var e = Assert.Throws<IOException>(() => ParallelWalk.Run(0, 4, () => new Nothing(), (_, n, add) =>
        {
            if (n == 50) throw new IOException("boom");
            if (n < 100) add(n + 1);
        }, default));
        Assert.Equal("boom", e.Message);
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
