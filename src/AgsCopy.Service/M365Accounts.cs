using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Addons;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;
using AgsCopy.Core.Sync;
using Microsoft.Identity.Client;

namespace AgsCopy.Service;

/// <summary>
/// Microsoft 365 accounts in %ProgramData%\AGS-Copy\m365-accounts.json, shared by the jobs that use them.
/// <para>
/// User accounts: a person signs in from the GUI, which hands the MSAL token cache to the service; the
/// service keeps it DPAPI-encrypted and gets its access tokens silently, saving the refresh token MSAL
/// rotates. The refresh token lasts 90 days from its last use: it ends sooner when the password changes, an
/// administrator revokes the sessions or a Conditional Access policy says so. Then the account is marked
/// to sign in again, runs fail saying so, and one sign-in from the GUI brings back every job using it.
/// </para>
/// <para>App accounts: the app's certificate in LocalMachine\My, nothing that expires but the certificate.</para>
/// </summary>
public sealed class M365Accounts
{
    private readonly object _lock = new();
    private readonly List<M365Account> _accounts;
    private readonly ConcurrentDictionary<string, TokenSource> _sources = new();
    private readonly ILogger<M365Accounts> _log;

    public M365Accounts(ILogger<M365Accounts> log)
    {
        _log = log;
        _accounts = Load();
    }

    /// <summary>The accounts as clients may see them: no token cache.</summary>
    public List<M365Account> List()
    {
        lock (_lock) return _accounts.Select(Sanitize).ToList();
    }

    private static M365Account Sanitize(M365Account a)
    {
        var copy = Json.Clone(a);
        copy.ProtectedCache = null;
        return copy;
    }

    private M365Account Find(string? id, string? lang)
    {
        lock (_lock)
            return _accounts.FirstOrDefault(a => a.Id == id) is { } a ? Json.Clone(a) : throw new ServiceException(Loc.Tl(lang, "err.m365.noaccount"));
    }

    /// <summary>
    /// Adds an account, or takes the new sign-in of one already there (same tenant, app and person or
    /// certificate), which keeps its id and so its jobs. Checked by getting a token before it is kept.
    /// </summary>
    public M365Account Save(M365SaveRequest req, IEnumerable<CopyJob> jobs, string? lang)
    {
        var a = req.Account;
        a.TenantId = a.TenantId.Trim();
        a.ClientId = a.ClientId.Trim();
        if (a.TenantId.Length == 0 || a.ClientId.Length == 0) throw new ServiceException(Loc.Tl(lang, "err.m365.app"));
        var account = new M365Account { Kind = a.Kind, TenantId = a.TenantId, ClientId = a.ClientId, ReadOnly = a.ReadOnly };
        if (a.Kind == M365AccessKind.User)
        {
            if (string.IsNullOrEmpty(req.TokenCache) || string.IsNullOrEmpty(a.HomeAccountId)) throw new ServiceException(Loc.Tl(lang, "err.m365.nocache"));
            account.UserName = a.UserName;
            account.HomeAccountId = a.HomeAccountId;
            account.ProtectedCache = CredentialProtector.Protect(req.TokenCache);
        }
        else
        {
            account.CertificateThumbprint = Thumbprint(a.CertificateThumbprint);
            if (account.CertificateThumbprint.Length == 0) throw new ServiceException(Loc.Tl(lang, "err.m365.nocert"));
            Certificate(account.CertificateThumbprint, lang);
        }

        lock (_lock)
        {
            var same = _accounts.FirstOrDefault(x => x.Kind == account.Kind
                && x.TenantId.Equals(account.TenantId, StringComparison.OrdinalIgnoreCase)
                && x.ClientId.Equals(account.ClientId, StringComparison.OrdinalIgnoreCase)
                && (account.Kind == M365AccessKind.User ? x.HomeAccountId == account.HomeAccountId : x.CertificateThumbprint == account.CertificateThumbprint));
            account.Id = same?.Id ?? Guid.NewGuid().ToString("N");
        }
        // An account its jobs write with cannot become read-only under them.
        if (account.ReadOnly && WritingJobs(account.Id, jobs) is { Count: > 0 } writers)
            throw new ServiceException(Loc.Fl(lang, "err.m365.readonly.inuse", string.Join(", ", writers)));

        // A token first: an account that cannot get one is not kept.
        var source = TokenSource.For(account, this, lang);
        source.Get(CancellationToken.None).GetAwaiter().GetResult();
        account.LastUsedUtc = DateTime.UtcNow;
        lock (_lock)
        {
            // The token above may have rotated the cache: keep what MSAL holds now.
            if (source is UserSource u && u.Latest is { } latest) account.ProtectedCache = latest;
            _accounts.RemoveAll(x => x.Id == account.Id);
            _accounts.Add(account);
            Persist();
        }
        _sources[account.Id] = source;
        _log.LogInformation("Microsoft 365 account {Label} ({Kind}) saved", account.Label, account.Kind);
        return Sanitize(account);
    }

