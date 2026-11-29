namespace Melon.Models
{
    /// <summary>Cleans up the free-text tags on playlists and collections.</summary>
    public static class MixTags
    {
        public const int MaxTags = 32;
        public const int MaxLength = 48;

        /// <summary>Trims each tag, drops empty ones and case-insensitive duplicates, and caps count and length.</summary>
        public static List<string> Normalize(IEnumerable<string>? tags)
        {
            var result = new List<string>();
            if (tags == null) return result;
            foreach (var raw in tags)
            {
                var tag = (raw ?? "").Trim();
                if (tag.Length == 0) continue;
                if (tag.Length > MaxLength) tag = tag[..MaxLength].Trim();
                if (result.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(tag);
                if (result.Count == MaxTags) break;
            }
            return result;
        }
    }
}
