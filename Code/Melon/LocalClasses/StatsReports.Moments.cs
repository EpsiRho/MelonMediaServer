using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses;

/// <summary>Moments (obsessions, loops, comebacks…), listening tags, and collection progress for a period.</summary>
public static partial class StatsReports
{
    // MARK: shapes

    /// <summary>A short spike: lots of plays on one day, and few the rest of the period.</summary>
    public sealed record Obsession(string Kind, string Id, string Name, string Subtitle, string Day, int DayPlays, int PeriodPlays);
    /// <summary>A song played back to back Times times, starting at Start (UTC).</summary>
    public sealed record Loop(string Id, string Name, string Subtitle, int Times, string Day, DateTime Start);
    public sealed record Comeback(string Id, string Name, string Subtitle, int GapDays, string LastBefore, string BackOn, int Plays);
    /// <summary>An artist first heard this period, and the song that started it.</summary>
    public sealed record FreshFind(string Id, string Name, int Plays, string FirstDay, string HookId, string HookName);
    /// <summary>The listener's Number-th play ever, reached on Day with this song.</summary>
    public sealed record Milestone(int Number, string Day, string TrackId, string TrackName, string ArtistName);
    /// <summary>A listening tag the listener earned this period, with why.</summary>
    public sealed record Tag(string Id, string Name, string Reason);

    public sealed record Highlights(
        string Start, string End, bool HasPrev, Obsession[] Obsessions, Loop[] Loops, int BigLoops, Comeback[] Comebacks,
        FreshFind[] FreshFinds, double FreshShare, Milestone[] Milestones, int PlaysBefore, int PlaysEver, Tag[] Tags,
        double LongestSessionMinutes, string? LongestSessionDay);

    public sealed record Coverage(int Heard, int Total);
    public sealed record ArtistDive(
        string Id, string Name, int Rank, int Plays, double Percent, Coverage Tracks, Coverage Albums, Coverage Singles,
        string? FirstListen, Ranked? MostPlayed, Ranked[] TopAlbums);
    public sealed record Completion(string Id, string Name, string Subtitle, string Day, int Times);
    public sealed record RatedRow(string Id, string Name, string Subtitle, double Stars, int Plays, int PlaysEver);

    public sealed record CollectionProgress(
        string Start, string End, ArtistDive[] Artists, Completion[] Completions, int CompletedInPeriod, int CompletedEver,
        int AlbumsOnServer, RatedRow[] LovedButQuiet, RatedRow[] PlayedButUnrated, RatedRow[] TopRated);

    // MARK: highlights

