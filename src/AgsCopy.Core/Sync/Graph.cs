using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgsCopy.Core.Ipc;

namespace AgsCopy.Core.Sync;

/// <summary>A file or folder of a OneDrive or SharePoint library.</summary>
/// <param name="IsPackage">A OneNote notebook and the like: a folder for Graph, but not one to copy.</param>
public sealed record GraphItem(string Id, string Name, bool IsFolder, long Size, DateTime ModifiedUtc, bool IsPackage = false);

/// <summary>
/// What the store needs from one drive. Paths are below the drive's root, '/' separated ("" = the root).
/// Missing items throw <see cref="FileNotFoundException"/>, denied ones <see cref="UnauthorizedAccessException"/>,
/// anything else <see cref="GraphException"/>: all of them the copy engine records against the file.
/// </summary>
public interface IGraphReader
{
    /// <summary>The item, or null when there is none.</summary>
    GraphItem? Get(string path);

    IEnumerable<GraphItem> Children(string path);

    Stream Download(string path);
}

/// <summary>A drive that may also be written: only ever a destination's.</summary>
public interface IGraphDrive : IGraphReader
{
    /// <summary>A folder in an existing folder; one already there is no error.</summary>
    void CreateFolder(string parentPath, string name);

    /// <summary>Writes the file whole, replacing one already there, with its modified time when given.</summary>
    void Upload(string path, Stream content, DateTime? modifiedUtc);

    /// <summary>Moves or renames (<paramref name="newPath"/>), and/or sets the modified time.</summary>
    void Update(string path, string? newPath, DateTime? modifiedUtc);

    /// <summary>Deletes a file, or a folder with what it holds (to the recycle bin).</summary>
    void Delete(string path);
}

public sealed class GraphException(string message, HttpStatusCode status, string? code = null) : IOException(message)
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;
}

/// <summary>
/// Microsoft Graph over HTTP: the access token on every call, Retry-After honoured on throttling
/// (429, 503) and backoff on gateways and dropped connections. Synchronous, like the stores.
/// </summary>
public sealed class GraphApi
{
    public const string Root = "https://graph.microsoft.com/v1.0";
    public const int MaxAttempts = 8;
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    private static readonly Lazy<HttpMessageInvoker> SharedHttp = new(() => new HttpMessageInvoker(new SocketsHttpHandler
    {
        // Downloads redirect to a pre-authenticated URL that must not get the token: followed by hand.
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    }));

    private readonly HttpMessageInvoker _http;
    private readonly Func<CancellationToken, Task<string>> _token;
    private readonly Action<TimeSpan> _sleep;

    /// <param name="token">The access token for Graph (MSAL caches and refreshes it).</param>
    /// <param name="readOnly">Sources, listings, restores and the picker: only GET is sent, anything else throws before leaving.</param>
    /// <param name="http">Tests pass a fake; null = the process-wide client.</param>
    /// <param name="sleep">Tests pass one that only records the waits.</param>
    public GraphApi(Func<CancellationToken, Task<string>> token, bool readOnly = false, HttpMessageInvoker? http = null, Action<TimeSpan>? sleep = null)
    {
        _token = token;
        ReadOnly = readOnly;
        _http = http ?? SharedHttp.Value;
        _sleep = sleep ?? Thread.Sleep;
    }

    /// <summary>A source's connection: nothing in the library can be created, changed or deleted through it.</summary>
    public bool ReadOnly { get; }

    /// <summary>
    /// The run's patience with a line that drops: past the usual attempts, a call that fails because the connection
    /// went is tried again until the line has been down for <see cref="LinePolicy.Outage"/>. None by default.
    /// </summary>
    public LinePolicy Line { get; set; } = LinePolicy.None;

    /// <summary>One attempt that takes longer than this is given up and tried again: a connection that went silent.</summary>
    public static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>A download that receives nothing for this long is dropped (and taken up again where the caller can).</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    private int _retries;

    /// <summary>Calls sent again after throttling or a failure, for logs and tests.</summary>
    public int Retries => _retries;

