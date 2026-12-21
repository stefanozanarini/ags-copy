using System.Buffers.Binary;
using System.Text;

namespace AgsCopy.Core.Sync;

/// <summary>
/// The VHD format, as far as a VM backup needs it: a fixed disk (the raw bytes and a 512-byte footer, which
/// Windows mounts as it is and Azure takes as a disk to upload), and a differencing disk whose parent is a
/// fixed one, to show an older point of a backup without copying the whole disk.
/// </summary>
public static class Vhd
{
    public const int FooterSize = 512;
    private const int DynamicHeaderSize = 1024;

    /// <summary>Blocks of a differencing disk: 2 MiB, as Windows makes them.</summary>
    public const int DiffBlockSize = 2 << 20;

    private const int Fixed = 2, Differencing = 4;
    private static readonly DateTime Epoch = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static byte[] FixedFooter(long size, Guid id, DateTime createdUtc) => Footer(size, id, createdUtc, Fixed, ulong.MaxValue);

    /// <summary>The unique id and time stamp of a fixed VHD (a differencing child names its parent by them).</summary>
    public static (Guid Id, uint Stamp, long Size) ReadFooter(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var b = new byte[FooterSize];
        f.Seek(-FooterSize, SeekOrigin.End);
        f.ReadExactly(b);
        if (Encoding.ASCII.GetString(b, 0, 8) != "conectix") throw new InvalidDataException(path + " is not a VHD");
        return (new Guid(b.AsSpan(68, 16), bigEndian: true), BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(24)), BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(48)));
    }

    /// <summary>
    /// A differencing VHD over <paramref name="parentPath"/> holding <paramref name="blocks"/> (offset, data, each
    /// within one 2 MiB block or spanning whole ones); everything else reads from the parent.
    /// </summary>
    public static void WriteDifferencing(string path, string parentPath, IEnumerable<(long Offset, byte[] Data)> blocks)
    {
        var (parentId, parentStamp, size) = ReadFooter(parentPath);
        var entries = (int)((size + DiffBlockSize - 1) / DiffBlockSize);
        var batOffset = FooterSize + DynamicHeaderSize;
        var batBytes = Align(entries * 4L);
        var absolute = Encoding.Unicode.GetBytes(parentPath);
        var relative = Encoding.Unicode.GetBytes(Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(path))!, parentPath) is var r && !Path.IsPathRooted(r) ? ".\\" + r : parentPath);
        var absOffset = batOffset + batBytes;
        var relOffset = absOffset + Align(absolute.Length);
        var dataStart = relOffset + Align(relative.Length);

        var bat = new uint[entries];
        Array.Fill(bat, uint.MaxValue);
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        var footer = Footer(size, id, now, Differencing, FooterSize);

        using var f = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var next = dataStart;
        var bitmap = new byte[512];
        Array.Fill(bitmap, (byte)0xFF);
        var block = new byte[DiffBlockSize];
        foreach (var (offset, data) in blocks)
        {
            for (var done = 0; done < data.Length;)
            {
                var at = offset + done;
                var index = (int)(at / DiffBlockSize);
                var within = (int)(at % DiffBlockSize);
                var n = Math.Min(data.Length - done, DiffBlockSize - within);
                if (bat[index] == uint.MaxValue)
                {
                    // A new block: every sector marked present, its bytes read from the parent first so a partial write keeps the rest.
                    bat[index] = (uint)(next / 512);
                    Array.Clear(block);
                    using (var p = new FileStream(parentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        p.Seek((long)index * DiffBlockSize, SeekOrigin.Begin);
                        var want = (int)Math.Min(DiffBlockSize, size - (long)index * DiffBlockSize);
                        p.ReadExactly(block, 0, want);
                    }
                    f.Seek(next, SeekOrigin.Begin);
                    f.Write(bitmap);
                    f.Write(block);
                    next += 512 + DiffBlockSize;
                }
                f.Seek((long)bat[index] * 512 + 512 + within, SeekOrigin.Begin);
                f.Write(data, done, n);
                done += n;
            }
        }

        f.Seek(0, SeekOrigin.Begin);
        f.Write(footer);
        f.Write(DynamicHeader(batOffset, entries, parentId, parentStamp, Path.GetFileName(parentPath),
            [("W2ku", absOffset, absolute.Length), ("W2ru", relOffset, relative.Length)]));
        var batData = new byte[batBytes];
        for (var i = 0; i < entries; i++) BinaryPrimitives.WriteUInt32BigEndian(batData.AsSpan(i * 4), bat[i]);
        Array.Fill(batData, (byte)0xFF, entries * 4, batData.Length - entries * 4);
        f.Write(batData);
        f.Seek(absOffset, SeekOrigin.Begin);
        f.Write(absolute);
        f.Seek(relOffset, SeekOrigin.Begin);
        f.Write(relative);
        f.Seek(Math.Max(next, dataStart), SeekOrigin.Begin);
        f.Write(footer);
        f.SetLength(f.Position);
    }

    private static long Align(long n) => (n + 511) / 512 * 512;

    private static byte[] Footer(long size, Guid id, DateTime createdUtc, int type, ulong dataOffset)
    {
        var b = new byte[FooterSize];
        var s = b.AsSpan();
        Encoding.ASCII.GetBytes("conectix").CopyTo(s);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], 2);
        BinaryPrimitives.WriteUInt32BigEndian(s[12..], 0x00010000);
        BinaryPrimitives.WriteUInt64BigEndian(s[16..], dataOffset);
        BinaryPrimitives.WriteUInt32BigEndian(s[24..], (uint)Math.Max(0, (createdUtc - Epoch).TotalSeconds));
        Encoding.ASCII.GetBytes("agsc").CopyTo(s[28..]);
        BinaryPrimitives.WriteUInt32BigEndian(s[32..], 0x00010000);
        Encoding.ASCII.GetBytes("Wi2k").CopyTo(s[36..]);
        BinaryPrimitives.WriteInt64BigEndian(s[40..], size);
        BinaryPrimitives.WriteInt64BigEndian(s[48..], size);
        BinaryPrimitives.WriteUInt32BigEndian(s[56..], Geometry(size));
        BinaryPrimitives.WriteUInt32BigEndian(s[60..], (uint)type);
        id.TryWriteBytes(s[68..84], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(s[64..], Checksum(b));
        return b;
    }

    private static byte[] DynamicHeader(long batOffset, int entries, Guid parentId, uint parentStamp, string parentName,
        (string Code, long Offset, int Length)[] locators)
    {
        var b = new byte[DynamicHeaderSize];
        var s = b.AsSpan();
        Encoding.ASCII.GetBytes("cxsparse").CopyTo(s);
        BinaryPrimitives.WriteUInt64BigEndian(s[8..], ulong.MaxValue);
        BinaryPrimitives.WriteInt64BigEndian(s[16..], batOffset);
        BinaryPrimitives.WriteUInt32BigEndian(s[24..], 0x00010000);
        BinaryPrimitives.WriteInt32BigEndian(s[28..], entries);
        BinaryPrimitives.WriteInt32BigEndian(s[32..], DiffBlockSize);
        parentId.TryWriteBytes(s[40..56], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(s[56..], parentStamp);
        var name = Encoding.BigEndianUnicode.GetBytes(parentName);
        name.AsSpan(0, Math.Min(name.Length, 512)).CopyTo(s[64..]);
        for (var i = 0; i < locators.Length; i++)
        {
            var e = s[(576 + i * 24)..];
            Encoding.ASCII.GetBytes(locators[i].Code).CopyTo(e);
            BinaryPrimitives.WriteInt32BigEndian(e[4..], (int)Align(locators[i].Length));
            BinaryPrimitives.WriteInt32BigEndian(e[8..], locators[i].Length);
            BinaryPrimitives.WriteInt64BigEndian(e[16..], locators[i].Offset);
        }
        BinaryPrimitives.WriteUInt32BigEndian(s[36..], Checksum(b));
        return b;
    }

    /// <summary>One's complement of the sum of the bytes (the checksum field being zero when summed).</summary>
    private static uint Checksum(byte[] b)
    {
        uint sum = 0;
        foreach (var x in b) sum += x;
        return ~sum;
    }

    /// <summary>Cylinders, heads and sectors per track as the VHD specification computes them.</summary>
    private static uint Geometry(long size)
    {
        var total = Math.Min(size / 512, 65535L * 16 * 255);
        long spt, heads, cth;
        if (total >= 65535L * 16 * 63)
        {
            spt = 255;
            heads = 16;
            cth = total / spt;
        }
        else
        {
            spt = 17;
            cth = total / spt;
            heads = Math.Max(4, (cth + 1023) / 1024);
            if (cth >= heads * 1024 || heads > 16)
            {
                spt = 31;
                heads = 16;
                cth = total / spt;
            }
            if (cth >= heads * 1024)
            {
                spt = 63;
                heads = 16;
                cth = total / spt;
            }
        }
        var cylinders = cth / heads;
        return (uint)(cylinders << 16 | heads << 8 | spt);
    }
}
