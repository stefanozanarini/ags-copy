using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AgsCopy.Core.Robocopy;
using AgsCopy.Core.Sync;
using Xunit;

namespace AgsCopy.Core.Tests;

public sealed class LineTests
{
    private readonly List<TimeSpan> _waits = [];

    private LinePolicy Line(int minutes, CancellationToken ct = default) =>
        new() { Outage = TimeSpan.FromMinutes(minutes), Cancel = ct, Sleep = (d, _) => _waits.Add(d) };

    [Fact]
    public void A_dropped_line_is_waited_for_until_it_comes_back()
    {
        var calls = 0;
        var reconnects = 0;
        var result = Line(60).Run(() => ++calls < 6 ? throw new SocketException((int)SocketError.NetworkUnreachable) : "ok", "test", () => reconnects++);
        Assert.Equal("ok", result);
        Assert.Equal(5, reconnects);
        Assert.Equal([5, 10, 20, 40, 80], _waits.Select(w => (int)w.TotalSeconds));
    }

    [Fact]
    public void The_wait_stops_at_the_jobs_outage_and_the_error_goes_on()
    {
        var calls = 0;
        Assert.Throws<SocketException>(() => Line(60).Run<int>(() => { calls++; throw new SocketException((int)SocketError.TimedOut); }, "test"));
        Assert.Equal(TimeSpan.FromMinutes(60), _waits.Aggregate(TimeSpan.Zero, (a, b) => a + b));
        Assert.All(_waits, w => Assert.True(w <= LinePolicy.MaxWait));
        Assert.Equal(_waits.Count + 1, calls);
    }

    [Fact]
    public void What_is_not_the_line_is_not_waited_for()
    {
        Assert.Throws<UnauthorizedAccessException>(() => Line(60).Run<int>(() => throw new UnauthorizedAccessException(), "test"));
        Assert.Throws<FileNotFoundException>(() => Line(60).Run<int>(() => throw new FileNotFoundException(), "test"));
        Assert.Empty(_waits);
        Assert.False(LinePolicy.IsLineDown(new HttpRequestException("refused", null, HttpStatusCode.Forbidden)));
        Assert.True(LinePolicy.IsLineDown(new HttpRequestException("no route", new SocketException())));
        Assert.True(LinePolicy.IsLineDown(new IOException("read failed", new StalledException("silent"))));
    }

    [Fact]
    public void A_run_stopped_ends_the_wait_at_once()
    {
        using var cts = new CancellationTokenSource();
        var line = new LinePolicy { Outage = TimeSpan.FromMinutes(60), Cancel = cts.Token };
        var watch = Stopwatch.StartNew();
        var task = Task.Run(() => line.Run<int>(() => throw new SocketException(), "test"));
        Thread.Sleep(200);
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void A_silent_connection_is_given_up()
    {
        using var stream = new StallGuardStream(new SilentStream(), TimeSpan.FromMilliseconds(200));
        Assert.Throws<StalledException>(() => stream.ReadExactly(new byte[10]));
    }

    [Fact]
    public void The_bandwidth_cap_holds_the_rate()
    {
        Assert.False(Throttle.Off.Enabled);
        var throttle = new Throttle(1); // 125,000 bytes/s, a second's worth ready
        var watch = Stopwatch.StartNew();
        throttle.Take(125_000);
        throttle.Take(62_500);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(400), watch.Elapsed.ToString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());

        using var output = new MemoryStream();
        var capped = new Throttle(100).Wrap(output);
        capped.Write(new byte[300_000]);
        Assert.Equal(300_000, output.Length);
    }

