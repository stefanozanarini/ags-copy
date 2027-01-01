using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;
using AgsCopy.Core.Robocopy;
using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

/// <summary>A OneDrive in memory, with the calls the store made.</summary>
internal sealed class FakeDrive : IGraphDrive
{
    public sealed class Node
    {
        public bool Folder;
        public byte[] Data = [];
        public DateTime Modified;
        public bool Package;
        public string Id = Guid.NewGuid().ToString("N");
    }

    private readonly object _lock = new();
    public readonly Dictionary<string, Node> Items = new(StringComparer.OrdinalIgnoreCase) { [""] = new Node { Folder = true } };
    public readonly List<string> Calls = [];
    public int Uploads;

    private void Log(string call)
    {
        lock (_lock) Calls.Add(call);
    }

    public void AddFile(string path, string text, DateTime modified)
    {
        lock (_lock)
        {
            var parent = SyncPath.Parent(path) ?? "";
            for (var p = parent; p.Length > 0; p = SyncPath.Parent(p) ?? "") Items.TryAdd(p, new Node { Folder = true });
            Items[path] = new Node { Data = Encoding.UTF8.GetBytes(text), Modified = modified };
        }
    }

    public string Text(string path)
    {
        lock (_lock) return Encoding.UTF8.GetString(Items[path].Data);
    }

    private static GraphItem Item(string path, Node n) =>
        new(n.Id, path[(path.LastIndexOf('/') + 1)..], n.Folder, n.Folder ? 0 : n.Data.Length, n.Modified, n.Package);

    public GraphItem? Get(string path)
    {
        lock (_lock) return Items.TryGetValue(path, out var n) ? Item(path, n) : null;
    }

    public IEnumerable<GraphItem> Children(string path)
    {
        lock (_lock)
        {
            if (!Items.TryGetValue(path, out var n) || !n.Folder) throw new DirectoryNotFoundException(path);
            return Items.Where(i => i.Key.Length > 0 && (SyncPath.Parent(i.Key) ?? "").Equals(path, StringComparison.OrdinalIgnoreCase))
                .Select(i => Item(i.Key, i.Value)).ToList();
        }
    }

    public Stream Download(string path)
    {
        lock (_lock) return Items.TryGetValue(path, out var n) && !n.Folder ? new MemoryStream(n.Data) : throw new FileNotFoundException(path);
    }

    public void CreateFolder(string parentPath, string name)
    {
        Log("mkdir " + SyncPath.Join(parentPath, name));
        lock (_lock)
        {
            if (!Items.ContainsKey(parentPath)) throw new FileNotFoundException(parentPath);
            Items.TryAdd(SyncPath.Join(parentPath, name), new Node { Folder = true });
        }
    }

    public void Upload(string path, Stream content, DateTime? modifiedUtc)
    {
        Log("upload " + path);
        var ms = new MemoryStream();
        content.CopyTo(ms);
        lock (_lock)
        {
            if (!Items.ContainsKey(SyncPath.Parent(path) ?? "")) throw new FileNotFoundException(path);
            Uploads++;
            Items[path] = new Node { Data = ms.ToArray(), Modified = modifiedUtc ?? DateTime.UtcNow };
        }
    }

    public void Update(string path, string? newPath, DateTime? modifiedUtc)
    {
        Log("update " + path + (newPath != null ? " -> " + newPath : "") + (modifiedUtc != null ? " time" : ""));
        lock (_lock)
        {
            if (!Items.TryGetValue(path, out var n)) throw new FileNotFoundException(path);
            if (modifiedUtc is { } t) n.Modified = t;
            if (newPath == null) return;
            foreach (var key in Items.Keys.Where(k => k.Equals(path, StringComparison.OrdinalIgnoreCase) || SyncPath.IsUnder(k, path)).ToList())
            {
                var moved = Items[key];
                Items.Remove(key);
                Items[newPath + key[path.Length..]] = moved;
            }
        }
    }

