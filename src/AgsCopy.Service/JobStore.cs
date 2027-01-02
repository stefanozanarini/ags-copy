using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Service;

/// <summary>Jobs in %ProgramData%\AGS-Copy\jobs.json. Hands out copies only.</summary>
public sealed class JobStore
{
    private readonly object _lock = new();
    private readonly List<CopyJob> _jobs;
    private readonly ILogger<JobStore> _log;

    /// <summary>Raised with the id of a job saved or deleted.</summary>
    public event Action<Guid>? Changed;

    public JobStore(ILogger<JobStore> log)
    {
        _log = log;
        _jobs = Load();
    }

    public List<CopyJob> All()
    {
        lock (_lock) return _jobs.Select(Json.Clone).ToList();
    }

    public CopyJob? Get(Guid? id)
    {
        if (id is null) return null;
        lock (_lock) return _jobs.FirstOrDefault(j => j.Id == id) is { } j ? Json.Clone(j) : null;
    }

    /// <summary>Adds or replaces a job, encrypting any new password.</summary>
    public CopyJob Save(CopyJob job, string? lang)
    {
        var copies = new List<Guid>();
        lock (_lock)
        {
            var existing = _jobs.FirstOrDefault(j => j.Id == job.Id);
            job = Json.Clone(job);
            if (job.CopyOf is { } copyOf)
            {
                var primary = _jobs.FirstOrDefault(j => j.Id == copyOf.JobId);
                ApplyPrimary(job, primary, existing, lang);
            }
            for (var i = 0; i < job.Sources.Count; i++)
            {
                var source = job.Sources[i];
                source.Credential = Protect(source, JobExecutor.StoredSource(existing, source, i), lang);
                // The folder is a plain name; with a single source there is none.
                source.Folder = job.MultiSource ? source.Folder?.Trim() : null;
            }
            for (var i = 0; i < job.Destinations.Count; i++)
                job.Destinations[i].Credential = Protect(job.Destinations[i], JobExecutor.StoredDestination(existing, job.Destinations[i], i), lang);
            job.Encryption = EncryptionKeys.Protect(job, existing?.Encryption, lang);
            // What only viewers get in place of a script never replaces it.
            if (job.Scripts.Before == HiddenScript) job.Scripts.Before = existing?.Scripts.Before;
            if (job.Scripts.After == HiddenScript) job.Scripts.After = existing?.Scripts.After;
            job.CreatedUtc = existing?.CreatedUtc ?? DateTime.UtcNow;
            job.ModifiedUtc = DateTime.UtcNow;

            if (existing != null) _jobs[_jobs.IndexOf(existing)] = job;
            else _jobs.Add(job);
            // Its backup copies follow: the folder they read, the passwords its files were encrypted with.
            foreach (var copy in _jobs.Where(j => j.CopyOf?.JobId == job.Id))
            {
                copies.Add(copy.Id);
                RefreshCopy(copy, job);
            }
            Persist();
        }
        _log.LogInformation("Job {Name} ({Id}) saved", job.Name, job.Id);
        Changed?.Invoke(job.Id);
        foreach (var id in copies) Changed?.Invoke(id);
        return Json.Clone(job);
    }

    /// <summary>
    /// Changes saved jobs in place (passwords as they are, not encrypted again). When it changes anything, the
    /// jobs file as it was is kept next to it with <paramref name="backupSuffix"/>, once.
    /// </summary>
    public void Rewrite(Func<List<CopyJob>, bool> change, string backupSuffix)
    {
        lock (_lock)
        {
            var copy = _jobs.Select(Json.Clone).ToList();
            if (!change(copy)) return;
            var backup = AppPaths.JobsFile + backupSuffix;
            if (File.Exists(AppPaths.JobsFile) && !File.Exists(backup)) File.Copy(AppPaths.JobsFile, backup);
            _jobs.Clear();
            _jobs.AddRange(copy);
            Persist();
        }
        foreach (var j in _jobs.ToList()) Changed?.Invoke(j.Id);
    }

    /// <summary>Adds an imported job as it is: its passwords already encrypted here, by <see cref="JobTransfer"/>.</summary>
    public void Add(CopyJob job)
    {
        lock (_lock)
        {
            job = Json.Clone(job);
            job.CreatedUtc = job.ModifiedUtc = DateTime.UtcNow;
            _jobs.Add(job);
            Persist();
        }
        _log.LogInformation("Job {Name} ({Id}) imported", job.Name, job.Id);
        Changed?.Invoke(job.Id);
    }