    /// <summary>
    /// Sends a request built fresh for every attempt. With <paramref name="auth"/> false (upload and download
    /// URLs, pre-authenticated) no token is sent. Failures other than throttling come back as they are.
    /// </summary>
    public HttpResponseMessage Send(Func<HttpRequestMessage> build, bool auth = true, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var line = Line;
        var down = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            line.Cancel.ThrowIfCancellationRequested();
            using var req = build();
            // Not an I/O error the engine would note and pass over: the run stops.
            if (ReadOnly && req.Method != HttpMethod.Get && req.Method != HttpMethod.Head)
                throw new InvalidOperationException($"Read-only connection: {req.Method} {req.RequestUri} refused");
            HttpResponseMessage? res = null;
            Exception? failure = null;
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(line.Cancel);
            attemptCts.CancelAfter(RequestTimeout);
            try
            {
                if (auth) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token(attemptCts.Token).GetAwaiter().GetResult());
                res = _http.Send(req, attemptCts.Token);
                if (completion == HttpCompletionOption.ResponseContentRead && res.Content is { } c)
                    c.LoadIntoBufferAsync().WaitAsync(attemptCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (line.Cancel.IsCancellationRequested)
            {
                res?.Dispose();
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException || LinePolicy.IsLineDown(e))
            {
                res?.Dispose();
                res = null;
                failure = e is OperationCanceledException ? new TimeoutException($"No answer within {RequestTimeout.TotalMinutes:0} minutes", e) : e;
            }
            if (res != null && !Retryable(res.StatusCode)) return res;
            // The usual attempts, then, while the line is down, more of them until the job's outage has passed.
            // A gateway that gets no answer (502, 504) is the line too; a busy service (429, 503) is not waited for longer.
            var lineDown = failure != null || res!.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;
            if (attempt >= MaxAttempts && (down >= line.Outage || !lineDown))
            {
                if (res != null) return res;
                throw new GraphException(failure!.Message, 0);
            }
            var wait = res != null && RetryAfter(res) is { } after ? after : attempt < MaxAttempts ? Backoff(attempt) : LinePolicy.Backoff(attempt - MaxAttempts + 1);
            if (wait > MaxWait) wait = MaxWait;
            if (attempt >= MaxAttempts && down + wait > line.Outage) wait = line.Outage - down;
            res?.Dispose();
            Interlocked.Increment(ref _retries);
            if (attempt >= MaxAttempts)
                line.Log?.Invoke($"The line dropped ({req.RequestUri?.Host}: {failure?.Message ?? "no answer"}): trying again in {(int)wait.TotalSeconds}s, down for {(int)down.TotalMinutes} of {(int)line.Outage.TotalMinutes} min");
            if (line.Outage > TimeSpan.Zero) line.Sleep(wait, line.Cancel);
            else _sleep(wait);
            down += wait;
        }
    }

    private static bool Retryable(HttpStatusCode s) =>
        s is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;

    private static TimeSpan? RetryAfter(HttpResponseMessage res)
    {
        var h = res.Headers.RetryAfter;
        if (h?.Delta is { } d) return d;
        if (h?.Date is { } date) return date > DateTimeOffset.UtcNow ? date - DateTimeOffset.UtcNow : TimeSpan.Zero;
        return null;
    }

