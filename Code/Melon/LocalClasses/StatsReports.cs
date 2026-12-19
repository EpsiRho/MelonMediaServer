using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses;

/// <summary>
/// Listening reports for any stretch of days ("stats-v2"), worked out here so clients don't have to download the
/// play log. Every day boundary is the listener's own midnight: clients pass their time zone.
/// </summary>
public static partial class StatsReports
{
    // MARK: shapes sent to clients

    /// <summary>Totals for one period.</summary>
    public sealed record Totals(double Minutes, int Plays, int Skips, int Tracks, int Albums, int Artists, int Genres, int ActiveDays);

    /// <summary>One local day. Date is yyyy-MM-dd; TopTrackId is the song played most that day ("" if none).</summary>
    public sealed record DayRow(string Date, double Minutes, int Plays, int Skips, string TopTrackId);

    /// <summary>A song, album, artist or genre in a ranking. PrevRank is its place in the period before (null: unranked there).</summary>
    public sealed record Ranked(string Id, string Name, string Subtitle, int Plays, double Minutes, int Rank, int? PrevRank);

    /// <summary>A 3-hour slot of the day; slot 0 starts at 6 AM, slot 7 at 3 AM.</summary>
    public sealed record SlotTop(int Slot, string Label, double Minutes, int Plays, Ranked? Track, Ranked? Album, Ranked? Artist, Ranked? Genre);

    /// <summary>The number one song, album or artist with a little story: first play and biggest day this period.</summary>
    public sealed record NumberOne(string Kind, Ranked Item, string FirstPlay, string BestDay, int BestDayPlays);

    public sealed record Streaks(int Current, int Longest, int LongestInPeriod, string? LongestStart, string? LongestEnd);
    public sealed record DecadeShare(int Decade, double Share, int Plays);
    public sealed record GenreSeries(string Genre, double[] Values, int PeakBucket);
    /// <summary>Genre plays per bucket; Buckets are each bucket's first day.</summary>
    public sealed record GenreRiver(int BucketDays, string[] Buckets, GenreSeries[] Series);
    /// <summary>One entry in a chart race: its rank (null = outside the top 10) and plays so far at each step.</summary>
    public sealed record RaceItem(string Id, string Name, string Subtitle, int?[] Ranks, int[] Plays);
    /// <summary>Chart races. Steps are the last day each step counts up to.</summary>
    public sealed record Race(string[] Steps, RaceItem[] Tracks, RaceItem[] Albums, RaceItem[] Artists);
    public sealed record SeasonTop(string Season, int Year, string Start, double Minutes, Ranked? Track, Ranked? Album, Ranked? Artist);
    public sealed record DeviceShare(string Device, double Minutes, int Plays);
    /// <summary>Plays with an Audio Lab effect on, by effect ("slowed-reverb", "vocal-split", ...).</summary>
    public sealed record EffectShare(string Effect, double Minutes, int Plays);
    public sealed record SkipRow(string Id, string Name, string Subtitle, int Plays, int Skips);

    /// <summary>Days in a row a song was played. Active when it reaches the period's last day (or the day before).</summary>
    public sealed record SongStreak(string Id, string Name, string Subtitle, int Days, string Start, string End, bool Active);

    public sealed record PeriodReport(
        string Start, string End, string PrevStart, string PrevEnd, int Days, string TimeZone, bool HasPrev, string? FirstPlayEver,
        Totals Current, Totals Previous,
        DayRow[] Daily, double[] PrevDailyMinutes, double[] Hours, double[] Weekdays, SlotTop[] Slots,
        Ranked[] TopTracks, Ranked[] TopAlbums, Ranked[] TopArtists, Ranked[] TopGenres, NumberOne[] NumberOnes,
        Streaks Streaks, DecadeShare[] Decades, double? AverageYear, GenreRiver Genres, Race Race, SeasonTop[] Seasons,
        DeviceShare[] Devices, SkipRow[] NeverSkipped, SkipRow[] MostSkipped, SongStreak[] SongStreaks,
        EffectShare[] Effects);

    // MARK: period

    /// <summary>
    /// A stretch of local days, StartDay to EndDay inclusive, and the stretch of the same length right before it.
    /// </summary>
    public sealed class Span
    {
        public DateTime StartDay { get; }
        public DateTime EndDay { get; }
        public int Days { get; }
        public DateTime PrevStartDay => StartDay.AddDays(-Days);
        public DateTime PrevEndDay => StartDay.AddDays(-1);
        public TimeZoneInfo Zone { get; }
        public string ZoneName { get; }

        public Span(DateTime startDay, DateTime endDay, TimeZoneInfo zone, string zoneName)
        {
            StartDay = startDay.Date; EndDay = endDay.Date; Zone = zone; ZoneName = zoneName;
            Days = (int)(EndDay - StartDay).TotalDays + 1;
        }

