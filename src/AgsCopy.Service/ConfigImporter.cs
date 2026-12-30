using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using Microsoft.Win32;

namespace AgsCopy.Service;

/// <summary>
/// Applies the configurations pushed to this computer, for installations nobody configures by hand:
/// <list type="bullet">
/// <item>the file the installer was given (<c>msiexec /i AGS-Copy.msi CONFIG=\\server\share\jobs.agscopy</c>), read
/// again at every start and every hour, so changing the file on the share changes every computer;</item>
/// <item>the .agscopy files dropped in %ProgramData%\AGS-Copy\import (GPO preferences, an RMM), which only SYSTEM
/// and Administrators may write: they are applied and moved to import\done with their outcome.</item>
/// </list>
/// Jobs with the same name are updated in place (<see cref="JobImportRequest.Apply"/>). A configuration applied
/// already, unchanged, is not applied again.
/// </summary>
public sealed class ConfigImporter(JobTransfer transfer, ServiceSettings settings, ILogger<ConfigImporter> log) : BackgroundService
{
    /// <summary>Where the installer leaves its properties.</summary>
    public const string SetupKey = @"SOFTWARE\AGS-Copy\Setup";

    private const string MsiSource = "@msi";
    private readonly SemaphoreSlim _wake = new(0);
    private string? _msiPath;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var watcher = new FileSystemWatcher(AppPaths.ImportDir, "*.agscopy") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
        watcher.Created += (_, _) => _wake.Release();
        watcher.Changed += (_, _) => _wake.Release();
        watcher.Renamed += (_, _) => _wake.Release();
        watcher.EnableRaisingEvents = true;

        var nextMsi = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // The file again every hour; a new path (the installer run again) at once.
                if (DateTime.UtcNow >= nextMsi || InstallerPath() != _msiPath)
                {
                    ApplyInstallerConfig();
                    nextMsi = DateTime.UtcNow.AddHours(1);
                }
                ApplyDroppedFiles();
            }
            catch (Exception e)
            {
                log.LogError(e, "Applying the pushed configurations failed");
            }
            // Woken by a new file (a little later, so whoever writes it has finished), else every 5 minutes.
            if (await _wake.WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                while (_wake.CurrentCount > 0) await _wake.WaitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static string? InstallerPath()
    {
        using var key = Registry.LocalMachine.OpenSubKey(SetupKey);
        return (key?.GetValue("ConfigFile") as string)?.Trim().Trim('"');
    }

    private void ApplyInstallerConfig()
    {
        string? path;
        using (var key = Registry.LocalMachine.OpenSubKey(SetupKey, writable: true))
        {
            if (key == null) return;
            // The password stays in the registry only until the service has it.
            if (key.GetValue("ConfigPassword") is string password && password.Length > 0)
            {
                lock (settings)
                {
                    settings.ConfigPassword = CredentialProtector.Protect(password);
                    settings.Save();
                }
                key.DeleteValue("ConfigPassword", throwOnMissingValue: false);
            }
            path = (key.GetValue("ConfigFile") as string)?.Trim().Trim('"');
        }
        _msiPath = path;
        if (string.IsNullOrEmpty(path)) return;
        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A share out of reach (a laptop away from the office): tried again in an hour.
            log.LogWarning("The configuration {Path} cannot be read: {Message}", path, e.Message);
            return;
        }
        Apply(MsiSource, path, content, null);
    }

    private void ApplyDroppedFiles()
    {
        var done = Directory.CreateDirectory(Path.Combine(AppPaths.ImportDir, "done"));
        foreach (var file in Directory.EnumerateFiles(AppPaths.ImportDir, "*.agscopy").ToList())
        {
            string content;
            try
            {
                content = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue; // still being written: next time
            }
            var passwordFile = file + ".password";
            string? password = null;
            if (File.Exists(passwordFile))
            {
                try
                {
                    password = File.ReadLines(passwordFile).FirstOrDefault()?.Trim();
                }
                catch (IOException)
                {
                    continue;
                }
            }
            var result = Apply(Path.GetFileName(file), file, content, password);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var target = Path.Combine(done.FullName, $"{stamp} {Path.GetFileName(file)}");
            try
            {
                File.Move(file, target, overwrite: true);
                if (result != null) DataDirectory.WriteAtomic(target + ".result.json", JsonSerializer.Serialize(result, Json.Indented));
                if (File.Exists(passwordFile)) File.Delete(passwordFile);
            }
            catch (IOException e)
            {
                log.LogWarning("{File} cannot be moved to {Done}: {Message}", file, done.FullName, e.Message);
            }
        }
        // The last 20 are enough to see what happened.
        foreach (var old in done.EnumerateFiles("*.agscopy").OrderByDescending(f => f.Name).Skip(20))
        {
            try
            {
                old.Delete();
                File.Delete(old.FullName + ".result.json");
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>The outcome, or null when the same configuration was applied already.</summary>
    private object? Apply(string source, string path, string content, string? password)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content + "\n" + password)));
        lock (settings)
            if (settings.AppliedConfigs.GetValueOrDefault(source) == hash)
            {
                log.LogDebug("{Path}: applied already", path);
                return null;
            }
        password ??= settings.ConfigPassword is { } p ? CredentialProtector.Unprotect(p) : null;
        try
        {
            var r = transfer.Import(new JobImportRequest { Content = content, FilePassword = password, Apply = true }, settings.Language);
            lock (settings)
            {
                settings.AppliedConfigs[source] = hash;
                settings.Save();
            }
            log.LogInformation("Configuration {Path} applied: {Updated} jobs updated, {Added} added{Todo}", path,
                r.Jobs.Count(j => j.Updated), r.Jobs.Count(j => !j.Updated),
                r.Jobs.Any(j => j.ToDo.Count > 0) ? "; to do: " + string.Join(" | ", r.Jobs.SelectMany(j => j.ToDo.Select(t => j.Name + ": " + t))) : "");
            return new { ok = true, appliedLocal = DateTime.Now, r.PasswordsImported, r.Jobs };
        }
        catch (ServiceException e)
        {
            log.LogError("Configuration {Path} not applied: {Message}", path, e.Message);
            return new { ok = false, appliedLocal = DateTime.Now, error = e.Message };
        }
    }
}
