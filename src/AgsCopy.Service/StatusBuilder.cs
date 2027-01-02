using AgsCopy.Core.Ipc;

namespace AgsCopy.Service;

/// <summary>The state of every job, for the GUI and the tray (pipe) and for other programs (API).</summary>
public static class StatusBuilder
{
    public static ServiceStatus Build(JobStore store, HistoryStore history, JobExecutor executor, Scheduler scheduler, string version)
    {
        var status = new ServiceStatus { Version = version, SchedulerPaused = scheduler.Paused };
        foreach (var job in store.All())
        {
            var running = executor.Running(job.Id);
            status.Jobs.Add(new JobStatus
            {
                Id = job.Id,
                Name = job.Name,
                Enabled = job.Enabled,
                Mode = job.Mode,
                Source = job.SourceSummary,
                Destination = job.DestinationSummary,
                Schedule = job.Schedule,
                Running = running != null,
                WaitingForJob = executor.IsWaiting(job.Id),
                CopyOf = job.CopyOf is { } c ? store.Get(c.JobId)?.Name ?? "?" : null,
                RunStartedUtc = running?.Record.StartUtc,
                ProgressFiles = running?.Files ?? 0,
                ProgressBytes = running?.Bytes ?? 0,
                TotalFiles = running?.TotalFiles ?? 0,
                TotalBytes = running?.TotalBytes ?? 0,
                Scanning = running?.Scanning ?? false,
                CountsOnly = running is { TotalsKnown: false },
                Current = running?.Current(),
                NextRunLocal = scheduler.NextRun(job),
                LastRun = running == null ? history.Last(job.Id) : history.List(job.Id, 2).Skip(1).FirstOrDefault(),
            });
        }
        return status;
    }
}