    public void Delete(string path)
    {
        Log("delete " + path);
        lock (_lock)
            foreach (var key in Items.Keys.Where(k => k.Equals(path, StringComparison.OrdinalIgnoreCase) || SyncPath.IsUnder(k, path)).ToList())
                Items.Remove(key);
    }
}

public sealed class GraphStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-graph-" + Guid.NewGuid().ToString("N"));
    private string Src => Path.Combine(_root, "src");
    private string Buffers => Path.Combine(_root, "buffers");
    private static readonly DateTime T0 = new(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);
    private readonly FakeDrive _drive = new();

    public GraphStoreTests() => Directory.CreateDirectory(Src);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private GraphStore Store(string folder = "Backup/Server") =>
        new(_drive, new M365Location("b!drive", folder), "Finance · Documents", Buffers);

    private void Write(string rel, string text, DateTime? time = null)
    {
        var p = Path.Combine(Src, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        File.SetLastWriteTimeUtc(p, time ?? T0);
    }

    private async Task<(SyncPlan Plan, SyncResult Result)> Run(CopyMode mode, bool compress)
    {
        var job = new CopyJob { Mode = mode, Options = new CopyOptions { Compress = compress, Retries = 0 } };
        var ex = new Exclusions(job);
        using var src = new LocalSource(Src);
        using var dst = Store();
        var plan = SyncPlan.Build(SyncEngine.Scan(src, ex, false, default), dst.Exists() ? SyncEngine.Scan(dst, ex, true, default) : null, compress);
        var settings = new SyncSettings { Mode = mode, Compress = compress, Threads = 3, Retries = 0, StartLocal = new DateTime(2026, 2, 1, 22, 0, 0) };
        var result = await SyncEngine.RunAsync(plan, () => new LocalSource(Src), () => Store(), settings, new ProgressCounter("x"), _ => { }, default);
        return (plan, result);
    }

    [Fact]
    public async Task Copies_into_a_library_with_gz_once_per_file_and_then_has_nothing_to_do()
    {
        Write("docs/report.txt", new string('a', 5000));
        Write("photo.jpg", "not really a jpeg");

        var (_, r) = await Run(CopyMode.Copy, compress: true);
        Assert.Equal(2, r.FilesCopied);
        Assert.Equal(1, r.FilesCompressed);
        // The destination root did not exist: both levels created.
        Assert.Contains("mkdir Backup", _drive.Calls);
        Assert.Contains("mkdir Backup/Server", _drive.Calls);

        var gz = _drive.Items["Backup/Server/docs/report.txt" + Compression.Suffix];
        using (var z = new GZipStream(new MemoryStream(gz.Data), CompressionMode.Decompress))
        using (var reader = new StreamReader(z))
            Assert.Equal(new string('a', 5000), reader.ReadToEnd());
        // Each file written once, straight to its name and with its time: no temporary item, no second call for the time.
        Assert.Equal(T0, gz.Modified);
        Assert.Equal(2, _drive.Uploads);
        Assert.DoesNotContain(_drive.Calls, c => c.Contains(SyncEngine.TempSuffix) || c.StartsWith("update"));
        Assert.Empty(Directory.Exists(Buffers) ? Directory.EnumerateFiles(Buffers) : []);

        var (plan, again) = await Run(CopyMode.Copy, compress: true);
        Assert.Empty(plan.Copies);
        Assert.Equal(2, again.FilesSkipped);
        Assert.Equal(2, _drive.Uploads);
    }

    [Fact]
    public async Task A_mirror_deletes_what_the_source_no_longer_has()
    {
        Write("keep.txt", "keep");
        _drive.AddFile("Backup/Server/old.txt", "old", T0);
        _drive.AddFile("Backup/Server/gone/inside.txt", "x", T0);

        var (_, r) = await Run(CopyMode.Mirror, compress: false);
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal("keep", _drive.Text("Backup/Server/keep.txt"));
        Assert.False(_drive.Items.ContainsKey("Backup/Server/old.txt"));
        Assert.False(_drive.Items.ContainsKey("Backup/Server/gone"));
    }

    [Fact]
    public async Task Reads_a_library_as_source_and_never_writes_to_it()
    {
        _drive.AddFile("Backup/Server/a/b.txt", "hello", T0);
        _drive.Items["Backup/Server/Notes"] = new FakeDrive.Node { Folder = true, Package = true };
        var before = _drive.Items.Keys.Order().ToList();
        var dst = Path.Combine(_root, "dst");
        // Something in the destination for the mirror to delete, and versions to keep: deletions stay there.
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(dst, "extra.txt"), "x");
        var job = new CopyJob { Mode = CopyMode.Mirror };
        var ex = new Exclusions(job);
        GraphSource Source() => new(_drive, new M365Location("b!drive", "Backup/Server"), "Finance · Documents");
        using var src = Source();
        var plan = SyncPlan.Build(SyncEngine.Scan(src, ex, false, default), SyncEngine.Scan(new LocalTarget(dst), ex, true, default), false);
        var settings = new SyncSettings { Mode = CopyMode.Mirror, KeepVersions = true, Threads = 2, Retries = 0, StartLocal = new DateTime(2026, 2, 1, 22, 0, 0) };
        var r = await SyncEngine.RunAsync(plan, Source, () => new LocalTarget(dst), settings, new ProgressCounter("x"), _ => { }, default);

        // Not one call that writes reached the source library, and it holds what it held.
        Assert.Empty(_drive.Calls);
        Assert.Equal(0, _drive.Uploads);
        Assert.Equal(before, _drive.Items.Keys.Order().ToList());
        Assert.False(File.Exists(Path.Combine(dst, "extra.txt")));
        Assert.Equal(1, r.FilesCopied);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dst, "a", "b.txt")));
        Assert.Equal(T0, File.GetLastWriteTimeUtc(Path.Combine(dst, "a", "b.txt")));
        // A OneNote notebook is left alone.
        Assert.False(Directory.Exists(Path.Combine(dst, "Notes")));
    }

    [Fact]
    public void Lists_files_folders_and_packages()
    {
        _drive.AddFile("Backup/Server/f.txt", "12345", T0);
        _drive.Items["Backup/Server/sub"] = new FakeDrive.Node { Folder = true };
        _drive.Items["Backup/Server/Book"] = new FakeDrive.Node { Folder = true, Package = true };
        using var store = Store();

        var list = store.List("").OrderBy(e => e.Name).ToList();
        Assert.Equal(["Book", "f.txt", "sub"], list.Select(e => e.Name));
        Assert.True(list[0].Link);
        Assert.False(list[0].IsDirectory);
        Assert.Equal((5L, T0), (list[1].Size, list[1].ModifiedUtc));
        Assert.True(list[2].IsDirectory);
        Assert.Equal("Finance · Documents › sub › x.txt", store.Display("sub/x.txt"));
    }

    [Fact]
    public void A_file_given_up_before_its_name_is_never_uploaded()
    {
        _drive.Items["Backup"] = new FakeDrive.Node { Folder = true };
        _drive.Items["Backup/Server"] = new FakeDrive.Node { Folder = true };
        using (var store = Store())
        {
            using (var w = store.Create("a.txt" + SyncEngine.TempSuffix)) w.WriteByte(1);
            Assert.False(store.FileExists("a.txt"));
            store.Delete("a.txt" + SyncEngine.TempSuffix, false);
        }
        Assert.Equal(0, _drive.Uploads);
        Assert.DoesNotContain(_drive.Calls, c => c.StartsWith("delete"));
        Assert.Empty(Directory.EnumerateFiles(Buffers));
    }

    [Fact]
    public void A_file_named_but_not_given_its_time_is_uploaded_when_the_store_closes()
    {
        _drive.Items["Backup"] = new FakeDrive.Node { Folder = true };
        _drive.Items["Backup/Server"] = new FakeDrive.Node { Folder = true };
        using (var store = Store())
        {
            using (var w = store.Create("tmp")) w.Write("hi"u8);
            store.Replace("tmp", "a.txt");
            Assert.True(store.FileExists("a.txt"));
            Assert.Equal(0, _drive.Uploads);
        }
        Assert.Equal("hi", _drive.Text("Backup/Server/a.txt"));
        Assert.False(_drive.Items.ContainsKey("Backup/Server/tmp"));
    }

    [Fact]
    public void Moves_and_sets_times_of_items_already_in_the_library()
    {
        _drive.AddFile("Backup/Server/a.txt", "a", T0);
        _drive.Items["Backup/Server/_versions"] = new FakeDrive.Node { Folder = true };
        using var store = Store();

        store.Move("a.txt", "_versions/a.txt");
        store.SetModified("_versions/a.txt", T0.AddDays(1));

        Assert.Equal(T0.AddDays(1), _drive.Items["Backup/Server/_versions/a.txt"].Modified);
        Assert.Contains("update Backup/Server/a.txt -> Backup/Server/_versions/a.txt", _drive.Calls);
    }

    [Fact]
    public void A_file_in_the_way_of_a_folder_is_an_error()
    {
        _drive.AddFile("Backup/Server", "x", T0);
        using var store = Store();
        Assert.Throws<IOException>(() => store.CreateDirectory(""));
    }
}