    public static Highlights Moments(string userId, Span span)
    {
        var startUtc = span.StartUtc;
        var cur = LoadPlays(userId, startUtc, span.EndUtc, span);
        var names = new Namer { Tracks = LoadTracks(cur.Select(p => p.TrackId)) };
        Backfill(cur, names.Tracks);
        var played = cur.Where(p => !p.Skip).ToList();
        var (playDays, firstEver) = PlayDays(userId, span);
        var hasPrev = firstEver != null && firstEver < startUtc;

        // Quick obsessions: a day holding most of a song's or album's plays this period.
        var obsessions = new List<Obsession>();
        foreach (var (kind, k, minDay) in new[] { ("track", Kind.Track, 5), ("album", Kind.Album, 8) })
        {
            var byItem = new Dictionary<string, List<Play>>();
            foreach (var p in played) foreach (var key in Keys(p, k)) { if (!byItem.TryGetValue(key, out var l)) byItem[key] = l = new(); l.Add(p); }
            foreach (var (id, ps) in byItem)
            {
                var best = ps.GroupBy(p => p.Local.Date).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First();
                var n = best.Count();
                if (n < minDay || n < ps.Count * 0.6 || span.Days < 3) continue;
                obsessions.Add(new Obsession(kind, id, "", "", Day(best.Key), n, ps.Count));
            }
        }

        // Loops: the same song back to back. A skip of something else breaks it; nothing between plays of it does.
        var loops = new List<Loop>();
        for (var i = 0; i < cur.Count;)
        {
            if (cur[i].Skip || cur[i].TrackId.Length == 0) { i++; continue; }
            var j = i + 1; var times = 1;
            while (j < cur.Count && cur[j].TrackId == cur[i].TrackId) { if (!cur[j].Skip) times++; j++; }
            if (times >= 3) loops.Add(new Loop(cur[i].TrackId, "", "", times, Day(cur[i].Local.Date), cur[i].Utc));
            i = j;
        }
        var bigLoops = loops.Count(l => l.Times >= 5);
        var bestLoops = loops.GroupBy(l => l.Id).Select(g => g.OrderByDescending(l => l.Times).ThenBy(l => l.Start).First())
            .OrderByDescending(l => l.Times).ThenBy(l => l.Start).Take(20).ToList();

        var stats = Db.GetCollection<BsonDocument>("Stats");
        var f = Builders<BsonDocument>.Filter;

        // Comebacks: a song's last play before this period, if long enough ago.
        var curTracks = played.Select(p => p.TrackId).Where(x => x.Length > 0).Distinct().ToList();
        var lastBefore = new Dictionary<string, DateTime>();
        foreach (var chunk in curTracks.Chunk(1000))
        {
            var agg = stats.Aggregate()
                .Match(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.In("TrackId", chunk) & f.Lt("LogDate", startUtc))
                .Group(new BsonDocument { { "_id", "$TrackId" }, { "last", new BsonDocument("$max", "$LogDate") } }).ToList();
            foreach (var d in agg) if (d["last"].IsValidDateTime) lastBefore[d["_id"].ToString() ?? ""] = d["last"].ToUniversalTime();
        }
        var comebacks = played.Where(p => p.TrackId.Length > 0).GroupBy(p => p.TrackId).Where(g => lastBefore.ContainsKey(g.Key)).Select(g =>
        {
            var first = g.Min(p => p.Utc);
            var gap = (int)(first - lastBefore[g.Key]).TotalDays;
            return (id: g.Key, gap, last: lastBefore[g.Key], first, plays: g.Count());
        }).Where(c => c.gap >= 60).OrderByDescending(c => c.gap).Take(12).ToList();

        // Fresh finds: artists with no play before this period.
        var curArtists = played.SelectMany(p => p.ArtistIds).Distinct().ToList();
        var known = new HashSet<string>();
        foreach (var chunk in curArtists.Chunk(1000))
        {
            var agg = stats.Aggregate()
                .Match(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.In("ArtistIds", chunk) & f.Lt("LogDate", startUtc))
                .Unwind("ArtistIds").Match(f.In("ArtistIds", chunk))
                .Group(new BsonDocument("_id", "$ArtistIds")).ToList();
            foreach (var d in agg) known.Add(d["_id"].ToString() ?? "");
        }
        var freshPlays = played.Where(p => p.ArtistIds.Any(a => !known.Contains(a))).ToList();
        var fresh = curArtists.Where(a => !known.Contains(a)).Select(a =>
        {
            var mine = played.Where(p => p.ArtistIds.Contains(a)).ToList();
            var hook = mine[0];
            return (id: a, plays: mine.Count, first: hook.Local.Date, hook: hook.TrackId);
        }).OrderByDescending(x => x.plays).Take(12).ToList();
        var freshShare = played.Count == 0 || !hasPrev ? 0 : Math.Round((double)freshPlays.Count / played.Count, 3);

        // Milestones: round play counts reached this period.
        var playsBefore = (int)stats.CountDocuments(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.Lt("LogDate", startUtc));
        var milestones = new List<Milestone>();
        for (var i = 0; i < played.Count; i++)
        {
            var n = playsBefore + i + 1;
            if (n == 1 || n == 100 || n == 250 || n == 500 || n == 1000 || n == 2500 || (n % 5000 == 0))
            {
                var t = names.Tracks.GetValueOrDefault(played[i].TrackId);
                milestones.Add(new Milestone(n, Day(played[i].Local.Date), played[i].TrackId, t?.Name ?? "", t?.ArtistName ?? ""));
            }
        }

        // Sessions: plays no more than 20 minutes apart (end of one to start of the next).
        double longest = 0; DateTime? longestDay = null;
        for (var i = 0; i < played.Count;)
        {
            var j = i; var end = played[i].Utc.AddMinutes(played[i].Minutes);
            while (j + 1 < played.Count && played[j + 1].Utc <= end.AddMinutes(20)) { j++; var e = played[j].Utc.AddMinutes(played[j].Minutes); if (e > end) end = e; }
            var len = (end - played[i].Utc).TotalMinutes;
            if (len > longest) { longest = len; longestDay = played[i].Local.Date; }
            i = j + 1;
        }

        // Names for everything picked.
        names.Albums = LoadAlbums(obsessions.Where(o => o.Kind == "album").Select(o => o.Id));
        names.Artists = LoadArtistNames(fresh.Select(x => x.id));
        var obs = obsessions.Select(o =>
        {
            var (n, s) = names.Name(o.Id, o.Kind == "album" ? 1 : 0);
            return o with { Name = n, Subtitle = s };
        }).OrderByDescending(o => o.DayPlays).Take(10).ToArray();

        var tags = TagsFor(userId, span, played, hasPrev, freshShare, bigLoops, longest, names);

        return new Highlights(Day(span.StartDay), Day(span.EndDay), hasPrev, obs,
            bestLoops.Select(l => { var (n, s) = names.Name(l.Id, 0); return l with { Name = n, Subtitle = s }; }).ToArray(), bigLoops,
            comebacks.Select(c => { var (n, s) = names.Name(c.id, 0); return new Comeback(c.id, n, s, c.gap, Day(span.Local(c.last).Date), Day(span.Local(c.first).Date), c.plays); }).ToArray(),
            fresh.Select(x => new FreshFind(x.id, names.Name(x.id, 2).name, x.plays, Day(x.first), x.hook, names.Name(x.hook, 0).name)).ToArray(),
            freshShare, milestones.ToArray(), playsBefore, playsBefore + played.Count, tags,
            Math.Round(longest, 1), longestDay == null ? null : Day(longestDay.Value));
    }

