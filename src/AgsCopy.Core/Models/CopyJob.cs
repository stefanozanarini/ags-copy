using System.Text.Json.Serialization;

namespace AgsCopy.Core.Models;

public enum CopyMode
{
    /// <summary>New and changed files are copied; nothing is ever deleted.</summary>
    Copy,
    /// <summary>Destination becomes identical to the source: extra files are deleted.</summary>
    Mirror,

    // No "move" mode: the source is only ever read.
}

public enum FileProperties
{
    /// <summary>/COPY:DAT</summary>
    DataAttributesTimestamps,
    /// <summary>/COPY:DATS</summary>
    WithSecurity,
    /// <summary>/COPY:DATSOU</summary>
    All,
}

public sealed class CopyJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>The first (often the only) source.</summary>
    public JobEndpoint Source { get; set; } = new();

    /// <summary>
    /// Further sources. With more than one source each goes into its own folder of the destination
    /// (<see cref="JobEndpoint.Folder"/>), so they never mix or delete each other's files.
    /// </summary>
    public List<JobEndpoint> ExtraSources { get; set; } = [];

    /// <summary>The first (often the only) destination.</summary>
    public JobEndpoint Destination { get; set; } = new();

    /// <summary>Further destinations: each run copies every source into each of them, one after the other.</summary>
    public List<JobEndpoint> ExtraDestinations { get; set; } = [];

    public CopyMode Mode { get; set; } = CopyMode.Copy;
    public CopyOptions Options { get; set; } = new();
    public Schedule Schedule { get; set; } = new();

    /// <summary>Commands run before and after each run.</summary>
    public JobScripts Scripts { get; set; } = new();

    /// <summary>
    /// The password the engine encrypts with (<see cref="CopyOptions.Encrypt"/>), and those it encrypted with
    /// before, kept for restores. Stays when encryption is turned off: the files written encrypted still need it.
    /// </summary>
    public JobEncryption? Encryption { get; set; }

    /// <summary>
    /// The user ticked "I understand files will be deleted". Required for Mirror.
    /// </summary>
    public bool DeletionConfirmed { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public bool DeletesFiles => Mode == CopyMode.Mirror;

    [JsonIgnore]
    public IReadOnlyList<JobEndpoint> Sources => [Source, .. ExtraSources];

    [JsonIgnore]
    public bool MultiSource => ExtraSources.Count > 0;

    [JsonIgnore]
    public IReadOnlyList<JobEndpoint> Destinations => [Destination, .. ExtraDestinations];

    [JsonIgnore]
    public bool MultiDestination => ExtraDestinations.Count > 0;

    /// <summary>For lists: the first destination, and how many more there are.</summary>
    [JsonIgnore]
    public string DestinationSummary => MultiDestination ? $"{Destination.Label} (+{ExtraDestinations.Count})" : Destination.Label;

    /// <summary>For lists: the first source, and how many more there are.</summary>
    [JsonIgnore]
    public string SourceSummary => MultiSource ? $"{Source.Label} (+{ExtraSources.Count})" : Source.Label;

    /// <summary>Where source <paramref name="index"/> goes in a destination: the destination itself, or its own folder in it.</summary>
    public string DestinationFor(int index, int destination = 0) => MultiSource
        ? PathUtil.Combine(Destinations[destination].Path, Sources[index].Folder ?? "")
        : Destinations[destination].Path;

    /// <summary>
    /// The job reduced to one source and one destination, copied into <see cref="DestinationFor"/>:
    /// that is how a run, a preview and a restore handle each pair.
    /// </summary>
    public CopyJob ForSource(int index, int destination = 0)
    {
        var j = Json.Clone(this);
        j.Source = j.Sources[index];
        j.ExtraSources = [];
        j.Destination = j.Destinations[destination];
        j.ExtraDestinations = [];
        j.Destination.Path = DestinationFor(index, destination);
        return j;
    }

    /// <summary>
    /// The folder whose account a network folder without one is reached with: another folder of the job on
    /// the same server that has one. Windows keeps one session per server, so it would mostly be used anyway,
    /// but not when that folder is connected first or alone.
    /// </summary>
    public JobEndpoint? AccountLender(JobEndpoint e) =>
        !e.IsNetwork || e.HasCredential || PathUtil.Server(e.Path) is not { } server ? null
        : Sources.Concat(Destinations).FirstOrDefault(o => !ReferenceEquals(o, e) && o.IsNetwork && o.HasCredential
            && string.Equals(PathUtil.Server(o.Path), server, StringComparison.OrdinalIgnoreCase));

    /// <summary>A copy of the job where the folders without an account take their <see cref="AccountLender"/>'s.</summary>
    public CopyJob WithSharedAccounts()
    {
        if (!Sources.Concat(Destinations).Any(e => AccountLender(e) != null)) return this;
        var j = Json.Clone(this);
        foreach (var e in j.Sources.Concat(j.Destinations).ToList())
            if (j.AccountLender(e) is { } lender) e.Credential = Json.Clone(lender.Credential!);
        return j;
    }

    /// <summary>Every (source, destination) pair of a run, destination by destination.</summary>
    [JsonIgnore]
    public IEnumerable<(int Source, int Destination)> Pairs =>
        Enumerable.Range(0, Destinations.Count).SelectMany(d => Enumerable.Range(0, Sources.Count).Select(i => (i, d)));

    /// <summary>"[→ E:\Backup · Data] " in notes and logs, when the job has more than one of either.</summary>
    public string PairLabel(int source, int destination)
    {
        var parts = new List<string>();
        if (MultiDestination) parts.Add("→ " + PathUtil.NormalizeDir(Destinations[destination].Path));
        if (MultiSource) parts.Add(Sources[source].Folder ?? "");
        return parts.Count == 0 ? "" : $"[{string.Join(" · ", parts)}] ";
    }

    /// <summary>Default folder for a source: its last folder name (the server for a share root, "root" for a drive).</summary>
    public static string DefaultFolder(string sourcePath)
    {
        if (DestinationLayout.FolderName(sourcePath) is { Length: > 0 } name) return name;
        if (PathUtil.Server(sourcePath) is { } server) return server + "-" + PathUtil.LastName(sourcePath);
        if (SftpLocation.TryParse(sourcePath) is { } s) return s.Host;
        var p = PathUtil.NormalizeDir(sourcePath);
        return p.Length >= 1 && char.IsAsciiLetter(p[0]) ? "Drive-" + char.ToUpperInvariant(p[0]) : "Source";
    }
}

