using System.Text.Json;
using AgsCopy.Core;

namespace AgsCopy.Service;

public sealed class ServiceSettings
{
    public bool SchedulerPaused { get; set; }

    /// <summary>Language of reports and run notes: the last one an administrator used in the GUI.</summary>
    public string Language { get; set; } = "it";

    /// <summary>The HTTP API for other programs, on 127.0.0.1 only (<see cref="ApiServer"/>). Off until switched on.</summary>
    public bool ApiEnabled { get; set; }

    /// <summary>Switched off by hand in the API window: a console's agent asking for the API no longer switches it on.</summary>
    public bool ApiOffByUser { get; set; }

    public int ApiPort { get; set; } = DefaultApiPort;

    /// <summary>
    /// The password of the configurations pushed to this computer (MSI property CONFIGPASSWORD), DPAPI-protected:
    /// taken from the registry, where the installer leaves it, at the first start.
    /// </summary>
    public string? ConfigPassword { get; set; }

    /// <summary>SHA-256 of the last configuration applied from each place, so the same one is not applied again.</summary>
    public Dictionary<string, string> AppliedConfigs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public const int DefaultApiPort = 47800;

    public static ServiceSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.ServiceSettingsFile))
                return JsonSerializer.Deserialize<ServiceSettings>(File.ReadAllText(AppPaths.ServiceSettingsFile), Json.Options) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }
        return new ServiceSettings();
    }

    public void Save() => DataDirectory.WriteAtomic(AppPaths.ServiceSettingsFile, JsonSerializer.Serialize(this, Json.Indented));
}
