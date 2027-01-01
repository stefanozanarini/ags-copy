using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Core.Addons;

/// <summary>How a VM backup went, for the history and the report.</summary>
public sealed class VmBackupResult
{
    public string Kind { get; set; } = "";
    public long BytesChanged { get; set; }
    public long BytesDownloaded { get; set; }
    public int BlocksRepaired { get; set; }
    public int WeeksRemoved { get; set; }
    public List<string> Notes { get; set; } = [];
}

/// <summary>What a VM backup needs from the service: the VM, where it goes, and the job's settings.</summary>
public sealed class VmBackupRequest
{
    public required AzureVmLocation Vm { get; init; }
    public required string Destination { get; init; }

    /// <summary>Tags the job's snapshots, so only those are ever deleted.</summary>
    public required string JobTag { get; init; }

    /// <summary>A token for Azure Resource Manager (https://management.azure.com), from the job's app account.</summary>
    public required Func<CancellationToken, Task<string>> ArmToken { get; init; }

    public int RetentionDays { get; init; }
    public int Threads { get; init; } = 8;
    public bool NewWeekNow { get; init; }

    /// <summary>When a run starts a new chain with a full, synthetic or active.</summary>
    public VmBackupOptions Schedule { get; init; } = new();

    /// <summary>How long the run waits for a line that dropped before it stops (and the next run goes on from there).</summary>
    public int LineOutageMinutes { get; init; } = 60;

    /// <summary>A cap on the download in Mbit/s; 0 = none.</summary>
    public double BandwidthMbps { get; init; }

    public Action<string> Log { get; init; } = _ => { };
    public Action<long>? Progress { get; init; }
}

/// <summary>"Check access" of an Azure VM: its disks, and the role actions the app lacks on its resource group.</summary>
public sealed record VmCheck(string VmName, List<(string Name, long SizeBytes)> Disks, List<string> MissingActions);

/// <summary>
/// The Azure VM add-on (AgsCopy.Vm.dll, in addons\vm), which the service loads only when it is installed and matches
/// the SHA-256 the service's build pinned. Everything the service does with VMs goes through here, so a plain
/// installation carries none of it.
/// </summary>
public interface IVmAddon
{
    /// <summary>The add-on's version: it must be the service's own.</summary>
    string Version { get; }

    VmBackupResult Backup(VmBackupRequest request, CancellationToken ct);

    VmCheck Check(AzureVmLocation vm, Func<CancellationToken, Task<string>> armToken);

    /// <summary>The VM's folder in the destination; throws for a name that would not stay inside.</summary>
    string Folder(string destination, AzureVmLocation vm);

    /// <summary>The points kept in the VM's folder, newest first.</summary>
    List<VmPointInfo> Points(string root);

    /// <summary>
    /// The disks of the point at <paramref name="utc"/> as images Windows can mount: the week's .vhd files, or
    /// differencing ones written in <paramref name="workDir"/>. Throws <see cref="FileNotFoundException"/> when there is no such point.
    /// </summary>
    List<string> PointImages(string root, DateTime utc, string workDir);
}
