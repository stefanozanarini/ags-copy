using System.Reflection;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Service;

/// <summary>
/// Exports jobs to a file and imports them, on this computer or another. Passwords are left out, or sealed with a
/// password chosen for the file (<see cref="SealedSecrets"/>). Imported jobs are new jobs, switched off until
/// someone looks at them: the same backup running from two computers would fight over the destination.
/// </summary>
public sealed class JobTransfer(JobStore store, NetworkAccounts network, M365Accounts m365, ILogger<JobTransfer> log)
{
    private static readonly string Version =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    public JobExportResponse Export(JobExportRequest req, string? lang)
    {
        var jobs = store.All().Where(j => req.Ids.Count == 0 || req.Ids.Contains(j.Id)).OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (jobs.Count == 0) throw new ServiceException(Loc.Tl(lang, "err.export.none"));
        if (req.IncludePasswords && (req.FilePassword?.Length ?? 0) < SealedSecrets.MinPasswordLength)
            throw new ServiceException(Loc.Fl(lang, "err.export.password", SealedSecrets.MinPasswordLength));

        var accountIds = jobs.SelectMany(j => j.Sources.Concat(j.Destinations)).Where(e => e.IsNetwork && !string.IsNullOrEmpty(e.Account))
            .Select(e => e.Account!).ToHashSet();
        var accounts = network.Stored().Where(a => accountIds.Contains(a.Id)).ToList();
        var file = new JobExportFile
        {
            Computer = Environment.MachineName,
            AppVersion = Version,
            Jobs = jobs.Select(JobStore.Sanitize).ToList(),
            NetworkAccounts = accounts.Select(a => new NetworkAccount { Id = a.Id, Name = a.Name, UserName = a.UserName, ChangedUtc = a.ChangedUtc }).ToList(),
        };
        // What tells nothing here and might mislead there.
        foreach (var j in file.Jobs)
        {
            foreach (var c in j.Sources.Concat(j.Destinations).Select(e => e.Credential).OfType<StoredCredential>()) c.HasPassword = c.HasPrivateKey = false;
            if (j.Encryption is { } e)
            {
                e.HasPassword = false;
                e.Previous = [];
            }
        }

        if (req.IncludePasswords)
        {
            var secrets = new ExportSecrets();
            foreach (var j in jobs)
            {
                for (var i = 0; i < j.Sources.Count; i++) AddCredential(secrets, ExportSecrets.EndpointKey(j.Id, true, i), j.Sources[i]);
                for (var i = 0; i < j.Destinations.Count; i++) AddCredential(secrets, ExportSecrets.EndpointKey(j.Id, false, i), j.Destinations[i]);
                if (EncryptionKeys.Password(j.Encryption) is { } current)
                    secrets.Encryption[j.Id.ToString("N")] = [current, .. EncryptionKeys.PreviousPasswords(j.Encryption)];
            }
            foreach (var a in accounts)
                if (network.Password(a.Id) is { } p) secrets.NetworkAccounts[a.Id] = p;
            file.Secrets = SealedSecrets.Seal(JsonSerializer.Serialize(secrets, Json.Options), req.FilePassword!);
        }
        log.LogInformation("{Count} jobs exported{Passwords}", jobs.Count, req.IncludePasswords ? " with their passwords" : "");
        return new JobExportResponse { Content = JsonSerializer.Serialize(file, Json.Indented), Jobs = jobs.Count };
    }

    private static void AddCredential(ExportSecrets secrets, string key, JobEndpoint e)
    {
        if (e.Credential is not { } c || e.IsNetwork && !string.IsNullOrEmpty(e.Account)) return;
        var x = new ExportCredential
        {
            Password = c.ProtectedPassword is { } p ? CredentialProtector.Unprotect(p) : null,
            PrivateKey = c.ProtectedPrivateKey is { } k ? CredentialProtector.Unprotect(k) : null,
            Host = PathUtil.HostOf(e.Path),
        };
        if (x.Password != null || x.PrivateKey != null) secrets.Endpoints[key] = x;
    }

