using Melon.LocalClasses;
using Melon.Models;
using MelonWebApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    /// <summary>
    /// Track, album and artist artwork as a set: list every picture an item has, choose the default everyone sees,
    /// and let each user pick their own. Pictures are named by keys (see <see cref="ArtItem.Key"/>) that stay put when
    /// others are added or deleted. The kinds are "track-art", "album-art", "artist-pfp", "artist-banner",
    /// "artist-logo" and "artist-landscape", the same names as the upload, delete and download routes.
    /// </summary>
    [ApiController]
    [Route("api/art")]
    public class ArtController : ControllerBase
    {
        private string UserId => User.FindFirstValue(ClaimTypes.UserData) ?? "";

        private async Task<IActionResult> Run(string endpoint, Dictionary<string, object> parameters, Func<Task<IActionResult>> work)
        {
            var args = new WebApiEventArgs(endpoint, UserId, parameters);
            try
            {
                var result = await work();
                args.SendEvent("Done", 200, Program.mWebApi);
                return result;
            }
            catch (ArtException ex)
            {
                args.SendEvent(ex.Message, ex.Status, Program.mWebApi);
                return StatusCode(ex.Status, ex.Message);
            }
        }

        /// <summary>Every picture an item could show, which one is the default, and the caller's own pick.</summary>
        /// <param name="kind">track-art, album-art, artist-pfp, artist-banner, artist-logo or artist-landscape.</param>
        /// <param name="id">The track, album or artist.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin, User, Pass
        ///
        /// Albums list their uploaded art first, then pictures embedded in their tracks, cover images beside the files,
        /// and a cover found online. Each item's <c>Key</c> downloads it (<c>api/download/album-art?id=&amp;key=</c>).
        /// </remarks>
        /// <response code="200">An <see cref="ArtListing"/>.</response>
        /// <response code="404">The item wasn't found.</response>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("list")]
        public Task<IActionResult> List(string kind, string id)
        {
            var userId = UserId;
            return Run("api/art/list", new() { { "kind", kind }, { "id", id } }, () =>
                // Off the request thread: the first look at an album opens each of its songs' files.
                Task.Run<IActionResult>(() => Ok(ArtStore.List(ArtStore.Parse(kind), id, userId))));
        }

        /// <summary>Every picture the caller picked for themselves, across all items.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin, User, Pass
        ///
        /// Lets a client ask for each picked picture by its <c>key</c>, so its art URLs carry no token and stay the
        /// same from launch to launch (and stay cacheable). Clients load it once per session and again after a change.
        /// </remarks>
        /// <response code="200">A list of <see cref="ArtPick"/>.</response>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("user-picks")]
        public Task<IActionResult> UserPicks() =>
            Run("api/art/user-picks", new(), () => Task.FromResult<IActionResult>(Ok(ArtStore.UserPicks(UserId))));

        /// <summary>Makes a picture the default everyone sees (unless they picked their own).</summary>
        /// <param name="kind">track-art, album-art, artist-pfp, artist-banner, artist-logo or artist-landscape.</param>
        /// <param name="id">The track, album or artist.</param>
        /// <param name="key">The picture's key from <c>api/art/list</c>.</param>
        /// <param name="index">Or its position, for older clients.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        ///
        /// An album's embedded, folder or fetched picture is copied into its uploaded art first, since that's the list
        /// an album's default points into. Returns the key of the new default.
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("default")]
        public Task<IActionResult> SetDefault(string kind, string id, string key = "", int index = -1) =>
            Run("api/art/default", new() { { "kind", kind }, { "id", id }, { "key", key }, { "index", index } }, async () =>
                Ok(await ArtStore.SetDefault(ArtStore.Parse(kind), id, key, index >= 0 ? index : null)));

        /// <summary>Sets the caller's own picture for an item, which every client they sign in to then shows. An empty key goes back to the default.</summary>
        /// <param name="kind">track-art, album-art, artist-pfp, artist-banner, artist-logo or artist-landscape.</param>
        /// <param name="id">The track, album or artist.</param>
        /// <param name="key">The picture's key from <c>api/art/list</c>, or empty to use the default again.</param>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin, User
        ///
        /// Art downloads made with the user's token (a media token in <c>?jwt=</c> works) and no <c>index</c> or
        /// <c>key</c> send this picture. The ETag follows the picture, so clients see the change on their next request.
        /// </remarks>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("user-default")]
        public Task<IActionResult> SetUserDefault(string kind, string id, string key = "") =>
            Run("api/art/user-default", new() { { "kind", kind }, { "id", id }, { "key", key } }, async () =>
            {
                await ArtStore.SetUserPick(UserId, ArtStore.Parse(kind), id, key);
                return Ok(string.IsNullOrEmpty(key) ? "Using the default artwork" : "Artwork chosen");
            });
    }
}