        /// <summary>The instant a local day starts.</summary>
        public DateTime Utc(DateTime localDay)
        {
            var d = DateTime.SpecifyKind(localDay.Date, DateTimeKind.Unspecified);
            // Midnight can fall in a daylight-saving gap in a few zones: the day then starts an hour later.
            if (Zone.IsInvalidTime(d)) d = d.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(d, Zone);
        }
        public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);
        public DateTime StartUtc => Utc(StartDay);
        public DateTime EndUtc => Utc(EndDay.AddDays(1));
        public DateTime PrevStartUtc => Utc(PrevStartDay);
    }

    /// <summary>
    /// The listener's zone: an IANA or Windows id if this machine knows it, else a fixed offset in minutes east of
    /// UTC, else the server's own zone.
    /// </summary>
    public static (TimeZoneInfo zone, string name) Zone(string? id, int? offsetMinutes)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return (TimeZoneInfo.FindSystemTimeZoneById(id), id); } catch { }
        }
        if (offsetMinutes is int m && Math.Abs(m) <= 14 * 60)
        {
            var name = "UTC" + (m >= 0 ? "+" : "-") + TimeSpan.FromMinutes(Math.Abs(m)).ToString(@"hh\:mm");
            return (TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromMinutes(m), name, name), name);
        }
        return (TimeZoneInfo.Local, TimeZoneInfo.Local.Id);
    }

    public static string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool TryParseDay(string? s, out DateTime day) =>
        DateTime.TryParseExact(s ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // MARK: loading

    /// <summary>One row of the play log, with its local time.</summary>
    public sealed class Play
    {
        public string TrackId = "";
        public string AlbumId = "";
        public string[] ArtistIds = [];
        public string[] Genres = [];
        public double Ms;
        public bool Skip;
        public string Device = "";
        /// <summary>The Audio Lab effect it played with, "" for none.</summary>
        public string Effect = "";
        public DateTime Utc;
        public DateTime Local;
        public double Minutes => Skip ? 0 : (Ms > 0 ? Ms / 60000.0 : 3.5);
    }

    /// <summary>A track's facts the reports need.</summary>
    public sealed class TrackInfo
    {
        public string Id = "";
        public string Name = "";
        public string AlbumId = "";
        public string AlbumName = "";
        public string[] ArtistIds = [];
        public string ArtistName = "";
        public string[] Genres = [];
        public int Year;
        public int Position;
        public int Disc;
        public double Ms;
    }

    public sealed class AlbumInfo
    {
        public string Id = "";
        public string Name = "";
        public string ArtistName = "";
        public string[] ArtistIds = [];
        public string ReleaseType = "";
        public int TotalTracks;
    }

    internal static IMongoDatabase Db => new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon");

    static string Str(BsonDocument d, string k)
    {
        if (!d.TryGetValue(k, out var v) || v == null || v.IsBsonNull || v.IsBsonDocument || v.IsBsonArray) return "";
        return v.IsString ? v.AsString : v.ToString() ?? "";
    }
    static string[] Strs(BsonDocument d, string k) => d.TryGetValue(k, out var v) && v.IsBsonArray
        ? v.AsBsonArray.Where(x => x.IsString).Select(x => x.AsString).Where(x => x.Length > 0).ToArray() : [];
    static double Num(BsonDocument d, string k)
    {
        if (!d.TryGetValue(k, out var v)) return 0;
        if (v.IsNumeric) return v.ToDouble();
        return v.IsString && double.TryParse(v.AsString, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }
    static int Int(BsonDocument d, string k) => (int)Num(d, k);
    static BsonDocument? Doc(BsonDocument d, string k) => d.TryGetValue(k, out var v) && v.IsBsonDocument ? v.AsBsonDocument : null;
    static BsonDocument[] Docs(BsonDocument d, string k) => d.TryGetValue(k, out var v) && v.IsBsonArray
        ? v.AsBsonArray.Where(x => x.IsBsonDocument).Select(x => x.AsBsonDocument).ToArray() : [];

    /// <summary>A listener's plays and skips in [fromUtc, toUtc), oldest first.</summary>
    public static List<Play> LoadPlays(string userId, DateTime fromUtc, DateTime toUtc, Span span)
    {
        var f = Builders<BsonDocument>.Filter;
        var filter = f.Eq("UserId", userId) & f.Gte("LogDate", fromUtc) & f.Lt("LogDate", toUtc) & f.In("Type", new[] { "Play", "Skip" });
        var proj = Builders<BsonDocument>.Projection.Include("TrackId").Include("AlbumId").Include("ArtistIds").Include("Genres")
            .Include("Duration").Include("Type").Include("Device").Include("Effect").Include("LogDate");
        var list = new List<Play>();
        foreach (var d in Db.GetCollection<BsonDocument>("Stats").Find(filter).Project(proj).Sort(Builders<BsonDocument>.Sort.Ascending("LogDate")).ToEnumerable())
        {
            if (!d.TryGetValue("LogDate", out var ld) || !ld.IsValidDateTime) continue;
            var utc = ld.ToUniversalTime();
            list.Add(new Play
            {
                TrackId = Str(d, "TrackId"), AlbumId = Str(d, "AlbumId"), ArtistIds = Strs(d, "ArtistIds"),
                Genres = Strs(d, "Genres").Select(g => g.Trim()).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Ms = Num(d, "Duration"), Skip = Str(d, "Type") == "Skip", Device = Str(d, "Device"), Effect = Str(d, "Effect"), Utc = utc, Local = span.Local(utc)
            });
        }
        return list;
    }

    /// <summary>Every local day the listener played something, all time, and their first play.</summary>
    public static (HashSet<DateTime> days, DateTime? first) PlayDays(string userId, Span span)
    {
        // Grouped in Mongo into hour (or 15-minute) bins, each inside one local day, instead of reading every play.
        var binMs = StatsQueries.DayBinMs(span.Zone);
        var (bins, first) = StatsQueries.PlayBins(Db, userId, binMs);
        var days = new HashSet<DateTime>();
        foreach (var b in bins)
            days.Add(span.Local(DateTime.UnixEpoch.AddMilliseconds(b * binMs)).Date);
        return (days, first);
    }

    /// <summary>Track facts by id, a few hundred at a time.</summary>
    public static Dictionary<string, TrackInfo> LoadTracks(IEnumerable<string> ids)
    {
        var all = ids.Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
        var outp = new Dictionary<string, TrackInfo>();
        var proj = Builders<BsonDocument>.Projection.Include("Name").Include("Album").Include("TrackArtists").Include("TrackGenres")
            .Include("ReleaseDate").Include("Year").Include("Position").Include("Disc").Include("Duration");
        foreach (var chunk in all.Chunk(500))
        {
            var filter = Builders<BsonDocument>.Filter.In("_id", chunk);
            foreach (var d in Db.GetCollection<BsonDocument>("Tracks").Find(filter).Project(proj).ToEnumerable())
            {
                var album = Doc(d, "Album");
                var artists = Docs(d, "TrackArtists");
                var year = 0;
                if (d.TryGetValue("ReleaseDate", out var rd) && rd.IsValidDateTime) year = rd.ToUniversalTime().Year;
                if (year <= 1900)
                {
                    var y = Str(d, "Year");
                    year = y.Length >= 4 && int.TryParse(y[..4], out var yy) ? yy : 0;
                }
                var t = new TrackInfo
                {
                    Id = Str(d, "_id"), Name = Str(d, "Name"),
                    AlbumId = album == null ? "" : Str(album, "_id"), AlbumName = album == null ? "" : Str(album, "Name"),
                    ArtistIds = artists.Select(a => Str(a, "_id")).Where(a => a.Length > 0).ToArray(),
                    ArtistName = artists.Length > 0 ? Str(artists[0], "Name") : "",
                    Genres = Strs(d, "TrackGenres").Select(g => g.Trim()).Where(g => g.Length > 0).ToArray(),
                    Year = year > 1900 ? year : 0, Position = Int(d, "Position"), Disc = Int(d, "Disc"), Ms = Num(d, "Duration")
                };
                outp[t.Id] = t;
            }
        }
        return outp;
    }

    public static Dictionary<string, AlbumInfo> LoadAlbums(IEnumerable<string> ids)
    {
        var all = ids.Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
        var outp = new Dictionary<string, AlbumInfo>();
        var proj = Builders<BsonDocument>.Projection.Include("Name").Include("AlbumArtists").Include("ReleaseType").Include("TotalTracks");
        foreach (var chunk in all.Chunk(500))
        {
            foreach (var d in Db.GetCollection<BsonDocument>("Albums").Find(Builders<BsonDocument>.Filter.In("_id", chunk)).Project(proj).ToEnumerable())
            {
                var artists = Docs(d, "AlbumArtists");
                var a = new AlbumInfo
                {
                    Id = Str(d, "_id"), Name = Str(d, "Name"), ReleaseType = Str(d, "ReleaseType"), TotalTracks = Int(d, "TotalTracks"),
                    ArtistIds = artists.Select(x => Str(x, "_id")).Where(x => x.Length > 0).ToArray(),
                    ArtistName = artists.Length > 0 ? Str(artists[0], "Name") : ""
                };
                outp[a.Id] = a;
            }
        }
        return outp;
    }

    public static Dictionary<string, string> LoadArtistNames(IEnumerable<string> ids)
    {
        var all = ids.Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
        var outp = new Dictionary<string, string>();
        foreach (var chunk in all.Chunk(500))
        {
            foreach (var d in Db.GetCollection<BsonDocument>("Artists").Find(Builders<BsonDocument>.Filter.In("_id", chunk))
                         .Project(Builders<BsonDocument>.Projection.Include("Name")).ToEnumerable())
                outp[Str(d, "_id")] = Str(d, "Name");
        }
        return outp;
    }

    /// <summary>Fills a play's album, artists and genres from its track when the log row predates them.</summary>
    static void Backfill(IEnumerable<Play> plays, Dictionary<string, TrackInfo> tracks)
    {
        foreach (var p in plays)
        {
            if (!tracks.TryGetValue(p.TrackId, out var t)) continue;
            if (p.AlbumId.Length == 0) p.AlbumId = t.AlbumId;
            if (p.ArtistIds.Length == 0) p.ArtistIds = t.ArtistIds;
            if (p.Genres.Length == 0) p.Genres = t.Genres;
            if (p.Ms <= 0) p.Ms = t.Ms;
        }
        Forget(plays, tracks);
    }

    /// <summary>Leaves out songs, albums and artists that aren't on the server any more (deleted, or moved to a new
    /// id), so a stat never shows a bare id. The time listened still counts.</summary>
    static void Forget(IEnumerable<Play> plays, Dictionary<string, TrackInfo> tracks)
    {
        var list = plays as IList<Play> ?? plays.ToList();
        HashSet<string> Existing(string collection, IEnumerable<string> ids)
        {
            var have = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in ids.Where(x => x.Length > 0).Distinct().Chunk(500))
                foreach (var d in Db.GetCollection<BsonDocument>(collection).Find(Builders<BsonDocument>.Filter.In("_id", chunk))
                             .Project(Builders<BsonDocument>.Projection.Include("_id")).ToEnumerable())
                    have.Add(Str(d, "_id"));
            return have;
        }
        var albums = Existing("Albums", list.Select(p => p.AlbumId));
        var artists = Existing("Artists", list.SelectMany(p => p.ArtistIds));
        foreach (var p in list)
        {
            if (p.TrackId.Length > 0 && !tracks.ContainsKey(p.TrackId)) p.TrackId = "";
            if (p.AlbumId.Length > 0 && !albums.Contains(p.AlbumId)) p.AlbumId = "";
            if (p.ArtistIds.Any(a => !artists.Contains(a))) p.ArtistIds = p.ArtistIds.Where(artists.Contains).ToArray();
        }
    }

    // MARK: counting helpers

    sealed class Tally { public int Plays; public double Minutes; public int Skips; }

    enum Kind { Track, Album, Artist, Genre }

    static IEnumerable<string> Keys(Play p, Kind k) => k switch
    {
        Kind.Track => p.TrackId.Length > 0 ? new[] { p.TrackId } : [],
        Kind.Album => p.AlbumId.Length > 0 ? new[] { p.AlbumId } : [],
        Kind.Artist => p.ArtistIds,
        _ => p.Genres
    };

    static Dictionary<string, Tally> Count(IEnumerable<Play> plays, Kind k)
    {
        var d = new Dictionary<string, Tally>(k == Kind.Genre ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var p in plays)
            foreach (var key in Keys(p, k))
            {
                if (!d.TryGetValue(key, out var t)) d[key] = t = new Tally();
                if (p.Skip) t.Skips++; else { t.Plays++; t.Minutes += p.Minutes; }
            }
        return d;
    }

    static List<KeyValuePair<string, Tally>> Order(Dictionary<string, Tally> d) =>
        d.Where(kv => kv.Value.Plays > 0).OrderByDescending(kv => kv.Value.Plays).ThenByDescending(kv => kv.Value.Minutes)
         .ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();

    /// <summary>Names for ranked ids of each kind.</summary>
    internal sealed class Namer
    {
        public Dictionary<string, TrackInfo> Tracks = new();
        public Dictionary<string, AlbumInfo> Albums = new();
        public Dictionary<string, string> Artists = new();

        public (string name, string sub) Name(string id, int kind) => kind switch
        {
            0 => Tracks.TryGetValue(id, out var t) ? (t.Name, t.ArtistName) : (id, ""),
            1 => Albums.TryGetValue(id, out var a) ? (a.Name, a.ArtistName) : (id, ""),
            2 => (Artists.TryGetValue(id, out var n) ? n : id, ""),
            _ => (id, "")
        };
    }

    static Ranked Rank(KeyValuePair<string, Tally> kv, int rank, Dictionary<string, int>? prev, Namer names, Kind k)
    {
        var (name, sub) = names.Name(kv.Key, (int)k);
        int? pr = prev != null && prev.TryGetValue(kv.Key, out var r) ? r : null;
        return new Ranked(kv.Key, name, sub, kv.Value.Plays, Math.Round(kv.Value.Minutes, 1), rank, pr);
    }

    static Dictionary<string, int> RankMap(Dictionary<string, Tally> d)
    {
        var map = new Dictionary<string, int>(d.Comparer);
        var i = 0;
        foreach (var kv in Order(d)) map[kv.Key] = ++i;
        return map;
    }

    static Totals TotalsOf(List<Play> plays)
    {
        var played = plays.Where(p => !p.Skip).ToList();
        return new Totals(
            Math.Round(played.Sum(p => p.Minutes), 1), played.Count, plays.Count - played.Count,
            played.Select(p => p.TrackId).Where(x => x.Length > 0).Distinct().Count(),
            played.Select(p => p.AlbumId).Where(x => x.Length > 0).Distinct().Count(),
            played.SelectMany(p => p.ArtistIds).Distinct().Count(),
            played.SelectMany(p => p.Genres).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            played.Select(p => p.Local.Date).Distinct().Count());
    }

    /// <summary>Slot 0 starts at 6 AM; each slot is 3 hours.</summary>
    public static int Slot(DateTime local) => ((local.Hour - 6 + 24) % 24) / 3;
    public static readonly string[] SlotLabels = ["6 AM", "9 AM", "12 PM", "3 PM", "6 PM", "9 PM", "12 AM", "3 AM"];

    static (string season, int year) SeasonOf(DateTime d) => d.Month switch
    {
        12 => ("Winter", d.Year + 1),
        1 or 2 => ("Winter", d.Year),
        >= 3 and <= 5 => ("Spring", d.Year),
        >= 6 and <= 8 => ("Summer", d.Year),
        _ => ("Fall", d.Year)
    };

    // MARK: the report

    /// <summary>Everything the Stats Deck shows for a period and the one before it.</summary>
    public static PeriodReport Period(string userId, Span span)
    {
        var all = LoadPlays(userId, span.PrevStartUtc, span.EndUtc, span);
        var startUtc = span.StartUtc;
        var cur = all.Where(p => p.Utc >= startUtc).ToList();
        var prev = all.Where(p => p.Utc < startUtc).ToList();

        var names = new Namer { Tracks = LoadTracks(all.Select(p => p.TrackId)) };
        Backfill(all, names.Tracks);
        var played = cur.Where(p => !p.Skip).ToList();

        // Daily, hourly, weekday and slot buckets.
        var daily = new DayRow[span.Days];
        var dMin = new double[span.Days]; var dPlays = new int[span.Days]; var dSkips = new int[span.Days];
        var prevDaily = new double[span.Days];
        var hours = new double[24]; var week = new double[7];
        var slotMin = new double[8]; var slotPlays = new int[8];
        foreach (var p in cur)
        {
            var i = (int)(p.Local.Date - span.StartDay).TotalDays;
            if (i < 0 || i >= span.Days) continue;
            if (p.Skip) { dSkips[i]++; continue; }
            dMin[i] += p.Minutes; dPlays[i]++;
            hours[p.Local.Hour] += p.Minutes;
            week[((int)p.Local.DayOfWeek + 6) % 7] += p.Minutes;
            slotMin[Slot(p.Local)] += p.Minutes; slotPlays[Slot(p.Local)]++;
        }
        foreach (var p in prev.Where(p => !p.Skip))
        {
            var i = (int)(p.Local.Date - span.PrevStartDay).TotalDays;
            if (i >= 0 && i < span.Days) prevDaily[i] += p.Minutes;
        }
        var dayTop = new string[span.Days];
        foreach (var g in cur.Where(p => !p.Skip && p.TrackId.Length > 0).GroupBy(p => (int)(p.Local.Date - span.StartDay).TotalDays))
            if (g.Key >= 0 && g.Key < span.Days)
                dayTop[g.Key] = g.GroupBy(p => p.TrackId).OrderByDescending(t => t.Count()).ThenBy(t => t.Key, StringComparer.Ordinal).First().Key;
        for (var i = 0; i < span.Days; i++) daily[i] = new DayRow(Day(span.StartDay.AddDays(i)), Math.Round(dMin[i], 1), dPlays[i], dSkips[i], dayTop[i] ?? "");

        // Rankings, this period vs the last.
        var kinds = new[] { Kind.Track, Kind.Album, Kind.Artist, Kind.Genre };
        var curCounts = kinds.ToDictionary(k => k, k => Count(cur, k));
        var prevRanks = kinds.ToDictionary(k => k, k => RankMap(Count(prev, k)));
        var ordered = kinds.ToDictionary(k => k, k => Order(curCounts[k]));

        // Slot tops and season tops pick from the same rankings, so their ids need names too.
        var slotCounts = Enumerable.Range(0, 8).Select(s => kinds.ToDictionary(k => k, k => Order(Count(played.Where(p => Slot(p.Local) == s), k)))).ToArray();
        var seasons = played.GroupBy(p => SeasonOf(p.Local.Date)).OrderBy(g => g.Key.Item2).ThenBy(g => g.Min(p => p.Local)).ToList();
        var seasonCounts = seasons.Select(g => kinds.Take(3).ToDictionary(k => k, k => Order(Count(g, k)))).ToList();
        var race = RaceSteps(played, span);

        var albumIds = ordered[Kind.Album].Take(50).Select(kv => kv.Key)
            .Concat(slotCounts.SelectMany(s => s[Kind.Album].Take(1).Select(kv => kv.Key)))
            .Concat(seasonCounts.SelectMany(s => s[Kind.Album].Take(1).Select(kv => kv.Key)))
            .Concat(race.albums);
        var artistIds = ordered[Kind.Artist].Take(50).Select(kv => kv.Key)
            .Concat(slotCounts.SelectMany(s => s[Kind.Artist].Take(1).Select(kv => kv.Key)))
            .Concat(seasonCounts.SelectMany(s => s[Kind.Artist].Take(1).Select(kv => kv.Key)))
            .Concat(race.artists);
        names.Albums = LoadAlbums(albumIds);
        names.Artists = LoadArtistNames(artistIds);

        Ranked[] Top(Kind k, int n) => ordered[k].Take(n).Select((kv, i) => Rank(kv, i + 1, prevRanks[k], names, k)).ToArray();
        Ranked? First(List<KeyValuePair<string, Tally>> list, Kind k) => list.Count == 0 ? null : Rank(list[0], 1, null, names, k);

        var slots = Enumerable.Range(0, 8).Select(s => new SlotTop(s, SlotLabels[s], Math.Round(slotMin[s], 1), slotPlays[s],
            First(slotCounts[s][Kind.Track], Kind.Track), First(slotCounts[s][Kind.Album], Kind.Album),
            First(slotCounts[s][Kind.Artist], Kind.Artist), First(slotCounts[s][Kind.Genre], Kind.Genre))).ToArray();

        // Number ones, with their first play and biggest day.
        var ones = new List<NumberOne>();
        foreach (var k in new[] { Kind.Track, Kind.Album, Kind.Artist })
        {
            if (ordered[k].Count == 0) continue;
            var id = ordered[k][0].Key;
            var mine = played.Where(p => Keys(p, k).Contains(id)).ToList();
            var best = mine.GroupBy(p => p.Local.Date).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First();
            ones.Add(new NumberOne(k.ToString().ToLowerInvariant(), Rank(ordered[k][0], 1, prevRanks[k], names, k),
                Day(mine.Min(p => p.Local)), Day(best.Key), best.Count()));
        }

        // Streaks from every day ever played.
        var (playDays, firstEver) = PlayDays(userId, span);
        var streaks = StreaksOf(playDays, span);

        // Music's age.
        var years = played.Select(p => names.Tracks.TryGetValue(p.TrackId, out var t) ? t.Year : 0).Where(y => y > 1900).ToList();
        var decades = years.GroupBy(y => y / 10 * 10).OrderBy(g => g.Key)
            .Select(g => new DecadeShare(g.Key, Math.Round((double)g.Count() / years.Count, 4), g.Count())).ToArray();
        double? avgYear = years.Count == 0 ? null : Math.Round(years.Average(), 1);

        var seasonTops = seasons.Select((g, i) => new SeasonTop(g.Key.Item1, g.Key.Item2, Day(g.Min(p => p.Local).Date),
            Math.Round(g.Sum(p => p.Minutes), 1),
            First(seasonCounts[i][Kind.Track], Kind.Track), First(seasonCounts[i][Kind.Album], Kind.Album), First(seasonCounts[i][Kind.Artist], Kind.Artist))).ToArray();

        var devices = played.GroupBy(p => string.IsNullOrWhiteSpace(p.Device) ? "Unknown" : p.Device.Trim())
            .Select(g => new DeviceShare(g.Key, Math.Round(g.Sum(p => p.Minutes), 1), g.Count()))
            .OrderByDescending(d => d.Minutes).ToArray();

        var effects = played.Where(p => p.Effect.Length > 0).GroupBy(p => p.Effect)
            .Select(g => new EffectShare(g.Key, Math.Round(g.Sum(p => p.Minutes), 1), g.Count()))
            .OrderByDescending(e => e.Plays).ThenBy(e => e.Effect, StringComparer.Ordinal).ToArray();

        var trackTally = curCounts[Kind.Track];
        SkipRow Row(KeyValuePair<string, Tally> kv) { var (n, s) = names.Name(kv.Key, 0); return new SkipRow(kv.Key, n, s, kv.Value.Plays, kv.Value.Skips); }
        var never = trackTally.Where(kv => kv.Value.Plays >= 3 && kv.Value.Skips == 0).OrderByDescending(kv => kv.Value.Plays).ThenBy(kv => kv.Key).Take(20).Select(Row).ToArray();
        var skipped = trackTally.Where(kv => kv.Value.Skips >= 2).OrderByDescending(kv => kv.Value.Skips).ThenByDescending(kv => kv.Value.Plays).ThenBy(kv => kv.Key).Take(20).Select(Row).ToArray();

        var hasPrev = firstEver != null && firstEver < startUtc;
        return new PeriodReport(
            Day(span.StartDay), Day(span.EndDay), Day(span.PrevStartDay), Day(span.PrevEndDay), span.Days, span.ZoneName, hasPrev,
            firstEver == null ? null : Day(span.Local(firstEver.Value)),
            TotalsOf(cur), TotalsOf(prev),
            daily, prevDaily.Select(v => Math.Round(v, 1)).ToArray(), hours.Select(v => Math.Round(v, 1)).ToArray(),
            week.Select(v => Math.Round(v, 1)).ToArray(), slots,
            Top(Kind.Track, 50), Top(Kind.Album, 50), Top(Kind.Artist, 50), Top(Kind.Genre, 20), ones.ToArray(),
            streaks, decades, avgYear, River(played, span), RaceOf(played, span, race, names), seasonTops,
            devices, never, skipped, SongStreaksOf(played, span, names), effects);
    }

    /// <summary>Each song's latest run of 3+ days in a row this period: the ones still going first, then the longest.</summary>
    static SongStreak[] SongStreaksOf(List<Play> played, Span span, Namer names)
    {
        var outp = new List<SongStreak>();
        foreach (var g in played.Where(p => p.TrackId.Length > 0).GroupBy(p => p.TrackId))
        {
            var days = g.Select(p => p.Local.Date).Distinct().OrderBy(d => d).ToList();
            if (days.Count < 3) continue;
            DateTime runStart = days[0], bestStart = days[0], bestEnd = days[0];
            var bestLen = 1;
            for (var i = 1; i <= days.Count; i++)
            {
                if (i < days.Count && (days[i] - days[i - 1]).TotalDays == 1) continue;
                var end = days[i - 1];
                var len = (int)(end - runStart).TotalDays + 1;
                // The latest run of 3+ wins; it's the one people remember.
                if (len >= 3) { bestStart = runStart; bestEnd = end; bestLen = len; }
                if (i < days.Count) runStart = days[i];
            }
            if (bestLen < 3) continue;
            var (name, sub) = names.Name(g.Key, 0);
            outp.Add(new SongStreak(g.Key, name, sub, bestLen, Day(bestStart), Day(bestEnd), bestEnd >= span.EndDay.AddDays(-1)));
        }
        return outp.OrderByDescending(x => x.Active).ThenByDescending(x => x.Days).ThenByDescending(x => x.End, StringComparer.Ordinal).Take(8).ToArray();
    }

    static Streaks StreaksOf(HashSet<DateTime> days, Span span)
    {
        var anchor = days.Contains(span.EndDay) ? span.EndDay : span.EndDay.AddDays(-1);
        var current = 0;
        while (days.Contains(anchor)) { current++; anchor = anchor.AddDays(-1); }
        int longest = 0, inPeriod = 0, run = 0; DateTime? last = null, bestStart = null, bestEnd = null;
        int runIn = 0;
        foreach (var d in days.OrderBy(x => x))
        {
            if (last != null && (d - last.Value).TotalDays == 1) run++; else run = 1;
            if (run > longest) longest = run;
            if (d >= span.StartDay && d <= span.EndDay)
            {
                runIn = last != null && (d - last.Value).TotalDays == 1 && last.Value >= span.StartDay ? runIn + 1 : 1;
                if (runIn > inPeriod) { inPeriod = runIn; bestEnd = d; bestStart = d.AddDays(1 - runIn); }
            }
            last = d;
        }
        return new Streaks(current, longest, inPeriod, bestStart == null ? null : Day(bestStart.Value), bestEnd == null ? null : Day(bestEnd.Value));
    }

    static GenreRiver River(List<Play> played, Span span)
    {
        var bucketDays = span.Days <= 14 ? 1 : span.Days <= 93 ? 7 : span.Days <= 400 ? 30 : Math.Max(30, (int)Math.Ceiling(span.Days / 16.0));
        var n = (int)Math.Ceiling(span.Days / (double)bucketDays);
        var counts = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in played)
        {
            if (p.Genres.Length == 0) continue;
            var b = Math.Clamp((int)(p.Local.Date - span.StartDay).TotalDays / bucketDays, 0, n - 1);
            var w = 1.0 / p.Genres.Length;
            foreach (var g in p.Genres)
            {
                if (!counts.TryGetValue(g, out var arr)) counts[g] = arr = new double[n];
                arr[b] += w;
            }
        }
        var sorted = counts.OrderByDescending(kv => kv.Value.Sum()).ToList();
        var series = sorted.Take(6).Select(kv => new GenreSeries(kv.Key, kv.Value.Select(v => Math.Round(v, 2)).ToArray(), Array.IndexOf(kv.Value, kv.Value.Max()))).ToList();
        if (sorted.Count > 6)
        {
            var other = new double[n];
            foreach (var kv in sorted.Skip(6)) for (var i = 0; i < n; i++) other[i] += kv.Value[i];
            series.Add(new GenreSeries("Other", other.Select(v => Math.Round(v, 2)).ToArray(), Array.IndexOf(other, other.Max())));
        }
        var buckets = Enumerable.Range(0, n).Select(i => Day(span.StartDay.AddDays(i * bucketDays))).ToArray();
        return new GenreRiver(bucketDays, buckets, series.ToArray());
    }

    // MARK: chart races

    sealed record RacePlan(int[] StepEnds, List<string>[][] Top10, HashSet<string> tracks, HashSet<string> albums, HashSet<string> artists);

    /// <summary>
    /// Up to 30 steps through the period. At each step, the top 10 so far (cumulative plays) of songs, albums and
    /// artists. Everything that is ever in a top 10 runs in the race.
    /// </summary>
    static RacePlan RaceSteps(List<Play> played, Span span)
    {
        var steps = Math.Max(1, Math.Min(span.Days, 30));
        var ends = Enumerable.Range(0, steps).Select(k => (int)Math.Round((k + 1) * span.Days / (double)steps) - 1).ToArray();
        var byDay = played.GroupBy(p => (int)(p.Local.Date - span.StartDay).TotalDays).ToDictionary(g => g.Key, g => g.ToList());
        var kinds = new[] { Kind.Track, Kind.Album, Kind.Artist };
        var running = kinds.Select(_ => new Dictionary<string, Tally>()).ToArray();
        var top = kinds.Select(_ => new List<string>[steps]).ToArray();
        var day = 0;
        for (var s = 0; s < steps; s++)
        {
            for (; day <= ends[s]; day++)
            {
                if (!byDay.TryGetValue(day, out var ps)) continue;
                for (var k = 0; k < 3; k++)
                    foreach (var p in ps)
                        foreach (var key in Keys(p, kinds[k]))
                        {
                            if (!running[k].TryGetValue(key, out var t)) running[k][key] = t = new Tally();
                            t.Plays++; t.Minutes += p.Minutes;
                        }
            }
            for (var k = 0; k < 3; k++) top[k][s] = Order(running[k]).Take(10).Select(kv => kv.Key).ToList();
        }
        return new RacePlan(ends, top,
            top[0].SelectMany(x => x).ToHashSet(), top[1].SelectMany(x => x).ToHashSet(), top[2].SelectMany(x => x).ToHashSet());
    }

    static Race RaceOf(List<Play> played, Span span, RacePlan plan, Namer names)
    {
        var steps = plan.StepEnds.Length;
        var kinds = new[] { Kind.Track, Kind.Album, Kind.Artist };
        var sets = new[] { plan.tracks, plan.albums, plan.artists };
        var plays = sets.Select(s => s.ToDictionary(id => id, _ => new int[steps])).ToArray();
        var byDay = played.GroupBy(p => (int)(p.Local.Date - span.StartDay).TotalDays).ToDictionary(g => g.Key, g => g.ToList());
        var running = sets.Select(_ => new Dictionary<string, int>()).ToArray();
        var day = 0;
        for (var s = 0; s < steps; s++)
        {
            for (; day <= plan.StepEnds[s]; day++)
            {
                if (!byDay.TryGetValue(day, out var ps)) continue;
                for (var k = 0; k < 3; k++)
                    foreach (var p in ps)
                        foreach (var key in Keys(p, kinds[k]))
                            if (sets[k].Contains(key)) running[k][key] = running[k].GetValueOrDefault(key) + 1;
            }
            for (var k = 0; k < 3; k++) foreach (var kv in running[k]) plays[k][kv.Key][s] = kv.Value;
        }
        RaceItem[] Items(int k) => sets[k].Select(id =>
        {
            var (n, sub) = names.Name(id, k);
            var ranks = new int?[steps];
            for (var s = 0; s < steps; s++) { var i = plan.Top10[k][s].IndexOf(id); ranks[s] = i < 0 ? null : i + 1; }
            return new RaceItem(id, n, sub, ranks, plays[k][id]);
        }).OrderBy(r => r.Ranks[steps - 1] ?? 99).ThenByDescending(r => r.Plays[steps - 1]).ToArray();
        var stepDays = plan.StepEnds.Select(e => Day(span.StartDay.AddDays(e))).ToArray();
        return new Race(stepDays, Items(0), Items(1), Items(2));
    }
}