    public JobImportResponse Import(JobImportRequest req, string? lang)
    {
        JobExportFile file;
        try
        {
            file = JsonSerializer.Deserialize<JobExportFile>(req.Content, Json.Options) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ServiceException(Loc.Tl(lang, "err.import.format"));
        }
        if (file.Format != JobExportFile.FormatName || file.Jobs.Count == 0) throw new ServiceException(Loc.Tl(lang, "err.import.format"));
        if (file.Version > JobExportFile.CurrentVersion) throw new ServiceException(Loc.Fl(lang, "err.import.version", file.AppVersion ?? "?"));

        ExportSecrets? secrets = null;
        if (file.Secrets != null && !string.IsNullOrEmpty(req.FilePassword))
        {
            var text = file.Secrets.Open(req.FilePassword) ?? throw new ServiceException(Loc.Tl(lang, "err.import.password"));
            secrets = JsonSerializer.Deserialize<ExportSecrets>(text, Json.Options);
        }

        var response = new JobImportResponse
        {
            HasPasswords = file.Secrets != null,
            PasswordsImported = secrets != null,
            Computer = file.Computer,
            ExportedUtc = file.ExportedUtc,
        };
        var names = store.All().Select(j => j.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var m365Accounts = m365.List().Select(a => a.Id).ToHashSet();
        var accountMap = new Dictionary<string, string>();

        var current = store.All();
        foreach (var imported in file.Jobs)
        {
            var job = Json.Clone(imported);
            var oldId = job.Id;
            var existing = req.Apply ? current.FirstOrDefault(j => j.Name.Equals(job.Name, StringComparison.CurrentCultureIgnoreCase)) : null;
            job.Id = existing?.Id ?? Guid.NewGuid();
            if (!req.Apply)
            {
                job.Enabled = false;
                var name = job.Name;
                for (var n = 2; names.Contains(name); n++) name = $"{job.Name} ({n})";
                job.Name = name;
                names.Add(name);
            }
            var item = new JobImportItem
            {
                Updated = existing != null,
                Id = job.Id,
                Name = job.Name,
                Source = job.SourceSummary,
                Destination = job.DestinationSummary,
                ScriptBefore = NullIfBlank(job.Scripts.Before),
                ScriptAfter = NullIfBlank(job.Scripts.After),
            };

            void Endpoint(JobEndpoint e, string key, JobEndpoint? stored)
            {
                if (e.IsNetwork && !string.IsNullOrEmpty(e.Account))
                {
                    var account = file.NetworkAccounts.FirstOrDefault(a => a.Id == e.Account);
                    if (account == null)
                    {
                        e.Account = null;
                        item.ToDo.Add(Loc.Fl(lang, "import.todo.account", e.Label));
                        return;
                    }
                    var password = secrets?.NetworkAccounts.GetValueOrDefault(account.Id);
                    if (password == null) item.ToDo.Add(Loc.Fl(lang, "import.todo.netpassword", account.Label));
                    if (!req.Preview)
                    {
                        if (!accountMap.TryGetValue(account.Id, out var id)) accountMap[account.Id] = id = network.Adopt(account, password, req.Apply);
                        e.Account = id;
                    }
                    e.Credential = null;
                    return;
                }
                if (e.IsM365 && !string.IsNullOrEmpty(e.Account) && !m365Accounts.Contains(e.Account))
                    item.ToDo.Add(Loc.Fl(lang, "import.todo.m365", e.Label));
                if (e.Credential is not { } c) return;
                c.Password = c.PrivateKey = null;
                c.ProtectedPassword = c.ProtectedPrivateKey = null;
                c.HasPassword = c.HasPrivateKey = false;
                var secret = secrets?.Endpoints.GetValueOrDefault(key);
                // Sealed for another machine than the one the job now points to: not sent there.
                if (secret?.Host is { } host && !string.Equals(host, PathUtil.HostOf(e.Path), StringComparison.OrdinalIgnoreCase))
                {
                    log.LogWarning("Import: the password for {Host} is not used for {Path}, which points elsewhere.", host, e.Path);
                    secret = null;
                }
                if (secret?.Password is { } p) c.ProtectedPassword = CredentialProtector.Protect(p);
                if (secret?.PrivateKey is { } k) c.ProtectedPrivateKey = CredentialProtector.Protect(k);
                // Applied again without passwords: what this computer already has for the same user stays.
                if (secret == null && stored?.Credential is { } had && string.Equals(had.UserName, c.UserName, StringComparison.OrdinalIgnoreCase))
                {
                    c.ProtectedPassword = had.ProtectedPassword;
                    c.ProtectedPrivateKey = had.ProtectedPrivateKey;
                }
                if (c.ProtectedPassword == null && c.ProtectedPrivateKey == null && e.IsRemote)
                    item.ToDo.Add(Loc.Fl(lang, "import.todo.password", c.UserName, e.Label));
            }
            for (var i = 0; i < job.Sources.Count; i++) Endpoint(job.Sources[i], ExportSecrets.EndpointKey(oldId, true, i), JobExecutor.StoredSource(existing, job.Sources[i], i));
            for (var i = 0; i < job.Destinations.Count; i++) Endpoint(job.Destinations[i], ExportSecrets.EndpointKey(oldId, false, i), JobExecutor.StoredDestination(existing, job.Destinations[i], i));

            if (job.Encryption is { } enc)
            {
                var passwords = secrets?.Encryption.GetValueOrDefault(oldId.ToString("N")) ?? [];
                // Applied again without passwords: the job keeps its own (and those it had before).
                if (passwords.Count == 0 && existing?.Encryption is { ProtectedPassword: not null } own)
                    passwords = [CredentialProtector.Unprotect(own.ProtectedPassword), .. EncryptionKeys.PreviousPasswords(own)];
                else if (passwords.Count > 0 && existing?.Encryption is { ProtectedPassword: not null } replaced)
                    // A new password in the file: the files written with the old ones must stay readable.
                    passwords = [.. passwords, .. new[] { CredentialProtector.Unprotect(replaced.ProtectedPassword) }.Concat(EncryptionKeys.PreviousPasswords(replaced)).Where(p => !passwords.Contains(p))];
                enc.Password = null;
                enc.HasPassword = false;
                enc.ProtectedPassword = passwords.Count > 0 ? CredentialProtector.Protect(passwords[0]) : null;
                if (enc.ProtectedPassword != null && (enc.Salt == null || enc.Rounds < 1000))
                {
                    enc.Salt = Convert.ToBase64String(AgsCopy.Core.Sync.CryptKey.NewSalt());
                    enc.Rounds = AgsCopy.Core.Sync.CryptKey.Iterations;
                }
                // A file cannot weaken the key new backups get: files written before keep their rounds in their header.
                if (enc.Rounds is < AgsCopy.Core.Sync.CryptKey.Iterations or > AgsCopy.Core.Sync.CryptKey.MaxRounds)
                    enc.Rounds = AgsCopy.Core.Sync.CryptKey.Iterations;
                enc.Previous = passwords.Skip(1).Select(p => new EncryptionKeyRecord { ProtectedPassword = CredentialProtector.Protect(p), RetiredUtc = DateTime.UtcNow }).ToList();
                if (enc.ProtectedPassword == null && job.Options.Encrypt) item.ToDo.Add(Loc.Tl(lang, "import.todo.encrypt"));
            }

            if (!req.Preview)
            {
                if (req.Apply) store.Put(job);
                else store.Add(job);
                try
                {
                    foreach (var error in JobValidator.Validate(network.Apply(job, lang), lang).Concat(m365.Check(job, lang)))
                        if (!item.ToDo.Contains(error)) item.ToDo.Add(error);
                }
                catch (ServiceException e)
                {
                    item.ToDo.Add(e.Message);
                }
            }
            response.Jobs.Add(item);
        }
        if (!req.Preview) log.LogInformation("{Count} jobs imported from {Computer}{Passwords}", response.Jobs.Count, file.Computer, secrets != null ? " with their passwords" : "");
        return response;
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
