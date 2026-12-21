using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace AgsCopy.Core.Sync;

/// <summary>A managed disk of a VM. <paramref name="Lun"/> is null for the OS disk.</summary>
public sealed record AzureDisk(string Id, string Name, long SizeBytes, int? Lun);

/// <summary>A VM with its disks; <paramref name="Config"/> is the VM as Resource Manager returns it, to rebuild it.</summary>
public sealed record AzureVm(string Id, string Name, string Location, List<AzureDisk> Disks, string Config);

/// <summary>Bytes of a disk: <paramref name="Start"/> and <paramref name="Length"/>, both multiples of 512.</summary>
public readonly record struct DiskRange(long Start, long Length)
{
    public long End => Start + Length;
}

/// <summary>What changed on a disk since an earlier snapshot (or what it holds at all, without one).</summary>
public sealed record DiskChanges(List<DiskRange> Written, List<DiskRange> Cleared);

/// <summary>
/// The Resource Manager calls a VM backup makes. The only writes are snapshots of the job (created, opened for
/// reading, deleted); the VM and its disks are read, never changed.
/// </summary>
public interface IAzureCompute
{
    AzureVm GetVm(AzureVmLocation vm);

    /// <summary>An incremental snapshot of the disk in the VM's resource group, tagged with the job; returns its id.</summary>
    string CreateSnapshot(AzureVmLocation vm, AzureDisk disk, string name, string jobTag);

    bool SnapshotExists(string snapshotId);

    /// <summary>A read-only SAS URL to the snapshot's data, valid for <paramref name="duration"/>.</summary>
    string GrantRead(string snapshotId, TimeSpan duration);

    void RevokeRead(string snapshotId);

    void DeleteSnapshot(string snapshotId);

    /// <summary>The snapshots this job made, by their tag.</summary>
    List<string> JobSnapshots(AzureVmLocation vm, string jobTag);
}

/// <summary>The data of one snapshot, through its SAS URL.</summary>
public interface ISnapshotReader
{
    /// <summary>
    /// The ranges written since the snapshot behind <paramref name="previousSas"/>, and those cleared; without
    /// one, every range that holds data.
    /// </summary>
    DiskChanges Changes(long diskSize, string? previousSas);

    /// <summary>Reads <paramref name="count"/> bytes (at most 4 MiB) at <paramref name="offset"/>, checked against the MD5 Azure sends.</summary>
    void Read(long offset, byte[] buffer, int count);
}

/// <summary>
/// Resource Manager over <see cref="GraphApi"/>'s HTTP loop (token, throttling, retries), with a token for
/// https://management.azure.com. Long operations are followed until they end.
/// </summary>
public sealed class AzureCompute(GraphApi arm, Action<TimeSpan>? sleep = null) : IAzureCompute
{
    public const string Root = "https://management.azure.com";
    public const string Scope = "https://management.azure.com/.default";
    private const string ComputeVersion = "2024-07-01";
    private const string DiskVersion = "2023-10-02";
    public const string JobTagName = "agscopy-job";
    private static readonly TimeSpan MaxOperation = TimeSpan.FromHours(2);

    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;

    public AzureVm GetVm(AzureVmLocation vm)
    {
        var v = arm.Json(HttpMethod.Get, $"{Root}{vm.VmId}?api-version={ComputeVersion}")!;
        var storage = v["properties"]?["storageProfile"];
        var disks = new List<AzureDisk>();
        void Add(JsonNode? d, int? lun)
        {
            if (d?["managedDisk"]?["id"]?.GetValue<string>() is not { } id)
                throw new IOException($"Disk {d?["name"]} of {vm.VmName} is not a managed disk: it cannot be backed up from a snapshot.");
            var disk = arm.Json(HttpMethod.Get, $"{Root}{id}?api-version={DiskVersion}")!;
            var size = disk["properties"]?["diskSizeBytes"]?.GetValue<long>() ?? (disk["properties"]?["diskSizeGB"]?.GetValue<long>() ?? 0) << 30;
            disks.Add(new AzureDisk(disk["id"]?.GetValue<string>() ?? id, disk["name"]?.GetValue<string>() ?? "", size, lun));
        }
        Add(storage?["osDisk"], null);
        foreach (var d in storage?["dataDisks"]?.AsArray() ?? []) Add(d, d?["lun"]?.GetValue<int>());
        return new AzureVm(v["id"]?.GetValue<string>() ?? vm.VmId, v["name"]?.GetValue<string>() ?? vm.VmName, v["location"]?.GetValue<string>() ?? "", disks, v.ToJsonString());
    }

