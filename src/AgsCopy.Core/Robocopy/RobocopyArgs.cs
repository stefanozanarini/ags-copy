using AgsCopy.Core.Models;

namespace AgsCopy.Core.Robocopy;

public enum RobocopyPass
{
    /// <summary>The whole tree in one process.</summary>
    Full,
    /// <summary>
    /// Parallel runs: files in the root folder only. In Mirror mode it also purges destination
    /// folders the source no longer has, while the source's own folders are left to their passes.
    /// </summary>
    Root,
    /// <summary>Parallel runs: one top-level folder with everything below it.</summary>
    Folder,
}

public static class RobocopyArgs
{
    /// <summary>Windows' limit is 32767 characters; stay well below it.</summary>
    public const int MaxCommandLine = 30000;

    /// <param name="rootExcludedDirs">For <see cref="RobocopyPass.Root"/>: names of the source's top-level folders.</param>
    public static List<string> Build(
        CopyJob job,
        string source,
        string destination,
        RobocopyPass pass,
        bool listOnly,
        string? unicodeLog,
        bool tee,
        IReadOnlyCollection<string>? rootExcludedDirs = null,
        IReadOnlyCollection<string>? excludedPaths = null)
    {
        var o = job.Options;
        var a = new List<string> { PathUtil.NormalizeDir(source), PathUtil.NormalizeDir(destination) };

        switch (job.Mode, pass)
        {
            case (CopyMode.Copy, RobocopyPass.Root):
                break; // root files only: no /E
            case (CopyMode.Copy, _):
                a.Add("/E");
                break;
            case (CopyMode.Mirror, _):
                a.Add("/MIR");
                break;
        }

        a.Add(o.FileProperties switch
        {
            FileProperties.WithSecurity => "/COPY:DATS",
            FileProperties.All => "/COPY:DATSOU",
            _ => "/COPY:DAT",
        });
        a.Add("/DCOPY:DAT");
        a.Add($"/MT:{Math.Clamp(o.Threads, 1, CopyOptions.MaxThreads)}");
        a.Add($"/R:{Math.Max(0, o.Retries)}");
        a.Add($"/W:{Math.Max(0, o.RetryWaitSeconds)}");
        if (o.UnbufferedIO) a.Add("/J");
        if (o.BackupMode) a.Add("/ZB");
        else if (o.RestartableCopies) a.Add("/Z");
        if (InterPacketGap(o) is { } gap) a.Add($"/IPG:{gap}");
        if (o.ExcludeOlder) a.Add("/XO");
        if (o.SkipJunctions) a.Add("/XJ");
        if (o.FatFileTimes) a.Add("/FFT");

        var xf = o.FilesExcluded.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        // Each name is its own argument: "/MOV" there would be read as the switch, and delete the source.
        if (ExcludedSwitches(o) is { Count: > 0 } switches)
            throw new InvalidOperationException("Exclusions cannot start with '/': " + string.Join(' ', switches));
        if (xf.Count > 0)
        {
            a.Add("/XF");
            a.AddRange(xf);
        }

        var xd = o.DirectoriesExcluded.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        // Always, even with versions turned off: a mirror must never purge the kept versions.
        xd.Add(Versions.FolderName);
        if (pass == RobocopyPass.Root && rootExcludedDirs != null) xd.AddRange(rootExcludedDirs);
        if (excludedPaths != null) xd.AddRange(excludedPaths);
        if (xd.Count > 0)
        {
            a.Add("/XD");
            a.AddRange(xd.Select(PathUtil.NormalizeDir));
        }

        // Output: full paths and exact sizes are what the parsers rely on.
        a.Add("/FP");
        a.Add("/BYTES");
        a.Add("/NP");
        if (listOnly) a.Add("/L");
        if (unicodeLog != null) a.Add("/UNILOG:" + unicodeLog);
        if (tee) a.Add("/TEE");

        if (!string.IsNullOrWhiteSpace(o.ExtraArguments))
        {
            var forbidden = SourceWritingSwitches(o.ExtraArguments);
            if (forbidden.Count > 0)
                throw new InvalidOperationException("Switches that modify the source are not allowed: " + string.Join(' ', forbidden));
            a.AddRange(CommandLine.Split(o.ExtraArguments));
        }

        return a;
    }

    /// <summary>
    /// The job's bandwidth cap as robocopy's gap between 64 KB packets, in ms: each thread and process sends at
    /// most one packet per gap, so the total stays under the cap (below it on a slow line, where the packets
    /// themselves take time). Null without a cap.
    /// </summary>
    public static int? InterPacketGap(CopyOptions o)
    {
        if (o.BandwidthMbps <= 0) return null;
        var streams = Math.Clamp(o.Threads, 1, CopyOptions.MaxThreads) * Math.Max(1, o.Processes);
        return (int)Math.Min(60_000, Math.Ceiling(streams * 65536 * 8 / (o.BandwidthMbps * 1000)));
    }

    /// <summary>
    /// Robocopy switches extra arguments may not hold, as they could change the source: /MOV and /MOVE delete it
    /// after copying, /M clears its archive attribute (AGS-Copy only ever reads the source); /JOB loads switches
    /// from a file (/MOV among them), /SD, /DD, /NOSD and /NODD change which folders are copied.
    /// </summary>
    private static readonly string[] Forbidden = ["/MOV", "/MOVE", "/M", "/JOB", "/SD", "/DD", "/NOSD", "/NODD"];

    public static List<string> SourceWritingSwitches(string? extraArguments) =>
        string.IsNullOrWhiteSpace(extraArguments)
            ? []
            : CommandLine.Split(extraArguments)
                .Where(x => Forbidden.Contains(SwitchName(x), StringComparer.OrdinalIgnoreCase))
                .ToList();

    /// <summary>"/LOG:C:\x.txt" → "/LOG".</summary>
    private static string SwitchName(string argument)
    {
        var a = argument.Trim();
        var colon = a.IndexOf(':');
        return colon > 0 ? a[..colon] : a;
    }

    /// <summary>Excluded file names that robocopy would read as switches (folders are passed with '\\', never '/').</summary>
    public static List<string> ExcludedSwitches(CopyOptions o) =>
        o.FilesExcluded.Select(s => s.Trim()).Where(s => s.StartsWith('/')).ToList();

    /// <summary>Approximate command line length once quoted.</summary>
    public static int Length(IEnumerable<string> args) =>
        "robocopy.exe".Length + args.Sum(x => x.Length + 3);
}
