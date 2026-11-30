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
    /// A track's chapters on their own, so saving them doesn't mean sending the whole track back through api/update/track.
    /// </summary>
    [ApiController]
    [Route("api/chapters")]
    public class ChaptersController : ControllerBase
    {
        /// <summary>Most chapters one track may have.</summary>
        public const int MaxChapters = 1000;

        private readonly ILogger<ChaptersController> _logger;

        public ChaptersController(ILogger<ChaptersController> logger)
        {
            _logger = logger;
        }

        private static IMongoCollection<Track> Tracks() =>
            new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<Track>("Tracks");

        /// <summary>A track's chapters, in time order.</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet]
        public ObjectResult GetChapters(string id)
        {
            var userId = User.FindFirstValue(ClaimTypes.UserData);
            var args = new WebApiEventArgs("api/chapters", userId, new Dictionary<string, object>() { { "id", id } });

            var track = Tracks().Find(Builders<Track>.Filter.Eq(x => x._id, id))
                                .Project<Track>(Builders<Track>.Projection.Include(x => x._id).Include(x => x.Chapters))
                                .FirstOrDefault();
            if (track == null)
            {
                args.SendEvent("Track not found", 404, Program.mWebApi);
                return new ObjectResult("Track not found") { StatusCode = 404 };
            }

            args.SendEvent("Sent chapters", 200, Program.mWebApi);
            return new ObjectResult((track.Chapters ?? new List<Chapter>()).OrderBy(c => c.Timestamp).ToList()) { StatusCode = 200 };
        }

        /// <summary>
        /// Replaces a track's chapters with <paramref name="chapters"/> (an empty list clears them), in the database and,
        /// where the file format supports chapters, in the file's tags. Chapters without an id get one.
        /// </summary>
        [Authorize(Roles = "Admin")]
        [HttpPut]
        public async Task<ObjectResult> PutChapters(string id, [FromBody] List<Chapter> chapters)
        {
            var userId = User.FindFirstValue(ClaimTypes.UserData);
            var args = new WebApiEventArgs("api/chapters", userId, new Dictionary<string, object>() { { "id", id } });

            if (string.IsNullOrEmpty(id) || chapters == null)
            {
                args.SendEvent("Invalid chapters", 400, Program.mWebApi);
                return new ObjectResult("Invalid chapters.") { StatusCode = 400 };
            }
            if (chapters.Count > MaxChapters)
            {
                args.SendEvent("Too many chapters", 400, Program.mWebApi);
                return new ObjectResult($"A track can have at most {MaxChapters} chapters.") { StatusCode = 400 };
            }
            if (chapters.Any(c => c == null || c.Timestamp < TimeSpan.Zero))
            {
                args.SendEvent("Invalid chapter timestamp", 400, Program.mWebApi);
                return new ObjectResult("Chapter timestamps must be 0 or later.") { StatusCode = 400 };
            }

            var collection = Tracks();
            var filter = Builders<Track>.Filter.Eq(x => x._id, id);
            var track = await collection.Find(filter).FirstOrDefaultAsync();
            if (track == null)
            {
                args.SendEvent("Track not found", 404, Program.mWebApi);
                return new ObjectResult("Track not found") { StatusCode = 404 };
            }

            var sorted = chapters.OrderBy(c => c.Timestamp).Select(c => new Chapter
            {
                _id = string.IsNullOrEmpty(c._id) ? ObjectId.GenerateNewId().ToString() : c._id,
                Title = c.Title ?? "",
                Description = c.Description ?? "",
                Timestamp = c.Timestamp,
                Tracks = c.Tracks ?? new List<DbLink>(),
                Albums = c.Albums ?? new List<DbLink>(),
                Artists = c.Artists ?? new List<DbLink>(),
            }).ToList();

            bool fileUpdated = false;
            try
            {
                var atlTrack = new ATL.Track(track.Path);
                if (atlTrack.Chapters != null)
                {
                    uint end = (uint)Math.Max(0, atlTrack.DurationMs);
                    atlTrack.Chapters.Clear();
                    for (int i = 0; i < sorted.Count; i++)
                    {
                        uint start = (uint)sorted[i].Timestamp.TotalMilliseconds;
                        // ID3 CHAP and MP4 chapters store an end time; each chapter runs until the next one starts.
                        uint stop = i + 1 < sorted.Count ? (uint)sorted[i + 1].Timestamp.TotalMilliseconds : Math.Max(end, start);
                        atlTrack.Chapters.Add(new ATL.ChapterInfo { Title = sorted[i].Title, Subtitle = sorted[i].Description, StartTime = start, EndTime = stop });
                    }
                    fileUpdated = atlTrack.Save();
                }
            }
            catch (Exception ex)
            {
                // The database still gets the chapters: a read-only or unsupported file shouldn't lose the edit.
                _logger.LogError(ex, "Error writing chapters to file for track ID: {TrackId}", id);
            }

            await collection.UpdateOneAsync(filter, Builders<Track>.Update.Set(x => x.Chapters, sorted));

            args.SendEvent(fileUpdated ? "Chapters updated" : "Chapters updated in database only", 200, Program.mWebApi);
            return new ObjectResult(new { chapters = sorted, fileUpdated }) { StatusCode = 200 };
        }
    }
}
