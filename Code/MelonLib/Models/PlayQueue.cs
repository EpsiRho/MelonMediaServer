namespace Melon.Models
{
    public class PlayQueue
    {
        public string _id { get; set; }
        public string Name { get; set; }
        public int CurPosition { get; set; }
        public string Owner { get; set; }
        public List<string> Editors { get; set; }
        public List<string> Viewers { get; set; }
        public bool PublicViewing { get; set; }
        public bool PublicEditing { get; set; }
        public int TrackCount { get; set; }
        public bool Favorite { get; set; }
        public DateTime LastListen { get; set; }
        public List<DbLink> Tracks { get; set; }
        public List<string> OriginalTrackOrder { get; set; }
        /// <summary>Shuffle mode the queue is currently in ("none" when in original order).</summary>
        public string ShuffleMode { get; set; } = "none";
    }
    public class ResponseQueue
    {
        public DateTime LastListen { get; set; }
        public string _id { get; set; }
        public int CurPosition { get; set; }
        public string Name { get; set; }
        public string Owner { get; set; }
        public int TrackCount { get; set; }
        public bool Favorite { get; set; }
        public List<string> Editors { get; set; }
        public List<string> Viewers { get; set; }
        public bool PublicViewing { get; set; }
        public bool PublicEditing { get; set; }
        public string ShuffleMode { get; set; } = "none";
    }
}
