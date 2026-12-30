using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Service;

/// <summary>
/// Accounts for Windows shares in %ProgramData%\AGS-Copy\network-accounts.json, chosen by the jobs' network
/// folders: a password changed here serves every job. The jobs keep only the account's id; the service puts
/// the user and password back (<see cref="Apply(CopyJob, string?)"/>) when it connects, so the rest of the
/// copy works with credentials as before.
/// </summary>
public sealed class NetworkAccounts
{
    private readonly object _lock = new();
    private readonly List<NetworkAccount> _accounts;
    private readonly ILogger<NetworkAccounts> _log;

    public NetworkAccounts(ILogger<NetworkAccounts> log)
    {
        _log = log;
        _accounts = Load();
    }

    /// <summary>The accounts as clients may see them: no password, and where each is used.</summary>
    public List<NetworkAccount> List(IEnumerable<CopyJob> jobs)
    {
        var all = jobs.ToList();
        lock (_lock)
            return _accounts.Select(a =>
            {
                var copy = Json.Clone(a);
                copy.HasPassword = a.ProtectedPassword != null;
                copy.ProtectedPassword = null;
                var users = all.Where(j => Folders(j, a.Id).Any()).ToList();
                copy.Jobs = users.Select(j => j.Name).ToList();
                copy.Folders = users.Sum(j => Folders(j, a.Id).Count());
                return copy;
            }).OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static IEnumerable<JobEndpoint> Folders(CopyJob job, string id) =>
        job.Sources.Concat(job.Destinations).Where(e => e.IsNetwork && e.Account == id);

    /// <summary>Adds an account, or changes one: a password left empty keeps the stored one.</summary>
    public NetworkAccount Save(NetworkAccountSave req, IEnumerable<CopyJob> jobs, string? lang)
    {
        var a = req.Account;
        var user = a.UserName.Trim();
        if (user.Length == 0) throw new ServiceException(Loc.Tl(lang, "err.net.user"));
        string id;
        lock (_lock)
        {
            var existing = string.IsNullOrEmpty(a.Id) ? null : _accounts.FirstOrDefault(x => x.Id == a.Id) ?? throw new ServiceException(Loc.Tl(lang, "err.net.noaccount"));
            var account = new NetworkAccount
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = a.Name.Trim(),
                UserName = user,
                ProtectedPassword = existing?.ProtectedPassword,
                ChangedUtc = existing?.ChangedUtc ?? DateTime.UtcNow,
            };
            if (!string.IsNullOrEmpty(req.Password))
            {
                account.ProtectedPassword = CredentialProtector.Protect(req.Password);
                account.ChangedUtc = DateTime.UtcNow;
            }
            // Another user means another password: the old one is never kept for it.
            else if (existing != null && !existing.UserName.Equals(user, StringComparison.OrdinalIgnoreCase) || account.ProtectedPassword == null)
                throw new ServiceException(Loc.Fl(lang, "err.password", user));
            if (_accounts.Any(x => x.Id != account.Id && x.Name.Length > 0 && x.Name.Equals(account.Name, StringComparison.CurrentCultureIgnoreCase)))
                throw new ServiceException(Loc.Fl(lang, "err.net.name", account.Name));
            _accounts.RemoveAll(x => x.Id == account.Id);
            _accounts.Add(account);
            Persist();
            id = account.Id;
            _log.LogInformation("Network account {Label} saved{Password}", account.Label, string.IsNullOrEmpty(req.Password) ? "" : " with a new password");
        }
        return List(jobs).First(x => x.Id == id);
    }

    /// <summary>The accounts as they are (passwords encrypted), for an export.</summary>
    public List<NetworkAccount> Stored()
    {
        lock (_lock) return _accounts.Select(Json.Clone).ToList();
    }

    /// <summary>The plain password of an account, for an export that includes passwords.</summary>
    public string? Password(string id)
    {
        lock (_lock)
            return _accounts.FirstOrDefault(a => a.Id == id)?.ProtectedPassword is { } p ? CredentialProtector.Unprotect(p) : null;
    }