public sealed class JobEndpoint
{
    public string Path { get; set; } = "";
    public StoredCredential? Credential { get; set; }

    /// <summary>
    /// Sources of a job with several sources: the folder of the destination this one is copied into.
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>For SFTP: the server's host key fingerprint ("SHA256:..."), recorded by the access check.</summary>
    public string? HostKey { get; set; }

    /// <summary>
    /// The account of one of the service's stores the folder is reached with: a Microsoft 365 account, or for
    /// a Windows share a network account (then <see cref="Credential"/> stays empty).
    /// </summary>
    public string? Account { get; set; }

    /// <summary>Microsoft 365: the OneDrive or library as the folder picker showed it ("Finance · Documents"), for people.</summary>
    public string? DriveName { get; set; }

    [JsonIgnore]
    public bool IsNetwork => PathUtil.IsUnc(Path);

    [JsonIgnore]
    public bool IsSftp => PathUtil.IsSftp(Path);

    [JsonIgnore]
    public bool IsM365 => PathUtil.IsM365(Path);

    /// <summary>SFTP and Microsoft 365: reached only by the copy engine, never by robocopy.</summary>
    [JsonIgnore]
    public bool IsUrl => IsSftp || IsM365;

    /// <summary>
    /// Remote endpoints take an account: Windows shares and SFTP servers with their credential,
    /// Microsoft 365 with an account of the account store.
    /// </summary>
    [JsonIgnore]
    public bool IsRemote => IsNetwork || IsUrl;

