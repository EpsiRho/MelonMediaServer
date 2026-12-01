using Melon.LocalClasses;
using Melon.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MelonWebApi.Controllers
{
    /// <summary>
    /// Edits to tracks, albums and artists. Each edit changes the database at once and queues the affected audio files
    /// for a tag write, so the change survives the next scan. Only the fields sent change. Edits are refused (409)
    /// while a library scan is running. Follow the file writes with <c>api/update/jobs</c>.
    /// </summary>
    [ApiController]
    [Route("api/update")]
    public class UpdateController : ControllerBase
    {
        private string UserId => User.FindFirstValue(ClaimTypes.UserData) ?? "";

        private async Task<IActionResult> Run(string endpoint, Func<Task<EditResult>> edit)
        {
            var args = new WebApiEventArgs(endpoint, UserId, new Dictionary<string, object>());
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

        /// <summary>Edits a track. Send only the fields to change (sending a whole track also works).</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        ///
        /// Artists and the album can be given by <c>_id</c>, or by <c>Name</c> alone: an artist by that name is used
        /// (or created), and an album by that name and the track's album artists is used (or created), so a track
        /// can be moved to another album in one call.
        /// </remarks>
        /// <response code="200">The edit's result, with the id to follow its file writes.</response>
        /// <response code="404">The track (or an artist or album it names) wasn't found.</response>
        /// <response code="409">A library scan is running.</response>
        [Authorize(Roles = "Admin")]
        [HttpPut("track")]
        public Task<IActionResult> UpdateTrack(string id, [FromBody] TrackEdit edit) =>
            Run($"api/update/track/{id}", () => LibraryEditor.EditTrack(id, edit ?? new(), UserId));

        /// <summary>Applies one edit to several tracks: set their artists, genres, disc or year, or move them to an album.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPut("tracks")]
        public Task<IActionResult> UpdateTracks([FromBody] BulkTrackEdit edit) =>
            Run("api/update/tracks", () => LibraryEditor.EditTracks(edit?.Ids ?? [], edit?.Edit ?? new(), UserId));

        /// <summary>Edits an album. Send only the fields to change.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        ///
        /// The release date and genres are set on every track of the album (an album's date and genres come from its
        /// tracks). Renaming an album to the name and artists of another album merges the two, or, when their disc and
        /// track numbers clash, links them as variants.
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPut("album")]
        public Task<IActionResult> UpdateAlbum(string id, [FromBody] AlbumEdit edit) =>
            Run($"api/update/album/{id}", () => LibraryEditor.EditAlbum(id, edit ?? new(), UserId));

        /// <summary>Edits an artist. Renaming to the name of another artist merges this one into it.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPut("artist")]
        public Task<IActionResult> UpdateArtist(string id, [FromBody] ArtistEdit edit) =>
            Run($"api/update/artist/{id}", () => LibraryEditor.EditArtist(id, edit ?? new(), UserId));

        /// <summary>Merges artists into one: credits move to the target, plays and ratings add up, the sources go.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("artist/merge")]
        public Task<IActionResult> MergeArtists([FromBody] MergeRequest merge) =>
            Run("api/update/artist/merge", () => LibraryEditor.MergeArtists(merge?.TargetId ?? "", merge?.SourceIds ?? [], UserId));

        /// <summary>Merges albums into one: tracks move to the target, plays and ratings add up, the sources go.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("album/merge")]
        public Task<IActionResult> MergeAlbums([FromBody] MergeRequest merge) =>
            Run("api/update/album/merge", () => LibraryEditor.MergeAlbums(merge?.TargetId ?? "", merge?.SourceIds ?? [], UserId));

        /// <summary>Progress of the latest edits' file writes, newest first, with the files that couldn't be written.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpGet("jobs")]
        public IActionResult Jobs(int count = 25) => Ok(TagWriter.Progress(Math.Clamp(count, 1, 200)));

        /// <summary>Tries the files that couldn't be written again.</summary>
        /// <remarks>
        /// ### Authorization: JWT
        /// - **Valid roles**: Admin
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("jobs/retry")]
        public IActionResult RetryJobs() => Ok(TagWriter.RetryFailed());
    }
}
