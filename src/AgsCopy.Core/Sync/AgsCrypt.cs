using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace AgsCopy.Core.Sync;

/// <summary>
/// The key of an encrypted job: derived from its password and salt with PBKDF2-SHA256. The salt is written in
/// every file, so the password alone opens them on any computer.
/// </summary>
public sealed class CryptKey
{
    public const int Iterations = 600_000;
    public const int SaltLength = 16;

    public byte[] Salt { get; }
    public int Rounds { get; }
    internal byte[] Key { get; }

    /// <summary>Written in every file: tells the right password from a wrong one before anything is decrypted.</summary>
    internal byte[] Check { get; }

    private CryptKey(byte[] salt, int rounds, byte[] key)
    {
        Salt = salt;
        Rounds = rounds;
        Key = key;
        Check = HMACSHA256.HashData(key, "AGS-Copy key check v1"u8)[..16];
    }

    private static readonly ConcurrentDictionary<string, CryptKey> Cache = new();

    /// <summary>
    /// Rounds a file header may ask for. The header is written by whoever can write to the destination: 0 would
    /// stop a whole restore with an exception, int.MaxValue keep it busy for an hour per file.
    /// </summary>
    public const int MinRounds = 1000, MaxRounds = 2_000_000;

    /// <summary>The key of a password and salt; derived once per process (it takes a fraction of a second on purpose).</summary>
    public static CryptKey Derive(string password, byte[] salt, int rounds = Iterations)
    {
        if (rounds is < MinRounds or > MaxRounds) throw new CryptographicException($"Key derivation with {rounds} rounds refused.");
        // Each file a stranger plants brings its own salt: the cache does not grow with them.
        if (Cache.Count > 256) Cache.Clear();
        var id = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password))) + "|" + Convert.ToBase64String(salt) + "|" + rounds;
        return Cache.GetOrAdd(id, _ => new CryptKey(salt, rounds, Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, 32)));
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltLength);

    /// <summary>Whether this key is the one a file was written with (same salt and rounds).</summary>
    public bool Matches(ReadOnlySpan<byte> salt, int rounds) => rounds == Rounds && salt.SequenceEqual(Salt);

    /// <summary>The keys of these passwords for a file's salt and rounds: what <see cref="AgsCrypt"/> tries on it.</summary>
    public static Func<byte[], int, IEnumerable<CryptKey>> Candidates(IEnumerable<string> passwords)
    {
        var list = passwords.Distinct().ToList();
        return (salt, rounds) => rounds is < MinRounds or > MaxRounds ? [] : list.Select(p => Derive(p, salt, rounds));
    }
}

public enum CryptDamage
{
    None,
    /// <summary>Not an AGS-Copy encrypted file (no header).</summary>
    NotEncrypted,
    /// <summary>Written with another password: none of those given opens it.</summary>
    OtherKey,
    /// <summary>A part fails its authentication: damaged, changed, or a wrong password.</summary>
    Data,
    /// <summary>The file ends before its last part.</summary>
    Truncated,
}

/// <summary>
/// The encrypted files the copy engine writes, name.agsenc (after name.gz when the file is also compressed):
///
///   "AGSENC01" | rounds (int32 LE) | salt (16) | key check (16) | file salt (16) | parts
///
/// Each part is 64 KiB of the file (the last one shorter, maybe empty) encrypted with AES-256-GCM and followed
/// by its 16-byte tag. The file's own key is HKDF-SHA256 of the job's key with the file salt, so no two files
/// share a key; the nonce of a part is its number, with the last byte set on the last part, and the header is
/// authenticated with every part. A part changed, swapped, dropped or cut off fails, as does a wrong password.
/// The key check (an HMAC of the key) tells which of the passwords given wrote the file, or that none did.
/// File and folder names are not encrypted.
/// </summary>
public static class AgsCrypt
{
    public const string Suffix = ".agsenc";
    public const int PartSize = 1 << 16;
    private const int TagSize = 16;
    private static readonly byte[] Magic = "AGSENC01"u8.ToArray();
    public const int HeaderSize = 8 + 4 + CryptKey.SaltLength + 16 + 16;
    private const int CheckAt = 12 + CryptKey.SaltLength, FileSaltAt = CheckAt + 16;

    /// <summary>Whether name.agsenc is still a valid name.</summary>
    public static bool SuffixFits(string fileName)
    {
        var name = fileName + Suffix;
        return name.Length <= Compression.MaxNameLength && Encoding.UTF8.GetByteCount(name) <= Compression.MaxNameLength;
    }

