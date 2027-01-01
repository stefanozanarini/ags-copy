using System.Diagnostics;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;

namespace AgsCopy.Cli;

/// <summary>
/// agscopy: AGS-Copy from a command prompt, a script, a GPO or an RMM agent. It talks to the service over its pipe,
/// as the configuration program does: commands that change something need an administrator or SYSTEM.
/// The exit code of a run is its outcome, so a caller needs nothing else to know how it went.
/// </summary>
public static class Program
{
    public const int Success = 0, Warning = 1, Failed = 2, Cancelled = 3, Refused = 4, NoService = 5, Usage = 64;

    private const string Help = """
        agscopy - AGS-Copy from the command line (talks to the AGS-Copy service)

          agscopy jobs [--json]                         the jobs, their state and last outcome
          agscopy status [<job>] [--json]               the service, or one job
          agscopy run <job> [--wait] [--full-check] [--timeout <minutes>] [--json]
                                                        starts a job; with --wait, waits for it and exits
                                                        with its outcome
          agscopy stop <job>                            stops a running job
          agscopy history <job> [--limit <n>] [--json]  its last runs
          agscopy copy --source <path> --dest <path> [options] [--no-wait] [--json]
                                                        copies now, without a job set up beforehand: the copy
                                                        is kept as a job (--name, by default from the paths),
                                                        run again with the same name it is updated
              --mirror                 the destination becomes identical to the source (deletes extras)
              --compress               compress what is worth it (NTFS, or .gz elsewhere)
              --versions <days>        keep changed and deleted files, for that many days
              --no-vss                 no shadow copy of files held open
              --exclude <pattern>      files to leave out (*.tmp, ...); repeatable
              --exclude-dir <name>     folders to leave out; repeatable
              --source-account <name>  network account (as named in AGS-Copy) for the source share
              --dest-account <name>    likewise for the destination
          agscopy import <file> [--password <p> | --password-env <var> | --password-file <file>] [--new] [--json]
                                                        applies an export (.agscopy): jobs with the same name
                                                        are updated, the others added; --new adds them all as
                                                        new jobs, switched off, as the window does
          agscopy export [<job>...] [-o <file>] [--password <p> | --password-env <var> | --password-file <file>]
                                                        writes the jobs (all by default) to a file or to the
                                                        output; with a password, their passwords too
          agscopy addon list [--json]                   the add-ons (vm: Azure VM backups) and whether installed
          agscopy addon install <name> [--file <zip>]   installs one, downloaded from the releases of this
                                                        version, or from the zip given (computers offline);
                                                        only the package this version was built with is taken
          agscopy version

        <job> is a job's name or id.
        Exit codes: 0 success, 1 warning, 2 failed, 3 cancelled, 4 refused (no such job, already running,
        not an administrator...), 5 the service is not running, 64 wrong command line.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length > 0 && args[0] == InstallerPassword.Command) return InstallerPassword.Store();
        var a = new Args(args);
        Loc.Language = a.Value("--lang") ?? (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? "it" : "en");
        try
        {
            return a.Command switch
            {
                "jobs" => await Jobs(a),
                "status" => await Status(a),
                "run" => await Run(a),
                "stop" => await Stop(a),
                "history" => await History(a),
                "copy" => await Copy(a),
                "import" => await Import(a),
                "export" => await Export(a),
                "addon" or "addons" => await Addon(a),
                "version" => Print(typeof(Program).Assembly.GetName().Version?.ToString(3) ?? ""),
                null or "help" or "-h" or "--help" or "/?" => Print(Help),
                _ => throw new UsageException("Unknown command: " + a.Command),
            };
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine("agscopy help: the commands and their options.");
            return Usage;
        }
        catch (ServiceUnavailableException)
        {
            Console.Error.WriteLine("The AGS-Copy service is not running.");
            return NoService;
        }
        catch (ServiceException e)
        {
            Console.Error.WriteLine(e.Message);
            return Refused;
        }
    }

    private static int Print(string text)
    {
        Console.WriteLine(text);
        return Success;
    }

    private static void Json(object? value) => Console.WriteLine(JsonSerializer.Serialize(value, AgsCopy.Core.Json.Indented));

    private static Task<T?> Call<T>(string command, object? payload = null) => PipeClient.CallAsync<T>(command, payload, TimeSpan.FromMinutes(10));

    private static async Task<ServiceStatus> ServiceStatus() =>
        await Call<ServiceStatus>(Commands.Status) ?? throw new ServiceException("No answer from the service.");

    /// <summary>A job by id, or by name (case ignored).</summary>
    private static async Task<JobStatus> Find(string? which)
    {
        if (string.IsNullOrWhiteSpace(which)) throw new UsageException("Which job? Give its name or id.");
        var jobs = (await ServiceStatus()).Jobs;
        return (Guid.TryParse(which, out var id) ? jobs.FirstOrDefault(j => j.Id == id) : null)
            ?? jobs.FirstOrDefault(j => j.Name.Equals(which.Trim(), StringComparison.CurrentCultureIgnoreCase))
            ?? throw new ServiceException($"No job named {which}.");
    }

    private static async Task<int> Jobs(Args a)
    {
        var jobs = (await ServiceStatus()).Jobs;
        if (a.Flag("--json"))
        {
            Json(jobs);
            return Success;
        }
        foreach (var j in jobs.OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase))
            Console.WriteLine($"{j.Name}\t{(j.Running ? "running" : j.Enabled ? "enabled" : "disabled")}\t{Last(j.LastRun)}\t{j.Id}");
        return Success;
    }

    private static string Last(RunRecord? r) => r == null ? "never run" : $"{r.Outcome} {r.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}";

    private static async Task<int> Status(Args a)
    {
        if (a.Positional.Count == 0)
        {
            var s = await ServiceStatus();
            if (a.Flag("--json")) Json(s);
            else Console.WriteLine($"AGS-Copy {s.Version}: {s.Jobs.Count} jobs, {s.Jobs.Count(j => j.Running)} running{(s.SchedulerPaused ? ", schedule paused" : "")}");
            return Success;
        }
        var j = await Find(a.Positional[0]);
        if (a.Flag("--json")) Json(j);
        else
        {
            Console.WriteLine($"{j.Name} ({j.Id})");
            Console.WriteLine($"  {(j.Running ? $"running: {j.ProgressFiles} files, {j.ProgressBytes} bytes" : j.Enabled ? "enabled" : "disabled")}");
            Console.WriteLine($"  last run: {Last(j.LastRun)}{(j.LastRun?.Message is { Length: > 0 } m ? " - " + m : "")}");
            if (j.NextRunLocal is { } next) Console.WriteLine($"  next run: {next:yyyy-MM-dd HH:mm}");
        }
        return j.LastRun is { } r ? Exit(r.Outcome) : Success;
    }

    private static int Exit(RunOutcome o) => o switch
    {
        RunOutcome.Success or RunOutcome.Running => Success,
        RunOutcome.Warning => Warning,
        RunOutcome.Cancelled => Cancelled,
        _ => Failed,
    };

    private static async Task<int> Run(Args a)
    {
        var job = await Find(a.Positional.FirstOrDefault());
        return await Start(job, a.Flag("--wait"), a.Flag("--full-check"), a.Int("--timeout"), a.Flag("--json"));
    }

    private static async Task<int> Start(JobStatus job, bool wait, bool fullCheck, int? timeoutMinutes, bool json)
    {
        var before = job.LastRun?.Id;
        await Call<object>(Commands.RunJob, new RunRequest { Id = job.Id, FullCheck = fullCheck, FromCommandLine = true });
        if (!wait)
        {
            if (!json) Console.WriteLine($"{job.Name}: started");
            return Success;
        }
        if (!json) Console.WriteLine($"{job.Name}: running...");
        var deadline = timeoutMinutes is { } t ? DateTime.UtcNow.AddMinutes(t) : DateTime.MaxValue;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(watch.Elapsed < TimeSpan.FromSeconds(30) ? 1000 : 5000);
            var now = await Find(job.Id.ToString());
            if (!now.Running && now.LastRun is { } r && r.Id != before && r.Outcome != RunOutcome.Running)
            {
                if (json) Json(r);
                else Console.WriteLine($"{job.Name}: {r.Outcome} - {r.FilesCopied} files copied ({r.BytesCopied} bytes), {r.Errors} errors{(r.Message is { Length: > 0 } m ? Environment.NewLine + m : "")}");
                return Exit(r.Outcome);
            }
            if (DateTime.UtcNow > deadline)
            {
                Console.Error.WriteLine($"{job.Name}: still running after {timeoutMinutes} minutes; stopping it.");
                await Call<object>(Commands.CancelJob, new IdRequest { Id = job.Id });
                return Cancelled;
            }
        }
    }

    private static async Task<int> Stop(Args a)
    {
        var job = await Find(a.Positional.FirstOrDefault());
        await Call<object>(Commands.CancelJob, new IdRequest { Id = job.Id });
        Console.WriteLine($"{job.Name}: stopping");
        return Success;
    }

    private static async Task<int> Addon(Args a)
    {
        switch (a.Positional.FirstOrDefault()?.ToLowerInvariant())
        {
            case "list" or null:
            {
                var list = await Call<List<AddonInfo>>(Commands.AddonsList) ?? [];
                if (a.Flag("--json")) Json(list);
                else
                    foreach (var x in list)
                        Console.WriteLine($"{x.Name}\t{(x.Installed ? "installed " + x.Version : x.Available ? "not installed" : "not available in this build")}{(x.Problem != null ? "\t" + x.Problem : "")}");
                return Success;
            }
            case "install":
            {
                var name = a.Positional.ElementAtOrDefault(1) ?? throw new UsageException("Which add-on? agscopy addon list names them.");
                // The service reads the file itself: a path it can resolve, whatever its own current folder.
                var file = a.Value("--file") is { } f ? Path.GetFullPath(f) : null;
                var info = await Call<AddonInfo>(Commands.AddonInstall, new AddonInstallRequest { Name = name.ToLowerInvariant(), File = file })
                           ?? throw new ServiceException("No answer from the service.");
                if (a.Flag("--json")) Json(info);
                else Console.WriteLine($"{info.Name}: {(info.Installed ? "installed " + info.Version : "installed, loaded at the next start of the service")}");
                return Success;
            }
            default:
                throw new UsageException("agscopy addon list | agscopy addon install <name> [--file <zip>]");
        }
    }

    private static async Task<int> History(Args a)
    {
        var job = await Find(a.Positional.FirstOrDefault());
        var runs = (await Call<List<RunRecord>>(Commands.History, new IdRequest { Id = job.Id }) ?? []).Take(a.Int("--limit") ?? 20).ToList();
        if (a.Flag("--json")) Json(runs);
        else
            foreach (var r in runs)
                Console.WriteLine($"{r.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}\t{r.Outcome}\t{r.Trigger}\t{r.FilesCopied} files\t{r.BytesCopied} bytes\t{r.Errors} errors\t{r.Message}");
        return Success;
    }

    private static async Task<int> Copy(Args a)
    {
        var source = a.Value("--source") ?? throw new UsageException("--source is missing.");
        var dest = a.Value("--dest") ?? a.Value("--destination") ?? throw new UsageException("--dest is missing.");
        var name = a.Value("--name") ?? $"{source} → {dest}";
        var mirror = a.Flag("--mirror");

        var all = await Call<List<CopyJob>>(Commands.ListJobs) ?? [];
        var existing = all.FirstOrDefault(j => j.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        var job = existing != null ? await Call<CopyJob>(Commands.GetJob, new IdRequest { Id = existing.Id }) ?? new CopyJob() : new CopyJob();
        job.Name = name;
        job.Source = new JobEndpoint { Path = source };
        job.ExtraSources = [];
        job.Destination = new JobEndpoint { Path = dest };
        job.ExtraDestinations = [];
        job.Mode = mirror ? CopyMode.Mirror : CopyMode.Copy;
        job.DeletionConfirmed = mirror; // asked for by name on the command line
        job.Schedule = new Schedule { Kind = ScheduleKind.Manual };
        var o = job.Options;
        o.Compress = a.Flag("--compress");
        o.KeepVersions = a.Int("--versions") is > 0;
        if (a.Int("--versions") is > 0 and var days) o.VersionRetentionDays = days;
        o.UseShadowCopy = !a.Flag("--no-vss");
        o.ExcludeFiles = a.Values("--exclude");
        o.ExcludeDirectories = a.Values("--exclude-dir");

        var accountNames = new[] { a.Value("--source-account"), a.Value("--dest-account") };
        if (accountNames.Any(n => n != null))
        {
            var accounts = await Call<List<NetworkAccount>>(Commands.NetAccounts) ?? [];
            string Account(string n) => accounts.FirstOrDefault(x => x.Name.Equals(n, StringComparison.CurrentCultureIgnoreCase))?.Id
                ?? throw new ServiceException($"No network account named {n}.");
            if (accountNames[0] is { } s) job.Source.Account = Account(s);
            if (accountNames[1] is { } d) job.Destination.Account = Account(d);
        }

        var saved = await Call<CopyJob>(Commands.SaveJob, job) ?? throw new ServiceException("The job was not saved.");
        var status = await Find(saved.Id.ToString());
        return await Start(status, !a.Flag("--no-wait"), false, a.Int("--timeout"), a.Flag("--json"));
    }

    private static string? Password(Args a)
    {
        if (a.Value("--password") is { } p) return p;
        if (a.Value("--password-env") is { } v) return Environment.GetEnvironmentVariable(v) ?? throw new UsageException($"The variable {v} is not set.");
        if (a.Value("--password-file") is { } f) return File.ReadLines(f).FirstOrDefault()?.Trim();
        return null;
    }

    private static async Task<int> Import(Args a)
    {
        var path = a.Positional.FirstOrDefault() ?? throw new UsageException("Which file?");
        var content = path == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(path);
        var r = await Call<JobImportResponse>(Commands.ImportJobs, new JobImportRequest { Content = content, FilePassword = Password(a), Apply = !a.Flag("--new") })
            ?? throw new ServiceException("No answer from the service.");
        if (a.Flag("--json"))
        {
            Json(r);
            return Success;
        }
        foreach (var j in r.Jobs)
        {
            Console.WriteLine($"{(j.Updated ? "updated" : "added")}\t{j.Name}\t{j.Id}");
            foreach (var t in j.ToDo) Console.WriteLine("  to do: " + t);
        }
        if (r.HasPasswords && !r.PasswordsImported) Console.WriteLine("The file holds passwords: give --password to import them.");
        return r.Jobs.Any(j => j.ToDo.Count > 0) ? Warning : Success;
    }

    private static async Task<int> Export(Args a)
    {
        var ids = new List<Guid>();
        foreach (var which in a.Positional) ids.Add((await Find(which)).Id);
        var password = Password(a);
        var r = await Call<JobExportResponse>(Commands.ExportJobs, new JobExportRequest { Ids = ids, IncludePasswords = password != null, FilePassword = password })
            ?? throw new ServiceException("No answer from the service.");
        if ((a.Value("-o") ?? a.Value("--output")) is { } file)
        {
            await File.WriteAllTextAsync(file, r.Content);
            Console.Error.WriteLine($"{r.Jobs} jobs written to {file}{(password != null ? ", with their passwords" : "")}.");
        }
        else Console.WriteLine(r.Content);
        return Success;
    }
}

public sealed class UsageException(string message) : Exception(message);

/// <summary>
/// Run by the installer only, as SYSTEM: puts CONFIGPASSWORD where the service takes it from. Windows Installer
/// would write a registry value of its own to the log, hidden property or not; this step's command line is kept
/// out of it. The password is everything after the command on the raw command line, quotes and all, so no
/// character of it needs escaping. Not in the help.
/// </summary>
public static class InstallerPassword
{
    public const string Command = "installer-password";

    public static int Store()
    {
        var line = GetCommandLineW();
        var at = line.IndexOf(" " + Command, StringComparison.Ordinal);
        if (at < 0) return Program.Usage;
        var password = line[(at + Command.Length + 1)..];
        if (password.StartsWith(' ')) password = password[1..];
        if (password.Length == 0) return Program.Usage;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            // SYSTEM and Administrators only, set here before the password goes in: the installer's own permissions
            // on the key are not applied when the key already exists, and it would then inherit Users' read access.
            var security = new System.Security.AccessControl.RegistrySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid, null), System.Security.AccessControl.RegistryRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit, System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            using var key = hklm.CreateSubKey(@"SOFTWARE\AGS-Copy\Setup", Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, security);
            key.SetAccessControl(security);
            key.SetValue("ConfigPassword", password, Microsoft.Win32.RegistryValueKind.String);
            return Program.Success;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Console.Error.WriteLine(e.Message);
            return Program.Refused;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetCommandLineW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetCommandLineWNative();

    private static string GetCommandLineW() => System.Runtime.InteropServices.Marshal.PtrToStringUni(GetCommandLineWNative()) ?? "";
}

/// <summary>The command, its plain arguments, and its --options (with a value, or flags).</summary>
public sealed class Args
{
    private static readonly HashSet<string> Flags = ["--json", "--wait", "--no-wait", "--full-check", "--mirror", "--compress", "--no-vss", "--new"];
    private readonly List<(string Name, string? Value)> _options = [];

    public string? Command { get; }
    public List<string> Positional { get; } = [];

    public Args(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var x = args[i];
            if (x.StartsWith("--") || x == "-o")
            {
                var eq = x.IndexOf('=');
                if (eq > 0) _options.Add((x[..eq], x[(eq + 1)..]));
                else if (Flags.Contains(x)) _options.Add((x, null));
                else if (i + 1 < args.Length) _options.Add((x, args[++i]));
                else throw new UsageException($"{x} needs a value.");
            }
            else if (Command == null) Command = x.ToLowerInvariant();
            else Positional.Add(x);
        }
    }

    public bool Flag(string name) => _options.Any(o => o.Name == name);
    public string? Value(string name) => _options.LastOrDefault(o => o.Name == name).Value;
    public List<string> Values(string name) => _options.Where(o => o.Name == name && o.Value != null).Select(o => o.Value!).ToList();

    public int? Int(string name) =>
        Value(name) is not { } v ? null : int.TryParse(v, out var n) && n >= 0 ? n : throw new UsageException($"{name} takes a number.");
}
