using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses;

/// <summary>
/// Listening Parties: one song list that everybody in the party plays at the same time. The server is the clock
/// (<see cref="Party.PositionMs"/> at <see cref="Party.AnchorUtc"/>), every change is sent to every member's socket as
/// "PARTY STATE:{json}", and players correct their own drift against it.
/// Guests without an account join with an invite code; when the host lets them in they get a Pass account that only
/// lives as long as the party, can stream only the party's current and next song, and keeps no stats.
/// </summary>
public static class PartyManager
{
    private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");
    private static IMongoCollection<Party> Parties => Db.GetCollection<Party>("Parties");
    private static IMongoCollection<User> Users => Db.GetCollection<User>("Users");
    private static IMongoCollection<Track> Tracks => Db.GetCollection<Track>("Tracks");

    private static readonly object Lock = new();
    private static Dictionary<string, Party>? cache;
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(12);
    public const int MaxTracks = 2000, MaxMembers = 50, MaxPartiesPerHost = 3;
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static Dictionary<string, Party> All
    {
        get
        {
            if (cache != null) return cache;
            var loaded = new Dictionary<string, Party>();
            try { foreach (var p in Parties.Find(_ => true).ToList()) loaded[p._id] = p; } catch (Exception) { }
            cache = loaded;
            return cache;
        }
    }

    public sealed class PartyException(int status, string message) : Exception(message) { public int Status { get; } = status; }
    private static PartyException NotFound() => new(404, "That party doesn't exist or has ended.");
    private static PartyException Forbidden(string what) => new(403, $"The host hasn't let you {what} in this party.");

    // ---------------------------------------------------------------- reading

    /// <summary>The party as clients see it: everything but the invite hash, plus the server's clock and what the caller may do.</summary>
    /// <param name="sessionId">Given, the view also says whether this device is in (<c>here</c>), or only another of the caller's.</param>
    public static object View(Party p, string? userId, string? sessionId = null)
    {
        var me = p.Members.FirstOrDefault(m => m.UserId == userId);
        bool? here = sessionId == null || me == null ? null : me.Devices is not { Count: > 0 } || me.Devices.Any(d => d.SessionId == sessionId);
        return new
        {
            id = p._id, name = p.Name, hostId = p.HostId, hostName = p.HostName,
            members = p.Members.Select(m => new
            {
                m.UserId, m.Username, m.Guest, perms = m.UserId == p.HostId ? All_ : m.Perms, m.JoinedUtc,
                devices = (m.Devices ?? []).Select(d => new { name = d.Name, joinedUtc = d.JoinedUtc }),
            }),
            defaultPerms = p.DefaultPerms, tracks = p.Tracks, index = p.Index, playing = p.Playing,
            positionMs = p.PositionMs, anchorUtc = p.AnchorUtc, serverNowUtc = DateTime.UtcNow, version = p.Version,
            repeatMode = p.RepeatMode ?? "off", discoverable = p.Discoverable,
            createdUtc = p.CreatedUtc, isHost = p.HostId == userId,
            myPerms = me == null ? null : (me.UserId == p.HostId ? All_ : me.Perms),
            here,
        };
    }
    private static readonly PartyPerms All_ = new() { PlayPause = true, Skip = true, Add = true, Edit = true };

    public static Party Get(string? id, string userId)
    {
        lock (Lock)
        {
            if (id == null || !All.TryGetValue(id, out var p)) throw NotFound();
            if (!p.Members.Any(m => m.UserId == userId)) throw NotFound();
            return p;
        }
    }

    public static List<Party> Mine(string userId)
    {
        lock (Lock) return All.Values.Where(p => p.Members.Any(m => m.UserId == userId)).OrderByDescending(p => p.CreatedUtc).ToList();
    }

    /// <summary>Pass guests may stream only the song their party is on and the one after it (so it can be buffered).</summary>
    public static bool PassMayStream(string? userId, string? trackId)
    {
        if (userId == null || trackId == null) return false;
        lock (Lock)
        {
            foreach (var p in All.Values)
            {
                if (!p.Members.Any(m => m.UserId == userId)) continue;
                for (int i = p.Index; i <= p.Index + 1 && i < p.Tracks.Count; i++)
                    if (i >= 0 && p.Tracks[i].TrackId == trackId) return true;
            }
        }
        return false;
    }