    static Tag[] TagsFor(string userId, Span span, List<Play> played, bool hasPrev, double freshShare, int bigLoops, double longestSession, Namer names)
    {
        var tags = new List<Tag>();
        var n = played.Count;
        if (n < 10) return [];
        string Pct(double v) => $"{Math.Round(v * 100)}%";

        if (hasPrev && freshShare > 0.25) tags.Add(new("explorer", "Explorer", $"{Pct(freshShare)} of your plays were artists new to you."));
        var topArtist = Order(Count(played, Kind.Artist)).FirstOrDefault();
        if (topArtist.Key != null && topArtist.Value.Plays > n * 0.2)
        {
            var name = LoadArtistNames([topArtist.Key]).GetValueOrDefault(topArtist.Key) ?? "one artist";
            tags.Add(new("loyalist", "Loyalist", $"{name} was {Pct((double)topArtist.Value.Plays / n)} of your plays."));
        }
        var night = played.Count(p => p.Local.Hour >= 22 || p.Local.Hour < 4) / (double)n;
        var early = played.Count(p => p.Local.Hour >= 5 && p.Local.Hour < 9) / (double)n;
        if (night > 0.3) tags.Add(new("night-owl", "Night Owl", $"{Pct(night)} of your plays were between 10 PM and 4 AM."));
        if (early > 0.3) tags.Add(new("early-bird", "Early Bird", $"{Pct(early)} of your plays were between 5 and 9 AM."));
        if (bigLoops >= 3) tags.Add(new("looper", "Looper", $"You looped a song 5+ times in a row {bigLoops} times."));

        var years = played.Select(p => names.Tracks.GetValueOrDefault(p.TrackId)?.Year ?? 0).Where(y => y > 1900).ToList();
        if (years.Count >= n / 3)
        {
            var avg = years.Average();
            if (avg <= span.EndDay.Year - 20) tags.Add(new("time-traveler", "Time Traveler", $"Your music's average year was {Math.Round(avg)}."));
            var recent = years.Count(y => y >= span.EndDay.Year - 1) / (double)years.Count;
            if (recent > 0.3) tags.Add(new("trendsetter", "Trendsetter", $"{Pct(recent)} of your plays were released this year or last."));
        }
        var genres = Order(Count(played, Kind.Genre));
        if (genres.Count >= 5 && n >= 50 && genres[0].Value.Plays <= n * 0.2)
            tags.Add(new("genre-hopper", "Genre Hopper", $"No genre was more than 20% of your plays, across {genres.Count} genres."));

        var weekend = new List<double>(); var weekday = new List<double>();
        for (var d = span.StartDay; d <= span.EndDay; d = d.AddDays(1))
        {
            var mins = played.Where(p => p.Local.Date == d).Sum(p => p.Minutes);
            (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? weekend : weekday).Add(mins);
        }
        if (weekend.Count > 0 && weekday.Count > 0 && weekend.Average() >= 2 * Math.Max(1, weekday.Average()))
            tags.Add(new("weekend-warrior", "Weekend Warrior", "Your weekends averaged at least twice your weekday listening."));
        if (longestSession >= 240) tags.Add(new("marathoner", "Marathoner", $"Your longest session ran {Math.Round(longestSession / 60, 1)} hours."));

        // Album and playlist ladders, and deep dives, from collection progress.
        var (inPeriod, ever, onServer) = CompletionCounts(userId, span);
        if (onServer > 0 && ever >= onServer) tags.Add(new("completionist", "Completionist", "You've finished every album on the server in order."));
        else if (onServer > 0 && ever >= onServer * 0.5) tags.Add(new("album-purist", "Album Purist", $"You've finished {ever} of {onServer} albums in order."));
        else if (inPeriod >= 20) tags.Add(new("album-fanatic", "Album Fanatic", $"You finished {inPeriod} albums in order."));
        else if (inPeriod >= 5) tags.Add(new("album-listener", "Album Listener", $"You finished {inPeriod} albums in order."));

        var playlistPlays = PlaylistPlays(userId);
        if (playlistPlays >= 100) tags.Add(new("playlist-purist", "Playlist Purist", $"You've played playlists {playlistPlays} times."));
        else if (playlistPlays >= 50) tags.Add(new("playlist-fanatic", "Playlist Fanatic", $"You've played playlists {playlistPlays} times."));
        else if (playlistPlays >= 20) tags.Add(new("playlist-listener", "Playlist Listener", $"You've played playlists {playlistPlays} times."));

        if (topArtist.Key != null)
        {
            var dive = Dives(userId, span, [topArtist.Key], played, names).FirstOrDefault();
            if (dive != null && dive.Percent > 75) tags.Add(new("deep-diver", "Deep Diver", $"You've heard {Math.Round(dive.Percent)}% of {dive.Name}'s songs."));
        }
        return tags.ToArray();
    }

