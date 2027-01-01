using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AgsCopy.Core.Models;

namespace AgsCopy.Core.Ipc;

public sealed class JobExportRequest
{
    /// <summary>The jobs to export; empty for all of them.</summary>
    public List<Guid> Ids { get; set; } = [];

    /// <summary>Include the passwords, encrypted with <see cref="FilePassword"/>.</summary>
    public bool IncludePasswords { get; set; }

    public string? FilePassword { get; set; }
}

public sealed class JobExportResponse
{
    /// <summary>The file's text (JSON), saved by the client where the user chose.</summary>
    public string Content { get; set; } = "";
    public int Jobs { get; set; }
}

public sealed class JobImportRequest
{
    public string Content { get; set; } = "";

    /// <summary>The password the file's passwords were encrypted with; without it they are left out.</summary>
    public string? FilePassword { get; set; }

    /// <summary>Only read the file and say what it would add.</summary>
    public bool Preview { get; set; }

    /// <summary>
    /// For configurations pushed to computers (MSI property, import folder, command line): a job with the same name
    /// is updated in place, keeping its history, index and versions, and the passwords the file does not carry;
    /// jobs keep the enabled state they have in the file. Without it, jobs are added as new ones, switched off.
    /// </summary>
    public bool Apply { get; set; }
}

public sealed class JobImportResponse
{
    public List<JobImportItem> Jobs { get; set; } = [];

    /// <summary>The file holds passwords (encrypted with a password of its own).</summary>
    public bool HasPasswords { get; set; }

    /// <summary>The passwords were read and imported.</summary>
    public bool PasswordsImported { get; set; }

    public string? Computer { get; set; }
    public DateTime ExportedUtc { get; set; }
}

public sealed class JobImportItem
{
    /// <summary>With <see cref="JobImportRequest.Apply"/>: a job of this computer was updated rather than added.</summary>
    public bool Updated { get; set; }

    /// <summary>The id the job got here (after the import).</summary>
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public string? ScriptBefore { get; set; }
    public string? ScriptAfter { get; set; }
    /// <summary>What must be done here before it can run: passwords to type, Microsoft 365 accounts to choose, checks that fail.</summary>
    public List<string> ToDo { get; set; } = [];
}

/// <summary>
/// An exported set of jobs, as written to the .agscopy file. Passwords are never in the jobs: when included they
/// are in <see cref="Secrets"/>, encrypted with the password chosen for the file.
/// </summary>
public sealed class JobExportFile
{
    public const string FormatName = "ags-copy-jobs";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = CurrentVersion;
    public DateTime ExportedUtc { get; set; } = DateTime.UtcNow;
    public string? Computer { get; set; }
    public string? AppVersion { get; set; }
    public List<CopyJob> Jobs { get; set; } = [];

    /// <summary>The network accounts the jobs use: name and user.</summary>
    public List<NetworkAccount> NetworkAccounts { get; set; } = [];

    public SealedSecrets? Secrets { get; set; }
}

/// <summary>The passwords of an export, before they are sealed.</summary>
public sealed class ExportSecrets
{
    /// <summary>By "jobId/s0" (source 0), "jobId/d1" (destination 1): typed credentials.</summary>
    public Dictionary<string, ExportCredential> Endpoints { get; set; } = [];

    /// <summary>By job id: the encryption password, then those used before.</summary>
    public Dictionary<string, List<string>> Encryption { get; set; } = [];

    /// <summary>By network account id.</summary>
    public Dictionary<string, string> NetworkAccounts { get; set; } = [];

    public static string EndpointKey(Guid job, bool source, int index) => $"{job:N}/{(source ? 's' : 'd')}{index}";
}

public sealed class ExportCredential
{
    public string? Password { get; set; }
    public string? PrivateKey { get; set; }

    /// <summary>
    /// The machine the password is for (<see cref="PathUtil.HostOf"/>), sealed with it: someone who edits the
    /// readable part of the file to point the job elsewhere does not get the password sent there. Null in files
    /// from before 0.5.22.
    /// </summary>
    public string? Host { get; set; }
}

/// <summary>Text encrypted with a password: PBKDF2-SHA256, then AES-256-GCM.</summary>
public sealed class SealedSecrets
{
    public string Kdf { get; set; } = "pbkdf2-sha256";
    public int Rounds { get; set; }
    public string Salt { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Data { get; set; } = "";
    public string Tag { get; set; } = "";

    public const int MinPasswordLength = 8;

    public static SealedSecrets Seal(string text, string password, int rounds = 600_000)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(text);
        var data = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Key(password, salt, rounds), 16)) aes.Encrypt(nonce, plain, data, tag);
        return new SealedSecrets
        {
            Rounds = rounds,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Data = Convert.ToBase64String(data),
            Tag = Convert.ToBase64String(tag),
        };
    }

    /// <summary>The text, or null when the password is not the one it was sealed with.</summary>
    public string? Open(string password)
    {
        var data = Convert.FromBase64String(Data);
        var plain = new byte[data.Length];
        try
        {
            using var aes = new AesGcm(Key(password, Convert.FromBase64String(Salt), Rounds), 16);
            aes.Decrypt(Convert.FromBase64String(Nonce), data, Convert.FromBase64String(Tag), plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] Key(string password, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Math.Clamp(rounds, 100_000, 2_000_000), HashAlgorithmName.SHA256, 32);

    [JsonIgnore]
    public bool IsValid => Kdf == "pbkdf2-sha256" && Rounds > 0 && Salt.Length > 0 && Data.Length >= 0;
}
