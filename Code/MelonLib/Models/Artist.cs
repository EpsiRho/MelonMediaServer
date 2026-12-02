using Melon.Models;
using System.Xml.Linq;

namespace Melon.Models
{
    public class Artist
    {
        public string _id { get; set; }
        public string Name { get; set; }
        public string Bio { get; set; }
        public List<UserStat> PlayCounts { get; set; }
        public List<UserStat> SkipCounts { get; set; }
        public List<UserStat> Ratings { get; set; }
        public string ServerURL { get; set; }
        public int ArtistPfpArtCount { get; set; }
        public int ArtistBannerArtCount { get; set; }
        public int ArtistPfpDefault { get; set; }
        public int ArtistBannerArtDefault { get; set; }
        public List<string> ArtistPfpPaths { get; set; }
        public List<string> ArtistBannerPaths { get; set; }
        /// <summary>Logos on a transparent background, shown in place of the artist's name.</summary>
        public int ArtistLogoArtCount { get; set; }
        public int ArtistLogoDefault { get; set; }
        public List<string> ArtistLogoPaths { get; set; }
        /// <summary>16:9 backgrounds, for TVs and wide screens.</summary>
        public int ArtistLandscapeArtCount { get; set; }
        public int ArtistLandscapeDefault { get; set; }
        public List<string> ArtistLandscapePaths { get; set; }
        public List<string> Genres { get; set; }
        public DateTime DateAdded { get; set; }
        public List<DbLink> ConnectedArtists { get; set; }
        /// <summary>Resolved by the artwork service when a provider needs it. Null until looked up, empty when no match.</summary>
        public string? MusicBrainzArtistId { get; set; }
        /// <summary>When online artwork providers were last asked about this artist.</summary>
        public DateTime? ArtworkCheckedUtc { get; set; }
        /// <summary>The kinds of art (<c>ArtworkKind</c> names) asked for at <see cref="ArtworkCheckedUtc"/>, so a kind
        /// added later is looked for without waiting out the retry delay.</summary>
        public List<string>? ArtworkCheckedKinds { get; set; }
        public Artist()
        {

        }
        public Artist(string name)
        {
            _id = "";
            Name = name;
            Bio = "";
            Ratings = new List<UserStat>();
            DateAdded = DateTime.Now.ToUniversalTime();
            Genres = new List<string>();
            ConnectedArtists = new List<DbLink>();
            ArtistBannerArtCount = 0;
            ArtistPfpArtCount = 0;
            ArtistBannerArtDefault = 0;
            ArtistPfpDefault = 0;
            ArtistBannerPaths = new List<string>();
            ArtistPfpPaths = new List<string>();
            ArtistLogoPaths = new List<string>();
            ArtistLandscapePaths = new List<string>();
            PlayCounts = new List<UserStat>();
            SkipCounts = new List<UserStat>();
            ServerURL = "";
        }
        public Artist(string name, string id)
        {
            _id = id;
            Name = name;
            Bio = "";
            Ratings = new List<UserStat>();
            DateAdded = DateTime.Now.ToUniversalTime();
            Genres = new List<string>();
            ConnectedArtists = new List<DbLink>();
            ArtistBannerArtCount = 0;
            ArtistPfpArtCount = 0;
            ArtistBannerArtDefault = 0;
            ArtistPfpDefault = 0;
            ArtistBannerPaths = new List<string>();
            ArtistPfpPaths = new List<string>();
            ArtistLogoPaths = new List<string>();
            ArtistLandscapePaths = new List<string>();
            PlayCounts = new List<UserStat>();
            SkipCounts = new List<UserStat>();
            ServerURL = "";
        }
    }
    public class ResponseArtist
    {
        public string _id { get; set; }
        public string Name { get; set; }
        public string Bio { get; set; }
        public int ArtistPfpArtCount { get; set; }
        public int ArtistBannerArtCount { get; set; }
        public int ArtistPfpDefault { get; set; }
        public int ArtistBannerArtDefault { get; set; }
        public int ArtistLogoArtCount { get; set; }
        public int ArtistLogoDefault { get; set; }
        public int ArtistLandscapeArtCount { get; set; }
        public int ArtistLandscapeDefault { get; set; }
        public List<UserStat> PlayCounts { get; set; }
        public List<UserStat> SkipCounts { get; set; }
        public List<UserStat> Ratings { get; set; }
        public string ServerURL { get; set; }
        public List<string> Genres { get; set; }
        public DateTime DateAdded { get; set; }
    }
}