    /// <summary>All-time playlist plays (the mix library counts them, without dates).</summary>
    static long PlaylistPlays(string userId)
    {
        var f = Builders<BsonDocument>.Filter;
        var rows = Db.GetCollection<BsonDocument>("MixLibrary").Find(f.Eq("UserId", userId) & f.Regex("Kind", new BsonRegularExpression("^playlist$", "i")))
            .Project(Builders<BsonDocument>.Projection.Include("Plays")).ToList();
        return rows.Sum(r => (long)Num(r, "Plays"));
    }

    // MARK: collection

    public static CollectionProgress CollectionReport(string userId, Span span)
    {
        var cur = LoadPlays(userId, span.StartUtc, span.EndUtc, span);
        var names = new Namer { Tracks = LoadTracks(cur.Select(p => p.TrackId)) };
        Backfill(cur, names.Tracks);
        var played = cur.Where(p => !p.Skip).ToList();

        var topArtists = Order(Count(played, Kind.Artist)).Take(25).Select(kv => kv.Key).ToList();
        var dives = Dives(userId, span, topArtists, played, names);

        var (completions, inPeriod, ever, onServer) = Completions(userId, span);

        // Ratings: the listener's song ratings (0-10, two per star) against plays.
        var f = Builders<BsonDocument>.Filter;
        var rated = new List<(string id, double stars)>();
        foreach (var d in Db.GetCollection<BsonDocument>("Tracks").Find(new BsonDocument("Ratings", new BsonDocument("$elemMatch", new BsonDocument { { "UserId", userId }, { "Value", new BsonDocument("$gt", 0) } })))
                     .Project(Builders<BsonDocument>.Projection.Include("Ratings")).ToEnumerable())
        {
            var r = Docs(d, "Ratings").FirstOrDefault(x => Str(x, "UserId") == userId);
            if (r != null) rated.Add((Str(d, "_id"), Num(r, "Value") / 2.0));
        }
        var periodPlays = Count(played, Kind.Track);
        var ratedIds = rated.Select(r => r.id).ToHashSet();
        var everPlays = PlaysEver(userId, rated.Select(r => r.id).Concat(periodPlays.Keys));
        var extra = LoadTracks(rated.Select(r => r.id).Where(id => !names.Tracks.ContainsKey(id)));
        foreach (var kv in extra) names.Tracks[kv.Key] = kv.Value;
        RatedRow Row(string id, double stars)
        {
            var (n, s) = names.Name(id, 0);
            return new RatedRow(id, n, s, stars, periodPlays.GetValueOrDefault(id)?.Plays ?? 0, everPlays.GetValueOrDefault(id));
        }
        var loved = rated.Where(r => r.stars >= 4.5 && (periodPlays.GetValueOrDefault(r.id)?.Plays ?? 0) <= 1)
            .OrderBy(r => periodPlays.GetValueOrDefault(r.id)?.Plays ?? 0).ThenByDescending(r => r.stars).ThenBy(r => everPlays.GetValueOrDefault(r.id))
            .Take(20).Select(r => Row(r.id, r.stars)).ToArray();
        var unrated = Order(periodPlays).Where(kv => !ratedIds.Contains(kv.Key)).Take(20).Select(kv => Row(kv.Key, 0)).ToArray();
        var topRated = rated.Where(r => periodPlays.ContainsKey(r.id)).OrderByDescending(r => r.stars)
            .ThenByDescending(r => periodPlays[r.id].Plays).Take(20).Select(r => Row(r.id, r.stars)).ToArray();

        return new CollectionProgress(Day(span.StartDay), Day(span.EndDay), dives.ToArray(), completions, inPeriod, ever, onServer, loved, unrated, topRated);
    }

