using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson.Serialization;
using MongoDB.Bson;
using System.Data;
using MongoDB.Driver;
using Melon.LocalClasses;
using System.Diagnostics;
using Melon.Models;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/playlists")]
    public class PlaylistsController : ControllerBase
    {
        private readonly ILogger<PlaylistsController> _logger;

        public PlaylistsController(ILogger<PlaylistsController> logger)
        {
            _logger = logger;
        }

        [Authorize(Roles = "Admin,User")]
        [HttpPost("create")]
        public ObjectResult CreatePlaylist(string name, string description = "", [FromQuery] List<string> ids = null, string defaultView = "", [FromQuery] List<string> tags = null)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/create", curId, new Dictionary<string, object>()
                {
                    { "name", name },
                    { "description", description },
                    { "ids", ids }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);            
            var mongoDatabase = mongoClient.GetDatabase("Melon");            
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            Playlist playlist = new Playlist();
            playlist._id = ObjectId.GenerateNewId().ToString();
            playlist.Name = name;
            playlist.TrackCount = 0;
            playlist.Owner = curId;
            playlist.Editors = new List<string>();
            playlist.Viewers = new List<string>();
            playlist.PublicEditing = false;
            playlist.PublicViewing = false;
            playlist.Description = description;
            playlist.ArtworkPath = "";
            playlist.DefaultView = new[] { "tracks", "albums", "artists" }.Contains(defaultView) ? defaultView : "tracks";
            playlist.Tracks = new List<DbLink>();
            playlist.Tags = MixTags.Normalize(tags);
            //var str = queue._id.ToString();
            var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, playlist._id);
            if(ids == null)
            {
                PCollection.InsertOne(playlist);
                args.SendEvent("Playlist created", 200, Program.mWebApi);
                return new ObjectResult(playlist._id.ToString()) { StatusCode = 200 };
            }
            foreach(var id in ids)
            {
                var trackFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
                var trackDoc = TCollection.Find(trackFilter).ToList();
                if(trackDoc.Count != 0)
                {
                    playlist.TrackCount++;
                    playlist.Tracks.Add(new DbLink(trackDoc[0]));
                }
            
            }
            PCollection.InsertOne(playlist);

            args.SendEvent("Playlist created", 200, Program.mWebApi);
            return new ObjectResult(playlist._id) { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User")]
        [HttpPost("add-tracks")]
        public ObjectResult AddToPlaylist(string id, [FromQuery] List<string> trackIds)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/add-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "trackIds", trackIds }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            //var str = queue._id.ToString();
            var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
            var playlists = PCollection.Find(pFilter).ToList();
            if(playlists.Count == 0)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist Not Found") { StatusCode = 404 };
            }
            var playlist = playlists[0];

            if(playlist.PublicEditing == false)
            {
                if(playlist.Owner != curId && !playlist.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            foreach (var tid in trackIds)
            {
                var trackFilter = Builders<Track>.Filter.Eq(x=>x._id, tid);
                var trackDoc = TCollection.Find(trackFilter).ToList();
                if (trackDoc.Count != 0)
                {
                    playlist.Tracks.Add(new DbLink(trackDoc[0]));
                    playlist.TrackCount++;
                }
            }
            PCollection.ReplaceOne(pFilter, playlist);
            CollectionUpdater.InBackground(() => CollectionUpdater.PlaylistChanged(playlist._id));

            args.SendEvent("Tracks added", 200, Program.mWebApi);
            return new ObjectResult("Tracks added") { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin,User")]
        [HttpPost("remove-track")]
        public ObjectResult RemoveFromPlaylist(string id, int position)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/remove-tracks", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "position", position }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            //var str = queue._id.ToString();
            var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
            var playlist = PCollection.Find(pFilter).FirstOrDefault();
            if (playlist == null)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist Not Found") { StatusCode = 404 };
            }

            if (playlist.PublicEditing == false)
            {
                if (playlist.Owner != curId && !playlist.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            playlist.Tracks.RemoveAt(position);
            playlist.TrackCount--;
            PCollection.ReplaceOne(pFilter, playlist);
            CollectionUpdater.InBackground(() => CollectionUpdater.PlaylistChanged(playlist._id));

            args.SendEvent("Tracks removed", 200, Program.mWebApi);
            return new ObjectResult("Tracks removed") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("delete")]
        public ObjectResult DeletePlaylist(string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/delete", curId, new Dictionary<string, object>()
                {
                        { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            //var str = queue._id.ToString();
            var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
            var playlist = PCollection.Find(pFilter).FirstOrDefault();
            if (playlist == null)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist Not Found") { StatusCode = 404 };
            }

            if (playlist.Owner != curId && !User.IsInRole("Admin"))
            {
                args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                return new ObjectResult("Invalid Auth") { StatusCode = 401 };
            }

            try
            {
                System.IO.File.Delete(Services.SafePath.Combine($"{StateManager.melonPath}/PlaylistArts", playlist.ArtworkPath));
            }
            catch (Exception)
            {

            }

            PCollection.DeleteOne(pFilter);
            CollectionUpdater.InBackground(() => CollectionUpdater.PlaylistChanged(id));

            args.SendEvent("Playlist deleted", 200, Program.mWebApi);
            return new ObjectResult("Playlist deleted") { StatusCode = 200 };
        }

        [Authorize(Roles = "Admin, User")]
        [HttpPost("update")]
        public ObjectResult updatePlaylist(string id, string description = "", string name = "", [FromQuery] List<string> editors = null, [FromQuery] List<string> viewers = null,
                                           string publicEditing = "", string publicViewing = "", string defaultView = "", bool clearDescription = false,
                                           [FromQuery] List<string> tags = null, bool clearTags = false)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                    .Where(c => c.Type == ClaimTypes.UserData)
                    .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/update", curId, new Dictionary<string, object>()
            {
                    { "id", id },
                    { "description", description },
                    { "name", name },
                    { "editors", editors },
                    { "viewers", viewers },
                    { "publicEditing", publicEditing },
                    { "publicViewing", publicViewing }
            });
            try
            {

                var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
                var mongoDatabase = mongoClient.GetDatabase("Melon");
                var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

                var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
                var playlists = PCollection.Find(pFilter).ToList();
                if (playlists.Count == 0)
                {
                    args.SendEvent("Playlist not found", 404, Program.mWebApi);
                    return new ObjectResult("Playlist not found") { StatusCode = 404 };
                }
                var plst = playlists[0];

                // Admins can moderate someone else's playlist: fix its name, description and tags, or delete it, but not its
                // contents or who it's shared with (that stays with the owner and editors).
                bool moderating = User.IsInRole("Admin") && !plst.PublicEditing && plst.Owner != curId && plst.Editors?.Contains(curId) != true;
                if (moderating && (editors?.Count > 0 || viewers?.Count > 0 || publicEditing != "" || publicViewing != ""))
                {
                    args.SendEvent("Only the owner and editors can change sharing", 403, Program.mWebApi);
                    return new ObjectResult("Only the owner and editors can change sharing") { StatusCode = 403 };
                }
                if (moderating) { editors = null; viewers = null; }
                if (plst.PublicEditing == false)
                {
                    if (plst.Owner != curId && !plst.Editors.Contains(curId) && !moderating)
                    {
                        args.SendEvent("Invalid Auth", 404, Program.mWebApi);
                        return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                    }
                }

                // An empty description means "unchanged"; clearDescription is how a client empties it.
                description = clearDescription ? "" : string.IsNullOrEmpty(description) ? plst.Description : description;
                name = name == "" ? plst.Name : name;
                editors = editors == null ? plst.Editors : editors;
                viewers = viewers == null ? plst.Viewers : viewers;
                bool pubEditing = false;
                bool pubViewing = false;
                try
                {
                    pubEditing = publicEditing == "" ? plst.PublicEditing : bool.Parse(publicEditing);
                    pubViewing = publicViewing == "" ? plst.PublicViewing : bool.Parse(publicViewing);
                }
                catch (Exception)
                {
                    args.SendEvent("Invalid Parameters", 400, Program.mWebApi);
                    return new ObjectResult("Invalid Parameters") { StatusCode = 400 };
                }
                

                plst._id = id;
                plst.Description = description;
                plst.Name = name;
                plst.Editors = editors;
                plst.Viewers = viewers;
                plst.PublicEditing = pubEditing;
                plst.PublicViewing = pubViewing;
                if (defaultView != "")
                {
                    if (!new[] { "tracks", "albums", "artists" }.Contains(defaultView))
                    {
                        args.SendEvent("Invalid Parameters", 400, Program.mWebApi);
                        return new ObjectResult("Invalid Parameters") { StatusCode = 400 };
                    }
                    plst.DefaultView = defaultView;
                }
                // Tags: a list replaces them all; clearTags empties them (a query string can't carry an empty list).
                if (clearTags) plst.Tags = new List<string>();
                else if (tags != null && tags.Count > 0) plst.Tags = MixTags.Normalize(tags);

                PCollection.ReplaceOne(pFilter, plst);
                CollectionUpdater.InBackground(() => CollectionUpdater.PlaylistChanged(plst._id));
            }
            catch (Exception e)
            {
                args.SendEvent(e.Message, 500, Program.mWebApi);
                return new ObjectResult(e.Message) { StatusCode = 500 };
            }

            args.SendEvent("Playlist updated", 200, Program.mWebApi);
            return new ObjectResult("Playlist updated") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpPost("move-track")]
        public ObjectResult MoveTrack(string id, int fromPos, int toPos)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/playlists/move-track", curId, new Dictionary<string, object>()
                {
                        { "id", id },
                        { "fromPos", fromPos },
                        { "toPos", toPos }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            var pFilter = Builders<Playlist>.Filter.Eq(x => x._id, id);
            var playlist = PCollection.Find(pFilter).FirstOrDefault();
            if (playlist == null)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist not found") { StatusCode = 404 };
            }

            if (playlist.PublicEditing == false)
            {
                if (playlist.Owner != curId && !playlist.Editors.Contains(curId))
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            var track = playlist.Tracks[fromPos];
            playlist.Tracks.RemoveAt(fromPos);
            playlist.Tracks.Insert(toPos, track);

            PCollection.ReplaceOne(pFilter, playlist);

            StreamManager.AlertQueueUpdate(playlist._id);

            args.SendEvent("Track moved", 200, Program.mWebApi);
            return new ObjectResult("Track moved") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("get")]
        public ObjectResult GetPlaylistById(string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            curId = PartyManager.ViewAs(User, curId); // a party guest sees lists as its host does
            var args = new WebApiEventArgs("api/playlists/get", curId, new Dictionary<string, object>()
                {
                        { "id", id },
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var pCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            var pFilter = Builders<Playlist>.Filter.Eq(x=>x._id, id);
            var plstProjection = Builders<Playlist>.Projection.Exclude(x => x.Tracks);
            var pDocs = pCollection.Find(pFilter).Project(plstProjection)
                                            .ToList();

            var plst = pDocs.Select(x => MixResult.Read<ResponsePlaylist>(x)).FirstOrDefault();

            if (plst != null)
            {
                if (!plst.PublicViewing && !plst.PublicEditing) // public editing implies public viewing
                {
                    if (plst.Owner != curId && plst.Editors?.Contains(curId) != true && plst.Viewers?.Contains(curId) != true)
                    {
                        args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                        return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                    }
                }
                args.SendEvent("Playlist sent", 200, Program.mWebApi);
                return new ObjectResult(plst) { StatusCode = 200 };
            }

            args.SendEvent("Playlist not found", 404, Program.mWebApi);
            return new ObjectResult("Playlist not found") { StatusCode = 404 };
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("search")]
        public ObjectResult SearchPlaylists(int page, int count, string name="", string tag = "", bool includeTotal = false, [FromQuery] List<string> andFilters = null, [FromQuery] List<string> orFilters = null)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            curId = PartyManager.ViewAs(User, curId); // a party guest sees lists as its host does
            var args = new WebApiEventArgs("api/playlists/search", curId, new Dictionary<string, object>()
                {
                        { "page", page },
                        { "count", count },
                        { "name", name }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            List<ResponsePlaylist> playlists = new List<ResponsePlaylist>();

            var ownerFilter = Builders<Playlist>.Filter.Eq(x => x.Owner, curId);
            var viewersFilter = Builders<Playlist>.Filter.AnyEq(x => x.Viewers, curId);
            var publicViewingFilter = Builders<Playlist>.Filter.Eq(x => x.PublicViewing, true);
            var EditorsFilter = Builders<Playlist>.Filter.AnyEq(x => x.Editors, curId);

            // Combine filters with OR
            var combinedFilter = Builders<Playlist>.Filter.Or(ownerFilter, viewersFilter, publicViewingFilter, EditorsFilter, Builders<Playlist>.Filter.Eq(x => x.PublicEditing, true));
            combinedFilter = combinedFilter & Builders<Playlist>.Filter.Regex(x=>x.Name, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(name ?? ""), "i"));
            if (!string.IsNullOrWhiteSpace(tag))
                combinedFilter = combinedFilter & Builders<Playlist>.Filter.Regex("Tags", new BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(tag.Trim()) + "$", "i"));
            // Last played, holds a song / album / artist, name, tags (see ListFilters.MixSearch).
            var extra = ListFilters.MixSearch<Playlist>("playlist", andFilters, orFilters, curId);
            if (extra == null)
            {
                args.SendEvent("Invalid filters", 400, Program.mWebApi);
                return new ObjectResult("Invalid filters") { StatusCode = 400 };
            }
            combinedFilter = combinedFilter & extra;
            var plstProjection = Builders<Playlist>.Projection.Exclude(x => x.Tracks);

            if (includeTotal) Response.Headers["X-Total-Count"] = PCollection.CountDocuments(combinedFilter).ToString(System.Globalization.CultureInfo.InvariantCulture);
            playlists.AddRange(PCollection.Find(combinedFilter).SortBy(x => x._id)
                                          .Project(plstProjection)
                                          .Skip(page * count)
                                          .Limit(count)
                                          .ToList()
                                          .Select(x => MixResult.Read<ResponsePlaylist>(x)));

            args.SendEvent("Playlists sent", 200, Program.mWebApi);
            return new ObjectResult(playlists) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("get-tracks")]
        public ObjectResult GetTracks(string id, int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            curId = PartyManager.ViewAs(User, curId); // a party guest sees lists as its host does
            var args = new WebApiEventArgs("api/palylists/get-tracks", curId, new Dictionary<string, object>()
                {
                        { "id", id },
                        { "page", page },
                        { "count", count }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var pFilter = Builders<Playlist>.Filter.Eq(x => x._id, id);


            var Playlists = PCollection.Find(pFilter).ToList();
            if (Playlists.Count() == 0)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist not found") { StatusCode = 404 };
            }
            var playlist = Playlists[0];

            if (!playlist.PublicViewing && !playlist.PublicEditing) // public editing implies public viewing
            {
                if (playlist.Owner != curId && playlist.Editors?.Contains(curId) != true && playlist.Viewers?.Contains(curId) != true)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            // A playlist can point at tracks that are no longer in the library (waiting in the trash, or removed by a
            // scan because the file is gone). Page over the ones that still exist, so a missing track doesn't fail the
            // whole page and pages stay full until the real end.
            var present = new HashSet<string>(TracksCollection.Find(Builders<Track>.Filter.In(x => x._id, playlist.Tracks.Select(x => x._id)))
                                                              .Project(x => x._id).ToList());
            var tracks = playlist.Tracks.Where(x => present.Contains(x._id)).Take(new Range(page * count, (page * count) + count)).ToList();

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
                if (track == null) continue; // deleted between the two lookups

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

            args.SendEvent("Tracks Sent", 200, Program.mWebApi);
            return new ObjectResult(orderedTracks) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("get-albums")]
        public ObjectResult GetAlbums(string id, int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            curId = PartyManager.ViewAs(User, curId); // a party guest sees lists as its host does
            var args = new WebApiEventArgs("api/palylists/get-tracks", curId, new Dictionary<string, object>()
                {
                        { "id", id },
                        { "page", page },
                        { "count", count }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var AlbumsCollection = mongoDatabase.GetCollection<Album>("Albums");

            var pFilter = Builders<Playlist>.Filter.Eq(x => x._id, id);


            var Playlists = PCollection.Find(pFilter).ToList();
            if (Playlists.Count() == 0)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist not found") { StatusCode = 404 };
            }
            var playlist = Playlists[0];

            if (!playlist.PublicViewing && !playlist.PublicEditing) // public editing implies public viewing
            {
                if (playlist.Owner != curId && playlist.Editors?.Contains(curId) != true && playlist.Viewers?.Contains(curId) != true)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            var tracks = playlist.Tracks;

            var trackProjection = Builders<Track>.Projection.Include(x => x.Album._id);
            List<string> albumIds = TracksCollection.Find(Builders<Track>.Filter.In(x => x._id, tracks.Select(x => x._id)))
                                                    .Project(trackProjection).ToList().Select(x => (string)x["Album"]["_id"]).Distinct().ToList();

            var albumProjection = Builders<Album>.Projection.Exclude(x => x.AlbumArtPaths);
            List<ResponseAlbum> albums = AlbumsCollection.Find(Builders<Album>.Filter.In(x => x._id, albumIds))
                                                         .Project(albumProjection).ToList().Select(x => BsonSerializer.Deserialize<ResponseAlbum>(x))
                                                         .Take(new Range(page * count, (page * count) + count)).ToList();

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

            List<ResponseAlbum> orderedAlbums = new List<ResponseAlbum>();
            foreach (var album in albums)
            {

                // Check for null or empty collections to avoid exceptions
                if (album.PlayCounts != null)
                {
                    album.PlayCounts = album.PlayCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (album.SkipCounts != null)
                {
                    album.SkipCounts = album.SkipCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (album.Ratings != null)
                {
                    album.Ratings = album.Ratings.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                orderedAlbums.Add(album);
            }

            args.SendEvent("Tracks Sent", 200, Program.mWebApi);
            return new ObjectResult(orderedAlbums) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("get-artists")]
        public ObjectResult GetArtists(string id, int page = 0, int count = 100)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            curId = PartyManager.ViewAs(User, curId); // a party guest sees lists as its host does
            var args = new WebApiEventArgs("api/palylists/get-tracks", curId, new Dictionary<string, object>()
                {
                        { "id", id },
                        { "page", page },
                        { "count", count }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");
            var TracksCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var ArtistsCollection = mongoDatabase.GetCollection<Artist>("Artists");

            var pFilter = Builders<Playlist>.Filter.Eq(x => x._id, id);


            var Playlists = PCollection.Find(pFilter).ToList();
            if (Playlists.Count() == 0)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist not found") { StatusCode = 404 };
            }
            var playlist = Playlists[0];

            if (!playlist.PublicViewing && !playlist.PublicEditing) // public editing implies public viewing
            {
                if (playlist.Owner != curId && playlist.Editors?.Contains(curId) != true && playlist.Viewers?.Contains(curId) != true)
                {
                    args.SendEvent("Invalid Auth", 401, Program.mWebApi);
                    return new ObjectResult("Invalid Auth") { StatusCode = 401 };
                }
            }

            var tracks = playlist.Tracks;

            var trackProjection = Builders<Track>.Projection.Include(x => x.TrackArtists);
            List<string> artistIds = TracksCollection.Find(Builders<Track>.Filter.In(x => x._id, tracks.Select(x => x._id)))
                                                     .Project(trackProjection).ToList().SelectMany(x => BsonSerializer.Deserialize<Track>(x).TrackArtists)
                                                     .Select(x=>x._id).Distinct().ToList();

            var artistProjection = Builders<Artist>.Projection.Exclude(x => x.ArtistBannerPaths)
                                                              .Exclude(x => x.ArtistPfpPaths)
                                                              .Exclude(x => x.ConnectedArtists);
            List<ResponseArtist> artists = ArtistsCollection.Find(Builders<Artist>.Filter.In(x => x._id, artistIds))
                                                           .Project(artistProjection).ToList().Select(x => BsonSerializer.Deserialize<ResponseArtist>(x))
                                                           .Take(new Range(page * count, (page * count) + count)).ToList();

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

            List<ResponseArtist> orderedArtists = new List<ResponseArtist>();
            foreach (var artist in artists)
            {

                // Check for null or empty collections to avoid exceptions
                if (artist.PlayCounts != null)
                {
                    artist.PlayCounts = artist.PlayCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (artist.SkipCounts != null)
                {
                    artist.SkipCounts = artist.SkipCounts.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                if (artist.Ratings != null)
                {
                    artist.Ratings = artist.Ratings.Where(x => userIds.Contains(x.UserId)).ToList();
                }

                orderedArtists.Add(artist);
            }

            args.SendEvent("Tracks Sent", 200, Program.mWebApi);
            return new ObjectResult(orderedArtists) { StatusCode = 200 };
        }
    }
}
