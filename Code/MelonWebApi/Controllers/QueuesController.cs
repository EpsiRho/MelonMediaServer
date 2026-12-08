using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson.Serialization;
using MongoDB.Bson;
using System.Data;
using MongoDB.Driver;
using Melon.LocalClasses;
using System.Diagnostics;
using Melon.Models;
using System.Security.Cryptography;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/queues")]
    public class QueuesController : ControllerBase
    {
        private readonly ILogger<QueuesController> _logger;

        public QueuesController(ILogger<QueuesController> logger)
        {
            _logger = logger;
        }

        [Authorize(Roles = "Admin,User")]
        [HttpPost("create")]
        public ObjectResult CreateQueueFromIDs(string name, [FromQuery] List<string> ids, string shuffle = "none", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/create", curId, new Dictionary<string, object>()
                {
                    { "ids", ids },
                    { "name", name },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            PlayQueue queue = new PlayQueue();
            queue._id = ObjectId.GenerateNewId().ToString();
            queue.Name = name;
            queue.Owner = curId;
            queue.PublicViewing = false;
            queue.PublicEditing = false;
            queue.Editors = new List<string>();
            queue.Viewers = new List<string>();
            queue.Tracks = new List<DbLink>();
            queue.CurPosition = 0;
            queue.LastListen = DateTime.Now.ToUniversalTime();

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, queue._id);

            List<Track> fullTracks = TCollection.Find(Builders<Track>.Filter.In(x => x._id, ids)).ToList();
            if(fullTracks.Count() == 0)
            {
                args.SendEvent("No tracks found.", 404, Program.mWebApi);
                return new ObjectResult("No tracks found.") { StatusCode = 404 };
            }


            List<Track> tracks = new List<Track>();
            foreach (var t in ids)
            {
                Track track = fullTracks.Where(x => x._id == t).FirstOrDefault();
                if (track != null) tracks.Add(track); // skip tracks no longer in the library
            }

            var preShuffleOrder = tracks.Where(x => x != null).Select(x => x._id).ToList();
            switch (shuffle)
            {
                case "none":
                    break;
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }
            
            queue.Tracks = tracks.Select(x=>new DbLink(x)).ToList();
            queue.TrackCount = tracks.Count;
            queue.OriginalTrackOrder = preShuffleOrder;
            queue.ShuffleMode = string.IsNullOrEmpty(shuffle) || shuffle.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : shuffle;
            QCollection.InsertOne(queue);

            args.SendEvent("Queue Created", 200, Program.mWebApi);
            return new ObjectResult(queue._id) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("create-from-albums")]
        public ObjectResult CreateQueueAlbums(string name, [FromQuery] List<string> ids, string shuffle = "none", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/create-from-albums", curId, new Dictionary<string, object>()
                {
                    { "ids", ids },
                    { "name", name },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var ACollection = mongoDatabase.GetCollection<Album>("Albums");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            PlayQueue queue = new PlayQueue();
            queue._id = ObjectId.GenerateNewId().ToString();
            queue.Name = name;
            queue.Owner = curId;
            queue.PublicViewing = false;
            queue.PublicEditing = false;
            queue.Editors = new List<string>();
            queue.Viewers = new List<string>();
            queue.Tracks = new List<DbLink>();
            queue.CurPosition = 0;
            queue.LastListen = DateTime.Now.ToUniversalTime();

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, queue._id);
            List<Track> tracks = new List<Track>();
            foreach (var id in ids)
            {
                var aFilter = Builders<Album>.Filter.Eq(x=>x._id, id);
                var album = ACollection.Find(aFilter).FirstOrDefault();
                if(album != null)
                {
                    var filter = Builders<Track>.Filter.Eq(x => x.Album._id, id);
                    var trackProjection = Builders<Track>.Projection.Exclude(x => x.Path)
                                                            .Exclude(x => x.LyricsPath);
                    var trackDocs = TCollection.Find(filter).Project(trackProjection)
                                                    .SortBy(track => track.Disc).ThenBy(track => track.Position)
                                                    .ToList();

                    var foundTracks = trackDocs.Select(x => BsonSerializer.Deserialize<Track>(x)).ToList();
                    foreach (var t in foundTracks)
                    {
                        tracks.Add(t);
                    }
                }
                else
                {
                    args.SendEvent("One or more Albums not found.", 404, Program.mWebApi);
                    return new ObjectResult("One or more Albums not found.") { StatusCode = 404 };
                }
            }

            var preShuffleOrder = tracks.Where(x => x != null).Select(x => x._id).ToList();
            switch (shuffle)
            {
                case "none":
                    break;
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }

            queue.Tracks = tracks.Select(x => new DbLink(x)).ToList();
            queue.TrackCount = tracks.Count;
            queue.OriginalTrackOrder = preShuffleOrder;
            queue.ShuffleMode = string.IsNullOrEmpty(shuffle) || shuffle.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : shuffle;
            QCollection.InsertOne(queue);

            args.SendEvent("Queue Created", 200, Program.mWebApi);
            return new ObjectResult(queue._id) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("create-from-artists")]
        public ObjectResult CreateQueueArtists(string name, [FromQuery] List<string> ids, string shuffle = "none", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/create-from-artists", curId, new Dictionary<string, object>()
                {
                    { "ids", ids },
                    { "name", name },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var ACollection = mongoDatabase.GetCollection<Artist>("Artists");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            PlayQueue queue = new PlayQueue();
            queue._id = ObjectId.GenerateNewId().ToString();
            queue.Name = name;
            queue.Owner = curId;
            queue.PublicViewing = false;
            queue.PublicEditing = false;
            queue.Editors = new List<string>();
            queue.Viewers = new List<string>();
            queue.Tracks = new List<DbLink>();
            queue.CurPosition = 0;
            queue.LastListen = DateTime.Now.ToUniversalTime();


            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, queue._id);
            List<Track> tracks = new List<Track>();
            foreach (var id in ids)
            {
                var aFilter = Builders<Artist>.Filter.Eq(x=>x._id, id);
                var artist = ACollection.Find(aFilter).FirstOrDefault();
                if (artist != null)
                {
                    // AnyIn on "TrackArtists._id" throws (the field isn't an array of ids); match the embedded artist instead.
                    var filter = Builders<Track>.Filter.ElemMatch(x => x.TrackArtists, a => a._id == id);
                    var trackProjection = Builders<Track>.Projection.Exclude(x => x.Path)
                                                            .Exclude(x => x.LyricsPath);
                    var trackDocs = TCollection.Find(filter).Project(trackProjection)
                                                    .SortBy(track => track.Disc).ThenBy(track => track.Position)
                                                    .ToList();

                    var foundTracks = trackDocs.Select(x => BsonSerializer.Deserialize<Track>(x)).ToList();
                    foreach (var t in foundTracks)
                    {
                        tracks.Add(t);
                    }
                }
                else
                {
                    args.SendEvent("One or more Artists not found.", 404, Program.mWebApi);
                    return new ObjectResult("One or more Artists not found.") { StatusCode = 404 };
                }
            }

            var preShuffleOrder = tracks.Where(x => x != null).Select(x => x._id).ToList();
            switch (shuffle)
            {
                case "none":
                    break;
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }

            queue.Tracks = tracks.Select(x => new DbLink(x)).ToList();
            queue.TrackCount = tracks.Count;
            queue.OriginalTrackOrder = preShuffleOrder;
            queue.ShuffleMode = string.IsNullOrEmpty(shuffle) || shuffle.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : shuffle;
            QCollection.InsertOne(queue);

            args.SendEvent("Queue Created", 200, Program.mWebApi);
            return new ObjectResult(queue._id) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("create-from-playlists")]
        public ObjectResult CreateQueuePlaylists(string name, [FromQuery] List<string> ids, string shuffle = "none", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/create-from-playlists", curId, new Dictionary<string, object>()
                {
                    { "ids", ids },
                    { "name", name },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            PlayQueue queue = new PlayQueue();
            queue._id = ObjectId.GenerateNewId().ToString();
            queue.Name = name;
            queue.Owner = curId;
            queue.PublicViewing = false;
            queue.PublicEditing = false;
            queue.Editors = new List<string>();
            queue.Viewers = new List<string>();
            queue.Tracks = new List<DbLink>();
            queue.CurPosition = 0;
            queue.LastListen = DateTime.Now.ToUniversalTime();


            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, queue._id);
            List<Track> tracks = new List<Track>();
            foreach (var id in ids)
            {
                var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
                var playlist = PCollection.Find(pFilter).FirstOrDefault();
                if (playlist != null)
                {
                    var fFilter = Builders<Track>.Filter.In(a => a._id, playlist.Tracks.Select(x => x._id));
                    var fTracks = TCollection.Find(fFilter).ToList();
                    foreach(var t in playlist.Tracks)
                    {
                        Track track = fTracks.Where(x => x._id == t._id).FirstOrDefault();
                        if (track != null) tracks.Add(track); // skip tracks no longer in the library
                    }
                }
                else
                {
                    args.SendEvent("One or more Playlists not found.", 404, Program.mWebApi);
                    return new ObjectResult("One or more Playlists not found.") { StatusCode = 404 };
                }
            }

            var preShuffleOrder = tracks.Where(x => x != null).Select(x => x._id).ToList();
            switch (shuffle)
            {
                case "none":
                    break;
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }

            queue.Tracks = tracks.Select(x => new DbLink(x)).ToList();
            queue.TrackCount = tracks.Count;
            queue.OriginalTrackOrder = preShuffleOrder;
            queue.ShuffleMode = string.IsNullOrEmpty(shuffle) || shuffle.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : shuffle;
            QCollection.InsertOne(queue);

            args.SendEvent("Queue Created", 200, Program.mWebApi);
            return new ObjectResult(queue._id) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("create-from-collections")]
        public ObjectResult CreateQueueCollections(string name, [FromQuery] List<string> ids, string shuffle = "none", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/create-from-collections", curId, new Dictionary<string, object>()
                {
                    { "ids", ids },
                    { "name", name },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var CCollection = mongoDatabase.GetCollection<Collection>("Collections");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            PlayQueue queue = new PlayQueue();
            queue._id = ObjectId.GenerateNewId().ToString();
            queue.Name = name;
            queue.Owner = curId;
            queue.PublicViewing = false;
            queue.PublicEditing = false;
            queue.Editors = new List<string>();
            queue.Viewers = new List<string>();
            queue.Tracks = new List<DbLink>();
            queue.CurPosition = 0;
            queue.LastListen = DateTime.Now.ToUniversalTime();


            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, queue._id);
            List<Track> tracks = new List<Track>();
            foreach (var id in ids)
            {
                var cFilter = Builders<Collection>.Filter.Eq(x=>x._id, id);
                var collection = CCollection.Find(cFilter).FirstOrDefault();
                if (collection != null)
                {
                    var fFilter = Builders<Track>.Filter.In(a => a._id, collection.Tracks.Select(x => x._id));
                    var fTracks = TCollection.Find(fFilter).ToList();
                    foreach(var t in collection.Tracks)
                    {
                        Track track = fTracks.Where(x => x._id == t._id).FirstOrDefault();
                        if (track != null) tracks.Add(track); // skip tracks no longer in the library
                    }
                }
                else
                {
                    args.SendEvent("One or more Collections not found.", 404, Program.mWebApi);
                    return new ObjectResult("One or more Collections not found.") { StatusCode = 404 };
                }
            }

            var preShuffleOrder = tracks.Where(x => x != null).Select(x => x._id).ToList();
            switch (shuffle)
            {
                case "none":
                    break;
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }

            queue.Tracks = tracks.Select(x => new DbLink(x)).ToList();
            queue.TrackCount = tracks.Count;
            queue.OriginalTrackOrder = preShuffleOrder;
            queue.ShuffleMode = string.IsNullOrEmpty(shuffle) || shuffle.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : shuffle;
            QCollection.InsertOne(queue);

            args.SendEvent("Queue Created", 200, Program.mWebApi);
            return new ObjectResult(queue._id) { StatusCode = 200 };
        }
        
        [Authorize(Roles = "Admin,User")]
        [HttpGet("get")]
        public ObjectResult GetQueueFromId(string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/get", curId, new Dictionary<string, object>()
                {
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x=>x._id, id);
            var qProjection = Builders<PlayQueue>.Projection.Exclude(x => x.Tracks)
                                                            .Exclude(x => x.OriginalTrackOrder);
            var queue = QCollection.Find(qFilter).Project(qProjection).ToList()
                                   .Select(x => BsonSerializer.Deserialize<ResponseQueue>(x)).FirstOrDefault();

            if (queue != null)
            {
                if (queue.PublicEditing == false)
                {
                    if (queue.Owner != curId && !queue.Editors.Contains(curId) && !queue.Viewers.Contains(curId))
                    {
                        args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                        return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                    }
                }

                args.SendEvent("Queue sent", 404, Program.mWebApi);
                return new ObjectResult(queue) { StatusCode = 200 };
            }

            args.SendEvent("Queue not found", 404, Program.mWebApi);
            return new ObjectResult($"Queue not found") { StatusCode = 404 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("search")]
        public ObjectResult SearchQueues(int page = 0, int count = 100, string name = "", bool sortByLastListen = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/search", curId, new Dictionary<string, object>()
                {
                    { "page", page },
                    { "count", count },
                    { "name", name }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var ownerFilter = Builders<PlayQueue>.Filter.Eq(x => x.Owner, curId);
            var EditorsFilter = Builders<PlayQueue>.Filter.AnyEq(x => x.Editors, curId);
            var viewersFilter = Builders<PlayQueue>.Filter.AnyEq(x => x.Viewers, curId);
            var publicViewingFilter = Builders<PlayQueue>.Filter.Eq(x => x.PublicViewing, true);
            var nameFilter = Builders<PlayQueue>.Filter.Regex(x => x.Name, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(name ?? ""), "i"));

            // Combine filters with OR
            var orFilter = Builders<PlayQueue>.Filter.Or(ownerFilter, viewersFilter, publicViewingFilter, EditorsFilter);
            var andFilter = Builders<PlayQueue>.Filter.And(orFilter, nameFilter);
            var qProjection = Builders<PlayQueue>.Projection.Exclude(x => x.Tracks)
                                                            .Exclude(x => x.OriginalTrackOrder);
            List<ResponseQueue> Queues = new List<ResponseQueue>();
            if (sortByLastListen)
            {
                var sort = Builders<PlayQueue>.Sort.Descending(x => x.LastListen);
                Queues = QCollection.Find(andFilter)
                                    .Project(qProjection)
                                    .Skip(page * count)
                                    .Sort(sort)
                                    .Limit(count)
                                    .ToList()
                                    .Select(x => BsonSerializer.Deserialize<ResponseQueue>(x))
                                    .ToList();

            }
            else
            {
                Queues = QCollection.Find(andFilter)
                                    .Project(qProjection)
                                    .Skip(page * count)
                                    .Limit(count)
                                    .ToList()
                                    .Select(x => BsonSerializer.Deserialize<ResponseQueue>(x))
                                    .ToList();

            }

            args.SendEvent("Queues sent", 200, Program.mWebApi);
            return new ObjectResult(Queues) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("get-tracks")]
        public ObjectResult GetTracks(string id, int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/get-tracks", curId, new Dictionary<string, object>()
                {
                    { "page", page },
                    { "count", count },
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);

            var Queues = QCollection.Find(qFilter).ToList();
            if (Queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = Queues[0];

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId) && !queue.Viewers.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();
            QCollection.ReplaceOne(qFilter, queue);

            var tracks = Queues[0].Tracks.Take(new Range(page * count, (page * count) + count));

            var trackProjection = Builders<Track>.Projection.Exclude(x => x.Path)
                                                            .Exclude(x => x.LyricsPath);

            List<ResponseTrack> fullTracks = TracksCollection.Find(Builders<Track>.Filter.In(x => x._id, tracks.Select(x => x._id)))
                                                     .Project(trackProjection).ToList().Select(x => BsonSerializer.Deserialize<ResponseTrack>(x)).ToList();

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

            List<ResponseTrack> orderedTracks = new List<ResponseTrack>();
            foreach (var sTrack in tracks)
            {
                ResponseTrack track = fullTracks.Where(x => x._id == sTrack._id).FirstOrDefault();
                if (track == null) continue; // no longer in the library (trashed, or its file is gone)

                // Check for null or empty collections to avoid exceptions
                if (track.PlayCounts != null)
                {
                    track.PlayCounts = track.PlayCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (track.SkipCounts != null)
                {
                    track.SkipCounts = track.SkipCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (track.Ratings != null)
                {
                    track.Ratings = track.Ratings.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                orderedTracks.Add(track);
            }

            args.SendEvent("Tracks sent", 200, Program.mWebApi);
            return new ObjectResult(orderedTracks) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("get-track")]
        public ObjectResult GetTrackByIndex(string id, uint index)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/get-tracks", curId, new Dictionary<string, object>()
                {
                    { "index", index },
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);

            var Queues = QCollection.Find(qFilter).ToList();
            if (Queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = Queues[0];

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId) && !queue.Viewers.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();
            QCollection.ReplaceOne(qFilter, queue);

            var tracks = Queues[0].Tracks.Take(new Range((int)index, (int)index + 1));

            var trackProjection = Builders<Track>.Projection.Exclude(x => x.Path)
                                                            .Exclude(x => x.LyricsPath);

            List<ResponseTrack> fullTracks = TracksCollection.Find(Builders<Track>.Filter.In(x => x._id, tracks.Select(x => x._id)))
                                                     .Project(trackProjection).ToList().Select(x => BsonSerializer.Deserialize<ResponseTrack>(x)).ToList();

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

            List<ResponseTrack> orderedTracks = new List<ResponseTrack>();
            foreach (var sTrack in tracks)
            {
                ResponseTrack track = fullTracks.Where(x => x._id == sTrack._id).FirstOrDefault();
                if (track == null) continue; // no longer in the library (trashed, or its file is gone)

                // Check for null or empty collections to avoid exceptions
                if (track.PlayCounts != null)
                {
                    track.PlayCounts = track.PlayCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (track.SkipCounts != null)
                {
                    track.SkipCounts = track.SkipCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (track.Ratings != null)
                {
                    track.Ratings = track.Ratings.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                orderedTracks.Add(track);
            }

            args.SendEvent("Tracks sent", 200, Program.mWebApi);
            return new ObjectResult(orderedTracks.FirstOrDefault()) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("add-tracks")]
        public ObjectResult AddToQueue(string id, [FromQuery] List<string> trackIds, string position = "end", int place = 0)
        {
            id= id.Replace("\"", "");
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/add-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "trackIds", trackIds },
                    { "position", position },
                    { "place", place }
                });

            var mongoDatabase = StateManager.DbClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);
            var queues = QCollection.AsQueryable().Where(x=> x._id == id).ToList();
            //var queues = queuesA.Where(x=>x._id == id).ToList();
            if(queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = queues[0];

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();

            // Multi-track inserts keep the order they were sent in (inserting each at the same index reversed them).
            int insertAt = Math.Clamp(place, 0, queue.Tracks.Count), frontAt = 0;
            foreach (var tid in trackIds)
            {
                var trackFilter = Builders<Track>.Filter.Eq(x=>x._id, tid);
                var track = TCollection.Find(trackFilter).FirstOrDefault();
                if (track == null)
                {
                    continue;
                }

                switch (position)
                {
                    case "end":
                        queue.Tracks.Add(new DbLink(track));
                        queue.OriginalTrackOrder.Add(track._id);
                        break;
                    case "front":
                        if(queue.CurPosition >= 0)
                        {
                            queue.CurPosition++;
                        }
                        queue.Tracks.Insert(frontAt, new DbLink(track));
                        queue.OriginalTrackOrder.Insert(Math.Min(frontAt, queue.OriginalTrackOrder.Count), track._id);
                        frontAt++;
                        break;
                    case "random":
                        int randIdx = new Random().Next(0, queue.Tracks.Count());
                        if(queue.CurPosition >= randIdx)
                        {
                            queue.CurPosition++;
                        }
                        queue.Tracks.Insert(randIdx, new DbLink(track));
                        queue.OriginalTrackOrder.Insert(randIdx, track._id);
                        break;
                    case "at":
                        if (queue.CurPosition >= insertAt)
                        {
                            queue.CurPosition++;
                        }
                        queue.Tracks.Insert(insertAt, new DbLink(track));
                        queue.OriginalTrackOrder.Insert(Math.Min(insertAt, queue.OriginalTrackOrder.Count), track._id);
                        insertAt++;
                        break;
                }
                queue.TrackCount++;
            }
            QCollection.ReplaceOne(qFilter, queue);

            StreamManager.AlertQueueUpdate(queue._id);

            args.SendEvent("Tracks added", 200, Program.mWebApi);
            return new ObjectResult("Tracks added") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("remove-tracks")]
        public ObjectResult RemoveFromQueue(string id, [FromQuery] List<int> positions)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/remove-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "positions", positions }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);
            var queues = QCollection.Find(qFilter).ToList();
            if (queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = queues[0];
            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();

            foreach (var pos in positions)
            {
                if(queue.CurPosition == pos)
                {
                    StreamManager.AlertQueueUpdate(id, "UPDATE CURRENT");
                }
                else if (queue.CurPosition > pos)
                {
                    queue.CurPosition--;
                }
                var trackId = queue.Tracks[pos]._id;
                queue.Tracks.RemoveAt(pos);
                queue.OriginalTrackOrder.Remove(trackId);
                queue.TrackCount--;
            }
            QCollection.ReplaceOne(qFilter, queue);

            StreamManager.AlertQueueUpdate(queue._id);

            args.SendEvent("Tracks removed", 200, Program.mWebApi);
            return new ObjectResult("Tracks removed") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("delete")]
        public ObjectResult DeleteQueue(string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/delete", curId, new Dictionary<string, object>()
                {
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            //var str = queue._id.ToString();
            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);
            var queue = QCollection.Find(qFilter).FirstOrDefault();
            if (queue == null)
            {
                args.SendEvent("Queue Not Found", 404, Program.mWebApi);
                return new ObjectResult("Queue Not Found") { StatusCode = 404 };
            }

            if (queue.Owner != curId && !User.IsInRole("Admin"))
            {
                args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                return new ObjectResult("Invalid Auth") { StatusCode = 401 };
            }

            QCollection.DeleteOne(qFilter);

            args.SendEvent("Queue deleted", 200, Program.mWebApi);
            return new ObjectResult("Queue deleted") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("move-track")]
        public ObjectResult MoveTrack(string id, int fromPos, int toPos)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/move-track", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "fromPos", fromPos },
                    { "toPos", toPos }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x=>x._id, id);
            var queue = QCollection.Find(qFilter).FirstOrDefault();
            if (queue == null)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();

            var track = queue.Tracks[fromPos];
            if(queue.CurPosition == fromPos)
            {
                StreamManager.AlertQueueUpdate(id, "UPDATE CURRENT");
            }
            else if(queue.CurPosition > fromPos && queue.CurPosition <= toPos)
            {
                queue.CurPosition--;
            }
            else if(queue.CurPosition > toPos && queue.CurPosition < fromPos)
            {
                queue.CurPosition++;
            }
            queue.Tracks.RemoveAt(fromPos);
            queue.Tracks.Insert(toPos, track);

            QCollection.ReplaceOne(qFilter, queue);

            StreamManager.AlertQueueUpdate(queue._id);

            args.SendEvent("Track Moved", 200, Program.mWebApi);
            return new ObjectResult("Track moved") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("update-position")]
        public ObjectResult UpdateQueuePosition(string id, int pos, string device = "")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/remove-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "pos", pos },
                    { "device", device }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x=>x._id, id);
            var oq = QCollection.Find(qFilter).FirstOrDefault();
            if (oq == null)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }

            if (oq.PublicEditing == false)
            {
                if (oq.Owner != curId && !oq.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            oq.CurPosition = pos;
            oq.LastListen = DateTime.Now.ToUniversalTime();

            QCollection.ReplaceOne(qFilter, oq);

            StreamManager.AlertQueueUpdate(id, skipDevice:device);

            args.SendEvent("Queue updated", 200, Program.mWebApi);
            return new ObjectResult("Queue updated") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("update")]
        public ObjectResult UpdateQueue(string id, string name = "", [FromQuery] List<string> editors = null, [FromQuery] List<string> viewers = null, 
                                        string publicEditing = "", string publicViewing = "")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/remove-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "name", name },
                    { "editors", editors },
                    { "viewers", viewers },
                    { "publicEditing", publicEditing },
                    { "publicViewing", publicViewing }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x=>x._id, id);
            var oq = QCollection.Find(qFilter).FirstOrDefault();
            if (oq == null)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }

            // Admins can moderate someone else's queue: rename it or delete it, but not change its
            // contents or who it's shared with (that stays with the owner and editors).
            bool moderating = User.IsInRole("Admin") && !oq.PublicEditing && oq.Owner != curId && oq.Editors?.Contains(curId) != true;
            if (moderating && (editors?.Count > 0 || viewers?.Count > 0 || publicEditing != "" || publicViewing != ""))
            {
                args.SendEvent("Only the owner and editors can change sharing", 403, Program.mWebApi);
                return new ObjectResult("Only the owner and editors can change sharing") { StatusCode = 403 };
            }
            if (moderating) { editors = null; viewers = null; }
            if (oq.PublicEditing == false)
            {
                if (oq.Owner != curId && !oq.Editors.Contains(curId) && !moderating)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            oq.Name = name == "" ? oq.Name : name;
            try
            {
                oq.PublicEditing = publicEditing == "" ? oq.PublicEditing : bool.Parse(publicEditing);
                oq.PublicViewing = publicViewing == "" ? oq.PublicViewing : bool.Parse(publicViewing);
            }
            catch (Exception)
            {
                args.SendEvent("Invalid Parameters", 400, Program.mWebApi);
                return new ObjectResult("Invalid Parameters") { StatusCode = 400 };
            }

            oq.Editors = editors == null ? oq.Editors : editors.ToList();
            oq.Viewers = viewers == null ? oq.Viewers : viewers.ToList();
            oq.LastListen = DateTime.Now.ToUniversalTime();


            QCollection.ReplaceOne(qFilter, oq);

            StreamManager.AlertQueueUpdate(oq._id);

            args.SendEvent("Queue updated", 200, Program.mWebApi);
            return new ObjectResult("Queue updated") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("shuffle")]
        public ObjectResult ShuffleQueue(string id, string shuffle = "None", bool enableTrackLinks = true)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/shuffle", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "shuffle", shuffle },
                    { "enableTrackLinks", enableTrackLinks }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);
            var queues = QCollection.Find(qFilter).ToList();
            if(queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = queues[0];

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            queue.LastListen = DateTime.Now.ToUniversalTime();

            List<Track> tracks = TCollection.Find(Builders<Track>.Filter.In(x => x._id, queue.Tracks.Select(x => x._id))).ToList();
            Track currentTrack = tracks.Where(x=>x._id == queue.Tracks[queue.CurPosition]._id).FirstOrDefault();
            tracks.Remove(currentTrack);

            switch (shuffle)
            {
                case "None":
                case "none":
                    tracks.Clear();
                    var curLink = queue.Tracks[queue.CurPosition];
                    // Rebuild in original order (each link used once, so duplicates survive), then append anything
                    // that isn't in the original list; the current track stays current wherever it lands.
                    var pool = queue.Tracks.ToList();
                    List<DbLink> sTracks = new List<DbLink>();
                    foreach (var tid in queue.OriginalTrackOrder ?? new List<string>())
                    {
                        var idx = pool.FindIndex(t => t._id == tid);
                        if (idx >= 0)
                        {
                            sTracks.Add(pool[idx]);
                            pool.RemoveAt(idx);
                        }
                    }
                    sTracks.AddRange(pool);
                    queue.Tracks = sTracks;
                    queue.CurPosition = Math.Max(0, sTracks.IndexOf(curLink));
                    queue.ShuffleMode = "none";
                    QCollection.ReplaceOne(qFilter, queue);
                    StreamManager.AlertQueueUpdate(queue._id);
                    args.SendEvent("Tracks Reset", 200, Program.mWebApi);
                    return new ObjectResult("Tracks Reset") { StatusCode = 200 };
                case "TrackRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, false, enableTrackLinks);
                    break;
                case "TrackFullRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrack, true, enableTrackLinks);
                    break;
                case "Album":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, false, enableTrackLinks);
                    tracks = MelonAPI.KeepAlbumGoing(tracks, currentTrack);
                    break;
                case "AlbumRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByAlbum, true, enableTrackLinks);
                    break;
                case "ArtistRandom":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByArtistRandom, true, enableTrackLinks);
                    break;
                case "TrackFavorites":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackFavorites, false, enableTrackLinks);
                    break;
                case "TrackDiscovery":
                    tracks = MelonAPI.ShuffleTracks(tracks, curId, Melon.Types.ShuffleType.ByTrackDiscovery, false, enableTrackLinks);
                    break;
            }

            queue.Tracks.Clear();
            queue.Tracks.Add(new DbLink(currentTrack));
            queue.CurPosition = 0;
            queue.Tracks.AddRange(tracks.Select(x=> new DbLink(x)));
            queue.ShuffleMode = shuffle;
            QCollection.ReplaceOne(qFilter, queue);

            StreamManager.AlertQueueUpdate(queue._id);

            args.SendEvent("Tracks Shuffled", 200, Program.mWebApi);
            return new ObjectResult("Tracks Shuffled") { StatusCode = 200 };
        }
        
        [Authorize(Roles = "Admin,User")]
        [HttpPost("favorite")]
        public ObjectResult ToggleFavorite(string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/queues/favorite", curId, new Dictionary<string, object>()
                {
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var QCollection = mongoDatabase.GetCollection<PlayQueue>("Queues");
            //var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var qFilter = Builders<PlayQueue>.Filter.Eq(x => x._id, id);
            var queues = QCollection.Find(qFilter).ToList();
            if (queues.Count() == 0)
            {
                args.SendEvent("Queue not found", 404, Program.mWebApi);
                return new ObjectResult("Queue not found") { StatusCode = 404 };
            }
            var queue = queues[0];

            if (queue.PublicEditing == false)
            {
                if (queue.Owner != curId && !queue.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            if (queue.Favorite)
            {
                queue.Favorite = false;
                QCollection.ReplaceOne(qFilter, queue);
                StreamManager.AlertQueueUpdate(queue._id);
                args.SendEvent("Queue Unfavorited", 200, Program.mWebApi);
                return new ObjectResult("Queue Unfavorited") { StatusCode = 200 };
            }
            else
            {
                queue.Favorite = true;
                QCollection.ReplaceOne(qFilter, queue);
                StreamManager.AlertQueueUpdate(queue._id);
                args.SendEvent("Queue Favorited", 200, Program.mWebApi);
                return new ObjectResult("Queue Favorited") { StatusCode = 200 };
            }
        }

    }
}
