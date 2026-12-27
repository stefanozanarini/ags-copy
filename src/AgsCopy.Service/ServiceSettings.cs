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