    public string CreateSnapshot(AzureVmLocation vm, AzureDisk disk, string name, string jobTag)
    {
        var location = arm.Json(HttpMethod.Get, $"{Root}{disk.Id}?api-version={DiskVersion}")?["location"]?.GetValue<string>() ?? "";
        var id = $"{vm.ResourceGroupId}/providers/Microsoft.Compute/snapshots/{name}";
        var body = new JsonObject
        {
            ["location"] = location,
            ["tags"] = new JsonObject { [JobTagName] = jobTag },
            ["properties"] = new JsonObject
            {
                ["creationData"] = new JsonObject { ["createOption"] = "Copy", ["sourceResourceId"] = disk.Id },
                ["incremental"] = true,
            },
        };
        using (var res = arm.Send(() => GraphApi.Request(HttpMethod.Put, $"{Root}{id}?api-version={DiskVersion}", body)))
        {
            GraphApi.Check(res, "snapshot " + name);
        }
        // Done when provisioned; a snapshot still being copied (another region) also has to reach 100%.
        Wait(() =>
        {
            var s = arm.Json(HttpMethod.Get, $"{Root}{id}?api-version={DiskVersion}")?["properties"];
            var state = s?["provisioningState"]?.GetValue<string>();
            if (state == "Failed") throw new IOException($"Snapshot {name} failed");
            return state == "Succeeded" && (s?["completionPercent"] is not { } p || p.GetValue<double>() >= 100);
        });
        return id;
    }

    public bool SnapshotExists(string snapshotId)
    {
        try
        {
            return arm.Json(HttpMethod.Get, $"{Root}{snapshotId}?api-version={DiskVersion}")?["properties"]?["provisioningState"]?.GetValue<string>() == "Succeeded";
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    public string GrantRead(string snapshotId, TimeSpan duration)
    {
        var body = new JsonObject { ["access"] = "Read", ["durationInSeconds"] = (int)duration.TotalSeconds };
        var result = Operation(HttpMethod.Post, $"{Root}{snapshotId}/beginGetAccess?api-version={DiskVersion}", body);
        return result?["accessSAS"]?.GetValue<string>() ?? result?["properties"]?["output"]?["accessSAS"]?.GetValue<string>()
            ?? throw new IOException("Azure gave no SAS for " + snapshotId);
    }

    public void RevokeRead(string snapshotId) => Operation(HttpMethod.Post, $"{Root}{snapshotId}/endGetAccess?api-version={DiskVersion}", null);

    public void DeleteSnapshot(string snapshotId)
    {
        try
        {
            Operation(HttpMethod.Delete, $"{Root}{snapshotId}?api-version={DiskVersion}", null);
        }
        catch (FileNotFoundException)
        {
        }
    }

    public List<string> JobSnapshots(AzureVmLocation vm, string jobTag) =>
        Pages($"{Root}{vm.ResourceGroupId}/providers/Microsoft.Compute/snapshots?api-version={DiskVersion}")
            .Where(s => s["tags"]?[JobTagName]?.GetValue<string>() == jobTag)
            .Select(s => s["id"]!.GetValue<string>())
            .ToList();

    /// <summary>What a VM backup needs on the resource group: read the VM and its disks, make and drop snapshots.</summary>
    public static readonly string[] RequiredActions =
    [
        "Microsoft.Compute/virtualMachines/read",
        "Microsoft.Compute/disks/read",
        "Microsoft.Compute/snapshots/read",
        "Microsoft.Compute/snapshots/write",
        "Microsoft.Compute/snapshots/delete",
        "Microsoft.Compute/snapshots/beginGetAccess/action",
        "Microsoft.Compute/snapshots/endGetAccess/action",
    ];

    /// <summary>The <see cref="RequiredActions"/> the app's roles on the resource group do not grant.</summary>
    public List<string> MissingActions(AzureVmLocation vm)
    {
        var grants = Pages($"{Root}{vm.ResourceGroupId}/providers/Microsoft.Authorization/permissions?api-version=2022-04-01").ToList();
        static bool Match(string pattern, string action) =>
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, action, ignoreCase: true);
        bool Granted(string action) => grants.Any(g =>
            (g["actions"]?.AsArray() ?? []).Any(a => a != null && Match(a.GetValue<string>(), action))
            && !(g["notActions"]?.AsArray() ?? []).Any(a => a != null && Match(a.GetValue<string>(), action)));
        return RequiredActions.Where(a => !Granted(a)).ToList();
    }

    /// <summary>Every item of a Resource Manager list, following nextLink.</summary>
    private IEnumerable<JsonNode> Pages(string url)
    {
        for (var next = url; next != null;)
        {
            var page = arm.Json(HttpMethod.Get, next);
            foreach (var v in page?["value"]?.AsArray() ?? []) if (v != null) yield return v;
            next = page?["nextLink"]?.GetValue<string>();
        }
    }

    /// <summary>A call that may run on (202): its Location (or Azure-AsyncOperation) is asked until it ends; returns the final body.</summary>
    private JsonNode? Operation(HttpMethod method, string url, JsonNode? body)
    {
        string? location, async;
        using (var res = arm.Send(() => GraphApi.Request(method, url, body)))
        {
            GraphApi.Check(res, url);
            if (res.StatusCode != HttpStatusCode.Accepted)
            {
                var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return text.Length == 0 ? null : JsonNode.Parse(text);
            }
            location = res.Headers.Location?.ToString();
            async = res.Headers.TryGetValues("Azure-AsyncOperation", out var v) ? v.FirstOrDefault() : null;
        }
        JsonNode? final = null;
        Wait(() =>
        {
            if (location != null)
            {
                using var res = arm.Send(() => GraphApi.Request(HttpMethod.Get, location));
                if (res.StatusCode == HttpStatusCode.Accepted) return false;
                GraphApi.Check(res, location);
                var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                final = text.Length == 0 ? null : JsonNode.Parse(text);
                return true;
            }
            var op = arm.Json(HttpMethod.Get, async!);
            var status = op?["status"]?.GetValue<string>();
            if (status is "Failed" or "Canceled") throw new IOException($"{method} {url}: {op?["error"]?["message"] ?? status}");
            final = op;
            return status == "Succeeded";
        });
        return final;
    }

    private void Wait(Func<bool> done)
    {
        var start = DateTime.UtcNow;
        for (var wait = TimeSpan.FromSeconds(2); !done(); wait = TimeSpan.FromSeconds(Math.Min(30, wait.TotalSeconds * 2)))
        {
            if (DateTime.UtcNow - start > MaxOperation) throw new IOException("Azure operation still running after " + MaxOperation);
            _sleep(wait);
        }
    }
}

/// <summary>
/// A snapshot read through its SAS URL with the Blob service's page-blob calls: Get Page Ranges (with the
/// previous snapshot's URL for what changed) and ranged reads checked with their MD5. No token: the SAS is the access.
/// </summary>
public sealed class SnapshotReader(GraphApi http, string sas) : ISnapshotReader
{
    private const string BlobVersion = "2021-08-06";
    public const int MaxRead = 4 << 20;

