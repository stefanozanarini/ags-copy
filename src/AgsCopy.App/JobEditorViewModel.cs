using System.Collections.ObjectModel;
using System.Globalization;
using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;

namespace AgsCopy.App;

/// <summary>A row of the folder preview shown after a successful access check.</summary>
public sealed record ListingItem(string Glyph, string Name, string Detail);

/// <summary>One side of the copy: path and, for network paths, the account to use.</summary>
public sealed class EndpointViewModel : ObservableObject
{
    private string? _mappedUnc;
    private string _listingMore = "";
    private string _path;
    private string _userName;
    private string _testResult = "";
    private bool? _testOk;
    private string? _hostKey;
    private string? _privateKey;
    private string _keyName = "";
    private bool _hasStoredKey;
    private readonly SftpLocation? _originalServer;
    private string? _folder;
    private string? _m365Account;
    private string? _driveName;
    private string? _driveId;

    public EndpointViewModel(JobEndpoint e)
    {
        _path = e.Path;
        // A folder equal to the default keeps following the path; a typed one stays.
        if (!string.IsNullOrEmpty(e.Folder) && !e.Folder.Equals(DefaultFolder(e.Path), StringComparison.OrdinalIgnoreCase)) _folder = e.Folder;
        _userName = e.Credential?.UserName ?? "";
        HasStoredPassword = e.Credential?.HasPassword == true;
        _hasStoredKey = e.Credential?.HasPrivateKey == true;
        _hostKey = e.HostKey;
        _originalServer = SftpLocation.TryParse(e.Path);
        _m365Account = e.Account;
        // A share's account is a network account, else typed here (an older job's), else the service's own.
        _netAccount = PathUtil.IsUnc(e.Path) && !string.IsNullOrEmpty(e.Account) ? e.Account : null;
        _inline = _netAccount == null && _userName.Length > 0;
        _driveName = e.DriveName;
        _driveId = M365Location.TryParse(e.Path)?.DriveId;
    }

    public string Path
    {
        get => _path;
        set
        {
            if (!Set(ref _path, value)) return;
            OnPropertyChanged(nameof(IsNetwork));
            OnPropertyChanged(nameof(UsesTypedAccount));
            OnPropertyChanged(nameof(ShowsStoredPassword));
            OnPropertyChanged(nameof(IsSftp));
            OnPropertyChanged(nameof(IsM365));
            OnPropertyChanged(nameof(IsNotM365));
            OnPropertyChanged(nameof(IsAzureVm));
            OnPropertyChanged(nameof(AzureVmText));
            OnPropertyChanged(nameof(IsUrl));
            OnPropertyChanged(nameof(M365Text));
            OnPropertyChanged(nameof(IsRemote));
            OnPropertyChanged(nameof(IsLocal));
            OnPropertyChanged(nameof(Folder));
            OnPropertyChanged(nameof(Title));
            MappedUnc = NetworkDrives.ToUnc(value);
            // A recorded host key belongs to one server: another host or port must be checked again.
            var now = SftpLocation.TryParse(value);
            if (_hostKey != null && (now == null || _originalServer == null || now.Host != _originalServer.Host || now.Port != _originalServer.Port))
                HostKey = null;
            TestResult = "";
        }
    }

