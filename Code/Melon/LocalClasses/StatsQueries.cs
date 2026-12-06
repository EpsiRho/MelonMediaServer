using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses;

/// <summary>
/// Stats work done inside Mongo instead of loading the play log into memory. With hundreds of thousands of plays,
/// Find().ToList() plus LINQ took seconds and hundreds of MB per request; these aggregations stream next to nothing.
/// Only $toLong / $divide / $floor are used for date math (not $dateTrunc), so Mongo 4.x servers work too.
/// </summary>
public static class StatsQueries
{
    private static readonly AggregateOptions DiskOk = new() { AllowDiskUse = true };

    /// <summary>
    /// How often each value of <paramref name="field"/> appears in the plays matching <paramref name="filter"/>, most
    /// first (ties by id), one page. <paramref name="unwind"/> counts each entry of a list field (ArtistIds, Genres).
    /// Null keys are left out. Same shape the top-* endpoints always sent.
    /// </summary>
    public static Dictionary<string, int> TopCounts(IMongoCollection<PlayStat> stats, FilterDefinition<PlayStat> filter,
        string field, bool unwind, int page, int count)
    {
        var outp = new Dictionary<string, int>();
        if (count <= 0) return outp;
        var agg = stats.Aggregate(DiskOk).Match(filter)
                       .Project<BsonDocument>(new BsonDocument { { "_id", 0 }, { "k", "$" + field } });
        if (unwind) agg = agg.Unwind("k");
        var rows = agg.Match(new BsonDocument("k", new BsonDocument("$type", "string")))
                      .Group(new BsonDocument { { "_id", "$k" }, { "n", new BsonDocument("$sum", 1) } })
                      .Sort(new BsonDocument { { "n", -1 }, { "_id", 1 } })
                      .Skip(Math.Max(page, 0) * count)
                      .Limit(count)
                      .ToList();
        foreach (var r in rows) outp[r["_id"].AsString] = r["n"].ToInt32();
        return outp;
    }

    /// <summary>The sum of Duration (stored as a string) over the matching plays; unreadable values count as 0.</summary>
    public static double TotalDuration(IMongoCollection<PlayStat> stats, FilterDefinition<PlayStat> filter)
    {
        var row = stats.Aggregate(DiskOk).Match(filter)
                       .Group(new BsonDocument
                       {
                           { "_id", BsonNull.Value },
                           { "total", new BsonDocument("$sum", new BsonDocument("$convert", new BsonDocument
                               {
                                   { "input", "$Duration" }, { "to", "double" }, { "onError", 0.0 }, { "onNull", 0.0 }
                               })) }
                       })
                       .FirstOrDefault();
        return row == null ? 0 : row["total"].ToDouble();
    }

    /// <summary>The play log as parallel columns, oldest first (api/stats/timeline, flag "stats-timeline").</summary>
    public sealed class TimelineResult
    {
        /// <summary>Each song once, in the order first played.</summary>
        public List<string> ids { get; set; } = new();
        /// <summary>Per play: index into ids.</summary>
        public List<int> t { get; set; } = new();
        /// <summary>Per play: seconds since the play before. The first is unix seconds, or seconds since after.</summary>
        public List<long> gap { get; set; } = new();
        /// <summary>Per play: the song's length in whole seconds (0 if unknown).</summary>
        public List<int> sec { get; set; } = new();
    }

