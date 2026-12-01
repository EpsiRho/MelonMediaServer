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
    /// Creating albums and artists, and deleting tracks, albums and artists. Deleting is for real: the files are deleted
    /// from disk. Deleted tracks leave the library at once and can be recovered from <c>api/trash</c> until their
    /// files are deleted (after the deletion wait, 30 minutes by default).
    /// </summary>
    [ApiController]
    [Route("api/")]
    public class CreateDeleteController : ControllerBase
    {
        private string UserId => User.FindFirstValue(ClaimTypes.UserData) ?? "";

        private async Task<IActionResult> Run(string endpoint, Dictionary<string, object> parameters, Func<Task<EditResult>> edit)
        {
            var args = new WebApiEventArgs(endpoint, UserId, parameters);
            try
            {
                var result = await edit();
                args.SendEvent(result.Message, 200, Program.mWebApi);
                return Ok(result);
            }
            catch (EditException ex)
            {
                args.SendEvent(ex.Message, ex.Status, Program.mWebApi);
                return StatusCode(ex.Status, ex.Message);
            }
        }

        /// <summary>
        /// Create a new, empty album. Tracks can be moved to it with <c>api/update/track</c> (an empty album is removed
        /// by the next scan, so move tracks to it first, or name the album when moving them instead).
        /// </summary>
        /// <param name="name">The name of the album.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>The id for the newly created album.</returns>
        [Authorize(Roles = "Admin")]
        [HttpPost("album/create")]
        public ObjectResult CreateAlbum(string name)
        {
            var args = new WebApiEventArgs("api/album/create", UserId, new Dictionary<string, object>() { { "name", name } });
            var albums = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<Album>("Albums");
            var album = new Album()
            {
                _id = ObjectId.GenerateNewId().ToString(), Name = name, Bio = "", AlbumArtCount = 0, AlbumArtists = [],
                AlbumArtPaths = [], AlbumGenres = [], ContributingArtists = [], Variants = [], PlayCounts = [], SkipCounts = [],
                Ratings = [], ServerURL = "", ReleaseDate = DateTime.MinValue, DateAdded = DateTime.UtcNow, Publisher = "",
                ReleaseStatus = "", ReleaseType = "", TotalDiscs = 0, TotalTracks = 0, AlbumArtDefault = 0
            };
            albums.InsertOne(album);
            args.SendEvent($"Album created {album._id}", 200, Program.mWebApi);
            return new ObjectResult(album._id) { StatusCode = 200 };
        }

        /// <summary>Create an artist, or get the id of the artist that already has this name (ignoring case).</summary>
        /// <param name="name">The name of the artist.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>The artist's id.</returns>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist/create")]
        public async Task<ObjectResult> CreateArtist(string name)
        {
            var args = new WebApiEventArgs("api/artist/create", UserId, new Dictionary<string, object>() { { "name", name } });
            if (string.IsNullOrWhiteSpace(name)) return new ObjectResult("An artist needs a name.") { StatusCode = 400 };
            var artist = await LibraryEditor.FindOrCreateArtist(name.Trim());
            args.SendEvent($"Artist {artist._id}", 200, Program.mWebApi);
            return new ObjectResult(artist._id) { StatusCode = 200 };
        }

        /// <summary>Deletes tracks and their files, after the deletion wait. Until then they can be recovered.</summary>
        /// <param name="ids">The ids of the tracks.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <response code="200">The tracks left the library and will be deleted when the wait is over.</response>
        /// <response code="404">None of the tracks were found.</response>
        /// <response code="409">A library scan is running.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("track/delete")]
        public Task<IActionResult> DeleteTracks([FromQuery] List<string> ids) =>
            Run("api/track/delete", new() { { "ids", ids } }, () => LibraryEditor.DeleteTracks(ids, UserId));

        /// <summary>Deletes an album: all its tracks and their files, after the deletion wait. Until then it can be recovered.</summary>
        /// <param name="id">The id of the album.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("album/delete")]
        public Task<IActionResult> DeleteAlbum(string id) =>
            Run("api/album/delete", new() { { "id", id } }, () => LibraryEditor.DeleteAlbum(id, UserId));

        /// <summary>
        /// Deletes an artist: their releases (albums they're the album artist of) and tracks only they're credited on,
        /// with the files, after the deletion wait. On other artists' tracks they're only taken off the credits.
        /// </summary>
        /// <param name="id">The id of the artist.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist/delete")]
        public Task<IActionResult> DeleteArtist(string id) =>
            Run("api/artist/delete", new() { { "id", id } }, () => LibraryEditor.DeleteArtist(id, UserId));

        /// <summary>Tracks waiting to be deleted, soonest first, with the seconds left to recover them.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpGet("trash")]
        public IActionResult ListTrash() => Ok(LibraryEditor.ListTrash());

        /// <summary>Puts tracks waiting to be deleted back in the library, with their album and artists.</summary>
        /// <param name="ids">The ids of the tracks.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <response code="404">None of the tracks are waiting to be deleted (too late, or never deleted).</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("trash/recover")]
        public Task<IActionResult> Recover([FromQuery] List<string> ids) =>
            Run("api/trash/recover", new() { { "ids", ids } }, () => LibraryEditor.Recover(ids, UserId));
    }
}