    /// <summary>
    /// Sources of a job with several sources: the folder of the destination this one goes into.
    /// Until typed, it follows the source's own folder name.
    /// </summary>
    public string Folder
    {
        get => _folder ?? DefaultFolder(_path);
        set
        {
            var v = value.Trim();
            _folder = v.Length == 0 || v.Equals(DefaultFolder(_path), StringComparison.OrdinalIgnoreCase) ? null : v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Title));
        }
    }

    private static string DefaultFolder(string path) => PathUtil.IsAbsolute(path) ? CopyJob.DefaultFolder(path) : "";

    /// <summary>A copy to edit in a dialog, secrets typed in this session included; the original stays as it was until OK.</summary>
    public EndpointViewModel Copy()
    {
        var c = new EndpointViewModel(ToEndpoint()) { Password = Password, _keyName = _keyName, _hasStoredKey = _hasStoredKey };
        c._privateKey = _privateKey;
        c._folder = _folder;
        c._m365Account = _m365Account;
        c._netAccount = _netAccount;
        c._inline = _inline;
        c._driveName = _driveName;
        c._driveId = _driveId;
        return c;
    }

    /// <summary>The account column of the lists.</summary>
    public string AccountText => IsM365 || IsAzureVm ? M365Session.Name(_m365Account) ?? Loc.T("endpoint.m365.noaccount")
        : !IsRemote ? Loc.T("endpoint.account.local")
        : IsNetwork && _netAccount != null ? NetworkSession.Name(_netAccount) ?? Loc.T("net.account.unknown")
        : IsNetwork && !HasOwnAccount && _sharedAccount != null ? Loc.F("endpoint.account.shared", _sharedAccount)
        : !HasOwnAccount ? Loc.T("endpoint.account.service")
        : _userName.Trim();

    private string? _netAccount;
    private bool _inline;
    private List<NetworkChoice> _netChoices = [];

    /// <summary>Network account of the service the share is reached with; null for typed credentials or none.</summary>
    public string? NetworkAccount => IsNetwork ? _netAccount : null;

    /// <summary>A user to connect with: a network account, or one typed here.</summary>
    public bool HasOwnAccount => IsNetwork && _netAccount != null || (!IsNetwork || _inline) && _userName.Trim().Length > 0;

    /// <summary>The account menu of a share: none (the service's own), the network accounts, or a user typed here.</summary>
    public IReadOnlyList<NetworkChoice> NetworkChoices
    {
        get
        {
            if (_netChoices.Count == 0) _netChoices = BuildChoices();
            return _netChoices;
        }
    }

    private List<NetworkChoice> BuildChoices() =>
    [
        new("", Loc.T("endpoint.account.service")),
        .. NetworkSession.Accounts.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).Select(a => new NetworkChoice(a.Id, a.Label)),
        .. _netAccount != null && NetworkSession.Name(_netAccount) == null ? [new NetworkChoice(_netAccount, Loc.T("net.account.unknown"))] : Array.Empty<NetworkChoice>(),
        new("*", Loc.T("endpoint.netaccount.typed")),
    ];

    public string NetworkChoice
    {
        get => _netAccount ?? (_inline ? "*" : "");
        set
        {
            if (value == NetworkChoice) return;
            _netAccount = value is "" or "*" ? null : value;
            _inline = value == "*";
            if (!_inline) Password = "";
            OnPropertyChanged(nameof(NetworkChoice));
            OnPropertyChanged(nameof(UsesTypedAccount));
            OnPropertyChanged(nameof(ShowsStoredPassword));
            OnPropertyChanged(nameof(AccountText));
            TestResult = "";
        }
    }

    /// <summary>User and password fields: SFTP always, a share only when its account is typed here.</summary>
    public bool UsesTypedAccount => !IsNetwork || _inline;

    public bool ShowsStoredPassword => HasStoredPassword && UsesTypedAccount;

    private string? _sharedAccount;

    /// <summary>A share without an account: the user of another folder of the job on the same server, which runs go in with.</summary>
    public string? SharedAccount
    {
        get => _sharedAccount;
        set
        {
            if (Set(ref _sharedAccount, value)) OnPropertyChanged(nameof(AccountText));
        }
    }

    /// <summary>The row of the source list.</summary>
    public string Title => _path.Trim().Length == 0 ? Loc.T("sources.new") : IsM365 ? M365Label
        : AzureVmLocation.TryParse(_path) is { } vm ? vm.Describe() : PathUtil.NormalizeDir(_path);

    public bool IsLocal => !IsRemote;
    public bool IsSftp => PathUtil.IsSftp(_path);

    /// <summary>Shares and SFTP: the account goes in user and password. Microsoft 365 has accounts of its own.</summary>
    public bool IsRemote => IsNetwork || IsSftp;

    public bool IsM365 => PathUtil.IsM365(_path);
    /// <summary>Neither Microsoft 365 nor an Azure VM: the account goes in user and password.</summary>
    public bool IsNotM365 => !IsM365 && !IsAzureVm;
    public bool IsAzureVm => PathUtil.IsAzureVm(_path);
    public bool IsUrl => PathUtil.IsUrl(_path);

    /// <summary>The library's name, while the path stays in the drive the picker chose.</summary>
    private string M365Label => M365Location.TryParse(_path) is { } m ? m.Describe(m.DriveId == _driveId ? _driveName : null) : _path;

    public string M365Text => !IsM365 ? ""
        : Loc.F("endpoint.m365.where", M365Label, M365Session.Name(_m365Account) ?? Loc.T("endpoint.m365.noaccount"));

    public string AzureVmText => AzureVmLocation.TryParse(_path) is not { } vm ? ""
        : Loc.F("endpoint.azvm.where", vm.Describe(), vm.SubscriptionId, M365Session.Name(_m365Account) ?? Loc.T("endpoint.m365.noaccount"));

    /// <summary>An Azure VM chosen in its window, with the app account that reaches it.</summary>
    public void SetAzureVm(string accountId, string path)
    {
        _m365Account = accountId;
        Path = path;
        OnPropertyChanged(nameof(AzureVmText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AccountText));
    }

    /// <summary>A folder chosen in the Microsoft 365 picker.</summary>
    public void SetM365(string accountId, string driveId, string? driveName, string folderPath)
    {
        _m365Account = accountId;
        _driveId = driveId;
        _driveName = driveName;
        Path = new M365Location(driveId, folderPath).ToString();
        OnPropertyChanged(nameof(M365Text));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AccountText));
    }

    public string? M365Account => _m365Account;

    /// <summary>The account names were read again.</summary>
    public void AccountsChanged()
    {
        var choice = NetworkChoice;
        _netChoices = BuildChoices();
        OnPropertyChanged(nameof(NetworkChoices));
        OnPropertyChanged(nameof(NetworkChoice));
        OnPropertyChanged(nameof(AccountText));
        OnPropertyChanged(nameof(M365Text));
        if (choice != NetworkChoice) OnPropertyChanged(nameof(NetworkChoice));
    }

    /// <summary>SFTP: fingerprint of the server's key, recorded by the access check and required by runs.</summary>
    public string? HostKey
    {
        get => _hostKey;
        set
        {
            if (!Set(ref _hostKey, value)) return;
            OnPropertyChanged(nameof(HostKeyText));
        }
    }

    public string HostKeyText => _hostKey == null ? Loc.T("endpoint.hostkey.none") : Loc.F("endpoint.hostkey", _hostKey);

    /// <summary>SFTP private key loaded from a file in this session; sent once to the service, which encrypts it.</summary>
    public void SetPrivateKey(string text, string fileName)
    {
        _privateKey = text;
        KeyName = fileName;
        TestResult = "";
    }

    public void ClearPrivateKey()
    {
        _privateKey = null;
        _hasStoredKey = false;
        KeyName = "";
        TestResult = "";
    }

    public bool UsesKey => _privateKey != null || _hasStoredKey;

    public string KeyName
    {
        get => _keyName;
        private set
        {
            Set(ref _keyName, value);
            OnPropertyChanged(nameof(UsesKey));
            OnPropertyChanged(nameof(KeyText));
        }
    }

    public string KeyText => _privateKey != null ? Loc.F("endpoint.key.loaded", _keyName)
        : _hasStoredKey ? Loc.T("endpoint.key.stored")
        : Loc.T("endpoint.key.none");

    /// <summary>The \\server\share path behind a mapped drive letter, offered in its place.</summary>
    public string? MappedUnc
    {
        get => _mappedUnc;
        private set
        {
            if (!Set(ref _mappedUnc, value)) return;
            OnPropertyChanged(nameof(HasMappedUnc));
            OnPropertyChanged(nameof(MappedText));
        }
    }

    public bool HasMappedUnc => _mappedUnc != null;
    public string MappedText => _mappedUnc == null ? "" : Loc.F("endpoint.mapped", _mappedUnc);

    /// <summary>First items of the folder, read by the service with the given account.</summary>
    public ObservableCollection<ListingItem> Listing { get; } = [];

    public string ListingMore
    {
        get => _listingMore;
        set => Set(ref _listingMore, value);
    }

    public bool HasListing => Listing.Count > 0;

    public void ShowListing(IEnumerable<ListingItem> items, int more)
    {
        Listing.Clear();
        foreach (var i in items) Listing.Add(i);
        ListingMore = more > 0 ? Loc.F("layout.more", Fmt.Count(more)) : "";
        OnPropertyChanged(nameof(HasListing));
    }

    public bool IsNetwork => PathUtil.IsUnc(_path);

    public string UserName
    {
        get => _userName;
        set
        {
            if (Set(ref _userName, value)) TestResult = "";
        }
    }

    /// <summary>Set from the PasswordBox (which cannot be bound).</summary>
    public string Password { get; set; } = "";

    public bool HasStoredPassword { get; }

    public string TestResult
    {
        get => _testResult;
        set
        {
            if (!Set(ref _testResult, value) || value.Length > 0) return;
            // Any change to path or account makes the previous check and its listing stale.
            TestOk = null;
            ShowListing([], 0);
        }
    }

    public bool? TestOk
    {
        get => _testOk;
        set => Set(ref _testOk, value);
    }

    public JobEndpoint ToEndpoint()
    {
        var e = new JobEndpoint { Path = PathUtil.NormalizeDir(_path), HostKey = IsSftp ? _hostKey : null, Folder = Folder };
        if (IsAzureVm)
        {
            e.Path = _path.Trim();
            e.Account = _m365Account;
            return e;
        }
        if (IsM365)
        {
            e.Account = _m365Account;
            e.DriveName = M365Location.TryParse(_path)?.DriveId == _driveId ? _driveName : null;
            return e;
        }
        if (IsNetwork && _netAccount != null)
        {
            e.Account = _netAccount;
            return e;
        }
        if (IsRemote && (!IsNetwork || _inline) && !string.IsNullOrWhiteSpace(_userName))
        {
            e.Credential = new StoredCredential
            {
                UserName = _userName.Trim(),
                Password = Password.Length > 0 ? Password : null,
                HasPassword = Password.Length == 0 && HasStoredPassword,
            };
            if (IsSftp)
            {
                e.Credential.PrivateKey = _privateKey;
                e.Credential.HasPrivateKey = _privateKey == null && _hasStoredKey;
            }
        }
        return e;
    }
}

