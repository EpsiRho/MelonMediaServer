using System.Security.Claims;
using Melon.LocalClasses;
using Melon.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MelonWebApi.Controllers
{
    /// <summary>
    /// Volume leveling. The server measures each song's loudness (EBU R128 / BS.1770) and its album's, and clients turn
    /// that into a volume change toward the level the listener picked: gain = target − lufs, held down so the song's
    /// peak stays under full scale. TrackGain / AlbumGain are the same numbers at ReplayGain 2's −18 LUFS, for clients
    /// that just want ReplayGain. Songs not measured yet are listed in <c>pending</c> and measured right away.
    /// </summary>
    [ApiController]
    [Route("api/loudness")]
    public class LoudnessController : ControllerBase
    {
        private const string Disabled = "Volume leveling is turned off on this server.";

        private string? CurrentUser => ((ClaimsIdentity?)User.Identity)?.Claims
            .Where(c => c.Type == ClaimTypes.UserData).Select(c => c.Value).FirstOrDefault();

        public sealed class LoudnessRequest { public string[]? Ids { get; set; } }

        public sealed class LoudnessSettingsRequest
        {
            public bool? Enabled { get; set; }
            public bool? Background { get; set; }
            public int? Workers { get; set; }
        }

        /// <summary>Loudness for up to 500 tracks, comma separated.</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("tracks")]
        public IActionResult Get(string ids) => Lookup(ids?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        /// <summary>The same, with the ids in the body.</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("tracks")]
        public IActionResult Post([FromBody] LoudnessRequest request) => Lookup(request?.Ids);

        private IActionResult Lookup(string[]? ids)
        {
            if (!LoudnessService.Instance.Enabled) return StatusCode(403, Disabled);
            if (ids == null || ids.Length == 0) return BadRequest("Ids are required.");
            if (ids.Length > LoudnessService.MaxIds) return BadRequest($"Ask for at most {LoudnessService.MaxIds} tracks at a time.");
            var (known, pending) = LoudnessService.Instance.Lookup(ids);
            return Ok(new { reference = LoudnessService.Reference, tracks = known, pending });
        }

        /// <summary>Settings and progress, for administrators.</summary>
        [Authorize(Roles = "Admin")]
        [HttpGet("status")]
        public IActionResult Status() => Ok(LoudnessService.Instance.GetStatus());

        /// <summary>Turns leveling on or off, and the background measuring of the whole library.</summary>
        [Authorize(Roles = "Admin")]
        [HttpPost("settings")]
        public IActionResult Settings([FromBody] LoudnessSettingsRequest request)
        {
            var args = new WebApiEventArgs("api/loudness/settings", CurrentUser, new Dictionary<string, object>());
            try { LoudnessService.Instance.Configure(request.Enabled, request.Background, request.Workers); }
            catch (ArgumentException ex) { args.SendEvent(ex.Message, 400, Program.mWebApi); return BadRequest(ex.Message); }
            args.SendEvent("Loudness settings updated", 200, Program.mWebApi);
            return Ok(LoudnessService.Instance.GetStatus());
        }

        /// <summary>Forgets every measurement so the library is measured again.</summary>
        [Authorize(Roles = "Admin")]
        [HttpDelete("measurements")]
        public IActionResult Reset()
        {
            LoudnessService.Instance.Reset();
            new WebApiEventArgs("api/loudness/measurements", CurrentUser, new Dictionary<string, object>()).SendEvent("Loudness measurements cleared", 200, Program.mWebApi);
            return Ok(LoudnessService.Instance.GetStatus());
        }
    }
}
