using System.Text.Json.Serialization;

namespace AgsCopy.Core.Ipc;

/// <summary>
/// A user and password for Windows shares, kept by the service and chosen by the jobs' network folders:
/// a password changed here serves every job that uses it.
/// </summary>
public sealed class NetworkAccount
{
    public string Id { get; set; } = "";

    /// <summary>A name for people ("NAS sede"); the user name when left empty.</summary>
    public string Name { get; set; } = "";

    /// <summary>DOMAIN\user, user@domain or a local account of the server.</summary>
    public string UserName { get; set; } = "";

    /// <summary>DPAPI blob (base64) bound to the service account. Never leaves the service.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>When the password was last set.</summary>
    public DateTime ChangedUtc { get; set; }

    /// <summary>Filled by the service for clients: the jobs and how many of their folders use the account.</summary>
    public List<string> Jobs { get; set; } = [];
    public int Folders { get; set; }

    /// <summary>Set by the service: a password is stored (an account imported without one has none yet).</summary>
    public bool HasPassword { get; set; }

    [JsonIgnore]
    public string Label => Name.Length == 0 || Name.Equals(UserName, StringComparison.OrdinalIgnoreCase) ? UserName : $"{Name} ({UserName})";
}

/// <summary>A new account (no id) or changes to one; the password only in transit, empty to keep the stored one.</summary>
public sealed class NetworkAccountSave
{
    public NetworkAccount Account { get; set; } = new();
    public string? Password { get; set; }
}

public sealed class NetworkAccountRequest
{
    public string Id { get; set; } = "";
}

/// <summary>What connecting each server whose folders use the account gave.</summary>
public sealed class NetworkAccountTest
{
    public List<NetworkAccountTestLine> Lines { get; set; } = [];
}

public sealed class NetworkAccountTestLine
{
    public string Share { get; set; } = "";
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}
