using Melon.Models;
using MongoDB.Driver;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Writes edits from the database into the audio files, so they survive the next scan. Jobs are kept in the
    /// "TagJobs" collection until the file is written, so a restart picks up where it left off. Each job writes the
    /// track's current document, so it doesn't matter how many edits happened before it ran.
    /// </summary>
    public static class TagWriter
    {
        private const int MaxAttempts = 3;
        private static readonly SemaphoreSlim running = new(1, 1);
        private static readonly SemaphoreSlim wake = new(0, int.MaxValue);

        private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");
        private static IMongoCollection<TagJob> Jobs => Db.GetCollection<TagJob>("TagJobs");

        /// <summary>Queues the tracks' files for writing, under <paramref name="editId"/>.</summary>
        public static void Queue(IEnumerable<Track> tracks, string editId)
        {
            var now = DateTime.UtcNow;
            var writes = tracks.Where(t => !string.IsNullOrEmpty(t.Path)).DistinctBy(t => t._id)
                .Select(t => new ReplaceOneModel<TagJob>(Builders<TagJob>.Filter.Eq(j => j._id, t._id),
                    new TagJob { _id = t._id, Path = t.Path, EditId = editId, State = "Pending", QueuedUtc = now }) { IsUpsert = true })
                .ToList();
            if (writes.Count == 0) return;
            Jobs.BulkWrite(writes, new BulkWriteOptions { IsOrdered = false });
            wake.Release();
        }

        /// <summary>Drops jobs for tracks that are gone (deleted), so their files aren't touched.</summary>
        public static void Forget(IEnumerable<string> trackIds) =>
            Jobs.DeleteMany(Builders<TagJob>.Filter.In(j => j._id, trackIds));

        /// <summary>Puts failed jobs back in the queue.</summary>
        public static long RetryFailed()
        {
            var result = Jobs.UpdateMany(Builders<TagJob>.Filter.Eq(j => j.State, "Failed"),
                Builders<TagJob>.Update.Set(j => j.State, "Pending").Set(j => j.Attempts, 0).Set(j => j.Error, null));
            wake.Release();
            return result.ModifiedCount;
        }

        /// <summary>Writes every pending file now. The scanner calls this first, so it never reads a file that's behind.</summary>
        public static void Drain()
        {
            running.Wait();
            try { while (WriteBatch() > 0) { } }
            finally { running.Release(); }
        }

        public static async Task RunAsync(CancellationToken stopping)
        {
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    await wake.WaitAsync(TimeSpan.FromSeconds(30), stopping);
                    while (wake.CurrentCount > 0) wake.Wait(0); // one pass covers every wake-up so far
                    if (MelonScanner.Scanning || !ServerAdministration.Instance.GetStatus().DatabaseConnected) continue;
                    await running.WaitAsync(stopping);
                    try { while (!stopping.IsCancellationRequested && !MelonScanner.Scanning && WriteBatch() > 0) { } }
                    catch (Exception ex) when (!stopping.IsCancellationRequested) { Serilog.Log.Warning(ex, "Tag writing failed"); }
                    finally { running.Release(); }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }

        /// <summary>Writes up to 200 pending files. Returns how many it tried.</summary>
        private static int WriteBatch()
        {
            var batch = Jobs.Find(Builders<TagJob>.Filter.Eq(j => j.State, "Pending")).SortBy(j => j.QueuedUtc).Limit(200).ToList();
            if (batch.Count == 0) return 0;
            var tracks = Db.GetCollection<Track>("Tracks");
            var albums = Db.GetCollection<Album>("Albums");
            var byId = tracks.Find(Builders<Track>.Filter.In(t => t._id, batch.Select(j => j._id))).ToList().ToDictionary(t => t._id);
            var albumIds = byId.Values.Select(t => t.Album?._id).Where(id => id != null).Distinct().ToList();
            var albumById = albums.Find(Builders<Album>.Filter.In(a => a._id, albumIds)).ToList().ToDictionary(a => a._id);

            foreach (var job in batch)
            {
                // The track was deleted, or edited again since this batch started (a newer job replaced this one).
                if (!byId.TryGetValue(job._id, out var track))
                {
                    Jobs.DeleteOne(j => j._id == job._id && j.QueuedUtc == job.QueuedUtc);
                    continue;
                }
                try
                {
                    var file = new ATL.Track(track.Path);
                    Apply(file, track, track.Album?._id != null && albumById.TryGetValue(track.Album._id, out var a) ? a : null);
                    if (!file.Save()) throw new IOException("The file couldn't be saved (read-only, in use, or an unsupported format).");
                    // ATL can leave a FLAC's tag block with a comment count lower than the comments it wrote (seen with two
                    // multi-value fields), which Windows' decoder rejects. Put the right count back.
                    if (AudioFiles.RepairTagCountInPlace(track.Path))
                        Serilog.Log.Information("Tag writer: fixed the tag count in {Path}", track.Path);
                    // The database already matches the file, so the next quick scan doesn't need to read it again.
                    tracks.UpdateOne(t => t._id == track._id, Builders<Track>.Update.Set(t => t.LastModified, File.GetLastWriteTimeUtc(track.Path)));
                    Jobs.DeleteOne(j => j._id == job._id && j.QueuedUtc == job.QueuedUtc);
                }
                catch (Exception ex)
                {
                    int attempts = job.Attempts + 1;
                    Jobs.UpdateOne(j => j._id == job._id && j.QueuedUtc == job.QueuedUtc,
                        Builders<TagJob>.Update.Set(j => j.Attempts, attempts).Set(j => j.Error, ex.Message)
                                               .Set(j => j.State, attempts >= MaxAttempts ? "Failed" : "Pending")
                                               .Set(j => j.QueuedUtc, DateTime.UtcNow)); // to the back of the queue
                    Serilog.Log.Warning("Couldn't write tags to {Path}: {Error}", track.Path, ex.Message);
                }
            }
            return batch.Count;
        }

        /// <summary>
        /// Sets the file's tags from the database. Artists go in both the display tag and the multi-value tag (ARTISTS,
        /// ALBUMARTISTS), which the scanner reads first, so a name with "," "&" or "/" in it comes back whole.
        /// </summary>
        public static void Apply(ATL.Track file, Track track, Album? album)
        {
            var sep = ATL.Settings.DisplayValueSeparator.ToString();
            file.Title = track.Name ?? "";
            var artists = (track.TrackArtists ?? []).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            file.Artist = string.Join(sep, artists);
            SetField(file, "ARTISTS", [], string.Join(sep, artists));

            file.Album = album?.Name ?? track.Album?.Name ?? "";
            var albumArtists = (album?.AlbumArtists ?? []).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (albumArtists.Count > 0)
            {
                file.AlbumArtist = string.Join(sep, albumArtists);
                SetField(file, "ALBUMARTISTS", ["ALBUM_ARTISTS"], string.Join(sep, albumArtists));
            }

            if (track.Position > 0) file.TrackNumber = track.Position;
            if (track.Disc > 0) file.DiscNumber = track.Disc;
            if (track.TrackGenres != null) file.Genre = string.Join(sep, track.TrackGenres);
            // Never write a date of 0: a track with no date keeps whatever the file has.
            if (track.ReleaseDate.Year > 1) file.Date = track.ReleaseDate;
            else if (int.TryParse(track.Year, out int year) && year > 0) file.Year = year;

            if (!string.IsNullOrEmpty(track.ISRC)) SetField(file, "ISRC", ["TSRC"], track.ISRC);
            if (!string.IsNullOrEmpty(track.MusicBrainzID))
                SetField(file, "MUSICBRAINZ_RELEASETRACKID", ["MusicBrainz Release Track Id"], track.MusicBrainzID);
            if (album != null)
            {
                if (!string.IsNullOrEmpty(album.Publisher)) file.Publisher = album.Publisher;
                SetField(file, "RELEASESTATUS", ["MusicBrainz Album Status"], album.ReleaseStatus ?? "");
                SetField(file, "RELEASETYPE", ["MusicBrainz Album Type"], album.ReleaseType ?? "");
            }

            // The database is what the admin last saved, so an empty list clears the file's chapters too (a scan keeps the
            // database's chapters when the file has none, never the other way round). Each chapter runs until the next.
            if (file.Chapters != null && track.Chapters != null && (track.Chapters.Count > 0 || file.Chapters.Count > 0))
            {
                var sorted = track.Chapters.OrderBy(c => c.Timestamp).ToList();
                uint end = (uint)Math.Max(0, file.DurationMs);
                file.Chapters.Clear();
                for (int i = 0; i < sorted.Count; i++)
                {
                    uint start = (uint)sorted[i].Timestamp.TotalMilliseconds;
                    uint stop = i + 1 < sorted.Count ? (uint)sorted[i + 1].Timestamp.TotalMilliseconds : Math.Max(end, start);
                    file.Chapters.Add(new ATL.ChapterInfo { Title = sorted[i].Title, Subtitle = sorted[i].Description, StartTime = start, EndTime = stop });
                }
            }
        }

        /// <summary>
        /// Sets a custom field under the name the file already uses for it (taggers spell them differently, like
        /// "MusicBrainz Release Track Id" in MP3s), or <paramref name="key"/> if it has none. An empty value removes it.
        /// </summary>
        private static void SetField(ATL.Track file, string key, string[] otherNames, string value)
        {
            var names = otherNames.Prepend(key).ToList();
            var existing = file.AdditionalFields.Keys.Where(k => names.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
            if (string.IsNullOrEmpty(value))
            {
                foreach (var k in existing) file.AdditionalFields.Remove(k);
                return;
            }
            if (existing.Count == 0) file.AdditionalFields[key] = value;
            else foreach (var k in existing) file.AdditionalFields[k] = value;
        }

        /// <summary>Reads a custom field under any of its names (see <see cref="SetField"/>).</summary>
        public static string Field(ATL.Track file, params string[] names)
        {
            foreach (var kv in file.AdditionalFields)
                if (names.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value)) return kv.Value;
            return "";
        }

        /// <summary>Progress of the latest edits' file writes, newest first.</summary>
        public static List<EditProgress> Progress(int count)
        {
            var edits = Db.GetCollection<EditRecord>("Edits").Find(Builders<EditRecord>.Filter.Empty)
                          .SortByDescending(e => e.CreatedUtc).Limit(count).ToList();
            var ids = edits.Select(e => e._id).ToList();
            var jobs = Jobs.Find(Builders<TagJob>.Filter.In(j => j.EditId, ids)).ToList().ToLookup(j => j.EditId);
            return edits.Select(e =>
            {
                var mine = jobs[e._id].ToList();
                int pending = mine.Count(j => j.State == "Pending"), failed = mine.Count(j => j.State == "Failed");
                return new EditProgress
                {
                    _id = e._id, Description = e.Description, CreatedUtc = e.CreatedUtc, Files = e.Files,
                    Pending = pending, Failed = failed, Written = Math.Max(0, e.Files - pending - failed),
                    Failures = mine.Where(j => j.State == "Failed").ToList()
                };
            }).ToList();
        }
    }
}