    /// <summary>A job as it is (passwords already protected) in place of the one with its id, or added.</summary>
    public void Put(CopyJob job)
    {
        lock (_lock)
        {
            job = Json.Clone(job);
            var existing = _jobs.FirstOrDefault(j => j.Id == job.Id);
            job.CreatedUtc = existing?.CreatedUtc ?? DateTime.UtcNow;
            job.ModifiedUtc = DateTime.UtcNow;
            if (existing != null) _jobs[_jobs.IndexOf(existing)] = job;
            else _jobs.Add(job);
            Persist();
        }
        _log.LogInformation("Job {Name} ({Id}) applied from a configuration", job.Name, job.Id);
        Changed?.Invoke(job.Id);
    }

    public bool Delete(Guid id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _jobs.RemoveAll(j => j.Id == id) > 0;
            if (removed) Persist();
        }
        if (removed) Changed?.Invoke(id);
        return removed;
    }

    /// <summary>
    /// A backup copy as it is saved: it reads the destination of the job it copies (only its path is kept here: the
    /// run takes the account from that job), copies as it is (no mode, compression or versions of its own), and keeps
    /// that job's passwords.
    /// </summary>
    /// <summary>A backup copy from a client with what the service fills in (the folder it reads), before it is checked.</summary>
    public CopyJob PrepareCopy(CopyJob job, string? lang)
    {
        if (job.CopyOf == null) return job;
        lock (_lock)
        {
            job = Json.Clone(job);
            ApplyPrimary(job, _jobs.FirstOrDefault(j => j.Id == job.CopyOf!.JobId), _jobs.FirstOrDefault(j => j.Id == job.Id), lang);
            return job;
        }
    }

    private static void ApplyPrimary(CopyJob job, CopyJob? primary, CopyJob? existing, string? lang)
    {
        var copyOf = job.CopyOf!;
        if (primary == null) throw new ServiceException(Loc.Tl(lang, "val.copy.nojob"));
        if (primary.Id == job.Id || primary.IsBackupCopy) throw new ServiceException(Loc.Tl(lang, "val.copy.ofcopy"));
        if (copyOf.Destination < 0 || copyOf.Destination >= primary.Destinations.Count) copyOf.Destination = 0;
        var from = primary.Destinations[copyOf.Destination];
        if (from.IsM365 || PathUtil.IsAzureVm(from.Path)) throw new ServiceException(Loc.Tl(lang, "val.copy.m365"));
        if (job.Options.Encrypt && primary.Options.Encrypt) throw new ServiceException(Loc.Tl(lang, "val.copy.encrypted"));
        copyOf.RetentionDays = Math.Clamp(copyOf.RetentionDays, 0, BackupCopyOptions.MaxRetentionDays);
        copyOf.JobEncryption = Json.Clone(primary.Encryption) ?? existing?.CopyOf?.JobEncryption;
        job.Source = new JobEndpoint { Path = from.Path };
        job.ExtraSources = [];
        job.Mode = CopyMode.Copy;
        job.DeletionConfirmed = false;
        job.Options.Compress = false;
        job.Options.KeepVersions = false;
        job.Options.UseShadowCopy = false;
    }

    private static void RefreshCopy(CopyJob copy, CopyJob primary)
    {
        var copyOf = copy.CopyOf!;
        if (copyOf.Destination >= primary.Destinations.Count) copyOf.Destination = 0;
        copy.Source = new JobEndpoint { Path = primary.Destinations[copyOf.Destination].Path };
        if (primary.Encryption != null) copyOf.JobEncryption = Json.Clone(primary.Encryption);
    }

    /// <summary>
    /// A backup copy takes the current passwords of the job it copies (a copy imported without them, a job whose
    /// password changed): kept, so restores from the copy open its files.
    /// </summary>
    public void RefreshCopy(Guid copyId)
    {
        lock (_lock)
        {
            var copy = _jobs.FirstOrDefault(j => j.Id == copyId);
            if (copy?.CopyOf is not { } copyOf || _jobs.FirstOrDefault(j => j.Id == copyOf.JobId) is not { } primary) return;
            var before = System.Text.Json.JsonSerializer.Serialize(copy, Json.Options);
            RefreshCopy(copy, primary);
            if (System.Text.Json.JsonSerializer.Serialize(copy, Json.Options) != before) Persist();
        }
    }

    /// <summary>The job as clients may see it: no password or key material at all.</summary>
    public static CopyJob Sanitize(CopyJob job)
    {
        var copy = Json.Clone(job);
        foreach (var c in copy.Sources.Concat(copy.Destinations).Select(e => e.Credential))
        {
            if (c == null) continue;
            c.HasPassword = !string.IsNullOrEmpty(c.ProtectedPassword);
            c.HasPrivateKey = !string.IsNullOrEmpty(c.ProtectedPrivateKey);
            c.ProtectedPassword = c.ProtectedPrivateKey = null;
            c.Password = c.PrivateKey = null;
        }
        // The passwords of the job copied are the service's alone.
        if (copy.CopyOf != null) copy.CopyOf.JobEncryption = null;
        if (copy.Encryption is { } e)
        {
            e.HasPassword = !string.IsNullOrEmpty(e.ProtectedPassword);
            e.Password = e.ProtectedPassword = null;
            // How many there were, not what they are: Save takes them from the stored job.
            foreach (var p in e.Previous) p.ProtectedPassword = "";
        }
        return copy;
    }

    /// <summary>
    /// The job for those who may only look (users who are not administrators, API keys): also without the text of
    /// its scripts, where administrators sometimes put a password.
    /// </summary>
    public static CopyJob ForViewer(CopyJob job)
    {
        var copy = Sanitize(job);
        copy.Scripts.Before = string.IsNullOrWhiteSpace(copy.Scripts.Before) ? null : HiddenScript;
        copy.Scripts.After = string.IsNullOrWhiteSpace(copy.Scripts.After) ? null : HiddenScript;
        return copy;
    }

    /// <summary>What <see cref="ForViewer"/> shows in place of a script; never saved (only administrators save).</summary>
    public const string HiddenScript = "rem (hidden: only administrators see the scripts)";

    /// <summary>
    /// Encrypts what was typed and keeps what was stored (same user, field left empty). A password is
    /// required, except with an SFTP private key, whose passphrase is optional.
    /// </summary>
    private static StoredCredential? Protect(JobEndpoint endpoint, JobEndpoint? stored, string? lang)
    {
        var c = endpoint.Credential;
        // A share with a network account: the account has the password.
        if (endpoint.IsNetwork && !string.IsNullOrEmpty(endpoint.Account)) return null;
        if (c == null || string.IsNullOrWhiteSpace(c.UserName) || !endpoint.IsRemote) return null;

        var result = new StoredCredential { UserName = c.UserName.Trim() };
        var kept = stored?.Credential is { } s && string.Equals(s.UserName, result.UserName, StringComparison.OrdinalIgnoreCase) ? s : null;

        if (endpoint.IsSftp && (!string.IsNullOrEmpty(c.PrivateKey) || c.HasPrivateKey))
        {
            result.ProtectedPrivateKey = !string.IsNullOrEmpty(c.PrivateKey) ? CredentialProtector.Protect(c.PrivateKey)
                : kept?.ProtectedPrivateKey ?? throw new ServiceException(Loc.Fl(lang, "err.sftpkey.missing", result.UserName));
            result.ProtectedPassword = !string.IsNullOrEmpty(c.Password) ? CredentialProtector.Protect(c.Password)
                : c.HasPassword ? kept?.ProtectedPassword : null;
            return result;
        }

        if (!string.IsNullOrEmpty(c.Password)) result.ProtectedPassword = CredentialProtector.Protect(c.Password);
        else if (kept?.ProtectedPassword is { } p) result.ProtectedPassword = p;
        else throw new ServiceException(Loc.Fl(lang, "err.password", result.UserName));
        return result;
    }

    private List<CopyJob> Load()
    {
        try
        {
            if (File.Exists(AppPaths.JobsFile))
                return JsonSerializer.Deserialize<List<CopyJob>>(File.ReadAllText(AppPaths.JobsFile), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _log.LogError(e, "Cannot read {File}", AppPaths.JobsFile);
            // Keep the unreadable file for inspection instead of overwriting it with nothing.
            File.Copy(AppPaths.JobsFile, AppPaths.JobsFile + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true);
        }
        return [];
    }

    private void Persist() => DataDirectory.WriteAtomic(AppPaths.JobsFile, JsonSerializer.Serialize(_jobs, Json.Indented));
}
