using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Melon.Models
{
    /// <summary>
    /// Where an update is. The server reports it while it is up; once it stops, the updater writes the same record to
    /// <c>update-status.json</c> in Melon's data folder, so local controllers can follow the file swap, and the new server
    /// marks it done when it starts. Shared with MelonInstaller as a linked source file, so it must not depend on anything
    /// else in MelonLib.
    /// </summary>
    /// <param name="Step">One of the <see cref="Steps"/> names.</param>
    /// <param name="Percent">Progress of the current step, 0–100, or -1 when the step can't tell.</param>
    /// <param name="FromVersion">The version being replaced, like "Beta-0.9.1.4".</param>
    /// <param name="ToVersion">The version being installed, like "Beta-0.9.2.0".</param>
    public sealed record UpdateProgress(string Step, string Message, double Percent, string FromVersion, string ToVersion,
        DateTime UpdatedUtc, string? Error = null)
    {
        public const string FileName = "update-status.json";

        public static class Steps
        {
            public const string Idle = "idle";
            public const string Checking = "checking";
            public const string Downloading = "downloading";
            public const string Verifying = "verifying";
            /// <summary>Stopping scans and other background work, then the server.</summary>
            public const string Stopping = "stopping";
            /// <summary>Swapping the files. The server is down.</summary>
            public const string Installing = "installing";
            /// <summary>The new server is starting.</summary>
            public const string Restarting = "restarting";
            public const string Done = "done";
            public const string Failed = "failed";
        }

        public static UpdateProgress Idle(string version) => new(Steps.Idle, "", -1, version, "", DateTime.UtcNow);

        /// <summary>True from the first step until the new server is up (or the update failed).</summary>
        [JsonIgnore]
        public bool Active => Step is not (Steps.Idle or Steps.Done or Steps.Failed);

        /// <summary>True while the server is down for the swap and restart, when only the status file knows the step.</summary>
        [JsonIgnore]
        public bool ServerDown => Step is Steps.Installing or Steps.Restarting;

        public UpdateProgress At(string step, string message, double percent = -1) =>
            this with { Step = step, Message = message, Percent = percent, UpdatedUtc = DateTime.UtcNow, Error = null };

        public UpdateProgress Fail(string message, string? error = null) =>
            this with { Step = Steps.Failed, Message = message, Percent = -1, UpdatedUtc = DateTime.UtcNow, Error = error };

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static string PathIn(string dataDirectory) => Path.Combine(dataDirectory, FileName);

        /// <summary>Writes to a temporary file first, so a reader never sees half a record.</summary>
        public void Write(string dataDirectory)
        {
            Directory.CreateDirectory(dataDirectory);
            var path = PathIn(dataDirectory);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>The last record written, or null when there is none or it can't be read right now.</summary>
        public static UpdateProgress? Read(string dataDirectory)
        {
            try
            {
                var path = PathIn(dataDirectory);
                return File.Exists(path) ? JsonSerializer.Deserialize<UpdateProgress>(File.ReadAllText(path), Json) : null;
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
        }
    }
}
