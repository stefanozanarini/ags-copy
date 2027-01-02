using System.Globalization;
using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.Core;

public enum SummaryLevel
{
    Info,
    Warning,
    Danger,
}

public sealed record SummaryLine(SummaryLevel Level, string Text);

/// <summary>Plain-language description of what a job does, shown before it is saved.</summary>
public static class JobDescriber
{
    /// <param name="accounts">Microsoft 365 accounts by id, to name the one each endpoint uses.</param>
    public static List<SummaryLine> Describe(CopyJob job, IReadOnlyDictionary<string, string>? accounts = null)
    {
        var lines = new List<SummaryLine>();
        void Add(SummaryLevel l, string key, params object?[] a) => lines.Add(new SummaryLine(l, Loc.F(key, a)));
        // A Microsoft 365 folder by its library's name rather than by the drive id of its path.
        string Name(string path, JobEndpoint e) => M365Location.TryParse(path) is { } m ? m.Describe(e.DriveName) : PathUtil.NormalizeDir(path);

        var sources = job.Sources;
        var src = string.Join(", ", sources.Select(x => x.Label));
        var dst = string.Join(", ", job.Destinations.Select(x => x.Label));

        // A backup copy: what another job wrote, copied as it is and checked on the way.
        if (job.CopyOf is { } copyOf)
        {
            foreach (var d in job.Destinations) Add(SummaryLevel.Info, "sum.copy.what", src, d.Label);
            Add(SummaryLevel.Info, "sum.copy.check");
            Add(SummaryLevel.Info, copyOf.RetentionDays > 0 ? "sum.copy.retention" : "sum.copy.retention.forever", copyOf.RetentionDays);
            if (job.Options.Encrypt) Add(SummaryLevel.Info, "sum.copy.encrypt");
            if (job.Options.LineOutageMinutes > 0) Add(SummaryLevel.Info, "sum.line", job.Options.LineOutageMinutes);
            if (job.Options.BandwidthMbps > 0) Add(SummaryLevel.Info, "sum.bandwidth", job.Options.BandwidthMbps);
            if (copyOf.AfterJob) Add(SummaryLevel.Info, "sum.copy.after");
            if (job.Schedule.Kind != ScheduleKind.Manual || !copyOf.AfterJob)
                lines.Add(new SummaryLine(SummaryLevel.Info, Loc.T("sum.schedule") + " " + DescribeSchedule(job.Schedule)));
            Add(SummaryLevel.Info, "sum.copy.yield");
            if (!job.Enabled) Add(SummaryLevel.Warning, "sum.disabled");
            return lines;
        }
        if (job.MultiDestination) Add(SummaryLevel.Info, "sum.dests", job.Destinations.Count, dst);
        for (var d = 0; d < job.Destinations.Count; d++)
        {
            var dest = job.Destinations[d].Label;
            if (!job.MultiSource)
            {
                Add(SummaryLevel.Info, "sum.what", src, dest);
                continue;
            }
            Add(SummaryLevel.Info, "sum.what.multi", sources.Count, dest);
            for (var i = 0; i < sources.Count; i++)
                Add(SummaryLevel.Info, "sum.what.item", sources[i].Label, Name(job.DestinationFor(i, d), job.Destinations[d]));
        }

        // How the run rides out a line that drops, and the bandwidth cap.
        void DescribeLine(CopyOptions o)
        {
            if (o.LineOutageMinutes > 0) Add(SummaryLevel.Info, "sum.line", o.LineOutageMinutes);
            if (o.BandwidthMbps > 0) Add(SummaryLevel.Info, "sum.bandwidth", o.BandwidthMbps);
        }
        // A VM backup: incremental points, fulls as the job's schedule says, whole chains removed by retention.
        if (sources.Count == 1 && sources[0].IsAzureVm)
        {
            var vm = job.Vm;
            var kind = Loc.T(vm.ActiveFull ? "sum.vm.active" : "sum.vm.synthetic");
            Add(SummaryLevel.Info, "sum.vm.incremental", src);
            switch (vm.FullEvery)
            {
                case VmFullEvery.Weekly:
                    Add(SummaryLevel.Info, "sum.vm.full.weekly", kind, Loc.Culture.DateTimeFormat.GetDayName(vm.FullWeekDay));
                    break;
                case VmFullEvery.Monthly when vm.FullMonthDay >= 31:
                    Add(SummaryLevel.Info, "sum.vm.full.monthly.last", kind);
                    break;
                case VmFullEvery.Monthly:
                    Add(SummaryLevel.Info, "sum.vm.full.monthly", kind, vm.FullMonthDay);
                    break;
                default:
                    Add(SummaryLevel.Info, "sum.vm.full.days", kind, vm.FullDays);
                    break;
            }
            if (job.Options.VersionRetentionDays > 0) Add(SummaryLevel.Info, "sum.vm.retention", job.Options.VersionRetentionDays);
            else Add(SummaryLevel.Info, "sum.vm.retention.forever");
            DescribeLine(job.Options);
            lines.Add(new SummaryLine(SummaryLevel.Info, Loc.T("sum.schedule") + " " + DescribeSchedule(job.Schedule)));
            if (!job.Enabled) Add(SummaryLevel.Warning, "sum.disabled");
            return lines;
        }

        // Each mirror and each versions folder stays inside the folder of its source, in each destination.
        var targetList = job.Pairs.Select(p => Name(job.DestinationFor(p.Source, p.Destination), job.Destinations[p.Destination])).ToList();
        var targets = string.Join(", ", targetList);

        switch (job.Mode)
        {
            case CopyMode.Copy:
                Add(SummaryLevel.Info, "sum.mode.copy");
                break;
            case CopyMode.Mirror when job.Options.KeepVersions:
                Add(SummaryLevel.Danger, "sum.mode.mirror.versions", targets, src);
                break;
            case CopyMode.Mirror:
                Add(SummaryLevel.Danger, "sum.mode.mirror", targets, src);
                break;
        }
        if (job.Mode == CopyMode.Mirror && job.Options.DeleteExtrasFirst && !job.Options.KeepVersions) Add(SummaryLevel.Warning, "sum.extrasfirst");
        if (job.Options.KeepVersions)
        {
            var folder = string.Join(", ", targetList.Select(t => Versions.Root(t) + "\\"));
            if (job.Options.VersionRetentionDays > 0) Add(SummaryLevel.Info, "sum.versions", folder, job.Options.VersionRetentionDays);
            else Add(SummaryLevel.Info, "sum.versions.forever", folder);
        }
        Add(SummaryLevel.Info, "sum.readonly", src);
        var local = sources.Where(x => !x.IsRemote).Select(x => PathUtil.NormalizeDir(x.Path)).ToList();
        if (job.Options.UseShadowCopy)
        {
            if (sources.Any(x => x.IsNetwork)) Add(SummaryLevel.Warning, "sum.vss.network");
            if (local.Count > 0)
                Add(SummaryLevel.Info, "sum.vss", string.Join(", ", local.Select(x => x.Length >= 2 ? x[..2] : x).Distinct(StringComparer.OrdinalIgnoreCase))); // the drives, D:
        }
        else if (local.Count > 0)
        {
            Add(SummaryLevel.Info, "sum.novss");
        }
        if (sources.Any(x => x.IsNetwork))
        {
            Add(SummaryLevel.Info, "sum.dfs");
            if (sources.Any(job.Options.FollowsJunctionsOn)) Add(SummaryLevel.Info, "sum.junctions.share");
            if (job.Options.LinkSearchDepth > 0) Add(SummaryLevel.Warning, "sum.linkdepth", job.Options.LinkSearchDepth);
        }

        foreach (var x in sources) AddEndpoint(x, "sum.net.source");
        foreach (var x in job.Destinations) AddEndpoint(x, "sum.net.destination");

        var o = job.Options;
        var sftp = sources.Any(x => x.IsUrl) || job.Destinations.Any(x => x.IsUrl);
        if (sources.Any(x => x.IsM365) || job.Destinations.Any(x => x.IsM365)) Add(SummaryLevel.Warning, "sum.engine.m365");
        else if (sftp) Add(SummaryLevel.Warning, "sum.engine.sftp");
        if (o.Compress) Add(SummaryLevel.Info, job.Destinations.Any(x => x.IsUrl) ? "sum.compress.gz" : "sum.compress", Compression.Suffix);
        if (o.Encrypt) Add(SummaryLevel.Warning, "sum.encrypt", AgsCopy.Core.Sync.AgsCrypt.Suffix);
        if (!string.IsNullOrWhiteSpace(job.Scripts.Before))
            Add(SummaryLevel.Info, job.Scripts.StopIfBeforeFails ? "sum.script.before.stop" : "sum.script.before", job.Scripts.Before!.Trim());
        if (!string.IsNullOrWhiteSpace(job.Scripts.After)) Add(SummaryLevel.Info, "sum.script.after", job.Scripts.After!.Trim());
        if (o.ExcludeFiles.Count > 0) Add(SummaryLevel.Info, "sum.xf", string.Join(", ", o.ExcludeFiles));
        if (o.ExcludeOfficeTemp) Add(SummaryLevel.Info, "sum.officetemp");
        if (o.ExcludeDirectories.Count > 0) Add(SummaryLevel.Info, "sum.xd", string.Join(", ", o.ExcludeDirectories));
        if (o.ExcludeNasFolders) Add(SummaryLevel.Info, "sum.nasfolders");
        if (o.ExcludeOlder) Add(SummaryLevel.Info, "sum.xo");
        if (!sftp) Add(SummaryLevel.Info, "sum.props." + o.FileProperties);
        if (o.AutoTune) Add(SummaryLevel.Info, "sum.speed.auto");
        else Add(SummaryLevel.Info, o.Processes > 1 ? "sum.speed.parallel" : "sum.speed", o.Processes, o.Threads, o.Processes * o.Threads);
        Add(SummaryLevel.Info, "sum.retries", o.Retries, o.RetryWaitSeconds);
        DescribeLine(o);
        if (!string.IsNullOrWhiteSpace(o.ExtraArguments)) Add(SummaryLevel.Warning, "sum.extra", o.ExtraArguments.Trim());

        lines.Add(new SummaryLine(SummaryLevel.Info, Loc.T("sum.schedule") + " " + DescribeSchedule(job.Schedule)));
        if (!job.Enabled) Add(SummaryLevel.Warning, "sum.disabled");
        return lines;

        void AddEndpoint(JobEndpoint e, string key)
        {
            if (e.IsM365)
            {
                var account = e.Account != null && accounts?.TryGetValue(e.Account, out var a) == true ? a : "?";
                Add(SummaryLevel.Info, key.Replace(".net.", ".m365."), e.Label, account);
                return;
            }
            if (e.IsSftp)
            {
                var server = SftpLocation.TryParse(e.Path);
                Add(SummaryLevel.Info, key.Replace(".net.", ".sftp."), server?.Host ?? e.Path, e.Credential?.UserName ?? "?",
                    Loc.T(e.Credential?.UsesKey == true ? "sum.auth.key" : "sum.auth.password"), e.HostKey ?? "?");
                return;
            }
            if (!e.IsNetwork) return;
            if (!string.IsNullOrEmpty(e.Account)) Add(SummaryLevel.Info, key, accounts?.TryGetValue(e.Account, out var n) == true ? n : "?");
            else if (e.HasCredential) Add(SummaryLevel.Info, key, e.Credential!.UserName);
            else Add(SummaryLevel.Info, key + ".none");
        }
    }

