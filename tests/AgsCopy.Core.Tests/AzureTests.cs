using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgsCopy.Core.Sync;
using AgsCopy.Vm;

namespace AgsCopy.Core.Tests;

public class AzureTests
{
    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return answer(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(Send(request, ct));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static GraphApi Api(FakeHttp http) => new(_ => Task.FromResult("token"), http: new HttpMessageInvoker(http), sleep: _ => { });

    private const string Sas = "https://md-x.blob.storage.azure.net/abc/abcd?sv=2018&sig=s";

    [Fact]
    public void Page_ranges_follow_the_marker_and_send_the_previous_snapshot()
    {
        var http = new FakeHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            var xml = url.Contains("marker=")
                ? "<PageList><PageRange><Start>8192</Start><End>9215</End></PageRange><NextMarker /></PageList>"
                : "<?xml version=\"1.0\" encoding=\"utf-8\"?><PageList><PageRange><Start>0</Start><End>511</End></PageRange><ClearRange><Start>4096</Start><End>4607</End></ClearRange><NextMarker>m1</NextMarker></PageList>";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) };
        });
        var changes = new SnapshotReader(Api(http), Sas).Changes(1 << 20, Sas + "&prev");
        Assert.Equal([new DiskRange(0, 512), new DiskRange(8192, 1024)], changes.Written);
        Assert.Equal([new DiskRange(4096, 512)], changes.Cleared);
        Assert.All(http.Requests, r =>
        {
            Assert.Null(r.Headers.Authorization); // the SAS is the access
            Assert.Equal(Sas + "&prev", r.Headers.GetValues("x-ms-previous-snapshot-url").Single());
            Assert.Equal("bytes=0-1048575", r.Headers.GetValues("x-ms-range").Single());
        });
    }

    [Fact]
    public void A_read_damaged_on_the_way_is_asked_again()
    {
        var data = Enumerable.Range(0, 1024).Select(i => (byte)i).ToArray();
        var calls = 0;
        var http = new FakeHttp(req =>
        {
            var body = (byte[])data.Clone();
            if (++calls == 1) body[10] ^= 0xFF;
            var res = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
            res.Content.Headers.ContentMD5 = MD5.HashData(data);
            return res;
        });
        var buffer = new byte[1024];
        new SnapshotReader(Api(http), Sas).Read(4096, buffer, 1024);
        Assert.Equal(data, buffer);
        Assert.Equal(2, calls);
        Assert.Equal("bytes=4096-5119", http.Requests[0].Headers.GetValues("x-ms-range").Single());
    }

    [Fact]
    public void Snapshot_access_waits_for_the_operation()
    {
        var polls = 0;
        var http = new FakeHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("beginGetAccess"))
            {
                var res = new HttpResponseMessage(HttpStatusCode.Accepted);
                res.Headers.Location = new Uri("https://management.azure.com/operations/1");
                return res;
            }
            if (url.EndsWith("/operations/1"))
                return ++polls < 3 ? new HttpResponseMessage(HttpStatusCode.Accepted) : Json($"{{\"accessSAS\":\"{Sas}\"}}");
            throw new InvalidOperationException(url);
        });
        Assert.Equal(Sas, new AzureCompute(Api(http), _ => { }).GrantRead("/subscriptions/s/resourceGroups/rg/providers/Microsoft.Compute/snapshots/x", TimeSpan.FromHours(1)));
        Assert.Equal(3, polls);
        Assert.Equal(HttpMethod.Post, http.Requests[0].Method);
        Assert.NotNull(http.Requests[0].Headers.Authorization);
    }

    [Fact]
    public void A_snapshot_is_incremental_tagged_and_waited_for()
    {
        string? body = null;
        var gets = 0;
        var http = new FakeHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (req.Method == HttpMethod.Put)
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json("{}", HttpStatusCode.Created);
            }
            if (url.Contains("/disks/")) return Json("{\"location\":\"westeurope\"}");
            return Json(++gets < 2 ? "{\"properties\":{\"provisioningState\":\"Creating\"}}" : "{\"properties\":{\"provisioningState\":\"Succeeded\",\"completionPercent\":100}}");
        });
        var vm = AzureVmLocation.TryParse("azvm://00000000-0000-0000-0000-000000000001/rg/srv")!;
        var id = new AzureCompute(Api(http), _ => { }).CreateSnapshot(vm, new VmDisk("/subscriptions/x/resourceGroups/rg/providers/Microsoft.Compute/disks/os", "os", 1 << 30, null), "agscopy-srv-os-1", "job1");
        Assert.Equal(vm.ResourceGroupId + "/providers/Microsoft.Compute/snapshots/agscopy-srv-os-1", id);
        Assert.Contains("\"incremental\":true", body);
        Assert.Contains("\"agscopy-job\":\"job1\"", body);
        Assert.Contains("\"location\":\"westeurope\"", body);
        Assert.Equal(2, gets);
    }
}