    /// <summary>A stream that encrypts what is written to it into <paramref name="output"/>; dispose it to write the last part.</summary>
    public static Stream Encrypt(Stream output, CryptKey key)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), key.Rounds);
        key.Salt.CopyTo(header, 12);
        key.Check.CopyTo(header, CheckAt);
        RandomNumberGenerator.Fill(header.AsSpan(FileSaltAt));
        output.Write(header);
        return new Writer(output, FileKey(key, header), header);
    }

    /// <summary>
    /// Reads the header of an encrypted file: its salt and rounds, or null when the stream is not one.
    /// </summary>
    public static (byte[] Salt, int Rounds)? ReadHeader(Stream input, out byte[] header)
    {
        header = new byte[HeaderSize];
        if (input.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize || !header.AsSpan(0, 8).SequenceEqual(Magic)) return null;
        return (header[12..(12 + CryptKey.SaltLength)], BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)));
    }

    /// <summary>
    /// A stream that reads the file decrypted. <paramref name="keys"/> gives the keys to try for the file's salt and
    /// rounds (those of the job's passwords); the one whose check matches opens it. None does: <see cref="CryptographicException"/>,
    /// as for a part that fails.
    /// </summary>
    public static Stream Decrypt(Stream input, Func<byte[], int, IEnumerable<CryptKey>> keys)
    {
        if (ReadHeader(input, out var header) is not { } h) throw new InvalidDataException("Not an AGS-Copy encrypted file.");
        var key = KeyOf(header, h, keys) ?? throw new CryptographicException("The file was encrypted with another password.");
        return new Reader(input, FileKey(key, header), header);
    }

    private static CryptKey? KeyOf(byte[] header, (byte[] Salt, int Rounds) h, Func<byte[], int, IEnumerable<CryptKey>> keys) =>
        keys(h.Salt, h.Rounds).FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(k.Check, header.AsSpan(CheckAt, 16)));

    /// <summary>Reads the whole file and authenticates every part; nothing is written.</summary>
    public static CryptDamage Check(Stream input, Func<byte[], int, IEnumerable<CryptKey>> keys, Func<Stream, bool>? inner = null)
    {
        if (ReadHeader(input, out var header) is not { } h) return CryptDamage.NotEncrypted;
        if (KeyOf(header, h, keys) is not { } key) return CryptDamage.OtherKey;
        try
        {
            using var reader = new Reader(input, FileKey(key, header), header);
            if (inner != null) return inner(reader) ? CryptDamage.None : CryptDamage.Data;
            var buffer = new byte[PartSize];
            while (reader.Read(buffer) > 0) { }
            return CryptDamage.None;
        }
        catch (CryptographicException)
        {
            return CryptDamage.Data;
        }
        catch (EndOfStreamException)
        {
            return CryptDamage.Truncated;
        }
    }

    private static byte[] FileKey(CryptKey key, byte[] header) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key.Key, 32, header.AsSpan(FileSaltAt, 16).ToArray(), "AGS-Copy file v1"u8.ToArray());

    private static void Nonce(Span<byte> nonce, long part, bool last)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(nonce, part);
        nonce[11] = last ? (byte)1 : (byte)0;
    }

    private sealed class Writer(Stream output, byte[] fileKey, byte[] header) : Stream
    {
        private readonly AesGcm _aes = new(fileKey, TagSize);
        private readonly byte[] _plain = new byte[PartSize];
        private readonly byte[] _cipher = new byte[PartSize + TagSize];
        private int _filled;
        private long _part;
        private bool _closed;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                // A full part is written only once more data comes: the last part must be the one flagged last.
                if (_filled == PartSize) Seal(false);
                var n = Math.Min(buffer.Length, PartSize - _filled);
                buffer[..n].CopyTo(_plain.AsSpan(_filled));
                _filled += n;
                buffer = buffer[n..];
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        private void Seal(bool last)
        {
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, _part++, last);
            _aes.Encrypt(nonce, _plain.AsSpan(0, _filled), _cipher.AsSpan(0, _filled), _cipher.AsSpan(_filled, TagSize), header);
            output.Write(_cipher, 0, _filled + TagSize);
            _filled = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                Seal(true);
                _aes.Dispose();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Reader(Stream input, byte[] fileKey, byte[] header) : Stream
    {
        private readonly AesGcm _aes = new(fileKey, TagSize);
        // One part and one byte more: a part is the last one when nothing follows it.
        private readonly byte[] _cipher = new byte[PartSize + TagSize + 1];
        private int _held;
        private readonly byte[] _plain = new byte[PartSize];
        private int _start, _end;
        private long _part;
        private bool _done;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_start == _end && !_done) Open();
            var n = Math.Min(buffer.Length, _end - _start);
            _plain.AsSpan(_start, n).CopyTo(buffer);
            _start += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        /// <summary>Decrypts the next part.</summary>
        private void Open()
        {
            _held += input.ReadAtLeast(_cipher.AsSpan(_held), _cipher.Length - _held, throwOnEndOfStream: false);
            var last = _held <= PartSize + TagSize;
            var length = last ? _held : PartSize + TagSize;
            if (length < TagSize) throw new EndOfStreamException("The encrypted file is cut short.");
            var plain = length - TagSize;
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, _part++, last);
            _aes.Decrypt(nonce, _cipher.AsSpan(0, plain), _cipher.AsSpan(plain, TagSize), _plain.AsSpan(0, plain), header);
            _start = 0;
            _end = plain;
            if (last)
            {
                _done = true;
                _held = 0;
                return;
            }
            // The byte read ahead starts the next part.
            _cipher[0] = _cipher[length];
            _held = 1;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _aes.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
