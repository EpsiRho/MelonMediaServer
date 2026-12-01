using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Deleting tracks. A deleted track leaves the library straight away (its document moves to "Trash", so nothing
    /// that lists tracks can see it) and its file is deleted after a wait (<see cref="Settings.DeletionGraceMinutes"/>),
    /// during which it can be recovered. Albums and artists left with nothing wait in "TrashDocs" the same way.
    /// </summary>
    public static partial class LibraryEditor
    {
        private static IMongoCollection<TrashEntry> Trash => Db.GetCollection<TrashEntry>("Trash");
        private static IMongoCollection<TrashDoc> TrashDocs => Db.GetCollection<TrashDoc>("TrashDocs");
        private static IMongoCollection<RemovedTrack> Removed => Db.GetCollection<RemovedTrack>("RemovedTracks");

        public static TimeSpan GracePeriod => TimeSpan.FromMinutes(Math.Max(0, StateManager.MelonSettings.DeletionGraceMinutes));

        /// <summary>Paths of tracks waiting to be deleted. The scanner leaves these files alone.</summary>
        public static HashSet<string> TrashedPaths() =>
            Trash.Find(Builders<TrashEntry>.Filter.Empty).Project(e => e.Track.Path).ToList()
                 .Where(p => !string.IsNullOrEmpty(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        public static Task<EditResult> DeleteTracks(List<string> ids, string userId) => Exclusive(async () =>
        {
            var tracks = await Tracks.Find(Builders<Track>.Filter.In(t => t._id, ids ?? [])).ToListAsync();
            if (tracks.Count == 0) throw new EditException(404, "Track not found.");
            await TrashTracks(tracks, "track", userId);
            return new EditResult { Message = $"{tracks.Count} track(s) will be deleted in {GracePeriod.TotalMinutes:0} minutes." };
        });

        public static Task<EditResult> DeleteAlbum(string id, string userId) => Exclusive(async () =>
        {
            var album = await Albums.Find(a => a._id == id).FirstOrDefaultAsync() ?? throw new EditException(404, "Album not found.");
            var tracks = await Tracks.Find(t => t.Album._id == id).ToListAsync();
            await TrashTracks(tracks, "album", userId);
            // A track-less album isn't removed by TrashTracks (it only looks at albums it emptied).
            if (tracks.Count == 0) await TrashOrphans([id], []);
            return new EditResult { Id = id, Message = $"\"{album.Name}\" ({tracks.Count} tracks) will be deleted in {GracePeriod.TotalMinutes:0} minutes." };
        });

        /// <summary>
        /// Deletes the artist's releases (albums they're the album artist of) and tracks only they're credited on. On
        /// anyone else's tracks they're just taken off the credits.
        /// </summary>
        public static Task<EditResult> DeleteArtist(string id, string userId) => Exclusive(async () =>
        {
            var artist = await Artists.Find(a => a._id == id).FirstOrDefaultAsync() ?? throw new EditException(404, "Artist not found.");
            var albumIds = await Albums.Find(Builders<Album>.Filter.ElemMatch(a => a.AlbumArtists, l => l._id == id)).Project(a => a._id).ToListAsync();
            var credited = await Tracks.Find(Builders<Track>.Filter.ElemMatch(t => t.TrackArtists, l => l._id == id)
                                             | Builders<Track>.Filter.In(t => t.Album._id, albumIds)).ToListAsync();
            var delete = credited.Where(t => albumIds.Contains(t.Album?._id ?? "") || (t.TrackArtists ?? []).All(a => a._id == id)).ToList();
            var uncredit = credited.Except(delete).ToList();

            foreach (var t in uncredit) t.TrackArtists = t.TrackArtists.Where(a => a._id != id).ToList();
            if (uncredit.Count > 0)
                await Tracks.BulkWriteAsync(uncredit.Select(t => new ReplaceOneModel<Track>(Builders<Track>.Filter.Eq(x => x._id, t._id), t)));
            foreach (var albumId in uncredit.Select(t => t.Album?._id).Where(a => a != null).Distinct()) await RefreshAlbum(albumId!);

            await TrashTracks(delete, "artist", userId);
            await TrashOrphans([], [id]);
            var result = Finish(NewEdit($"Remove \"{artist.Name}\" from {uncredit.Count} track(s)", userId), uncredit, id, "");
            result.Message = $"\"{artist.Name}\" ({delete.Count} tracks) will be deleted in {GracePeriod.TotalMinutes:0} minutes."
                             + (uncredit.Count > 0 ? $" Removed from the credits of {uncredit.Count} other track(s)." : "");
            return result;
        });

        private static async Task TrashTracks(List<Track> tracks, string reason, string userId)
        {
            if (tracks.Count == 0) return;
            var now = DateTime.UtcNow;
            var purgeAt = now + GracePeriod;
            var ids = tracks.Select(t => t._id).ToList();
            await Trash.BulkWriteAsync(tracks.Select(t => new ReplaceOneModel<TrashEntry>(Builders<TrashEntry>.Filter.Eq(e => e._id, t._id),
                new TrashEntry { _id = t._id, Track = t, DeletedUtc = now, PurgeAtUtc = purgeAt, DeletedBy = userId ?? "", Reason = reason }) { IsUpsert = true }));
            await Removed.BulkWriteAsync(tracks.Select(t => new ReplaceOneModel<RemovedTrack>(Builders<RemovedTrack>.Filter.Eq(r => r._id, t._id),
                new RemovedTrack { _id = t._id, Name = t.Name, RemovedUtc = now }) { IsUpsert = true }));
            await Tracks.DeleteManyAsync(Builders<Track>.Filter.In(t => t._id, ids));
            TagWriter.Forget(ids);

            var albumIds = tracks.Select(t => t.Album?._id).Where(a => a != null).Distinct().ToList();
            var artistIds = tracks.SelectMany(t => t.TrackArtists ?? []).Select(a => a._id).Distinct().ToList();
            var emptied = new List<string>();
            foreach (var albumId in albumIds)
            {
                if (await Tracks.Find(t => t.Album._id == albumId).AnyAsync()) await RefreshAlbum(albumId!);
                else emptied.Add(albumId!);
            }
            await TrashOrphans(emptied, artistIds);
        }

        /// <summary>
        /// Moves emptied albums, and artists nothing in the library credits any more, to TrashDocs until the purge.
        /// </summary>
        private static async Task TrashOrphans(List<string> albumIds, List<string> artistIds)
        {
            var purgeAt = DateTime.UtcNow + GracePeriod;
            var albums = await Albums.Find(Builders<Album>.Filter.In(a => a._id, albumIds)).ToListAsync();
            foreach (var album in albums)
            {
                await TrashDocs.ReplaceOneAsync(d => d._id == album._id, new TrashDoc { _id = album._id, Kind = "Album", Album = album, PurgeAtUtc = purgeAt },
                                                new ReplaceOptions { IsUpsert = true });
                await Albums.DeleteOneAsync(a => a._id == album._id);
                await Albums.UpdateManyAsync(Builders<Album>.Filter.ElemMatch(a => a.Variants, l => l._id == album._id),
                                             Builders<Album>.Update.PullFilter(a => a.Variants, l => l._id == album._id));
            }
            artistIds = artistIds.Concat(albums.SelectMany(a => a.AlbumArtists ?? []).Select(a => a._id)).Distinct().ToList();
            foreach (var artistId in artistIds)
            {
                bool used = await Tracks.Find(Builders<Track>.Filter.ElemMatch(t => t.TrackArtists, l => l._id == artistId)).AnyAsync()
                            || await Albums.Find(Builders<Album>.Filter.ElemMatch(a => a.AlbumArtists, l => l._id == artistId)
                                                 | Builders<Album>.Filter.ElemMatch(a => a.ContributingArtists, l => l._id == artistId)).AnyAsync();
                if (used) continue;
                var artist = await Artists.Find(a => a._id == artistId).FirstOrDefaultAsync();
                if (artist == null) continue;
                await TrashDocs.ReplaceOneAsync(d => d._id == artistId, new TrashDoc { _id = artistId, Kind = "Artist", Artist = artist, PurgeAtUtc = purgeAt },
                                                new ReplaceOptions { IsUpsert = true });
                await Artists.DeleteOneAsync(a => a._id == artistId);
                await Artists.UpdateManyAsync(Builders<Artist>.Filter.ElemMatch(a => a.ConnectedArtists, l => l._id == artistId),
                                              Builders<Artist>.Update.PullFilter(a => a.ConnectedArtists, l => l._id == artistId));
            }
        }

        /// <summary>Tracks waiting to be deleted, soonest first.</summary>
        public static List<TrashView> ListTrash()
        {
            var now = DateTime.UtcNow;
            return Trash.Find(Builders<TrashEntry>.Filter.Empty).SortBy(e => e.PurgeAtUtc).ToList().Select(e => new TrashView
            {
                _id = e._id, Name = e.Track.Name, Album = e.Track.Album, TrackArtists = e.Track.TrackArtists ?? [], Reason = e.Reason,
                DeletedBy = e.DeletedBy, DeletedUtc = e.DeletedUtc, PurgeAtUtc = e.PurgeAtUtc,
                SecondsLeft = Math.Max(0, (e.PurgeAtUtc - now).TotalSeconds), PurgeError = e.PurgeError
            }).ToList();
        }

        /// <summary>
        /// Puts tracks back in the library, with their album and artists if those went too. Tracks already purged can't
        /// come back; they're reported as missing.
        /// </summary>
        public static Task<EditResult> Recover(List<string> ids, string userId) => Exclusive(async () =>
        {
            var entries = await Trash.Find(Builders<TrashEntry>.Filter.In(e => e._id, ids ?? [])).ToListAsync();
            if (entries.Count == 0) throw new EditException(404, "Nothing to recover: those tracks aren't waiting for deletion (already deleted, or never were).");
            var albumIds = new HashSet<string>();
            foreach (var e in entries)
            {
                var t = e.Track;
                if (t.Album?._id != null && await RestoreDoc(t.Album._id) is Album album)
                    foreach (var a in album.AlbumArtists ?? []) await RestoreDoc(a._id);
                foreach (var a in t.TrackArtists ?? []) await RestoreDoc(a._id);
                await Tracks.ReplaceOneAsync(x => x._id == t._id, t, new ReplaceOptions { IsUpsert = true });
                if (t.Album?._id != null) albumIds.Add(t.Album._id);
            }
            var recovered = entries.Select(e => e._id).ToList();
            await Trash.DeleteManyAsync(Builders<TrashEntry>.Filter.In(e => e._id, recovered));
            await Removed.DeleteManyAsync(Builders<RemovedTrack>.Filter.In(r => r._id, recovered));
            foreach (var albumId in albumIds) { await RefreshAlbum(albumId); await Reconcile(albumId); }

            var missing = (ids ?? []).Except(recovered).Count();
            return new EditResult
            {
                Id = recovered.FirstOrDefault(),
                Message = $"{recovered.Count} track(s) recovered." + (missing > 0 ? $" {missing} couldn't be (already deleted, or never were)." : "")
            };
        });

        /// <summary>Brings an album or artist back from TrashDocs if it's there. Returns the album when one was restored.</summary>
        private static async Task<Album?> RestoreDoc(string id)
        {
            var doc = await TrashDocs.Find(d => d._id == id).FirstOrDefaultAsync();
            if (doc == null) return null;
            if (doc.Album != null) await Albums.ReplaceOneAsync(a => a._id == id, doc.Album, new ReplaceOptions { IsUpsert = true });
            if (doc.Artist != null) await Artists.ReplaceOneAsync(a => a._id == id, doc.Artist, new ReplaceOptions { IsUpsert = true });
            await TrashDocs.DeleteOneAsync(d => d._id == id);
            return doc.Album;
        }

        /// <summary>
        /// Deletes the files of tracks whose wait is over, and everything that pointed at them. Play history keeps
        /// its records; they show as a removed song. A file that can't be deleted stays in the trash and is tried again.
        /// </summary>
        public static Task<int> PurgeDue() => Exclusive(async () =>
        {
            var now = DateTime.UtcNow;
            var due = await Trash.Find(e => e.PurgeAtUtc <= now).ToListAsync();
            var purged = new List<string>();
            foreach (var e in due)
            {
                var path = e.Track.Path;
                // Back in the library (a restored backup): it isn't deleted any more, so the file stays.
                if (await Tracks.Find(t => t._id == e._id || t.Path == path).AnyAsync())
                {
                    await Trash.DeleteOneAsync(x => x._id == e._id);
                    await Removed.DeleteOneAsync(r => r._id == e._id);
                    continue;
                }
                try
                {
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
                    var lyrics = e.Track.LyricsPath;
                    if (!string.IsNullOrEmpty(lyrics) && File.Exists(lyrics) && !await Tracks.Find(t => t.LyricsPath == lyrics).AnyAsync())
                        File.Delete(lyrics);
                    RemoveFolderIfEmpty(Path.GetDirectoryName(path));
                    purged.Add(e._id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Trash.UpdateOneAsync(x => x._id == e._id, Builders<TrashEntry>.Update.Set(x => x.PurgeError, ex.Message));
                    Serilog.Log.Warning("Couldn't delete {Path}: {Error}", path, ex.Message);
                }
            }
            if (purged.Count > 0)
            {
                await Trash.DeleteManyAsync(Builders<TrashEntry>.Filter.In(e => e._id, purged));
                await Removed.UpdateManyAsync(Builders<RemovedTrack>.Filter.In(r => r._id, purged), Builders<RemovedTrack>.Update.Set(r => r.Purged, true));
                // Lists drop the track; their counts follow.
                foreach (var name in new[] { "Playlists", "Collections", "Queues" })
                {
                    var col = Db.GetCollection<BsonDocument>(name);
                    var filter = Builders<BsonDocument>.Filter.In("Tracks._id", purged);
                    var update = Builders<BsonDocument>.Update.PullFilter("Tracks", Builders<BsonDocument>.Filter.In("_id", purged));
                    await col.UpdateManyAsync(filter, update);
                }
                await Db.GetCollection<BsonDocument>("Playlists").UpdateManyAsync(Builders<BsonDocument>.Filter.Exists("Tracks"),
                    new PipelineUpdateDefinition<BsonDocument>(new[] { new BsonDocument("$set", new BsonDocument("TrackCount", new BsonDocument("$size", "$Tracks"))) }));
            }

            var docs = await TrashDocs.Find(d => d.PurgeAtUtc <= now).ToListAsync();
            foreach (var d in docs)
            {
                // An album or artist waits for its own tracks: one whose tracks are still in the trash (a file that
                // couldn't be deleted) stays until they're gone.
                if (d.Kind == "Album" && await Trash.Find(e => e.Track.Album._id == d._id).AnyAsync()) continue;
                foreach (var p in d.Album?.AlbumArtPaths ?? []) TryDelete(ArtPath("AlbumArts", p));
                foreach (var p in d.Artist?.ArtistPfpPaths ?? []) TryDelete(ArtPath("ArtistPfps", p));
                foreach (var p in d.Artist?.ArtistBannerPaths ?? []) TryDelete(ArtPath("ArtistBanners", p));
                await TrashDocs.DeleteOneAsync(x => x._id == d._id);
            }
            return purged.Count;
        });

        /// <summary>An artwork file in Melon's own folder. Only the file name is used, so a stored path can't point elsewhere.</summary>
        private static string ArtPath(string folder, string stored) => Path.Combine(StateManager.melonPath, folder, Path.GetFileName(stored));

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>A release folder that's now completely empty goes too. Anything left in it (art, notes) keeps it.</summary>
        private static void RemoveFolderIfEmpty(string? dir)
        {
            try
            {
                if (dir == null || !Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) return;
                if (StateManager.MelonSettings.LibraryPaths.Any(root => Path.GetFullPath(root).TrimEnd('\\', '/').Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))) return;
                Directory.Delete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>Purges every 30 seconds, between scans.</summary>
        public static async Task RunPurgeAsync(CancellationToken stopping)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(stopping))
                {
                    if (MelonScanner.Scanning || !ServerAdministration.Instance.GetStatus().DatabaseConnected) continue;
                    try { await PurgeDue(); }
                    catch (EditException) { } // a scan started
                    catch (Exception ex) when (!stopping.IsCancellationRequested) { Serilog.Log.Warning(ex, "Purging deleted tracks failed"); }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }

        /// <summary>Of these ids, the ones that are removed (deleted, or waiting to be).</summary>
        public static HashSet<string> RemovedIds(IEnumerable<string> ids) =>
            Removed.Find(Builders<RemovedTrack>.Filter.In(r => r._id, ids)).Project(r => r._id).ToList().ToHashSet();
    }
}
