using AgsCopy.Core;
using AgsCopy.Core.Credentials;
using AgsCopy.Core.Ipc;
using AgsCopy.Core.Models;
using AgsCopy.Core.Sync;

namespace AgsCopy.Service;

/// <summary>The encryption passwords of the jobs: kept encrypted with DPAPI, turned into keys for runs and restores.</summary>
public static class EncryptionKeys
{
    /// <summary>
    /// What a saved job keeps: a password typed now (the one before, if different, goes to the previous ones),
    /// otherwise what was stored. Encryption on requires a password.
    /// </summary>
    public static JobEncryption? Protect(CopyJob job, JobEncryption? stored, string? lang)
    {
        var typed = job.Encryption?.Password;
        JobEncryption? result;
        if (!string.IsNullOrEmpty(typed))
        {
            if (typed.Length < 8) throw new ServiceException(Loc.Tl(lang, "err.encrypt.short"));
            if (stored?.ProtectedPassword is { } p && Unprotect(p) == typed) result = Json.Clone(stored);
            else
            {
                var previous = stored?.Previous.ToList() ?? [];
                if (stored is { ProtectedPassword: { } old, Salt: { } salt })
                    previous.Add(new EncryptionKeyRecord { Salt = salt, Rounds = stored.Rounds, ProtectedPassword = old, RetiredUtc = DateTime.UtcNow });
                result = new JobEncryption
                {
                    ProtectedPassword = CredentialProtector.Protect(typed),
                    Salt = Convert.ToBase64String(CryptKey.NewSalt()),
                    Rounds = CryptKey.Iterations,
                    Previous = previous,
                    ChangedUtc = DateTime.UtcNow,
                };
            }
        }
        else result = stored == null ? null : Json.Clone(stored);

        if (job.Options.Encrypt && result?.ProtectedPassword == null) throw new ServiceException(Loc.Tl(lang, "err.encrypt.password"));
        if (result != null)
        {
            result.Password = null;
            result.HasPassword = false;
        }
        return result;
    }

    /// <summary>
    /// The key new files are written with, or null when the job does not encrypt. A job that encrypts without a
    /// usable password fails: it must never write plain copies instead.
    /// </summary>
    public static CryptKey? Current(CopyJob job, string? lang)
    {
        if (!job.Options.Encrypt) return null;
        if (job.Encryption is not { ProtectedPassword: { } p, Salt: { } salt } e || e.Rounds < 1000)
            throw new ServiceException(Loc.Tl(lang, "err.encrypt.password"));
        return CryptKey.Derive(Unprotect(p), Convert.FromBase64String(salt), e.Rounds);
    }

    /// <summary>
    /// The keys to try on a file: the current password and those used before, each with the file's own salt. Its key
    /// check tells which one wrote it, so a password typed again on another computer (another salt) opens the old files.
    /// </summary>
    public static Func<byte[], int, IEnumerable<CryptKey>> Lookup(CopyJob? job)
    {
        var passwords = new List<string>();
        if (job?.Encryption is { } e)
        {
            if (e.ProtectedPassword is { } p) passwords.Add(Unprotect(p));
            passwords.AddRange(e.Previous.Where(x => x.ProtectedPassword.Length > 0).Select(x => Unprotect(x.ProtectedPassword)));
        }
        // A backup copy holds the files of the job it copies, encrypted with that job's passwords.
        if (job?.CopyOf?.JobEncryption is { } c)
        {
            if (c.ProtectedPassword is { } p) passwords.Add(Unprotect(p));
            passwords.AddRange(c.Previous.Where(x => x.ProtectedPassword.Length > 0).Select(x => Unprotect(x.ProtectedPassword)));
        }
        return CryptKey.Candidates(passwords);
    }

    /// <summary>The passwords used before the current one, for an export that includes passwords.</summary>
    public static List<string> PreviousPasswords(JobEncryption? e) =>
        e?.Previous.Where(x => x.ProtectedPassword.Length > 0).Select(x => Unprotect(x.ProtectedPassword)).ToList() ?? [];

    /// <summary>The plain password, for an export that includes passwords.</summary>
    public static string? Password(JobEncryption? e) => e?.ProtectedPassword is { } p ? Unprotect(p) : null;

    private static string Unprotect(string p) => CredentialProtector.Unprotect(p);
}
