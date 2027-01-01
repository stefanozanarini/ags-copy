using System.Diagnostics;
using System.Net.Sockets;

namespace AgsCopy.Core.Sync;

/// <summary>
/// How a run rides out a line that drops: a request that fails because the connection went (no answer, reset,
/// timed out, a gateway that gives up) is tried again, waiting longer each time up to 5 minutes, until the line
/// has been down for <see cref="Outage"/> (the job's setting, 60 minutes by default). Only then does the failure
/// reach the run, which stops; the next run takes up from where it stopped. Waits end at once when the run is stopped.
/// </summary>
public sealed class LinePolicy
{
    public static readonly TimeSpan DefaultOutage = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    /// <summary>No waiting for the line: what a connection did before this setting (a few quick attempts only).</summary>
    public static readonly LinePolicy None = new() { Outage = TimeSpan.Zero };

    public TimeSpan Outage { get; init; } = DefaultOutage;
    public CancellationToken Cancel { get; init; }
    public Action<string>? Log { get; init; }

    /// <summary>Tests pass one that records the waits and moves a clock of their own instead.</summary>
    public Action<TimeSpan, CancellationToken> Sleep { get; init; } = (d, ct) =>
    {
        if (ct.WaitHandle.WaitOne(d)) ct.ThrowIfCancellationRequested();
    };

    public static LinePolicy ForJob(int outageMinutes, CancellationToken ct, Action<string>? log) =>
        new() { Outage = TimeSpan.FromMinutes(Math.Clamp(outageMinutes, 0, 24 * 60)), Cancel = ct, Log = log };

    /// <summary>The wait before attempt <paramref name="attempt"/> + 1: 5 s, 10 s, 20 s… up to 5 minutes.</summary>
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(MaxWait.TotalSeconds, 5 * Math.Pow(2, Math.Min(attempt - 1, 10))));

    /// <summary>
    /// Whether the failure is the line's (the connection dropped, stalled, or could not be made), not the server's
    /// answer to the request: only those are worth waiting for.
    /// </summary>
    public static bool IsLineDown(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
        {
            switch (x)
            {
                case SocketException:
                case TimeoutException:
                case StalledException:
                case HttpRequestException { StatusCode: null }:
                case TaskCanceledException:
                    return true;
            }
            var ns = x.GetType().FullName ?? "";
            // SSH.NET: the connection went, or an operation got no answer.
            if (ns is "Renci.SshNet.Common.SshConnectionException" or "Renci.SshNet.Common.SshOperationTimeoutException") return true;
            if (x is IOException && x.InnerException == null && x.Message.Contains("connection", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Runs <paramref name="action"/>; while it fails with <paramref name="isLineDown"/> (by default <see cref="IsLineDown"/>)
    /// and the line has not been down for <see cref="Outage"/>, waits and runs <paramref name="reconnect"/> (if any), then tries again.
    /// </summary>
    public T Run<T>(Func<T> action, string what, Action? reconnect = null, Func<Exception, bool>? isLineDown = null)
    {
        var down = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            Cancel.ThrowIfCancellationRequested();
            try
            {
                return action();
            }
            catch (Exception e) when (!Cancel.IsCancellationRequested && (isLineDown ?? IsLineDown)(e) && down < Outage)
            {
                var wait = Backoff(attempt);
                if (down + wait > Outage) wait = Outage - down;
                Log?.Invoke($"The line dropped ({what}: {e.Message}): trying again in {(int)wait.TotalSeconds}s, down for {(int)down.TotalMinutes} of {(int)Outage.TotalMinutes} min");
                Sleep(wait, Cancel);
                down += wait;
                if (reconnect == null) continue;
                try
                {
                    reconnect();
                }
                catch (Exception r) when ((isLineDown ?? IsLineDown)(r))
                {
                    // Still down: counted at the next attempt.
                }
            }
        }
    }

    public void Run(Action action, string what, Action? reconnect = null, Func<Exception, bool>? isLineDown = null) =>
        Run(() => { action(); return 0; }, what, reconnect, isLineDown);
}

/// <summary>A connection that stopped sending: nothing arrived for longer than the stall limit.</summary>
public sealed class StalledException(string message) : IOException(message);

/// <summary>
/// A stream whose reads give up when nothing arrives for <paramref name="stall"/>: a connection a router dropped
/// silently otherwise waits for ever.
/// </summary>
public sealed class StallGuardStream(Stream inner, TimeSpan stall) : Stream
{
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(stall);
        try
        {
            return await inner.ReadAsync(buffer, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StalledException($"Nothing received for {(int)stall.TotalSeconds}s");
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// The job's bandwidth cap, shared by all its connections: a token bucket refilled at the cap's rate, one second
/// deep, so a run never goes past it for more than a moment. 0 = no cap.
/// </summary>
public sealed class Throttle
{
    private readonly long _bytesPerSecond;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _tokens;
    private double _last;

    public static readonly Throttle Off = new(0);

    public Throttle(double megabitsPerSecond)
    {
        _bytesPerSecond = (long)(Math.Max(0, megabitsPerSecond) * 125_000);
        _tokens = _bytesPerSecond;
    }

    public bool Enabled => _bytesPerSecond > 0;

    /// <summary>Waits until <paramref name="bytes"/> may go on the line.</summary>
    public void Take(int bytes, CancellationToken ct = default)
    {
        if (_bytesPerSecond <= 0 || bytes <= 0) return;
        TimeSpan wait;
        lock (_lock)
        {
            var now = _clock.Elapsed.TotalSeconds;
            _tokens = Math.Min(_bytesPerSecond, _tokens + (now - _last) * _bytesPerSecond);
            _last = now;
            _tokens -= bytes;
            wait = _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _bytesPerSecond);
        }
        if (wait > TimeSpan.Zero && ct.WaitHandle.WaitOne(wait)) ct.ThrowIfCancellationRequested();
    }

    /// <summary>A stream whose reads and writes go at most at the cap.</summary>
    public Stream Wrap(Stream inner, CancellationToken ct = default) => Enabled ? new ThrottledStream(inner, this, ct) : inner;

    private sealed class ThrottledStream(Stream inner, Throttle throttle, CancellationToken ct) : Stream
    {
        // Small pieces, so the cap holds on slow lines too.
        private const int Piece = 64 << 10;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, Math.Min(count, Piece));
            throttle.Take(n, ct);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            for (var done = 0; done < count;)
            {
                var n = Math.Min(Piece, count - done);
                throttle.Take(n, ct);
                inner.Write(buffer, offset + done, n);
                done += n;
            }
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