/// <summary>Graph over HTTP, against a fake server.</summary>
public sealed class GraphApiTests
{
    private sealed class FakeHttp(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, bool Auth, string? Range, string? Body)> Requests = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct)
        {
            string? body = null;
            if (request.Content is { } c)
                body = c.Headers.ContentType?.MediaType == "application/json" ? c.ReadAsStringAsync(ct).GetAwaiter().GetResult() : $"{c.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult().Length} bytes";
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization != null, request.Content?.Headers.ContentRange?.ToString(), body));
            return answer(request, body);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(Send(request, ct));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private readonly List<TimeSpan> _waits = [];

    private GraphApi Api(FakeHttp http, bool readOnly = false) => new(_ => Task.FromResult("token"), readOnly, new HttpMessageInvoker(http), _waits.Add);

    [Fact]
    public void A_read_only_connection_sends_nothing_that_writes()
    {
        var http = new FakeHttp((_, _) => Json("""{"id":"1","name":"a","folder":{}}"""));
        var drive = new GraphDrive(Api(http, readOnly: true), "d");
        Assert.NotNull(drive.Get("a"));
        Assert.Throws<InvalidOperationException>(() => drive.Delete("a"));
        Assert.Throws<InvalidOperationException>(() => drive.CreateFolder("", "b"));
        Assert.Throws<InvalidOperationException>(() => drive.Update("a", null, DateTime.UtcNow));
        Assert.Throws<InvalidOperationException>(() => drive.Upload("c.txt", new MemoryStream([1]), null));
        Assert.Throws<InvalidOperationException>(() => drive.Upload("e.txt", new MemoryStream(), null));
        // Only the GET of the first call left.
        Assert.Equal([HttpMethod.Get], http.Requests.Select(r => r.Method));
    }

    [Fact]
    public void Lists_every_page()
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.ToString().Contains("skiptoken")
            ? Json("""{"value":[{"id":"2","name":"b.txt","size":3,"file":{},"fileSystemInfo":{"lastModifiedDateTime":"2026-01-10T08:00:00Z"}}]}""")
            : Json("""{"value":[{"id":"1","name":"a","folder":{"childCount":0}}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/next?skiptoken=x"}"""));
        var items = new GraphDrive(Api(http), "b!d").Children("My Folder/#1").ToList();

        Assert.Equal(["a", "b.txt"], items.Select(i => i.Name));
        Assert.True(items[0].IsFolder);
        Assert.Equal(new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc), items[1].ModifiedUtc);
        Assert.StartsWith("https://graph.microsoft.com/v1.0/drives/b%21d/root:/My%20Folder/%231:/children?", http.Requests[0].Url);
        Assert.All(http.Requests, r => Assert.True(r.Auth));
    }

    [Fact]
    public void Waits_as_long_as_the_throttling_says_then_tries_again()
    {
        var calls = 0;
        var http = new FakeHttp((_, _) =>
        {
            if (++calls > 2) return Json("""{"id":"1","name":"","folder":{}}""");
            var busy = new HttpResponseMessage(calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable);
            if (calls == 1) busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return busy;
        });
        var api = Api(http);
        Assert.NotNull(new GraphDrive(api, "d").Get(""));
        Assert.Equal(3, calls);
        Assert.Equal(TimeSpan.FromSeconds(7), _waits[0]);
        Assert.Equal(2, api.Retries);
    }

    [Fact]
    public void Gives_up_after_the_last_attempt_with_graphs_message()
    {
        var http = new FakeHttp((_, _) => Json("""{"error":{"code":"serviceNotAvailable","message":"Try later"}}""", HttpStatusCode.ServiceUnavailable));
        var e = Assert.Throws<GraphException>(() => new GraphDrive(Api(http), "d").Children("").ToList());
        Assert.Contains("Try later", e.Message);
        Assert.Equal(GraphApi.MaxAttempts, http.Requests.Count);
    }

    [Fact]
    public void A_dropped_line_is_waited_for_past_the_usual_attempts()
    {
        var calls = 0;
        var http = new FakeHttp((_, _) => ++calls <= GraphApi.MaxAttempts + 3
            ? throw new HttpRequestException("No route to host", new System.Net.Sockets.SocketException())
            : Json("""{"id":"1","name":"","folder":{}}"""));
        var lineWaits = new List<TimeSpan>();
        var api = Api(http);
        api.Line = new LinePolicy { Outage = TimeSpan.FromMinutes(60), Sleep = (d, _) => lineWaits.Add(d) };
        Assert.NotNull(new GraphDrive(api, "d").Get(""));
        Assert.Equal(GraphApi.MaxAttempts + 4, calls);

        // A busy service is not the line: it gives up after the usual attempts.
        var busy = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var api2 = Api(busy);
        api2.Line = new LinePolicy { Outage = TimeSpan.FromMinutes(60), Sleep = (_, _) => { } };
        Assert.ThrowsAny<Exception>(() => new GraphDrive(api2, "d").Children("").ToList());
        Assert.Equal(GraphApi.MaxAttempts, busy.Requests.Count);

        // Without the job's outage (tests, checks from the editor) the usual attempts only.
        calls = 0;
        Assert.Throws<GraphException>(() => new GraphDrive(Api(http), "d").Get(""));
        Assert.Equal(GraphApi.MaxAttempts, calls);
    }

    [Fact]
    public void Missing_and_denied_items_are_what_the_engine_expects()
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.ToString().Contains("secret")
            ? Json("""{"error":{"code":"accessDenied","message":"No"}}""", HttpStatusCode.Forbidden)
            : Json("""{"error":{"code":"itemNotFound","message":"Gone"}}""", HttpStatusCode.NotFound));
        var drive = new GraphDrive(Api(http), "d");
        Assert.Null(drive.Get("nothing"));
        Assert.Throws<DirectoryNotFoundException>(() => drive.Children("nothing").ToList());
        Assert.Throws<UnauthorizedAccessException>(() => drive.Get("secret"));
        drive.Delete("nothing"); // already gone: no error
    }

    [Fact]
    public void Uploads_large_files_in_pieces_without_the_token_and_with_the_time()
    {
        var length = GraphDrive.ChunkSize * 2 + 5;
        var http = new FakeHttp((r, _) =>
        {
            var url = r.RequestUri!.ToString();
            if (url.EndsWith("createUploadSession")) return Json("""{"uploadUrl":"https://tenant.sharepoint.com/upload/123"}""");
            var range = r.Content!.Headers.ContentRange!;
            return range.To == length - 1 ? Json("""{"id":"9"}""", HttpStatusCode.Created) : Json("""{"nextExpectedRanges":[]}""", HttpStatusCode.Accepted);
        });
        var time = new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);
        new GraphDrive(Api(http), "d").Upload("Backup/big.bin", new MemoryStream(new byte[length]), time);

        var session = http.Requests[0];
        Assert.EndsWith("/drives/d/root:/Backup/big.bin:/createUploadSession", session.Url);
        var item = JsonNode.Parse(session.Body!)!["item"]!;
        Assert.Equal("replace", item["@microsoft.graph.conflictBehavior"]!.GetValue<string>());
        Assert.Equal("2026-01-10T08:00:00.000Z", item["fileSystemInfo"]!["lastModifiedDateTime"]!.GetValue<string>());

        var pieces = http.Requests.Skip(1).ToList();
        Assert.Equal(3, pieces.Count);
        Assert.All(pieces, p => Assert.False(p.Auth));
        Assert.Equal($"bytes 0-{GraphDrive.ChunkSize - 1}/{length}", pieces[0].Range);
        Assert.Equal($"bytes {GraphDrive.ChunkSize * 2}-{length - 1}/{length}", pieces[2].Range);
        Assert.Equal(0, GraphDrive.ChunkSize % (320 * 1024));
    }

    [Fact]
    public void A_piece_refused_ends_the_session_and_fails_the_file()
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.ToString().EndsWith("createUploadSession")
            ? Json("""{"uploadUrl":"https://tenant.sharepoint.com/upload/123"}""")
            : r.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : Json("""{"error":{"code":"invalidRange","message":"Bad range"}}""", HttpStatusCode.RequestedRangeNotSatisfiable));
        Assert.Throws<GraphException>(() => new GraphDrive(Api(http), "d").Upload("a.bin", new MemoryStream(new byte[10]), null));
        Assert.Equal(HttpMethod.Delete, http.Requests[^1].Method);
    }

    [Fact]
    public void An_empty_file_is_put_then_given_its_time()
    {
        var http = new FakeHttp((_, _) => Json("""{"id":"1"}"""));
        new GraphDrive(Api(http), "d").Upload("empty.txt", new MemoryStream(), DateTime.UtcNow);
        Assert.Equal(HttpMethod.Put, http.Requests[0].Method);
        Assert.Contains("/root:/empty.txt:/content", http.Requests[0].Url);
        Assert.Equal(HttpMethod.Patch, http.Requests[1].Method);
        Assert.Contains("fileSystemInfo", http.Requests[1].Body);
    }

    [Fact]
    public void Downloads_from_the_redirect_without_the_token()
    {
        var http = new FakeHttp((r, _) =>
        {
            if (r.RequestUri!.Host == "graph.microsoft.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://tenant.sharepoint.com/download?tempauth=x");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("data"u8.ToArray()) };
        });
        using var s = new GraphDrive(Api(http), "d").Download("a.txt");
        Assert.Equal("data", new StreamReader(s).ReadToEnd());
        Assert.True(http.Requests[0].Auth);
        Assert.False(http.Requests[1].Auth);
    }

    [Fact]
    public void A_folder_already_there_is_no_error()
    {
        var http = new FakeHttp((_, _) => Json("""{"error":{"code":"nameAlreadyExists","message":"Exists"}}""", HttpStatusCode.Conflict));
        new GraphDrive(Api(http), "d").CreateFolder("", "Backup");
        Assert.EndsWith("/drives/d/root/children", http.Requests[0].Url);
        Assert.Contains("\"fail\"", http.Requests[0].Body);
    }

    [Fact]
    public void Browses_sites_by_address_and_their_libraries()
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/drives")
            ? Json("""{"value":[{"id":"b!lib","name":"Documents","webUrl":"https://x"}]}""")
            : Json("""{"id":"contoso.sharepoint.com,1,2","displayName":"Finance","webUrl":"https://contoso.sharepoint.com/sites/finance"}"""));
        var api = Api(http);
        var sites = M365.Browse(api, M365AccessKind.App, new M365Node { Kind = M365NodeKind.Group, Id = M365Groups.Sites }, "https://contoso.sharepoint.com/sites/finance", "en");
        Assert.Contains("/sites/contoso.sharepoint.com:/sites/finance", http.Requests[0].Url);
        var site = Assert.Single(sites);
        var drive = Assert.Single(M365.Browse(api, M365AccessKind.App, site, null, "en"));
        Assert.Equal("Finance · Documents", drive.DriveName);
        Assert.Equal("b!lib", drive.DriveId);

        var first = M365.Browse(api, M365AccessKind.App, null, null, "en");
        Assert.Equal([M365Groups.Sites, M365Groups.UserDrives], first.Select(n => n.Id));
    }
}

