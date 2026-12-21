using Melon.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SharpCompress.Common;
using static System.Net.Mime.MediaTypeNames;
using System.Drawing;
using Melon.LocalClasses;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using NAudio.CoreAudioApi;
using System;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/stats")]
    public class StatsController : ControllerBase
    {
        [Authorize(Roles = "Admin,User")]
        [HttpGet("summary")]
        public IActionResult Summary(string userId = "", int days = 7)
        {
            if (!User.IsInRole("Admin"))
            {
                var listener = User.FindFirstValue(ClaimTypes.UserData);
                if (string.IsNullOrEmpty(listener) || (userId.Length > 0 && userId != listener)) return Forbid();
                userId = listener;
            }
            try { return Ok(ServerAdministration.Instance.GetListeningSummary(userId, days)); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        /// <summary>
        /// Whose stats a request may read: the caller's own, or another listener's if they made their stats public.
        /// Returns null and sets <paramref name="error"/> when it may not.
        /// </summary>
        private string? StatsOwner(string userId, out ObjectResult? error)
        {
            error = null;
            var curId = User.FindFirstValue(ClaimTypes.UserData) ?? "";
            if (string.IsNullOrEmpty(userId) || userId == curId) return curId;
            var users = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<User>("Users");
            var user = users.Find(Builders<User>.Filter.Eq(x => x._id, userId)).FirstOrDefault();
            if (user == null) { error = new ObjectResult("User not found") { StatusCode = 404 }; return null; }
            if (!user.PublicStats && !User.IsInRole("Admin")) { error = new ObjectResult("Invalid Auth") { StatusCode = 401 }; return null; }
            return userId;
        }

        /// <summary>
        /// Reads a period: start and end are local days (yyyy-MM-dd, inclusive) in the listener's time zone (tz: IANA
        /// id; tzOffset: minutes east of UTC, used if the server doesn't know tz). Defaults to the last 30 days.
        /// </summary>
        private bool ParseSpan(string start, string end, string tz, int? tzOffset, out StatsReports.Span span, out ObjectResult? error)
        {
            var (zone, zoneName) = StatsReports.Zone(tz, tzOffset);
            var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date;
            DateTime e = today, s;
            error = null;
            if (!string.IsNullOrEmpty(end) && !StatsReports.TryParseDay(end, out e)) error = new ObjectResult("end must be yyyy-MM-dd") { StatusCode = 400 };
            if (string.IsNullOrEmpty(start)) s = e.AddDays(-29);
            else if (!StatsReports.TryParseDay(start, out s)) error = new ObjectResult("start must be yyyy-MM-dd") { StatusCode = 400 };
            if (error == null && s > e) error = new ObjectResult("start must not be after end") { StatusCode = 400 };
            if (error == null && (e - s).TotalDays > 3660) error = new ObjectResult("Choose at most ten years") { StatusCode = 400 };
            span = new StatsReports.Span(s, e, zone, zoneName);
            return error == null;
        }

        /// <summary>
        /// Everything the Stats Deck shows for one period and the period of the same length right before it:
        /// totals, day/hour/weekday/time-slot buckets, rankings with movement, number ones, streaks, decades,
        /// genre river, chart races, seasons, devices and skips ("stats-v2").
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("period")]
        public ObjectResult Period(string start = "", string end = "", string tz = "", int? tzOffset = null, string userId = "")
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData) ?? "";
            var args = new WebApiEventArgs("api/stats/period", curId, new Dictionary<string, object>()
            {
                { "start", start }, { "end", end }, { "tz", tz }, { "userId", userId }
            });
            var owner = StatsOwner(userId, out var denied);
            if (owner == null) { args.SendEvent(denied!.Value?.ToString() ?? "", denied.StatusCode ?? 400, Program.mWebApi); return denied; }
            if (!ParseSpan(start, end, tz, tzOffset, out var span, out var bad)) { args.SendEvent(bad!.Value?.ToString() ?? "", 400, Program.mWebApi); return bad; }
            var report = StatsReports.Period(owner, span);
            args.SendEvent("Period report sent", 200, Program.mWebApi);
            return new ObjectResult(report) { StatusCode = 200 };
        }

        /// <summary>
        /// Moments for a period ("stats-v2"): quick obsessions, loops, comebacks, fresh finds, play milestones, the
        /// longest session, and the listening tags earned.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("highlights")]
        public ObjectResult Highlights(string start = "", string end = "", string tz = "", int? tzOffset = null, string userId = "")
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData) ?? "";
            var args = new WebApiEventArgs("api/stats/highlights", curId, new Dictionary<string, object>()
            {
                { "start", start }, { "end", end }, { "tz", tz }, { "userId", userId }
            });
            var owner = StatsOwner(userId, out var denied);
            if (owner == null) { args.SendEvent(denied!.Value?.ToString() ?? "", denied.StatusCode ?? 400, Program.mWebApi); return denied; }
            if (!ParseSpan(start, end, tz, tzOffset, out var span, out var bad)) { args.SendEvent(bad!.Value?.ToString() ?? "", 400, Program.mWebApi); return bad; }
            var report = StatsReports.Moments(owner, span);
            args.SendEvent("Highlights sent", 200, Program.mWebApi);
            return new ObjectResult(report) { StatusCode = 200 };
        }

        /// <summary>
        /// Collection progress for a period ("stats-v2"): how much of their top artists' catalogs the listener has
        /// heard, albums finished in order (this period, ever, and on the server), and ratings against plays.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("collection")]
        public ObjectResult Collection(string start = "", string end = "", string tz = "", int? tzOffset = null, string userId = "")
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData) ?? "";
            var args = new WebApiEventArgs("api/stats/collection", curId, new Dictionary<string, object>()
            {
                { "start", start }, { "end", end }, { "tz", tz }, { "userId", userId }
            });
            var owner = StatsOwner(userId, out var denied);
            if (owner == null) { args.SendEvent(denied!.Value?.ToString() ?? "", denied.StatusCode ?? 400, Program.mWebApi); return denied; }
            if (!ParseSpan(start, end, tz, tzOffset, out var span, out var bad)) { args.SendEvent(bad!.Value?.ToString() ?? "", 400, Program.mWebApi); return bad; }
            var report = StatsReports.CollectionReport(owner, span);
            args.SendEvent("Collection progress sent", 200, Program.mWebApi);
            return new ObjectResult(report) { StatusCode = 200 };
        }

        private readonly ILogger<StatsController> _logger;

        public StatsController(ILogger<StatsController> logger)
        {
            _logger = logger;
        }

        [Authorize(Roles = "Admin,User")]
        [HttpPost("log-play")]
        public ObjectResult LogPlay(string id, string device = "", string dateTime = "", string effect = "")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/log-play", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "device", device },
                    { "dateTime", dateTime },
                    { "effect", effect }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var AlbumCollection = mongoDatabase.GetCollection<Album>("Albums");
            var ArtistCollection = mongoDatabase.GetCollection<Artist>("Artists");
            var UserCollection = mongoDatabase.GetCollection<User>("Users");

            var userFilter = Builders<User>.Filter.Eq(x => x.Username, User.Identity.Name);
            var user = UserCollection.Find(userFilter).FirstOrDefault();

            // Get track, album, artists
            Track track = null;
            var tFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
            track = TCollection.Find(tFilter).FirstOrDefault();

            if(track == null)
            {
                args.SendEvent("Track Not Found", 404, Program.mWebApi);
                return new ObjectResult("Track Not Found") { StatusCode = 404 };
            }

            var albumFilter = Builders<Album>.Filter.Eq(x=>x._id, track.Album._id);
            var album = AlbumCollection.Find(albumFilter).ToList()[0];

            // Update artists
            List<Artist> artists = new List<Artist>();
            foreach (var a in track.TrackArtists)
            {
                var artistFilter = Builders<Artist>.Filter.Eq(x=>x._id, a._id);
                var artist = ArtistCollection.Find(artistFilter).FirstOrDefault();
                if (artist == null || artists.Contains(artist))
                {
                    continue;
                }

                if (artist.PlayCounts == null)
                {
                    artist.PlayCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
                }
                else 
                { 
                    var curPC = artist.PlayCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                    if (curPC != null)
                    {
                        artist.PlayCounts[artist.PlayCounts.IndexOf(curPC)].Value++;
                    }
                    else
                    {
                        artist.PlayCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                    }
                }
                artists.Add(artist);
                ArtistCollection.ReplaceOne(artistFilter, artist);
            }

            // Update track
            if (track.PlayCounts == null)
            {
                track.PlayCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
            }
            else
            {
                var curTC = track.PlayCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                if (curTC != null)
                {
                    track.PlayCounts[track.PlayCounts.IndexOf(curTC)].Value++;
                }
                else
                {
                    track.PlayCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                }
            }
            TCollection.ReplaceOne(tFilter, track);

            // Update album
            if (album.PlayCounts == null)
            {
                album.PlayCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
            }
            else
            {
                var curAC = album.PlayCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                if (curAC != null)
                {
                    album.PlayCounts[album.PlayCounts.IndexOf(curAC)].Value++;
                }
                else
                {
                    album.PlayCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                }
            }
            AlbumCollection.ReplaceOne(albumFilter, album);

            // Add Play Stat
            PlayStat stat = new PlayStat();
            stat._id = ObjectId.GenerateNewId().ToString();
            stat.TrackId = track._id; 
            stat.AlbumId = album._id;
            stat.Duration = track.Duration;
            stat.Type = "Play";
            stat.ArtistIds =
            [
                .. from a in artists
                   select a._id,
            ];
            stat.Device = device;
            stat.Effect = PlayStat.NormalizeEffect(effect);
            stat.UserId = user._id;
            if(dateTime != "")
            {
                try
                {
                    stat.LogDate = DateTime.Parse(dateTime).ToUniversalTime();
                }
                catch (Exception)
                {
                    args.SendEvent("Invalid Datetime", 400, Program.mWebApi);
                    return new ObjectResult("Invalid Datetime") { StatusCode = 400 };
                }
            }
            else
            {
                stat.LogDate = DateTime.Now.ToUniversalTime();
            }
            stat.Genres = new List<string>();
            stat.Genres.AddRange(track.TrackGenres);

            StatsCollection.InsertOne(stat);

            args.SendEvent("Play logged", 200, Program.mWebApi);
            return new ObjectResult("Play Logged") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("log-skip")]
        public ObjectResult LogSkip(string id, string device = "", string dateTime = "", string effect = "")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/log-skip", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "device", device },
                    { "dateTime", dateTime },
                    { "effect", effect }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var AlbumCollection = mongoDatabase.GetCollection<Album>("Albums");
            var ArtistCollection = mongoDatabase.GetCollection<Artist>("Artists");
            var UserCollection = mongoDatabase.GetCollection<User>("Users");

            var userFilter = Builders<User>.Filter.Eq(x => x.Username, User.Identity.Name);
            var user = UserCollection.Find(userFilter).FirstOrDefault();

            // Get track, album, artists
            Track track = null;
            var tFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
            track = TCollection.Find(tFilter).FirstOrDefault();

            if (track == null)
            {
                args.SendEvent("Track Not Found", 404, Program.mWebApi);
                return new ObjectResult("Track Not Found") { StatusCode = 404 };
            }

            var albumFilter = Builders<Album>.Filter.Eq(x => x._id, track.Album._id);
            var album = AlbumCollection.Find(albumFilter).ToList()[0];

            // Update artists
            List<Artist> artists = new List<Artist>();
            foreach (var a in track.TrackArtists)
            {
                var artistFilter = Builders<Artist>.Filter.Eq(x => x._id, a._id);
                var artist = ArtistCollection.Find(artistFilter).FirstOrDefault();
                if (artist == null || artists.Contains(artist))
                {
                    continue;
                }

                if (artist.SkipCounts == null)
                {
                    artist.SkipCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
                }
                else
                {
                    var curPC = artist.SkipCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                    if (curPC != null)
                    {
                        artist.SkipCounts[artist.SkipCounts.IndexOf(curPC)].Value++;
                    }
                    else
                    {
                        artist.SkipCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                    }
                }
                artists.Add(artist);
                ArtistCollection.ReplaceOne(artistFilter, artist);
            }

            // Update track
            if (track.SkipCounts == null)
            {
                track.SkipCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
            }
            else
            {
                var curTC = track.SkipCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                if (curTC != null)
                {
                    track.SkipCounts[track.SkipCounts.IndexOf(curTC)].Value++;
                }
                else
                {
                    track.SkipCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                }
            }

            // Update album
            if (album.SkipCounts == null)
            {
                album.SkipCounts = new List<UserStat>() { new UserStat() { UserId = user._id, Value = 1 } };
            }
            else
            {
                var curAC = album.SkipCounts.Where(x => x.UserId == user._id).FirstOrDefault();
                if (curAC != null)
                {
                    album.SkipCounts[album.SkipCounts.IndexOf(curAC)].Value++;
                }
                else
                {
                    album.SkipCounts.Add(new UserStat() { UserId = user._id, Value = 1 });
                }
            }
            TCollection.ReplaceOne(tFilter, track);
            AlbumCollection.ReplaceOne(albumFilter, album);

            // Add Play Stat
            PlayStat stat = new PlayStat();
            stat._id = ObjectId.GenerateNewId().ToString();
            stat.TrackId = track._id;
            stat.AlbumId = album._id;
            stat.Duration = track.Duration;
            stat.Type = "Skip";
            stat.ArtistIds =
            [
                .. from a in artists
                   select a._id,
            ];
            stat.Device = device;
            stat.Effect = PlayStat.NormalizeEffect(effect);
            stat.UserId = user._id;
            if (dateTime != "")
            {
                try
                {
                    stat.LogDate = DateTime.Parse(dateTime).ToUniversalTime();
                }
                catch (Exception)
                {
                    args.SendEvent("Invalid Datetime", 400, Program.mWebApi);
                    return new ObjectResult("Invalid Datetime") { StatusCode = 400 };
                }
            }
            else
            {
                stat.LogDate = DateTime.Now.ToUniversalTime();
            }
            stat.Genres = new List<string>();
            foreach (var genre in track.TrackGenres)
            {
                stat.Genres.Add(genre);
            }

            StatsCollection.InsertOne(stat);

            args.SendEvent("Skip Logged", 200, Program.mWebApi);
            return new ObjectResult("Skip Logged") { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("listening-time")]
        public ObjectResult ListeningTime(string userId = "", string ltDateTime = "", string gtDateTime = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/listening-time", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "ltDateTime", ltDateTime },
                { "gtDateTime", gtDateTime },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            var statFilter = Builders<PlayStat>.Filter.Empty;
            if(userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = Builders<PlayStat>.Filter.Eq(x => x.UserId, user._id);
            }
            else
            {
                statFilter = Builders<PlayStat>.Filter.Eq(x => x.UserId, user._id);
            }

            if (ltDateTime != "")
            {
                DateTime ltdt = DateTime.Parse(ltDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Lte(x => x.LogDate, ltdt);
            }

            if (gtDateTime != "")
            {
                DateTime gtdt = DateTime.Parse(gtDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Gte(x => x.LogDate, gtdt);
            }

            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            double total = StatsQueries.TotalDuration(StatsCollection, statFilter);

            args.SendEvent("Listening time sent", 200, Program.mWebApi);
            return new ObjectResult(total) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("top-tracks")]
        public ObjectResult TopTracks(string userId = "", string ltDateTime = "", string gtDateTime = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/top-tracks", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "ltDateTime", ltDateTime },
                { "gtDateTime", gtDateTime },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if(userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }


            if (ltDateTime != "")
            {
                DateTime ltdt = DateTime.Parse(ltDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Lte(x => x.LogDate, ltdt);
            }

            if (gtDateTime != "")
            {
                DateTime gtdt = DateTime.Parse(gtDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Gte(x => x.LogDate, gtdt);
            }

            // Counted in Mongo: loading every play into memory took seconds and hundreds of MB on long histories.
            var tracks = StatsQueries.TopCounts(StatsCollection, statFilter, "TrackId", false, page, count);

            args.SendEvent("Top tracks sent", 200, Program.mWebApi);
            return new ObjectResult(tracks) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("top-albums")]
        public ObjectResult TopAlbums(string userId = "", string ltDateTime = "", string gtDateTime = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/top-albums", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "ltDateTime", ltDateTime },
                { "gtDateTime", gtDateTime },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            if (ltDateTime != "")
            {
                DateTime ltdt = DateTime.Parse(ltDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Lte(x => x.LogDate, ltdt);
            }

            if (gtDateTime != "")
            {
                DateTime gtdt = DateTime.Parse(gtDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Gte(x => x.LogDate, gtdt);
            }

            // Counted in Mongo: loading every play into memory took seconds and hundreds of MB on long histories.
            var albums = StatsQueries.TopCounts(StatsCollection, statFilter, "AlbumId", false, page, count);

            args.SendEvent("Top albums sent", 200, Program.mWebApi);
            return new ObjectResult(albums) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("top-artists")]
        public ObjectResult TopArtists(string userId = "", string ltDateTime = "", string gtDateTime = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/top-artists", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "ltDateTime", ltDateTime },
                { "gtDateTime", gtDateTime },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            if (ltDateTime != "")
            {
                DateTime ltdt = DateTime.Parse(ltDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Lte(x => x.LogDate, ltdt);
            }

            if (gtDateTime != "")
            {
                DateTime gtdt = DateTime.Parse(gtDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Gte(x => x.LogDate, gtdt);
            }

            // Counted in Mongo: loading every play into memory took seconds and hundreds of MB on long histories.
            var artists = StatsQueries.TopCounts(StatsCollection, statFilter, "ArtistIds", true, page, count);

            args.SendEvent("Top artists sent", 200, Program.mWebApi);
            return new ObjectResult(artists) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("top-genres")]
        public ObjectResult TopGenres(string userId = "", string ltDateTime = "", string gtDateTime = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/top-genres", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "ltDateTime", ltDateTime },
                { "gtDateTime", gtDateTime },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            if (ltDateTime != "")
            {
                DateTime ltdt = DateTime.Parse(ltDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Lte(x => x.LogDate, ltdt);
            }

            if (gtDateTime != "")
            {
                DateTime gtdt = DateTime.Parse(gtDateTime);
                statFilter = statFilter & Builders<PlayStat>.Filter.Gte(x => x.LogDate, gtdt);
            }

            // Counted in Mongo: loading every play into memory took seconds and hundreds of MB on long histories.
            var genres = StatsQueries.TopCounts(StatsCollection, statFilter, "Genres", true, page, count);

            args.SendEvent("Top genres sent", 200, Program.mWebApi);
            return new ObjectResult(genres) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("recent-tracks")]
        public ObjectResult RecentTracks(string userId = "", string device = "", int page = 0, int count = 100, bool includeSkips = false, string before = "")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/recent-tracks", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "device", device },
                { "page", page },
                { "count", count },
                { "before", before }
            });

            // "before" (servers with "recent-before"): the plays logged before this moment, newest first. Unlike
            // page, a page far back costs the same as the first, since Mongo walks the index instead of skipping.
            DateTime? beforeUtc = null;
            if (!string.IsNullOrEmpty(before))
            {
                if (!DateTime.TryParse(before, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var b))
                {
                    args.SendEvent("Invalid before", 400, Program.mWebApi);
                    return new ObjectResult("Invalid before") { StatusCode = 400 };
                }
                beforeUtc = b;
            }

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            if (beforeUtc is DateTime bu) statFilter = statFilter & Builders<PlayStat>.Filter.Lt(x => x.LogDate, bu);
            // Skips only when asked, so older clients still see plays alone.
            statFilter = statFilter & (includeSkips
                ? Builders<PlayStat>.Filter.In(x => x.Type, new[] { "Play", "Skip" })
                : Builders<PlayStat>.Filter.Eq(x => x.Type, "Play"));
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            var proj = Builders<PlayStat>.Projection.Include(x => x.TrackId).Include(x => x.LogDate).Include(x => x.Device).Include(x => x.Type);
            var recentStats = StatsCollection.Find(statFilter)
                                             .Sort(Builders<PlayStat>.Sort.Descending(x=>x.LogDate))
                                             .Skip(beforeUtc == null ? page*count : 0)
                                             .Limit(count)
                                             .Project<PlayStat>(proj)
                                             .ToList();

            // A deleted track keeps its place in history, marked as removed.
            var removed = LibraryEditor.RemovedIds(recentStats.Select(s => s.TrackId).Distinct());
            var tracks = recentStats.Select(stat => new { stat.TrackId, stat.LogDate, Removed = removed.Contains(stat.TrackId), stat.Device, stat.Type });

            args.SendEvent("Recent tracks sent", 200, Program.mWebApi);
            return new ObjectResult(tracks) { StatusCode = 200 };
        }

        /// <summary>
        /// The caller's whole play log in compact columns, oldest first, so a client can chart hundreds of thousands
        /// of plays from one small answer. after (unix seconds) sends only plays logged after it.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("timeline")]
        public ObjectResult Timeline(long? after = null)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/timeline", curId, new Dictionary<string, object>()
            {
                { "after", after }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var StatsCollection = mongoClient.GetDatabase("Melon").GetCollection<PlayStat>("Stats");
            var result = StatsQueries.Timeline(StatsCollection, curId, after);

            args.SendEvent("Timeline sent", 200, Program.mWebApi);
            return new ObjectResult(result) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("recent-albums")]
        public ObjectResult RecentAlbums(string userId = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/recent-albums", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "device", device },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            var recentStats = StatsCollection.Find(statFilter)
                                             .Sort(Builders<PlayStat>.Sort.Descending(x => x.LogDate))
                                             .Skip(page * count)
                                             .Limit(count)
                                             .ToList();

            var albums = recentStats.Select(stat => new { stat.AlbumId, stat.LogDate });

            args.SendEvent("Recent albums sent", 200, Program.mWebApi);
            return new ObjectResult(albums) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("recent-artists")]
        public ObjectResult RecentArtists(string userId = "", string device = "", int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/recent-artists", curId, new Dictionary<string, object>()
            {
                { "userId", userId },
                { "device", device },
                { "page", page },
                { "count", count }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var StatsCollection = mongoDatabase.GetCollection<PlayStat>("Stats");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            userId = userId == "" ? curId : userId;

            var uFilter = Builders<User>.Filter.Eq(x => x._id, userId);
            var user = UsersCollection.Find(uFilter).FirstOrDefault();

            var statFilter = Builders<PlayStat>.Filter.Regex(x => x.Device, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(device ?? ""), "i"));
            statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.Type, "Play");
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }

            if (userId != curId)
            {
                if (!user.PublicStats)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }
            else
            {
                statFilter = statFilter & Builders<PlayStat>.Filter.Eq(x => x.UserId, userId);
            }

            var recentStats = StatsCollection.Find(statFilter)
                                             .Sort(Builders<PlayStat>.Sort.Descending(x => x.LogDate))
                                             .Skip(page * count)
                                             .Limit(count)
                                             .ToList();

            var albums = recentStats.Select(stat => new { stat.ArtistIds, stat.LogDate });

            args.SendEvent("Recent artists sent", 200, Program.mWebApi);
            return new ObjectResult(albums) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("rate-track")]
        public ObjectResult RateTrack(string id, long rating)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/rate-track", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "rating", rating }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            // Get track
            Track track = null;
            var tFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
            track = TCollection.Find(tFilter).FirstOrDefault();

            if (track == null)
            {
                args.SendEvent("Track Not Found", 404, Program.mWebApi);
                return new ObjectResult("Track Not Found") { StatusCode = 404 };
            }

            // Update track
            if (track.Ratings == null)
            {
                track.Ratings = new List<UserStat>() { new UserStat() { UserId = curId, Value = rating } };
            }
            else
            {
                var curRating = track.Ratings.Where(x => x.UserId == curId).FirstOrDefault();
                if (curRating != null)
                {
                    track.Ratings[track.Ratings.IndexOf(curRating)].Value = rating;
                }
                else
                {
                    track.Ratings.Add(new UserStat() { UserId = curId, Value = rating });
                }
            }

            TCollection.ReplaceOne(tFilter, track);

            args.SendEvent("Track Rated", 200, Program.mWebApi);
            return new ObjectResult("Track Rated") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("rate-album")]
        public ObjectResult RateAlbum(string id, long rating)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/rate-album", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "rating", rating }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ACollection = mongoDatabase.GetCollection<Album>("Albums");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            // Get Album
            Album album = null;
            var aFilter = Builders<Album>.Filter.Eq(x => x._id, id);
            album = ACollection.Find(aFilter).FirstOrDefault();

            if (album == null)
            {
                args.SendEvent("Album Not Found", 404, Program.mWebApi);
                return new ObjectResult("Album Not Found") { StatusCode = 404 };
            }

            // Update Album
            if (album.Ratings == null)
            {
                album.Ratings = new List<UserStat>() { new UserStat() { UserId = curId, Value = rating } };
            }
            else
            {
                var curRating = album.Ratings.Where(x => x.UserId == curId).FirstOrDefault();
                if (curRating != null)
                {
                    album.Ratings[album.Ratings.IndexOf(curRating)].Value = rating;
                }
                else
                {
                    album.Ratings.Add(new UserStat() { UserId = curId, Value = rating });
                }
            }

            ACollection.ReplaceOne(aFilter, album);

            args.SendEvent("Album Rated", 200, Program.mWebApi);
            return new ObjectResult("Album Rated") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("rate-artist")]
        public ObjectResult RateArtist(string id, long rating)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stats/rate-artist", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "rating", rating }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ACollection = mongoDatabase.GetCollection<Artist>("Artists");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            // Get Artist
            Artist artist = null;
            var aFilter = Builders<Artist>.Filter.Eq(x => x._id, id);
            artist = ACollection.Find(aFilter).FirstOrDefault();

            if (artist == null)
            {
                args.SendEvent("Artist Not Found", 404, Program.mWebApi);
                return new ObjectResult("Artist Not Found") { StatusCode = 404 };
            }

            // Update Artist
            if (artist.Ratings == null)
            {
                artist.Ratings = new List<UserStat>() { new UserStat() { UserId = curId, Value = rating } };
            }
            else
            {
                var curRating = artist.Ratings.Where(x => x.UserId == curId).FirstOrDefault();
                if (curRating != null)
                {
                    artist.Ratings[artist.Ratings.IndexOf(curRating)].Value = rating;
                }
                else
                {
                    artist.Ratings.Add(new UserStat() { UserId = curId, Value = rating });
                }
            }

            ACollection.ReplaceOne(aFilter, artist);

            args.SendEvent("Artist Rated", 200, Program.mWebApi);
            return new ObjectResult("Artist Rated") { StatusCode = 200 };
        }
    }
}
