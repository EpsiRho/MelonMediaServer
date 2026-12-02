using System.Text.RegularExpressions;

namespace Melon.LocalClasses;

/// <summary>MusicBrainz IDs from a file's tags, under the names each format uses.</summary>
internal static partial class MusicBrainzTags
{
    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase)]
    private static partial Regex Mbid();

    /// <summary>The first ID under the Vorbis name ("MUSICBRAINZ_ALBUMID") or the ID3/MP4 description
    /// ("MusicBrainz Album Id", which MP4 files store as "----:com.apple.iTunes:MusicBrainz Album Id"), or null.</summary>
    public static string? One(ATL.Track file, string vorbis, string description) => Many(file, vorbis, description)?.FirstOrDefault();

    /// <summary>Every ID under those names, in tag order, or null when there are none.</summary>
    public static List<string>? Many(ATL.Track file, string vorbis, string description)
    {
        foreach (var kv in file.AdditionalFields)
        {
            var key = kv.Key ?? "";
            if (!key.Equals(vorbis, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(description, StringComparison.OrdinalIgnoreCase)
                && !key.EndsWith(":" + description, StringComparison.OrdinalIgnoreCase)) continue;
            // Several values come joined by ";", "/" or ATL's own separator; IDs themselves never contain those.
            var ids = Mbid().Matches(kv.Value ?? "").Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();
            if (ids.Count > 0) return ids;
        }
        return null;
    }
}
