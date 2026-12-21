using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson.Serialization;
using MongoDB.Bson;
using System.Data;
using MongoDB.Driver;
using Melon.LocalClasses;
using Melon.Models;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/search")]
    public class SearchController : ControllerBase
    {
        private readonly ILogger<SearchController> _logger;

        public SearchController(ILogger<SearchController> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Search abilities newer than the original API, so clients can turn options on only for servers that have them
        /// (older servers answer 404). "stat-filters": PlayCounts, SkipCounts and Ratings filters compare numerically,
        /// with never-played/unrated items counting as 0. "top-rated": api/top-rated/*. "oracle": api/oracle/daily and
        /// monthly. "eq": saved EQ filters (api/eq/*) and the eq parameter on api/download/track and track-transcode.
        /// "mix-tags": Tags on playlists and collections (create/update tags, clearTags, search tag).
        /// "update-status": api/settings/update-status, and branch on check-for-updates and update-melon.
        /// "art-keys": api/art/list, and a key parameter on the track/album/artist art download and delete endpoints.
        /// "art-default": api/art/default. "art-user-default": api/art/user-default, honored by art downloads made with
        /// the user's token. "album-art-delete": api/art/delete/album-art. "mix-moderation": admins can rename, describe,
        /// tag and delete other users' playlists, collections and queues. "lyrics-edit": Lyrics on api/update/track.
        /// "edit-links": Variants on api/update/album and ConnectedArtists on api/update/artist. "track-links": NextTrack
        /// on api/update/track (and chapters through Chapters there, sorted and given ids). "album-art-to-tracks": setting
        /// an album's default art also makes it the default of its songs that have pictures of their own.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("features")]
        public ObjectResult Features() => new ObjectResult(new List<string> { "stat-filters", "top-rated", "oracle", "eq", "filter-values-with-semicolons", "effect-transcode", "effect-transcode-v2", "transcode-visuals", "opus-transcode", "opus-caf", "chapters", "cast-v2", "mix-tags", "update-status", "oracle-artist", "queue-last-listen", "rating-sort", "search-total", "artist-partial-edit", "playlist-import-id", "mix-details", "mix-library", "playlist-find", "mix-art", "art-keys", "art-default", "art-user-default", "album-art-delete", "mix-moderation", "lyrics-edit", "edit-links", "track-links", "album-art-to-tracks", "stats-v2", "last-played-filters", "list-member-filters", "mix-search-filters", "fuzzy-match", "art-user-picks", "animated-art", "recent-before", "stats-timeline", "rediscovery", "listening-party", "party-nearby", "party-shuffle", "party-start-at", "party-guest-lists", "party-guest-media", "party-broadcast", "loudness", "cast-repeat", "cast-effect", "stats-effects" }) { StatusCode = 200 };

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("tracks")]
        public ObjectResult SearchTracks(int page = 0, int count = 100, [FromQuery] List<string> andFilters = null, [FromQuery] List<string> orFilters = null, string sort = "NameAsc", bool includeTotal = false)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/search/tracks", curId, new Dictionary<string, object>()
                {
                    { "page", page },
                    { "count", count },
                    { "andFilters", andFilters },
                    { "orFilters", orFilters },
                    { "sort", sort },
                });

            if (includeTotal) Response.Headers["X-Total-Count"] = "0";
            var tracks = MelonAPI.FindTracks(andFilters, orFilters, curId, page, count, sort,
                includeTotal ? n => Response.Headers["X-Total-Count"] = n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

            if(tracks == null || tracks.Count == 0)
            {
                args.SendEvent("No tracks found", 200, Program.mWebApi);
                return new ObjectResult(new List<ResponseTrack>()) { StatusCode = 200 };
            }

            var mongoDatabase = StateManager.DbClient.GetDatabase("Melon");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

            foreach (var track in tracks)
            {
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
            }

            args.SendEvent("Tracks sent", 200, Program.mWebApi);
            return new ObjectResult(tracks) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("albums")]
        public ObjectResult SearchAlbums (int page = 0, int count = 100, [FromQuery] List<string> andFilters = null, [FromQuery] List<string> orFilters = null, string sort = "NameAsc", bool includeTotal = false)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/search/albums", curId, new Dictionary<string, object>()
                {
                    { "page", page },
                    { "count", count },
                    { "andFilters", andFilters },
                    { "orFilters", orFilters },
                    { "sort", sort },
                });

            if (includeTotal) Response.Headers["X-Total-Count"] = "0";
            var albums = MelonAPI.FindAlbums(andFilters, orFilters, curId, page, count, sort,
                includeTotal ? n => Response.Headers["X-Total-Count"] = n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

            if (albums == null || albums.Count == 0)
            {
                args.SendEvent("No albums found", 200, Program.mWebApi);
                return new ObjectResult(new List<ResponseTrack>()) { StatusCode = 200 };
            }

            var mongoDatabase = StateManager.DbClient.GetDatabase("Melon");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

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
            }

            args.SendEvent("Albums sent", 200, Program.mWebApi);
            return new ObjectResult(albums) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("artists")]
        public ObjectResult SearchArtists(int page = 0, int count = 100, [FromQuery] List<string> andFilters = null, [FromQuery] List<string> orFilters = null, string sort = "NameAsc", bool includeTotal = false)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/search/artists", curId, new Dictionary<string, object>()
                {
                    { "page", page },
                    { "count", count },
                    { "andFilters", andFilters },
                    { "orFilters", orFilters },
                    { "sort", sort },
                });

            if (includeTotal) Response.Headers["X-Total-Count"] = "0";
            var artists = MelonAPI.FindArtists(andFilters, orFilters, curId, page, count, sort,
                includeTotal ? n => Response.Headers["X-Total-Count"] = n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

            if (artists == null || artists.Count == 0)
            {
                args.SendEvent("No artists found", 200, Program.mWebApi);
                return new ObjectResult(new List<ResponseTrack>()) { StatusCode = 200 };
            }

            var mongoDatabase = StateManager.DbClient.GetDatabase("Melon");
            var UsersCollection = mongoDatabase.GetCollection<User>("Users");

            var userIds = new HashSet<string>(UsersCollection.Find(Builders<User>.Filter.Eq(x => x.PublicStats, true)).ToList().Select(x => x._id));
            userIds.Add(curId);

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
            }

            args.SendEvent("Artists sent", 200, Program.mWebApi);
            return new ObjectResult(artists) { StatusCode = 200 };
        }

    }
}