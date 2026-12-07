using System;
using System.Collections.Generic;

namespace Melon.Models
{
    /// <summary>What a party member may do. The host can do everything.</summary>
    public class PartyPerms
    {
        public bool PlayPause { get; set; } = true;
        /// <summary>Next, previous, seek and jumping to a song.</summary>
        public bool Skip { get; set; } = true;
        public bool Add { get; set; } = true;
        /// <summary>Remove and reorder songs (anyone may remove what they added).</summary>
        public bool Edit { get; set; } = false;
        public PartyPerms Copy() => new PartyPerms { PlayPause = PlayPause, Skip = Skip, Add = Add, Edit = Edit };
    }

    public class PartyMember
    {
        public string UserId { get; set; }
        public string Username { get; set; }
        /// <summary>A Pass account made for this party when a guest joined; deleted with the party.</summary>
        public bool Guest { get; set; }
        public PartyPerms Perms { get; set; } = new PartyPerms();
        public DateTime JoinedUtc { get; set; }
        /// <summary>
        /// The devices this person is in the party on, by sign-in session: the same account can be in on a phone and a
        /// PC at once. Leaving takes out one device; the person leaves with their last one.
        /// </summary>
        public List<PartyDevice> Devices { get; set; } = new List<PartyDevice>();
    }

    public class PartyDevice
    {
        /// <summary>The sign-in session (empty for a legacy token without one).</summary>
        public string SessionId { get; set; }
        public string Name { get; set; }
        public DateTime JoinedUtc { get; set; }
        /// <summary>The network address this device last reached the server from, and when (for nearby discovery).</summary>
        public string Address { get; set; }
        public DateTime SeenUtc { get; set; }
    }

    public class PartyTrack
    {
        /// <summary>This entry's id (the same song can be in the list twice).</summary>
        public string Id { get; set; }
        public string TrackId { get; set; }
        public string Name { get; set; }
        public string Artists { get; set; }
        public string AlbumId { get; set; }
        public double DurationMs { get; set; }
        public string AddedBy { get; set; }
        public string AddedByName { get; set; }
        public DateTime AddedUtc { get; set; }
        /// <summary>
        /// The Melon server the song lives on: null for this one (the only kind today). Reserved for songs added by
        /// guests from their own servers later, so clients can tell which server to stream each entry from.
        /// </summary>
        public string Source { get; set; }
    }

    /// <summary>
    /// A Listening Party: one song list everybody in it plays at the same time. The server keeps the clock: the song
    /// playing (<see cref="Index"/>) was at <see cref="PositionMs"/> at <see cref="AnchorUtc"/>, and moves on from there
    /// while <see cref="Playing"/>.
    /// </summary>
    public class Party
    {
        public string _id { get; set; }
        public string Name { get; set; }
        public string HostId { get; set; }
        public string HostName { get; set; }
        public List<PartyMember> Members { get; set; } = new List<PartyMember>();
        public PartyPerms DefaultPerms { get; set; } = new PartyPerms();
        public List<PartyTrack> Tracks { get; set; } = new List<PartyTrack>();
        public int Index { get; set; }
        public bool Playing { get; set; }
        public double PositionMs { get; set; }
        public DateTime AnchorUtc { get; set; }
        /// <summary>"off", "all" (back to the top after the last song) or "one" (the song plays again).</summary>
        public string RepeatMode { get; set; } = "off";
        /// <summary>People on the same network as someone in the party see it and can ask to join (on by default).</summary>
        public bool Discoverable { get; set; } = true;
        /// <summary>Goes up on every change, so clients can drop stale updates.</summary>
        public long Version { get; set; }
        public DateTime CreatedUtc { get; set; }
        /// <summary>SHA-256 of the current invite code (the code itself is only shown to the host).</summary>
        public string InviteHash { get; set; }
        public DateTime InviteExpiresUtc { get; set; }
    }
}
