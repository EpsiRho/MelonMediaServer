using Melon.Types;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Newtonsoft.Json;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Melon.Models;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using System.Collections;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Functions for interacting with the database.
    /// </summary>
    public static class MelonAPI
    {
        /// <summary>
        /// Play-count sorts rank the whole library (unplayed items count as 0), which can pass MongoDB's 100 MB in-memory
        /// sort limit on big libraries. MongoDB 6.0+ spills to disk by default; older servers need to be asked.
        /// </summary>
        private static readonly AggregateOptions SortToDisk = new() { AllowDiskUse = true };

        public static List<Track> ShuffleTracks(List<Track> tracks, string UserId, ShuffleType type, bool fullRandom = false, bool enableTrackLinks = true)
        {
            Random rng = new Random();
            // Shuffle the list.
            switch (type) 
            {
                // Shuffle By Track
                case ShuffleType.ByTrack:
                    int n = tracks.Count;
                    while (n > 1)
                    {
                        n--;
                        int k = rng.Next(n + 1);
                        Track value = tracks[k];
                        tracks[k] = tracks[n];
                        tracks[n] = value;
                    }

                    // Remove any consecutive tracks from the same artist or album.
                    if (!fullRandom)
                    {
                        for (int l = 0; l < 5; l++)
                        {
                            var count = tracks.Count();
                            for (int i = 0; i < count - 1; i++)
                            {
                                if (tracks[i].TrackArtists.Contains(tracks[i + 1].TrackArtists[0]) || tracks[i].Album.Name == tracks[i + 1].Album.Name)
                                {
                                    var temp = tracks[i];
                                    tracks.RemoveAt(i);
                                    var k = rng.Next(0, count);
                                    tracks.Insert(k, temp);
                                }
                            }
                        }
                    }

                    if (!enableTrackLinks)
                    {
                        return tracks;
                    }

                    // Find track links and connect them
                    for (int i = 0; i < tracks.Count() - 1; i++)
                    {
                        if (tracks[i].nextTrack != "")
                        {
                            for (int j = 0; j < tracks.Count(); j++)
                            {
                                if (tracks[j]._id == tracks[i].nextTrack)
                                {
                                    var temp = tracks[i+1];
                                    tracks[i + 1] = tracks[j];
                                    tracks[j] = temp;
                                    break;
                                }
                            }
                        }
                    }

                    return tracks;

                // Shuffle By Album
                case ShuffleType.ByAlbum:
                    var albumDic = new Dictionary<string, List<Track>>();

                    foreach (var track in tracks)
                    {
                        if (albumDic.ContainsKey(track.Album._id))
                        {
                            //for(int i = 0; i < albumDic[track.Album.AlbumId].Count ; i++)
                            //{
                            //    if (albumDic[track.Album.AlbumId][i].Disc > track.Disc)
                            //    {
                            //        albumDic[track.Album.AlbumId].Insert(i, track);
                            //        break;
                            //    }
                            //    else if (albumDic[track.Album.AlbumId][i].Disc == track.Disc && albumDic[track.Album.AlbumId][i].Position > track.Position)
                            //    {
                            //        albumDic[track.Album.AlbumId].Insert(i, track);
                            //        break;
                            //    }
                            //}
                            albumDic[track.Album._id].Add(track);
                        }
                        else
                        {
                            albumDic.Add(track.Album._id, new List<Track>() { track });
                        }
                    }

                    albumDic = albumDic.OrderBy(x => rng.Next()).ToDictionary(item => item.Key, item => item.Value);

                    var newTracks = new List<Track>();
                    foreach(var album in albumDic)
                    {
                        var tks = album.Value;
                        if (fullRandom)
                        {
                            int number = tks.Count;
                            while (number > 1)
                            {
                                number--;
                                int k = rng.Next(number + 1);
                                Track value = tks[k];
                                tks[k] = tks[number];
                                tks[number] = value;
                            }
                        }
                        else
                        {
                            tks = tks.OrderBy(x => x.Disc).ThenBy(x => x.Position).ToList();
                        }
                        newTracks.AddRange(tks);
                    }

                    if (fullRandom && enableTrackLinks)
                    {
                        // Find track links and connect them
                        for (int i = 0; i < newTracks.Count() - 1; i++)
                        {
                            if (newTracks[i].nextTrack != "")
                            {
                                for (int j = 0; j < newTracks.Count(); j++)
                                {
                                    if (newTracks[j]._id == newTracks[i].nextTrack)
                                    {
                                        var temp = newTracks[i + 1];
                                        newTracks[i + 1] = newTracks[j];
                                        newTracks[j] = temp;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    return newTracks;

                // Shuffle By Artist
                case ShuffleType.ByArtistRandom:
                    var artistDic = new Dictionary<string, List<Track>>();

                    foreach (var track in tracks)
                    {
                        if (artistDic.ContainsKey(track.TrackArtists[0]._id))
                        {
                            artistDic[track.TrackArtists[0]._id].Add(track);
                        }
                        else
                        {
                            artistDic.Add(track.TrackArtists[0]._id, new List<Track>() { track });
                        }
                    }

                    artistDic = artistDic.OrderBy(x => rng.Next()).ToDictionary(item => item.Key, item => item.Value);

                    var nTracks = new List<Track>();
                    foreach (var album in artistDic)
                    {
                        var tks = album.Value;
                        int nm = tks.Count;
                        while (nm > 1)
                        {
                            nm--;
                            int k = rng.Next(nm + 1);
                            Track value = tks[k];
                            tks[k] = tks[nm];
                            tks[nm] = value;
                        }

                        nTracks.AddRange(tks);
                    }

                    if (!enableTrackLinks)
                    {
                        return nTracks;
                    }

                    // Find track links and connect them
                    for (int i = 0; i < nTracks.Count() - 1; i++)
                    {
                        if (nTracks[i].nextTrack != "")
                        {
                            for (int j = 0; j < nTracks.Count(); j++)
                            {
                                if (nTracks[j]._id == nTracks[i].nextTrack)
                                {
                                    var temp = nTracks[i + 1];
                                    nTracks[i + 1] = nTracks[j];
                                    nTracks[j] = temp;
                                    break;
                                }
                            }
                        }
                    }

                    return nTracks;
                case ShuffleType.ByTrackFavorites:
                case ShuffleType.ByTrackDiscovery:
                    var weighted = WeightedShuffle(tracks, UserId, type == ShuffleType.ByTrackFavorites, rng);
                    return enableTrackLinks ? LinkTracks(weighted) : weighted;
            }

            return null;
        }

        /// <summary>
        /// Reshuffling a playing queue with Albums In Order: the playing song stays first, so without this its album
        /// was split, with the songs before it landing later as if shuffled (play track 5, pick the mode, and the queue
        /// went 5, 1, 2, 3, 4, 6...). Now the rest of that album follows the playing song, then the other albums, and the
        /// album's earlier songs go last. <paramref name="ordered"/> is the shuffled list without the playing song.
        /// </summary>
        public static List<Track> KeepAlbumGoing(List<Track> ordered, Track current)
        {
            var albumId = current?.Album?._id;
            if (string.IsNullOrEmpty(albumId)) return ordered;
            bool After(Track t) => t.Disc > current.Disc || (t.Disc == current.Disc && t.Position > current.Position);
            var sameAlbum = ordered.Where(t => t.Album?._id == albumId).OrderBy(t => t.Disc).ThenBy(t => t.Position).ToList();
            var others = ordered.Where(t => t.Album?._id != albumId);
            return sameAlbum.Where(After).Concat(others).Concat(sameAlbum.Where(t => !After(t))).ToList();
        }

        private static long StatFor(List<UserStat> stats, string userId) =>
            stats?.FirstOrDefault(x => x.UserId == userId)?.Value ?? 0;

        /// <summary>
        /// How much more likely a track is to land near the top of a weighted shuffle. Every track gets at least 1,
        /// so nothing is left out or pinned to the bottom; the order stays random, just tilted.
        ///
        /// Favorites: rating (0-10) counts the most, then how often you play it compared with the rest of the list.
        /// Discovery: songs you've never played get the biggest boost, fading as plays go up.
        /// Both: songs you skip more than you finish are pulled back toward 1.
        /// Plays are compared on a log scale, so one song with 400 plays doesn't flatten everything else.
        /// </summary>
        public static double ShuffleWeight(long plays, long skips, long rating, double maxLogPlays, bool favorites)
        {
            plays = Math.Max(0, plays);
            skips = Math.Max(0, skips);
            double playShare = maxLogPlays > 0 ? Math.Log(1 + plays) / maxLogPlays : 0; // 0 = never played, 1 = most played in this list
            double skipShare = plays + skips > 0 ? (double)skips / (plays + skips) : 0;   // 0 = never skipped, 1 = always skipped

            double boost;
            if (favorites)
            {
                double ratingShare = Math.Clamp(rating, 0, 10) / 10.0;
                boost = 5 * ratingShare + 3 * playShare;   // up to +8: a 10/10 song you play the most weighs 9
            }
            else
            {
                boost = 7 * (1 - playShare);               // never played weighs 8, your most played song weighs 1
            }
            boost *= 1 - 0.75 * skipShare;
            return 1 + boost;
        }

        /// <summary>
        /// Weighted random order (Efraimidis-Spirakis): each track draws a random key, random^(1/weight), and the list is
        /// sorted by that key, highest first. A heavier track tends to draw a higher key, so it tends to come earlier,
        /// but any track can still land anywhere. For two tracks, the chance the first comes before the second is
        /// weight1 / (weight1 + weight2). Keys are kept as log(random) / weight, the same order without underflow.
        /// </summary>
        public static List<Track> WeightedShuffle(List<Track> tracks, string userId, bool favorites, Random rng)
        {
            double maxLogPlays = 0;
            foreach (var t in tracks)
            {
                maxLogPlays = Math.Max(maxLogPlays, Math.Log(1 + Math.Max(0, StatFor(t.PlayCounts, userId))));
            }

            return tracks
                .Select(t =>
                {
                    double w = ShuffleWeight(StatFor(t.PlayCounts, userId), StatFor(t.SkipCounts, userId), StatFor(t.Ratings, userId), maxLogPlays, favorites);
                    double u = 1.0 - rng.NextDouble(); // (0, 1], so Log never sees 0
                    return (Track: t, Key: Math.Log(u) / w);
                })
                .OrderByDescending(x => x.Key)
                .Select(x => x.Track)
                .ToList();
        }

        /// <summary>Moves each track's linked next track (nextTrack) right after it.</summary>
        private static List<Track> LinkTracks(List<Track> list)
        {
            for (int i = 0; i < list.Count - 1; i++)
            {
                if (string.IsNullOrEmpty(list[i].nextTrack)) continue;
                int j = list.FindIndex(x => x._id == list[i].nextTrack);
                if (j < 0) continue;
                (list[i + 1], list[j]) = (list[j], list[i + 1]);
            }
            return list;
        }
        /// <summary>
        /// Splits a "Property;Type;Value" filter. The value is everything after the second ';', so values may contain
        /// ';' as-is; "\;" is also accepted for clients that escape it, and "\\" for a literal backslash.
        /// </summary>
        public static bool TryParseFilter(string filter, out string property, out string type, out string value)
        {
            property = type = value = null;
            if (string.IsNullOrEmpty(filter)) return false;
            var parts = filter.Split(';', 3);
            if (parts.Length < 3) return false;
            property = parts[0];
            type = parts[1];
            var raw = parts[2];
            if (raw.IndexOf('\\') < 0) { value = raw; return true; }
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length && (raw[i + 1] == ';' || raw[i + 1] == '\\')) { sb.Append(raw[++i]); continue; }
                sb.Append(raw[i]);
            }
            value = sb.ToString();
            return true;
        }
        private static bool IsUserStat(string property) =>
            property.Contains("PlayCounts") || property.Contains("SkipCounts") || property.Contains("Ratings");

        /// <summary>
        /// Filter on the requesting user's own play count, skip count or rating. The value is compared as a number
        /// (it used to go to the database as text, which never equals the stored number, so these filters matched
        /// nothing), and an item the user has never played or rated counts as 0, so "rating below 6" or "rating is 0"
        /// include unrated items. Returns null when the value isn't a whole number.
        /// </summary>
        private static FilterDefinition<T> UserStatFilter<T>(string property, string type, string raw, string userId)
        {
            if (!long.TryParse(raw?.Trim(), out long v))
            {
                return null;
            }
            var stats = Builders<UserStat>.Filter;
            var mine = stats.Eq(x => x.UserId, userId);
            FilterDefinition<T> Has(FilterDefinition<UserStat> match) => Builders<T>.Filter.ElemMatch(property, stats.And(mine, match));
            var none = Builders<T>.Filter.Not(Builders<T>.Filter.ElemMatch(property, mine));
            FilterDefinition<T> OrNone(FilterDefinition<T> f, bool zeroMatches) => zeroMatches ? Builders<T>.Filter.Or(f, none) : f;

            return type switch
            {
                "Eq" or "Contains" => OrNone(Has(stats.Eq(x => x.Value, v)), v == 0),
                "NotEq" => OrNone(Has(stats.Ne(x => x.Value, v)), v != 0),
                "Lt" => OrNone(Has(stats.Lt(x => x.Value, v)), 0 < v),
                "Gt" => OrNone(Has(stats.Gt(x => x.Value, v)), 0 > v),
                _ => Builders<T>.Filter.Empty // unknown comparison: no filter, as before
            };
        }

        public static List<Track> FindTracks(List<string> AndFilters, List<string> OrFilters, string UserId, int page, int count, string sort = "NameAsc", Action<long>? reportTotal = null)
        {
            if(AndFilters == null)
            {
                AndFilters = new List<string>();
            }

            if(OrFilters == null)
            {
                OrFilters = new List<string>();
            }

            if (AndFilters.Count() == 0 && OrFilters.Count() == 0)
            {
                return new List<Track>();
            }

            var mongoClient = StateManager.DbClient;
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");

            List<FilterDefinition<Track>> AndDefs = new List<FilterDefinition<Track>>();
            foreach (var filter in AndFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    AndDefs.Add(FuzzyText.Filter<Track>("Tracks", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Track>(ListFilters.Subject.Track, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    AndDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Track>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    AndDefs.Add(stat);
                }
                else if (property.Contains("TrackArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Track>.Filter.ElemMatch(x => x.TrackArtists, artist => artist._id == value);
                        AndDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "TrackArtists.Name"), so artist names are searchable like any other text field.
                        AndDefs.Add(Builders<Track>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        AndDefs.Add(Builders<Track>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        AndDefs.Add(Builders<Track>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        AndDefs.Add(Builders<Track>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        AndDefs.Add(Builders<Track>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        AndDefs.Add(Builders<Track>.Filter.Gt(property, value));
                    }
                }
            }

            List<FilterDefinition<Track>> OrDefs = new List<FilterDefinition<Track>>();
            foreach (var filter in OrFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    OrDefs.Add(FuzzyText.Filter<Track>("Tracks", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Track>(ListFilters.Subject.Track, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    OrDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Track>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    OrDefs.Add(stat);
                }
                else if (property.Contains("TrackArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Track>.Filter.ElemMatch(x => x.TrackArtists, artist => artist._id == value);
                        OrDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "TrackArtists.Name"), so artist names are searchable like any other text field.
                        OrDefs.Add(Builders<Track>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        OrDefs.Add(Builders<Track>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        OrDefs.Add(Builders<Track>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        OrDefs.Add(Builders<Track>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        OrDefs.Add(Builders<Track>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        OrDefs.Add(Builders<Track>.Filter.Gt(property, value));
                    }
                }
            }

            FilterDefinition<Track> combinedFilter = null;
            foreach (var filter in AndDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Track>.Filter.And(combinedFilter, filter);
                }
            }
            foreach (var filter in OrDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Track>.Filter.Or(combinedFilter, filter);
                }
            }

            try
            {
                reportTotal?.Invoke(TracksCollection.CountDocuments(combinedFilter));
                SortDefinition<Track> sortDefinition = null;
                bool needsAggregate = false;
                switch (sort)
                {
                    case "NameDesc":
                        sortDefinition = Builders<Track>.Sort.Descending(x => x.Name);
                        break;
                    case "NameAsc":
                        sortDefinition = Builders<Track>.Sort.Ascending(x => x.Name);
                        break;
                    case "DateAddedDesc":
                        sortDefinition = Builders<Track>.Sort.Descending(x => x.DateAdded).Descending(x => x.LastModified).Ascending(x => x.Name); // one scan stamps every track alike: the file date tells them apart
                        break;
                    case "DateAddedAsc":
                        sortDefinition = Builders<Track>.Sort.Ascending(x => x.DateAdded).Ascending(x => x.LastModified).Ascending(x => x.Name); // one scan stamps every track alike: the file date tells them apart
                        break;
                    case "ReleaseDateDesc":
                        sortDefinition = Builders<Track>.Sort.Descending(x => x.ReleaseDate).Ascending(x => x.Name);
                        break;
                    case "ReleaseDateAsc":
                        sortDefinition = Builders<Track>.Sort.Ascending(x => x.ReleaseDate).Ascending(x => x.Name);
                        break;
                    case "RatingDesc":
                    case "PlayCountDesc":
                        needsAggregate = true;
                        break;
                    case "RatingAsc":
                    case "PlayCountAsc":
                        needsAggregate = true;
                        break;
                    case "AlbumPositionAsc":
                        sortDefinition = Builders<Track>.Sort.Ascending(x => x.Disc).Ascending(x=>x.Position);
                        break;
                    case "AlbumPositionDesc":
                        sortDefinition = Builders<Track>.Sort.Descending(x => x.Disc).Descending(x=>x.Position);
                        break;
                }

                if (needsAggregate)
                {
                    // Unplayed items stay in (as 0 plays): "Least played" starts with what you have never played.
                    var responseTrackProjection = new BsonDocument {
                        { "_id", 1 },
                        { "Album", 1 },
                        { "Position", 1 },
                        { "Disc", 1 },
                        { "Format", 1 },
                        { "Bitrate", 1 },
                        { "SampleRate", 1 },
                        { "Channels", 1 },
                        { "BitsPerSample", 1 },
                        { "MusicBrainzID", 1 },
                        { "ISRC", 1 },
                        { "Year", 1 },
                        { "Name", 1 },
                        { "Duration", 1 },
                        { "nextTrack", 1 },
                        { "SkipCounts", 1 },
                        { "Ratings", 1 },
                        { "TrackArtCount", 1 },
                        { "TrackArtDefault", 1 },
                        { "ServerURL", 1 },
                        { "LastModified", 1 },
                        { "DateAdded", 1 },
                        { "ReleaseDate", 1 },
                        { "Chapters", 1 },
                        { "TrackGenres", 1 },
                        { "TrackArtists", 1 },
                        { "PlayCounts", 1 },
                        { "SortValue", new BsonDocument("$let", new BsonDocument {
                            { "vars", new BsonDocument("filteredItems", new BsonDocument("$filter", new BsonDocument {
                                { "input", sort.StartsWith("Rating") ? "$Ratings" : "$PlayCounts" },
                                { "as", "item" },
                                { "cond", new BsonDocument("$eq", new BsonArray { "$$item.UserId", UserId }) }
                            })) },
                            { "in", new BsonDocument("$ifNull", new BsonArray { new BsonDocument("$arrayElemAt", new BsonArray { "$$filteredItems.Value", 0 }), 0 }) }
                        }) }
                    };
                    var projection = Builders<BsonDocument>.Projection.Include("Album")
                    .Include("Position")
                    .Include("Disc")
                    .Include("Format")
                    .Include("Bitrate")
                    .Include("SampleRate")
                    .Include("Channels")
                    .Include("BitsPerSample")
                    .Include("MusicBrainzID")
                    .Include("ISRC")
                    .Include("Year")
                    .Include("Name")
                    .Include("Duration")
                    .Include("nextTrack")
                    .Include("PlayCounts")
                    .Include("SkipCounts")
                    .Include("Ratings")
                    .Include("TrackArtCount")
                    .Include("TrackArtDefault")
                    .Include("ServerURL")
                    .Include("LastModified")
                    .Include("DateAdded")
                    .Include("ReleaseDate")
                    .Include("Chapters")
                    .Include("TrackGenres")
                    .Include("TrackArtists")
                    .Include("_id");
                    switch (sort)
                    {
                        case "RatingDesc":
                        case "PlayCountDesc":
                            var pipeline = TracksCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseTrackProjection)
                                            .Sort(new BsonDocument { { "SortValue", -1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Track>(projection);

                            return pipeline.ToList();
                        case "RatingAsc":
                        case "PlayCountAsc":
                            var pipelineAsc = TracksCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseTrackProjection)
                                            .Sort(new BsonDocument { { "SortValue", 1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Track>(projection);

                            return pipelineAsc.ToList();
                    }
                }

                if (page == -1 || count == -1)
                {
                    return TracksCollection.Find(combinedFilter)
                                           .Sort(sortDefinition)
                                           .ToList();
                }
                return TracksCollection.Find(combinedFilter)
                                       .Skip(page * count)
                                       .Sort(sortDefinition)
                                       .Limit(count)
                                       .ToList();
            }
            catch (Exception)
            {

            }
            return null;
        }

        public static List<Album> FindAlbums(List<string> AndFilters, List<string> OrFilters, string UserId, int page, int count, string sort = "NameAsc", Action<long>? reportTotal = null)
        {
            if (AndFilters == null)
            {
                AndFilters = new List<string>();
            }

            if (OrFilters == null)
            {
                OrFilters = new List<string>();
            }

            if (AndFilters.Count() == 0 && OrFilters.Count() == 0)
            {
                return new List<Album>();
            }

            var mongoClient = StateManager.DbClient;
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var AlbumsCollection = mongoDatabase.GetCollection<Album>("Albums");
            var PlaylistsCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            List<FilterDefinition<Album>> AndDefs = new List<FilterDefinition<Album>>();
            foreach (var filter in AndFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    AndDefs.Add(FuzzyText.Filter<Album>("Albums", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Album>(ListFilters.Subject.Album, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    AndDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Album>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    AndDefs.Add(stat);
                }
                else if (property.Contains("Playlist"))
                {
                    //if (type == "Contains")
                    //{
                    //    var playlist = PlaylistsCollection.Find(Builders<Playlist>.Filter.Eq(x => x._id, value)).FirstOrDefault();
                    //    if (playlist == null)
                    //    {
                    //        continue;
                    //    }
                    //
                    //    var tracks = playlist.Tracks.Select(x => x._id).ToList();
                    //    AndDefs.Add(Builders<Album>.Filter.AnyIn(x => x.Tracks.Select(x=>x._id), tracks));
                    //}
                }
                else if (property.Contains("AlbumArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Album>.Filter.ElemMatch(x => x.AlbumArtists, artist => artist._id == value);
                        AndDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "AlbumArtists.Name"), so artist names are searchable like any other text field.
                        AndDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else if (property.Contains("ContributingArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Album>.Filter.ElemMatch(x => x.ContributingArtists, artist => artist._id == value);
                        AndDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "ContributingArtists.Name"), so artist names are searchable like any other text field.
                        AndDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        AndDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        AndDefs.Add(Builders<Album>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        AndDefs.Add(Builders<Album>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        AndDefs.Add(Builders<Album>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        AndDefs.Add(Builders<Album>.Filter.Gt(property, value));
                    }
                }
            }

            List<FilterDefinition<Album>> OrDefs = new List<FilterDefinition<Album>>();
            foreach (var filter in OrFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    OrDefs.Add(FuzzyText.Filter<Album>("Albums", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Album>(ListFilters.Subject.Album, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    OrDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Album>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    OrDefs.Add(stat);
                }
                else if (property.Contains("Playlist"))
                {
                    //if (type == "Contains")
                    //{
                    //    var playlist = PlaylistsCollection.Find(Builders<Playlist>.Filter.Eq(x => x._id, value)).FirstOrDefault();
                    //    if (playlist == null)
                    //    {
                    //        continue;
                    //    }
                    //
                    //    var tracks = playlist.Tracks.Select(x => x._id).ToList();
                    //    OrDefs.Add(Builders<Album>.Filter.AnyIn(x => x.Tracks.Select(x => x._id), tracks));
                    //}
                }
                else if (property.Contains("AlbumArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Album>.Filter.ElemMatch(x => x.AlbumArtists, artist => artist._id == value);
                        OrDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "AlbumArtists.Name"), so artist names are searchable like any other text field.
                        OrDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else if (property.Contains("ContributingArtists"))
                {
                    if (type == "Eq")
                    {
                        var f = Builders<Album>.Filter.ElemMatch(x => x.ContributingArtists, artist => artist._id == value);
                        OrDefs.Add(f);
                    }
                    else if (type == "Contains")
                    {
                        // Name match (e.g. "ContributingArtists.Name"), so artist names are searchable like any other text field.
                        OrDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                }
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        OrDefs.Add(Builders<Album>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        OrDefs.Add(Builders<Album>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        OrDefs.Add(Builders<Album>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        OrDefs.Add(Builders<Album>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        OrDefs.Add(Builders<Album>.Filter.Gt(property, value));
                    }
                }
            }

            FilterDefinition<Album> combinedFilter = null;
            foreach (var filter in AndDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Album>.Filter.And(combinedFilter, filter);
                }
            }
            foreach (var filter in OrDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Album>.Filter.Or(combinedFilter, filter);
                }
            }

            try
            {
                reportTotal?.Invoke(AlbumsCollection.CountDocuments(combinedFilter));
                SortDefinition<Album> sortDefinition = null;
                bool needsAggregate = false;
                switch (sort)
                {
                    case "NameDesc":
                        sortDefinition = Builders<Album>.Sort.Descending(x => x.Name);
                        break;
                    case "NameAsc":
                        sortDefinition = Builders<Album>.Sort.Ascending(x => x.Name);
                        break;
                    case "DateAddedDesc":
                        sortDefinition = Builders<Album>.Sort.Descending(x => x.DateAdded).Ascending(x => x.Name);
                        break;
                    case "DateAddedAsc":
                        sortDefinition = Builders<Album>.Sort.Ascending(x => x.DateAdded).Ascending(x => x.Name);
                        break;
                    case "ReleaseDateDesc":
                        sortDefinition = Builders<Album>.Sort.Descending(x => x.ReleaseDate).Ascending(x => x.Name);
                        break;
                    case "ReleaseDateAsc":
                        sortDefinition = Builders<Album>.Sort.Ascending(x => x.ReleaseDate).Ascending(x => x.Name);
                        break;
                    case "RatingDesc":
                    case "PlayCountDesc":
                        needsAggregate = true;
                        break;
                    case "RatingAsc":
                    case "PlayCountAsc":
                        needsAggregate = true;
                        break;
                }

                if (needsAggregate)
                {
                    // Unplayed items stay in (as 0 plays): "Least played" starts with what you have never played.
                    var responseAlbumProjection = new BsonDocument {
                        { "_id", 1 },
                        { "TotalDiscs", 1 },
                        { "TotalTracks", 1 },
                        { "Name", 1 },
                        { "Bio", 1 },
                        { "Publisher", 1 },
                        { "ReleaseStatus", 1 },
                        { "ReleaseType", 1 },
                        { "SkipCounts", 1 },
                        { "Ratings", 1 },
                        { "ServerURL", 1 },
                        { "DateAdded", 1 },
                        { "ReleaseDate", 1 },
                        { "AlbumArtCount", 1 },
                        { "AlbumArtDefault", 1 },
                        { "AlbumGenres", 1 },
                        { "AlbumArtists", 1 },
                        { "ContributingArtists", 1 },
                        { "PlayCounts", 1 },
                        { "SortValue", new BsonDocument("$let", new BsonDocument {
                            { "vars", new BsonDocument("filteredItems", new BsonDocument("$filter", new BsonDocument {
                                { "input", sort.StartsWith("Rating") ? "$Ratings" : "$PlayCounts" },
                                { "as", "item" },
                                { "cond", new BsonDocument("$eq", new BsonArray { "$$item.UserId", UserId }) }
                            })) },
                            { "in", new BsonDocument("$ifNull", new BsonArray { new BsonDocument("$arrayElemAt", new BsonArray { "$$filteredItems.Value", 0 }), 0 }) }
                        }) }
                    };
                    var projection = Builders<BsonDocument>.Projection
                        .Include("_id")
                        .Include("TotalDiscs")
                        .Include("TotalTracks")
                        .Include("Name")
                        .Include("Bio")
                        .Include("Publisher")
                        .Include("ReleaseStatus")
                        .Include("ReleaseType")
                        .Include("PlayCounts")
                        .Include("SkipCounts")
                        .Include("Ratings")
                        .Include("ServerURL")
                        .Include("DateAdded")
                        .Include("ReleaseDate")
                        .Include("AlbumArtCount")
                        .Include("AlbumArtDefault")
                        .Include("AlbumGenres")
                        .Include("AlbumArtists")
                        .Include("ContributingArtists");

                    switch (sort)
                    {
                        case "RatingDesc":
                        case "PlayCountDesc":
                            var pipeline = AlbumsCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseAlbumProjection)
                                            .Sort(new BsonDocument { { "SortValue", -1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Album>(projection);

                            return pipeline.ToList();
                        case "RatingAsc":
                        case "PlayCountAsc":
                            var pipelineAsc = AlbumsCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseAlbumProjection)
                                            .Sort(new BsonDocument { { "SortValue", 1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Album>(projection);

                            return pipelineAsc.ToList();
                    }
                }

                if (page == -1 || count == -1)
                {
                    return AlbumsCollection.Find(combinedFilter)
                                           .Sort(sortDefinition)
                                           .ToList();
                }
                return AlbumsCollection.Find(combinedFilter)
                                        .Sort(sortDefinition)
                                        .Skip(page * count)
                                        .Limit(count)
                                        .ToList();
            }
            catch (Exception)
            {

            }
            return null;
        }
        public static List<Artist> FindArtists(List<string> AndFilters, List<string> OrFilters, string UserId, int page, int count, string sort = "NameAsc", Action<long>? reportTotal = null)
        {
            if (AndFilters == null)
            {
                AndFilters = new List<string>();
            }

            if (OrFilters == null)
            {
                OrFilters = new List<string>();
            }

            if (AndFilters.Count() == 0 && OrFilters.Count() == 0)
            {
                return new List<Artist>();
            }

            var mongoClient = StateManager.DbClient;
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ArtistsCollection = mongoDatabase.GetCollection<Artist>("Artists");
            var PlaylistsCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            List<FilterDefinition<Artist>> AndDefs = new List<FilterDefinition<Artist>>();
            foreach (var filter in AndFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    AndDefs.Add(FuzzyText.Filter<Artist>("Artists", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Artist>(ListFilters.Subject.Artist, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    AndDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Artist>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    AndDefs.Add(stat);
                }
                //else if (property.Contains("Playlist"))
                //{
                //    if (type == "Contains")
                //    {
                //        var playlist = PlaylistsCollection.Find(Builders<Playlist>.Filter.Eq(x => x._id, value)).FirstOrDefault();
                //        if (playlist == null)
                //        {
                //            continue;
                //        }
                //
                //        var tracks = playlist.Tracks.Select(x => x._id).ToList();
                //        AndDefs.Add(Builders<Artist>.Filter.AnyIn(x => x.Tracks.Select(x => x._id), tracks));
                //    }
                //}
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        AndDefs.Add(Builders<Artist>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        AndDefs.Add(Builders<Artist>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        AndDefs.Add(Builders<Artist>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        AndDefs.Add(Builders<Artist>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        AndDefs.Add(Builders<Artist>.Filter.Gt(property, value));
                    }
                }
            }

            List<FilterDefinition<Artist>> OrDefs = new List<FilterDefinition<Artist>>();
            foreach (var filter in OrFilters)
            {
                if (!TryParseFilter(filter, out var property, out var type, out var parsedValue)) return null;
                object value = parsedValue;

                if (type == "Matches")
                {
                    // Typo-tolerant text match ("tge" finds "The"); see FuzzyText.
                    if (IsUserStat(property) || ListFilters.Handles(property) || property.Contains("Date") || property.Contains("Modified"))
                    {
                        return null;
                    }
                    OrDefs.Add(FuzzyText.Filter<Artist>("Artists", property, parsedValue));
                }
                else if (ListFilters.Handles(property))
                {
                    // Last played, and in / not in a playlist or collection.
                    var special = ListFilters.Build<Artist>(ListFilters.Subject.Artist, property, type, parsedValue, UserId);
                    if (special == null)
                    {
                        return null;
                    }
                    OrDefs.Add(special);
                }
                else if (IsUserStat(property))
                {
                    var stat = UserStatFilter<Artist>(property, type, value.ToString(), UserId);
                    if (stat == null)
                    {
                        return null;
                    }
                    OrDefs.Add(stat);
                }
                //else if (property.Contains("Playlist"))
                //{
                //    if (type == "Contains")
                //    {
                //        var playlist = PlaylistsCollection.Find(Builders<Playlist>.Filter.Eq(x => x._id, value)).FirstOrDefault();
                //        if (playlist == null)
                //        {
                //            continue;
                //        }
                //
                //        var tracks = playlist.Tracks.Select(x => x._id).ToList();
                //        OrDefs.Add(Builders<Artist>.Filter.AnyIn(x => x.Tracks.Select(x => x._id), tracks));
                //    }
                //}
                else
                {
                    if (property.Contains("Date") || property.Contains("Modified"))
                    {
                        try
                        {
                            value = DateTime.Parse(value.ToString());
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }
                    if (type == "Contains")
                    {
                        OrDefs.Add(Builders<Artist>.Filter.Regex(property, new BsonRegularExpression(Regex.Escape(value.ToString()), "i")));
                    }
                    else if (type == "Eq")
                    {
                        OrDefs.Add(Builders<Artist>.Filter.Eq(property, value));
                    }
                    else if (type == "NotEq")
                    {
                        OrDefs.Add(Builders<Artist>.Filter.Ne(property, value));
                    }
                    else if (type == "Lt")
                    {
                        OrDefs.Add(Builders<Artist>.Filter.Lt(property, value));
                    }
                    else if (type == "Gt")
                    {
                        OrDefs.Add(Builders<Artist>.Filter.Gt(property, value));
                    }
                }
            }

            FilterDefinition<Artist> combinedFilter = null;
            foreach (var filter in AndDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Artist>.Filter.And(combinedFilter, filter);
                }
            }
            foreach (var filter in OrDefs)
            {
                if (combinedFilter == null)
                {
                    combinedFilter = filter;
                }
                else
                {
                    combinedFilter = Builders<Artist>.Filter.Or(combinedFilter, filter);
                }
            }

            try
            {
                reportTotal?.Invoke(ArtistsCollection.CountDocuments(combinedFilter));
                SortDefinition<Artist> sortDefinition = null;
                bool needsAggregate = false;
                switch (sort)
                {
                    case "NameDesc":
                        sortDefinition = Builders<Artist>.Sort.Descending(x => x.Name);
                        break;
                    case "NameAsc":
                        sortDefinition = Builders<Artist>.Sort.Ascending(x => x.Name);
                        break;
                    case "DateAddedDesc":
                        sortDefinition = Builders<Artist>.Sort.Descending(x => x.DateAdded).Ascending(x => x.Name);
                        break;
                    case "DateAddedAsc":
                        sortDefinition = Builders<Artist>.Sort.Ascending(x => x.DateAdded).Ascending(x => x.Name);
                        break;
                    case "RatingDesc":
                    case "PlayCountDesc":
                        needsAggregate = true;
                        break;
                    case "RatingAsc":
                    case "PlayCountAsc":
                        needsAggregate = true;
                        break;
                }

                if (needsAggregate)
                {
                    // Unplayed items stay in (as 0 plays): "Least played" starts with what you have never played.
                    var responseAlbumProjection = new BsonDocument {
                        { "_id", 1 },
                        { "Name", 1 },
                        { "Bio", 1 },
                        { "ArtistPfpArtCount", 1 },
                        { "ArtistBannerArtCount", 1 },
                        { "ArtistPfpDefault", 1 },
                        { "ArtistBannerArtDefault", 1 },
                        { "ArtistLogoArtCount", 1 },
                        { "ArtistLogoDefault", 1 },
                        { "ArtistLandscapeArtCount", 1 },
                        { "ArtistLandscapeDefault", 1 },
                        { "SkipCounts", 1 },
                        { "Ratings", 1 },
                        { "ServerURL", 1 },
                        { "Genres", 1 },
                        { "DateAdded", 1 },
                        { "PlayCounts", 1 },
                        { "SortValue", new BsonDocument("$let", new BsonDocument {
                            { "vars", new BsonDocument("filteredItems", new BsonDocument("$filter", new BsonDocument {
                                { "input", sort.StartsWith("Rating") ? "$Ratings" : "$PlayCounts" },
                                { "as", "item" },
                                { "cond", new BsonDocument("$eq", new BsonArray { "$$item.UserId", UserId }) }
                            })) },
                            { "in", new BsonDocument("$ifNull", new BsonArray { new BsonDocument("$arrayElemAt", new BsonArray { "$$filteredItems.Value", 0 }), 0 }) }
                        }) }
                    };
                    var projection = Builders<BsonDocument>.Projection
                        .Include("_id")
                        .Include("Name")
                        .Include("Bio")
                        .Include("ArtistPfpArtCount")
                        .Include("ArtistBannerArtCount")
                        .Include("ArtistPfpDefault")
                        .Include("ArtistBannerArtDefault")
                        .Include("ArtistLogoArtCount")
                        .Include("ArtistLogoDefault")
                        .Include("ArtistLandscapeArtCount")
                        .Include("ArtistLandscapeDefault")
                        .Include("PlayCounts")
                        .Include("SkipCounts")
                        .Include("Ratings")
                        .Include("ServerURL")
                        .Include("Genres")
                        .Include("DateAdded");
                    switch (sort)
                    {
                        case "RatingDesc":
                        case "PlayCountDesc":
                            var pipeline = ArtistsCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseAlbumProjection)
                                            .Sort(new BsonDocument { { "SortValue", -1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Artist>(projection);

                            return pipeline.ToList();
                        case "RatingAsc":
                        case "PlayCountAsc":
                            var pipelineAsc = ArtistsCollection.Aggregate(SortToDisk)
                                            .Match(combinedFilter)
                                            .Project(responseAlbumProjection)
                                            .Sort(new BsonDocument { { "SortValue", 1 }, { "Name", 1 }, { "_id", 1 } })
                                            .Skip(page * count)
                                            .Limit(count)
                                            .Project<Artist>(projection);

                            return pipelineAsc.ToList();
                    }
                }

                if (page == -1 || count == -1)
                {
                    return ArtistsCollection.Find(combinedFilter)
                                           .Sort(sortDefinition)
                                           .ToList();
                }
                return ArtistsCollection.Find(combinedFilter)
                                        .Sort(sortDefinition)
                                        .Skip(page * count)
                                        .Limit(count)
                                        .ToList();
            }
            catch (Exception)
            {

            }
            return null;
        }

    }
}