    /// <summary>Jobs with a destination written with this account.</summary>
    private static List<string> WritingJobs(string id, IEnumerable<CopyJob> jobs) =>
        jobs.Where(j => j.Destinations.Any(e => e.IsM365 && e.Account == id)).Select(j => j.Name).ToList();

    /// <summary>Problems of a job being saved: a destination with a read-only account, or with none the service has.</summary>
    public List<string> Check(CopyJob job, string? lang)
    {
        var errors = new List<string>();
        foreach (var e in job.Sources.Concat(job.Destinations).Where(e => e.IsM365))
        {
            M365Account a;
            lock (_lock)
            {
                if (_accounts.FirstOrDefault(x => x.Id == e.Account) is not { } found)
                {
                    errors.Add(Loc.Fl(lang, "err.m365.noaccount"));
                    continue;
                }
                a = found;
            }
            if (a.ReadOnly && job.Destinations.Contains(e)) errors.Add(Loc.Fl(lang, "err.m365.readonly", a.Label));
        }
        return errors.Distinct().ToList();
    }

    public void Delete(string id, IEnumerable<CopyJob> jobs, string? lang)
    {
        var users = jobs.Where(j => j.Sources.Concat(j.Destinations).Any(e => e.IsM365 && e.Account == id)).Select(j => j.Name).ToList();
        if (users.Count > 0) throw new ServiceException(Loc.Fl(lang, "err.m365.inuse", string.Join(", ", users)));
        lock (_lock)
        {
            if (_accounts.RemoveAll(a => a.Id == id) > 0) Persist();
        }
        _sources.TryRemove(id, out _);
    }

    /// <summary>Graph with the account's tokens; read-only (GET only) unless it writes a destination.</summary>
    public GraphApi Api(string? accountId, string? lang, bool readOnly = true)
    {
        var account = Find(accountId, lang);
        if (account.NeedsSignIn) throw new ServiceException(Loc.Fl(lang, "err.m365.signin", account.Label));
        var source = _sources.GetOrAdd(account.Id, _ => TokenSource.For(account, this, lang));
        return new GraphApi(source.Get, readOnly);
    }

    /// <summary>
    /// A source (or a backup to restore from, or a folder to list): read-only twice over, a store with no
    /// call that writes over a connection that sends nothing but GET.
    /// </summary>
    /// <param name="line">The run's patience with a line that drops; none for browsing and checks.</param>
    public GraphSource OpenSource(JobEndpoint endpoint, string? lang, LinePolicy? line = null)
    {
        var location = M365Location.TryParse(endpoint.Path) ?? throw new ServiceException(Loc.Tl(lang, "val.m365"));
        var api = Api(endpoint.Account, lang);
        if (line != null) api.Line = line;
        return new GraphSource(new GraphDrive(api, location.DriveId), location, endpoint.Label);
    }

    /// <summary>A destination of the copy engine: the only store that writes. Never with a read-only account.</summary>
    public GraphStore OpenTarget(JobEndpoint endpoint, string? lang, LinePolicy? line = null)
    {
        var location = M365Location.TryParse(endpoint.Path) ?? throw new ServiceException(Loc.Tl(lang, "val.m365"));
        if (Find(endpoint.Account, lang) is { ReadOnly: true } a) throw new ServiceException(Loc.Fl(lang, "err.m365.readonly", a.Label));
        var api = Api(endpoint.Account, lang, readOnly: false);
        if (line != null) api.Line = line;
        return new GraphStore(new GraphDrive(api, location.DriveId), location, endpoint.Label, AppPaths.TempDir);
    }

    public M365BrowseResult Browse(M365BrowseRequest req, string? lang)
    {
        try
        {
            var account = Find(req.AccountId, lang);
            return new M365BrowseResult { Ok = true, Items = M365.Browse(Api(req.AccountId, lang), account.Kind, req.Node, req.Search, lang) };
        }
        catch (Exception e) when (e is ServiceException or IOException or UnauthorizedAccessException or MsalException)
        {
            return new M365BrowseResult { Message = e.Message };
        }
    }

