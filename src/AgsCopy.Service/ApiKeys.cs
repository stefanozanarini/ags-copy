using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgsCopy.Core;
using AgsCopy.Core.Ipc;

namespace AgsCopy.Service;

/// <summary>
/// The API's keys in %ProgramData%\AGS-Copy\api-keys.json: their SHA-256 only, so the file opens nothing. A key is
/// "agsc_" and 43 random characters (256 bits), shown once when it is made.
/// </summary>
public sealed class ApiKeys
{
    private const string KeyStart = "agsc_";
    private readonly object _lock = new();
    private readonly List<ApiKey> _keys;
    private readonly ILogger<ApiKeys> _log;
    private DateTime _lastSaved;

    public ApiKeys(ILogger<ApiKeys> log)
    {
        _log = log;
        _keys = Load();
    }

    public List<ApiKey> List()
    {
        lock (_lock)
            return _keys.Select(k => { var c = Json.Clone(k); c.Hash = null; return c; }).OrderBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public ApiKeyCreateResponse Create(ApiKeyCreateRequest req, string? lang)
    {
        var name = req.Name.Trim();
        if (name.Length == 0) throw new ServiceException(Loc.Tl(lang, "err.api.name"));
        var secret = KeyStart + Base64Url(RandomNumberGenerator.GetBytes(32));
        var key = new ApiKey
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Scope = req.Scope,
            Prefix = secret[..(KeyStart.Length + 6)],
            Hash = Hash(secret),
            CreatedUtc = DateTime.UtcNow,
        };
        lock (_lock)
        {
            if (_keys.Any(k => k.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) throw new ServiceException(Loc.Fl(lang, "err.api.dupname", name));
            _keys.Add(key);
            Persist();
        }
        _log.LogInformation("API key {Name} ({Scope}) created", name, req.Scope);
        var shown = Json.Clone(key);
        shown.Hash = null;
        return new ApiKeyCreateResponse { Key = shown, Secret = secret };
    }

    /// <summary>A new key with this name, the keys it had before deleted (they stop working).</summary>
    public ApiKeyCreateResponse Replace(ApiKeyCreateRequest req, string? lang)
    {
        lock (_lock)
        {
            var name = req.Name.Trim();
            if (_keys.RemoveAll(k => k.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) > 0) Persist();
            return Create(req, lang);
        }
    }

    public void Delete(string id)
    {
        lock (_lock)
        {
            if (_keys.RemoveAll(k => k.Id == id) > 0) Persist();
        }
        _log.LogInformation("API key {Id} deleted", id);
    }

    /// <summary>The key a request carries, or null. Compared in constant time; its last use is noted (saved at most once a minute).</summary>
    public ApiKey? Find(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || !secret.StartsWith(KeyStart, StringComparison.Ordinal)) return null;
        var hash = Convert.FromHexString(Hash(secret));
        lock (_lock)
        {
            var key = _keys.FirstOrDefault(k => k.Hash != null && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(k.Hash), hash));
            if (key == null) return null;
            key.LastUsedUtc = DateTime.UtcNow;
            if (DateTime.UtcNow - _lastSaved > TimeSpan.FromMinutes(1)) Persist();
            return Json.Clone(key);
        }
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private List<ApiKey> Load()
    {
        try
        {
            if (File.Exists(AppPaths.ApiKeysFile))
                return JsonSerializer.Deserialize<List<ApiKey>>(File.ReadAllText(AppPaths.ApiKeysFile), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _log.LogError(e, "Cannot read {File}", AppPaths.ApiKeysFile);
        }
        return [];
    }

    private void Persist()
    {
        _lastSaved = DateTime.UtcNow;
        try
        {
            DataDirectory.WriteAtomic(AppPaths.ApiKeysFile, JsonSerializer.Serialize(_keys, Json.Indented));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(e, "Cannot save {File}", AppPaths.ApiKeysFile);
        }
    }
}
