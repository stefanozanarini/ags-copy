namespace AgsCopy.Core.Ipc;

public enum ApiScope
{
    /// <summary>Status, jobs, runs, reports and logs.</summary>
    Read,
    /// <summary>Read, and start, stop or check jobs.</summary>
    Run,
}

/// <summary>A key of the API. The key itself is shown once, when it is made; the service keeps only its hash.</summary>
public sealed class ApiKey
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ApiScope Scope { get; set; }
    /// <summary>The first characters of the key, to tell keys apart.</summary>
    public string Prefix { get; set; } = "";
    /// <summary>SHA-256 of the key (hex). Never sent to clients.</summary>
    public string? Hash { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastUsedUtc { get; set; }
}

public sealed class ApiSettingsResponse
{
    public bool Enabled { get; set; }
    public int Port { get; set; }
    /// <summary>Where the API answers, when it is on: http://127.0.0.1:port/api/v1/.</summary>
    public string Url { get; set; } = "";
    /// <summary>Why it does not answer, when it is on but could not start (port taken, …).</summary>
    public string? Error { get; set; }
    public List<ApiKey> Keys { get; set; } = [];
    /// <summary>The portable build has no API.</summary>
    public bool Available { get; set; }
}

public sealed class ApiSaveRequest
{
    public bool Enabled { get; set; }
    public int Port { get; set; }
}

public sealed class ApiKeyCreateRequest
{
    public string Name { get; set; } = "";
    public ApiScope Scope { get; set; }
}

public sealed class ApiKeyCreateResponse
{
    public ApiKey Key { get; set; } = new();
    /// <summary>The key itself, this once.</summary>
    public string Secret { get; set; } = "";
}

public sealed class ApiKeyRequest
{
    public string Id { get; set; } = "";
}

/// <summary>
/// Asked by a console's agent on this computer (backup-console): the API is switched on, unless an administrator
/// switched it off by hand, and a key of that name is made, replacing the one it had.
/// </summary>
public sealed class ApiProvisionRequest
{
    public string Name { get; set; } = "backup-console";
    public ApiScope Scope { get; set; } = ApiScope.Read;
}

public sealed class ApiProvisionResponse
{
    public string Url { get; set; } = "";
    public int Port { get; set; }
    public string Secret { get; set; } = "";
    public string? Error { get; set; }
}
