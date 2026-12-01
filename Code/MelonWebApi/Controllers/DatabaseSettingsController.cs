using Microsoft.AspNetCore.Mvc;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using Melon.Models;
using MongoDB.Driver;
using MelonWebApi.Middleware;

namespace YourNamespace.Controllers
{
    [ApiController]
    [Route("api/settings/db")]
    public class DatabaseController : ControllerBase
    {

        // Backup Database
        [Authorize(Roles = "Admin")]
        [HttpPost("backup")]
        public IActionResult BackupDatabase()
        {
            var success = ServerAdministration.Instance.BackupDatabase();
            if (success)
            {
                return Ok("Database backup completed successfully.");
            }
            else
            {
                return BadRequest("Failed to backup database.");
            }
        }

        // View Backups
        [Authorize(Roles = "Admin")]
        [HttpGet("view-backups")]
        public IActionResult ViewBackups()
        {
            var backupFiles = ServerAdministration.Instance.ListBackups();
            return Ok(backupFiles);
        }

        // Load from Backup
        [Authorize(Roles = "Admin")]
        [HttpPost("load-backup")]
        public IActionResult LoadFromBackup(string backupFileName)
        {
            try { ServerAdministration.Instance.RestoreBackup(backupFileName); }
            catch (FileNotFoundException) { return NotFound("Backup file not found."); }
            return Ok("Database loaded from backup successfully.");
        }

        // Reset Database
        [Authorize(Roles = "Admin")]
        [HttpPost("reset")]
        public IActionResult ResetDatabase()
        {
            ServerAdministration.Instance.ResetDatabase();
            return Ok("Database reset successfully.");
        }

        // Export Playlist
        [Authorize(Roles = "Admin, User")]
        [HttpGet("export-playlist")]
        public IActionResult ExportPlaylist(string format, string playlistId)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            try
            {
                if (string.IsNullOrEmpty(curId)) return Forbid();
                var export = Transfer.GetPlaylistExport(playlistId, format, curId);
                return File(System.Text.Encoding.UTF8.GetBytes(export.Contents), "application/octet-stream", export.Name);
            }
            catch (FileNotFoundException) { return NotFound("Playlist not found."); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        // Import Playlist
        [Authorize(Roles = "Admin, User")]
        [HttpPost("import-playlist")]
        [UploadLimit(UploadKind.PlaylistImport)]
        public async Task<IActionResult> ImportPlaylist(IFormFile plstFile)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            if (plstFile == null)
            {
                return BadRequest("No file uploaded.");
            }

            if (string.IsNullOrEmpty(curId)) return Forbid();
            if (plstFile.Length > UploadLimitAttribute.Bytes(UploadKind.PlaylistImport)) return BadRequest("Playlist file is too large.");
            // The extension picks the parser, so keep it, but only as a short plain extension (no paths or streams).
            var extension = Path.GetExtension(Path.GetFileName(plstFile.FileName ?? ""));
            if (!System.Text.RegularExpressions.Regex.IsMatch(extension, @"^\.[A-Za-z0-9]{1,8}$")) return BadRequest("File Not Supported.");
            var tempFilePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + extension);
            try
            {
                await using (var stream = new FileStream(tempFilePath, FileMode.CreateNew)) await plstFile.CopyToAsync(stream);
                return ServerAdministration.Instance.ImportPlaylists(tempFilePath, curId) == 1
                    ? Ok("Playlist imported successfully.") : BadRequest("File Not Supported.");
            }
            finally { System.IO.File.Delete(tempFilePath); }
        }

        // Get Queue Cleanup Frequency
        [Authorize(Roles = "Admin")]
        [HttpGet("queue-cleanup-frequency")]
        public IActionResult GetQueueCleanupFrequency()
        {
            return Ok(ServerAdministration.Instance.GetSettings().QueueCleanupHours);
        }

        // Set Queue Cleanup Frequency
        [Authorize(Roles = "Admin")]
        [HttpPost("queue-cleanup-frequency")]
        public IActionResult SetQueueCleanupFrequency(double frequencyInHours)
        {
            try { ServerAdministration.Instance.SetQueueCleanupHours(frequencyInHours); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            return Ok("Queue cleanup frequency updated successfully.");
        }

        /// <summary>Minutes a deleted track can be recovered before its file is deleted.</summary>
        [Authorize(Roles = "Admin")]
        [HttpGet("deletion-grace-minutes")]
        public IActionResult GetDeletionGraceMinutes() => Ok(ServerAdministration.Instance.GetSettings().DeletionGraceMinutes);

        /// <summary>Sets how many minutes (0 to 43200) a deleted track can be recovered before its file is deleted.</summary>
        [Authorize(Roles = "Admin")]
        [HttpPost("deletion-grace-minutes")]
        public IActionResult SetDeletionGraceMinutes(double minutes)
        {
            try { ServerAdministration.Instance.SetDeletionGraceMinutes(minutes); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            return Ok("Deletion wait updated.");
        }
    }
}