/// <summary>An entry of a share's account menu: "" the service's own, "*" typed here, else a network account's id.</summary>
public sealed record NetworkChoice(string Id, string Text);

public sealed class DayOption(DayOfWeek day, bool selected) : ObservableObject
{
    private bool _selected = selected;

    public DayOfWeek Day { get; } = day;
    public string Name => Loc.Culture.DateTimeFormat.GetAbbreviatedDayName(Day);

    public bool Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }
}

public sealed class JobEditorViewModel : ObservableObject
{
    /// <summary>Pages of a job: sources and destinations, mode and options, schedule, summary.</summary>
    public const int EndpointsStep = 0;
    public const int OptionsStep = 1;
    public const int ScheduleStep = 2;
    public const int SummaryStep = 3;

    private readonly CopyJob _original;
    private int _step;
    private string _name;
    private bool _enabled;
    private CopyMode _mode;
    private int _threads;
    private int _processes;
    private bool _autoTune;
    private int _fileProperties;
    private int _scheduleKind;
    private DateTime? _startDate;
    private string _startTime;
    private bool _deletionConfirmed;
    private bool _previewRunning;
    private PreviewResult? _preview;
    private string _errors = "";
    private bool _keepVersions;
    private int _versionRetentionDays;

    public JobEditorViewModel(CopyJob job, bool isNew)
    {
        _original = job;
        IsNew = isNew;
        _name = job.Name;
        _enabled = job.Enabled;
        // A new job starts with empty lists: its blank endpoints are not shown.
        Sources = new ObservableCollection<EndpointViewModel>(job.Sources.Where(e => e.Path.Trim().Length > 0).Select(e => new EndpointViewModel(e)));
        Destinations = new ObservableCollection<EndpointViewModel>(job.Destinations.Where(e => e.Path.Trim().Length > 0).Select(e => new EndpointViewModel(e)));
        Sources.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsMultiSource));
        // A source edited into an Azure VM, or out of one, shows or hides the VM options.
        Sources.CollectionChanged += (_, e) =>
        {
            foreach (var x in e.NewItems?.OfType<EndpointViewModel>() ?? []) x.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsVmJob));
            OnPropertyChanged(nameof(IsVmJob));
        };
        foreach (var x in Sources) x.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsVmJob));
        Destinations.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsMultiDestination));
        Sources.CollectionChanged += (_, _) => UpdateSharedAccounts();
        Destinations.CollectionChanged += (_, _) => UpdateSharedAccounts();
        UpdateSharedAccounts();
        _deleteExtrasFirst = job.Options.DeleteExtrasFirst;
        _mode = job.Mode;

        var o = job.Options;
        _threads = o.Threads;
        _processes = o.Processes;
        _autoTune = o.AutoTune;
        Retries = o.Retries;
        RetryWaitSeconds = o.RetryWaitSeconds;
        LineOutageMinutes = o.LineOutageMinutes;
        BandwidthMbps = o.BandwidthMbps;
        RestartableCopies = o.RestartableCopies;
        UnbufferedIO = o.UnbufferedIO;
        BackupMode = o.BackupMode;
        UseShadowCopy = o.UseShadowCopy;
        KeepVersions = o.KeepVersions;
        Compress = o.Compress;
        Encrypt = o.Encrypt;
        _encryption = job.Encryption;
        ScriptBefore = job.Scripts.Before ?? "";
        ScriptAfter = job.Scripts.After ?? "";
        ScriptTimeout = job.Scripts.TimeoutMinutes;
        StopIfBeforeFails = job.Scripts.StopIfBeforeFails;
        VersionRetentionDays = o.VersionRetentionDays;
        VmFullEvery = (int)job.Vm.FullEvery;
        VmFullDays = job.Vm.FullDays;
        VmFullWeekDay = ((int)job.Vm.FullWeekDay + 6) % 7;
        VmFullMonthDay = job.Vm.FullMonthDay;
        VmActiveFull = job.Vm.ActiveFull;
        ExcludeOlder = o.ExcludeOlder;
        SkipJunctions = o.SkipJunctions;
        FollowShareJunctions = o.FollowShareJunctions;
        LinkSearchDepth = Math.Clamp(o.LinkSearchDepth, 0, CopyOptions.MaxLinkSearchDepth);
        FatFileTimes = o.FatFileTimes;
        _fileProperties = (int)o.FileProperties;
        ExcludeFiles = string.Join(Environment.NewLine, o.ExcludeFiles);
        ExcludeOfficeTemp = o.ExcludeOfficeTemp;
        ExcludeDirectories = string.Join(Environment.NewLine, o.ExcludeDirectories);
        ExcludeNasFolders = o.ExcludeNasFolders;
        ExtraArguments = o.ExtraArguments ?? "";

        var s = job.Schedule;
        _scheduleKind = (int)s.Kind;
        _startDate = s.Start.Date;
        _startTime = s.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
        Days = new ObservableCollection<DayOption>(
            new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday }
                .Select(d => new DayOption(d, s.DaysOfWeek.Contains(d))));
        DayOfMonth = s.DayOfMonth;
        IntervalMinutes = s.IntervalMinutes;
        RunMissed = s.RunMissed;

        if (job.CopyOf is { } copyOf)
        {
            _copyOf = Json.Clone(copyOf);
            _copyFrom = job.Source.Path;
            CopyRetentionDays = copyOf.RetentionDays;
            CopyAfterJob = copyOf.AfterJob;
        }

        Steps = ["page.endpoints", "page.options", "page.schedule", "page.summary"];
        _baseline = System.Text.Json.JsonSerializer.Serialize(ToJob(), Json.Options);
        if (job.Sources.Concat(job.Destinations).Any(e => e.IsM365)) _ = LoadM365NamesAsync();
        if (job.Sources.Concat(job.Destinations).Any(e => e.IsNetwork && !string.IsNullOrEmpty(e.Account))) _ = LoadNetworkNamesAsync();
    }

    /// <summary>The names of the network accounts the shares use, for the lists and the summary.</summary>
    private async Task LoadNetworkNamesAsync()
    {
        try
        {
            await NetworkSession.RefreshAsync();
        }
        catch (Exception)
        {
            return;
        }
        foreach (var e in Sources.Concat(Destinations)) e.AccountsChanged();
        UpdateSharedAccounts();
        RefreshSummary();
    }

    /// <summary>The names of the Microsoft 365 accounts the endpoints use, for the lists and the summary.</summary>
    private async Task LoadM365NamesAsync()
    {
        try
        {
            await M365Session.RefreshAsync();
        }
        catch (Exception)
        {
            return;
        }
        foreach (var e in Sources.Concat(Destinations)) e.AccountsChanged();
        RefreshSummary();
    }

    private string _baseline;

    /// <summary>The job differs from the one loaded (or last saved).</summary>
    public bool IsDirty => IsNew || System.Text.Json.JsonSerializer.Serialize(ToJob(), Json.Options) != _baseline;

    /// <summary>After a save, the job as saved is the new starting point.</summary>
    public void MarkSaved() => _baseline = System.Text.Json.JsonSerializer.Serialize(ToJob(), Json.Options);

    public bool IsNew { get; }
    public Guid JobId => _original.Id;
    public List<string> Steps { get; }
    public IEnumerable<string> StepTitles => Steps.Select((k, i) => $"{i + 1}. {Loc.T(k)}");

    public int Step
    {
        get => _step;
        set
        {
            if (!Set(ref _step, Math.Clamp(value, 0, SummaryStep))) return;
            OnPropertyChanged(nameof(IsFirstStep));
            OnPropertyChanged(nameof(IsSummaryStep));
            if (_step != SummaryStep) return;
            // The preview always describes the job as it is now.
            Preview = null;
            RefreshSummary();
        }
    }

    public bool IsFirstStep => _step == 0;
    public bool IsSummaryStep => _step == SummaryStep;

    // General
    public string Name { get => _name; set => Set(ref _name, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    // Endpoints
    /// <summary>The sources; with more than one, each goes into its own folder of each destination.</summary>
    public ObservableCollection<EndpointViewModel> Sources { get; }

    /// <summary>The destinations; each run copies every source into each of them.</summary>
    public ObservableCollection<EndpointViewModel> Destinations { get; }

    private EndpointViewModel? _selectedSource;
    private EndpointViewModel? _selectedDestination;

    public EndpointViewModel? SelectedSource
    {
        get => _selectedSource;
        set => Set(ref _selectedSource, value);
    }

    public EndpointViewModel? SelectedDestination
    {
        get => _selectedDestination;
        set => Set(ref _selectedDestination, value);
    }

    public bool IsMultiSource => Sources.Count > 1;

    // Backup copy
    private readonly BackupCopyOptions? _copyOf;
    private string _copyFrom = "";
    private string _copyJobName = "";
    private List<string> _copyDestinations = [];
    private List<string> _copyPaths = [];
    private bool _copyPrimaryEncrypts;
    private bool _copyAfterJob = true;
    private int _copyRetentionDays = 30;

    /// <summary>The job is a backup copy of another job: it reads that job's destination instead of sources.</summary>
    public bool IsBackupCopy => _copyOf != null;
    public bool IsNotBackupCopy => _copyOf == null;

    /// <summary>The job copied, once loaded from the service (null when it is gone).</summary>
    public void SetCopiedJob(CopyJob? primary)
    {
        if (_copyOf == null) return;
        _copyJobName = primary?.Name ?? Loc.T("copy.nojob");
        _copyDestinations = primary?.Destinations.Select(d => d.Label).ToList() ?? [];
        _copyPaths = primary?.Destinations.Select(d => d.Path).ToList() ?? [];
        _copyPrimaryEncrypts = primary?.Options.Encrypt == true;
        if (primary != null)
        {
            if (_copyOf.Destination >= primary.Destinations.Count) _copyOf.Destination = 0;
            _copyFrom = primary.Destinations[_copyOf.Destination].Path;
        }
        OnPropertyChanged(nameof(CopyJobName));
        OnPropertyChanged(nameof(CopyDestinations));
        OnPropertyChanged(nameof(CopyDestination));
        OnPropertyChanged(nameof(ShowCopyDestinations));
        OnPropertyChanged(nameof(CopyFrom));
        OnPropertyChanged(nameof(CopyPrimaryEncrypts));
        OnPropertyChanged(nameof(CanEncrypt));
        RefreshSummary();
    }

    public Guid? CopiedJobId => _copyOf?.JobId;
    public string CopyJobName => _copyJobName;
    public string CopyFrom => _copyFrom;
    public List<string> CopyDestinations => _copyDestinations;
    public bool ShowCopyDestinations => _copyDestinations.Count > 1;
    public bool CopyPrimaryEncrypts => _copyPrimaryEncrypts;

    /// <summary>A job that is not a backup copy of an encrypted job may encrypt.</summary>
    public bool CanEncrypt => !_copyPrimaryEncrypts;

    public int CopyDestination
    {
        get => _copyOf?.Destination ?? 0;
        set
        {
            if (_copyOf == null || value < 0 || value == _copyOf.Destination) return;
            _copyOf.Destination = value;
            if (value < _copyPaths.Count) _copyFrom = _copyPaths[value];
            OnPropertyChanged();
            OnPropertyChanged(nameof(CopyFrom));
        }
    }

    public bool CopyAfterJob { get => _copyAfterJob; set => Set(ref _copyAfterJob, value); }
    public int CopyRetentionDays { get => _copyRetentionDays; set => Set(ref _copyRetentionDays, value); }

    /// <summary>The job backs up an Azure VM: the VM options apply, the file ones mostly do not.</summary>
    public bool IsVmJob => Sources.Any(s => s.IsAzureVm);

    private int _vmFullEvery;

    /// <summary>The combo's index: <see cref="AgsCopy.Core.Models.VmFullEvery"/>.</summary>
    public int VmFullEvery
    {
        get => _vmFullEvery;
        set
        {
            if (!Set(ref _vmFullEvery, value)) return;
            OnPropertyChanged(nameof(VmEveryDays));
            OnPropertyChanged(nameof(VmEveryWeek));
            OnPropertyChanged(nameof(VmEveryMonth));
        }
    }

    public bool VmEveryDays => _vmFullEvery == (int)AgsCopy.Core.Models.VmFullEvery.Days;
    public bool VmEveryWeek => _vmFullEvery == (int)AgsCopy.Core.Models.VmFullEvery.Weekly;
    public bool VmEveryMonth => _vmFullEvery == (int)AgsCopy.Core.Models.VmFullEvery.Monthly;

    public IReadOnlyList<string> VmFullEveryNames { get; } =
        [Loc.T("options.vm.every.days"), Loc.T("options.vm.every.weekly"), Loc.T("options.vm.every.monthly")];

    public int VmFullDays { get; set; } = 7;

    /// <summary>The combo's index, Monday first.</summary>
    public int VmFullWeekDay { get; set; } = 6;

    public IReadOnlyList<string> WeekDayNames { get; } =
        Enumerable.Range(0, 7).Select(i => Loc.Culture.DateTimeFormat.GetDayName((DayOfWeek)((i + 1) % 7))).ToList();

    public int VmFullMonthDay { get; set; } = 1;
    public bool VmActiveFull { get; set; }
    public bool IsMultiDestination => Destinations.Count > 1;

    public bool IsDestination(EndpointViewModel e) => Destinations.Contains(e);

    /// <summary>Shares without an account show the account of another folder of the job on the same server (<see cref="CopyJob.AccountLender"/>).</summary>
    private void UpdateSharedAccounts()
    {
        var all = Sources.Concat(Destinations).ToList();
        foreach (var e in all)
        {
            var server = e.IsNetwork && !e.HasOwnAccount ? PathUtil.Server(e.Path) : null;
            e.SharedAccount = server == null ? null : all.FirstOrDefault(o => !ReferenceEquals(o, e) && o.IsNetwork && o.HasOwnAccount
                && string.Equals(PathUtil.Server(o.Path), server, StringComparison.OrdinalIgnoreCase))?.AccountText;
        }
    }

    /// <summary>Adds an endpoint, or puts an edited copy in place of the one it was made from.</summary>
    public void Put(ObservableCollection<EndpointViewModel> list, EndpointViewModel? original, EndpointViewModel edited)
    {
        var i = original == null ? -1 : list.IndexOf(original);
        if (i >= 0) list[i] = edited;
        else list.Add(edited);
        if (ReferenceEquals(list, Sources)) SelectedSource = edited;
        else SelectedDestination = edited;
    }

    public void Remove(ObservableCollection<EndpointViewModel> list, EndpointViewModel e)
    {
        var i = list.IndexOf(e);
        if (i < 0) return;
        list.RemoveAt(i);
        var next = list.Count == 0 ? null : list[Math.Min(i, list.Count - 1)];
        if (ReferenceEquals(list, Sources)) SelectedSource = next;
        else SelectedDestination = next;
    }

    private bool _deleteExtrasFirst;

    /// <summary>Mirror without versions: delete the extras before copying, for a full destination.</summary>
    public bool DeleteExtrasFirst
    {
        get => _deleteExtrasFirst;
        set => Set(ref _deleteExtrasFirst, value);
    }

    // Mode
    public CopyMode Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value)) return;
            OnPropertyChanged(nameof(ModeCopy));
            OnPropertyChanged(nameof(ModeMirror));
            OnPropertyChanged(nameof(DeletesFiles));
            OnPropertyChanged(nameof(CanDeleteExtrasFirst));
            DeletionConfirmed = false;
            Preview = null;
        }
    }

    public bool ModeCopy { get => _mode == CopyMode.Copy; set { if (value) Mode = CopyMode.Copy; } }
    public bool ModeMirror { get => _mode == CopyMode.Mirror; set { if (value) Mode = CopyMode.Mirror; } }
    public bool DeletesFiles => _mode != CopyMode.Copy;

    /// <summary>Only a mirror deletes extras, and with versions they are kept, not deleted.</summary>
    public bool CanDeleteExtrasFirst => _mode == CopyMode.Mirror && !_keepVersions;

    // Options
    public int Threads
    {
        get => _threads;
        set
        {
            if (Set(ref _threads, Math.Clamp(value, 1, CopyOptions.MaxThreads))) OnPropertyChanged(nameof(SpeedText));
        }
    }

    public int Processes
    {
        get => _processes;
        set
        {
            if (Set(ref _processes, Math.Clamp(value, 1, CopyOptions.MaxProcesses))) OnPropertyChanged(nameof(SpeedText));
        }
    }

    public bool AutoTune
    {
        get => _autoTune;
        set
        {
            if (Set(ref _autoTune, value)) OnPropertyChanged(nameof(SpeedText));
        }
    }

    public string SpeedText => _autoTune ? Loc.T("options.auto.text") : Loc.F("options.total", _threads * _processes);

    public int Retries { get; set; }
    public int RetryWaitSeconds { get; set; }
    public int LineOutageMinutes { get; set; }
    public double BandwidthMbps { get; set; }
    public bool RestartableCopies { get; set; }
    public bool UnbufferedIO { get; set; }
    public bool BackupMode { get; set; }
    public bool UseShadowCopy { get; set; }
    public bool Compress { get; set; }

    public bool Encrypt { get; set; }

    private JobEncryption? _encryption;

    /// <summary>Typed in the two PasswordBoxes (which cannot be bound); sent once with the save.</summary>
    public string EncryptionPassword { get; set; } = "";
    public string EncryptionConfirm { get; set; } = "";

    /// <summary>Whether a password is stored, and since when; the password itself never comes back.</summary>
    public string EncryptionStatus => _encryption is { HasPassword: true } e
        ? Loc.F("options.encrypt.stored", e.ChangedUtc?.ToLocalTime().ToString("g", Loc.Culture) ?? "?")
        : Loc.T("options.encrypt.none");

    /// <summary>What is wrong with the passwords typed, before the job is saved.</summary>
    public string? EncryptionError() =>
        EncryptionPassword.Length == 0 && EncryptionConfirm.Length == 0 ? null
        : EncryptionPassword != EncryptionConfirm ? Loc.T("err.encrypt.mismatch")
        : EncryptionPassword.Length < 8 ? Loc.T("err.encrypt.short")
        : null;

    /// <summary>After a save: the password is stored, the boxes are emptied.</summary>
    public void EncryptionSaved(CopyJob saved)
    {
        _encryption = saved.Encryption;
        _original.Encryption = saved.Encryption;
        EncryptionPassword = EncryptionConfirm = "";
        OnPropertyChanged(nameof(EncryptionStatus));
    }

    public string ScriptBefore { get; set; } = "";
    public string ScriptAfter { get; set; } = "";
    public int ScriptTimeout { get; set; } = 30;
    public bool StopIfBeforeFails { get; set; } = true;

    public bool KeepVersions
    {
        get => _keepVersions;
        set
        {
            if (!Set(ref _keepVersions, value)) return;
            OnPropertyChanged(nameof(MirrorVersionsNote));
            OnPropertyChanged(nameof(CanDeleteExtrasFirst));
        }
    }

    public int VersionRetentionDays
    {
        get => _versionRetentionDays;
        set
        {
            if (Set(ref _versionRetentionDays, value)) OnPropertyChanged(nameof(MirrorVersionsNote));
        }
    }

    /// <summary>Under the mirror mode: versions turn deletions into a dated, recoverable archive.</summary>
    public string MirrorVersionsNote => !_keepVersions ? Loc.T("mode.Mirror.versions.off")
        : _versionRetentionDays == 0 ? Loc.T("mode.Mirror.versions.forever")
        : Loc.F("mode.Mirror.versions.on", _versionRetentionDays);
    public bool ExcludeOlder { get; set; }
    public bool SkipJunctions { get; set; }
    public bool FollowShareJunctions { get; set; }

    /// <summary>The combo's index: 0 = every level, n = n levels.</summary>
    public int LinkSearchDepth { get; set; }

    public IReadOnlyList<string> LinkSearchDepths { get; } =
        [Loc.T("options.linkdepth.all"), .. Enumerable.Range(1, CopyOptions.MaxLinkSearchDepth).Select(n => n.ToString())];
    public bool FatFileTimes { get; set; }
    public int FileProperties { get => _fileProperties; set => Set(ref _fileProperties, value); }
    public string ExcludeFiles { get; set; }
    public bool ExcludeOfficeTemp { get; set; }
    public string ExcludeDirectories { get; set; }
    public bool ExcludeNasFolders { get; set; }
    public string ExtraArguments { get; set; }

    // Schedule
    public int ScheduleIndex
    {
        get => _scheduleKind;
        set
        {
            if (!Set(ref _scheduleKind, value)) return;
            OnPropertyChanged(nameof(ShowDate));
            OnPropertyChanged(nameof(ShowTime));
            OnPropertyChanged(nameof(ShowDays));
            OnPropertyChanged(nameof(ShowDayOfMonth));
            OnPropertyChanged(nameof(ShowInterval));
            OnPropertyChanged(nameof(ShowRunMissed));
        }
    }

    private Core.Models.ScheduleKind Kind => (Core.Models.ScheduleKind)_scheduleKind;
    public bool ShowDate => Kind is Core.Models.ScheduleKind.Once or Core.Models.ScheduleKind.Interval;
    public bool ShowTime => Kind != Core.Models.ScheduleKind.Manual;
    public bool ShowDays => Kind == Core.Models.ScheduleKind.Weekly;
    public bool ShowDayOfMonth => Kind == Core.Models.ScheduleKind.Monthly;
    public bool ShowInterval => Kind == Core.Models.ScheduleKind.Interval;
    public bool ShowRunMissed => Kind is not (Core.Models.ScheduleKind.Manual or Core.Models.ScheduleKind.Once);

    public DateTime? StartDate { get => _startDate; set => Set(ref _startDate, value); }
    public string StartTime { get => _startTime; set => Set(ref _startTime, value); }
    public ObservableCollection<DayOption> Days { get; }
    public int DayOfMonth { get; set; }
    public int IntervalMinutes { get; set; }
    public bool RunMissed { get; set; }

    // Summary
    public ObservableCollection<SummaryLine> SummaryLines { get; } = [];
    public ObservableCollection<SummaryLine> PreviewLines { get; } = [];

    public string Errors
    {
        get => _errors;
        set
        {
            Set(ref _errors, value);
            OnPropertyChanged(nameof(HasErrors));
        }
    }

    public bool HasErrors => _errors.Length > 0;

    public bool DeletionConfirmed { get => _deletionConfirmed; set => Set(ref _deletionConfirmed, value); }

    public bool PreviewRunning
    {
        get => _previewRunning;
        set => Set(ref _previewRunning, value);
    }

    public PreviewResult? Preview
    {
        get => _preview;
        set
        {
            Set(ref _preview, value);
            PreviewLines.Clear();
            if (value != null)
                foreach (var l in JobDescriber.DescribePreview(value)) PreviewLines.Add(l);
            OnPropertyChanged(nameof(HasPreview));
            OnPropertyChanged(nameof(ExtraItems));
            OnPropertyChanged(nameof(CopyItems));
            OnPropertyChanged(nameof(ExtraItemsTitle));
            OnPropertyChanged(nameof(CopyItemsTitle));
            OnPropertyChanged(nameof(HasExtraItems));
        }
    }

    public bool HasPreview => _preview != null;
    public bool HasExtraItems => _preview?.ExtraItems.Count > 0;
    public IEnumerable<PreviewItemRow> ExtraItems => _preview?.ExtraItems.Select(i => new PreviewItemRow(i)) ?? [];
    public IEnumerable<PreviewItemRow> CopyItems => _preview?.CopyItems.Select(i => new PreviewItemRow(i)) ?? [];

    public string ExtraItemsTitle => _preview == null ? "" :
        Loc.F(!_preview.ExtrasDeleted ? "preview.extralist" : _preview.KeepVersions ? "preview.versionlist" : "preview.deletelist", Fmt.Count(_preview.ExtraItems.Count))
        + (_preview.ExtraItemsTruncated ? " " + Loc.T("preview.truncated") : "");

    public string CopyItemsTitle => _preview == null ? "" :
        Loc.F("preview.copylist", Fmt.Count(_preview.CopyItems.Count))
        + (_preview.CopyItemsTruncated ? " " + Loc.T("preview.truncated") : "");

    public void RefreshSummary()
    {
        var job = ToJob();
        SummaryLines.Clear();
        var names = M365Session.Names.Concat(NetworkSession.Names).ToDictionary(n => n.Key, n => n.Value);
        foreach (var l in JobDescriber.Describe(job, names)) SummaryLines.Add(l);
        var errors = JobValidator.Validate(job).Where(e => e != Loc.T("val.confirm"));
        Errors = string.Join(Environment.NewLine, errors);
    }

    /// <summary>The job as edited. Errors in free-text fields fall back to defaults; the validator reports the rest.</summary>
    public CopyJob ToJob()
    {
        var job = Json.Clone(_original);
        job.Name = _name.Trim();
        job.Enabled = _enabled;
        var sources = Sources.Select(s => s.ToEndpoint()).DefaultIfEmpty(new JobEndpoint()).ToList();
        job.Source = sources[0];
        job.ExtraSources = sources.Skip(1).ToList();
        if (sources.Count == 1) job.Source.Folder = null;
        if (_copyOf != null)
        {
            // The service fills in the folder read, with the account of the job copied.
            job.Source = new JobEndpoint { Path = _copyFrom };
            job.ExtraSources = [];
            job.CopyOf = new BackupCopyOptions
            {
                JobId = _copyOf.JobId,
                Destination = _copyOf.Destination,
                AfterJob = _copyAfterJob,
                RetentionDays = _copyRetentionDays,
            };
        }
        var destinations = Destinations.Select(d => d.ToEndpoint()).DefaultIfEmpty(new JobEndpoint()).ToList();
        foreach (var d in destinations) d.Folder = null;
        job.Destination = destinations[0];
        job.ExtraDestinations = destinations.Skip(1).ToList();
        job.Mode = _mode;
        job.DeletionConfirmed = _deletionConfirmed;

        var o = job.Options;
        o.Threads = _threads;
        o.Processes = _processes;
        o.AutoTune = _autoTune;
        o.Retries = Retries;
        o.RetryWaitSeconds = RetryWaitSeconds;
        o.LineOutageMinutes = LineOutageMinutes;
        o.BandwidthMbps = BandwidthMbps;
        o.RestartableCopies = RestartableCopies;
        o.UnbufferedIO = UnbufferedIO;
        o.BackupMode = BackupMode;
        o.UseShadowCopy = UseShadowCopy;
        o.KeepVersions = KeepVersions;
        o.Compress = Compress;
        o.Encrypt = Encrypt;
        if (EncryptionPassword.Length > 0)
        {
            job.Encryption ??= new JobEncryption();
            job.Encryption.Password = EncryptionPassword;
        }
        job.Scripts = new JobScripts
        {
            Before = string.IsNullOrWhiteSpace(ScriptBefore) ? null : ScriptBefore.Trim(),
            After = string.IsNullOrWhiteSpace(ScriptAfter) ? null : ScriptAfter.Trim(),
            TimeoutMinutes = ScriptTimeout,
            StopIfBeforeFails = StopIfBeforeFails,
        };
        o.VersionRetentionDays = VersionRetentionDays;
        job.Vm = new VmBackupOptions
        {
            FullEvery = (AgsCopy.Core.Models.VmFullEvery)Math.Clamp(VmFullEvery, 0, 2),
            FullDays = VmFullDays,
            FullWeekDay = (DayOfWeek)((Math.Clamp(VmFullWeekDay, 0, 6) + 1) % 7),
            FullMonthDay = VmFullMonthDay,
            ActiveFull = VmActiveFull,
        };
        o.ExcludeOlder = ExcludeOlder;
        o.SkipJunctions = SkipJunctions;
        o.DeleteExtrasFirst = _deleteExtrasFirst;
        o.FollowShareJunctions = FollowShareJunctions;
        o.LinkSearchDepth = LinkSearchDepth;
        o.FatFileTimes = FatFileTimes;
        o.FileProperties = (FileProperties)_fileProperties;
        o.ExcludeFiles = Lines(ExcludeFiles);
        o.ExcludeOfficeTemp = ExcludeOfficeTemp;
        o.ExcludeDirectories = Lines(ExcludeDirectories);
        o.ExcludeNasFolders = ExcludeNasFolders;
        o.ExtraArguments = string.IsNullOrWhiteSpace(ExtraArguments) ? null : ExtraArguments.Trim();

        var s = job.Schedule;
        s.Kind = Kind;
        var time = TimeSpan.TryParseExact(_startTime?.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.FromHours(22);
        s.Start = (_startDate ?? DateTime.Today).Date + time;
        s.DaysOfWeek = Days.Where(d => d.Selected).Select(d => d.Day).ToList();
        s.DayOfMonth = DayOfMonth;
        s.IntervalMinutes = IntervalMinutes;
        s.RunMissed = RunMissed;
        return job;
    }

    /// <summary>Exclusions are typed one per line (or separated by ;).</summary>
    private static List<string> Lines(string text) =>
        text.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}

public sealed class PreviewItemRow(PreviewItem item)
{
    public string Path => item.Path;
    public string Size => item.IsDirectory
        ? (item.Files is { } f ? Loc.F("preview.folder", Fmt.Count(f), Fmt.Bytes(item.Size)) : Loc.T("preview.folder.short"))
        : Fmt.Bytes(item.Size);
}
