using System.Text.Json;
using AgsCopy.Core.Models;

namespace AgsCopy.Core.Ipc;

/// <summary>
/// The GUI and the tray talk to the service over a local named pipe: one JSON line as the
/// request, one JSON line as the response, then the connection closes.
/// </summary>
public static class Pipe
{
    /// <summary>The service's pipe; the portable build serves its own, private to the process.</summary>
    public static string Name { get; set; } = "AgsCopy.Service.v1";
}

public static class Commands
{
    // Allowed to every interactive user (the tray runs without elevation).
    public const string Status = "status";
    public const string ListJobs = "jobs.list";
    public const string History = "history.list";

    // Administrators only.
    public const string GetJob = "jobs.get";
    public const string SaveJob = "jobs.save";
    public const string DeleteJob = "jobs.delete";
    public const string Preview = "jobs.preview";
    public const string RunJob = "jobs.run";
    public const string CancelJob = "jobs.cancel";
    public const string ReadLog = "log.read";
    public const string TestPath = "path.test";
    public const string ListPath = "path.list";
    public const string PauseScheduler = "scheduler.pause";
    public const string RunReport = "report.run";
    public const string ReportBundle = "report.bundle";
    public const string RestorePoints = "restore.points";
    public const string RestoreList = "restore.list";
    public const string RestoreStart = "restore.start";
    public const string RestoreStatus = "restore.status";
    public const string RestoreCancel = "restore.cancel";
    /// <summary>Azure VM jobs: the points kept on the destination.</summary>
    public const string VmPoints = "vm.points";
    /// <summary>Azure VM jobs: mounts a point's disks read-only, to take files from them.</summary>
    public const string VmMount = "vm.mount";
    public const string VmUnmount = "vm.unmount";
    public const string AddonsList = "addons.list";
    public const string AddonInstall = "addons.install";
    /// <summary>Starts the runs a crash cut short (the watchdog asks at every check); returns how many.</summary>
    public const string ResumeJobs = "jobs.resume";
    /// <summary>What a running job is doing right now: its phase, its processes, the latest lines.</summary>
    public const string JobActivity = "jobs.activity";
    /// <summary>Checks the .gz files of the job's destinations instead of copying (administrators only).</summary>
    public const string VerifyArchive = "jobs.verify";
    /// <summary>Microsoft 365 accounts of the service: list, add or sign in again, remove, and browse OneDrives and sites.</summary>
    public const string M365Accounts = "m365.accounts";
    public const string M365Save = "m365.save";
    public const string M365Delete = "m365.delete";
    public const string M365Browse = "m365.browse";
    /// <summary>Accounts for Windows shares: list (with where each is used), add or change, remove, check against its servers.</summary>
    public const string NetAccounts = "net.accounts";
    public const string NetSave = "net.save";
    public const string NetDelete = "net.delete";
    public const string NetTest = "net.test";
    public const string ExportJobs = "jobs.export";
    public const string ImportJobs = "jobs.import";
    public const string ApiSettings = "api.settings";
    public const string ApiSave = "api.save";
    public const string ApiKeyCreate = "api.key.create";
    public const string ApiKeyDelete = "api.key.delete";
    /// <summary>For a console agent running as SYSTEM or administrator: switches the API on and makes it a key.</summary>
    public const string ApiProvision = "api.provision";

    public static bool IsReadOnly(string command) => command is Status or ListJobs or History or AddonsList;
}

public sealed class PipeRequest
{
    public string Command { get; set; } = "";
    /// <summary>Language of the client, for messages the service writes.</summary>
    public string? Lang { get; set; }
    public JsonElement? Payload { get; set; }
}

public sealed class PipeResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public JsonElement? Payload { get; set; }
}

public sealed class IdRequest
{
    public Guid Id { get; set; }
}

/// <summary>Runs a job now; an <see cref="IdRequest"/> of older clients reads as one without the full check.</summary>
public sealed class RunRequest
{
    public Guid Id { get; set; }
    /// <summary>The copy engine reads the whole destination rather than its saved list of it.</summary>
    public bool FullCheck { get; set; }
    /// <summary>Started by agscopy.exe: the run's trigger says so.</summary>
    public bool FromCommandLine { get; set; }
}

public sealed class BoolRequest
{
    public bool Value { get; set; }
}