    /// <summary>Page lists of a fragmented disk are asked a slice at a time, or the service times out.</summary>
    private const long Slice = 64L << 30;

    public DiskChanges Changes(long diskSize, string? previousSas)
    {
        var written = new List<DiskRange>();
        var cleared = new List<DiskRange>();
        for (long start = 0; start < diskSize; start += Slice)
        {
            var end = Math.Min(diskSize, start + Slice) - 1;
            string? marker = null;
            do
            {
                var url = sas + "&comp=pagelist" + (marker == null ? "" : "&marker=" + Uri.EscapeDataString(marker));
                using var res = http.Send(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Add("x-ms-version", BlobVersion);
                    req.Headers.Add("x-ms-range", $"bytes={start}-{end}");
                    if (previousSas != null) req.Headers.Add("x-ms-previous-snapshot-url", previousSas);
                    return req;
                }, auth: false);
                GraphApi.Check(res, "page ranges");
                var xml = XDocument.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult()).Root!;
                foreach (var e in xml.Elements())
                {
                    if (e.Name.LocalName is not ("PageRange" or "ClearRange")) continue;
                    var s = long.Parse(e.Element("Start")!.Value);
                    var r = new DiskRange(s, long.Parse(e.Element("End")!.Value) - s + 1);
                    (e.Name.LocalName == "PageRange" ? written : cleared).Add(r);
                }
                marker = xml.Element("NextMarker")?.Value is { Length: > 0 } m ? m : null;
            }
            while (marker != null);
        }
        return new DiskChanges(written, cleared);
    }

    public void Read(long offset, byte[] buffer, int count)
    {
        if (count > MaxRead) throw new ArgumentOutOfRangeException(nameof(count));
        for (var attempt = 1; ; attempt++)
        {
            using var res = http.Send(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, sas);
                req.Headers.Add("x-ms-version", BlobVersion);
                req.Headers.Add("x-ms-range", $"bytes={offset}-{offset + count - 1}");
                req.Headers.Add("x-ms-range-get-content-md5", "true");
                return req;
            }, auth: false);
            GraphApi.Check(res, $"disk data at {offset}");
            var data = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var md5 = res.Content.Headers.ContentMD5;
            if (data.Length == count && (md5 == null || MD5.HashData(data).AsSpan().SequenceEqual(md5)))
            {
                data.CopyTo(buffer, 0);
                return;
            }
            // Damaged on the way: asked again, a few times.
            if (attempt >= 3) throw new IOException($"Disk data at {offset} arrived damaged {attempt} times");
        }
    }
}
