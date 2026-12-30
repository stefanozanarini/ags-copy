using System.Text;
using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;
using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

/// <summary>
/// Names and links from places the service does not control (an SFTP server, a user who may write in the
/// destination) never make it write, move or delete outside the folders of the job.
/// </summary>
public sealed class PathSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-paths-" + Guid.NewGuid().ToString("N"));
    private string Src => Path.Combine(_root, "src");
    private string Dst => Path.Combine(_root, "dst");
    private string Outside => Path.Combine(_root, "outside");

    public PathSafetyTests()
    {
        Directory.CreateDirectory(Src);
        Directory.CreateDirectory(Dst);
        Directory.CreateDirectory(Outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static void Write(string root, string rel, string text)
    {
        var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static Task<SyncResult> Run(Func<ISourceStore> source, Func<ITargetStore> target, CopyMode mode = CopyMode.Copy, bool versions = false)
    {
        var job = new CopyJob { Source = new JobEndpoint { Path = "/src" }, Destination = new JobEndpoint { Path = "/dst" }, Mode = mode };
        var walk = new SyncWalk { Exclusions = new Exclusions(job), Threads = 2, Index = null, Verify = true, Progress = new() };
        return SyncEngine.RunAsync(walk, source, target, new SyncSettings
        {
            Mode = mode, Threads = 2, Retries = 0, RetryWaitSeconds = 0, KeepVersions = versions, StartLocal = new DateTime(2026, 2, 1, 22, 0, 0),
        }, new ProgressCounter("x"), _ => { }, default);
    }

    /// <summary>A source that lists whatever names it is given, as an SFTP server on Linux may.</summary>
    private sealed class NamedSource(params string[] names) : ISourceStore
    {
        public string Display(string relative) => "sftp://server/" + relative;
        public bool Exists() => true;
        public IReadOnlyList<SyncEntry> List(string relative) =>
            relative.Length == 0 ? names.Select(n => new SyncEntry(n, false, 4, new DateTime(2026, 1, 1))).ToList() : [];
        public Stream OpenRead(string relative) => new MemoryStream(Encoding.ASCII.GetBytes("evil"));
        public void Dispose() { }
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(@"..\..\Windows\System32\evil.dll")]
    [InlineData(@"C:\Windows\evil.dll")]
    [InlineData("report.docx:hidden")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1.log")]
    [InlineData("a\u0001b")]
    [InlineData("a*b")]
    public void Names_windows_would_read_otherwise_are_unsafe(string name) => Assert.NotNull(SyncPath.Unsafe(name));

    [Theory]
    [InlineData("report.docx")]
    [InlineData(".gitignore")]
    [InlineData("..hidden")]
    [InlineData("Console.txt")]
    [InlineData("COM10")]
    [InlineData("conto corrente")]
    public void Plain_names_are_fine(string name) => Assert.Null(SyncPath.Unsafe(name));

    [Fact]
    public void A_local_path_never_leaves_its_folder()
    {
        Assert.Throws<UnsafeNameException>(() => SyncPath.Local(Dst, "a/../../x"));
        Assert.Throws<UnsafeNameException>(() => SyncPath.Local(Dst, @"..\x"));
        Assert.Equal(Path.Combine(Dst, "a", "b.txt"), SyncPath.Local(Dst, "a/b.txt"));
    }

    [Fact]
    public void Device_names_count_on_local_disks_not_on_shares()
    {
        Assert.Throws<UnsafeNameException>(() => SyncPath.Local(Dst, "aux.c"));
        Assert.EndsWith("aux.c", SyncPath.Local(@"\\nas\share", "src/aux.c"));
    }

    [Fact]
    public void Paths_below_a_folder_or_a_volume_root_pass_the_check()
    {
        Write(Dst, "a/b.txt", "x");
        LinkGuard.CheckBelow(Dst, Dst); // the folder itself: nothing between
        LinkGuard.CheckBelow(Dst, Path.Combine(Dst, "a", "b.txt"));
        var top = Path.GetPathRoot(Dst)!;
        LinkGuard.CheckBelow(top, Path.Combine(Dst, "a"));
        Assert.Throws<IOException>(() => LinkGuard.CheckBelow(Dst, Outside));
        new LinkGuard.Below(top).Check(Path.Combine(Dst, "a", "b.txt"), self: true);
    }

    [Fact]
    public void A_refused_name_is_reported_at_once_not_retried() =>
        Assert.False(SyncEngine.IsTransient(new UnsafeNameException("a:b", "x")));

    [Fact]
    public void A_remote_path_never_climbs_out_of_its_folder()
    {
        var sftp = SftpLocation.TryParse("sftp://nas/backup")!;
        Assert.Throws<UnsafeNameException>(() => sftp.Resolve(@"..\..\etc\passwd"));
        Assert.Throws<UnsafeNameException>(() => sftp.Resolve("a/../../x"));
        Assert.Equal("/backup/a/b", sftp.Resolve(@"a\b"));
        var m365 = M365Location.TryParse("m365://drive/Backup")!;
        Assert.Throws<UnsafeNameException>(() => m365.Resolve("../Other/x"));
    }

    [Fact]
    public async Task Names_from_the_source_that_climb_out_are_skipped_and_reported()
    {
        var r = await Run(() => new NamedSource(@"..\outside\evil.txt", "../outside/evil2.txt", "ok.txt", "doc.txt:stream"), () => new LocalTarget(Dst));

        Assert.Equal(1, r.FilesCopied);
        Assert.Equal(["ok.txt"], Directory.GetFiles(Dst).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFileSystemEntries(Outside));
        Assert.Equal(3, r.ErrorCount);
        Assert.All(r.Errors, e => Assert.Contains("Unsafe name", e.Message));
    }

    [Fact]
    public async Task A_link_in_the_destination_is_not_written_through()
    {
        Write(Src, "pwn/version.dll", "evil");
        Write(Src, "fine/a.txt", "a");
        // On Windows mklink /J needs no privilege; a link on Linux has no owner the guard trusts.
        Directory.CreateSymbolicLink(Path.Combine(Dst, "pwn"), Outside);

        var r = await Run(() => new LocalSource(Src), () => new LocalTarget(Dst));

        Assert.Empty(Directory.GetFileSystemEntries(Outside));
        Assert.True(File.Exists(Path.Combine(Dst, "fine", "a.txt")));
        Assert.Contains(r.Errors, e => e.Message.Contains("not followed"));
    }

    [Fact]
    public async Task A_link_in_place_of_the_versions_folder_takes_nothing()
    {
        Write(Src, "a.txt", "new");
        Write(Dst, "a.txt", "old");
        File.SetLastWriteTimeUtc(Path.Combine(Dst, "a.txt"), new DateTime(2020, 1, 1));
        Directory.CreateSymbolicLink(Path.Combine(Dst, Versions.FolderName), Outside);

        var r = await Run(() => new LocalSource(Src), () => new LocalTarget(Dst), CopyMode.Copy, versions: true);

        Assert.Empty(Directory.GetFileSystemEntries(Outside));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Dst, "a.txt"))); // not overwritten: it could not be kept
        Assert.True(r.ErrorCount > 0);
    }

    [Fact]
    public void A_folder_swapped_for_a_link_is_neither_listed_nor_emptied()
    {
        Write(Outside, "precious.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(Dst, "junk"), Outside);
        using var target = new LocalTarget(Dst);

        Assert.Throws<UntrustedLinkException>(() => target.List("junk"));
        target.Delete("junk", true);

        Assert.True(File.Exists(Path.Combine(Outside, "precious.txt")));
        Assert.False(Directory.Exists(Path.Combine(Dst, "junk")));
    }

    [Fact]
    public void A_restore_does_not_write_through_a_link_in_the_target()
    {
        Write(Dst, "docs/a.txt", "backup");
        var target = Path.Combine(_root, "restore");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(Path.Combine(target, "docs"), Outside);
        using var backup = new LocalSource(Dst);
        var restore = new RestoreBrowser(backup);

        var r = restore.Restore(RestorePoint.Current, ["docs"], target, overwrite: true, new ProgressCounter("x"), _ => { }, default);

        Assert.Empty(Directory.GetFileSystemEntries(Outside));
        Assert.NotEmpty(r.Errors);
    }
}