public sealed class PathTestRequest
{
    public JobEndpoint Endpoint { get; set; } = new();
    /// <summary>Job being edited: a password left blank means "keep the stored one".</summary>
    public Guid? JobId { get; set; }
    public bool IsDestination { get; set; }
}

public sealed class PathTestResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";

    /// <summary>SFTP: the fingerprint of the key the server presented, to record with the endpoint.</summary>
    public string? HostKey { get; set; }
}

public sealed class PathListRequest
{
    public JobEndpoint Endpoint { get; set; } = new();
    public Guid? JobId { get; set; }
    public bool IsDestination { get; set; }
    /// <summary>Subfolder to list, relative to the endpoint path ("" = the endpoint itself).</summary>
    public string Relative { get; set; } = "";
}

public sealed class PathListResult
{
    /// <summary>False when the folder could not be read (Message says why).</summary>
    public bool Ok { get; set; }
    public bool Exists { get; set; }
    public string Message { get; set; } = "";
    public List<PathEntry> Entries { get; set; } = [];
    /// <summary>Items in the folder; more than Entries when the listing was cut.</summary>
    public int Total { get; set; }
}

public sealed class VmPointInfo
{
    public DateTime Utc { get; set; }
    public string Kind { get; set; } = "";
    public string Week { get; set; } = "";
    public long BytesChanged { get; set; }
}

public sealed class VmPointsResponse
{
    public List<VmPointInfo> Points { get; set; } = [];

    /// <summary>What is mounted now for the job: the point and its drives.</summary>
    public VmMountResult? Mounted { get; set; }
}

public sealed class VmMountRequest
{
    public Guid Id { get; set; }
    public DateTime Utc { get; set; }
}

public sealed class VmMountResult
{
    public DateTime Utc { get; set; }

    /// <summary>The drives the VM's volumes got ("F:"), read-only.</summary>
    public List<string> Drives { get; set; } = [];
    public string Message { get; set; } = "";
}

public sealed class RestorePointsRequest
{
    public Guid Id { get; set; }
    /// <summary>Which destination of the job to read (0 = the first).</summary>
    public int Destination { get; set; }
}

public sealed class RestoreListRequest
{
    public Guid JobId { get; set; }
    public int Destination { get; set; }
    /// <summary>Version folder stamp of the restore point; null = the current copy.</summary>
    public string? Stamp { get; set; }
    public string Relative { get; set; } = "";
}

public sealed class RestoreStartRequest
{
    public Guid JobId { get; set; }
    public int Destination { get; set; }
    public string? Stamp { get; set; }
    /// <summary>Files and folders to restore, relative to the backup root, '/' separated.</summary>
    public List<string> Items { get; set; } = [];
    /// <summary>Folder to restore into (local or \\server\share); never inside the job's source.</summary>
    public string Target { get; set; } = "";
    public bool Overwrite { get; set; }
}

public sealed class RestoreStatusResponse
{
    public Guid Id { get; set; }
    public bool Running { get; set; }
    /// <summary>Still listing what to restore.</summary>
    public bool Scanning { get; set; }
    public long Files { get; set; }
    public long Bytes { get; set; }
    public long TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public long Skipped { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public string Target { get; set; } = "";
    public List<Robocopy.CopyError> Errors { get; set; } = [];
    public long ErrorCount { get; set; }
}

public sealed class LogRequest
{
    public Guid JobId { get; set; }
    public Guid RunId { get; set; }
}

public sealed class ReportResponse
{
    public string? Html { get; set; }
}

public sealed class ReportBundleResponse
{
    /// <summary>Relative path (index.html, &lt;job&gt;/&lt;run&gt;.html) → page.</summary>
    public Dictionary<string, string> Files { get; set; } = [];
}

public sealed class LogResponse
{
    public string Text { get; set; } = "";
    public bool Truncated { get; set; }
}

public sealed class ServiceStatus
{
    public string Version { get; set; } = "";
    public bool SchedulerPaused { get; set; }
    public List<JobStatus> Jobs { get; set; } = [];
}

public sealed class JobStatus
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public CopyMode Mode { get; set; }
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public Schedule Schedule { get; set; } = new();

    public bool Running { get; set; }

    /// <summary>A backup copy waiting for the job it copies to end.</summary>
    public bool WaitingForJob { get; set; }

