using System.Collections.Concurrent;
using System.Diagnostics;
using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;
using AgsCopy.Core.Sync;

namespace AgsCopy.Service;

/// <summary>
/// Points of Azure VM backups mounted read-only in Windows, to take single files from them: the week's .vhd for
/// its latest point, a differencing .vhd (written in the data folder) for an earlier one. One point per job at a
/// time; everything is dismounted when the service stops, and a backup of the job waits for its dismount.
/// </summary>
public sealed class VmMounts(JobStore store, ILogger<VmMounts> log) : IDisposable
{
    private sealed class Mount
    {
        public required VmMountResult Result { get; init; }
        public List<string> Images { get; } = [];
        public List<string> Temporary { get; } = [];
        public List<NetworkShare.Lease> Leases { get; } = [];
    }

    private readonly ConcurrentDictionary<Guid, Mount> _mounts = new();

    public bool IsMounted(Guid jobId) => _mounts.ContainsKey(jobId);

    private static string WorkDir(Guid jobId) => Path.Combine(AppPaths.DataDir, "vm-restore", jobId.ToString("N"));

    private (CopyJob Job, AzureVmLocation Vm, string Root) Locate(Guid jobId, string? lang)
    {
        var job = store.Get(jobId) ?? throw new ServiceException(Loc.Tl(lang, "err.nojob"));
        var vm = job.Sources.Count == 1 ? AzureVmLocation.TryParse(job.Sources[0].Path) : null;
        if (vm == null || job.Destinations.Count != 1) throw new ServiceException(Loc.Tl(lang, "err.vm.notvm"));
        return (job, vm, VmImageBackup.VmFolder(PathUtil.NormalizeDir(job.Destinations[0].Path), vm));
    }

    public VmPointsResponse Points(Guid jobId, string? lang)
    {
        var (job, _, root) = Locate(jobId, lang);
        using var leases = new Leases(JobExecutor.Connect(job, null, lang));
        var manifest = VmImageBackup.Load(root) ?? new VmManifest();
        return new VmPointsResponse
        {
            Points = manifest.Weeks.SelectMany(w => w.Points.Select(p => new VmPointInfo { Utc = p.Utc, Kind = p.Kind, Week = w.Folder, BytesChanged = p.BytesChanged }))
                .OrderByDescending(p => p.Utc).ToList(),
            Mounted = _mounts.TryGetValue(jobId, out var m) ? m.Result : null,
        };
    }

    public VmMountResult MountPoint(VmMountRequest req, string? lang)
    {
        Unmount(req.Id);
        var (job, _, root) = Locate(req.Id, lang);
        var manifest = VmImageBackup.Load(root) ?? throw new ServiceException(Loc.Tl(lang, "err.vm.nopoints"));
        var week = manifest.Weeks.FirstOrDefault(w => w.Points.Any(p => p.Utc == req.Utc)) ?? throw new ServiceException(Loc.Tl(lang, "err.vm.nopoints"));
        var mount = new Mount { Result = new VmMountResult { Utc = req.Utc } };
        _mounts[req.Id] = mount;
        try
        {
            // The share stays connected while the disks are mounted from it.
            mount.Leases.AddRange(JobExecutor.Connect(job, null, lang));
            var work = WorkDir(req.Id);
            foreach (var disk in week.Disks)
            {
                var image = VmImageBackup.PointDisk(root, week, disk, req.Utc, work);
                if (image.StartsWith(work, StringComparison.OrdinalIgnoreCase)) mount.Temporary.Add(image);
                mount.Result.Drives.AddRange(Attach(image));
                mount.Images.Add(image);
            }
            mount.Result.Message = Loc.Fl(lang, mount.Result.Drives.Count > 0 ? "vm.mounted" : "vm.mounted.nodrives", string.Join("  ", mount.Result.Drives));
            log.LogInformation("Job {Name}: point {Point:u} mounted read-only on {Drives}", job.Name, req.Utc, string.Join(", ", mount.Result.Drives));
            return mount.Result;
        }
        catch
        {
            Unmount(req.Id);
            throw;
        }
    }

    public void Unmount(Guid jobId)
    {
        if (!_mounts.TryRemove(jobId, out var m)) return;
        foreach (var image in m.Images)
        {
            try
            {
                PowerShell($"Dismount-DiskImage -ImagePath {Quote(image)} | Out-Null");
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                log.LogWarning("Cannot dismount {Image}: {Message}", image, e.Message);
            }
        }
        foreach (var file in m.Temporary)
        {
            try { File.Delete(file); } catch (IOException) { }
        }
        foreach (var l in m.Leases) l.Dispose();
    }

    public void Dispose()
    {
        foreach (var id in _mounts.Keys.ToList()) Unmount(id);
    }

    /// <summary>Mounts a .vhd read-only; partitions Windows gave no letter get one. Returns the drives ("F:\").</summary>
    private static List<string> Attach(string image)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $disk = Mount-DiskImage -ImagePath {{Quote(image)}} -Access ReadOnly -PassThru | Get-Disk
            # Windows Server keeps new disks offline (SAN policy): brought online, still read-only.
            if ($disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $false; $disk = Get-Disk -Number $disk.Number }
            Get-Partition -DiskNumber $disk.Number | Where-Object { -not $_.DriveLetter -and $_.Size -gt 1GB -and $_.Type -ne 'Reserved' } |
                ForEach-Object { try { $_ | Add-PartitionAccessPath -AssignDriveLetter } catch { } }
            Get-Partition -DiskNumber $disk.Number | Where-Object { $_.DriveLetter } | ForEach-Object { "$($_.DriveLetter):\" }
            """;
        return PowerShell(script).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    private static string PowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(TimeSpan.FromMinutes(5))) p.Kill(true);
        if (p.ExitCode != 0) throw new IOException(error.Trim().Length > 0 ? error.Trim() : "powershell exit code " + p.ExitCode);
        return output.Result;
    }

    private sealed class Leases(List<NetworkShare.Lease> list) : IDisposable
    {
        public void Dispose()
        {
            foreach (var l in list) l.Dispose();
        }
    }
}