    /// <summary>"Check access": the folder can be read, and for a destination written (a file written and deleted).</summary>
    /// <summary>An Azure VM: reachable, its disks managed ones, and the app's role on the resource group enough.</summary>
    public PathTestResult TestAzureVm(IVmAddon addon, PathTestRequest req, string? lang)
    {
        try
        {
            var location = AzureVmLocation.TryParse(req.Endpoint.Path) ?? throw new ServiceException(Loc.Tl(lang, "val.source"));
            var vm = addon.Check(location, ArmToken(req.Endpoint.Account, lang));
            if (vm.MissingActions.Count > 0)
                return new PathTestResult { Message = Loc.Fl(lang, "test.azvm.role", location.ResourceGroup, string.Join(", ", vm.MissingActions)) };
            var disks = string.Join(", ", vm.Disks.Select(d => $"{d.Name} {Fmt.Bytes(d.SizeBytes, Loc.CultureOf(lang))}"));
            return new PathTestResult { Ok = true, Message = Loc.Fl(lang, "test.azvm.ok", vm.VmName, vm.Disks.Count, disks) };
        }
        catch (UnauthorizedAccessException e)
        {
            return new PathTestResult { Message = Loc.Fl(lang, "test.m365.denied", e.Message) };
        }
        catch (Exception e) when (e is ServiceException or MsalException || SyncEngine.IsIo(e))
        {
            return new PathTestResult { Message = e.Message };
        }
    }

    public PathTestResult Test(PathTestRequest req, string? lang)
    {
        try
        {
            // A source is only read: the write check is for destinations alone.
            using var store = OpenSource(req.Endpoint, lang);
            var location = M365Location.TryParse(req.Endpoint.Path)!;
            if (!store.Exists())
                return req.IsDestination
                    ? new PathTestResult { Ok = true, Message = Loc.Tl(lang, "test.willcreate") }
                    : new PathTestResult { Message = Loc.Tl(lang, "test.notfound") };
            store.List("");
            if (req.IsDestination)
            {
                var probe = $".agscopy-{Guid.NewGuid():N}.tmp";
                var drive = new GraphDrive(Api(req.Endpoint.Account, lang, readOnly: false), location.DriveId);
                drive.Upload(location.Resolve(probe), new MemoryStream([0]), null);
                drive.Delete(location.Resolve(probe));
            }
            return new PathTestResult { Ok = true, Message = Loc.Tl(lang, req.IsDestination ? "test.ok.write" : "test.ok.read") };
        }
        catch (UnauthorizedAccessException e)
        {
            return new PathTestResult { Message = Loc.Fl(lang, "test.m365.denied", e.Message) };
        }
        catch (Exception e) when (e is ServiceException or MsalException || SyncEngine.IsIo(e))
        {
            return new PathTestResult { Message = e.Message };
        }
    }

    public PathListResult ListPath(PathListRequest req, int max, string? lang)
    {
        try
        {
            using var store = OpenSource(req.Endpoint, lang);
            var rel = req.Relative.Replace('\\', '/').Trim('/');
            if (rel.Split('/').Any(p => p is "." or "..")) return new PathListResult { Message = Loc.Tl(lang, "test.notfound") };
            IReadOnlyList<SyncEntry> entries;
            try
            {
                entries = store.List(rel);
            }
            catch (DirectoryNotFoundException)
            {
                return new PathListResult { Ok = true, Message = Loc.Tl(lang, "test.notfound") };
            }
            return new PathListResult
            {
                Ok = true,
                Exists = true,
                Total = entries.Count,
                Entries = entries.Take(max).Select(e => new PathEntry { Name = e.Name, IsDirectory = e.IsDirectory, Size = e.Size, ModifiedUtc = e.ModifiedUtc }).ToList(),
            };
        }
        catch (Exception e) when (e is ServiceException or MsalException || SyncEngine.IsIo(e))
        {
            return new PathListResult { Message = e.Message };
        }
    }