    /// <summary>2, 4, 8 … seconds, up to a minute.</summary>
    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(attempt, 6)));

    /// <summary>A JSON call to Graph; a failure throws (see <see cref="IGraphDrive"/>).</summary>
    public JsonNode? Json(HttpMethod method, string url, JsonNode? body = null)
    {
        using var res = Send(() => Request(method, url, body));
        Check(res, url);
        var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    /// <summary>Every item of a collection, following @odata.nextLink.</summary>
    public IEnumerable<JsonNode> Pages(string url)
    {
        for (var next = url; next != null;)
        {
            var page = Json(HttpMethod.Get, next);
            foreach (var v in page?["value"]?.AsArray() ?? []) if (v != null) yield return v;
            next = page?["@odata.nextLink"]?.GetValue<string>();
        }
    }

    public static HttpRequestMessage Request(HttpMethod method, string url, JsonNode? body = null)
    {
        var req = new HttpRequestMessage(method, url.StartsWith("https://", StringComparison.Ordinal) ? url : Root + url);
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    /// <summary>Throws for an answer that is not a success, with Graph's own message.</summary>
    public static void Check(HttpResponseMessage res, string what)
    {
        if (res.IsSuccessStatusCode) return;
        string? code = null, message = null;
        try
        {
            var error = JsonNode.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult())?["error"];
            code = error?["code"]?.GetValue<string>();
            message = error?["message"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or HttpRequestException)
        {
        }
        var text = $"{(int)res.StatusCode} {message ?? res.ReasonPhrase} ({what})";
        throw res.StatusCode switch
        {
            HttpStatusCode.NotFound => new FileNotFoundException(text),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new UnauthorizedAccessException(text),
            _ => new GraphException(text, res.StatusCode, code),
        };
    }

    /// <summary>Graph's date and time as UTC, without the fraction a time may lose on the way back.</summary>
    public static DateTime ParseTime(JsonNode? value) =>
        value?.GetValue<string>() is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t.UtcDateTime
            : DateTime.MinValue;

    public static string FormatTime(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One OneDrive or document library through <see cref="GraphApi"/>, addressed by path.</summary>
public sealed class GraphDrive(GraphApi api, string driveId) : IGraphDrive
{
    /// <summary>Upload session pieces: a multiple of 320 KiB, as Graph requires; 10 MiB is what it suggests.</summary>
    public const int ChunkSize = 32 * 320 * 1024;

    private const string Select = "$select=id,name,size,folder,file,package,fileSystemInfo,lastModifiedDateTime";

    public string DriveId => driveId;

    /// <summary>/drives/{id}/root or /drives/{id}/root:/a/b: with each name escaped.</summary>
    private string Item(string path)
    {
        var p = path.Trim('/');
        return p.Length == 0
            ? $"/drives/{Uri.EscapeDataString(driveId)}/root"
            : $"/drives/{Uri.EscapeDataString(driveId)}/root:/{string.Join('/', p.Split('/').Select(Uri.EscapeDataString))}:";
    }

    /// <summary>/root/children, /root:/a/b:/children.</summary>
    private string Under(string path, string what) => Item(path) + "/" + what;

    private string Plain(string path) => Item(path).TrimEnd(':');

    public static GraphItem ToItem(JsonNode n)
    {
        var folder = n["folder"] != null;
        var package = n["package"] != null;
        var modified = n["fileSystemInfo"]?["lastModifiedDateTime"] ?? n["lastModifiedDateTime"];
        return new GraphItem(
            n["id"]?.GetValue<string>() ?? "",
            n["name"]?.GetValue<string>() ?? "",
            folder,
            folder ? 0 : n["size"]?.GetValue<long>() ?? 0,
            GraphApi.ParseTime(modified),
            package);
    }

    public GraphItem? Get(string path)
    {
        try
        {
            return api.Json(HttpMethod.Get, Plain(path) + "?" + Select) is { } n ? ToItem(n) : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public IEnumerable<GraphItem> Children(string path)
    {
        var url = Under(path, "children") + "?" + Select + "&$top=1000";
        try
        {
            return api.Pages(url).Select(ToItem).ToList();
        }
        catch (FileNotFoundException e)
        {
            throw new DirectoryNotFoundException(e.Message);
        }
    }

    public Stream Download(string path)
    {
        var url = Under(path, "content");
        var res = api.Send(() => GraphApi.Request(HttpMethod.Get, url), completion: HttpCompletionOption.ResponseHeadersRead);
        if (res.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
            && res.Headers.Location is { } location)
        {
            res.Dispose();
            res = api.Send(() => new HttpRequestMessage(HttpMethod.Get, location), auth: false, completion: HttpCompletionOption.ResponseHeadersRead);
        }
        try
        {
            GraphApi.Check(res, path);
        }
        catch
        {
            res.Dispose();
            throw;
        }
        return new ResponseStream(res);
    }

    public void CreateFolder(string parentPath, string name)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["folder"] = new JsonObject(),
            ["@microsoft.graph.conflictBehavior"] = "fail",
        };
        try
        {
            api.Json(HttpMethod.Post, Under(parentPath, "children"), body);
        }
        catch (GraphException e) when (e.Status == HttpStatusCode.Conflict)
        {
            // Already there (another worker, or a retry of this call).
        }
    }

    public void Upload(string path, Stream content, DateTime? modifiedUtc)
    {
        var length = content.Length - content.Position;
        if (length == 0)
        {
            // Upload sessions take no empty file: a plain PUT, then the time.
            using (var res = api.Send(() => new HttpRequestMessage(HttpMethod.Put, GraphApi.Root + Under(path, "content") + "?@microsoft.graph.conflictBehavior=replace")
                   { Content = new ByteArrayContent([]) }))
                GraphApi.Check(res, path);
            if (modifiedUtc is { } t) Update(path, null, t);
            return;
        }

        var item = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "replace" };
        if (modifiedUtc is { } m) item["fileSystemInfo"] = new JsonObject { ["lastModifiedDateTime"] = GraphApi.FormatTime(m) };
        var session = api.Json(HttpMethod.Post, Under(path, "createUploadSession"), new JsonObject { ["item"] = item });
        var uploadUrl = session?["uploadUrl"]?.GetValue<string>() ?? throw new GraphException("No upload URL (" + path + ")", 0);

        var start = content.Position;
        var buffer = new byte[(int)Math.Min(ChunkSize, length)];
        try
        {
            for (long offset = 0; offset < length;)
            {
                var size = (int)Math.Min(buffer.Length, length - offset);
                content.Position = start + offset;
                content.ReadExactly(buffer, 0, size);
                var from = offset;
                using var res = api.Send(() =>
                {
                    var body = new ByteArrayContent(buffer, 0, size);
                    body.Headers.ContentRange = new ContentRangeHeaderValue(from, from + size - 1, length);
                    return new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = body };
                }, auth: false);
                GraphApi.Check(res, path);
                offset += size;
            }
        }
        catch
        {
            // Lets the service drop what it got so far.
            try { api.Send(() => new HttpRequestMessage(HttpMethod.Delete, uploadUrl), auth: false).Dispose(); }
            catch (Exception e) when (e is IOException or HttpRequestException) { }
            throw;
        }
    }

    public void Update(string path, string? newPath, DateTime? modifiedUtc)
    {
        var body = new JsonObject();
        if (newPath != null)
        {
            var parent = SyncPath.Parent(newPath.Trim('/')) ?? "";
            var parentItem = Get(parent) ?? throw new DirectoryNotFoundException(parent);
            body["parentReference"] = new JsonObject { ["id"] = parentItem.Id };
            body["name"] = newPath.Trim('/')[(newPath.Trim('/').LastIndexOf('/') + 1)..];
        }
        if (modifiedUtc is { } t) body["fileSystemInfo"] = new JsonObject { ["lastModifiedDateTime"] = GraphApi.FormatTime(t) };
        api.Json(HttpMethod.Patch, Plain(path), body);
    }

    public void Delete(string path)
    {
        try
        {
            api.Json(HttpMethod.Delete, Plain(path));
        }
        catch (FileNotFoundException)
        {
            // Gone already, as a retry may find it.
        }
    }

    /// <summary>The body of a download; closing it ends the response.</summary>
    private sealed class ResponseStream(HttpResponseMessage res) : Stream
    {
        // A download that goes silent (a router that dropped the connection without a word) ends instead of waiting for ever.
        private readonly Stream _inner = new StallGuardStream(res.Content.ReadAsStream(), GraphApi.StallTimeout);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => res.Content.Headers.ContentLength ?? throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.ReadAsync(buffer, offset, count, ct);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                res.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
