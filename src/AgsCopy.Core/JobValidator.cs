using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.Core;

public static class JobValidator
{
    /// <summary>Problems that prevent saving the job, in the given language.</summary>
    public static List<string> Validate(CopyJob job, string? lang = null)
    {
        lang ??= Loc.Language;
        var errors = new List<string>();
        string T(string key) => Loc.Tl(lang, key);

        if (string.IsNullOrWhiteSpace(job.Name)) errors.Add(T("val.name"));

        var destinations = job.Destinations;
        for (var d = 0; d < destinations.Count; d++)
        {
            var dst = destinations[d].Path;
            if (!PathUtil.IsAbsolute(dst))
            {
                errors.Add(job.MultiDestination ? Loc.Fl(lang, "val.destination.n", d + 1) : T("val.destination"));
                continue;
            }
            // One destination inside another: a mirror into the outer one would take the inner for extras.
            for (var e = 0; e < d; e++)
                if (PathUtil.IsAbsolute(destinations[e].Path) && PathUtil.Overlaps(dst, destinations[e].Path))
                    errors.Add(Loc.Fl(lang, "val.destinations.overlap", destinations[e].Path, dst));
            CheckCredential(destinations[d], T("val.cred.destination"));
            CheckSftp(destinations[d], "destination");
            CheckM365(destinations[d], "destination");
        }
        var sources = job.Sources;
        for (var i = 0; i < sources.Count; i++)
        {
            var src = sources[i].Path;
            if (!PathUtil.IsAbsolute(src))
            {
                errors.Add(job.MultiSource ? Loc.Fl(lang, "val.source.n", i + 1) : T("val.source"));
                continue;
            }
            foreach (var dst in destinations.Select(x => x.Path).Where(PathUtil.IsAbsolute))
                if (PathUtil.Overlaps(src, dst))
                    errors.Add(job.MultiDestination ? Loc.Fl(lang, "val.overlap.pair", src, dst)
                        : job.MultiSource ? Loc.Fl(lang, "val.overlap.n", src)
                        : T("val.overlap"));
            // One source inside another would be copied twice, and two mirrors would fight over it.
            for (var j = 0; j < i; j++)
                if (PathUtil.IsAbsolute(sources[j].Path) && PathUtil.Overlaps(src, sources[j].Path))
                    errors.Add(Loc.Fl(lang, "val.sources.overlap", sources[j].Path, src));
            CheckCredential(sources[i], T("val.cred.source"));
            CheckSftp(sources[i], "source");
            CheckM365(sources[i], "source");
            if (sources[i].IsAzureVm && string.IsNullOrEmpty(sources[i].Account)) errors.Add(T("val.azvm.account"));
        }
        // An Azure VM is backed up alone, into one folder on a disk or a share: its snapshots follow that copy.
        if (sources.Any(s => s.IsAzureVm) && (sources.Count > 1 || destinations.Count > 1 || destinations.Any(d => d.IsUrl)))
            errors.Add(T("val.azvm.alone"));
        if (destinations.Any(d => d.IsAzureVm)) errors.Add(T("val.azvm.destination"));
        if (sources.Any(s => s.IsAzureVm))
        {
            if (job.Vm.FullDays is < 1 or > VmBackupOptions.MaxFullDays) errors.Add(T("val.vm.fulldays"));
            if (job.Vm.FullMonthDay is < 1 or > 31) errors.Add(T("val.vm.monthday"));
        }
        if (job.MultiSource) CheckFolders();

        CheckSameServer();

        var o = job.Options;
        if (o.Threads is < 1 or > CopyOptions.MaxThreads) errors.Add(Loc.Fl(lang, "val.threads", CopyOptions.MaxThreads));
        if (o.Processes is < 1 or > CopyOptions.MaxProcesses) errors.Add(Loc.Fl(lang, "val.processes", CopyOptions.MaxProcesses));
        if (o.Retries < 0 || o.RetryWaitSeconds < 0) errors.Add(T("val.retries"));
        if (o.LineOutageMinutes is < 0 or > CopyOptions.MaxLineOutageMinutes) errors.Add(T("val.lineoutage"));
        if (job.CopyOf is { } copyOf)
        {
            if (copyOf.JobId == job.Id) errors.Add(T("val.copy.ofcopy"));
            if (copyOf.RetentionDays is < 0 or > BackupCopyOptions.MaxRetentionDays) errors.Add(T("val.copy.retention"));
        }
        if (o.BandwidthMbps is < 0 or > 100_000 || double.IsNaN(o.BandwidthMbps)) errors.Add(T("val.bandwidth"));
        if ((sources.Any(x => x.IsUrl) || destinations.Any(x => x.IsUrl)) && !string.IsNullOrWhiteSpace(o.ExtraArguments)) errors.Add(T("val.sftpargs"));
        if (RobocopyArgs.SourceWritingSwitches(o.ExtraArguments) is { Count: > 0 } forbidden)
            errors.Add(Loc.Fl(lang, "val.sourcewrite", string.Join(' ', forbidden)));
        if (RobocopyArgs.ExcludedSwitches(o) is { Count: > 0 } switches)
            errors.Add(Loc.Fl(lang, "val.exclude.switch", string.Join(' ', switches)));

        if (job.Scripts.TimeoutMinutes is < 1 or > JobScripts.MaxTimeoutMinutes && job.Scripts.Any)
            errors.Add(Loc.Fl(lang, "val.script.timeout", JobScripts.MaxTimeoutMinutes));
        if (o.Encrypt && !(job.Encryption is { } enc && (enc.HasPassword || !string.IsNullOrEmpty(enc.ProtectedPassword) || !string.IsNullOrEmpty(enc.Password))))
            errors.Add(Loc.Fl(lang, "err.encrypt.password"));
        if (o.Encrypt && !string.IsNullOrWhiteSpace(o.ExtraArguments)) errors.Add(T("val.encargs"));
        if (o.KeepVersions && o.VersionRetentionDays is < 0 or > Versions.MaxRetentionDays)
            errors.Add(Loc.Fl(lang, "val.retention", Versions.MaxRetentionDays));

        var s = job.Schedule;
        if (s.Kind == ScheduleKind.Weekly && s.DaysOfWeek.Count == 0) errors.Add(T("val.weekdays"));
        if (s.Kind == ScheduleKind.Monthly && s.DayOfMonth is < 1 or > 31) errors.Add(T("val.dayofmonth"));
        if (s.Kind == ScheduleKind.Interval && s.IntervalMinutes < 1) errors.Add(T("val.interval"));

        if (job.DeletesFiles && !job.DeletionConfirmed) errors.Add(T("val.confirm"));
        return errors;

        void CheckCredential(JobEndpoint e, string message)
        {
            if (e.Credential is not { } c) return;
            // Microsoft 365 signs in with an account of the account store, not a user and password.
            if ((!e.IsRemote || e.IsM365) && c.UserName.Length > 0) errors.Add(message);
            // An SFTP private key needs no password (it may have a passphrase).
            if (c.UserName.Length > 0 && !(e.IsSftp && c.UsesKey)
                && string.IsNullOrEmpty(c.Password) && !c.HasPassword && string.IsNullOrEmpty(c.ProtectedPassword))
                errors.Add(message);
        }

        // Windows keeps one identity per server for the whole session: a second share of the same server
        // with another user fails with error 1219 when the job runs. Name and IP count as two servers.
        void CheckSameServer()
        {
            var byServer = sources.Concat(destinations)
                .Where(e => e.IsNetwork && e.HasCredential && PathUtil.Server(e.Path) != null)
                .GroupBy(e => PathUtil.Server(e.Path)!, StringComparer.OrdinalIgnoreCase);
            foreach (var g in byServer)
            {
                var users = g.Select(e => e.Credential!.UserName.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (users.Count > 1) errors.Add(Loc.Fl(lang, "val.sameserver", g.Key, string.Join(", ", users)));
            }
        }

        // Each source in a folder of its own: a plain name, not the versions folder, not used twice.
        void CheckFolders()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in sources)
            {
                var f = e.Folder?.Trim() ?? "";
                if (!IsFolderName(f)) errors.Add(Loc.Fl(lang, "val.folder", e.Path, f));
                else if (f.Equals(Versions.FolderName, StringComparison.OrdinalIgnoreCase)) errors.Add(Loc.Fl(lang, "val.folder.versions", Versions.FolderName));
                else if (!seen.Add(f)) errors.Add(Loc.Fl(lang, "val.folder.twice", f));
            }
        }

        void CheckSftp(JobEndpoint e, string side)
        {
            if (!e.IsSftp) return;
            if (!e.HasCredential) errors.Add(T("val.sftp.user." + side));
            else if (string.IsNullOrEmpty(e.HostKey)) errors.Add(T("val.hostkey." + side));
        }

        void CheckM365(JobEndpoint e, string side)
        {
            if (e.IsM365 && string.IsNullOrEmpty(e.Account)) errors.Add(T("val.m365.account." + side));
        }
    }

    private static readonly char[] BadNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>A single folder name valid on Windows and on SFTP servers.</summary>
    public static bool IsFolderName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name == name.Trim()
        && name.IndexOfAny(BadNameChars) < 0
        && !name.Any(char.IsControl)
        && name is not ("." or "..")
        && !name.EndsWith('.');
}