    public static string DescribeSchedule(Schedule s)
    {
        var c = Loc.Culture;
        var time = s.Start.ToString("t", c);
        return s.Kind switch
        {
            ScheduleKind.Manual => Loc.T("sched.manual"),
            ScheduleKind.Once => Loc.F("sched.once", s.Start.ToString("d", c), time),
            ScheduleKind.Daily => Loc.F("sched.daily", time),
            ScheduleKind.Weekly => Loc.F("sched.weekly", DayList(s.DaysOfWeek, c), time),
            ScheduleKind.Monthly => Loc.F("sched.monthly", s.DayOfMonth, time),
            ScheduleKind.Interval => Loc.F("sched.interval", s.IntervalMinutes, Fmt.DateTime(s.Start, c)),
            _ => "",
        };
    }

    private static string DayList(IEnumerable<DayOfWeek> days, CultureInfo c)
    {
        // Monday first, as on European calendars.
        var ordered = days.Distinct().OrderBy(d => ((int)d + 6) % 7).ToList();
        if (ordered.Count == 7) return Loc.T("sched.everyday");
        return string.Join(", ", ordered.Select(d => c.DateTimeFormat.GetDayName(d)));
    }

    /// <summary>Plain-language outcome of a preview.</summary>
    public static List<SummaryLine> DescribePreview(PreviewResult p)
    {
        var lines = new List<SummaryLine>();
        void Add(SummaryLevel l, string key, params object?[] a) => lines.Add(new SummaryLine(l, Loc.F(key, a)));

        if (p.Error != null)
        {
            Add(SummaryLevel.Danger, "prev.error", p.Error);
            return lines;
        }

        if (p.FilesToCopy == 0) Add(SummaryLevel.Info, "prev.nothing");
        else Add(SummaryLevel.Info, "prev.copy", Fmt.Count(p.FilesToCopy), Fmt.Bytes(p.BytesToCopy), p.Destination);
        if (p.FilesUnchanged > 0) Add(SummaryLevel.Info, "prev.unchanged", Fmt.Count(p.FilesUnchanged), Fmt.Bytes(p.BytesUnchanged));
        if (!p.DestinationExists) Add(SummaryLevel.Info, "prev.newdest", p.Destination);

        var extras = p.ExtraFiles + p.ExtraDirs;
        if (extras > 0)
        {
            if (p.ExtrasDeleted && p.KeepVersions)
                Add(SummaryLevel.Warning, "prev.delete.versions", Fmt.Count(p.ExtraFiles), Fmt.Bytes(p.ExtraBytes), Fmt.Count(p.ExtraDirs), Versions.Root(p.Destination));
            else if (p.ExtrasDeleted)
                Add(SummaryLevel.Danger, "prev.delete", Fmt.Count(p.ExtraFiles), Fmt.Bytes(p.ExtraBytes), Fmt.Count(p.ExtraDirs), p.Destination);
            else
                Add(SummaryLevel.Info, "prev.extrakept", Fmt.Count(p.ExtraFiles), Fmt.Count(p.ExtraDirs));
        }
        else if (p.Mode == CopyMode.Mirror)
        {
            Add(SummaryLevel.Info, "prev.nodelete");
        }

        if (p.ExitCode >= RobocopyExitCode.CopyFailed)
            Add(SummaryLevel.Warning, "prev.exitcode", p.ExitCode);
        return lines;
    }
}
