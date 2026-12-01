using System.Text.Json.Serialization;

namespace AgsCopy.Core.Ipc;

public enum M365AccessKind
{
    /// <summary>Delegated: a person signed in from the GUI; the service keeps their refresh token.</summary>
    User,

    /// <summary>App-only: the app registration's certificate, with permissions an administrator granted to the app.</summary>
    App,
}

/// <summary>
/// A Microsoft 365 account of the service, shared by every job that reads or writes OneDrive and
/// SharePoint with it. Each customer registers its own app in its Entra tenant: tenant and client ID belong to the account.
/// </summary>
public sealed class M365Account
{
    public string Id { get; set; } = "";
    public M365AccessKind Kind { get; set; }

    /// <summary>Tenant ID or domain (contoso.onmicrosoft.com).</summary>
    public string TenantId { get; set; } = "";

    /// <summary>Application (client) ID of the app registered in that tenant.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>
    /// Read permissions only (Files.Read.All, Sites.Read.All, or Sites.Selected with read): the account
    /// can be the source of jobs, never their destination.
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>User: who signed in (UPN).</summary>
    public string? UserName { get; set; }

    /// <summary>User: MSAL's identifier of the signed-in account in its token cache.</summary>
    public string? HomeAccountId { get; set; }

    /// <summary>App: thumbprint of the certificate in LocalMachine\My (the service's store) with its private key.</summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>User: the MSAL token cache (refresh token), DPAPI-encrypted for the service account. Never leaves the service.</summary>
    public string? ProtectedCache { get; set; }

    /// <summary>The refresh token expired or was revoked: someone must sign in again from the GUI.</summary>
    public bool NeedsSignIn { get; set; }

    public string? LastError { get; set; }
    public DateTime? LastUsedUtc { get; set; }

    [JsonIgnore]
    public string Label => (Kind == M365AccessKind.User
        ? UserName ?? "?"
        : Loc.F("m365.account.app", TenantId, ClientId.Length > 8 ? ClientId[..8] + "…" : ClientId))
        + (ReadOnly ? " " + Loc.T("m365.account.readonly") : "");
}

public sealed class M365AccountRequest
{
    public string Id { get; set; } = "";
}

/// <summary>An account to add, or to sign in again (same tenant, app and person or certificate).</summary>
public sealed class M365SaveRequest
{
    public M365Account Account { get; set; } = new();

    /// <summary>User: the MSAL token cache (base64) the GUI's interactive sign-in filled; the service encrypts it.</summary>
    public string? TokenCache { get; set; }
}

public enum M365NodeKind
{
    /// <summary>"My OneDrive", "Sites", "Users' OneDrive": the first level of the picker.</summary>
    Group,
    Site,
    Drive,
    Folder,
}

/// <summary>One place of the picker: a site, a document library or OneDrive, a folder.</summary>
public sealed class M365Node
{
    public M365NodeKind Kind { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Drives and folders: the drive they are in.</summary>
    public string? DriveId { get; set; }

    /// <summary>Drives and folders: "Site · Library" or "OneDrive · user", the endpoint's DriveName.</summary>
    public string? DriveName { get; set; }

    /// <summary>Folders: path below the drive's root.</summary>
    public string? Path { get; set; }

    public string? WebUrl { get; set; }
}

public static class M365Groups
{
    public const string MyDrive = "me";
    public const string Sites = "sites";
    public const string UserDrives = "users";
}

public sealed class M365BrowseRequest
{
    public string AccountId { get; set; } = "";

    /// <summary>What to open: null = the first level; a group, a site, a drive or a folder.</summary>
    public M365Node? Node { get; set; }

    /// <summary>Sites: words to look for; users' OneDrive: the user's UPN.</summary>
    public string? Search { get; set; }
}

public sealed class M365BrowseResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public List<M365Node> Items { get; set; } = [];
}
