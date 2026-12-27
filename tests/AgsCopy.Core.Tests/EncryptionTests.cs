using System.Security.Cryptography;
using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

public class EncryptionTests
{
    // Few rounds: the format is the same, the tests stay fast.
    private static readonly CryptKey Key = CryptKey.Derive("segreta", CryptKey.NewSalt(), 1000);

    private static byte[] Encrypt(byte[] data, CryptKey key)
    {
        var output = new MemoryStream();
        using (var e = AgsCrypt.Encrypt(output, key)) e.Write(data);
        return output.ToArray();
    }

    private static byte[] Decrypt(byte[] file, CryptKey? key)
    {
        using var d = AgsCrypt.Decrypt(new MemoryStream(file), (_, _) => key == null ? [] : [key]);
        var output = new MemoryStream();
        d.CopyTo(output);
        return output.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(AgsCrypt.PartSize - 1)]
    [InlineData(AgsCrypt.PartSize)]
    [InlineData(AgsCrypt.PartSize + 1)]
    [InlineData(3 * AgsCrypt.PartSize)]
    [InlineData(3 * AgsCrypt.PartSize + 12345)]
    public void Files_of_any_size_come_back_as_they_were(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        var file = Encrypt(data, Key);
        Assert.Equal(AgsCrypt.HeaderSize + size + 16 * Math.Max(1, (size + AgsCrypt.PartSize - 1) / AgsCrypt.PartSize), file.Length);
        Assert.Equal(data, Decrypt(file, Key));
        Assert.Equal(CryptDamage.None, AgsCrypt.Check(new MemoryStream(file), (_, _) => [Key]));
    }

    [Fact]
    public void The_same_file_twice_is_never_the_same_bytes()
    {
        var data = new byte[1000];
        Assert.NotEqual(Encrypt(data, Key), Encrypt(data, Key));
        Assert.DoesNotContain(Encrypt("password=pippo"u8.ToArray(), Key).Chunk(4), c => c.SequenceEqual("pipp"u8.ToArray()));
    }

    [Fact]
    public void Another_password_does_not_open_it()
    {
        var file = Encrypt(new byte[100], Key);
        var other = CryptKey.Derive("sbagliata", Key.Salt, Key.Rounds);
        Assert.Throws<CryptographicException>(() => Decrypt(file, other));
        Assert.Throws<CryptographicException>(() => Decrypt(file, null));
        Assert.Equal(CryptDamage.OtherKey, AgsCrypt.Check(new MemoryStream(file), (_, _) => [other]));
        Assert.Equal(CryptDamage.OtherKey, AgsCrypt.Check(new MemoryStream(file), (_, _) => []));
    }

    [Fact]
    public void A_changed_byte_a_cut_or_a_missing_part_is_found()
    {
        var data = RandomNumberGenerator.GetBytes(3 * AgsCrypt.PartSize + 10);
        var file = Encrypt(data, Key);
        CryptDamage CheckOf(byte[] f) => AgsCrypt.Check(new MemoryStream(f), (_, _) => [Key]);

        var changed = (byte[])file.Clone();
        changed[AgsCrypt.HeaderSize + 70000] ^= 1;
        Assert.Equal(CryptDamage.Data, CheckOf(changed));

        // Cut exactly after a whole part: that part was not sealed as the last one.
        var part = AgsCrypt.PartSize + 16;
        Assert.Equal(CryptDamage.Data, CheckOf(file[..(AgsCrypt.HeaderSize + 2 * part)]));
        Assert.Equal(CryptDamage.Data, CheckOf(file[..^5]));
        // The second part dropped.
        Assert.Equal(CryptDamage.Data, CheckOf([.. file[..(AgsCrypt.HeaderSize + part)], .. file[(AgsCrypt.HeaderSize + 2 * part)..]]));
        // The header changed (the salt of the file): authenticated with every part.
        var header = (byte[])file.Clone();
        header[AgsCrypt.HeaderSize - 1] ^= 1;
        Assert.Equal(CryptDamage.Data, CheckOf(header));
        Assert.Equal(CryptDamage.NotEncrypted, CheckOf("plain text"u8.ToArray()));
    }

    [Fact]
    public void The_key_is_derived_once_per_password_and_salt()
    {
        var salt = CryptKey.NewSalt();
        Assert.Same(CryptKey.Derive("a", salt, 1000), CryptKey.Derive("a", salt, 1000));
        Assert.NotSame(CryptKey.Derive("a", salt, 1000), CryptKey.Derive("b", salt, 1000));
    }

    [Fact]
    public void The_password_typed_again_elsewhere_opens_the_old_files()
    {
        // Another computer: same password, new salt for what it writes, the old files keep theirs.
        var old = CryptKey.Derive("la stessa password", CryptKey.NewSalt(), 1000);
        var file = Encrypt("dati"u8.ToArray(), old);
        var keys = CryptKey.Candidates(["un'altra", "la stessa password"]);
        using var d = AgsCrypt.Decrypt(new MemoryStream(file), (salt, _) => keys(salt, 1000));
        Assert.Equal("dati", new StreamReader(d).ReadToEnd());
        Assert.Equal(CryptDamage.OtherKey, AgsCrypt.Check(new MemoryStream(file), (salt, _) => CryptKey.Candidates(["un'altra"])(salt, 1000)));
    }
}

public class ExportSecretsTests
{
    [Fact]
    public void The_passwords_of_an_export_open_only_with_the_file_password()
    {
        var sealedText = AgsCopy.Core.Ipc.SealedSecrets.Seal("{\"x\":\"segreto\"}", "password del file", 1000);
        Assert.DoesNotContain("segreto", System.Text.Json.JsonSerializer.Serialize(sealedText));
        Assert.Equal("{\"x\":\"segreto\"}", sealedText.Open("password del file"));
        Assert.Null(sealedText.Open("un'altra password"));
        var copy = System.Text.Json.JsonSerializer.Deserialize<AgsCopy.Core.Ipc.SealedSecrets>(System.Text.Json.JsonSerializer.Serialize(sealedText, Json.Options), Json.Options)!;
        Assert.Equal("{\"x\":\"segreto\"}", copy.Open("password del file"));
    }
}
