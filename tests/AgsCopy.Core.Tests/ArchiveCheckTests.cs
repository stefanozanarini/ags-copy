using AgsCopy.Core.Sync;

namespace AgsCopy.Core.Tests;

/// <summary>Reading back the .gz files of a destination against the CRC-32 and size in their trailer.</summary>
public sealed class ArchiveCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agscopy-check-" + Guid.NewGuid().ToString("N"));

    public ArchiveCheckTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static byte[] Gz(byte[] data)
    {
        var ms = new MemoryStream();
        using (var gz = AgsGzip.Create(ms)) gz.Write(data);
        return ms.ToArray();
    }

    private static byte[] Content(int size) => Enumerable.Range(0, size).Select(i => (byte)(i * 7 % 251)).ToArray();

    private void Put(string rel, byte[] bytes)
    {
        var p = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, bytes);
    }

    [Fact]
    public void A_whole_file_passes()
    {
        Assert.Equal(GzipDamage.None, AgsGzip.Check(new MemoryStream(Gz(Content(200_000)))));
        Assert.Equal(GzipDamage.None, AgsGzip.Check(new MemoryStream(Gz([]))));
    }

    [Fact]
    public void A_changed_byte_or_a_cut_is_found()
    {
        var gz = Gz(Content(200_000));

        var crc = (byte[])gz.Clone();
        crc[^6] ^= 0x55; // in the stored CRC-32
        Assert.NotEqual(GzipDamage.None, AgsGzip.Check(new MemoryStream(crc)));

        var size = (byte[])gz.Clone();
        size[^2] ^= 0x01; // in the stored length
        Assert.NotEqual(GzipDamage.None, AgsGzip.Check(new MemoryStream(size)));

        var data = (byte[])gz.Clone();
        data[gz.Length / 2] ^= 0xFF;
        Assert.NotEqual(GzipDamage.None, AgsGzip.Check(new MemoryStream(data)));

        Assert.NotEqual(GzipDamage.None, AgsGzip.Check(new MemoryStream(gz[..(gz.Length / 2)])));
        Assert.NotEqual(GzipDamage.None, AgsGzip.Check(new MemoryStream(gz[..^3])));
    }

    [Fact]
    public void A_destination_is_checked_and_damaged_files_renamed()
    {
        for (var i = 0; i < 20; i++) Put($"a/b{i % 3}/f{i}.txt.gz", Gz(Content(1000 + i)));
        var broken = Gz(Content(5000));
        broken[^6] ^= 0x55;
        Put("a/b1/broken.doc.gz", broken);
        var plain = new MemoryStream();
        using (var z = new System.IO.Compression.GZipStream(plain, System.IO.Compression.CompressionMode.Compress)) z.Write(Content(100));
        Put("dump.sql.gz", plain.ToArray()); // copied as it was from the source
        Put(Versions.FolderName + "/2026-01-01_000000/old.txt.gz", broken); // versions are not checked
        Put("a/readme.txt", [1, 2, 3]);
        var files = new List<string>();

        var r = ArchiveCheck.Run(() => new LocalTarget(_root), 4, d => d.ToString(), (path, _) => { lock (files) files.Add(path); }, _ => { }, default);

        Assert.Equal(21, r.Checked);
        Assert.Equal(1, r.Damaged);
        Assert.Equal(1, r.NotOurs);
        Assert.Equal(21, files.Count);
        Assert.Equal(["a/b1/broken.doc.gz"], r.Renamed);
        Assert.Single(r.Errors);
        Assert.Contains(r.Errors[0].Message, new[] { "Data", "Crc" });
        Assert.False(File.Exists(Path.Combine(_root, "a", "b1", "broken.doc.gz")));
        Assert.True(File.Exists(Path.Combine(_root, "a", "b1", "broken.doc.gz" + ArchiveCheck.DamagedSuffix)));
        Assert.True(File.Exists(Path.Combine(_root, Versions.FolderName, "2026-01-01_000000", "old.txt.gz")));
    }
}