    /// <summary>The path for people: a Microsoft 365 folder by its library's name, any other as written.</summary>
    [JsonIgnore]
    public string Label => M365Location.TryParse(Path) is { } m ? m.Describe(DriveName) : PathUtil.NormalizeDir(Path);

    [JsonIgnore]
    public bool HasCredential => Credential is { UserName.Length: > 0 };
}

public sealed class StoredCredential
{
    /// <summary>DOMAIN\user, user@domain or a local account name of the remote machine.</summary>
    public string UserName { get; set; } = "";

    /// <summary>
    /// Plain password, only while travelling from the GUI to the service over the local pipe.
    /// The service encrypts it and never writes or returns it.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>DPAPI blob (base64) bound to the service account. Never leaves the service.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>Set by the service on jobs it sends to clients: a password is stored.</summary>
    public bool HasPassword { get; set; }

    /// <summary>
    /// SFTP private key (OpenSSH or PEM text), only in transit like <see cref="Password"/>; the password
    /// is then the key's passphrase, if it has one.
    /// </summary>
    public string? PrivateKey { get; set; }

    /// <summary>DPAPI blob of the private key. Never leaves the service.</summary>
    public string? ProtectedPrivateKey { get; set; }

    /// <summary>Set by the service on jobs it sends to clients: a private key is stored.</summary>
    public bool HasPrivateKey { get; set; }

    [JsonIgnore]
    public bool UsesKey => !string.IsNullOrEmpty(PrivateKey) || !string.IsNullOrEmpty(ProtectedPrivateKey) || HasPrivateKey;
}

public sealed class CopyOptions
{
    public const int MaxThreads = 128;
    public const int MaxProcesses = 16;

    /// <summary>
    /// Threads and processes are computed at every run from the free CPU and RAM
    /// (<see cref="Robocopy.AutoTune"/>); <see cref="Threads"/> and <see cref="Processes"/> are then ignored.
    /// </summary>
    public bool AutoTune { get; set; } = true;

    /// <summary>/MT:n — threads inside each robocopy process.</summary>
    public int Threads { get; set; } = 16;

    /// <summary>Robocopy processes run side by side, one per top-level folder.</summary>
    public int Processes { get; set; } = 1;

    /// <summary>
    /// /R:n — tries again on a file that failed. With <see cref="RetryWaitSeconds"/>, long enough for a
    /// network that drops for a minute or two (a NAS restarting, a snapshot): two tries 5 s apart, the
    /// default before 0.5.13, made thousands of errors of a short outage.
    /// </summary>
    [JsonPropertyName("fileRetries")]
    public int Retries { get; set; } = 5;

    /// <summary>/W:n</summary>
    [JsonPropertyName("fileRetryWaitSeconds")]
    public int RetryWaitSeconds { get; set; } = 30;

    // Jobs saved before 0.5.13: values the user changed are kept, the old defaults (2 and 5 s) give way to the new ones.
    private int? _oldRetries, _oldRetryWait;

