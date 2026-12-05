using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;

namespace MelonWebApi.Services;

/// <summary>
/// ETags for artwork, made from the source picture's bytes and the size asked for. The same picture always gets the
/// same tag, and any change to it gets a new one, so clients can ask "is my copy still current?" (If-None-Match)
/// and get a cheap 304 when it is.
/// </summary>
internal static class ArtTags
{
    /// <summary>Same size buckets as <see cref="ArtResizer"/>, so sizes that send the same picture share a tag.</summary>
    private static readonly int[] Buckets = [64, 128, 256, 512, 1024, ArtResizer.MaxSize];

    /// <param name="variant">"" for the picture as stored, "a" for an animation sent whole, "s" for its still first frame.</param>
    public static EntityTagHeaderValue For(byte[] source, int size, string variant = "")
    {
        var hash = Convert.ToHexString(SHA1.HashData(source))[..20].ToLowerInvariant();
        var bucket = size <= 0 || variant == "a" ? 0 : Buckets.FirstOrDefault(b => b >= size, ArtResizer.MaxSize);
        return new EntityTagHeaderValue($"\"{hash}-{bucket}{variant}\"");
    }

    /// <summary>True when the request's If-None-Match names this tag (or is "*").</summary>
    public static bool Matches(HttpRequest request, EntityTagHeaderValue etag)
    {
        var header = request.Headers.IfNoneMatch;
        if (header.Count == 0) return false;
        if (!EntityTagHeaderValue.TryParseList(header, out var tags)) return false;
        return tags.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: false));
    }
}
