namespace Melon.Models
{
    public class Album
    {
        public string _id { get; set; }
        public int TotalDiscs { get; set; }
        public int TotalTracks { get; set; }
        public string Name { get; set; }
        public string Bio { get; set; }
        public string Publisher { get; set; }
        public string ReleaseStatus { get; set; }
        public string ReleaseType { get; set; }
        public List<UserStat> PlayCounts { get; set; }
        public List<UserStat> SkipCounts { get; set; }
        public List<UserStat> Ratings { get; set; }
        public string ServerURL { get; set; }
        public DateTime DateAdded { get; set; }
        public DateTime ReleaseDate { get; set; }
        public int AlbumArtCount { get; set; }
        public int AlbumArtDefault { get; set; }
        public List<string> AlbumArtPaths { get; set; }
        public List<string> AlbumGenres { get; set; }
        public List<DbLink> AlbumArtists { get; set; }
        public List<DbLink> ContributingArtists { get; set; }
        /// <summary>The same release from other files: another rip, quality or format (a vinyl rip next to a CD rip).
        /// Each is its own album; this only links them.</summary>
        public List<DbLink> Variants { get; set; }
        /// <summary>From the files' MusicBrainz tags, or looked up by the artwork scan. Null until known.</summary>
        public string? MusicBrainzReleaseGroupId { get; set; }
        /// <summary>From the files' MusicBrainz tags.</summary>
        public string? MusicBrainzReleaseId { get; set; }
        /// <summary>The album artists' MusicBrainz IDs from the files' tags, in tag order.</summary>
        public List<string>? MusicBrainzArtistIds { get; set; }
        /// <summary>A cover found online, in AlbumArts. Only shown when the album has no cover of its own: uploaded,
        /// embedded in its files, or an image in its folder.</summary>
        public string? FetchedArtPath { get; set; }
        /// <summary>When online artwork providers were last asked about this album.</summary>
        public DateTime? ArtworkCheckedUtc { get; set; }
        public Album()
        {

        }
        public Album(ResponseAlbum a)
        {
            _id = a._id;
            TotalDiscs = a.TotalDiscs;
            TotalTracks = a.TotalTracks;
            Name = a.Name;
            Bio = a.Bio;
            Publisher = a.Publisher;
            ReleaseStatus = a.ReleaseStatus;
            ReleaseType = a.ReleaseType;
            PlayCounts = a.PlayCounts;
            SkipCounts = a.SkipCounts;
            Ratings = a.Ratings;
            ServerURL = a.ServerURL;
            DateAdded = a.DateAdded;
            ReleaseDate = a.ReleaseDate;
            AlbumArtCount = a.AlbumArtCount;
            AlbumArtDefault = a.AlbumArtDefault;
            AlbumGenres = a.AlbumGenres;
            AlbumArtists = a.AlbumArtists;
            ContributingArtists = a.ContributingArtists;
            Variants = a.Variants;
        }
    }
    public class ResponseAlbum
    {
        public string _id { get; set; }
        public int TotalDiscs { get; set; }
        public int TotalTracks { get; set; }
        public string Name { get; set; }
        public string Bio { get; set; }
        public string Publisher { get; set; }
        public string ReleaseStatus { get; set; }
        public string ReleaseType { get; set; }
        public List<UserStat> PlayCounts { get; set; }
        public List<UserStat> SkipCounts { get; set; }
        public List<UserStat> Ratings { get; set; }
        public string ServerURL { get; set; }
        public DateTime DateAdded { get; set; }
        public DateTime ReleaseDate { get; set; }
        public int AlbumArtCount { get; set; }
        public int AlbumArtDefault { get; set; }
        public List<string> AlbumGenres { get; set; }
        public List<DbLink> AlbumArtists { get; set; }
        public List<DbLink> ContributingArtists { get; set; }
        /// <summary>The same release from other files: another rip, quality or format (a vinyl rip next to a CD rip).
        /// Each is its own album; this only links them.</summary>
        public List<DbLink> Variants { get; set; }
        public ResponseAlbum()
        {

        }
        public ResponseAlbum(Album a)
        {
            _id = a._id;
            TotalDiscs = a.TotalDiscs;
            TotalTracks = a.TotalTracks;
            Name = a.Name;
            Bio = a.Bio;
            Publisher = a.Publisher;
            ReleaseStatus = a.ReleaseStatus;
            ReleaseType = a.ReleaseType;
            PlayCounts = a.PlayCounts;
            SkipCounts = a.SkipCounts;
            Ratings = a.Ratings;
            ServerURL = a.ServerURL;
            DateAdded = a.DateAdded;
            ReleaseDate = a.ReleaseDate;
            AlbumArtCount = a.AlbumArtCount;
            AlbumArtDefault = a.AlbumArtDefault;
            AlbumGenres = a.AlbumGenres;
            AlbumArtists = a.AlbumArtists;
            ContributingArtists = a.ContributingArtists;
            Variants = a.Variants;
        }
    }
}