    [JsonPropertyName("retries"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OldRetries
    {
        get => null;
        set
        {
            _oldRetries = value;
            KeepChangedRetries();
        }
    }

    [JsonPropertyName("retryWaitSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OldRetryWaitSeconds
    {
        get => null;
        set
        {
            _oldRetryWait = value;
            KeepChangedRetries();
        }
    }

    private void KeepChangedRetries()
    {
        if (_oldRetries is not { } r || _oldRetryWait is not { } w || (r, w) == (2, 5)) return;
        Retries = r;
        RetryWaitSeconds = w;
    }

    /// <summary>/J — unbuffered I/O, faster for very large files.</summary>
    public bool UnbufferedIO { get; set; }

    /// <summary>
    /// Local sources only: copy from a Volume Shadow Copy (VSS) snapshot taken when the run
    /// starts, so files that are open or locked are copied too, as they were at that moment.
    /// </summary>
    public bool UseShadowCopy { get; set; } = true;

    /// <summary>
    /// Before a run, destination files about to be overwritten or deleted are moved to
    /// Destination\_AGS-Copy-Versions\&lt;date&gt;\ (see <see cref="Versions"/>).
    /// </summary>
    public bool KeepVersions { get; set; }

    /// <summary>Version folders older than this are deleted after each run.</summary>
    public int VersionRetentionDays { get; set; } = 30;

    /// <summary>
    /// Compress the copies of compressible files (<see cref="Compression"/>): NTFS compression when the
    /// destination supports it, otherwise each such file is written as name.gz.
    /// </summary>
    public bool Compress { get; set; }

    /// <summary>
    /// Every file is written encrypted (AES-256, name.agsenc) with the job's password (<see cref="CopyJob.Encryption"/>),
    /// by the copy engine. Names are not encrypted.
    /// </summary>
    public bool Encrypt { get; set; }

    /// <summary>
    /// Mirror without versions: the extras are deleted before the copy instead of after it, so a full
    /// destination has room for the new files.
    /// </summary>
    public bool DeleteExtrasFirst { get; set; }

    /// <summary>/ZB — restartable mode, falling back to backup mode on access denied.</summary>
    public bool BackupMode { get; set; }

    public FileProperties FileProperties { get; set; } = FileProperties.DataAttributesTimestamps;

    /// <summary>/XO — never overwrite a newer destination file with an older source one.</summary>
    public bool ExcludeOlder { get; set; }

    /// <summary>/XJ — skip junctions and symbolic links (avoids loops).</summary>
    public bool SkipJunctions { get; set; } = true;

    /// <summary>
    /// With <see cref="SkipJunctions"/>: on a \\server\share source, directory junctions are followed
    /// all the same (the file server resolves them on its own disks), except those that lead back to a
    /// folder they are in. See <see cref="LinkedFolders"/>.
    /// </summary>
    public bool FollowShareJunctions { get; set; } = true;

    /// <summary>
    /// How many levels of folders below a share source are searched for junctions and DFS links;
    /// 0 = all of them. Links further down are not followed (robocopy skips them). The DFS links a
    /// namespace lists are followed at any depth: asking for them costs nothing.
    /// </summary>
    public int LinkSearchDepth { get; set; }

    public const int MaxLinkSearchDepth = 10;

    /// <summary>Whether a run looks for junctions to follow below a share source.</summary>
    public bool FollowsJunctionsOn(JobEndpoint source) => SkipJunctions && FollowShareJunctions && source.IsNetwork;

    /// <summary>/FFT — 2-second timestamp tolerance, for NAS and non-NTFS destinations.</summary>
    public bool FatFileTimes { get; set; }

    /// <summary>/XF patterns, such as *.tmp or ~$*.</summary>
    public List<string> ExcludeFiles { get; set; } = [];

    /// <summary>
    /// The temporary and lock files of Office (and LibreOffice) and the thumbnail caches of Windows and macOS are
    /// left out: they are open, or gone, while the copy runs and only bring warnings. On by default, jobs saved before included.
    /// </summary>
    public bool ExcludeOfficeTemp { get; set; } = true;

    /// <summary>
    /// ~$name owner files of Word, Excel and PowerPoint, ~WRL0001.tmp and the like of Word, ppt*.tmp of
    /// PowerPoint, Access lock files, LibreOffice .~lock files. Excel's own temporary files have no
    /// extension (8 hex digits) and no pattern tells them from other files. Thumbs.db, which Explorer
    /// writes in folders of pictures and keeps open while it shows them. .DS_Store, the folder view settings a
    /// Mac's Finder leaves on shares and writes again by itself. Not the ._name AppleDouble files: they hold the
    /// resource fork, which for old Mac fonts is the whole font, and the Finder's tags.
    /// </summary>
    public static readonly IReadOnlyList<string> OfficeTempFiles = ["~$*", "~*.tmp", "ppt*.tmp", "*.laccdb", "*.ldb", ".~lock.*#", "Thumbs.db", ".DS_Store"];

    /// <summary>The file patterns left out: the job's own and, when on, the Office temporary files, Thumbs.db and .DS_Store.</summary>
    [JsonIgnore]
    public IEnumerable<string> FilesExcluded => ExcludeOfficeTemp ? ExcludeFiles.Concat(OfficeTempFiles.Where(p => !ExcludeFiles.Contains(p, StringComparer.OrdinalIgnoreCase))) : ExcludeFiles;

    /// <summary>/XD names or full paths.</summary>
    public List<string> ExcludeDirectories { get; set; } = [];

    /// <summary>
    /// The folders a NAS or Windows makes for itself are left out on both sides: a mirror to a NAS would
    /// delete them at every run, and the NAS make them again; the account copying may not even read the
    /// Windows ones. On by default, jobs saved before included.
    /// </summary>
    public bool ExcludeNasFolders { get; set; } = true;

    /// <summary>
    /// Synology: @eaDir (thumbnails, extended attributes), #recycle, #snapshot, .SynologyWorkingDirectory
    /// (Synology Drive). QNAP: @Recycle, @Recently-Snapshot, .@__thumb. Windows, at the root of each
    /// volume (also inside a share or DFS link that starts there): System Volume Information, $RECYCLE.BIN.
    /// </summary>
    public static readonly IReadOnlyList<string> NasFolders =
        ["@eaDir", "#recycle", "#snapshot", ".SynologyWorkingDirectory", "@Recycle", "@Recently-Snapshot", ".@__thumb", "System Volume Information", "$RECYCLE.BIN"];

    /// <summary>The folders left out: the job's own and, when on, those of a NAS and of Windows.</summary>
    [JsonIgnore]
    public IEnumerable<string> DirectoriesExcluded => ExcludeNasFolders ? ExcludeDirectories.Concat(NasFolders.Where(p => !ExcludeDirectories.Contains(p, StringComparer.OrdinalIgnoreCase))) : ExcludeDirectories;

    /// <summary>Advanced: extra robocopy switches appended as typed.</summary>
    public string? ExtraArguments { get; set; }
}

/// <summary>Commands run by the service (as SYSTEM) around a run, through cmd.exe.</summary>
public sealed class JobScripts
{
    public const int MaxTimeoutMinutes = 24 * 60;

    /// <summary>Run before the copy (after the folders are connected). A non-zero exit code is a failure.</summary>
    public string? Before { get; set; }

    /// <summary>Run after the copy, whatever its outcome (which it gets in AGSCOPY_OUTCOME).</summary>
    public string? After { get; set; }

    /// <summary>A script still running after this long is stopped, with the processes it started.</summary>
    public int TimeoutMinutes { get; set; } = 30;

    /// <summary>When the script before fails, the run fails without copying (otherwise it copies all the same, with a warning).</summary>
    public bool StopIfBeforeFails { get; set; } = true;

    [JsonIgnore]
    public bool Any => !string.IsNullOrWhiteSpace(Before) || !string.IsNullOrWhiteSpace(After);
}

/// <summary>The encryption password of a job; like <see cref="StoredCredential"/>, it never leaves the service.</summary>
public sealed class JobEncryption
{
    /// <summary>Plain password, only while travelling from the GUI to the service.</summary>
    public string? Password { get; set; }

    /// <summary>DPAPI blob bound to the service account.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>Set by the service on jobs it sends to clients: a password is stored.</summary>
    public bool HasPassword { get; set; }

    /// <summary>Salt of the key (base64), new with every password.</summary>
    public string? Salt { get; set; }

    public int Rounds { get; set; }

    /// <summary>Passwords used before, for the files they encrypted.</summary>
    public List<EncryptionKeyRecord> Previous { get; set; } = [];

    /// <summary>When the password was set.</summary>
    public DateTime? ChangedUtc { get; set; }
}

public sealed class EncryptionKeyRecord
{
    public string Salt { get; set; } = "";
    public int Rounds { get; set; }
    public string ProtectedPassword { get; set; } = "";
    public DateTime RetiredUtc { get; set; }
}