    static Dictionary<string, int> PlaysEver(string userId, IEnumerable<string> ids)
    {
        var outp = new Dictionary<string, int>();
        var f = Builders<BsonDocument>.Filter;
        foreach (var chunk in ids.Where(i => i.Length > 0).Distinct().Chunk(1000))
        {
            var agg = Db.GetCollection<BsonDocument>("Stats").Aggregate()
                .Match(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.In("TrackId", chunk))
                .Group(new BsonDocument { { "_id", "$TrackId" }, { "n", new BsonDocument("$sum", 1) } }).ToList();
            foreach (var d in agg) outp[d["_id"].ToString() ?? ""] = d["n"].ToInt32();
        }
        return outp;
    }

    static bool IsSingle(AlbumInfo a, int tracks) =>
        a.ReleaseType.Contains("single", StringComparison.OrdinalIgnoreCase) || (string.IsNullOrWhiteSpace(a.ReleaseType) && tracks <= 2);

    /// <summary>How much of each artist's catalog the listener has heard (all time, up to the period's end).</summary>
    static List<ArtistDive> Dives(string userId, Span span, List<string> artistIds, List<Play> played, Namer names)
    {
        if (artistIds.Count == 0) return [];
        var f = Builders<BsonDocument>.Filter;
        var albumsColl = Db.GetCollection<BsonDocument>("Albums");
        var tracksColl = Db.GetCollection<BsonDocument>("Tracks");

        // Each artist's albums, and those albums' songs.
        var albumIds = albumsColl.Find(f.In("AlbumArtists._id", artistIds)).Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToList().Select(d => Str(d, "_id")).ToList();
        var albums = LoadAlbums(albumIds);
        var songsByAlbum = new Dictionary<string, List<string>>();
        foreach (var chunk in albumIds.Chunk(500))
            foreach (var d in tracksColl.Find(f.In("Album._id", chunk)).Project(Builders<BsonDocument>.Projection.Include("Album._id")).ToEnumerable())
            {
                var a = Doc(d, "Album"); if (a == null) continue;
                var aid = Str(a, "_id");
                if (!songsByAlbum.TryGetValue(aid, out var l)) songsByAlbum[aid] = l = new();
                l.Add(Str(d, "_id"));
            }

        // Every song of theirs the listener has played, with first play and count.
        var allSongs = songsByAlbum.Values.SelectMany(x => x).Distinct().ToList();
        var heard = new Dictionary<string, (int n, DateTime first)>();
        foreach (var chunk in allSongs.Chunk(1000))
        {
            var agg = Db.GetCollection<BsonDocument>("Stats").Aggregate()
                .Match(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.In("TrackId", chunk) & f.Lt("LogDate", span.EndUtc))
                .Group(new BsonDocument { { "_id", "$TrackId" }, { "n", new BsonDocument("$sum", 1) }, { "first", new BsonDocument("$min", "$LogDate") } }).ToList();
            foreach (var d in agg) heard[d["_id"].ToString() ?? ""] = (d["n"].ToInt32(), d["first"].IsValidDateTime ? d["first"].ToUniversalTime() : DateTime.MaxValue);
        }

        var artistNames = LoadArtistNames(artistIds);
        var ranks = RankMap(Count(played, Kind.Artist));
        var periodArtist = Count(played, Kind.Artist);
        var periodAlbums = Count(played, Kind.Album);
        var mostIds = new List<string>();
        var dives = new List<ArtistDive>();
        foreach (var artist in artistIds)
        {
            var theirs = albums.Values.Where(a => a.ArtistIds.Contains(artist)).ToList();
            if (theirs.Count == 0) continue;
            int albumsHeard = 0, albumsTotal = 0, singlesHeard = 0, singlesTotal = 0, tracksHeard = 0, tracksTotal = 0;
            DateTime? first = null; string? most = null; var mostN = 0;
            foreach (var a in theirs)
            {
                var songs = songsByAlbum.GetValueOrDefault(a.Id) ?? new();
                if (songs.Count == 0) continue;
                var h = songs.Count(s => heard.ContainsKey(s));
                tracksHeard += h; tracksTotal += songs.Count;
                if (IsSingle(a, songs.Count)) { singlesTotal++; if (h > 0) singlesHeard++; }
                else { albumsTotal++; if (h > 0) albumsHeard++; }
                foreach (var s in songs)
                    if (heard.TryGetValue(s, out var x))
                    {
                        if (first == null || x.first < first) first = x.first;
                        if (x.n > mostN) { mostN = x.n; most = s; }
                    }
            }
            if (tracksTotal == 0) continue;
            if (most != null) mostIds.Add(most);
            var albumRanks = periodAlbums.Where(kv => theirs.Any(a => a.Id == kv.Key)).OrderByDescending(kv => kv.Value.Plays).Take(5)
                .Select((kv, i) => new Ranked(kv.Key, albums[kv.Key].Name, albums[kv.Key].ArtistName, kv.Value.Plays, Math.Round(kv.Value.Minutes, 1), i + 1, null)).ToArray();
            dives.Add(new ArtistDive(artist, artistNames.GetValueOrDefault(artist) ?? "", ranks.GetValueOrDefault(artist),
                periodArtist.GetValueOrDefault(artist)?.Plays ?? 0, Math.Round(100.0 * tracksHeard / tracksTotal, 1),
                new Coverage(tracksHeard, tracksTotal), new Coverage(albumsHeard, albumsTotal), new Coverage(singlesHeard, singlesTotal),
                first == null || first == DateTime.MaxValue ? null : Day(span.Local(first.Value).Date),
                most == null ? null : new Ranked(most, "", "", mostN, 0, 1, null), albumRanks));
        }
        var mostTracks = LoadTracks(mostIds);
        return dives.Select(d => d.MostPlayed == null ? d : d with
        {
            MostPlayed = d.MostPlayed with
            {
                Name = mostTracks.GetValueOrDefault(d.MostPlayed.Id)?.Name ?? "",
                Subtitle = mostTracks.GetValueOrDefault(d.MostPlayed.Id)?.ArtistName ?? ""
            }
        }).OrderByDescending(d => d.Percent).ThenByDescending(d => d.Plays).ToList();
    }