public sealed class M365PathTests
{
    [Fact]
    public void Parses_and_writes_library_folders()
    {
        var m = M365Location.TryParse(@"m365://b!abc-_1/Backup\Server/")!;
        Assert.Equal(("b!abc-_1", "Backup/Server"), (m.DriveId, m.FolderPath));
        Assert.Equal("m365://b!abc-_1/Backup/Server", m.ToString());
        Assert.Equal("Backup/Server/a/b.txt", m.Resolve("a/b.txt"));
        Assert.Equal("Finance · Documents › Backup › Server", m.Describe("Finance · Documents"));
        Assert.Equal("", M365Location.TryParse("m365://drive")!.FolderPath);
        Assert.Null(M365Location.TryParse("m365:///folder"));
        Assert.Null(M365Location.TryParse("m365://d/a/../b"));
        Assert.Null(M365Location.TryParse("m365://d e/a"));
    }

    [Fact]
    public void A_read_only_account_asks_for_nothing_that_writes()
    {
        Assert.DoesNotContain(M365.UserScopes(readOnly: true), s => s.Contains("Write"));
        Assert.Contains("https://graph.microsoft.com/Files.Read.All", M365.UserScopes(readOnly: true));
        Assert.Contains("https://graph.microsoft.com/Files.ReadWrite.All", M365.UserScopes(readOnly: false));
        Assert.EndsWith(Loc.T("m365.account.readonly"), new M365Account { UserName = "a@b.c", ReadOnly = true }.Label);
    }

