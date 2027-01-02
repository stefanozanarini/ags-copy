using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Service;

/// <summary>Serves the GUI and the tray over the named pipe.</summary>
public sealed class PipeServer(
    JobStore store,
    HistoryStore history,
    ReportStore reports,
    ServiceSettings settings,
    JobExecutor executor,
    Scheduler scheduler,
    RestoreManager restore,
    VmMounts vmMounts,
    Addons addons,
    M365Accounts m365,
    NetworkAccounts network,
    JobTransfer transfer,
    ApiKeys apiKeys,
    ApiServer api,
    ILogger<PipeServer> log) : BackgroundService
{
    private static readonly string Version =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    /// <summary>The longest request taken: a job import with its file is a few hundred KB.</summary>
    private const int MaxRequestBytes = 16 * 1024 * 1024;

    /// <summary>Requests served at once; a client that sends nothing, or reads nothing, is dropped after <see cref="IoTimeout"/>.</summary>
    private const int MaxClients = 32;

    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _clients = new(MaxClients);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // The first instance must be this service's own: a program that created the name while the service was
        // stopped would otherwise get part of the connections (and what the GUI sends on them).
        var owned = false;
        // Loads what the admin check needs now, not while it impersonates a client (see ClientIsAdministrator).
        using (var self = WindowsIdentity.GetCurrent())
            _ = self.IsSystem | new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator) | self.IsAnonymous;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    Pipe.Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (owned ? 0 : PipeOptions.FirstPipeInstance), 0, 0, Security());
                owned = true;
            }
            catch (Exception e)
            {
                if (!owned && e is UnauthorizedAccessException or IOException)
                    log.LogError("The pipe {Pipe} already exists: another program created it, the GUI cannot reach the service until it is closed.", Pipe.Name);
                else
                    log.LogError(e, "Cannot create the pipe");
                await Task.Delay(5000, ct);
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync();
                break;
            }
            if (!_clients.Wait(0))
            {
                await server.DisposeAsync(); // too many at once: the client gets no answer and tries again
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(server, ct);
                }
                finally
                {
                    _clients.Release();
                }
            }, ct);
        }
    }

    /// <summary>
    /// Everyone logged on interactively may connect (the tray runs unelevated); what each caller
    /// may do is decided per request.
    /// </summary>
    private static PipeSecurity Security()
    {
        var s = new PipeSecurity();
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return s;
    }

    private async Task HandleAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await using var _ = server;
        var response = new PipeResponse();
        try
        {
            var line = await ReadRequestAsync(server, ct);
            if (line == null) return;
            var request = JsonSerializer.Deserialize<PipeRequest>(line, Json.Options) ?? throw new ServiceException("Invalid request");

            var admin = Commands.IsReadOnly(request.Command) ? ClientIsAdministrator(server, null) : ClientIsAdministrator(server, request.Command);
            if (!Commands.IsReadOnly(request.Command))
            {
                if (!admin) throw new ServiceException(Loc.Tl(request.Lang, "err.admin"));
                RememberLanguage(request.Lang);
            }

            var payload = await DispatchAsync(request, admin, ct);
            response.Ok = true;
            response.Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, Json.Options);
        }
        catch (ServiceException e)
        {
            response.Error = e.Message;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            log.LogError(e, "Request failed");
            response.Error = e.Message;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(IoTimeout);
            var writer = new StreamWriter(server, new UTF8Encoding(false), 65536, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json.Options).AsMemory(), timeout.Token);
            await writer.FlushAsync(timeout.Token);
            // Until the client has read the answer; one that never reads is dropped (disposing ends the wait).
            await Task.Run(server.WaitForPipeDrain, CancellationToken.None).WaitAsync(IoTimeout, ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            // The client went away, or kept the connection without reading.
        }
    }

    /// <summary>One line, at most <see cref="MaxRequestBytes"/>, within <see cref="IoTimeout"/>; null when the client sent nothing.</summary>
    private static async Task<string?> ReadRequestAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IoTimeout);
        var data = new MemoryStream();
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                var n = await server.ReadAsync(buffer, timeout.Token);
                if (n == 0) break;
                var end = Array.IndexOf(buffer, (byte)'\n', 0, n);
                data.Write(buffer, 0, end < 0 ? n : end);
                if (end >= 0) break;
                if (data.Length > MaxRequestBytes) throw new ServiceException("Request too large");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("Request not received in time");
        }
        if (data.Length == 0) return null;
        return Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length).TrimEnd('\r');
    }

    private async Task<object?> DispatchAsync(PipeRequest req, bool admin, CancellationToken ct)
    {
        var lang = req.Lang;
        T P<T>() => req.Payload is { } p ? p.Deserialize<T>(Json.Options) ?? throw new ServiceException("Missing payload") : throw new ServiceException("Missing payload");
        CopyJob Job(Guid id) => store.Get(id) ?? throw new ServiceException(Loc.Tl(lang, "err.nojob"));

        switch (req.Command)
        {
            case Commands.Status:
                return Status();

            case Commands.ListJobs:
                return store.All().Select(j => admin ? JobStore.Sanitize(j) : JobStore.ForViewer(j)).ToList();

            case Commands.History:
                return history.List(P<IdRequest>().Id, 100);

            case Commands.GetJob:
                return JobStore.Sanitize(Job(P<IdRequest>().Id));

            case Commands.SaveJob:
            {
                var job = store.PrepareCopy(P<CopyJob>(), lang);
                // Checked with the network accounts' users in place, as the run will connect.
                var errors = JobValidator.Validate(network.Apply(job, lang), lang);
                errors.AddRange(m365.Check(job, lang));
                if (errors.Count > 0) throw new ServiceException(string.Join(Environment.NewLine, errors));
                return JobStore.Sanitize(store.Save(job, lang));
            }

            case Commands.DeleteJob:
            {
                var id = P<IdRequest>().Id;
                executor.Cancel(id);
                store.Delete(id);
                history.DeleteJob(id);
                reports.DeleteJob(id);
                return null;
            }

            case Commands.Preview:
            {
                var job = P<CopyJob>();
                return await executor.PreviewAsync(job, store.Get(job.Id), lang, ct);
            }

            case Commands.RunJob:
            {
                var r = P<RunRequest>();
                if (!executor.TryStart(Job(r.Id), r.FromCommandLine ? RunTrigger.Command : RunTrigger.Manual, r.FullCheck))
                    throw new ServiceException(Loc.Tl(lang, "err.running"));
                return null;
            }

            case Commands.VerifyArchive:
                if (!executor.TryStart(Job(P<IdRequest>().Id), RunTrigger.Verify))
                    throw new ServiceException(Loc.Tl(lang, "err.running"));
                return null;

            case Commands.JobActivity:
                return executor.Running(P<IdRequest>().Id)?.Snapshot() ?? new JobActivity();

            case Commands.CancelJob:
                executor.Cancel(P<IdRequest>().Id);
                return null;

            case Commands.ReadLog:
            {
                var r = P<LogRequest>();
                return executor.ReadLog(r.JobId, r.RunId, lang);
            }

            case Commands.TestPath:
            {
                var r = P<PathTestRequest>();
                return executor.TestPath(r, store.Get(r.JobId), lang);
            }

            case Commands.RestorePoints:
                return await Task.Run(() => restore.Points(P<RestorePointsRequest>(), lang), ct);

            case Commands.RestoreList:
            {
                var r = P<RestoreListRequest>();
                return await Task.Run(() => restore.List(r, lang), ct);
            }

            case Commands.RestoreStart:
                return new IdRequest { Id = restore.Start(P<RestoreStartRequest>(), lang) };

            case Commands.RestoreStatus:
                return restore.Status(P<IdRequest>().Id, lang);

            case Commands.ResumeJobs:
                return executor.ResumeInterrupted();

            case Commands.VmPoints:
            {
                var id = P<IdRequest>().Id;
                return await Task.Run(() => vmMounts.Points(id, lang), ct);
            }

            case Commands.VmMount:
            {
                var r = P<VmMountRequest>();
                // The backup writes the disks a mount would hold open: one or the other.
                if (executor.Running(r.Id) != null) throw new ServiceException(Loc.Tl(lang, "err.vm.running"));
                return await Task.Run(() => vmMounts.MountPoint(r, lang), ct);
            }

            case Commands.AddonsList:
                return addons.List();

            case Commands.AddonInstall:
            {
                var r = P<AddonInstallRequest>();
                return await addons.InstallAsync(r.Name, r.File, lang, ct);
            }

            case Commands.VmUnmount:
            {
                var id = P<IdRequest>().Id;
                await Task.Run(() => vmMounts.Unmount(id), ct);
                return null;
            }

            case Commands.RestoreCancel:
                return restore.Cancel(P<IdRequest>().Id);

            case Commands.ListPath:
            {
                var r = P<PathListRequest>();
                return executor.ListPath(r, store.Get(r.JobId), lang);
            }

            case Commands.RunReport:
            {
                var r = P<LogRequest>();
                return new ReportResponse { Html = reports.ReadRun(r.JobId, r.RunId) };
            }

            case Commands.ReportBundle:
                return new ReportBundleResponse { Files = reports.Bundle() };

            case Commands.M365Accounts:
                return m365.List();

            case Commands.M365Save:
            {
                var r = P<M365SaveRequest>();
                return await Task.Run(() => m365.Save(r, store.All(), lang), ct);
            }

            case Commands.M365Delete:
                m365.Delete(P<M365AccountRequest>().Id, store.All(), lang);
                return null;

            case Commands.M365Browse:
            {
                var r = P<M365BrowseRequest>();
                return await Task.Run(() => m365.Browse(r, lang), ct);
            }

            case Commands.NetAccounts:
                return network.List(store.All());

            case Commands.NetSave:
                return network.Save(P<NetworkAccountSave>(), store.All(), lang);

            case Commands.NetDelete:
                network.Delete(P<NetworkAccountRequest>().Id, store.All(), lang);
                return null;

            case Commands.NetTest:
            {
                var r = P<NetworkAccountRequest>();
                return await Task.Run(() => network.Test(r.Id, store.All(), lang), ct);
            }

            case Commands.ExportJobs:
                return transfer.Export(P<JobExportRequest>(), lang);

            case Commands.ImportJobs:
            {
                var r = P<JobImportRequest>();
                return await Task.Run(() => transfer.Import(r, lang), ct);
            }

            case Commands.ApiSettings:
                return ApiSettings();

            case Commands.ApiSave:
            {
                var r = P<ApiSaveRequest>();
                if (r.Port is < 1024 or > 65535) throw new ServiceException(Loc.Tl(lang, "err.api.port"));
                lock (settings)
                {
                    settings.ApiEnabled = r.Enabled;
                    settings.ApiOffByUser = !r.Enabled;
                    settings.ApiPort = r.Port;
                    settings.Save();
                }
                api.Restart();
                await Task.Delay(500, ct); // time to listen, so the answer can say whether it does
                return ApiSettings();
            }

            case Commands.ApiKeyCreate:
                return apiKeys.Create(P<ApiKeyCreateRequest>(), lang);

            case Commands.ApiProvision:
            {
                var r = P<ApiProvisionRequest>();
                if (!ApiServer.Available) throw new ServiceException(Loc.Tl(lang, "api.portable"));
                bool start;
                int port;
                lock (settings)
                {
                    if (settings.ApiOffByUser) throw new ServiceException(Loc.Tl(lang, "err.api.offbyuser"));
                    start = !settings.ApiEnabled;
                    port = settings.ApiPort;
                    if (start)
                    {
                        settings.ApiEnabled = true;
                        settings.Save();
                    }
                }
                var made = apiKeys.Replace(new ApiKeyCreateRequest { Name = r.Name, Scope = r.Scope }, lang);
                if (start)
                {
                    api.Restart();
                    await Task.Delay(500, ct);
                }
                log.LogInformation("API provisioned for {Name} ({Scope})", r.Name, r.Scope);
                return new ApiProvisionResponse { Url = ApiServer.UrlFor(port), Port = port, Secret = made.Secret, Error = api.Error };
            }

            case Commands.ApiKeyDelete:
                apiKeys.Delete(P<ApiKeyRequest>().Id);
                return null;

            case Commands.PauseScheduler:
                scheduler.Paused = P<BoolRequest>().Value;
                return null;

            default:
                throw new ServiceException("Unknown command: " + req.Command);
        }
    }

    /// <summary>Reports are written in the language the administrators use.</summary>
    private void RememberLanguage(string? lang)
    {
        if (lang == null || !Loc.Languages.Contains(lang) || lang == settings.Language) return;
        lock (settings)
        {
            settings.Language = lang;
            settings.Save();
        }
        reports.RebuildIndex();
    }

    private ApiSettingsResponse ApiSettings()
    {
        lock (settings)
            return new ApiSettingsResponse
            {
                Available = ApiServer.Available,
                Enabled = settings.ApiEnabled,
                Port = settings.ApiPort,
                Url = ApiServer.UrlFor(settings.ApiPort),
                Error = settings.ApiEnabled ? api.Error : null,
                Keys = apiKeys.List(),
            };
    }

    private ServiceStatus Status() => StatusBuilder.Build(store, history, executor, scheduler, Version);

    /// <summary>
    /// Whether the client runs as SYSTEM or elevated as an administrator, from the token of the connection itself
    /// (clients connect at Identification level). A process id could meanwhile name another process: a client
    /// that hands its connection to a child and exits frees its id for an elevated process.
    /// </summary>
    private bool ClientIsAdministrator(NamedPipeServerStream server, string? command)
    {
        // While impersonating an Identification-level client the thread may open no file, so it may not load an
        // assembly either: inside, only the token is taken (its types loaded beforehand, see ExecuteAsync); the
        // groups are read after.
        WindowsIdentity? identity = null;
        bool admin;
        try
        {
            // The thread's token only: null when the impersonation did not take, never the service's own (SYSTEM).
            server.RunAsClient(() => identity = WindowsIdentity.GetCurrent(ifImpersonating: true));
            admin = identity is { IsAnonymous: false } && (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Cannot identify the pipe client");
            return false;
        }
        finally
        {
            identity?.Dispose();
        }
        if (!admin && command != null) log.LogInformation("Refused {Command}: the pipe client is not an elevated administrator.", command);
        return admin;
    }
}
