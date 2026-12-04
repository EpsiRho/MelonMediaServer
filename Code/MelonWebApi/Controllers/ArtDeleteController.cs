using Melon.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SharpCompress.Common;
using static System.Net.Mime.MediaTypeNames;
using System.Drawing;
using Melon.LocalClasses;
using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using MongoDB.Bson.Serialization;
using System.Security.Claims;
using System.Net;
using ATL.Playlist;
using System.ComponentModel.DataAnnotations;
using MelonWebApi.Services;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/art/delete")]
    public class ArtDeleteController : ControllerBase
    {
        private readonly ILogger<ArtDeleteController> _logger;

        public ArtDeleteController(ILogger<ArtDeleteController> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Deletes the artwork associated with a specific track.
        /// </summary>
        /// <param name="id">The unique identifier of the track.</param>
        /// <param name="pos">The position of the artwork to be deleted, starting at 0.</param>
        /// <param name="key">Or the artwork's key from <c>api/art/list</c>, which doesn't shift when other art is deleted.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="400">If the input parameters are invalid.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the track or track file is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("track-art")]
        public Task<ObjectResult> DeleteTrackArt(string id, int pos = -1, string key = "") =>
            RemoveArt("track-art", ArtKind.Track, id, pos, key, "Track art removed");

        /// <summary>
        /// Deletes an uploaded album artwork.
        /// </summary>
        /// <param name="id">The unique identifier of the album.</param>
        /// <param name="pos">The artwork's position in the album's uploaded art, starting at 0.</param>
        /// <param name="key">Or its key from <c>api/art/list</c> ("up:..."), which doesn't shift when other art is deleted.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        ///
        /// Only uploaded art can be deleted; pictures in the album's files and folder covers stay. The default keeps
        /// pointing at the same picture; deleting the default falls back to the first.
        /// </remarks>
        /// <response code="200">If the artwork is deleted.</response>
        /// <response code="400">If there is no uploaded artwork at that position or key.</response>
        /// <response code="404">If the album is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("album-art")]
        public Task<ObjectResult> DeleteAlbumArt(string id, int pos = -1, string key = "") =>
            RemoveArt("album-art", ArtKind.Album, id, pos, key, "Album artwork removed");


        /// <summary>
        /// Deletes the profile picture associated with a specific artist.
        /// </summary>
        /// <param name="id">The unique identifier of the artist.</param>
        /// <param name="pos">The position of the artwork to be deleted, starting at 0.</param>
        /// <param name="key">Or the artwork's key from <c>api/art/list</c>, which doesn't shift when other art is deleted.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="400">If the input parameters are invalid.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the artist or artwork file is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist-pfp")]
        public Task<ObjectResult> DeleteArtistPfp(string id, int pos = -1, string key = "") =>
            RemoveArt("artist-pfp", ArtKind.ArtistPfp, id, pos, key, "Artist pfp removed");

        /// <summary>
        /// Deletes the banner artwork associated with a specific artist.
        /// </summary>
        /// <param name="id">The unique identifier of the artist.</param>
        /// <param name="pos">The position of the artwork to be deleted, starting at 0.</param>
        /// <param name="key">Or the artwork's key from <c>api/art/list</c>, which doesn't shift when other art is deleted.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="400">If the input parameters are invalid.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the artist or artwork file is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist-banner")]
        public Task<ObjectResult> DeleteArtistBanner(string id, int pos = -1, string key = "") =>
            RemoveArt("artist-banner", ArtKind.ArtistBanner, id, pos, key, "Artist banner removed");

        /// <summary>
        /// Deletes one of an artist's logos.
        /// </summary>
        /// <param name="id">The unique identifier of the artist.</param>
        /// <param name="pos">The position of the logo to delete, starting at 0.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <response code="200">If the logo is deleted.</response>
        /// <response code="400">If there is no logo at that position.</response>
        /// <response code="404">If the artist is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist-logo")]
        public Task<ObjectResult> DeleteArtistLogo(string id, int pos = -1, string key = "") =>
            RemoveArt("artist-logo", ArtKind.ArtistLogo, id, pos, key, "Artist logo removed");

        /// <summary>
        /// Deletes one of an artist's 16:9 backgrounds.
        /// </summary>
        /// <param name="id">The unique identifier of the artist.</param>
        /// <param name="pos">The position of the background to delete, starting at 0.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <response code="200">If the background is deleted.</response>
        /// <response code="400">If there is no background at that position.</response>
        /// <response code="404">If the artist is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist-landscape")]
        public Task<ObjectResult> DeleteArtistLandscape(string id, int pos = -1, string key = "") =>
            RemoveArt("artist-landscape", ArtKind.ArtistLandscape, id, pos, key, "Artist background removed");

        /// <summary>
        /// Removes a picture through <see cref="ArtStore"/>, by <paramref name="key"/> (from <c>api/art/list</c>) or by
        /// position. The default keeps pointing at the same picture; deleting the default falls back to the first.
        /// </summary>
        private async Task<ObjectResult> RemoveArt(string route, ArtKind kind, string id, int pos, string key, string done)
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData);
            var args = new WebApiEventArgs($"api/art/delete/{route}", curId, new Dictionary<string, object>()
                {
                    { "id", id },
                    { "pos", pos },
                    { "key", key }
                });
            if (string.IsNullOrEmpty(id) || (pos < 0 && string.IsNullOrEmpty(key)))
            {
                args.SendEvent("An id and a key or position are required", 400, Program.mWebApi);
                return new ObjectResult("An id and a key or position are required") { StatusCode = 400 };
            }
            try
            {
                await ArtStore.Remove(kind, id, key, pos >= 0 ? pos : null);
                args.SendEvent(done, 200, Program.mWebApi);
                return new ObjectResult(done) { StatusCode = 200 };
            }
            catch (ArtException ex)
            {
                args.SendEvent(ex.Message, ex.Status, Program.mWebApi);
                return new ObjectResult(ex.Message) { StatusCode = ex.Status };
            }
        }

        /// <summary>
        /// Deletes the artwork associated with a specific playlist.
        /// </summary>
        /// <param name="id">The unique identifier of the playlist.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the playlist or artwork file is not found.</response>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("playlist-art")]
        public ObjectResult DeletePlaylistArt([Required(ErrorMessage = "Playlist ID is required")] string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/art/delete/playlist-art", curId, new Dictionary<string, object>()
                {
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PlaylistsCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            var playlist = PlaylistsCollection.Find(Builders<Playlist>.Filter.Eq(x => x._id, id)).FirstOrDefault();
            if (playlist == null)
            {
                args.SendEvent("Playlist not found", 404, Program.mWebApi);
                return new ObjectResult("Playlist not found") { StatusCode = 404 };
            }
            if (!MayChangeArt(playlist.Owner, curId))
            {
                args.SendEvent("Only the owner can change this playlist's artwork", 403, Program.mWebApi);
                return new ObjectResult("Only the owner can change this playlist's artwork") { StatusCode = 403 };
            }

            var files = System.IO.Directory.GetFiles($"{StateManager.melonPath}/PlaylistArts/");
            var filePath = files.FirstOrDefault(x => x.Contains($"{StateManager.melonPath}/PlaylistArts/{playlist._id}"));

            try
            {
                System.IO.File.Delete(filePath);
            }
            catch (Exception)
            {
                args.SendEvent("File error", 404, Program.mWebApi);
                return new ObjectResult("File error") { StatusCode = 404 };
            }

            playlist.ArtworkPath = "";
            PlaylistsCollection.ReplaceOne(Builders<Playlist>.Filter.Eq(x => x._id, id), playlist);

            args.SendEvent("Playlist art removed", 200, Program.mWebApi);
            return new ObjectResult("Playlist art removed") { StatusCode = 200 };
        }

        /// <summary>
        /// Deletes the artwork associated with a specific collection.
        /// </summary>
        /// <param name="id">The unique identifier of the collection.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the collection or artwork file is not found.</response>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("collection-art")]
        public ObjectResult DeleteCollectionArt([Required(ErrorMessage = "Collection ID is required")] string id)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/art/delete/collection-art", curId, new Dictionary<string, object>()
                {
                    { "id", id }
                });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var CollectionsCollection = mongoDatabase.GetCollection<Collection>("Collections");

            var collection = CollectionsCollection.Find(Builders<Collection>.Filter.Eq(x => x._id, id)).FirstOrDefault();
            if (collection == null)
            {
                args.SendEvent("Collection not found", 404, Program.mWebApi);
                return new ObjectResult("Collection not found") { StatusCode = 404 };
            }
            if (!MayChangeArt(collection.Owner, curId))
            {
                args.SendEvent("Only the owner can change this collection's artwork", 403, Program.mWebApi);
                return new ObjectResult("Only the owner can change this collection's artwork") { StatusCode = 403 };
            }

            var files = System.IO.Directory.GetFiles($"{StateManager.melonPath}/CollectionArts/");
            var filePath = files.FirstOrDefault(x => x.Contains($"{StateManager.melonPath}/CollectionArts/{collection._id}"));

            try
            {
                System.IO.File.Delete(filePath);
            }
            catch (Exception)
            {
                args.SendEvent("File error", 404, Program.mWebApi);
                return new ObjectResult("File error") { StatusCode = 404 };
            }

            collection.ArtworkPath = "";
            CollectionsCollection.ReplaceOne(Builders<Collection>.Filter.Eq(x => x._id, id), collection);

            args.SendEvent("Collection art removed", 200, Program.mWebApi);
            return new ObjectResult("Collection art removed") { StatusCode = 200 };
        }

        /// <summary>
        /// Playlist/collection art: the owner changes their own; admins can change anyone's (to replace an abusive picture).
        /// </summary>
        private bool MayChangeArt(string owner, string curId) =>
            User.IsInRole("Admin") || (!string.IsNullOrEmpty(owner) && (owner == curId || owner == User.Identity?.Name));

        /// <summary>
        /// Removes a user's profile picture. Users remove their own; admins can remove anyone's.
        /// </summary>
        /// <param name="id">The user (omit for yourself).</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin, User (own picture only)
        /// </remarks>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("user-pfp")]
        public ObjectResult DeleteUserPfp(string id)
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData);
            id = string.IsNullOrEmpty(id) ? curId : id;
            var args = new WebApiEventArgs("api/art/delete/user-pfp", curId, new Dictionary<string, object>() { { "id", id } });
            if (id != curId && !User.IsInRole("Admin"))
            {
                args.SendEvent("You can only change your own profile picture", 403, Program.mWebApi);
                return new ObjectResult("You can only change your own profile picture") { StatusCode = 403 };
            }

            var users = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<User>("Users");
            var user = users.Find(Builders<User>.Filter.Eq(x => x._id, id)).FirstOrDefault();
            if (user == null)
            {
                args.SendEvent("User not found", 404, Program.mWebApi);
                return new ObjectResult("User not found") { StatusCode = 404 };
            }
            if (!string.IsNullOrEmpty(user.ProfilePicPath))
                try { System.IO.File.Delete(MelonWebApi.Services.SafePath.Combine(System.IO.Path.Combine(StateManager.melonPath, "UserPfps"), user.ProfilePicPath)); } catch { }
            users.UpdateOne(Builders<User>.Filter.Eq(x => x._id, id), Builders<User>.Update.Set(x => x.ProfilePicPath, null));

            args.SendEvent("Profile picture removed", 200, Program.mWebApi);
            return new ObjectResult("Profile picture removed") { StatusCode = 200 };
        }

        /// <summary>
        /// Deletes the custom artwork used when no artwork is found.
        /// </summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        /// <returns>Returns an object result indicating the success or failure of the operation.</returns>
        /// <response code="200">If the artwork is successfully deleted.</response>
        /// <response code="401">If the user does not have permission to perform this action.</response>
        /// <response code="404">If the collection or artwork file is not found.</response>
        [Authorize(Roles = "Admin")]
        [HttpPost("default-art")]
        public ObjectResult DeleteDefaultArt()
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/art/delete/default-art", curId, new Dictionary<string, object>());

            var files = System.IO.Directory.GetFiles($"{StateManager.melonPath}/Assets/");
            var filePath = files.FirstOrDefault(x => x.Contains($"{StateManager.melonPath}/Assets/defaultArtwork"));

            try
            {
                System.IO.File.Delete(filePath);
            }
            catch (Exception)
            {
                args.SendEvent("File Not Found", 404, Program.mWebApi);
                return new ObjectResult("File Not Found") { StatusCode = 404 };
            }

            args.SendEvent("Default art removed", 200, Program.mWebApi);
            return new ObjectResult("Default art removed") { StatusCode = 200 };
        }

    }
}