    /// <summary>A user's plays (Type Play), oldest first, after <paramref name="after"/> (unix seconds) when given.</summary>
    public static TimelineResult Timeline(IMongoCollection<PlayStat> stats, string userId, long? after)
    {
        var f = Builders<PlayStat>.Filter;
        var filter = f.Eq(x => x.UserId, userId) & f.Eq(x => x.Type, "Play");
        if (after is long a) filter &= f.Gt(x => x.LogDate, DateTimeOffset.FromUnixTimeSeconds(a).UtcDateTime);
        var proj = Builders<PlayStat>.Projection.Include(x => x.TrackId).Include(x => x.LogDate).Include(x => x.Duration).Exclude(x => x._id);

        var outp = new TimelineResult();
        var index = new Dictionary<string, int>();
        long prev = after ?? 0;
        var cursor = stats.Find(filter, new FindOptions { BatchSize = 5000 })
                          .Sort(Builders<PlayStat>.Sort.Ascending(x => x.LogDate))
                          .Project<BsonDocument>(proj)
                          .ToEnumerable();
        foreach (var d in cursor)
        {
            if (!d.TryGetValue("LogDate", out var ld) || !ld.IsValidDateTime) continue;
            var id = d.GetValue("TrackId", "").IsString ? d["TrackId"].AsString : "";
            if (!index.TryGetValue(id, out var i))
            {
                i = outp.ids.Count;
                index[id] = i;
                outp.ids.Add(id);
            }
            var at = new DateTimeOffset(ld.ToUniversalTime()).ToUnixTimeSeconds();
            outp.t.Add(i);
            outp.gap.Add(at - prev);
            prev = at;
            // Duration is the song's length in milliseconds, kept as a string.
            var ms = d.GetValue("Duration", "").IsString && double.TryParse(d["Duration"].AsString,
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
            outp.sec.Add(ms > 0 ? (int)Math.Round(ms / 1000) : 0);
        }
        return outp;
    }

    /// <summary>
    /// Songs the user has drifted away from (api/discover/rediscovery, flag "rediscovery"): played over the last
    /// 371 days but quiet for a while, plus all-time favorites not heard in that window. Shuffled with weights,
    /// seeded by the server's local day so the pick holds still for the day. Track ids, best first.
    /// </summary>
    public static List<string> Rediscovery(IMongoDatabase db, string userId, int count)
    {
        var now = DateTime.UtcNow;
        var since = now.AddDays(-371);
        var rows = db.GetCollection<BsonDocument>("Stats").Aggregate(DiskOk)
            .Match(new BsonDocument
            {
                { "UserId", userId }, { "Type", "Play" },
                { "LogDate", new BsonDocument("$gte", since) },
                { "TrackId", new BsonDocument { { "$type", "string" }, { "$ne", "" } } }
            })
            .Group(new BsonDocument
            {
                { "_id", "$TrackId" },
                { "plays", new BsonDocument("$sum", 1) },
                { "last", new BsonDocument("$max", "$LogDate") },
                { "days", new BsonDocument("$addToSet", new BsonDocument("$floor", new BsonDocument("$divide",
                    new BsonArray { new BsonDocument("$toLong", "$LogDate"), 86400000 }))) }
            })
            .Project(new BsonDocument { { "plays", 1 }, { "last", 1 }, { "days", new BsonDocument("$size", "$days") } })
            .ToList();

        var recent = rows.Select(r => (
                Id: r["_id"].AsString,
                Plays: r["plays"].ToInt32(),
                Days: r["days"].ToInt32(),
                Quiet: (now - r["last"].ToUniversalTime()).TotalDays))
            .ToList();
        var inWindow = recent.Select(r => r.Id).ToHashSet();

        // All-time favorites by this user's play count (Tracks.PlayCounts), skipping songs heard in the window.
        List<(string Id, long Plays)> Favorites(int minPlays) => db.GetCollection<BsonDocument>("Tracks").Aggregate(DiskOk)
            .Match(new BsonDocument("PlayCounts", new BsonDocument("$elemMatch", new BsonDocument
            {
                { "UserId", userId }, { "Value", new BsonDocument("$gte", minPlays) }
            })))
            .Project(new BsonDocument
            {
                { "_id", 1 },
                { "v", new BsonDocument("$max", new BsonDocument("$map", new BsonDocument
                    {
                        { "input", new BsonDocument("$filter", new BsonDocument
                            {
                                { "input", "$PlayCounts" }, { "as", "p" },
                                { "cond", new BsonDocument("$eq", new BsonArray { "$$p.UserId", userId }) }
                            }) },
                        { "as", "p" }, { "in", "$$p.Value" }
                    })) }
            })
            .Sort(new BsonDocument { { "v", -1 }, { "_id", 1 } })
            .Limit(500)
            .ToList()
            .Where(d => d["_id"].IsString && !inWindow.Contains(d["_id"].AsString))
            .Select(d => (d["_id"].AsString, d["v"].IsNumeric ? d["v"].ToInt64() : 0L))
            .ToList();

        List<(string Id, double Weight)> Candidates(int quietDays, int minPlays)
        {
            var pool = recent
                .Where(r => r.Quiet >= quietDays && (r.Days >= 2 || r.Plays >= minPlays))
                .Select(r => (r.Id, Weight: Math.Log2(r.Plays + 1) * Math.Min(1.5, 0.5 + r.Quiet / 90)))
                .ToList();
            pool.AddRange(Favorites(minPlays).Select(x => (x.Id, Weight: Math.Log2(x.Plays + 1) * 1.5)));
            return pool;
        }

        var picks = Candidates(21, 3);
        if (picks.Count < count) picks = Candidates(14, 2);

        // Weighted shuffle (Efraimidis–Spirakis): key = rand^(1/weight), biggest keys first. Sorted by id first so
        // the same day's seed gives the same order.
        var rng = new Random(DateOnly.FromDateTime(DateTime.Now).DayNumber);
        return picks.Where(p => p.Weight > 0)
                    .OrderBy(p => p.Id, StringComparer.Ordinal)
                    .Select(p => (p.Id, Key: Math.Pow(Math.Max(rng.NextDouble(), 1e-9), 1 / p.Weight)))
                    .OrderByDescending(p => p.Key)
                    .Select(p => p.Id)
                    .ToList();
    }

    /// <summary>The UTC instant a local calendar day starts in <paramref name="zone"/>.</summary>
    public static DateTime LocalMidnightUtc(int year, int month, int day, TimeZoneInfo zone)
    {
        var d = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
        // Midnight can fall in a daylight-saving gap in a few zones: the day then starts an hour later.
        if (zone.IsInvalidTime(d)) d = d.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(d, zone);
    }

    /// <summary>
    /// Bin size (ms) for grouping plays by time so that every bin falls inside one local day of <paramref name="zone"/>:
    /// an hour when all its offsets are whole hours, else 15 minutes.
    /// </summary>
    public static long DayBinMs(TimeZoneInfo zone)
    {
        bool Whole(TimeSpan t) => t.Ticks % TimeSpan.TicksPerHour == 0;
        // Only rules from 1970 on: zone histories start with odd local-mean-time offsets no play can have.
        var whole = Whole(zone.BaseUtcOffset) && zone.GetAdjustmentRules()
            .Where(r => r.DateEnd.Year >= 1970)
            .All(r => Whole(zone.BaseUtcOffset + r.BaseUtcOffsetDelta) && Whole(zone.BaseUtcOffset + r.BaseUtcOffsetDelta + r.DaylightDelta));
        return whole ? 3_600_000L : 900_000L;
    }

    /// <summary>The time bins (bin number × binMs since the epoch) holding at least one play, and the first play.</summary>
    public static (List<long> bins, DateTime? first) PlayBins(IMongoDatabase db, string userId, long binMs)
    {
        var rows = db.GetCollection<BsonDocument>("Stats").Aggregate(DiskOk)
            .Match(new BsonDocument { { "UserId", userId }, { "Type", "Play" }, { "LogDate", new BsonDocument("$type", "date") } })
            .Group(new BsonDocument
            {
                { "_id", new BsonDocument("$floor", new BsonDocument("$divide", new BsonArray { new BsonDocument("$toLong", "$LogDate"), binMs })) },
                { "m", new BsonDocument("$min", "$LogDate") }
            })
            .ToList();
        DateTime? first = null;
        var bins = new List<long>(rows.Count);
        foreach (var r in rows)
        {
            bins.Add(r["_id"].ToInt64());
            var m = r["m"].ToUniversalTime();
            if (first == null || m < first) first = m;
        }
        return (bins, first);
    }
}
