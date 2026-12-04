namespace Melon.Models
{
    /// <summary>
    /// A change to one track. Only the fields that are set change; leave the rest out (null). The field names match
    /// <see cref="ResponseTrack"/>, so sending a whole track still works.
    /// </summary>
    public class TrackEdit
    {
        public string? Name { get; set; }
        public int? Position { get; set; }
        public int? Disc { get; set; }
        public string? Year { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? ISRC { get; set; }
        public string? MusicBrainzID { get; set; }
        public List<string>? TrackGenres { get; set; }
        /// <summary>
        /// Replaces the track's chapters (an empty list clears them). Sorted by time; a chapter without an id gets one.
        /// </summary>
        public List<Chapter>? Chapters { get; set; }
        /// <summary>
        /// The track link: the id of the track that always plays right after this one when a queue is shuffled (see the
        /// Shuffling guide). An empty string removes the link. One track at a time. Servers with "track-links".
        /// </summary>
        public string? NextTrack { get; set; }
        /// <summary>
        /// The track's lyrics, plain or timed (LRC), saved to its .lrc file beside the audio (created when there isn't
        /// one). An empty string removes them. One track at a time.
        /// </summary>
        public string? Lyrics { get; set; }
        /// <summary>
        /// Move the track to this album: by <c>_id</c>, or by <c>Name</c> (an album by that name and the track's album
        /// artists, created if there isn't one).
        /// </summary>
        public DbLink? Album { get; set; }
        /// <summary>The track's artists, in order. Each by <c>_id</c>, or by <c>Name</c> (an existing artist, or a new one).</summary>
        public List<DbLink>? TrackArtists { get; set; }
        /// <summary>Only the calling user's entry is applied.</summary>
        public List<UserStat>? Ratings { get; set; }
    }

    /// <summary>The same change applied to several tracks at once.</summary>
    public class BulkTrackEdit
    {
        public List<string> Ids { get; set; } = [];
        public TrackEdit Edit { get; set; } = new();
    }

    /// <summary>A change to one album. Only the fields that are set change.</summary>
    public class AlbumEdit
    {
        public string? Name { get; set; }
        public string? Bio { get; set; }
        public string? Publisher { get; set; }
        public string? ReleaseStatus { get; set; }
        public string? ReleaseType { get; set; }
        public DateTime? ReleaseDate { get; set; }
        /// <summary>Each by <c>_id</c>, or by <c>Name</c> (an existing artist, or a new one).</summary>
        public List<DbLink>? AlbumArtists { get; set; }
        /// <summary>Sets the genres of every track on the album (album genres come from the tracks).</summary>
        public List<string>? AlbumGenres { get; set; }
        /// <summary>
        /// The other albums that are the same release (another rip, format or quality), by <c>_id</c>. Replaces the list;
        /// links are kept on both sides, so an album dropped here stops listing this one too.
        /// </summary>
        public List<DbLink>? Variants { get; set; }
        /// <summary>Only the calling user's entry is applied.</summary>
        public List<UserStat>? Ratings { get; set; }
    }

    /// <summary>A change to one artist. Renaming to a name another artist already has merges the two.</summary>
    public class ArtistEdit
    {
        public string? Name { get; set; }
        public string? Bio { get; set; }
        public List<string>? Genres { get; set; }
        /// <summary>
        /// Related artists, each by <c>_id</c> or <c>Name</c>. Replaces the list. Scans add artists who share an album
        /// back, so this is for adding links and removing stray ones.
        /// </summary>
        public List<DbLink>? ConnectedArtists { get; set; }
        /// <summary>Only the calling user's entry is applied.</summary>
        public List<UserStat>? Ratings { get; set; }
    }

    /// <summary>Folds <see cref="SourceIds"/> into <see cref="TargetId"/>; the sources stop existing.</summary>
    public class MergeRequest
    {
        public string TargetId { get; set; } = "";
        public List<string> SourceIds { get; set; } = [];
    }

    /// <summary>A track slated for deletion. Its document lives here (out of the library) until it's purged or recovered.</summary>
    public class TrashEntry
    {
        /// <summary>The track's id.</summary>
        public string _id { get; set; } = "";
        public Track Track { get; set; } = new();
        public DateTime DeletedUtc { get; set; }
        public DateTime PurgeAtUtc { get; set; }
        public string DeletedBy { get; set; } = "";
        /// <summary>Why it's here: "track", "album" or "artist" (what the admin deleted).</summary>
        public string Reason { get; set; } = "";
        /// <summary>Set when the purge couldn't delete the file; it's tried again on the next pass.</summary>
        public string? PurgeError { get; set; }
    }

    /// <summary>An album or artist left with nothing in the library after a deletion, kept until the purge.</summary>
    public class TrashDoc
    {
        public string _id { get; set; } = "";
        /// <summary>"Album" or "Artist".</summary>
        public string Kind { get; set; } = "";
        public Album? Album { get; set; }
        public Artist? Artist { get; set; }
        public DateTime PurgeAtUtc { get; set; }
    }

    /// <summary>A track that was deleted (or is slated for deletion). Play history shows it as a removed song.</summary>
    public class RemovedTrack
    {
        public string _id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime RemovedUtc { get; set; }
        /// <summary>False while the track can still be recovered.</summary>
        public bool Purged { get; set; }
    }

    /// <summary>What the trash list shows for one track.</summary>
    public class TrashView
    {
        public string _id { get; set; } = "";
        public string Name { get; set; } = "";
        public DbLink? Album { get; set; }
        public List<DbLink> TrackArtists { get; set; } = [];
        public string Reason { get; set; } = "";
        public string DeletedBy { get; set; } = "";
        public DateTime DeletedUtc { get; set; }
        public DateTime PurgeAtUtc { get; set; }
        public double SecondsLeft { get; set; }
        public string? PurgeError { get; set; }
    }

    /// <summary>
    /// A file whose tags need to match the database. The writer reads the track's current document when it runs, so a
    /// job is just "write this track"; several edits to one track before it runs cost one write.
    /// </summary>
    public class TagJob
    {
        /// <summary>The track's id.</summary>
        public string _id { get; set; } = "";
        public string Path { get; set; } = "";
        public string EditId { get; set; } = "";
        /// <summary>"Pending" or "Failed".</summary>
        public string State { get; set; } = "Pending";
        public int Attempts { get; set; }
        public string? Error { get; set; }
        public DateTime QueuedUtc { get; set; }
    }

    /// <summary>One edit's file writes: how many were queued and what's left.</summary>
    public class EditRecord
    {
        public string _id { get; set; } = "";
        public string Description { get; set; } = "";
        public string UserId { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public int Files { get; set; }
    }

    /// <summary>Progress of an edit's file writes, as the jobs endpoint reports it.</summary>
    public class EditProgress
    {
        public string _id { get; set; } = "";
        public string Description { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public int Files { get; set; }
        public int Pending { get; set; }
        public int Failed { get; set; }
        public int Written { get; set; }
        public List<TagJob> Failures { get; set; } = [];
    }

    /// <summary>The result of an edit: what changed, and the id to follow its file writes with.</summary>
    public class EditResult
    {
        public string EditId { get; set; } = "";
        public int Files { get; set; }
        /// <summary>The id of the document the edit ended on (a merge target, or a moved track's album).</summary>
        public string? Id { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>Thrown for an edit that can't happen right now (a scan is running) or names something that doesn't exist.</summary>
    public class EditException : Exception
    {
        public int Status { get; }
        public EditException(int status, string message) : base(message) { Status = status; }
    }
}
