using System.Buffers.Binary;

namespace Melon.LocalClasses;

/// <summary>
/// How many pictures a file has embedded, from block and frame headers only.
/// </summary>
/// <remarks>
/// Asking ATL for <c>EmbeddedPictures</c> re-opens and re-parses the file and loads every picture's bytes, which the
/// tags-only read had skipped over. Measured on a hard drive library: the tags-only read of files already in cache ran at
/// about 11,000 files a second, and adding the picture count dropped that to 99 a second, because the covers still had to
/// come off the disk. FLAC picture blocks, ID3v2 APIC frames and
/// MP4 <c>covr</c> entries can be counted from their headers without reading the pictures. Anything else, or anything
/// unusual (unsynchronised ID3, pictures inside Vorbis comments, a box that doesn't add up), returns null and the
/// caller asks ATL as before.
/// </remarks>
public static class PictureCount
{
    public static int? TryCount(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".flac": return HasApeTag(fs) ? null : Flac(fs);
                case ".mp3": return HasApeTag(fs) ? null : Id3v2(fs);
                case ".m4a": case ".mp4": case ".m4b": case ".alac": case ".aac": return Mp4(fs);
                default: return null;
            }
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// An APE tag at the end of the file (before an ID3v1 tag, if any) can carry pictures too, and ATL counts them.
    /// ATL reads the end of every file looking for one, so this is already in cache.
    /// </summary>
    private static bool HasApeTag(FileStream fs)
    {
        Span<byte> footer = stackalloc byte[8];
        foreach (long back in new long[] { 32, 160 })
        {
            if (fs.Length < back) continue;
            fs.Position = fs.Length - back;
            if (fs.Read(footer) == 8 && footer.SequenceEqual("APETAGEX"u8)) return true;
        }
        fs.Position = 0;
        return false;
    }

    private static int? Flac(FileStream fs)
    {
        Span<byte> head = stackalloc byte[4];
        fs.ReadExactly(head);
        if (!head.SequenceEqual("fLaC"u8)) return null; // ID3 in front of FLAC: let ATL deal with it
        int pictures = 0;
        long pos = 4;
        while (true)
        {
            fs.Position = pos;
            if (fs.Read(head) < 4) return null;
            bool last = (head[0] & 0x80) != 0;
            int type = head[0] & 0x7F;
            int length = (head[1] << 16) | (head[2] << 8) | head[3];
            if (type == 6) pictures++;
            else if (type == 4 && CommentHasPicture(fs, length)) return null;
            else if (type == 127) return null;
            pos += 4 + length;
            if (last) return pictures;
            if (pos > fs.Length) return null;
        }
    }

    /// <summary>Pictures can also hide in a Vorbis comment (METADATA_BLOCK_PICTURE). Rare, and ATL counts them.</summary>
    private static bool CommentHasPicture(FileStream fs, int length)
    {
        if (length > 4 * 1024 * 1024) return true; // that big, it's carrying one
        var block = new byte[length];
        fs.ReadExactly(block);
        return block.AsSpan().IndexOf("METADATA_BLOCK_PICTURE"u8) >= 0 || block.AsSpan().IndexOf("metadata_block_picture"u8) >= 0
            || block.AsSpan().IndexOf("COVERART="u8) >= 0;
    }

    private static int? Id3v2(FileStream fs)
    {
        Span<byte> header = stackalloc byte[10];
        if (fs.Read(header) < 10) return null;
        if (!header[..3].SequenceEqual("ID3"u8)) return 0; // no ID3v2, so no APIC (ID3v1 can't hold pictures)
        int version = header[3];
        byte flags = header[5];
        if (version is not (3 or 4)) return null;
        if ((flags & 0x80) != 0) return null; // whole-tag unsynchronisation: frame sizes can't be trusted
        long tagEnd = 10 + Syncsafe(header[6..10]);
        long pos = 10;
        if ((flags & 0x40) != 0) // extended header
        {
            fs.Position = pos;
            Span<byte> ext = stackalloc byte[4];
            if (fs.Read(ext) < 4) return null;
            pos += version == 4 ? Syncsafe(ext) : 4 + BinaryPrimitives.ReadUInt32BigEndian(ext);
        }
        int pictures = 0;
        while (pos + 10 <= tagEnd)
        {
            fs.Position = pos;
            if (fs.Read(header) < 10) return null;
            if (header[0] == 0) break; // padding
            long size = version == 4 ? Syncsafe(header[4..8]) : BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);
            if (size <= 0 || pos + 10 + size > tagEnd) return null;
            if (header[..4].SequenceEqual("APIC"u8)) pictures++;
            pos += 10 + size;
        }
        return pictures;
    }

    private static long Syncsafe(ReadOnlySpan<byte> b) => (b[0] & 0x7F) << 21 | (b[1] & 0x7F) << 14 | (b[2] & 0x7F) << 7 | (b[3] & 0x7F);

    private static int? Mp4(FileStream fs)
    {
        var moov = Mp4Boxes.Find(fs, 0, fs.Length, "moov"u8);
        if (moov is not { } m) return null;
        var udta = Mp4Boxes.Find(fs, m.Start + m.Header, m.Start + m.Size, "udta"u8);
        if (udta is not { } u) return 0;
        var meta = Mp4Boxes.Find(fs, u.Start + u.Header, u.Start + u.Size, "meta"u8);
        if (meta is not { } me) return 0;
        var ilst = Mp4Boxes.Find(fs, me.Start + me.Header + 4, me.Start + me.Size, "ilst"u8);
        if (ilst is not { } il) return 0;
        var covr = Mp4Boxes.Find(fs, il.Start + il.Header, il.Start + il.Size, "covr"u8);
        if (covr is not { } c) return 0;
        // One "data" child per picture.
        int pictures = 0;
        long pos = c.Start + c.Header, end = c.Start + c.Size;
        while (Mp4Boxes.Find(fs, pos, end, "data"u8) is { } d)
        {
            pictures++;
            pos = d.Start + d.Size;
        }
        return pictures;
    }
}

/// <summary>Walks MP4 boxes by their headers.</summary>
internal static class Mp4Boxes
{
    /// <summary>The first box of a type between two offsets, read from box headers only.</summary>
    public static (long Start, long Size, int Header)? Find(FileStream fs, long pos, long end, ReadOnlySpan<byte> type)
    {
        Span<byte> header = stackalloc byte[16];
        while (pos + 8 <= end)
        {
            fs.Position = pos;
            if (fs.Read(header[..8]) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = 8;
            if (size == 1)
            {
                if (fs.Read(header.Slice(8, 8)) < 8) return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                headerSize = 16;
            }
            else if (size == 0) size = end - pos; // runs to the end
            if (size < headerSize || pos + size > end) return null;
            if (header.Slice(4, 4).SequenceEqual(type)) return (pos, size, headerSize);
            pos += size;
        }
        return null;
    }
}