    /// <summary>A backup copy: the name of the job it copies.</summary>
    public string? CopyOf { get; set; }
    public DateTime? RunStartedUtc { get; set; }
    public long ProgressFiles { get; set; }
    public long ProgressBytes { get; set; }

    /// <summary>What the run has to copy, once known (0 while it is still looking).</summary>
    public long TotalFiles { get; set; }
    public long TotalBytes { get; set; }

    /// <summary>The run is comparing source and destination before copying.</summary>
    public bool Scanning { get; set; }

    /// <summary>Copying while the totals are still being learned: show what is done, not a percentage.</summary>
    public bool CountsOnly { get; set; }

    /// <summary>While running: the file or folder it is on (copying, listing or looking for links).</summary>
    public string? Current { get; set; }

    public DateTime? NextRunLocal { get; set; }
    public RunRecord? LastRun { get; set; }
}

/// <summary>What a running job is doing right now, for the activity window.</summary>
public sealed class JobActivity
{
    public bool Running { get; set; }
    public DateTime? StartedUtc { get; set; }
    /// <summary>Before the copy: what is being prepared (a <c>activity.phase.*</c> key); null once copying.</summary>
    public string? Phase { get; set; }
    /// <summary>A share, a volume or a folder the phase is about.</summary>
    public string? PhaseDetail { get; set; }
    public long Files { get; set; }
    public long Bytes { get; set; }
    public long TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public bool TotalsKnown { get; set; }
    /// <summary>The file or folder the run is on, whatever it is doing.</summary>
    public string? Current { get; set; }
    public List<WalkActivity> Walks { get; set; } = [];
    public List<ProcessActivity> Processes { get; set; } = [];
    /// <summary>The latest output lines, oldest first.</summary>
    public List<string> Lines { get; set; } = [];
}

public enum ProcessState
{
    Waiting,
    /// <summary>robocopy /L over the process's part, for versions or extras deleted first.</summary>
    Listing,
    /// <summary>Moving to the versions or deleting extras, before copying.</summary>
    Preparing,
    Copying,
    /// <summary>Reading back the .gz files of the destination (archive check).</summary>
    Verifying,
    Done,
}

/// <summary>One robocopy process (or the copy engine) of a running job.</summary>
public sealed class ProcessActivity
{
    public string Label { get; set; } = "";
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public ProcessState State { get; set; }
    /// <summary>The last file or folder it reported.</summary>
    public string? Current { get; set; }
    public long Files { get; set; }
    public long Bytes { get; set; }
    public long Errors { get; set; }
    /// <summary>Threads it copies with: robocopy's /MT, or the copy engine's workers.</summary>
    public int Threads { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public int? ExitCode { get; set; }
}

/// <summary>The walk of a share looking for links, or of a copy-engine run comparing both trees; either may go on while the copy runs.</summary>
public sealed class WalkActivity
{
    public string Source { get; set; } = "";
    public long Folders { get; set; }
    public int Links { get; set; }
    public bool Done { get; set; }
    public string? Current { get; set; }

    /// <summary>A copy-engine run comparing source and destination while it copies, rather than a look for links.</summary>
    public bool Compare { get; set; }
    public long FilesToCopy { get; set; }
    public long BytesToCopy { get; set; }

    /// <summary>A mirror removing from the destination what the source no longer has: files and folders done of the total.</summary>
    public bool RemovingExtras { get; set; }
    public bool ExtrasRemoved { get; set; }
    public long Extras { get; set; }
    public long ExtrasDone { get; set; }
    public long ExtraFilesDeleted { get; set; }
    public string? ExtraCurrent { get; set; }
}

/// <summary>An optional part of AGS-Copy (the Azure VM add-on), and whether it is on this computer.</summary>
public sealed class AddonInfo
{
    public string Name { get; set; } = "";
    public bool Installed { get; set; }
    public string? Version { get; set; }

    /// <summary>Installed here once: the service installs it again after an upgrade.</summary>
    public bool Wanted { get; set; }

    /// <summary>This build can install it (not a developer or portable build).</summary>
    public bool Available { get; set; }

    /// <summary>Why it is there but not loaded (another version, another package).</summary>
    public string? Problem { get; set; }
}

public sealed class AddonInstallRequest
{
    public string Name { get; set; } = "";

    /// <summary>The add-on's zip on this computer (or a share), for computers that cannot reach the releases.</summary>
    public string? File { get; set; }
}
