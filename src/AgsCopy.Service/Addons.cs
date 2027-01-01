using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Addons;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Updates;

namespace AgsCopy.Service;

/// <summary>
/// Optional parts of AGS-Copy that the MSI does not carry, so a plain file-copy installation stays light: today the
/// Azure VM add-on (<c>vm</c>). An add-on is a zip published next to the MSI of the same version
/// (<c>AGS-Copy-Addon-vm-x.y.z.zip</c>); its SHA-256 is pinned in this service when it is built, so only that zip
/// is ever installed: downloaded from the releases or given as a file (computers offline). It is unpacked into
/// <c>addons\vm</c> next to the service, where only SYSTEM and administrators write, and loaded from there with its
/// files read into memory (nothing stays locked, a new install replaces them; it takes effect at the next start
/// if one was loaded already). After an upgrade the add-on of the old version is not loaded; the service installs
/// the new one by itself at start when it can reach the releases.
/// </summary>
public sealed class Addons(ILogger<Addons> log)
{
    public const string Vm = "vm";
    public static readonly string[] Known = [Vm];

    /// <summary>A zip larger than this is refused before it is read: the add-ons are a few hundred KB.</summary>
    private const long MaxZip = 200L << 20;

    private const string InstalledFile = "installed.json";

    private static readonly string ServiceVersion =
        (typeof(Addons).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0];

    private readonly object _lock = new();
    private IVmAddon? _vm;
    private string? _vmError;

    public static string Root => Path.Combine(AppContext.BaseDirectory, "addons");

    public static string Folder(string name) => Path.Combine(Root, name);