    [Fact]
    public void Robocopy_gets_the_cap_as_a_gap_between_packets_and_restartable_copies()
    {
        var job = new Models.CopyJob { Source = new() { Path = @"C:\Data" }, Destination = new() { Path = @"\\nas\backup" } };
        job.Options.AutoTune = false;
        job.Options.Threads = 8;
        var plain = RobocopyArgs.Build(job, @"C:\Data", @"\\nas\backup", RobocopyPass.Full, false, null, false);
        Assert.DoesNotContain(plain, a => a.StartsWith("/IPG") || a == "/Z");

        job.Options.BandwidthMbps = 10;
        job.Options.RestartableCopies = true;
        var capped = RobocopyArgs.Build(job, @"C:\Data", @"\\nas\backup", RobocopyPass.Full, false, null, false);
        // 8 threads, one 64 KB packet each per gap: 8 × 524,288 bits / 10 Mbit/s = 420 ms.
        Assert.Contains("/IPG:420", capped);
        Assert.Contains("/Z", capped);
        job.Options.BackupMode = true;
        Assert.DoesNotContain("/Z", RobocopyArgs.Build(job, @"C:\Data", @"\\nas\backup", RobocopyPass.Full, false, null, false));
    }

    private sealed class SilentStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}

public sealed class LineEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-line-" + Guid.NewGuid().ToString("N"));
    private string Src => Path.Combine(_root, "src");
    private string Dst => Path.Combine(_root, "dst");

    public LineEngineTests() => Directory.CreateDirectory(Src);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>A destination whose first file written drops after so many bytes, as a line going down would.</summary>
    private sealed class DroppingTarget(string root, long dropAfter, int[] creates) : ITargetStore
    {
        private readonly LocalTarget _inner = new(root);

        public string Display(string relative) => _inner.Display(relative);
        public bool Exists() => _inner.Exists();
        public IReadOnlyList<SyncEntry> List(string relative) => _inner.List(relative);
        public Stream OpenRead(string relative) => _inner.OpenRead(relative);
        public void CreateDirectory(string relative) => _inner.CreateDirectory(relative);
        public bool FileExists(string relative) => _inner.FileExists(relative);
        public Stream Create(string relative) => Interlocked.Increment(ref creates[0]) == 1 ? new Dropping(_inner.Create(relative), dropAfter) : _inner.Create(relative);
        public Stream? OpenAppend(string relative, out long length) => _inner.OpenAppend(relative, out length);
        public void Replace(string from, string to) => _inner.Replace(from, to);
        public void SetModified(string relative, DateTime utc) => _inner.SetModified(relative, utc);
        public void Move(string relative, string newRelative) => _inner.Move(relative, newRelative);
        public void Delete(string relative, bool isDirectory) => _inner.Delete(relative, isDirectory);
        public void Dispose() => _inner.Dispose();

        private sealed class Dropping(Stream inner, long left) : Stream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                var n = (int)Math.Min(count, left);
                inner.Write(buffer, offset, n);
                left -= n;
                if (n < count) throw new SocketException((int)SocketError.ConnectionReset);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    [Fact]
    public async Task A_dropped_line_opens_the_connection_again_and_the_file_goes_on()
    {
        var data = RandomNumberGenerator.GetBytes(3 << 20);
        File.WriteAllBytes(Path.Combine(Src, "big.bin"), data);
        var job = new Models.CopyJob { Source = new() { Path = Src }, Destination = new() { Path = Dst }, Options = new() { Retries = 0 } };
        var ex = new Exclusions(job);
        using var src = new LocalSource(Src);
        var plan = SyncPlan.Build(SyncEngine.Scan(src, ex, false, default), null, false);
        Directory.CreateDirectory(Dst);
        var opened = 0;
        var creates = new int[1];
        var waits = new List<TimeSpan>();
        var log = new List<string>();
        var settings = new SyncSettings
        {
            Threads = 1,
            Retries = 0,
            Line = new LinePolicy { Outage = TimeSpan.FromMinutes(60), Sleep = (d, _) => waits.Add(d) },
        };
        var result = await SyncEngine.RunAsync(plan, () => new LocalSource(Src), () => { opened++; return new DroppingTarget(Dst, 1 << 20, creates); },
            settings, new ProgressCounter("x"), l => { lock (log) log.Add(l); }, default);

        Assert.Equal(1, result.FilesCopied);
        Assert.Empty(result.Errors);
        Assert.True(opened >= 2);
        Assert.Equal(1, creates[0]); // the second connection added to the temporary file
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Dst, "big.bin")));
        Assert.True(log.Any(l => l.StartsWith("Going on from 1048576 bytes")), string.Join("\n", log));
        Assert.False(File.Exists(Path.Combine(Dst, "big.bin" + SyncEngine.TempSuffix)));
    }
}
