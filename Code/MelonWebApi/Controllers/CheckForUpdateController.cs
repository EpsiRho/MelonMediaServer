using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/settings")]
    public class CheckForUpdateUpdateController : ControllerBase
    {
        /// <summary>The newest release on <paramref name="branch"/> (this server's branch when empty), and the branches there are.</summary>
        [Authorize(Roles = "Admin, User")]
        [HttpGet("check-for-updates")]
        public async Task<IActionResult> CheckForUpdates(string branch = "")
        {
            try { return Ok(await ServerAdministration.Instance.CheckForUpdates(string.IsNullOrWhiteSpace(branch) ? null : branch)); }
            catch (ArgumentException e) { return BadRequest(e.Message); }
            catch (HttpRequestException) { return BadRequest("Failed to check for updates."); }
        }

        /// <summary>
        /// Starts updating to the newest release on <paramref name="branch"/> (this server's branch when empty; another
        /// branch switches to it). Answers once it has started; follow it with update-status.
        /// </summary>
        [Authorize(Roles = "Admin")]
        [HttpPost("update-melon")]
        public async Task<IActionResult> Update(string branch = "")
        {
            try { return await ServerAdministration.Instance.ApplyUpdate(string.IsNullOrWhiteSpace(branch) ? null : branch) ? Ok("Update started.") : Ok("Melon is up to date"); }
            catch (ArgumentException e) { return BadRequest(e.Message); }
            catch (InvalidOperationException e) { return Conflict(e.Message); }
            catch (HttpRequestException) { return BadRequest("Failed to check for updates."); }
        }

        /// <summary>
        /// Where an update is: step (idle, checking, downloading, verifying, stopping, installing, restarting, done, failed),
        /// a message, percent (-1 when unknown), and the versions. Once the step is stopping the server goes down; keep
        /// polling until it answers again, then this reports done (or failed, if the old version came back).
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("update-status")]
        public IActionResult UpdateStatus() => Ok(ServerAdministration.Instance.GetUpdateStatus());
    }
}