    /// <summary>
    /// An account of an imported job: the same one when it is already here (same id, or same name and user), given
    /// the imported password if it had none; otherwise a new one, without password when none came with the file.
    /// </summary>
    public string Adopt(NetworkAccount imported, string? password, bool replacePassword = false)
    {
        lock (_lock)
        {
            var same = _accounts.FirstOrDefault(a => a.Id == imported.Id)
                ?? _accounts.FirstOrDefault(a => a.UserName.Equals(imported.UserName, StringComparison.OrdinalIgnoreCase)
                    && a.Name.Equals(imported.Name, StringComparison.CurrentCultureIgnoreCase));
            if (same != null)
            {
                if (!string.IsNullOrEmpty(password) && (same.ProtectedPassword == null
                    || replacePassword && CredentialProtector.Unprotect(same.ProtectedPassword) != password))
                {
                    same.ProtectedPassword = CredentialProtector.Protect(password);
                    same.ChangedUtc = DateTime.UtcNow;
                    Persist();
                }
                return same.Id;
            }
            var name = imported.Name;
            for (var n = 2; name.Length > 0 && _accounts.Any(a => a.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)); n++)
                name = $"{imported.Name} ({n})";
            var account = new NetworkAccount
            {
                Id = _accounts.Any(a => a.Id == imported.Id) || string.IsNullOrEmpty(imported.Id) ? Guid.NewGuid().ToString("N") : imported.Id,
                Name = name,
                UserName = imported.UserName,
                ProtectedPassword = string.IsNullOrEmpty(password) ? null : CredentialProtector.Protect(password),
                ChangedUtc = DateTime.UtcNow,
            };
            _accounts.Add(account);
            Persist();
            _log.LogInformation("Network account {Label} imported{Password}", account.Label, account.ProtectedPassword == null ? " without password" : "");
            return account.Id;
        }
    }

    public void Delete(string id, IEnumerable<CopyJob> jobs, string? lang)
    {
        var users = jobs.Where(j => Folders(j, id).Any()).Select(j => j.Name).ToList();
        if (users.Count > 0) throw new ServiceException(Loc.Fl(lang, "err.net.inuse", string.Join(", ", users)));
        lock (_lock)
            if (_accounts.RemoveAll(a => a.Id == id) > 0) Persist();
    }

    /// <summary>Connects each share whose folders use the account, with its stored password.</summary>
    public NetworkAccountTest Test(string id, IEnumerable<CopyJob> jobs, string? lang)
    {
        var account = Find(id, lang);
        var password = CredentialProtector.Unprotect(account.ProtectedPassword!);
        var shares = jobs.SelectMany(j => Folders(j, id)).Select(e => PathUtil.ShareRoot(e.Path)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new NetworkAccountTest();
        if (shares.Count == 0) result.Lines.Add(new NetworkAccountTestLine { Message = Loc.Tl(lang, "net.test.unused") });
        foreach (var share in shares)
        {
            try
            {
                using var lease = NetworkShare.Connect(share, account.UserName, password);
                var ok = Directory.Exists(share);
                result.Lines.Add(new NetworkAccountTestLine { Share = share, Ok = ok, Message = Loc.Tl(lang, ok ? "net.test.ok" : "test.notfound") });
            }
            catch (Exception e) when (e is NetworkShareException or IOException or UnauthorizedAccessException)
            {
                result.Lines.Add(new NetworkAccountTestLine { Share = share, Message = e.Message });
            }
        }
        return result;
    }

    private NetworkAccount Find(string? id, string? lang)
    {
        lock (_lock)
            return _accounts.FirstOrDefault(a => a.Id == id) is { } a ? Json.Clone(a) : throw new ServiceException(Loc.Tl(lang, "err.net.noaccount"));
    }

    /// <summary>A copy of the job whose network folders with an account carry its user and encrypted password.</summary>
    public CopyJob Apply(CopyJob job, string? lang)
    {
        if (!job.Sources.Concat(job.Destinations).Any(Uses)) return job;
        var copy = Json.Clone(job);
        foreach (var e in copy.Sources.Concat(copy.Destinations).Where(Uses)) Fill(e, lang);
        return copy;
    }

    /// <inheritdoc cref="Apply(CopyJob, string?)"/>
    public JobEndpoint Apply(JobEndpoint e, string? lang)
    {
        if (!Uses(e)) return e;
        var copy = Json.Clone(e);
        Fill(copy, lang);
        return copy;
    }

    private static bool Uses(JobEndpoint e) => e.IsNetwork && !string.IsNullOrEmpty(e.Account);

    private void Fill(JobEndpoint e, string? lang)
    {
        var a = Find(e.Account, lang);
        e.Credential = new StoredCredential { UserName = a.UserName, ProtectedPassword = a.ProtectedPassword, HasPassword = true };
    }

    /// <summary>
    /// Once, from a version before network accounts: the user and password typed in each network folder become
    /// accounts, one per user and password (a user with two passwords gets two, "user (2)"), and the folders
    /// point to them. The jobs file is kept as it was next to it.
    /// </summary>
    public int Migrate(JobStore store)
    {
        var moved = 0;
        store.Rewrite(jobs =>
        {
            var plain = new Dictionary<string, string>();
            lock (_lock)
            {
                foreach (var e in jobs.SelectMany(j => j.Sources.Concat(j.Destinations)))
                {
                    if (!e.IsNetwork || !e.HasCredential || !string.IsNullOrEmpty(e.Account) || e.Credential!.ProtectedPassword is not { } protectedPassword) continue;
                    string password;
                    try
                    {
                        password = CredentialProtector.Unprotect(protectedPassword);
                    }
                    catch (Exception x)
                    {
                        _log.LogWarning(x, "Stored password of {Path} cannot be read: left in the job", e.Path);
                        continue;
                    }
                    var user = e.Credential.UserName.Trim();
                    var account = _accounts.FirstOrDefault(a => a.UserName.Equals(user, StringComparison.OrdinalIgnoreCase)
                        && Password(a, plain) == password);
                    if (account == null)
                    {
                        var same = _accounts.Count(a => a.UserName.Equals(user, StringComparison.OrdinalIgnoreCase));
                        account = new NetworkAccount
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            Name = same == 0 ? "" : $"{user} ({same + 1})",
                            UserName = user,
                            ProtectedPassword = protectedPassword,
                            ChangedUtc = DateTime.UtcNow,
                        };
                        _accounts.Add(account);
                        plain[account.Id] = password;
                    }
                    e.Account = account.Id;
                    e.Credential = null;
                    moved++;
                }
                // The accounts first: jobs pointing to accounts that were never written would lose their passwords.
                if (moved > 0) Persist();
            }
            return moved > 0;
        }, ".pre-network-accounts");
        if (moved > 0) _log.LogInformation("{Count} network folders now use network accounts", moved);
        return moved;
    }

    private static string? Password(NetworkAccount a, Dictionary<string, string> plain)
    {
        if (plain.TryGetValue(a.Id, out var p)) return p;
        try
        {
            return plain[a.Id] = CredentialProtector.Unprotect(a.ProtectedPassword!);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private List<NetworkAccount> Load()
    {
        try
        {
            if (File.Exists(AppPaths.NetworkAccountsFile))
                return JsonSerializer.Deserialize<List<NetworkAccount>>(File.ReadAllText(AppPaths.NetworkAccountsFile), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _log.LogError(e, "Cannot read {File}", AppPaths.NetworkAccountsFile);
            File.Copy(AppPaths.NetworkAccountsFile, AppPaths.NetworkAccountsFile + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true);
        }
        return [];
    }

    private void Persist()
    {
        foreach (var a in _accounts)
        {
            a.Jobs = [];
            a.Folders = 0;
        }
        DataDirectory.WriteAtomic(AppPaths.NetworkAccountsFile, JsonSerializer.Serialize(_accounts, Json.Indented));
    }
}
