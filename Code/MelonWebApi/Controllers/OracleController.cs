using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Melon.LocalClasses;
using Melon.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace MelonWebApi.Controllers
{
    /// <summary>An Oracle Mix: the server's pick for the day or month, the same for every user and device.</summary>
    public class OracleMix
    {
        /// <summary>"daily" or "monthly".</summary>
        public string Period { get; set; }
        /// <summary>The server's local date the mix is for: yyyy-MM-dd (daily) or yyyy-MM (monthly).</summary>
        public string Date { get; set; }
        /// <summary>The genre the oracle drew, or null when the library has no genre big enough to draw from.</summary>
        public string Theme { get; set; }
        /// <summary>When the next mix replaces this one, in UTC.</summary>
        public DateTime NextUtc { get; set; }
        public List<ResponseTrack> Tracks { get; set; }
    }

    /// <summary>The server's Artist of the Day: one artist, the same for every user and device all day.</summary>
    public class ArtistOfTheDay
    {
        /// <summary>The server's local date the pick is for: yyyy-MM-dd.</summary>
        public string Date { get; set; }
        /// <summary>When the next artist replaces this one, in UTC.</summary>
        public DateTime NextUtc { get; set; }
        public ResponseArtist Artist { get; set; }
        /// <summary>The artist's tracks, in an order that holds all day.</summary>
        public List<ResponseTrack> Tracks { get; set; }
    }

    /// <summary>
    /// Oracle Mixes. The pick comes from the <b>server's</b> local date, so everyone on the server sees the same mix
    /// whatever their time zone or device. A theme genre is drawn first (from genres with enough tracks to fill a
    /// mix), then tracks from it; a small library is topped up from all tracks. Each track's place is a hash of the
    /// date and its id, so the same day always gives the same mix, and adding tracks changes it only slightly.
    /// </summary>
    [ApiController]
    [Route("api/oracle")]
    [Authorize(Roles = "Admin,User,Pass")]
    public class OracleController : ControllerBase
    {
        // period key ("daily:2026-11-22") → picked theme and track ids. A day's pick is fixed once made, even if the
        // library changes later that day; only the current period of each kind is kept.
        private static readonly ConcurrentDictionary<string, (string Theme, List<string> Ids)> Picks = new();
        private static readonly SemaphoreSlim Picking = new(1, 1);
        private const int MaxTracks = 200;
        // "artist:2026-12-01" -> the artist id picked that day ("" when the library has no artists).
        private static readonly ConcurrentDictionary<string, string> ArtistPicks = new();
        // An artist needs this many tracks to be picked, unless no artist has that many.
        private const int ArtistMinTracks = 6;

        private string CurrentUser => ((ClaimsIdentity)User.Identity!).Claims
            .Where(c => c.Type == ClaimTypes.UserData).Select(c => c.Value).FirstOrDefault() ?? "";

        [HttpGet("daily")]
        public Task<IActionResult> Daily(int count = 50) => Mix("daily", count);

        [HttpGet("monthly")]
        public Task<IActionResult> Monthly(int count = 50) => Mix("monthly", count);

        private async Task<IActionResult> Mix(string period, int count)
        {
            var args = new WebApiEventArgs("api/oracle/" + period, CurrentUser, new Dictionary<string, object> { { "count", count } });
            count = Math.Clamp(count, 1, MaxTracks);
            var now = DateTime.Now;
            bool daily = period == "daily";
            string date = daily ? now.ToString("yyyy-MM-dd") : now.ToString("yyyy-MM");
            var next = daily ? now.Date.AddDays(1) : new DateTime(now.Year, now.Month, 1).AddMonths(1);
            string key = period + ":" + date;

            var db = StateManager.DbClient.GetDatabase("Melon");
            if (!Picks.TryGetValue(key, out var pick))
            {
                await Picking.WaitAsync(HttpContext.RequestAborted);
                try
                {
                    if (!Picks.TryGetValue(key, out pick))
                    {
                        pick = await Task.Run(() => Draw(db, key), HttpContext.RequestAborted);
                        foreach (var old in Picks.Keys.Where(k => k.StartsWith(period + ":") && k != key)) Picks.TryRemove(old, out _);
                        Picks[key] = pick;
                    }
                }
                finally { Picking.Release(); }
            }

            var ids = pick.Ids.Take(count).ToList();
            var visible = db.GetCollection<User>("Users").Find(u => u.PublicStats).Project(u => u._id).ToList().ToHashSet();
            visible.Add(CurrentUser);
            var docs = await db.GetCollection<BsonDocument>("Tracks")
                .Find(Builders<BsonDocument>.Filter.In("_id", ids))
                .Project(Builders<BsonDocument>.Projection.Exclude("Path").Exclude("LyricsPath"))
                .ToListAsync(HttpContext.RequestAborted);
            var byId = docs.Select(d => BsonSerializer.Deserialize<ResponseTrack>(d)).ToDictionary(t => t._id);
            List<UserStat> Keep(List<UserStat> stats) => stats?.Where(s => visible.Contains(s.UserId)).ToList() ?? [];
            var tracks = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList(); // tracks deleted since the pick drop out
            foreach (var t in tracks) { t.PlayCounts = Keep(t.PlayCounts); t.SkipCounts = Keep(t.SkipCounts); t.Ratings = Keep(t.Ratings); }

            args.SendEvent("Oracle mix sent", 200, Program.mWebApi);
            return Ok(new OracleMix { Period = period, Date = date, Theme = pick.Theme, NextUtc = next.ToUniversalTime(), Tracks = tracks });
        }

        /// <summary>
        /// Today's artist, drawn from every artist in the library with enough tracks (not only ones anyone has
        /// played), and their tracks in an order that holds all day.
        /// </summary>
        [HttpGet("artist")]
        public async Task<IActionResult> ArtistOfDay(int count = 100)
        {
            var args = new WebApiEventArgs("api/oracle/artist", CurrentUser, new Dictionary<string, object> { { "count", count } });
            count = Math.Clamp(count, 1, 500);
            var now = DateTime.Now;
            string date = now.ToString("yyyy-MM-dd");
            string key = "artist:" + date;

            var db = StateManager.DbClient.GetDatabase("Melon");
            if (!ArtistPicks.TryGetValue(key, out var id))
            {
                await Picking.WaitAsync(HttpContext.RequestAborted);
                try
                {
                    if (!ArtistPicks.TryGetValue(key, out id))
                    {
                        id = await Task.Run(() => DrawArtist(db, key), HttpContext.RequestAborted) ?? "";
                        foreach (var old in ArtistPicks.Keys.Where(k => k != key)) ArtistPicks.TryRemove(old, out _);
                        ArtistPicks[key] = id;
                    }
                }
                finally { Picking.Release(); }
            }

            var visible = db.GetCollection<User>("Users").Find(u => u.PublicStats).Project(u => u._id).ToList().ToHashSet();
            visible.Add(CurrentUser);
            List<UserStat> Keep(List<UserStat> stats) => stats?.Where(s => visible.Contains(s.UserId)).ToList() ?? [];

            var artistDoc = id == "" ? null : await db.GetCollection<BsonDocument>("Artists")
                .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
                .Project(Builders<BsonDocument>.Projection.Exclude("ArtistBannerPaths").Exclude("ArtistPfpPaths").Exclude("ConnectedArtists"))
                .FirstOrDefaultAsync(HttpContext.RequestAborted);
            if (artistDoc == null)
            {
                args.SendEvent("No artist to pick", 404, Program.mWebApi);
                return NotFound("No artist to pick");
            }
            var artist = BsonSerializer.Deserialize<ResponseArtist>(artistDoc);
            artist.PlayCounts = Keep(artist.PlayCounts); artist.SkipCounts = Keep(artist.SkipCounts); artist.Ratings = Keep(artist.Ratings);

            var docs = await db.GetCollection<BsonDocument>("Tracks")
                .Find(Builders<BsonDocument>.Filter.Eq("TrackArtists._id", id))
                .Project(Builders<BsonDocument>.Projection.Exclude("Path").Exclude("LyricsPath"))
                .ToListAsync(HttpContext.RequestAborted);
            var tracks = docs.Select(d => BsonSerializer.Deserialize<ResponseTrack>(d))
                .OrderBy(t => Rank(key, t._id)).Take(count).ToList();
            foreach (var t in tracks) { t.PlayCounts = Keep(t.PlayCounts); t.SkipCounts = Keep(t.SkipCounts); t.Ratings = Keep(t.Ratings); }

            args.SendEvent("Artist of the day sent", 200, Program.mWebApi);
            return Ok(new ArtistOfTheDay { Date = date, NextUtc = now.Date.AddDays(1).ToUniversalTime(), Artist = artist, Tracks = tracks });
        }

        private static string DrawArtist(IMongoDatabase db, string seed)
        {
            var known = db.GetCollection<BsonDocument>("Artists").Find(FilterDefinition<BsonDocument>.Empty)
                .Project(Builders<BsonDocument>.Projection.Include("_id")).ToList()
                .Select(d => d["_id"].ToString()!).ToHashSet();
            var counts = new Dictionary<string, int>();
            var docs = db.GetCollection<BsonDocument>("Tracks").Find(FilterDefinition<BsonDocument>.Empty)
                .Project(Builders<BsonDocument>.Projection.Include("TrackArtists._id")).ToList();
            foreach (var d in docs)
            {
                if (!d.TryGetValue("TrackArtists", out var ta) || !ta.IsBsonArray) continue;
                var ids = ta.AsBsonArray.Where(a => a.IsBsonDocument && a.AsBsonDocument.TryGetValue("_id", out var x) && x.IsString)
                    .Select(a => a["_id"].AsString).Distinct();
                foreach (var a in ids) if (known.Contains(a)) counts[a] = counts.GetValueOrDefault(a) + 1;
            }
            var enough = counts.Where(c => c.Value >= ArtistMinTracks).Select(c => c.Key).ToList();
            var pool = enough.Count > 0 ? enough : counts.Keys.ToList();
            return pool.OrderBy(a => Rank(seed, "artist|" + a)).FirstOrDefault();
        }

        private static (string Theme, List<string> Ids) Draw(IMongoDatabase db, string seed)
        {
            var all = db.GetCollection<BsonDocument>("Tracks").Find(FilterDefinition<BsonDocument>.Empty)
                .Project(Builders<BsonDocument>.Projection.Include("_id").Include("TrackGenres")).ToList()
                .Select(d => (Id: d["_id"].ToString()!, Genres: d.TryGetValue("TrackGenres", out var g) && g.IsBsonArray
                    ? g.AsBsonArray.Where(x => x.IsString).Select(x => x.AsString.Trim()).Where(x => x.Length > 0).ToList() : []))
                .ToList();

            // A theme needs enough tracks to make a mix of its own: 25, or a twentieth of a small library.
            int enough = Math.Max(5, Math.Min(25, all.Count / 20));
            var themes = all.SelectMany(t => t.Genres.Distinct(StringComparer.OrdinalIgnoreCase))
                .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= enough)
                .Select(g => g.Key).ToList();
            string theme = themes.OrderBy(g => Rank(seed, "theme|" + g.ToLowerInvariant())).FirstOrDefault();

            IEnumerable<string> Ranked(IEnumerable<string> ids) => ids.OrderBy(id => Rank(seed, id));
            var picked = theme == null ? new List<string>()
                : Ranked(all.Where(t => t.Genres.Contains(theme, StringComparer.OrdinalIgnoreCase)).Select(t => t.Id)).Take(MaxTracks).ToList();
            if (picked.Count < MaxTracks)
            {
                var have = picked.ToHashSet();
                picked.AddRange(Ranked(all.Select(t => t.Id).Where(id => !have.Contains(id))).Take(MaxTracks - picked.Count));
            }
            return (theme, picked);
        }

        private static ulong Rank(string seed, string value)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes("oracle|" + seed + "|" + value), hash);
            return BitConverter.ToUInt64(hash);
        }
    }
}
