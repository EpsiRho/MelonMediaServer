namespace Melon.Models
{
    public class PlayStat
    {
        public string _id { get; set; }
        public string TrackId { get; set; }
        public string AlbumId { get; set; }
        public List<string> ArtistIds { get; set; }
        public List<string> Genres { get; set; }
        public string Device { get; set; }
        public string UserId { get; set; }
        public string Duration { get; set; }
        public string Type { get; set; }
        public DateTime LogDate { get; set; }
        /// <summary>The Audio Lab effect it played with ("slowed-reverb", "vocal-split", ...), or null for none.</summary>
        public string Effect { get; set; }

        /// <summary>
        /// A client's effect name as stored: lower case, null for none ("" or "off") and for anything that isn't a
        /// plain effect id, so a stray value can't fill the stats.
        /// </summary>
        public static string NormalizeEffect(string effect)
        {
            var e = (effect ?? "").Trim().ToLowerInvariant();
            if (e.Length == 0 || e == "off" || e.Length > 32) return null;
            foreach (var c in e) if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return null;
            return e;
        }
    }
}