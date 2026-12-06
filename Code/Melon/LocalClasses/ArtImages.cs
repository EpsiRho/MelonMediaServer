using System.Buffers.Binary;

namespace Melon.LocalClasses;

/// <summary>Small helpers for artwork files: finding a cover next to an album, and reading an image's size.</summary>
public static class ArtImages
{
    private static readonly string[] CoverNames = ["cover", "folder", "front", "album", "albumart", "albumartlarge"];
    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];

    /// <summary>The usual cover image in a folder, matched without regard to case; then any lone image there.</summary>
    public static string? FolderCover(string? dir)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var images = Directory.EnumerateFiles(dir).Where(f => CoverExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
            foreach (var name in CoverNames)
            {
                var hit = images.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
            return images.Count == 1 ? images[0] : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Width and height of a JPEG, PNG, GIF or WebP from its header, or null when it can't tell.</summary>
    public static (int Width, int Height)? Size(ReadOnlySpan<byte> b)
    {
        try
        {
            if (b.Length >= 10 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38)
                return (BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
            if (b.Length >= 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
                return (BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));
            if (b.Length >= 30 && b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 && b[8] == 0x57 && b[9] == 0x45)
            {
                var chunk = System.Text.Encoding.ASCII.GetString(b[12..16]);
                if (chunk == "VP8X") return (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
                if (chunk == "VP8 ") return (BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF);
                if (chunk == "VP8L")
                {
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(b[21..]);
                    return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
                }
                return null;
            }
            if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < b.Length)
                {
                    if (b[i] != 0xFF) { i++; continue; }
                    byte marker = b[i + 1];
                    if (marker == 0xFF) { i++; continue; }
                    if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7) { i += 2; continue; }
                    int length = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
                    // Start-of-frame markers (C0–CF, except the DHT/JPG/DAC ones) carry the size.
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                        return (BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]));
                    i += 2 + length;
                }
            }
        }
        catch (ArgumentOutOfRangeException) { }
        return null;
    }
}