    /// <summary>Brings this device into a party the caller is already in on another device. No host needed: same person.</summary>
    public static Party JoinHere(string? id, string userId, string? sessionId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            AddDevice(Member(p, userId), sessionId);
            Save(p);
            return p;
        }
    }

    // ---------------------------------------------------------------- the host

    public static Party Create(string userId, string username, string? name, string? sessionId)
    {
        var device = Device(sessionId);
        lock (Lock)
        {
            if (All.Values.Count(p => p.HostId == userId) >= MaxPartiesPerHost) throw new PartyException(429, "You already host 3 parties. End one first.");
            var p = new Party
            {
                _id = ObjectId.GenerateNewId().ToString(), Name = Clean(name, $"{username}'s party"), HostId = userId, HostName = username,
                CreatedUtc = DateTime.UtcNow, AnchorUtc = DateTime.UtcNow,
                Members = [new PartyMember { UserId = userId, Username = username, Perms = All_.Copy(), JoinedUtc = DateTime.UtcNow, Devices = [device] }],
            };
            All[p._id] = p;
            Save(p);
            return p;
        }
    }

    /// <summary>A new invite code for the party (the old one stops working). Host only.</summary>
    public static (string Code, DateTime ExpiresUtc) Invite(string id, string userId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            if (p.HostId != userId) throw new PartyException(403, "Only the host can invite people.");
            var code = new string(Enumerable.Range(0, 10).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]).ToArray());
            p.InviteHash = AuthSessions.Hash(code);
            p.InviteExpiresUtc = DateTime.UtcNow + InviteLifetime;
            Save(p, broadcast: false);
            return (code, p.InviteExpiresUtc);
        }
    }

    // ---------------------------------------------------------------- broadcast (Wi-Fi discovery)

    /// <summary>Codes devices broadcast on their Wi-Fi (Bonjour), per party: the current one and the one before it. Memory only.</summary>
    private static readonly Dictionary<string, List<(string Hash, DateTime Expires)>> BroadcastCodes = new();
    private static readonly Dictionary<string, (string Code, DateTime Expires)> BroadcastCurrent = new();
    public static readonly TimeSpan BroadcastLifetime = TimeSpan.FromHours(6);

    /// <summary>
    /// The code a member's device puts in its Wi-Fi broadcast, so people nearby (guests, people from other servers)
    /// can ask to join. Separate from the host's invite so broadcasting never breaks a shared QR. Every device gets the
    /// same code while it has over an hour left; the host still approves each join. Only while the party is discoverable.
    /// </summary>
    public static (string Code, DateTime ExpiresUtc) BroadcastCode(string id, string userId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            if (p.Members.FirstOrDefault(m => m.UserId == userId) is not { Guest: false }) throw new PartyException(403, "Guests can't share the party.");
            if (!p.Discoverable) throw new PartyException(409, "The party isn't shown to people nearby.");
            if (BroadcastCurrent.TryGetValue(id, out var cur) && cur.Expires > DateTime.UtcNow.AddHours(1)) return cur;
            var code = new string(Enumerable.Range(0, 10).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]).ToArray());
            var expires = DateTime.UtcNow + BroadcastLifetime;
            BroadcastCurrent[id] = (code, expires);
            var list = BroadcastCodes.TryGetValue(id, out var l) ? l : BroadcastCodes[id] = new();
            list.RemoveAll(x => x.Expires < DateTime.UtcNow);
            list.Add((AuthSessions.Hash(code), expires));
            if (list.Count > 2) list.RemoveAt(0);
            return (code, expires);
        }
    }

    public sealed record LocalParty(string Id, string Name, string Host, int Members, string? Song, string? Artists, string Link);

    /// <summary>
    /// Discoverable parties with someone active in the last two minutes, with a broadcast code and link, for the server's
    /// own Wi-Fi broadcast (LocalBroadcast). The code is the same one members' devices broadcast.
    /// </summary>
    public static List<LocalParty> LocalBroadcasts()
    {
        var since = DateTime.UtcNow.AddMinutes(-2);
        var outList = new List<LocalParty>();
        lock (Lock)
        {
            foreach (var p in All.Values.Where(p => p.Discoverable && p.Members.Any(m => (m.Devices ?? []).Any(d => d.SeenUtc > since))))
            {
                if (!BroadcastCurrent.TryGetValue(p._id, out var cur) || cur.Expires < DateTime.UtcNow.AddHours(1))
                {
                    var code = new string(Enumerable.Range(0, 10).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]).ToArray());
                    cur = (code, DateTime.UtcNow + BroadcastLifetime);
                    BroadcastCurrent[p._id] = cur;
                    var list = BroadcastCodes.TryGetValue(p._id, out var l) ? l : BroadcastCodes[p._id] = new();
                    list.RemoveAll(x => x.Expires < DateTime.UtcNow);
                    list.Add((AuthSessions.Hash(code), cur.Expires));
                    if (list.Count > 2) list.RemoveAt(0);
                }
                string link;
                try { link = Melon.LocalClasses.Networking.RemoteAccessService.BuildLink("party", cur.Code); } catch (Exception) { continue; }
                var song = p.Tracks.ElementAtOrDefault(p.Index);
                outList.Add(new LocalParty(p._id, p.Name, p.HostName, p.Members.Count, p.Playing ? song?.Name : null, p.Playing ? song?.Artists : null, link));
            }
        }
        return outList;
    }

    private static void ForgetBroadcast(string id) { BroadcastCodes.Remove(id); BroadcastCurrent.Remove(id); }

    public static void Update(string id, string userId, string? name, PartyPerms? defaults, bool? discoverable = null)
    {
        lock (Lock)
        {
            var p = HostOnly(id, userId);
            if (name != null) p.Name = Clean(name, p.Name);
            if (defaults != null) p.DefaultPerms = defaults.Copy();
            if (discoverable != null) { p.Discoverable = discoverable.Value; if (!p.Discoverable) ForgetBroadcast(id); }
            Save(p);
        }
    }

    public static void SetPerms(string id, string userId, string memberId, PartyPerms perms)
    {
        lock (Lock)
        {
            var p = HostOnly(id, userId);
            var m = p.Members.FirstOrDefault(x => x.UserId == memberId) ?? throw new PartyException(404, "They're not in this party.");
            if (m.UserId != p.HostId) m.Perms = perms.Copy();
            Save(p);
        }
    }

    /// <summary>
    /// The host takes someone out of the party (on all their devices), or the caller leaves on this device (sessionId).
    /// Someone still in on another device stays in; the host leaving on their last device ends the party.
    /// </summary>
    public static void Remove(string id, string userId, string memberId, string? sessionId = null)
    {
        PartyMember? gone;
        lock (Lock)
        {
            var p = Get(id, userId);
            if (memberId != userId && p.HostId != userId) throw new PartyException(403, "Only the host can remove people.");
            gone = p.Members.FirstOrDefault(x => x.UserId == memberId);
            if (gone == null) return;
            if (memberId == userId && gone.Devices is { Count: > 1 })
            {
                gone.Devices.RemoveAll(d => d.SessionId == (sessionId ?? ""));
                if (gone.Devices.Count > 0)
                {
                    Save(p);
                    StreamManager.SendToSessions([sessionId ?? ""], userId, "PARTY ENDED:" + id);
                    return;
                }
            }
            if (memberId == p.HostId)
            {
                // The host leaving hands the party to the longest-standing member who can run playback (not a guest);
                // with nobody like that, the party ends.
                var heir = p.Members.Where(m => m.UserId != p.HostId && !m.Guest && (m.Perms.PlayPause || m.Perms.Skip))
                    .OrderBy(m => m.JoinedUtc).FirstOrDefault();
                if (heir == null) { End(id, p.HostId); return; }
                p.HostId = heir.UserId; p.HostName = heir.Username; heir.Perms = All_.Copy();
            }
            p.Members.Remove(gone);
            Save(p);
        }
        StreamManager.SendToUsers([memberId], "PARTY ENDED:" + id);
        if (gone.Guest) DeleteGuest(gone.UserId);
    }

    public static void End(string id, string userId)
    {
        Party p;
        lock (Lock)
        {
            p = HostOnly(id, userId);
            All.Remove(id);
            ForgetBroadcast(id);
            try { Parties.DeleteOne(x => x._id == id); } catch (Exception) { }
            foreach (var r in Requests.Values.Where(r => r.PartyId == id).ToList()) Requests.Remove(r.Id);
        }
        StreamManager.SendToUsers(p.Members.Select(m => m.UserId), "PARTY ENDED:" + id);
        foreach (var g in p.Members.Where(m => m.Guest)) DeleteGuest(g.UserId);
    }

    private static Party HostOnly(string id, string userId)
    {
        var p = Get(id, userId);
        if (p.HostId != userId) throw new PartyException(403, "Only the host can change that.");
        return p;
    }

    private static void DeleteGuest(string userId)
    {
        try
        {
            AuthSessions.RevokeAll(userId);
            Users.DeleteOne(u => u._id == userId && u.Type == "Pass");
        }
        catch (Exception) { }
    }

    // ---------------------------------------------------------------- the song list

    public static void Add(string id, string userId, IEnumerable<string> trackIds, bool next)
    {
        var ids = trackIds.Where(t => !string.IsNullOrWhiteSpace(t)).Take(500).ToList();
        if (ids.Count == 0) return;
        var found = Tracks.Find(Builders<Track>.Filter.In(t => t._id, ids)).ToList().ToDictionary(t => t._id);
        lock (Lock)
        {
            var p = Get(id, userId);
            var me = Member(p, userId);
            if (!Can(p, me, x => x.Add)) throw Forbidden("add songs");
            if (p.Tracks.Count + ids.Count > MaxTracks) throw new PartyException(400, $"A party holds up to {MaxTracks} songs.");
            var entries = ids.Where(found.ContainsKey).Select(tid =>
            {
                var t = found[tid];
                double.TryParse(t.Duration, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms);
                return new PartyTrack
                {
                    Id = ObjectId.GenerateNewId().ToString(), TrackId = t._id, Name = t.Name, AlbumId = t.Album?._id, DurationMs = ms,
                    Artists = string.Join(", ", (t.TrackArtists ?? []).Select(a => a.Name)), AddedBy = userId, AddedByName = me.Username, AddedUtc = DateTime.UtcNow,
                };
            }).ToList();
            bool wasEmpty = p.Tracks.Count == 0 || p.Index >= p.Tracks.Count;
            int at = next ? Math.Min(p.Index + 1, p.Tracks.Count) : p.Tracks.Count;
            if (p.Tracks.Count == 0) at = 0;
            p.Tracks.InsertRange(at, entries);
            if (wasEmpty) { p.Index = Math.Min(p.Index, p.Tracks.Count - 1); AnchorAhead(p, 0, SongLead); }
            Save(p);
        }
    }

    public static void RemoveTrack(string id, string userId, string entryId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            var me = Member(p, userId);
            int i = p.Tracks.FindIndex(t => t.Id == entryId);
            if (i < 0) return;
            if (p.Tracks[i].AddedBy != userId && !Can(p, me, x => x.Edit)) throw Forbidden("remove songs");
            p.Tracks.RemoveAt(i);
            if (i < p.Index) p.Index--;
            else if (i == p.Index) { if (p.Index >= p.Tracks.Count) { p.Index = Math.Max(0, p.Tracks.Count - 1); p.Playing = false; } AnchorAhead(p, 0, SongLead); }
            Save(p);
        }
    }

    public static void Move(string id, string userId, string entryId, int to)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            if (!Can(p, Member(p, userId), x => x.Edit)) throw Forbidden("reorder songs");
            int from = p.Tracks.FindIndex(t => t.Id == entryId);
            if (from < 0) return;
            to = Math.Clamp(to, 0, p.Tracks.Count - 1);
            var current = p.Tracks.ElementAtOrDefault(p.Index)?.Id;
            var e = p.Tracks[from];
            p.Tracks.RemoveAt(from);
            p.Tracks.Insert(to, e);
            if (current != null) p.Index = p.Tracks.FindIndex(t => t.Id == current);
            Save(p);
        }
    }

    /// <summary>Shuffles the songs after the one playing (needs the reorder permission, Edit).</summary>
    public static void Shuffle(string id, string userId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            if (!Can(p, Member(p, userId), x => x.Edit)) throw Forbidden("shuffle the queue");
            int from = Math.Clamp(p.Index + 1, 0, p.Tracks.Count);
            var rest = p.Tracks.Skip(from).ToList();
            for (int i = rest.Count - 1; i > 0; i--) { int j = RandomNumberGenerator.GetInt32(i + 1); (rest[i], rest[j]) = (rest[j], rest[i]); }
            p.Tracks = p.Tracks.Take(from).Concat(rest).ToList();
            Save(p);
        }
    }

    /// <summary>Repeat: "off", "all" or "one" (needs the reorder permission, Edit).</summary>
    public static void SetRepeat(string id, string userId, string? mode)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            if (!Can(p, Member(p, userId), x => x.Edit)) throw Forbidden("change repeat");
            p.RepeatMode = mode?.ToLowerInvariant() is "all" or "one" ? mode.ToLowerInvariant() : "off";
            Save(p);
        }
    }

    // ---------------------------------------------------------------- playback

    /// <summary>
    /// The start handshake: a change that starts sound (play, seek, a new song) is anchored a moment ahead, so every
    /// player has time to get ready and they all start at the same instant (they wait until the anchor). Song changes
    /// get longer, since a player may have to fetch the song first; one that's late joins in at the right place.
    /// </summary>
    private static readonly TimeSpan PlayLead = TimeSpan.FromMilliseconds(700), SongLead = TimeSpan.FromMilliseconds(1300);

    /// <summary>play, pause, seek (positionMs), next, previous, jump (entryId), ended (entryId: a player finished that song).</summary>
    public static void Control(string id, string userId, string? action, double? positionMs, string? entryId)
    {
        lock (Lock)
        {
            var p = Get(id, userId);
            var me = Member(p, userId);
            double pos = Position(p);
            switch (action?.ToLowerInvariant())
            {
                case "play":
                    if (!Can(p, me, x => x.PlayPause)) throw Forbidden("play and pause");
                    if (p.Tracks.Count == 0) return;
                    if (p.Index >= p.Tracks.Count) { p.Index = 0; pos = 0; }
                    if (p.Playing) return;
                    p.Playing = true; AnchorAhead(p, pos, PlayLead); break;
                case "pause":
                    if (!Can(p, me, x => x.PlayPause)) throw Forbidden("play and pause");
                    p.Playing = false; Anchor(p, pos); break;
                case "seek":
                    if (!Can(p, me, x => x.Skip)) throw Forbidden("skip");
                    AnchorAhead(p, Math.Max(0, positionMs ?? 0), PlayLead); break;
                case "next":
                    if (!Can(p, me, x => x.Skip)) throw Forbidden("skip");
                    Advance(p, null); break;
                case "previous":
                    if (!Can(p, me, x => x.Skip)) throw Forbidden("skip");
                    // Like every player: back to the start first, to the song before only near its start.
                    if (pos < 3000 && p.Index > 0) { p.Index--; AnchorAhead(p, 0, SongLead); }
                    else AnchorAhead(p, 0, PlayLead);
                    break;
                case "jump":
                    if (!Can(p, me, x => x.Skip)) throw Forbidden("skip");
                    int j = p.Tracks.FindIndex(t => t.Id == entryId);
                    if (j < 0) return;
                    p.Index = j; p.Playing = true; AnchorAhead(p, 0, SongLead); break;
                case "ended":
                    // Every player reports the end; only the first report for the song playing moves the party on.
                    if (p.Tracks.ElementAtOrDefault(p.Index)?.Id != entryId) return;
                    double dur = p.Tracks[p.Index].DurationMs > 0 ? p.Tracks[p.Index].DurationMs : 0;
                    if (pos + 4000 < dur) return;
                    // The next song starts the instant this one ended on the party's clock, not when the report came
                    // in: players that went on gaplessly by themselves are then already in step with it.
                    var endedAt = p.AnchorUtc.AddMilliseconds(Math.Max(0, dur - p.PositionMs));
                    Advance(p, endedAt < DateTime.UtcNow.AddSeconds(-3) ? null : endedAt);
                    break;
                default:
                    throw new PartyException(400, "Unknown action.");
            }
            Save(p);
        }
    }

    /// <summary>The next song. <paramref name="at"/>: when the last one ended on its own (gapless), else now plus the lead.</summary>
    private static void Advance(Party p, DateTime? at)
    {
        var when = at ?? DateTime.UtcNow + SongLead;
        bool natural = at != null;
        if (natural && p.RepeatMode == "one" && p.Index < p.Tracks.Count) { p.PositionMs = 0; p.AnchorUtc = when; return; }
        if (p.Index + 1 < p.Tracks.Count) p.Index++;
        else if (p.RepeatMode is "all" or "one" && p.Tracks.Count > 0) p.Index = 0;
        else { p.Index = p.Tracks.Count; p.Playing = false; Anchor(p, 0); return; }
        p.PositionMs = 0; p.AnchorUtc = when;
    }

    /// <summary>Where the party is in the song now. Before the anchor (a start that's still ahead) it waits at PositionMs.</summary>
    private static double Position(Party p)
    {
        var now = DateTime.UtcNow;
        return p.Playing && now > p.AnchorUtc ? p.PositionMs + (now - p.AnchorUtc).TotalMilliseconds : p.PositionMs;
    }

    private static void Anchor(Party p, double positionMs) { p.PositionMs = positionMs; p.AnchorUtc = DateTime.UtcNow; }
    private static void AnchorAhead(Party p, double positionMs, TimeSpan lead) { p.PositionMs = positionMs; p.AnchorUtc = DateTime.UtcNow + lead; }

    // ---------------------------------------------------------------- nearby

    /// <summary>A member's device was heard from (its address, for nearby discovery). Not saved or sent: it's only kept in memory.</summary>
    /// <summary>
    /// Whose eyes a request reads lists with: a party guest (Pass) sees playlists and collections as the party's host
    /// does, so it can add from them; everyone else as themselves.
    /// </summary>
    public static string ViewAs(System.Security.Claims.ClaimsPrincipal user, string curId)
    {
        if (curId == null || !user.IsInRole("Pass")) return curId;
        lock (Lock) return All.Values.FirstOrDefault(p => p.Members.Any(m => m.UserId == curId))?.HostId ?? curId;
    }

    public static void Seen(string? id, string userId, string? sessionId, string? address)
    {
        if (id == null || string.IsNullOrEmpty(address)) return;
        lock (Lock)
        {
            if (!All.TryGetValue(id, out var p)) return;
            var m = p.Members.FirstOrDefault(x => x.UserId == userId);
            var d = m?.Devices?.FirstOrDefault(x => x.SessionId == (sessionId ?? "")) ?? m?.Devices?.FirstOrDefault();
            if (d == null) return;
            d.Address = address; d.SeenUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Whether two addresses look like the same network. Each address gets a few "network keys" and any shared key is a
    /// match: the same public address (one router out to the internet), the same /24 of a private IPv4 range, the same
    /// /64 for IPv6, or "lan", meaning the server's own network. Loopback (a client on the server's PC, like Galia next
    /// to the server), link-local and any address inside one of the server's own interface subnets all count as "lan",
    /// so a phone on the Wi-Fi pairs with a PC that reaches the server as 127.0.0.1, whatever mix of IPv4 and IPv6.
    /// </summary>
    public static bool SameNetwork(string? a, string? b)
    {
        var ka = NetworkKeys(a); if (ka.Count == 0) return false;
        var kb = NetworkKeys(b);
        return ka.Overlaps(kb);
    }

    internal static HashSet<string> NetworkKeys(string? address)
    {
        var keys = new HashSet<string>();
        if (string.IsNullOrEmpty(address) || !System.Net.IPAddress.TryParse(address, out var ip)) return keys;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal) { keys.Add("lan"); return keys; }
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            bool priv = bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] < 32) || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254);
            keys.Add(priv ? $"v4:{bytes[0]}.{bytes[1]}.{bytes[2]}" : "ip:" + ip);
        }
        else keys.Add("v6:" + Convert.ToHexString(bytes, 0, 8));
        foreach (var (net, prefix) in ServerSubnets())
            if (InSubnet(ip, net, prefix)) { keys.Add("lan"); break; }
        return keys;
    }

    private static List<(System.Net.IPAddress Net, int Prefix)> _subnets = new();
    private static DateTime _subnetsAt = DateTime.MinValue;

    /// <summary>This PC's own network interfaces (their address and prefix length), looked up at most once a minute.</summary>
    private static List<(System.Net.IPAddress Net, int Prefix)> ServerSubnets()
    {
        if (DateTime.UtcNow - _subnetsAt < TimeSpan.FromMinutes(1)) return _subnets;
        var list = new List<(System.Net.IPAddress, int)>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                {
                    var addr = u.Address;
                    if (System.Net.IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal) continue;
                    int prefix = u.PrefixLength;
                    // Some platforms report 0 or a whole-address prefix; fall back to a /24 or /64.
                    int max = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                    if (prefix <= 0 || prefix >= max) prefix = max == 32 ? 24 : 64;
                    if (max == 32 && prefix < 16) prefix = 16; // never call a huge range "this LAN"
                    if (max == 128 && prefix < 48) prefix = 64;
                    list.Add((addr, prefix));
                }
            }
        }
        catch { }
        _subnets = list; _subnetsAt = DateTime.UtcNow;
        return list;
    }

    private static bool InSubnet(System.Net.IPAddress ip, System.Net.IPAddress net, int prefix)
    {
        var x = ip.GetAddressBytes(); var y = net.GetAddressBytes();
        if (x.Length != y.Length) return false;
        int full = prefix / 8, rest = prefix % 8;
        for (int i = 0; i < full; i++) if (x[i] != y[i]) return false;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest) & 0xFF;
        return (x[full] & mask) == (y[full] & mask);
    }

    /// <summary>Discoverable parties with someone on the caller's network (heard from in the last two minutes), that this device isn't in.</summary>
    public static List<object> Nearby(string userId, string? address, string? sessionId = null)
    {
        var since = DateTime.UtcNow.AddMinutes(-2);
        lock (Lock)
        {
            // The same account on another device (Galia hosting, the phone looking) still sees it: joining brings this
            // device straight in. Only a device that's already in the party doesn't.
            return All.Values
                .Where(p => p.Discoverable && !p.Members.Any(m => m.UserId == userId && (m.Devices ?? []).Any(d => d.SessionId == (sessionId ?? "")))
                    && p.Members.Any(m => !m.Guest && (m.Devices ?? []).Any(d => d.SeenUtc > since && SameNetwork(d.Address, address))))
                .OrderByDescending(p => p.Members.Count)
                .Select(p =>
                {
                    var cur = p.Tracks.ElementAtOrDefault(p.Index);
                    return (object)new
                    {
                        id = p._id, name = p.Name, hostName = p.HostName, members = p.Members.Count, playing = p.Playing && cur != null,
                        current = cur == null ? null : new { name = cur.Name, artists = cur.Artists, albumId = cur.AlbumId },
                    };
                }).ToList();
        }
    }

    // ---------------------------------------------------------------- joining

    private sealed class JoinRequest
    {
        public required string Id, PartyId, Name, SecretHash; public string? UserId, Address, SessionId;
        public required DateTime CreatedUtc;
        public bool Approved, Denied;
        public AuthSessions.Issued? Tokens;
    }
    private static readonly Dictionary<string, JoinRequest> Requests = new();
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);
    public sealed record JoinStart(string RequestId, string Secret, string PartyId, bool Joined);

    private static Party? ByCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var hash = AuthSessions.Hash(new string(code.ToUpperInvariant().Where(CodeAlphabet.Contains).ToArray()));
        return All.Values.FirstOrDefault(p => p.InviteHash == hash && p.InviteExpiresUtc > DateTime.UtcNow)
            // A code from a Wi-Fi broadcast: good while the party is still shown to people nearby.
            ?? All.Values.FirstOrDefault(p => p.Discoverable && BroadcastCodes.TryGetValue(p._id, out var l) && l.Any(x => x.Hash == hash && x.Expires > DateTime.UtcNow));
    }

    /// <summary>For the join screen: the party's name and host, from an invite code.</summary>
    public static (string Name, string Host, int Members)? Peek(string? code)
    {
        lock (Lock) { var p = ByCode(code); return p == null ? null : (p.Name, p.HostName, p.Members.Count); }
    }

    /// <summary>
    /// Asks to join with an invite code. Signed-in users of this server (userId) ask as themselves; guests give a name
    /// and get a Pass account once the host lets them in. The host sees "PARTY REQUEST:{json}" on their socket.
    /// </summary>
    public static JoinStart Join(string? code, string? name, string? userId, string? username, string? address, string? sessionId = null, string? nearbyId = null)
    {
        JoinRequest r;
        Party p;
        lock (Lock)
        {
            PruneRequests();
            // Without a code: a party found nearby (signed-in people only, and only while it's still nearby and discoverable).
            Party? found = ByCode(code);
            if (found == null && nearbyId != null && userId != null && All.TryGetValue(nearbyId, out var near) && near.Discoverable
                && near.Members.Any(m => !m.Guest && (m.Devices ?? []).Any(d => d.SeenUtc > DateTime.UtcNow.AddMinutes(-2) && SameNetwork(d.Address, address))))
                found = near;
            p = found ?? throw new PartyException(404, "That invite is wrong or expired. Ask the host for a new one.");
            // Already in on another device: this one comes straight in, it's the same person.
            if (userId != null && p.Members.FirstOrDefault(m => m.UserId == userId) is { } already)
            {
                AddDevice(already, sessionId);
                Save(p);
                return new JoinStart("", "", p._id, true);
            }
            if (p.Members.Count >= MaxMembers) throw new PartyException(409, "This party is full.");
            if (Requests.Values.Count(x => x.Address == address && !x.Approved && !x.Denied) >= 5 || Requests.Count >= 1000)
                throw new PartyException(429, "Too many people are waiting to join. Try again in a few minutes.");
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            r = new JoinRequest
            {
                Id = Guid.NewGuid().ToString("N"), PartyId = p._id, SecretHash = AuthSessions.Hash(secret), UserId = userId,
                Name = userId != null && username != null ? username : Clean(name, "Guest"), Address = address, CreatedUtc = DateTime.UtcNow,
                SessionId = userId != null ? sessionId : null,
            };
            Requests[r.Id] = r;
            StreamManager.SendToUsers([p.HostId], "PARTY REQUEST:" + JsonSerializer.Serialize(RequestView(r), Json));
            return new JoinStart(r.Id, secret, p._id, false);
        }
    }

    private static object RequestView(JoinRequest r) => new { id = r.Id, partyId = r.PartyId, name = r.Name, guest = r.UserId == null, createdUtc = r.CreatedUtc };

    /// <summary>Who is waiting to join (host only).</summary>
    public static List<object> Pending(string id, string userId)
    {
        lock (Lock)
        {
            HostOnly(id, userId);
            PruneRequests();
            return Requests.Values.Where(r => r.PartyId == id && !r.Approved && !r.Denied).OrderBy(r => r.CreatedUtc).Select(RequestView).ToList();
        }
    }

    /// <summary>The host lets someone in (a guest gets a Pass account and session right here) or turns them away.</summary>
    public static void Decide(string id, string userId, string requestId, bool approve, string? address)
    {
        JoinRequest r;
        lock (Lock)
        {
            var p = HostOnly(id, userId);
            if (!Requests.TryGetValue(requestId, out r!) || r.PartyId != id || r.Approved || r.Denied) throw new PartyException(404, "That request is gone.");
            if (!approve) { r.Denied = true; return; }
            if (p.Members.Count >= MaxMembers) throw new PartyException(409, "This party is full.");
        }
        string memberId, memberName;
        string? memberSession = r.SessionId;
        bool guest = r.UserId == null;
        if (guest)
        {
            var user = new User
            {
                _id = ObjectId.GenerateNewId().ToString(), Type = "Pass",
                Username = $"{r.Name} ({Convert.ToHexString(RandomNumberGenerator.GetBytes(2))})",
                Password = Security.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), out var salt), Salt = salt,
                Bio = "", FavTrack = "", FavAlbum = "", FavArtist = "", Friends = [], LastLogin = DateTime.UtcNow,
            };
            Users.InsertOne(user);
            r.Tokens = AuthSessions.Start(user, $"Party guest: {r.Name}", r.Address);
            memberId = user._id; memberName = r.Name; memberSession = r.Tokens.Session._id;
        }
        else
        {
            memberId = r.UserId!; memberName = r.Name;
        }
        lock (Lock)
        {
            if (!All.TryGetValue(id, out var p)) { if (guest) DeleteGuest(memberId); throw NotFound(); }
            var m = p.Members.FirstOrDefault(x => x.UserId == memberId);
            if (m == null)
            {
                m = new PartyMember { UserId = memberId, Username = memberName, Guest = guest, Perms = p.DefaultPerms.Copy(), JoinedUtc = DateTime.UtcNow };
                p.Members.Add(m);
            }
            AddDevice(m, memberSession);
            r.Approved = true;
            Save(p);
        }
    }

    public enum PollState { Pending, Joined, Gone }

    /// <summary>The person asking checks in: still waiting, in (with a guest's tokens, handed out once), or turned away / expired.</summary>
    public static (PollState State, string? PartyId, AuthSessions.Issued? Tokens) Poll(string? requestId, string? secret)
    {
        lock (Lock)
        {
            PruneRequests();
            if (requestId == null || secret == null || !Requests.TryGetValue(requestId, out var r)
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(r.SecretHash), Encoding.ASCII.GetBytes(AuthSessions.Hash(secret))))
                return (PollState.Gone, null, null);
            if (r.Denied) { Requests.Remove(r.Id); return (PollState.Gone, null, null); }
            if (!r.Approved) return (PollState.Pending, r.PartyId, null);
            Requests.Remove(r.Id);
            return (PollState.Joined, r.PartyId, r.Tokens);
        }
    }

    private static void PruneRequests()
    {
        var now = DateTime.UtcNow;
        foreach (var r in Requests.Values.Where(r => r.CreatedUtc + RequestLifetime <= now).ToList()) Requests.Remove(r.Id);
    }

    // ---------------------------------------------------------------- helpers

    private static PartyMember Member(Party p, string userId) => p.Members.First(m => m.UserId == userId);

    /// <summary>A device by its sign-in session, named as the session is (the name it signed in with).</summary>
    private static PartyDevice Device(string? sessionId)
    {
        string? name = null;
        if (!string.IsNullOrEmpty(sessionId)) { try { name = AuthSessions.Get(sessionId)?.DeviceName; } catch (Exception) { } }
        return new PartyDevice { SessionId = sessionId ?? "", Name = string.IsNullOrWhiteSpace(name) ? "A device" : name, JoinedUtc = DateTime.UtcNow };
    }

    private static void AddDevice(PartyMember m, string? sessionId)
    {
        m.Devices ??= [];
        if (!m.Devices.Any(d => d.SessionId == (sessionId ?? ""))) m.Devices.Add(Device(sessionId));
    }
    private static bool Can(Party p, PartyMember m, Func<PartyPerms, bool> what) => m.UserId == p.HostId || what(m.Perms);
    private static string Clean(string? s, string fallback)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return fallback;
        return new string(s.Where(c => !char.IsControl(c)).Take(64).ToArray());
    }

    /// <summary>Saves the party and sends its new state to everyone in it.</summary>
    private static void Save(Party p, bool broadcast = true)
    {
        p.Version++;
        try { Parties.ReplaceOne(x => x._id == p._id, p, new ReplaceOptions { IsUpsert = true }); } catch (Exception) { }
        if (!broadcast) return;
        foreach (var m in p.Members)
            StreamManager.SendToUsers([m.UserId], "PARTY STATE:" + JsonSerializer.Serialize(View(p, m.UserId), Json));
    }
}
