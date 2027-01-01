using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Service;

/// <summary>
/// The HTTP API for other programs on this computer (a monitoring agent, a backup console's agent, a script):
/// http://127.0.0.1:port/api/v1/, JSON in and out. It answers only on the loopback address, and every request
/// needs a key (header "Authorization: Bearer agsc_…" or "X-Api-Key: agsc_…"); a key with the Read scope cannot
/// start or stop anything. Off until switched on in the GUI.
///
///   GET  status                         the service and every job, as the tray sees them
///   GET  jobs                           every job's state, last run and next run
///   GET  jobs/{id}                      one job: state and settings (no password)
///   GET  jobs/{id}/runs?limit=N         its runs, newest first
///   GET  jobs/{id}/runs/{run}           one run
///   GET  jobs/{id}/runs/{run}/report    its report (HTML)
///   GET  jobs/{id}/runs/{run}/log       its log (text)
///   GET  jobs/{id}/activity             what a running job is doing
///   GET  runs?since=ISO-8601&amp;limit=N    the runs of every job since then, newest first
///   POST jobs/{id}/run[?fullCheck=true] start it (Run scope)
///   POST jobs/{id}/stop                 stop it (Run scope)
///   POST jobs/{id}/verify               check its archive (Run scope)
/// </summary>
public sealed class ApiServer(
    ServiceSettings settings,
    ApiKeys keys,
    JobStore store,
    HistoryStore history,
    ReportStore reports,
    JobExecutor executor,
    Scheduler scheduler,
    ILogger<ApiServer> log) : BackgroundService
{
    private static readonly string Version =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    private readonly SemaphoreSlim _restart = new(0);

    /// <summary>Why the API is on but does not answer; null when it answers or is off.</summary>
    public string? Error { get; private set; }

    public static string UrlFor(int port) => $"http://127.0.0.1:{port}/api/v1/";

    /// <summary>False in the portable build: the API belongs to the installed service.</summary>
    public static bool Available { get; set; }

    /// <summary>The settings changed: listen again with them.</summary>
    public void Restart() => _restart.Release();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!Available) return;
        while (!ct.IsCancellationRequested)
        {
            int port;
            bool enabled;
            lock (settings)
            {
                enabled = settings.ApiEnabled;
                port = settings.ApiPort;
            }
            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var serving = enabled ? ServeAsync(port, round.Token) : Task.CompletedTask;
            try
            {
                await _restart.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }
            round.Cancel();
            try
            {
                await serving;
            }
            catch (Exception e) when (e is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task ServeAsync(int port, CancellationToken ct)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
            Error = null;
            log.LogInformation("API listening on {Url}", UrlFor(port));
        }
        catch (Exception e) when (e is HttpListenerException or InvalidOperationException)
        {
            Error = e.Message;
            log.LogError(e, "The API cannot listen on port {Port}", port);
            return;
        }
        using var stop = ct.Register(() => { try { listener.Stop(); } catch (ObjectDisposedException) { } });
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }
            _ = Task.Run(() => HandleAsync(context), CancellationToken.None);
        }
        log.LogInformation("API stopped");
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var (status, body, type) = await AnswerAsync(context.Request);
            response.StatusCode = status;
            response.ContentType = type;
            response.Headers["Cache-Control"] = "no-store";
            var bytes = Encoding.UTF8.GetBytes(body);
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "API request {Method} {Url} failed", context.Request.HttpMethod, context.Request.Url?.AbsolutePath);
            try { response.StatusCode = 500; } catch (InvalidOperationException) { }
        }
        finally
        {
            try { response.Close(); } catch (Exception) { }
        }
    }

    private const string JsonType = "application/json; charset=utf-8";

    private static (int, string, string) Json(int status, object? value) => (status, JsonSerializer.Serialize(value, AgsCopy.Core.Json.Options), JsonType);

    private static (int, string, string) Fail(int status, string message) => Json(status, new { error = message });

    internal async Task<(int Status, string Body, string Type)> AnswerAsync(HttpListenerRequest request)
    {
        // http.sys takes connections on every address and sorts them by name: one from another computer that names
        // 127.0.0.1 would get here. Only this computer is served.
        if (request.RemoteEndPoint is not { } remote || !IPAddress.IsLoopback(remote.Address))
            return Fail(403, "Only programs on this computer may use the API.");
        // A page in a browser could reach 127.0.0.1 too, through a name it resolves there: only the address itself is served.
        var host = request.Headers["Host"] ?? "";
        if (!host.StartsWith("127.0.0.1", StringComparison.Ordinal) && !host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
            return Fail(421, "Use http://127.0.0.1.");
        var secret = request.Headers["X-Api-Key"];
        if (secret == null && request.Headers["Authorization"] is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) secret = auth[7..].Trim();
        if (keys.Find(secret) is not { } key)
        {
            await Task.Delay(200); // guessing keys stays slow
            return Fail(401, "A valid API key is required (header Authorization: Bearer <key>).");
        }

        var path = (request.Url?.AbsolutePath ?? "").Trim('/');
        if (!path.StartsWith("api/v1", StringComparison.OrdinalIgnoreCase)) return Fail(404, "Not found.");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[2..];
        var method = request.HttpMethod.ToUpperInvariant();
        var query = request.QueryString;
        int Limit(int fallback, int max) => int.TryParse(query["limit"], out var n) && n > 0 ? Math.Min(n, max) : fallback;

        if (method == "GET")
        {
            switch (parts)
            {
                case ["status"]:
                    return Json(200, new
                    {
                        version = Version,
                        computer = Environment.MachineName,
                        status = StatusBuilder.Build(store, history, executor, scheduler, Version),
                    });
                case ["jobs"]:
                    return Json(200, StatusBuilder.Build(store, history, executor, scheduler, Version).Jobs);
                case ["runs"]:
                {
                    var since = DateTime.TryParse(query["since"], null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var s)
                        ? s : DateTime.UtcNow.AddDays(-1);
                    var runs = store.All().SelectMany(j => history.List(j.Id)).Where(r => r.StartUtc >= since || r.EndUtc >= since)
                        .OrderByDescending(r => r.StartUtc).Take(Limit(1000, 10000)).ToList();
                    return Json(200, runs);
                }
            }
            if (parts.Length >= 2 && parts[0] == "jobs")
            {
                if (!Guid.TryParse(parts[1], out var id) || store.Get(id) is not { } job) return Fail(404, "No such job.");
                switch (parts[2..])
                {
                    case []:
                        return Json(200, new
                        {
                            status = StatusBuilder.Build(store, history, executor, scheduler, Version).Jobs.FirstOrDefault(j => j.Id == id),
                            job = JobStore.ForViewer(job),
                        });
                    case ["runs"]:
                        return Json(200, history.List(id, Limit(50, HistoryStore.MaxRunsPerJob)));
                    case ["activity"]:
                        return Json(200, executor.Running(id)?.Snapshot());
                    case ["runs", var r, .. var rest] when Guid.TryParse(r, out var runId):
                        if (history.Find(id, runId) is not { } run) return Fail(404, "No such run.");
                        switch (rest)
                        {
                            case []:
                                return Json(200, run);
                            case ["report"]:
                                return reports.ReadRun(id, runId) is { } html ? (200, html, "text/html; charset=utf-8") : Fail(404, "No report for this run.");
                            case ["log"]:
                                return (200, executor.ReadLog(id, runId, settings.Language).Text, "text/plain; charset=utf-8");
                        }
                        break;
                }
            }
            return Fail(404, "Not found.");
        }

        if (method == "POST" && parts is ["jobs", var jobId, var action])
        {
            if (key.Scope != ApiScope.Run) return Fail(403, "This key may only read.");
            if (!Guid.TryParse(jobId, out var id) || store.Get(id) is not { } job) return Fail(404, "No such job.");
            log.LogInformation("API key {Name}: {Action} {Job}", key.Name, action, job.Name);
            switch (action)
            {
                case "run":
                    return executor.TryStart(job, RunTrigger.Api, string.Equals(query["fullCheck"], "true", StringComparison.OrdinalIgnoreCase))
                        ? Json(202, new { started = true }) : Fail(409, "The job is already running.");
                case "verify":
                    return executor.TryStart(job, RunTrigger.Verify) ? Json(202, new { started = true }) : Fail(409, "The job is already running.");
                case "stop":
                    return Json(200, new { stopped = executor.Cancel(id) });
            }
            return Fail(404, "Not found.");
        }
        return Fail(405, "Method not allowed.");
    }
}
