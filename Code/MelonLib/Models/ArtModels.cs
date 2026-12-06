namespace Melon.Models
{
    /// <summary>
    /// Every picture an item could show, as <c>api/art/list</c> reports it: what the server shows by default, what the
    /// calling user picked, and what each picture is and where it comes from.
    /// </summary>
    public class ArtListing
    {
        /// <summary>The kind asked for: "track-art", "album-art", "artist-pfp", "artist-banner", "artist-logo" or "artist-landscape".</summary>
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        /// <summary>The key of the picture everyone sees unless they picked their own; null when the item has none.</summary>
        public string? DefaultKey { get; set; }
        /// <summary>The calling user's own pick, when they made one and it still exists.</summary>
        public string? UserKey { get; set; }
        public List<ArtItem> Items { get; set; } = [];
    }

    /// <summary>One picture of an item.</summary>
    public class ArtItem
    {
        /// <summary>
        /// Names this picture for as long as it exists, whatever is added or removed around it. Pass it as <c>key</c>
        /// to the download, default, user-default and delete endpoints. Shapes: "up:&lt;file&gt;" (uploaded),
        /// "emb:&lt;hash&gt;" (embedded in an audio file), "folder:&lt;hash&gt;" (a cover image next to the files),
        /// "fetched" (found online by the artwork scan).
        /// </summary>
        public string Key { get; set; } = "";
        /// <summary>"uploaded", "embedded", "folder" or "fetched".</summary>
        public string Source { get; set; } = "";
        /// <summary>
        /// The position the older <c>index</c>/<c>pos</c> parameters use: in the uploaded list, or in the track's
        /// embedded pictures. Null for pictures those parameters can't reach.
        /// </summary>
        public int? Index { get; set; }
        /// <summary>For album pictures embedded in a track: that track.</summary>
        public string? TrackId { get; set; }
        public string Mime { get; set; } = "";
        public int? Width { get; set; }
        public int? Height { get; set; }
        public long Bytes { get; set; }
        public bool IsDefault { get; set; }
        public bool IsUserPick { get; set; }
        /// <summary>Admins can delete it (uploaded art, and pictures embedded in a track's own file).</summary>
        public bool CanDelete { get; set; }
        /// <summary>
        /// An animated GIF or WebP. Downloads send its still first frame unless <c>animated=true</c> is passed
        /// (server flag "animated-art").
        /// </summary>
        public bool Animated { get; set; }
        /// <summary>How many frames an animation has; null for still pictures.</summary>
        public int? Frames { get; set; }
    }

    /// <summary>One of the calling user's picks, as <c>api/art/user-picks</c> lists them.</summary>
    public class ArtPick
    {
        /// <summary>"track-art", "album-art", "artist-pfp", "artist-banner", "artist-logo" or "artist-landscape".</summary>
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        /// <summary>The picture's key: pass it as <c>key</c> to the download route to get this picture without a token.</summary>
        public string Key { get; set; } = "";
    }

    /// <summary>One of the calling user's picks, as <c>api/art/user-picks</c> lists them.</summary>
    public class ArtPick
    {
        /// <summary>"track-art", "album-art", "artist-pfp", "artist-banner", "artist-logo" or "artist-landscape".</summary>
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        /// <summary>The picture's key: pass it as <c>key</c> to the download route to get this picture without a token.</summary>
        public string Key { get; set; } = "";
    }

    /// <summary>A user's choice of picture for one item, kept in the ArtChoices collection.</summary>
    public class ArtChoice
    {
        /// <summary>"&lt;user&gt;|&lt;kind&gt;|&lt;item&gt;".</summary>
        public string _id { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string ItemId { get; set; } = "";
        public string Key { get; set; } = "";
        public DateTime SetUtc { get; set; }
    }
}
