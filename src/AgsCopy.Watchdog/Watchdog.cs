using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using AgsCopy.Core;
using AgsCopy.Core.Ipc;
using Microsoft.Win32;

namespace AgsCopy.Watchdog;

/// <summary>
/// Separate service that keeps the AGS-Copy service alive: starts it when it stays stopped and
/// kills and restarts it when it stays running without answering on its pipe. Crashes are also
/// covered by the service's own recovery actions; this catches hangs and stops that those miss.
/// To stop AGS-Copy on purpose, stop this service first (or set AGS-Copy to Disabled).
/// </summary>
public sealed class Watchdog(ILogger<Watchdog> log) : BackgroundService
{
    public const string ServiceName = "AGS-Copy-Watchdog";
    private static readonly TimeSpan Interval = ReadInterval();
    private readonly WatchdogPolicy _policy = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        log.LogInformation("Watching the {Service} service every {Interval}.", AppPaths.ServiceName, Interval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var health = await ProbeAsync(ct);
                if (health == ServiceHealth.Healthy) await ResumeAsync(ct);
                switch (_policy.Next(health))
                {
                    case WatchdogAction.Start:
                        log.LogWarning("{Service} is stopped: starting it.", AppPaths.ServiceName);
                        Start();
                        break;
                    case WatchdogAction.Restart:
                        log.LogWarning("{Service} is {Health}: killing and restarting it.", AppPaths.ServiceName, health);
                        KillAndRestart();
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Watchdog check failed.");
            }
            await Task.Delay(Interval, ct).ContinueWith(_ => { });
        }
    }

    /// <summary>Registry key, writable by administrators only, with the interval between two checks.</summary>
    public const string SettingsKey = @"SOFTWARE\AGS-Copy\Watchdog";

    /// <summary>
    /// One minute, unless HKLM\SOFTWARE\AGS-Copy\Watchdog IntervalSeconds (DWORD, 5 to 3600) says
    /// otherwise: the end-to-end test shortens it so it does not wait minutes for a restart.
    /// Read once, when the watchdog starts.
    /// </summary>
    private static TimeSpan ReadInterval()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SettingsKey);
            if (key?.GetValue("IntervalSeconds") is int s) return TimeSpan.FromSeconds(Math.Clamp(s, 5, 3600));
        }
        catch (Exception)
        {
            // Unreadable: the default.
        }
        return TimeSpan.FromMinutes(1);
    }

    private static async Task<ServiceHealth> ProbeAsync(CancellationToken ct)
    {
        if (SetupRunning()) return ServiceHealth.Ignored;
        using var sc = Find();
        if (sc == null || sc.StartType == ServiceStartMode.Disabled) return ServiceHealth.Ignored;
        switch (sc.Status)
        {
            case ServiceControllerStatus.Stopped:
                return ServiceHealth.Stopped;
            case ServiceControllerStatus.Running:
                break;
            default:
                return ServiceHealth.Changing;
        }
        try
        {
            var status = await PipeClient.CallAsync<ServiceStatus>(Commands.Status, timeout: TimeSpan.FromSeconds(30), ct: ct);
            return status != null ? ServiceHealth.Healthy : ServiceHealth.Unresponsive;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ServiceHealth.Unresponsive;
        }
    }

    /// <summary>
    /// Asks the service to run again the jobs a crash cut short (it knows which: their last run was
    /// still marked as running when it started).
    /// </summary>
    private async Task ResumeAsync(CancellationToken ct)
    {
        try
        {
            var started = await PipeClient.CallAsync<int>(Commands.ResumeJobs, timeout: TimeSpan.FromSeconds(30), ct: ct);
            if (started > 0) log.LogWarning("{Count} job(s) cut short by a crash of {Service} started again.", started, AppPaths.ServiceName);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Cannot ask {Service} to resume interrupted jobs.", AppPaths.ServiceName);
        }
    }

    /// <summary>Since when the setup mutex has been seen without a break.</summary>
    private static DateTime? _setupSince;

    /// <summary>No setup takes this long: any user may create the mutex, and would switch the watchdog off for good.</summary>
    private static readonly TimeSpan LongestSetup = TimeSpan.FromHours(2);

    /// <summary>Windows Installer holds this mutex while a package installs: an upgrade stops the service on purpose.</summary>
    private static bool SetupRunning()
    {
        if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var m))
        {
            m.Dispose();
            _setupSince ??= DateTime.UtcNow;
            return DateTime.UtcNow - _setupSince < LongestSetup;
        }
        _setupSince = null;
        return false;
    }

    private static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void Start()
    {
        using var sc = new ServiceController(AppPaths.ServiceName);
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(2));
    }

    private void KillAndRestart()
    {
        var pid = ProcessId();
        if (pid > 0)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(30_000);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }
        using var sc = new ServiceController(AppPaths.ServiceName);
        sc.Refresh();
        // The service's own recovery action may already be restarting it.
        if (sc.Status == ServiceControllerStatus.Stopped) Start();
        else log.LogInformation("{Service} is {Status} after the kill.", AppPaths.ServiceName, sc.Status);
    }

    private static int ProcessId()
    {
        using var searcher = new ManagementObjectSearcher($"SELECT ProcessId FROM Win32_Service WHERE Name = '{AppPaths.ServiceName}'");
        foreach (ManagementObject o in searcher.Get())
            using (o)
                return Convert.ToInt32(o["ProcessId"]);
        return 0;
    }
}
