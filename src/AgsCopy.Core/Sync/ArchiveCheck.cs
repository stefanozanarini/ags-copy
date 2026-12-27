using System.Collections.Concurrent;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.Core.Sync;

/// <summary>What a check of the .gz files in a destination found.</summary>
public sealed class ArchiveCheckResult
{
    public long Checked { get; set; }
    public long Bytes { get; set; }
    /// <summary>.gz files AGS-Copy did not write (copied as they were from the source): not checked.</summary>
    public long NotOurs { get; set; }
    public long Damaged { get; set; }
    /// <summary>The damaged files, and the files and folders that could not be read.</summary>
    public List<CopyError> Errors { get; } = [];
    /// <summary>Damaged files, renamed to <see cref="ArchiveCheck.DamagedSuffix"/>: relative paths.</summary>
    public List<string> Renamed { get; } = [];
}

/// <summary>
/// Reads back every .gz file AGS-Copy wrote in a destination and checks it against the CRC-32 and size
/// in its trailer (see <see cref="AgsGzip.Check"/>). The source is not read. A damaged file is renamed
/// with <see cref="DamagedSuffix"/>: the next run finds the file missing and copies it again from the
/// source, and a mirror then removes the damaged copy (or keeps it as a version).
/// </summary>
public static class ArchiveCheck
{
    public const string DamagedSuffix = ".damaged";

    /// <param name="open">A connection to the destination; one per thread.</param>
    /// <param name="damage">The message of a damage, for the report.</param>
    /// <param name="onFile">Each file checked, with its size, for the progress.</param>
    /// <param name="keys">The job's encryption keys by salt and rounds: .agsenc files are authenticated part by part
    /// (and their gzip checked inside). Null: encrypted files are left out.</param>
    public static ArchiveCheckResult Run(Func<ITargetStore> open, int threads, Func<GzipDamage, string> damage, Action<string, long> onFile,
        Action<string> log, CancellationToken ct, Func<byte[], int, IEnumerable<CryptKey>>? keys = null, Func<CryptDamage, string>? cryptDamage = null)
    {
        var result = new ArchiveCheckResult();
        long checkedFiles = 0, bytes = 0, notOurs = 0, damaged = 0;
        var errors = new ConcurrentQueue<CopyError>();
        var renamed = new ConcurrentQueue<string>();

        ParallelWalk.Run("", threads, () => new Connection(open), (state, dir, add) =>
        {
            ct.ThrowIfCancellationRequested();
            var target = state.Target;
            IReadOnlyList<SyncEntry> items;
            try
            {
                items = target.List(dir);
            }
            catch (Exception e) when (SyncEngine.IsIo(e))
            {
                errors.Enqueue(new CopyError(target.Display(dir), e.HResult & 0xFFFF, "Listing", e.Message));
                return;
            }
            foreach (var e in items)
            {
                if (e.IsDirectory)
                {
                    // The kept versions are older copies of the same files: not part of the backup itself.
                    if (!e.Link && !(dir.Length == 0 && e.Name.Equals(Versions.FolderName, StringComparison.OrdinalIgnoreCase))) add(e.Relative);
                    continue;
                }
                if (e.Name.EndsWith(AgsCrypt.Suffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (keys == null) continue;
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var gz = e.Name[..^AgsCrypt.Suffix.Length].EndsWith(Compression.Suffix, StringComparison.OrdinalIgnoreCase);
                        CryptDamage found;
                        using (var s = target.OpenRead(e.Relative))
                            found = AgsCrypt.Check(s, keys, gz ? plain => AgsGzip.Check(plain) == GzipDamage.None : null);
                        if (found == CryptDamage.NotEncrypted)
                        {
                            Interlocked.Increment(ref notOurs);
                            continue;
                        }
                        Interlocked.Increment(ref checkedFiles);
                        Interlocked.Add(ref bytes, e.Size);
                        onFile(target.Display(e.Relative), e.Size);
                        if (found == CryptDamage.None) continue;
                        var why = cryptDamage?.Invoke(found) ?? found.ToString();
                        errors.Enqueue(new CopyError(target.Display(e.Relative), 0, "Checking", why));
                        // Another password is no damage: the file is kept as it is.
                        if (found == CryptDamage.OtherKey) continue;
                        Interlocked.Increment(ref damaged);
                        log($"*DAMAGED\t{e.Size}\t{target.Display(e.Relative)}\t{why}");
                        var to = e.Relative + DamagedSuffix;
                        if (target.FileExists(to)) target.Delete(to, false);
                        target.Move(e.Relative, to);
                        renamed.Enqueue(e.Relative);
                    }
                    catch (Exception x) when (SyncEngine.IsIo(x))
                    {
                        errors.Enqueue(new CopyError(target.Display(e.Relative), x.HResult & 0xFFFF, "Checking", x.Message));
                    }
                    continue;
                }
                if (!e.Name.EndsWith(Compression.Suffix, StringComparison.OrdinalIgnoreCase)) continue;
                ct.ThrowIfCancellationRequested();
                try
                {
                    GzipDamage found;
                    using (var s = target.OpenRead(e.Relative))
                    {
                        if (!AgsGzip.IsMarked(s))
                        {
                            Interlocked.Increment(ref notOurs);
                            continue;
                        }
                        if (s.CanSeek)
                        {
                            s.Position = 0;
                            found = AgsGzip.Check(s);
                        }
                        else
                        {
                            using var again = target.OpenRead(e.Relative);
                            found = AgsGzip.Check(again);
                        }
                    }
                    Interlocked.Increment(ref checkedFiles);
                    Interlocked.Add(ref bytes, e.Size);
                    onFile(target.Display(e.Relative), e.Size);
                    if (found == GzipDamage.None) continue;
                    Interlocked.Increment(ref damaged);
                    errors.Enqueue(new CopyError(target.Display(e.Relative), 0, "Checking", damage(found)));
                    log($"*DAMAGED\t{e.Size}\t{target.Display(e.Relative)}\t{damage(found)}");
                    var to = e.Relative + DamagedSuffix;
                    if (target.FileExists(to)) target.Delete(to, false);
                    target.Move(e.Relative, to);
                    renamed.Enqueue(e.Relative);
                }
                catch (Exception x) when (SyncEngine.IsIo(x))
                {
                    errors.Enqueue(new CopyError(target.Display(e.Relative), x.HResult & 0xFFFF, "Checking", x.Message));
                }
            }
        }, ct);

        result.Checked = checkedFiles;
        result.Bytes = bytes;
        result.NotOurs = notOurs;
        result.Damaged = damaged;
        result.Errors.AddRange(errors.Take(ErrorCollector.MaxErrors));
        result.Renamed.AddRange(renamed);
        return result;
    }

    /// <summary>A thread's own connection, opened when it first gets work.</summary>
    private sealed class Connection(Func<ITargetStore> open) : IDisposable
    {
        private ITargetStore? _target;
        public ITargetStore Target => _target ??= open();
        public void Dispose() => _target?.Dispose();
    }
}
