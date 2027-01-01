using System.Reflection;
using AgsCopy.Core.Ipc;

namespace AgsCopy.Vm;

/// <summary>The add-on's entry point, which the service creates by name once it has checked the add-on's files.</summary>
public sealed class VmAddon : IVmAddon
{
    public string Version { get; } =
        typeof(VmAddon).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    public VmBackupResult Backup(VmBackupRequest request, CancellationToken ct)
    {
        // A line that drops is waited for, as long as the job says, by every call.
        var line = LinePolicy.ForJob(request.LineOutageMinutes, ct, request.Log);
        var arm = new AzureCompute(new GraphApi(request.ArmToken) { Line = line });
        // The snapshots' data comes with their SAS URLs: no token, and nothing but GET.
        var blobs = new GraphApi(_ => Task.FromResult(""), readOnly: true) { Line = line };
        var platform = new AzureVmPlatform(arm, sas => new SnapshotReader(blobs, sas), request.Vm, request.JobTag, request.Log);
        var backup = new VmImageBackup(request.Log)
        {
            Threads = request.Threads,
            NewWeekNow = request.NewWeekNow,
            Schedule = request.Schedule,
            Progress = request.Progress,
            Throttle = new Throttle(request.BandwidthMbps),
        };
        return backup.Run(platform, request.Destination, request.RetentionDays, DateTime.UtcNow, ct);
    }

    public VmCheck Check(AzureVmLocation vm, Func<CancellationToken, Task<string>> armToken)
    {
        var arm = new AzureCompute(new GraphApi(armToken));
        var info = arm.GetVm(vm);
        List<string> missing;
        try
        {
            missing = arm.MissingActions(vm);
        }
        catch (UnauthorizedAccessException)
        {
            // Some tenants do not let an app read its own permissions: the backup will tell.
            missing = [];
        }
        return new VmCheck(info.Name, info.Disks.Select(d => (d.Name, d.SizeBytes)).ToList(), missing);
    }

    public string Folder(string destination, AzureVmLocation vm) => VmImageBackup.VmFolder(destination, vm.VmName);

    public List<VmPointInfo> Points(string root) =>
        (VmImageBackup.Load(root) ?? new VmManifest()).Weeks
        .SelectMany(w => w.Points.Select(p => new VmPointInfo { Utc = p.Utc, Kind = p.Kind, Week = w.Folder, BytesChanged = p.BytesChanged }))
        .OrderByDescending(p => p.Utc).ToList();

    public List<string> PointImages(string root, DateTime utc, string workDir)
    {
        var manifest = VmImageBackup.Load(root) ?? throw new FileNotFoundException("No backup of the VM", root);
        var week = manifest.Weeks.FirstOrDefault(w => w.Points.Any(p => p.Utc == utc)) ?? throw new FileNotFoundException("No such point", root);
        return week.Disks.Select(d => VmImageBackup.PointDisk(root, week, d, utc, workDir)).ToList();
    }
}