    /// <summary>Albums with at least this many songs count toward finishing albums.</summary>
    const int AlbumMinTracks = 3;

    static (int inPeriod, int ever, int onServer) CompletionCounts(string userId, Span span)
    {
        var (_, inPeriod, ever, onServer) = Completions(userId, span);
        return (inPeriod, ever, onServer);
    }

    /// <summary>
    /// Albums played start to finish in order: every song of the album, in disc and track order, one after another
    /// (skips of other songs in between break the run). Counts those finished this period, ever (up to the
    /// period's end), and the albums on the server that could be.
    /// </summary>
    static (Completion[] list, int inPeriod, int ever, int onServer) Completions(string userId, Span span)
    {
        var f = Builders<BsonDocument>.Filter;
        // The play log, all time to the period's end: song and time only.
        var log = new List<(string track, DateTime utc)>();
        foreach (var d in Db.GetCollection<BsonDocument>("Stats").Find(f.Eq("UserId", userId) & f.Eq("Type", "Play") & f.Lt("LogDate", span.EndUtc))
                     .Project(Builders<BsonDocument>.Projection.Include("TrackId").Include("LogDate")).Sort(Builders<BsonDocument>.Sort.Ascending("LogDate")).ToEnumerable())
            if (d.TryGetValue("LogDate", out var ld) && ld.IsValidDateTime) log.Add((Str(d, "TrackId"), ld.ToUniversalTime()));

        // Every album's songs in order.
        var order = new Dictionary<string, List<string>>();   // album -> songs in order
        var where = new Dictionary<string, (string album, int index)>();
        var rows = new List<(string album, int disc, int pos, string id)>();
        foreach (var d in Db.GetCollection<BsonDocument>("Tracks").Find(FilterDefinition<BsonDocument>.Empty)
                     .Project(Builders<BsonDocument>.Projection.Include("Album._id").Include("Disc").Include("Position")).ToEnumerable())
        {
            var a = Doc(d, "Album"); if (a == null) continue;
            rows.Add((Str(a, "_id"), Int(d, "Disc"), Int(d, "Position"), Str(d, "_id")));
        }
        foreach (var g in rows.GroupBy(r => r.album))
        {
            var songs = g.OrderBy(r => r.disc).ThenBy(r => r.pos).ThenBy(r => r.id).Select(r => r.id).ToList();
            order[g.Key] = songs;
            for (var i = 0; i < songs.Count; i++) where[songs[i]] = (g.Key, i);
        }
        var onServer = order.Count(kv => kv.Value.Count >= AlbumMinTracks);

        var startUtc = span.StartUtc;
        var finished = new List<(string album, DateTime utc)>();
        string? runAlbum = null; var next = 0;
        foreach (var (track, utc) in log)
        {
            if (!where.TryGetValue(track, out var w)) { runAlbum = null; continue; }
            if (runAlbum == w.album && w.index == next) next++;
            else if (runAlbum == w.album && w.index == next - 1) { } // the same song again keeps the run
            else if (w.index == 0) { runAlbum = w.album; next = 1; }
            else { runAlbum = null; continue; }
            if (runAlbum != null && next == order[runAlbum].Count)
            {
                if (order[runAlbum].Count >= AlbumMinTracks) finished.Add((runAlbum, utc));
                runAlbum = null;
            }
        }
        var ever = finished.Select(x => x.album).Distinct().Count();
        var inPeriodRuns = finished.Where(x => x.utc >= startUtc).ToList();
        var albums = LoadAlbums(inPeriodRuns.Select(x => x.album));
        var list = inPeriodRuns.GroupBy(x => x.album).Select(g => new Completion(g.Key,
                albums.GetValueOrDefault(g.Key)?.Name ?? "", albums.GetValueOrDefault(g.Key)?.ArtistName ?? "",
                Day(span.Local(g.Min(x => x.utc)).Date), g.Count()))
            .OrderBy(c => c.Day).ToArray();
        return (list, list.Length, ever, onServer);
    }
}