    private static string Thumbprint(string? t) => new((t ?? "").Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>The app's certificate with its private key: the service's store first, then the user's (portable build).</summary>
    private static X509Certificate2 Certificate(string thumbprint, string? lang)
    {
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            foreach (var c in store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false))
                if (c.HasPrivateKey) return c;
        }
        throw new ServiceException(Loc.Fl(lang, "err.m365.cert", thumbprint));
    }

    /// <summary>A refreshed token cache from MSAL: kept for the next run and the next start of the service.</summary>
    private void Remember(string id, string protectedCache)
    {
        lock (_lock)
        {
            if (_accounts.FirstOrDefault(a => a.Id == id) is not { } a) return;
            a.ProtectedCache = protectedCache;
            a.LastUsedUtc = DateTime.UtcNow;
            Persist();
        }
    }

    /// <summary>The account can no longer get tokens: shown in the GUI until someone signs in again.</summary>
    private void Fail(string id, string message, bool needsSignIn)
    {
        lock (_lock)
        {
            if (_accounts.FirstOrDefault(a => a.Id == id) is not { } a) return;
            a.LastError = message;
            a.NeedsSignIn |= needsSignIn;
            Persist();
        }
        if (needsSignIn) _sources.TryRemove(id, out _);
        _log.LogWarning("Microsoft 365 account {Id}: {Message}", id, message);
    }

    private List<M365Account> Load()
    {
        try
        {
            if (File.Exists(AppPaths.M365AccountsFile))
                return JsonSerializer.Deserialize<List<M365Account>>(File.ReadAllText(AppPaths.M365AccountsFile), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _log.LogError(e, "Cannot read {File}", AppPaths.M365AccountsFile);
            File.Copy(AppPaths.M365AccountsFile, AppPaths.M365AccountsFile + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true);
        }
        return [];
    }

    private void Persist() => DataDirectory.WriteAtomic(AppPaths.M365AccountsFile, JsonSerializer.Serialize(_accounts, Json.Indented));

    /// <summary>Access tokens of one account, cached and renewed by MSAL.</summary>
    private abstract class TokenSource
    {
        public abstract Task<string> Get(CancellationToken ct);

        public static TokenSource For(M365Account a, M365Accounts owner, string? lang) => a.Kind == M365AccessKind.User
            ? new UserSource(a, owner, lang)
            : new AppSource(a, owner, lang);
    }

    private sealed class UserSource : TokenSource
    {
        private readonly M365Account _account;
        private readonly M365Accounts _owner;
        private readonly string? _lang;
        private readonly IPublicClientApplication _app;
        private bool _loaded;

        /// <summary>The cache as MSAL last changed it, encrypted.</summary>
        public string? Latest { get; private set; }

        public UserSource(M365Account account, M365Accounts owner, string? lang)
        {
            _account = account;
            _owner = owner;
            _lang = lang;
            _app = M365.PublicClient(account.TenantId, account.ClientId);
            // Read once: from then on MSAL keeps it in memory, and hands back what it changes.
            _app.UserTokenCache.SetBeforeAccess(args =>
            {
                if (_loaded || account.ProtectedCache == null) return;
                args.TokenCache.DeserializeMsalV3(Convert.FromBase64String(CredentialProtector.Unprotect(account.ProtectedCache)));
                _loaded = true;
            });
            _app.UserTokenCache.SetAfterAccess(args =>
            {
                if (!args.HasStateChanged) return;
                Latest = CredentialProtector.Protect(Convert.ToBase64String(args.TokenCache.SerializeMsalV3()));
                _owner.Remember(_account.Id, Latest);
            });
        }

        public override async Task<string> Get(CancellationToken ct)
        {
            var accounts = await _app.GetAccountsAsync();
            var user = accounts.FirstOrDefault(a => a.HomeAccountId?.Identifier == _account.HomeAccountId) ?? accounts.FirstOrDefault();
            try
            {
                if (user == null) throw new MsalUiRequiredException(MsalError.NoAccountForLoginHint, "No account in the token cache");
                return (await _app.AcquireTokenSilent(M365.UserScopes(_account.ReadOnly), user).ExecuteAsync(ct)).AccessToken;
            }
            catch (MsalUiRequiredException e)
            {
                _owner.Fail(_account.Id, e.Message, needsSignIn: true);
                throw new ServiceException(Loc.Fl(_lang, "err.m365.signin", _account.Label));
            }
            catch (MsalException e)
            {
                // Network or a passing failure of Entra: the copy engine retries what it can.
                throw new IOException(e.Message, e);
            }
        }
    }

    /// <summary>
    /// Azure Resource Manager with an app account's certificate: the same app registration, given a role on the
    /// VM's resource group. Only app accounts: a backup runs at night, with nobody to sign in.
    /// </summary>
    public Func<CancellationToken, Task<string>> ArmToken(string? accountId, string? lang)
    {
        var account = Find(accountId, lang);
        if (account.Kind != M365AccessKind.App) throw new ServiceException(Loc.Fl(lang, "err.azvm.appaccount", account.Label));
        var source = _sources.GetOrAdd(account.Id + "|arm", _ => new AppSource(account, this, lang, [ArmScope]));
        return source.Get;
    }

    /// <summary>Azure Resource Manager, for VM backups.</summary>
    public const string ArmScope = "https://management.azure.com/.default";

    private sealed class AppSource(M365Account account, M365Accounts owner, string? lang, string[]? scopes = null) : TokenSource
    {
        private readonly Lazy<IConfidentialClientApplication> _app =
            new(() => M365.AppClient(account.TenantId, account.ClientId, Certificate(account.CertificateThumbprint ?? "", lang)));

        public override async Task<string> Get(CancellationToken ct)
        {
            try
            {
                return (await _app.Value.AcquireTokenForClient(scopes ?? M365.AppScopes).ExecuteAsync(ct)).AccessToken;
            }
            catch (MsalServiceException e) when (e.StatusCode is >= 400 and < 500)
            {
                // A certificate the app does not know, consent missing: nothing a retry changes.
                owner.Fail(account.Id, e.Message, needsSignIn: false);
                throw new ServiceException(Loc.Fl(lang, "err.m365.app.token", account.Label, e.Message));
            }
            catch (MsalException e)
            {
                throw new IOException(e.Message, e);
            }
        }
    }
}
