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
    /// Everything here is per user. See docs/api/Discover.html.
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

            // Plays from earlier years on this month/day, most played first. Play times are real moments, so each
            // year's day runs from the server's local midnight to the next: one indexed LogDate range per year, from the
            // first play's year, instead of reading every play's month and day.
            var statsColl = db.GetCollection<BsonDocument>("Stats");
            var firstPlay = statsColl.Find(new BsonDocument("UserId", curId)).Sort(new BsonDocument("LogDate", 1))
                                     .Project(new BsonDocument { { "_id", 0 }, { "LogDate", 1 } }).Limit(1).FirstOrDefault();
            var ranges = new BsonArray();
            if (firstPlay != null && firstPlay.TryGetValue("LogDate", out var fl) && fl.IsValidDateTime)
            {
                for (int y = fl.ToUniversalTime().ToLocalTime().Year; y < day.Year; y++)
                {
                    if (day.Month == 2 && day.Day == 29 && !DateTime.IsLeapYear(y)) continue;
                    var start = StatsQueries.LocalMidnightUtc(y, day.Month, day.Day, TimeZoneInfo.Local);
                    var next = new DateTime(y, day.Month, day.Day).AddDays(1);
                    var end = StatsQueries.LocalMidnightUtc(next.Year, next.Month, next.Day, TimeZoneInfo.Local);
                    ranges.Add(new BsonDocument("LogDate", new BsonDocument { { "$gte", start }, { "$lt", end } }));
                }
            }

            Random rng = new Random();
            var trackIds = new List<string>();
            if (ranges.Count > 0)
            {
                var counts = statsColl.Aggregate()
                    .Match(new BsonDocument
                    {
                        { "UserId", curId }, { "$or", ranges },
                        { "TrackId", new BsonDocument { { "$type", "string" }, { "$ne", "" } } }
                    })
                    .Group(new BsonDocument { { "_id", "$TrackId" }, { "n", new BsonDocument("$sum", 1) } })
                    .ToList();
                trackIds = counts.OrderByDescending(g => g["n"].ToInt32()).ThenBy(_ => rng.Next())
                                 .Take(count).Select(g => g["_id"].AsString).ToList();
            }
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

        /// <summary>
        /// Songs this user has drifted away from ("rediscovery"): played this past year but quiet lately, or all-time
        /// favorites not heard in a year. Weighted by plays and how long it's been; the pick holds for the day.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("rediscovery")]
        public ObjectResult DiscoverRediscovery(int count = 50)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/discover/rediscovery", curId, new Dictionary<string, object>()
            {
                { "count", count }
            });

            var db = Db();
            var ordered = count > 0 ? StatsQueries.Rediscovery(db, curId, count) : new List<string>();
            var links = new List<DbLink>();
            var tracksColl = db.GetCollection<BsonDocument>("Tracks");
            // Songs no longer in the library are skipped, a few batches at a time until there are enough.
            foreach (var chunk in ordered.Chunk(Math.Max(count, 50)))
            {
                var found = tracksColl.Find(new BsonDocument("_id", new BsonDocument("$in", Ids(chunk))))
                                      .Project(new BsonDocument { { "_id", 1 }, { "Name", 1 } }).ToList()
                                      .ToDictionary(x => x["_id"].AsString);
                foreach (var id in chunk)
                {
                    if (found.TryGetValue(id, out var d)) links.Add(Link(d));
                    if (links.Count >= count) break;
                }
                if (links.Count >= count) break;
            }

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(links) { StatusCode = 200 };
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
            // Counted in Mongo rather than loading every play.
            var statsColl = db.GetCollection<BsonDocument>("Stats");
            List<string> Top(string field, bool unwind, int n)
            {
                var agg = statsColl.Aggregate(new AggregateOptions { AllowDiskUse = true })
                                   .Match(new BsonDocument("UserId", curId))
                                   .Project(new BsonDocument { { "_id", 0 }, { "k", "$" + field } });
                if (unwind) agg = agg.Unwind("k");
                return agg.Match(new BsonDocument("k", new BsonDocument { { "$type", "string" }, { "$ne", "" } }))
                          .Group(new BsonDocument { { "_id", "$k" }, { "n", new BsonDocument("$sum", 1) } })
                          .Sort(new BsonDocument { { "n", -1 }, { "_id", 1 } })
                          .Limit(n).ToList()
                          .Select(d => d["_id"].AsString).ToList();
            }
            var topAlbums = Top("AlbumId", false, 25);
            var topArtists = Top("ArtistIds", true, 15);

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