    [Fact]
    public void Library_folders_behave_like_other_paths()
    {
        Assert.True(PathUtil.IsAbsolute("m365://d/Backup"));
        Assert.Equal("m365://d/Backup/Server", PathUtil.Combine("m365://d/Backup", "Server"));
        Assert.Equal("m365://d/Backup", PathUtil.NormalizeDir("m365://d/Backup/"));
        Assert.True(PathUtil.Overlaps("m365://d/Backup", "m365://d/Backup/Server"));
        Assert.False(PathUtil.Overlaps("m365://d/Backup", "m365://e/Backup"));
        Assert.Equal("Server", PathUtil.LastName("m365://d/Backup/Server"));
    }

    [Fact]
    public void A_library_folder_needs_an_account_and_no_password()
    {
        var job = new CopyJob
        {
            Name = "x",
            Source = new JobEndpoint { Path = @"D:\Data" },
            Destination = new JobEndpoint { Path = "m365://d/Backup" },
        };
        Assert.Contains(Loc.Tl("en", "val.m365.account.destination"), JobValidator.Validate(job, "en"));

        job.Destination.Account = "acc";
        Assert.Empty(JobValidator.Validate(job, "en"));

        job.Destination.Credential = new StoredCredential { UserName = "u", Password = "p" };
        Assert.Contains(Loc.Tl("en", "val.cred.destination"), JobValidator.Validate(job, "en"));
    }

    [Fact]
    public void The_summary_names_the_library_and_the_account()
    {
        var job = new CopyJob
        {
            Name = "x",
            Source = new JobEndpoint { Path = @"D:\Data" },
            Destination = new JobEndpoint { Path = "m365://d/Backup", Account = "acc", DriveName = "Finance · Documents" },
        };
        Loc.Language = "en";
        try
        {
            var lines = JobDescriber.Describe(job, new Dictionary<string, string> { ["acc"] = "backup@contoso.com" }).Select(l => l.Text).ToList();
            Assert.Contains(lines, l => l.Contains("Finance · Documents › Backup") && l.Contains("backup@contoso.com"));
            Assert.Contains(Loc.T("sum.engine.m365"), lines);
            Assert.DoesNotContain(lines, l => l.Contains('['));
            Assert.Equal("Finance · Documents › Backup", job.DestinationSummary);
        }
        finally
        {
            Loc.Language = "it";
        }
    }
}
