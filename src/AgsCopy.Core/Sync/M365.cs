using System.Text.Json.Nodes;
using AgsCopy.Core.Ipc;
using Microsoft.Identity.Client;

namespace AgsCopy.Core.Sync;

/// <summary>
/// Microsoft 365 sign-in and the places the folder picker shows: OneDrives, sites, document libraries, folders.
/// Each customer registers its own app in Entra (public client, redirect http://localhost); for app-only access the same
/// app gets a certificate and application permissions an administrator consents to.
/// </summary>
public static class M365
{
    public const string RedirectUri = "http://localhost";

    /// <summary>
    /// Delegated: read and write the person's OneDrive and the sites they can reach; a read-only account
    /// (job sources only) asks for reading alone. MSAL adds offline_access.
    /// </summary>
    public static string[] UserScopes(bool readOnly) => readOnly
        ?
        [
            "https://graph.microsoft.com/Files.Read.All",
            "https://graph.microsoft.com/Sites.Read.All",
            "https://graph.microsoft.com/User.Read",
        ]
        :
        [
            "https://graph.microsoft.com/Files.ReadWrite.All",
            "https://graph.microsoft.com/Sites.ReadWrite.All",
            "https://graph.microsoft.com/User.Read",
        ];

    /// <summary>App-only: the application permissions granted to the app (Sites.Selected, Sites/Files.ReadWrite.All).</summary>
    public static readonly string[] AppScopes = ["https://graph.microsoft.com/.default"];

    public static IPublicClientApplication PublicClient(string tenantId, string clientId) =>
        PublicClientApplicationBuilder.Create(clientId.Trim())
            .WithAuthority(AzureCloudInstance.AzurePublic, tenantId.Trim())
            .WithRedirectUri(RedirectUri)
            .Build();

    public static IConfidentialClientApplication AppClient(string tenantId, string clientId, System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) =>
        ConfidentialClientApplicationBuilder.Create(clientId.Trim())
            .WithTenantId(tenantId.Trim())
            .WithCertificate(certificate)
            .Build();

    /// <summary>Most sites a search lists; people narrow it with words.</summary>
    public const int MaxSites = 200;

    /// <summary>What is inside a place of the picker (null = the first level).</summary>
    public static List<M365Node> Browse(GraphApi api, M365AccessKind kind, M365Node? node, string? search, string? lang)
    {
        if (node == null)
        {
            var groups = new List<M365Node>();
            if (kind == M365AccessKind.User) groups.Add(Group(M365Groups.MyDrive, Loc.Tl(lang, "m365.mydrive")));
            groups.Add(Group(M365Groups.Sites, Loc.Tl(lang, "m365.sites")));
            if (kind == M365AccessKind.App) groups.Add(Group(M365Groups.UserDrives, Loc.Tl(lang, "m365.userdrives")));
            return groups;
        }
        switch (node.Kind)
        {
            case M365NodeKind.Group when node.Id == M365Groups.MyDrive:
                return [Drive(api.Json(HttpMethod.Get, "/me/drive?$select=id,name,webUrl,owner")!, null)];

            case M365NodeKind.Group when node.Id == M365Groups.UserDrives:
                if (string.IsNullOrWhiteSpace(search)) return [];
                return [Drive(api.Json(HttpMethod.Get, $"/users/{Uri.EscapeDataString(search.Trim())}/drive?$select=id,name,webUrl,owner")!, null)];

            case M365NodeKind.Group when node.Id == M365Groups.Sites:
                return Sites(api, search);

            case M365NodeKind.Site:
                return api.Pages($"/sites/{node.Id}/drives?$select=id,name,webUrl,driveType")
                    .Select(d => Drive(d, node.Name))
                    .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

            case M365NodeKind.Drive or M365NodeKind.Folder:
                var drive = new GraphDrive(api, node.DriveId ?? node.Id);
                var parent = node.Kind == M365NodeKind.Folder ? node.Path ?? "" : "";
                return drive.Children(parent)
                    .Where(i => i.IsFolder && !i.IsPackage)
                    .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(i => new M365Node
                    {
                        Kind = M365NodeKind.Folder,
                        Id = i.Id,
                        Name = i.Name,
                        DriveId = drive.DriveId,
                        DriveName = node.DriveName,
                        Path = SyncPath.Join(parent, i.Name),
                    })
                    .ToList();

            default:
                return [];
        }
    }

    /// <summary>
    /// Sites matching the words (all of them reachable without words); a site's address
    /// (https://contoso.sharepoint.com/sites/finance) opens that site, also with Sites.Selected.
    /// </summary>
    private static List<M365Node> Sites(GraphApi api, string? search)
    {
        var q = search?.Trim() ?? "";
        if (Uri.TryCreate(q, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
        {
            var path = url.AbsolutePath.TrimEnd('/');
            var site = api.Json(HttpMethod.Get, $"/sites/{url.Host}" + (path.Length == 0 ? "" : ":" + path) + "?$select=id,displayName,name,webUrl")!;
            return [Site(site)];
        }
        return api.Pages($"/sites?search={Uri.EscapeDataString(q.Length == 0 ? "*" : q)}&$select=id,displayName,name,webUrl")
            .Take(MaxSites)
            .Select(Site)
            .Where(s => s.Id.Length > 0)
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static M365Node Group(string id, string name) => new() { Kind = M365NodeKind.Group, Id = id, Name = name };

    private static M365Node Site(JsonNode s) => new()
    {
        Kind = M365NodeKind.Site,
        Id = s["id"]?.GetValue<string>() ?? "",
        Name = s["displayName"]?.GetValue<string>() ?? s["name"]?.GetValue<string>() ?? "",
        WebUrl = s["webUrl"]?.GetValue<string>(),
    };

    /// <summary>A document library ("Finance · Documents") or a OneDrive ("OneDrive · Mario Rossi").</summary>
    private static M365Node Drive(JsonNode d, string? site)
    {
        var name = d["name"]?.GetValue<string>() ?? "";
        var owner = d["owner"]?["user"]?["displayName"]?.GetValue<string>();
        return new M365Node
        {
            Kind = M365NodeKind.Drive,
            Id = d["id"]?.GetValue<string>() ?? "",
            DriveId = d["id"]?.GetValue<string>(),
            Name = name,
            DriveName = site != null ? $"{site} · {name}" : owner != null ? $"OneDrive · {owner}" : name,
            WebUrl = d["webUrl"]?.GetValue<string>(),
        };
    }
}