    /// <summary>The SHA-256 of the add-on's zip this build was made with; null in builds made without add-ons.</summary>
    public static string? Pin(string name) =>
        typeof(Addons).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == $"AgsAddon.{name}.sha256")?.Value is { Length: 64 } v
            ? v.ToLowerInvariant() : null;

    public static string ZipName(string name) => $"AGS-Copy-Addon-{name}-{ServiceVersion}.zip";

    public static string DownloadUrl(string name) => $"https://github.com/{UpdateCheck.Repository}/releases/download/v{ServiceVersion}/{ZipName(name)}";

    private sealed class Installed
    {
        public string Version { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }

    /// <summary>The add-ons asked for on this computer, kept in the data folder so an upgrade brings them back.</summary>
    private static string WantedFile => Path.Combine(AppPaths.DataDir, "addons.json");

    private static HashSet<string> Wanted()
    {
        try
        {
            return File.Exists(WantedFile) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(WantedFile)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [];
        }
    }

    /// <summary>The Azure VM add-on, loaded the first time it is asked for; null, with the reason, when it cannot be.</summary>
    public IVmAddon? TryVm(out string? error)
    {
        lock (_lock)
        {
            if (_vm == null && _vmError == null)
            {
                try
                {
                    _vm = Load<IVmAddon>(Vm, "AgsCopy.Vm.VmAddon");
                    log.LogInformation("Add-on {Name} {Version} loaded", Vm, _vm.Version);
                }
                catch (AddonException e)
                {
                    _vmError = e.Message;
                }
            }
            error = _vmError;
            return _vm;
        }
    }

    /// <summary>The Azure VM add-on, or a message that says how to install it.</summary>
    public IVmAddon RequireVm(string? lang) =>
        TryVm(out var error) ?? throw new ServiceException(Loc.Fl(lang, "err.addon.missing", Loc.Tl(lang, "addon.vm"), error ?? ""));

    public List<AddonInfo> List()
    {
        var wanted = Wanted();
        return Known.Select(name =>
        {
            string? error = null;
            var loaded = name == Vm ? TryVm(out error) : null;
            return new AddonInfo
            {
                Name = name,
                Installed = loaded != null,
                Version = loaded?.Version,
                Wanted = wanted.Contains(name),
                Available = Pin(name) != null && !AppPaths.Portable,
                Problem = loaded == null && Directory.Exists(Folder(name)) ? error : null,
            };
        }).ToList();
    }

    /// <summary>
    /// Installs an add-on from <paramref name="file"/>, or downloads it from the releases of this version. The zip must
    /// match the pinned SHA-256; its entries must be plain file names.
    /// </summary>
    public async Task<AddonInfo> InstallAsync(string name, string? file, string? lang, CancellationToken ct)
    {
        if (!Known.Contains(name)) throw new ServiceException(Loc.Fl(lang, "err.addon.unknown", name, string.Join(", ", Known)));
        if (AppPaths.Portable) throw new ServiceException(Loc.Tl(lang, "err.addon.portable"));
        var pin = Pin(name) ?? throw new ServiceException(Loc.Tl(lang, "err.addon.nopin"));

        byte[] zip;
        if (!string.IsNullOrWhiteSpace(file))
        {
            var info = new FileInfo(file);
            if (!info.Exists) throw new ServiceException(Loc.Fl(lang, "err.addon.nofile", file));
            if (info.Length > MaxZip) throw new ServiceException(Loc.Fl(lang, "err.addon.hash", file));
            zip = await File.ReadAllBytesAsync(file, ct);
        }
        else
        {
            zip = await DownloadAsync(DownloadUrl(name), lang, ct);
        }
        if (!Convert.ToHexString(SHA256.HashData(zip)).Equals(pin, StringComparison.OrdinalIgnoreCase))
            throw new ServiceException(Loc.Fl(lang, "err.addon.hash", file ?? DownloadUrl(name)));

        Directory.CreateDirectory(Root);
        var staging = Path.Combine(Root, "." + name + ".new");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                // Flat zips only: a name with a folder, "..", or a drive could write outside the add-on's folder.
                if (!PathUtil.IsPlainName(entry.FullName)) throw new ServiceException(Loc.Fl(lang, "err.addon.hash", file ?? DownloadUrl(name)));
                entry.ExtractToFile(Path.Combine(staging, entry.FullName));
            }
        }
        File.WriteAllText(Path.Combine(staging, InstalledFile), JsonSerializer.Serialize(new Installed { Version = ServiceVersion, Sha256 = pin }));

        var target = Folder(name);
        lock (_lock)
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(staging, target);
            if (name == Vm && _vm == null) _vmError = null;
        }
        var wanted = Wanted();
        if (wanted.Add(name))
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(WantedFile, JsonSerializer.Serialize(wanted));
        }
        log.LogInformation("Add-on {Name} {Version} installed from {From}", name, ServiceVersion, file ?? DownloadUrl(name));
        return List().First(a => a.Name == name);
    }

    /// <summary>
    /// At start: an add-on asked for on this computer but not loadable (an upgrade removed it, or left the one of the
    /// version before) is installed again from the releases. Offline, it waits for an install by hand.
    /// </summary>
    public async Task RestoreWantedAsync(CancellationToken ct)
    {
        foreach (var name in Wanted().Where(Known.Contains))
        {
            if (name == Vm && TryVm(out _) != null) continue;
            if (Pin(name) == null || AppPaths.Portable) continue;
            try
            {
                await InstallAsync(name, null, "en", ct);
            }
            catch (Exception e) when (e is ServiceException or IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
            {
                log.LogWarning("Add-on {Name} not installed again: {Message}", name, e.Message);
            }
        }
    }

    private static async Task<byte[]> DownloadAsync(string url, string? lang, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AGS-Copy/" + ServiceVersion);
        try
        {
            using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) throw new ServiceException(Loc.Fl(lang, "err.addon.download", url, (int)res.StatusCode));
            if (res.Content.Headers.ContentLength > MaxZip) throw new ServiceException(Loc.Fl(lang, "err.addon.hash", url));
            await using var body = await res.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxZip) throw new ServiceException(Loc.Fl(lang, "err.addon.hash", url));
            }
            return buffer.ToArray();
        }
        catch (HttpRequestException e)
        {
            throw new ServiceException(Loc.Fl(lang, "err.addon.download", url, e.Message));
        }
    }

    private sealed class AddonException(string message) : Exception(message);

    /// <summary>
    /// Loads an add-on that is there, was installed for this version, and from the zip this build pinned. Its own
    /// assemblies come from its folder, read into memory; AgsCopy.Core and the rest from the service.
    /// </summary>
    private static T Load<T>(string name, string typeName) where T : class
    {
        var dir = Folder(name);
        var installedFile = Path.Combine(dir, InstalledFile);
        if (!File.Exists(installedFile)) throw new AddonException("not installed");
        var installed = JsonSerializer.Deserialize<Installed>(File.ReadAllText(installedFile)) ?? new Installed();
        if (installed.Version != ServiceVersion) throw new AddonException($"installed for version {installed.Version}, the service is {ServiceVersion}");
        if (Pin(name) is not { } pin || !installed.Sha256.Equals(pin, StringComparison.OrdinalIgnoreCase))
            throw new AddonException("not the package this version was built with");

        var context = new AddonContext(dir);
        var main = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(Path.Combine(dir, typeName[..typeName.LastIndexOf('.')] + ".dll"))));
        var type = main.GetType(typeName) ?? throw new AddonException($"{typeName} missing");
        var addon = Activator.CreateInstance(type) as T ?? throw new AddonException($"{typeName} is not an add-on of this version");
        return addon;
    }

    private sealed class AddonContext(string dir) : AssemblyLoadContext("addon:" + Path.GetFileName(dir))
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // What the service has (AgsCopy.Core, MSAL, the runtime) comes from the service, so the types are the same;
            // only what the add-on alone carries comes from its folder.
            var own = Path.Combine(dir, assemblyName.Name + ".dll");
            if (!File.Exists(own) || File.Exists(Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll"))) return null;
            return LoadFromStream(new MemoryStream(File.ReadAllBytes(own)));
        }
    }
}
