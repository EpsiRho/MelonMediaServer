using Melon.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SharpCompress.Common;
using static System.Net.Mime.MediaTypeNames;
using System.Drawing;
using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using MongoDB.Bson.Serialization;
using System.Collections.Generic;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/discover")]
    public class DiscoverController : ControllerBase
    {
        private readonly ILogger<DiscoverController> _logger;

        public DiscoverController(ILogger<DiscoverController> logger)
        {
            _logger = logger;
        }

        [Authorize(Roles = "Admin,User")]
        [HttpGet("tracks")]
        public ObjectResult DiscoverTracks([FromQuery] List<string> ids, bool orderByFavorites = false, bool orderByDiscovery = false, int count = 100,
                                           bool enableTrackLinks = true, bool includeArtists = true, bool includeGenres = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/discover/tracks", curId, new Dictionary<string, object>()
            {
                { "ids", ids },
                { "orderByFavorites", orderByFavorites },
                { "orderByDiscovery", orderByDiscovery },
                { "count", count },
                { "enableTrackLinks", enableTrackLinks },
                { "includeArtists", includeArtists },
                { "includeGenres", includeGenres }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var ArtistsCollection = mongoDatabase.GetCollection<Artist>("Artists");

            HashSet<string> Genres = new HashSet<string>();
            HashSet<string> Artists = new HashSet<string>();
            HashSet<string> NewTrackIds = new HashSet<string>();

            var filter = Builders<Track>.Filter.In(x => x._id, ids);
            var tracks = TracksCollection.Find(filter).ToList();
            foreach (var track in tracks)
            {
                foreach (var genre in track.TrackGenres) { Genres.Add(genre); }
                foreach (var artist in track.TrackArtists) { Artists.Add(artist._id); }
            }
            Genres.Remove("");
            Artists.Remove("");


            if (includeArtists)
            {
                var artistFilter = Builders<Artist>.Filter.In(x => x._id, Artists);
                var artists = ArtistsCollection.Find(artistFilter).ToList();

                HashSet<string> artistIds = new HashSet<string>();
                foreach (var artist in artists)
                {
                    foreach (var a in artist.ConnectedArtists.Select(x => x._id))
                    {
                        artistIds.Add(a);
                    }
                }

                var artistConnectionsFilter = Builders<Artist>.Filter.In(x => x._id, artistIds);
                var connections = ArtistsCollection.Find(artistConnectionsFilter).ToList();

                foreach (var artist in connections)
                {
                    if (!artists.Where(x => x._id == artist._id).Any())
                    {
                        artists.Add(artist);
                    }
                }

                foreach (var artist in artists)
                {
                    var artistTracks = TracksCollection.Find(x => x.TrackArtists.Any(y=>y._id == artist._id)).ToList();
                    foreach (var track in artistTracks)
                    {
                        NewTrackIds.Add(track._id);
                    }
                }
            }
            if (includeGenres)
            {
                var projection = Builders<Track>.Projection.Include(x => x._id);
                var genrefilter = Builders<Track>.Filter.AnyIn(x => x.TrackGenres, Genres);
                var genreBasedTracks = TracksCollection.Find(genrefilter).Project(projection).ToList();

                foreach (var track in genreBasedTracks)
                {
                    NewTrackIds.Add(track["_id"].AsString);
                }
            }

            var finalFilter = Builders<Track>.Filter.In(x => x._id, NewTrackIds);
            var finalTracks = TracksCollection.Find(finalFilter).ToList();

            finalTracks = finalTracks.Where(x => ids.Contains(x._id) == false).ToList();

            string username = User.Identity.Name;
            if (orderByFavorites)
            {
                finalTracks = MelonAPI.ShuffleTracks(finalTracks, username, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
            }
            else if (orderByDiscovery)
            {
                finalTracks = MelonAPI.ShuffleTracks(finalTracks, username, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
            }
            else
            {
                finalTracks = MelonAPI.ShuffleTracks(finalTracks, username, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
            }

            count = count <= finalTracks.Count ? count : finalTracks.Count;

            args.SendEvent("Sent a List of Tracks", 200, Program.mWebApi);
            return new ObjectResult(finalTracks.Slice(0, count).Select(x => new ResponseTrack(x))) { StatusCode = 200 };
            return new ObjectResult("") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("albums")]
        public ObjectResult DiscoverAlbums([FromQuery] List<string> ids, bool shuffle = true, int count = 100, int page = 0,
                                           bool includeArtists = true, bool includeGenres = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/discover/albums", curId, new Dictionary<string, object>()
            {
                { "ids", ids },
                { "shuffle", shuffle },
                { "page", page },
                { "count", count },
                { "includeArtists", includeArtists },
                { "includeGenres", includeGenres }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var AlbumsCollection = mongoDatabase.GetCollection<Album>("Albums");
            var ArtistsCollection = mongoDatabase.GetCollection<Artist>("Artists");

            HashSet<string> Genres = new HashSet<string>();
            HashSet<string> Artists = new HashSet<string>();
            HashSet<string> NewAlbumIds = new HashSet<string>();

            var filter = Builders<Album>.Filter.In(x => x._id, ids);
            var albums = AlbumsCollection.Find(filter).ToList();
            foreach (var track in albums)
            {
                foreach (var genre in track.AlbumGenres) { Genres.Add(genre); }
                foreach (var artist in track.AlbumArtists) { Artists.Add(artist._id); }
                foreach (var artist in track.ContributingArtists) { Artists.Add(artist._id); }
            }
            Genres.Remove("");
            Artists.Remove("");

            List<Album> finalAlbums = new List<Album>();
            if (includeArtists)
            {
                var artistFilter = Builders<Artist>.Filter.In(x => x._id, Artists);
                var artists = ArtistsCollection.Find(artistFilter).ToList();

                HashSet<string> artistIds = new HashSet<string>();
                foreach (var artist in artists)
                {
                    foreach (var a in artist.ConnectedArtists.Select(x => x._id))
                    {
                        artistIds.Add(a);
                    }
                }

                foreach (var artist in artists)
                {
                    var artistReleases = AlbumsCollection.Find(x => x.AlbumArtists.Any(x=>x._id == artist._id)).ToList();
                    foreach (var album in artistReleases)
                    {
                        NewAlbumIds.Add(album._id);
                    }
                    var artistSeenOns = AlbumsCollection.Find(x => x.ContributingArtists.Any(x => x._id == artist._id)).ToList();
                    foreach (var album in artistSeenOns)
                    {
                        NewAlbumIds.Add(album._id);
                    }
                }

                var final = Builders<Album>.Filter.In(x => x._id, NewAlbumIds);
                finalAlbums = AlbumsCollection.Find(final).ToList();
                NewAlbumIds.Clear();

                var artistConnectionsFilter = Builders<Artist>.Filter.In(x => x._id, artistIds);
                var connections = ArtistsCollection.Find(artistConnectionsFilter).ToList();

                foreach (var artist in connections)
                {
                    if (!artists.Where(x => x._id == artist._id).Any())
                    {
                        var artistReleases = AlbumsCollection.Find(x => x.AlbumArtists.Any(x => x._id == artist._id)).ToList();
                        foreach (var album in artistReleases)
                        {
                            NewAlbumIds.Add(album._id);
                        }
                        var artistSeenOns = AlbumsCollection.Find(x => x.ContributingArtists.Any(x => x._id == artist._id)).ToList();
                        foreach (var album in artistSeenOns)
                        {
                            NewAlbumIds.Add(album._id);
                        }
                    }
                }
            }

            if (includeGenres)
            {
                var projection = Builders<Album>.Projection.Include(x => x._id);
                var genrefilter = Builders<Album>.Filter.AnyIn(x => x.AlbumGenres, Genres);
                var genreBasedAlbums = AlbumsCollection.Find(genrefilter).Project(projection).ToList();

                foreach (var album in genreBasedAlbums)
                {
                    NewAlbumIds.Add(album["_id"].AsString);
                }
            }

            var finalFilter = Builders<Album>.Filter.In(x => x._id, NewAlbumIds);
            var exAlbums = AlbumsCollection.Find(finalFilter).ToList();

            finalAlbums.AddRange(exAlbums.Where(x => ids.Contains(x._id) == false).ToList());

            string username = User.Identity.Name;
            if (shuffle)
            {
                Random rng = new Random();
                int n = finalAlbums.Count;
                while (n > 1)
                {
                    n--;
                    int k = rng.Next(n + 1);
                    Album value = finalAlbums[k];
                    finalAlbums[k] = finalAlbums[n];
                    finalAlbums[n] = value;
                }

                // Remove any consecutive tracks from the same artist or album.
                for (int l = 0; l < 5; l++)
                {
                    for (int i = 0; i < finalAlbums.Count() - 1; i++)
                    {
                        if (finalAlbums[i].AlbumArtists.Contains(finalAlbums[i + 1].AlbumArtists[0]) || finalAlbums[i].ContributingArtists == finalAlbums[i + 1].ContributingArtists)
                        {
                            var temp = finalAlbums[i];
                            finalAlbums.RemoveAt(i);
                            var k = rng.Next(0, finalAlbums.Count());
                            finalAlbums.Insert(k, temp);
                        }
                    }
                }
            }

            count = count <= finalAlbums.Count ? count : finalAlbums.Count;
            var end = (count * page) + count <= finalAlbums.Count ? (count * page) + count : finalAlbums.Count;
            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(finalAlbums.Take(new Range(count * page, end)).Select(x => new DbLink(x))) { StatusCode = 200 };
            return new ObjectResult("") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("artists")]
        public ObjectResult DiscoverArtists([FromQuery] List<string> ids, int count = 100, int page = 0, bool shuffle = true,
                                            bool includeConnections = true, bool includeGenres = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/discover/artists", curId, new Dictionary<string, object>()
            {
                { "ids", ids },
                { "shuffle", shuffle },
                { "page", page },
                { "count", count },
                { "includeConnections", includeConnections },
                { "includeGenres", includeGenres }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ArtistsCollection = mongoDatabase.GetCollection<Artist>("Artists");

            HashSet<string> Genres = new HashSet<string>();
            HashSet<DbLink> Artists = new HashSet<DbLink>();

            var filter = Builders<Artist>.Filter.In(x => x._id, ids);
            var artists = ArtistsCollection.Find(filter).ToList();
            foreach (var artist in artists)
            {
                foreach (var genre in artist.Genres) { Genres.Add(genre); }
                foreach (var conn in artist.ConnectedArtists) { Artists.Add(conn); }
            }
            Genres.Remove("");

            Random rng = new Random();
            Dictionary<DbLink, double> finalArtists = new Dictionary<DbLink, double>();
            if (includeConnections)
            {
                foreach (var artist in Artists)
                {
                    finalArtists.TryAdd(artist, 0.2);
                }
            }

            if (includeGenres)
            {
                var genrefilter = Builders<Artist>.Filter.AnyIn(x => x.Genres, Genres);
                var genreBasedArtists = ArtistsCollection.Find(genrefilter).ToList();

                genreBasedArtists = genreBasedArtists.Where(x => ids.Contains(x._id) == false).ToList();
                foreach (var artist in genreBasedArtists)
                {
                    finalArtists.TryAdd(new DbLink(artist), 0.0);
                }
            }

            string username = User.Identity.Name;
            count = count <= finalArtists.Count ? count : finalArtists.Count;
            var end = (count * page) + count <= finalArtists.Count ? (count * page) + count : finalArtists.Count;
            if (shuffle)
            {
                var shuffledArtists = finalArtists.OrderByDescending(item => item.Value + rng.NextDouble())
                                           .Select(item => item)
                                           .ToList();

                return new ObjectResult(shuffledArtists.Take(new Range(count * page, end)).Select(x => x.Key)) { StatusCode = 200 };
            }

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(finalArtists.Take(new Range(count * page, end)).Select(x => x.Key)) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("time")]
        public ObjectResult DiscoverTimeBasedTracks(string time, int span = 5, int count = 100, bool enableTrackLinks = true, bool includeArtists = true, bool includeGenres = true,
                                                    bool includeRecent = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/discover/time", curId, new Dictionary<string, object>()
            {
                { "time", time },
                { "span", span },
                { "count", count },
                { "enableTrackLinks", enableTrackLinks },
                { "includeArtists", includeArtists },
                { "includeGenres", includeGenres },
                { "includeRecent", includeRecent }
            });

            if (!DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var requested))
            {
                args.SendEvent("Invalid time", 400, Program.mWebApi);
                return new ObjectResult("Invalid time") { StatusCode = 400 };
            }
            if (count <= 0)
            {
                args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
                return new ObjectResult(new List<DbLink>()) { StatusCode = 200 };
            }

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TracksCollection = mongoDatabase.GetCollection<BsonDocument>("Tracks");
            var ArtistsCollection = mongoDatabase.GetCollection<BsonDocument>("Artists");
            var StatsCollection = mongoDatabase.GetCollection<BsonDocument>("Stats");

            // This user's plays from the last `span` days. The user and date filters run in Mongo
            // (indexed on UserId + LogDate); only the time-of-day window is checked here.
            var ts = requested.UtcDateTime;
            var statFilter = new BsonDocument
            {
                { "UserId", curId ?? "" },
                { "Type", "Play" },
                { "LogDate", new BsonDocument { { "$gte", ts.AddDays(-span) }, { "$lte", ts } } }
            };
            var statProjection = new BsonDocument { { "TrackId", 1 }, { "ArtistIds", 1 }, { "Genres", 1 }, { "LogDate", 1 } };
            var stats = StatsCollection.Find(statFilter).Project(statProjection).ToList();

            var windowStart = ts.TimeOfDay - TimeSpan.FromMinutes(30);
            var windowEnd = ts.TimeOfDay + TimeSpan.FromMinutes(30);
            bool InWindow(DateTime d)
            {
                var t = d.TimeOfDay;
                if (windowStart < TimeSpan.Zero) return t >= windowStart + TimeSpan.FromDays(1) || t < windowEnd;
                if (windowEnd > TimeSpan.FromDays(1)) return t >= windowStart || t < windowEnd - TimeSpan.FromDays(1);
                return t >= windowStart && t < windowEnd;
            }

            HashSet<string> genres = new HashSet<string>();
            HashSet<string> artists = new HashSet<string>();
            HashSet<string> recentIds = new HashSet<string>();
            foreach (var stat in stats)
            {
                if (!stat.TryGetValue("LogDate", out var ld) || !ld.IsValidDateTime || !InWindow(ld.ToUniversalTime())) continue;
                if (stat.TryGetValue("TrackId", out var tid) && tid.IsString && tid.AsString != "") recentIds.Add(tid.AsString);
                if (stat.TryGetValue("ArtistIds", out var aids) && aids.IsBsonArray)
                    foreach (var a in aids.AsBsonArray) if (a.IsString && a.AsString != "") artists.Add(a.AsString);
                if (stat.TryGetValue("Genres", out var gs) && gs.IsBsonArray)
                    foreach (var g in gs.AsBsonArray) if (g.IsString && g.AsString != "") genres.Add(g.AsString);
            }

            // Candidate ids with a weight; lower sorts earlier. Recent plays get 0, related tracks 0.2.
            Dictionary<string, double> candidates = new Dictionary<string, double>();
            var idOnly = new BsonDocument("_id", 1);

            if (includeArtists && artists.Count > 0)
            {
                var connected = ArtistsCollection.Find(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(artists))))
                                                 .Project(new BsonDocument("ConnectedArtists._id", 1)).ToList();
                foreach (var artist in connected)
                {
                    if (artist.TryGetValue("ConnectedArtists", out var ca) && ca.IsBsonArray)
                        foreach (var c in ca.AsBsonArray)
                            if (c.IsBsonDocument && c.AsBsonDocument.TryGetValue("_id", out var cid) && cid.IsString) artists.Add(cid.AsString);
                }

                var artistTracks = TracksCollection.Find(new BsonDocument("TrackArtists._id", new BsonDocument("$in", new BsonArray(artists))))
                                                   .Project(idOnly).ToList();
                foreach (var t in artistTracks) candidates.TryAdd(t["_id"].AsString, 0.2);
            }

            if (includeGenres && genres.Count > 0)
            {
                var genreTracks = TracksCollection.Find(new BsonDocument("TrackGenres", new BsonDocument("$in", new BsonArray(genres))))
                                                  .Project(idOnly).ToList();
                foreach (var t in genreTracks) candidates.TryAdd(t["_id"].AsString, 0.2);
            }

            if (includeRecent)
            {
                foreach (var id in recentIds) candidates[id] = 0.0;
            }

            // Pick ids first, then load only the fields needed for those.
            Random rng = new Random();
            var pickedIds = candidates.OrderBy(x => rng.NextDouble() + x.Value).Take(count).Select(x => x.Key).ToList();

            var trackProjection = new BsonDocument { { "_id", 1 }, { "Name", 1 }, { "nextTrack", 1 } };
            var loaded = TracksCollection.Find(new BsonDocument("_id", new BsonDocument("$in", new BsonArray(pickedIds))))
                                         .Project(trackProjection).ToList()
                                         .ToDictionary(x => x["_id"].AsString);
            List<BsonDocument> shuffledList = pickedIds.Where(loaded.ContainsKey).Select(x => loaded[x]).ToList();

            if (enableTrackLinks)
            {
                // A linked track (nextTrack) that made the list gets moved right after the track it follows.
                var index = new Dictionary<string, int>();
                for (int i = 0; i < shuffledList.Count; i++) index[shuffledList[i]["_id"].AsString] = i;
                for (int i = 0; i < shuffledList.Count - 1; i++)
                {
                    var next = shuffledList[i].GetValue("nextTrack", BsonNull.Value);
                    if (!next.IsString || next.AsString == "" || !index.TryGetValue(next.AsString, out int j) || j == i + 1) continue;
                    var temp = shuffledList[i + 1];
                    shuffledList[i + 1] = shuffledList[j];
                    shuffledList[j] = temp;
                    index[shuffledList[i + 1]["_id"].AsString] = i + 1;
                    index[shuffledList[j]["_id"].AsString] = j;
                }
            }

            args.SendEvent("Sent a List of DbLinks", 200, Program.mWebApi);
            return new ObjectResult(shuffledList.Select(x => new DbLink()
            {
                _id = x["_id"].AsString,
                Name = x.GetValue("Name", "").IsString ? x["Name"].AsString : ""
            })) { StatusCode = 200 };
        }
    }
}
