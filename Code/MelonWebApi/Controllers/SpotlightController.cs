using Melon.LocalClasses;
using Melon.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    /// <summary>
    /// Extra discover endpoints for the Spotlight cards in clients: Era, Fresh (unheard), On This Day and Deep Cuts.
    /// Everything here is per user. See docs/spotlight-cards.md.
    /// </summary>
    [ApiController]
    [Route("api/discover")]
    public class SpotlightController : ControllerBase
    {
        private readonly ILogger<SpotlightController> _logger;

        public SpotlightController(ILogger<SpotlightController> logger)
        {
            _logger = logger;
        }

        private string CurrentUserId() => ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault() ?? "";

        private static IMongoDatabase Db() =>
            new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon");

        private static BsonArray Ids(IEnumerable<string> ids) => new BsonArray(ids);

        private static DbLink Link(BsonDocument d) => new DbLink()
        {
            _id = d["_id"].AsString,
            Name = d.GetValue("Name", "").IsString ? d["Name"].AsString : ""
        };

        // This user's value in a PlayCounts / Ratings style list, or 0.
        private static long UserValue(BsonDocument d, string field, string userId)
        {
            if (!d.TryGetValue(field, out var list) || !list.IsBsonArray) return 0;
            foreach (var s in list.AsBsonArray)
            {
                if (!s.IsBsonDocument) continue;
                var doc = s.AsBsonDocument;
                if (doc.GetValue("UserId", "").IsString && doc["UserId"].AsString == userId)
                    return doc.GetValue("Value", 0).ToInt64();
            }
            return 0;
        }

        // Matches documents whose `field` falls on day's month and day. With a timezone, Mongo reads the date in that zone.
        private static BsonDocument SameDayExpr(string field, DateTime day, string timezone = null)
        {
            BsonValue Part() => timezone == null
                ? (BsonValue)("$" + field)
                : new BsonDocument { { "date", "$" + field }, { "timezone", timezone } };
            return new BsonDocument("$expr", new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { new BsonDocument("$month", Part()), day.Month }),
                new BsonDocument("$eq", new BsonArray { new BsonDocument("$dayOfMonth", Part()), day.Day }),
            }));
        }

        // The server's timezone as an IANA id (what Mongo wants). Windows ids get converted; falls back to the current UTC offset.
        private static string ServerTimezone()
        {
            var tz = TimeZoneInfo.Local;
            if (tz.HasIanaId) return tz.Id;
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(tz.Id, out var iana)) return iana;
            var offset = tz.GetUtcOffset(DateTime.Now);
            return (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm");
        }

        private static IEnumerable<T> PageOf<T>(IEnumerable<T> items, int page, int count) =>
            items.Skip(Math.Max(page, 0) * count).Take(count);

        /// <summary>Random tracks released between two dates, lightly favoring ones this user has played or rated.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("era")]
        public ObjectResult DiscoverEra(string from, string to, [FromQuery] List<string> genres, [FromQuery] List<string> artists, int count = 50, int page = 0)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/discover/era", curId, new Dictionary<string, object>()
            {
                { "from", from },
                { "to", to },
                { "genres", genres },
                { "artists", artists },
                { "count", count },
                { "page", page }
            });

            if (!DateTime.TryParse(from, out var fromDate) || !DateTime.TryParse(to, out var toDate))
            {
                args.SendEvent("Invalid date range", 400, Program.mWebApi);
                return new ObjectResult("Invalid date range") { StatusCode = 400 };
            }
            if (toDate < fromDate) (fromDate, toDate) = (toDate, fromDate);

            var filter = new BsonDocument("ReleaseDate", new BsonDocument { { "$gte", fromDate }, { "$lte", toDate.Date.AddDays(1).AddTicks(-1) } });
            genres = genres?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
            artists = artists?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
            if (genres.Count > 0) filter.Add("TrackGenres", new BsonDocument("$in", Ids(genres)));
            if (artists.Count > 0) filter.Add("TrackArtists._id", new BsonDocument("$in", Ids(artists)));

            var projection = new BsonDocument { { "_id", 1 }, { "Name", 1 }, { "PlayCounts", 1 }, { "Ratings", 1 } };
            var tracks = Db().GetCollection<BsonDocument>("Tracks").Find(filter).Project(projection).ToList();

            Random rng = new Random();
            var ordered = tracks.OrderBy(t =>
            {
                double score = rng.NextDouble();
                if (UserValue(t, "PlayCounts", curId) > 0) score -= 0.15;
                if (UserValue(t, "Ratings", curId) > 0) score -= 0.15;
                return score;
            });

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(PageOf(ordered, page, count).Select(Link).ToList()) { StatusCode = 200 };
        }

        /// <summary>Tracks, albums or artists this user has never played, random order with newer additions slightly favored.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("unheard")]
        public ObjectResult DiscoverUnheard(string kind = "track", int count = 50, int page = 0)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/discover/unheard", curId, new Dictionary<string, object>()
            {
                { "kind", kind },
                { "count", count },
                { "page", page }
            });

            string collection = (kind ?? "").ToLowerInvariant() switch
            {
                "track" or "tracks" => "Tracks",
                "album" or "albums" => "Albums",
                "artist" or "artists" => "Artists",
                _ => null
            };
            if (collection == null)
            {
                args.SendEvent("Invalid kind", 400, Program.mWebApi);
                return new ObjectResult("kind must be track, album or artist") { StatusCode = 400 };
            }

            // No PlayCounts entry for this user with a value above 0.
            var filter = new BsonDocument("PlayCounts", new BsonDocument("$not", new BsonDocument("$elemMatch",
                new BsonDocument { { "UserId", curId }, { "Value", new BsonDocument("$gt", 0) } })));
            var projection = new BsonDocument { { "_id", 1 }, { "Name", 1 }, { "DateAdded", 1 } };
            var items = Db().GetCollection<BsonDocument>(collection).Find(filter).Project(projection).ToList();

            // Rank by date added (0 = newest, 1 = oldest) and give newer items up to a 0.25 head start.
            var byAdded = items.OrderByDescending(x => x.GetValue("DateAdded", BsonNull.Value).IsValidDateTime ? x["DateAdded"].ToUniversalTime() : DateTime.MinValue)
                               .Select(x => x["_id"].AsString).ToList();
            var rank = new Dictionary<string, double>();
            for (int i = 0; i < byAdded.Count; i++) rank[byAdded[i]] = byAdded.Count > 1 ? (double)i / (byAdded.Count - 1) : 0;

            Random rng = new Random();
            var ordered = items.OrderBy(x => rng.NextDouble() - 0.25 * (1 - rank[x["_id"].AsString]));

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(PageOf(ordered, page, count).Select(Link).ToList()) { StatusCode = 200 };
        }

        public class OnThisDayResult
        {
            public List<DbLink> played { get; set; }
            public List<DbLink> anniversaries { get; set; }
        }

        /// <summary>Tracks this user played on today's date in earlier years, and albums released on today's date.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("on-this-day")]
        public ObjectResult DiscoverOnThisDay(string date = null, int count = 50)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/discover/on-this-day", curId, new Dictionary<string, object>()
            {
                { "date", date },
                { "count", count }
            });

            // "Today" is the server's local date, so the card rolls over at the owner's midnight.
            DateTime day = DateTime.Now.Date;
            if (!string.IsNullOrEmpty(date) && !DateTime.TryParse(date, out day))
            {
                args.SendEvent("Invalid date", 400, Program.mWebApi);
                return new ObjectResult("Invalid date") { StatusCode = 400 };
            }
            var yearStart = new DateTime(day.Year, 1, 1, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();
            var db = Db();

            // Plays from earlier years on this month/day, most played first.
            // Play times are real moments, so they're read in the server's timezone.
            var statFilter = SameDayExpr("LogDate", day, ServerTimezone());
            statFilter.Add("UserId", curId);
            statFilter.Add("LogDate", new BsonDocument("$lt", yearStart));
            var plays = db.GetCollection<BsonDocument>("Stats").Find(statFilter).Project(new BsonDocument("TrackId", 1)).ToList();

            Random rng = new Random();
            var trackIds = plays.Where(x => x.GetValue("TrackId", "").IsString && x["TrackId"].AsString != "")
                                .GroupBy(x => x["TrackId"].AsString)
                                .OrderByDescending(g => g.Count()).ThenBy(_ => rng.Next())
                                .Take(count).Select(g => g.Key).ToList();
            var tracks = db.GetCollection<BsonDocument>("Tracks").Find(new BsonDocument("_id", new BsonDocument("$in", Ids(trackIds))))
                           .Project(new BsonDocument { { "_id", 1 }, { "Name", 1 } }).ToList()
                           .ToDictionary(x => x["_id"].AsString);
            var played = trackIds.Where(tracks.ContainsKey).Select(x => Link(tracks[x])).ToList();

            // Albums released on this month/day in an earlier year. Year 1 is skipped since it means "no date".
            // Release dates are plain calendar dates stored at midnight UTC, so they're matched as-is.
            var albumFilter = SameDayExpr("ReleaseDate", day);
            albumFilter.Add("ReleaseDate", new BsonDocument { { "$gt", new DateTime(2, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, { "$lt", yearStart } });
            var albums = db.GetCollection<BsonDocument>("Albums").Find(albumFilter).Project(new BsonDocument { { "_id", 1 }, { "Name", 1 } }).ToList();
            var anniversaries = albums.OrderBy(_ => rng.Next()).Take(count).Select(Link).ToList();

            args.SendEvent("Sent On This Day lists", 200, Program.mWebApi);
            return new ObjectResult(new OnThisDayResult() { played = played, anniversaries = anniversaries }) { StatusCode = 200 };
        }

        /// <summary>Unplayed or barely played tracks from the albums and artists this user plays most.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("deep-cuts")]
        public ObjectResult DiscoverDeepCuts(int count = 50, int page = 0, int maxPlays = 1)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/discover/deep-cuts", curId, new Dictionary<string, object>()
            {
                { "count", count },
                { "page", page },
                { "maxPlays", maxPlays }
            });

            var db = Db();
            var stats = db.GetCollection<BsonDocument>("Stats").Find(new BsonDocument("UserId", curId))
                          .Project(new BsonDocument { { "AlbumId", 1 }, { "ArtistIds", 1 } }).ToList();

            var topAlbums = stats.Where(x => x.GetValue("AlbumId", "").IsString && x["AlbumId"].AsString != "")
                                 .GroupBy(x => x["AlbumId"].AsString)
                                 .OrderByDescending(g => g.Count()).Take(25).Select(g => g.Key).ToList();
            var topArtists = stats.Where(x => x.GetValue("ArtistIds", BsonNull.Value).IsBsonArray)
                                  .SelectMany(x => x["ArtistIds"].AsBsonArray.Where(a => a.IsString && a.AsString != "").Select(a => a.AsString))
                                  .GroupBy(x => x)
                                  .OrderByDescending(g => g.Count()).Take(15).Select(g => g.Key).ToList();

            if (topAlbums.Count == 0 && topArtists.Count == 0)
            {
                args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
                return new ObjectResult(new List<DbLink>()) { StatusCode = 200 };
            }

            var filter = new BsonDocument
            {
                { "$or", new BsonArray
                    {
                        new BsonDocument("Album._id", new BsonDocument("$in", Ids(topAlbums))),
                        new BsonDocument("TrackArtists._id", new BsonDocument("$in", Ids(topArtists)))
                    }
                },
                { "PlayCounts", new BsonDocument("$not", new BsonDocument("$elemMatch",
                    new BsonDocument { { "UserId", curId }, { "Value", new BsonDocument("$gt", maxPlays) } })) }
            };
            var tracks = db.GetCollection<BsonDocument>("Tracks").Find(filter)
                           .Project(new BsonDocument { { "_id", 1 }, { "Name", 1 }, { "PlayCounts", 1 } }).ToList();

            // Never-played tracks come a bit earlier than ones played once.
            Random rng = new Random();
            var ordered = tracks.OrderBy(t => rng.NextDouble() + 0.3 * UserValue(t, "PlayCounts", curId));

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(PageOf(ordered, page, count).Select(Link).ToList()) { StatusCode = 200 };
        }
    }
}
