namespace Melon.Models
{
    public class Collection
    {
        public bool StaticMembership { get; set; }
        public string _id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public long TrackCount { get; set; }
        public string Owner { get; set; }
        public List<string> Editors { get; set; }
        public List<string> Viewers { get; set; }
        public bool PublicViewing { get; set; }
        public bool PublicEditing { get; set; }
        /// <summary>The view the playlist/collection opens in: "tracks", "albums" or "artists" (null = tracks).</summary>
        public string DefaultView { get; set; }
        /// <summary>Free-text tags the owner groups mixes by ("Chill", "Best of Artists"). Null on older documents.</summary>
        public List<string> Tags { get; set; }
        public string ArtworkPath { get; set; }
        public List<string> AndFilters { get; set; }
        public List<string> OrFilters { get; set; }
        public List<DbLink> Tracks { get; set; }
    }
    public class ResponseCollection
    {
        public bool HasArtwork { get; set; }
        public bool StaticMembership { get; set; }
        public string _id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public long TrackCount { get; set; }
        public string Owner { get; set; }
        public List<string> Editors { get; set; }
        public List<string> Viewers { get; set; }
        public bool PublicViewing { get; set; }
        public bool PublicEditing { get; set; }
        /// <summary>The view the playlist/collection opens in: "tracks", "albums" or "artists" (null = tracks).</summary>
        public string DefaultView { get; set; }
        /// <summary>Free-text tags the owner groups mixes by ("Chill", "Best of Artists"). Null on older documents.</summary>
        public List<string> Tags { get; set; }
        public List<string> AndFilters { get; set; }
        public List<string> OrFilters { get; set; }
    }


}
