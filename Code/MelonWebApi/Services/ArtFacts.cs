using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Melon.LocalClasses;

namespace MelonWebApi.Services;

/// <summary>
/// What the art list and the art routes need to know about a picture (its hash, type, size, frames), worked out once
/// and remembered. Animated covers run to tens of megabytes, so hashing one again for every download, ETag and list
/// adds up fast: a few albums with motion covers could keep the server busy hashing the same files over and over.
/// </summary>
internal sealed record ArtFacts(byte[] Sha1, string Mime, int? Width, int? Height, long Bytes, int Frames)
{
    /// <summary>The 16-character key fingerprint used in "emb:" and "folder:" keys (see <see cref="ArtStore.Hash"/>).</summary>
    public string Key16 => Convert.ToHexString(Sha1)[..16].ToLowerInvariant();

    public static ArtFacts Of(byte[] bytes, string mime)
    {
        var size = ArtImages.Size(bytes);
        return new ArtFacts(ArtHash.Sha1(bytes), AnimatedArt.MimeOf(bytes) ?? mime, size?.Width, size?.Height, bytes.LongLength, AnimatedArt.Frames(bytes));
    }

    private sealed record Stamp(long Length, DateTime WrittenUtc);
    private static readonly ConcurrentDictionary<string, (Stamp Stamp, ArtFacts Facts)> files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (Stamp Stamp, List<ArtFacts> Pictures)> embedded = new(StringComparer.OrdinalIgnoreCase);

    private static Stamp? StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new Stamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Facts about an image file, read from disk only when the file is new or has changed. Null when it can't be read.</summary>
    public static ArtFacts? OfFile(string path, string mime)
    {
        var stamp = StampOf(path);
        if (stamp == null) { files.TryRemove(path, out _); return null; }
        if (files.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Facts;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception) { return null; }
        var facts = Of(bytes, mime);
        files[path] = (stamp, facts);
        return facts;
    }

    /// <summary>Reads an image file, attaching its remembered hash so later hashing of these bytes is free.</summary>
    public static byte[] ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var stamp = StampOf(path);
        if (stamp != null && files.TryGetValue(path, out var hit) && hit.Stamp == stamp && hit.Facts.Bytes == bytes.LongLength)
            ArtHash.Remember(bytes, hit.Facts.Sha1);
        return bytes;
    }

    /// <summary>
    /// Facts about the pictures embedded in an audio file, opening the file only when it's new or has changed since the
    /// last look. Empty when it has none or can't be read.
    /// </summary>
    public static List<ArtFacts> OfEmbedded(string path)
    {
        var stamp = StampOf(path);
        if (stamp == null) { embedded.TryRemove(path, out _); return []; }
        if (embedded.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Pictures;
        List<ArtFacts> pictures;
        try
        {
            pictures = (new ATL.Track(path).EmbeddedPictures ?? [])
                .Select(p => Of(p.PictureData, string.IsNullOrEmpty(p.MimeType) ? "image/jpeg" : p.MimeType)).ToList();
        }
        catch (Exception) { pictures = []; }
        embedded[path] = (stamp, pictures);
        return pictures;
    }
}

/// <summary>SHA-1 of picture bytes, remembered for each byte array so the same bytes are hashed once.</summary>
internal static class ArtHash
{
    private static readonly ConditionalWeakTable<byte[], byte[]> known = new();

    public static byte[] Sha1(byte[] bytes) => known.GetValue(bytes, b => SHA1.HashData(b));

    /// <summary>Upper-case hex.</summary>
    public static string Hex(byte[] bytes) => Convert.ToHexString(Sha1(bytes));

    public static void Remember(byte[] bytes, byte[] sha1) => known.AddOrUpdate(bytes, sha1);
}
