namespace AgsCopy.Core.Models;

public enum RunOutcome
{
    Running,
    /// <summary>Exit codes 0-3: everything copied (or nothing to do).</summary>
    Success,
    /// <summary>Exit codes 4-7: mismatched files or folders, nothing failed.</summary>
    Warning,
    /// <summary>Exit code 8 or more, or the job could not start.</summary>
    Failed,
    Cancelled,
}

public enum RunTrigger
{
    Manual,
    Scheduled,
    /// <summary>Run again after a crash of the service cut the previous run short.</summary>
    Resumed,
    /// <summary>A check of the .gz files in the destination, nothing copied.</summary>
    Verify,
    /// <summary>Started by another program through the API.</summary>
    Api,
    /// <summary>agscopy.exe, from a prompt, a script or an RMM agent.</summary>
    Command,
    /// <summary>A backup copy started when the job it copies ended.</summary>
    AfterJob,
}

public sealed class RunRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public string JobName { get; set; } = "";
    public RunTrigger Trigger { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public RunOutcome Outcome { get; set; } = RunOutcome.Running;

    /// <summary>All robocopy exit codes of the run OR-ed together.</summary>
    public int ExitCode { get; set; }

    public long FilesCopied { get; set; }
    public long BytesCopied { get; set; }
    public long FilesSkipped { get; set; }
    public long FilesFailed { get; set; }
    public long FilesExtra { get; set; }
    public long DirsExtra { get; set; }

    /// <summary>The files this run saved as .gz: their size in the source, and what was written.</summary>
    public long CompressedOriginal { get; set; }
    public long CompressedStored { get; set; }

    /// <summary>All the .gz files in the destination, measured by a run that read all of it; null otherwise.</summary>
    public long? DestinationCompressedOriginal { get; set; }
    public long? DestinationCompressedStored { get; set; }

    /// <summary>The files in the source, when every part was copied by the engine and read in full; null otherwise.</summary>
    public long? SourceFiles { get; set; }
    public long? SourceBytes { get; set; }
    /// <summary>
    /// The source's files in the destination after the run (their size, and what they take there, measured only
    /// by a full check), when the source totals are known; null otherwise.
    /// </summary>
    public long? DestinationFiles { get; set; }
    public long? DestinationBytes { get; set; }
    public long? DestinationStored { get; set; }
    /// <summary>Set when the destination totals come from the index: the full check it was last rebuilt by.</summary>
    public DateTime? DestinationIndexUtc { get; set; }

    /// <summary>Destination files and folders moved to the versions folder before the copy.</summary>
    public long VersionsArchived { get; set; }

    /// <summary>Distinct paths robocopy reported an error for.</summary>
    public long Errors { get; set; }

    public string? Message { get; set; }

    /// <summary>File name of the log inside the job's log folder.</summary>
    public string? LogFile { get; set; }

    /// <summary>File name of the HTML report inside the job's report folder.</summary>
    public string? ReportFile { get; set; }

    public TimeSpan Duration => (EndUtc ?? DateTime.UtcNow) - StartUtc;
}
