using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Every change to the library's tracks, albums and artists goes through here. An edit updates the database in
    /// bulk (names are copied into many documents: tracks, albums, playlists, queues...), then queues the affected
    /// files for <see cref="TagWriter"/>, so the change is still there after the next scan.
    /// Edits run one at a time, and not during a scan: the scanner works from a copy of the library and would write
    /// over them.
    /// </summary>
    public static partial class LibraryEditor
    {
        private static readonly SemaphoreSlim editLock = new(1, 1);
        private static readonly Collation IgnoreCase = new("en", strength: CollationStrength.Secondary);

        private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");
        private static IMongoCollection<Track> Tracks => Db.GetCollection<Track>("Tracks");
        private static IMongoCollection<Album> Albums => Db.GetCollection<Album>("Albums");
        private static IMongoCollection<Artist> Artists => Db.GetCollection<Artist>("Artists");

        /// <summary>Waits for an edit in progress to finish. The scanner calls this before it loads the library.</summary>
        public static void WaitForEdits()
        {
            editLock.Wait();
            editLock.Release();
        }

        /// <summary>Runs <paramref name="edit"/> on its own: no other edit, and no scan.</summary>
        private static async Task<T> Exclusive<T>(Func<Task<T>> edit)
        {
            await editLock.WaitAsync();
            try
            {
                if (MelonScanner.Scanning) throw new EditException(409, "A library scan is running. Try again when it finishes.");
                return await edit();
            }
            finally { editLock.Release(); }
        }

        private static EditRecord NewEdit(string description, string userId) => new()
        {
            _id = ObjectId.GenerateNewId().ToString(), Description = description, UserId = userId ?? "", CreatedUtc = DateTime.UtcNow
        };

        /// <summary>Saves the edit's record and queues its files.</summary>
        private static EditResult Finish(EditRecord edit, IEnumerable<Track> toWrite, string? id, string message)
        {
            var tracks = toWrite.DistinctBy(t => t._id).ToList();
            edit.Files = tracks.Count;
            if (tracks.Count > 0)
            {
                Db.GetCollection<EditRecord>("Edits").InsertOne(edit);
                TagWriter.Queue(tracks, edit._id);
            }
            return new EditResult { EditId = tracks.Count > 0 ? edit._id : "", Files = tracks.Count, Id = id, Message = message };
        }

        // ---------------------------------------------------------------- tracks

        public static Task<EditResult> EditTrack(string id, TrackEdit edit, string userId) => EditTracks([id], edit, userId);

        /// <summary>Applies one change to every track in <paramref name="ids"/> (bulk edit, or move to an album).</summary>
        public static Task<EditResult> EditTracks(List<string> ids, TrackEdit edit, string userId) => Exclusive(async () =>
        {
            if (ids == null || ids.Count == 0) throw new EditException(400, "No tracks given.");
            var tracks = await Tracks.Find(Builders<Track>.Filter.In(t => t._id, ids)).ToListAsync();
            var missing = ids.Except(tracks.Select(t => t._id)).ToList();
            if (missing.Count > 0) throw new EditException(404, $"Track not found: {string.Join(", ", missing)}");
            if (edit.Name != null && tracks.Count > 1) throw new EditException(400, "A name can only be set on one track at a time.");
            if (edit.Lyrics != null && tracks.Count > 1) throw new EditException(400, "Lyrics can only be set on one track at a time.");
            if (edit.Lyrics != null) SaveLyrics(tracks[0], edit.Lyrics);
            if (edit.NextTrack != null && tracks.Count > 1) throw new EditException(400, "A track link can only be set on one track at a time.");
            string? next = edit.NextTrack != null ? await ResolveNextTrack(tracks[0], edit.NextTrack) : null;
            var chapters = edit.Chapters != null ? NormalizeChapters(edit.Chapters) : null;

            var artists = edit.TrackArtists != null ? await ResolveArtists(edit.TrackArtists) : null;
            var touchedAlbums = new HashSet<string>(tracks.Select(t => t.Album?._id).Where(a => a != null)!);
            Album? target = null;
            if (edit.Album != null)
            {
                target = await ResolveAlbum(edit.Album, tracks[0]);
                touchedAlbums.Add(target._id);
            }

            foreach (var t in tracks)
            {
                if (edit.Name != null) t.Name = edit.Name.Trim();
                if (edit.Position != null) t.Position = edit.Position.Value;
                if (edit.Disc != null) t.Disc = edit.Disc.Value;
                if (edit.Year != null) t.Year = edit.Year;
                if (HasDate(edit.ReleaseDate)) { t.ReleaseDate = edit.ReleaseDate!.Value; t.Year = edit.ReleaseDate.Value.Year.ToString(); }
                if (edit.ISRC != null) t.ISRC = edit.ISRC;
                if (edit.MusicBrainzID != null) t.MusicBrainzID = edit.MusicBrainzID;
                if (edit.TrackGenres != null) t.TrackGenres = edit.TrackGenres;
                if (chapters != null) t.Chapters = chapters;
                if (next != null) t.nextTrack = next;
                if (artists != null) t.TrackArtists = artists.Select(a => new DbLink(a)).ToList();
                if (target != null) t.Album = new DbLink(target);
                if (edit.Ratings != null) t.Ratings = MergeUserStat(t.Ratings, edit.Ratings, userId);
            }
            await Tracks.BulkWriteAsync(tracks.Select(t => new ReplaceOneModel<Track>(Builders<Track>.Filter.Eq(x => x._id, t._id), t)));
            if (edit.Name != null) await RenameLinks("Track", tracks[0]._id, tracks[0].Name);
            foreach (var albumId in touchedAlbums) await RefreshAlbum(albumId);

            bool tagsChanged = edit.Name != null || edit.Position != null || edit.Disc != null || edit.Year != null
                               || HasDate(edit.ReleaseDate) || edit.ISRC != null || edit.MusicBrainzID != null || edit.TrackGenres != null
                               || edit.Chapters != null || artists != null || target != null;
            var record = NewEdit(tracks.Count == 1 ? $"Edit track \"{tracks[0].Name}\"" : $"Edit {tracks.Count} tracks", userId);
            return Finish(record, tagsChanged ? tracks : [], target?._id ?? tracks[0]._id, "Tracks updated.");
        });

        /// <summary>
        /// Checks a track link: "" removes it, otherwise it names another track that exists. A link straight back to
        /// this track (A plays after B plays after A) is refused, since shuffling couldn't place the two.
        /// </summary>
        private static async Task<string> ResolveNextTrack(Track track, string nextId)
        {
            nextId = nextId.Trim();
            if (nextId == "") return "";
            if (nextId == track._id) throw new EditException(400, "A track can't be linked to itself.");
            var next = await Tracks.Find(t => t._id == nextId).Project(t => new { t._id, t.nextTrack }).FirstOrDefaultAsync()
                       ?? throw new EditException(404, "Linked track not found.");
            if (next.nextTrack == track._id) throw new EditException(400, "That track already plays before this one.");
            return nextId;
        }

        /// <summary>Chapters as they're stored: in time order, each with an id, no negative times or null lists.</summary>
        private static List<Chapter> NormalizeChapters(List<Chapter> chapters)
        {
            if (chapters.Count > 1000) throw new EditException(400, "A track can have at most 1000 chapters.");
            if (chapters.Any(c => c == null || c.Timestamp < TimeSpan.Zero)) throw new EditException(400, "Chapter timestamps must be 0 or later.");
            return chapters.OrderBy(c => c.Timestamp).Select(c => new Chapter
            {
                _id = string.IsNullOrEmpty(c._id) ? ObjectId.GenerateNewId().ToString() : c._id,
                Title = c.Title ?? "",
                Description = c.Description ?? "",
                Timestamp = c.Timestamp,
                Tracks = c.Tracks ?? [],
                Albums = c.Albums ?? [],
                Artists = c.Artists ?? [],
            }).ToList();
        }

        /// <summary>
        /// The album a track is being moved to: by id, or by name (an album of that name by the track's current album
        /// artists, created if there isn't one).
        /// </summary>
        private static async Task<Album> ResolveAlbum(DbLink link, Track track)
        {
            if (!string.IsNullOrEmpty(link._id))
                return await Albums.Find(a => a._id == link._id).FirstOrDefaultAsync()
                       ?? throw new EditException(404, "Album not found.");
            if (string.IsNullOrWhiteSpace(link.Name)) throw new EditException(400, "An album needs an id or a name.");

            var current = track.Album?._id != null ? await Albums.Find(a => a._id == track.Album._id).FirstOrDefaultAsync() : null;
            var albumArtists = current?.AlbumArtists ?? (track.TrackArtists ?? []).Take(1).ToList();
            var artistIds = albumArtists.Select(a => a._id).OrderBy(x => x).ToList();
            var sameName = await Albums.Find(Builders<Album>.Filter.Eq(a => a.Name, link.Name.Trim()), new FindOptions { Collation = IgnoreCase }).ToListAsync();
            var match = sameName.FirstOrDefault(a => (a.AlbumArtists ?? []).Select(x => x._id).OrderBy(x => x).SequenceEqual(artistIds));
            if (match != null) return match;

            var album = new Album
            {
                _id = ObjectId.GenerateNewId().ToString(), Name = link.Name.Trim(), Bio = "", Publisher = current?.Publisher ?? "",
                ReleaseStatus = "", ReleaseType = "", ReleaseDate = track.ReleaseDate, DateAdded = DateTime.UtcNow,
                AlbumArtists = albumArtists, ContributingArtists = [], AlbumGenres = [], AlbumArtPaths = [], Variants = [],
                PlayCounts = [], SkipCounts = [], Ratings = [], ServerURL = "", TotalDiscs = 1
            };
            await Albums.InsertOneAsync(album);
            return album;
        }

        /// <summary>
        /// Writes a track's lyrics to its .lrc file (the one the scanner found, else "&lt;audio name&gt;.lrc" beside the
        /// audio, which the next scan pairs with it). Empty text removes the file Melon would pair with the track.
        /// </summary>
        private static void SaveLyrics(Track track, string text)
        {
            var path = !string.IsNullOrEmpty(track.LyricsPath) ? track.LyricsPath : Path.ChangeExtension(track.Path, ".lrc");
            try
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    if (File.Exists(path)) File.Delete(path);
                    track.LyricsPath = "";
                    return;
                }
                File.WriteAllText(path, text.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false));
                track.LyricsPath = path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new EditException(500, $"Couldn't write the lyrics file: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- albums

        public static Task<EditResult> EditAlbum(string id, AlbumEdit edit, string userId) => Exclusive(async () =>
        {
            var album = await Albums.Find(a => a._id == id).FirstOrDefaultAsync() ?? throw new EditException(404, "Album not found.");
            var tracks = await Tracks.Find(t => t.Album._id == id).ToListAsync();
            bool tagsChanged = false;

            if (edit.Name != null && edit.Name.Trim() != album.Name) { album.Name = edit.Name.Trim(); tagsChanged = true; }
            if (edit.Bio != null) album.Bio = edit.Bio;
            if (edit.Publisher != null) { album.Publisher = edit.Publisher; tagsChanged = true; }
            if (edit.ReleaseStatus != null) { album.ReleaseStatus = edit.ReleaseStatus; tagsChanged = true; }
            if (edit.ReleaseType != null) { album.ReleaseType = ScannerInference.NormalizeReleaseType(edit.ReleaseType); tagsChanged = true; }
            if (edit.AlbumArtists != null)
            {
                album.AlbumArtists = (await ResolveArtists(edit.AlbumArtists)).Select(a => new DbLink(a)).ToList();
                tagsChanged = true;
            }
            if (edit.Ratings != null) album.Ratings = MergeUserStat(album.Ratings, edit.Ratings, userId);
            if (edit.Variants != null) await SetVariants(album, edit.Variants);

            // The album's date and genres come from its tracks on every scan, so they're set on the tracks.
            if (HasDate(edit.ReleaseDate) || edit.AlbumGenres != null)
            {
                foreach (var t in tracks)
                {
                    if (HasDate(edit.ReleaseDate)) { t.ReleaseDate = edit.ReleaseDate!.Value; t.Year = edit.ReleaseDate.Value.Year.ToString(); }
                    if (edit.AlbumGenres != null) t.TrackGenres = edit.AlbumGenres;
                }
                if (tracks.Count > 0)
                    await Tracks.BulkWriteAsync(tracks.Select(t => new ReplaceOneModel<Track>(Builders<Track>.Filter.Eq(x => x._id, t._id), t)));
                if (HasDate(edit.ReleaseDate)) album.ReleaseDate = edit.ReleaseDate!.Value;
                tagsChanged = true;
            }

            await Albums.ReplaceOneAsync(a => a._id == id, album);
            if (edit.Name != null) await RenameLinks("Album", id, album.Name);
            await RefreshAlbum(id);
            var kept = await Reconcile(id);

            var record = NewEdit($"Edit album \"{album.Name}\"", userId);
            var write = tagsChanged ? await Tracks.Find(t => t.Album._id == kept).ToListAsync() : [];
            return Finish(record, write, kept, kept == id ? "Album updated." : "Album updated and merged into the album with the same name and artists.");
        });

        /// <summary>
        /// Folds <paramref name="sourceIds"/> into <paramref name="targetId"/>: their tracks move over, plays and
        /// ratings add up, artwork carries over, and the source albums are removed.
        /// </summary>
        public static Task<EditResult> MergeAlbums(string targetId, List<string> sourceIds, string userId) => Exclusive(async () =>
        {
            var moved = await MergeAlbumsInternal(targetId, sourceIds);
            var target = await Albums.Find(a => a._id == targetId).FirstOrDefaultAsync();
            return Finish(NewEdit($"Merge {sourceIds.Count} album(s) into \"{target?.Name}\"", userId), moved, targetId, "Albums merged.");
        });

        private static async Task<List<Track>> MergeAlbumsInternal(string targetId, List<string> sourceIds)
        {
            sourceIds = (sourceIds ?? []).Where(s => s != targetId).Distinct().ToList();
            if (sourceIds.Count == 0) throw new EditException(400, "No albums to merge.");
            var target = await Albums.Find(a => a._id == targetId).FirstOrDefaultAsync() ?? throw new EditException(404, "Album not found.");
            var sources = await Albums.Find(Builders<Album>.Filter.In(a => a._id, sourceIds)).ToListAsync();
            if (sources.Count != sourceIds.Count) throw new EditException(404, "One or more albums to merge weren't found.");

            var link = new DbLink(target);
            await Tracks.UpdateManyAsync(Builders<Track>.Filter.In(t => t.Album._id, sourceIds), Builders<Track>.Update.Set(t => t.Album, link));
            foreach (var s in sources)
            {
                target.PlayCounts = SumStats(target.PlayCounts, s.PlayCounts);
                target.SkipCounts = SumStats(target.SkipCounts, s.SkipCounts);
                target.Ratings = KeepStats(target.Ratings, s.Ratings);
                target.AlbumArtPaths = (target.AlbumArtPaths ?? []).Concat(s.AlbumArtPaths ?? []).Distinct().ToList();
                if (string.IsNullOrEmpty(target.Bio)) target.Bio = s.Bio;
                target.Variants = (target.Variants ?? []).Concat(s.Variants ?? []).Where(v => v._id != targetId && !sourceIds.Contains(v._id)).DistinctBy(v => v._id).ToList();
                if (target.DateAdded == default || (s.DateAdded != default && s.DateAdded < target.DateAdded)) target.DateAdded = s.DateAdded;
            }
            target.AlbumArtCount = target.AlbumArtPaths.Count;
            await Albums.ReplaceOneAsync(a => a._id == targetId, target);
            await Albums.DeleteManyAsync(Builders<Album>.Filter.In(a => a._id, sourceIds));
            foreach (var s in sourceIds) await Relink("Album", s, link);
            await Db.GetCollection<PlayStat>("Stats").UpdateManyAsync(Builders<PlayStat>.Filter.In(p => p.AlbumId, sourceIds),
                                                                     Builders<PlayStat>.Update.Set(p => p.AlbumId, targetId));
            await RefreshAlbum(targetId);
            return await Tracks.Find(t => t.Album._id == targetId).ToListAsync();
        }

        /// <summary>
        /// After a rename (or an artist merge), an album can end up with the same name and artists as another one.
        /// The scanner would put them together on the next scan, so do it now: merge them, or, when their disc/track
        /// numbers clash (two copies of one release), link them as variants. Returns the id the album ended up as.
        /// </summary>
        private static async Task<string> Reconcile(string albumId)
        {
            var album = await Albums.Find(a => a._id == albumId).FirstOrDefaultAsync();
            if (album == null) return albumId;
            var artistIds = (album.AlbumArtists ?? []).Select(a => a._id).OrderBy(x => x).ToList();
            var twins = (await Albums.Find(Builders<Album>.Filter.Eq(a => a.Name, album.Name) & Builders<Album>.Filter.Ne(a => a._id, albumId),
                                           new FindOptions { Collation = IgnoreCase }).ToListAsync())
                        .Where(a => (a.AlbumArtists ?? []).Select(x => x._id).OrderBy(x => x).SequenceEqual(artistIds)).ToList();
            foreach (var twin in twins)
            {
                var mine = await Tracks.Find(t => t.Album._id == album._id).ToListAsync();
                var theirs = await Tracks.Find(t => t.Album._id == twin._id).ToListAsync();
                var slots = mine.Where(t => t.Position > 0).Select(t => (Math.Max(1, t.Disc), t.Position)).ToHashSet();
                if (theirs.Any(t => t.Position > 0 && slots.Contains((Math.Max(1, t.Disc), t.Position))))
                {
                    await Albums.UpdateOneAsync(a => a._id == album._id, Builders<Album>.Update.AddToSet(a => a.Variants, new DbLink(twin)));
                    await Albums.UpdateOneAsync(a => a._id == twin._id, Builders<Album>.Update.AddToSet(a => a.Variants, new DbLink(album)));
                    continue;
                }
                // Keep the bigger album (its id is the one people have played and rated more).
                bool keepTwin = theirs.Count > mine.Count;
                var keep = keepTwin ? twin : album;
                var fold = keepTwin ? album : twin;
                await MergeAlbumsInternal(keep._id, [fold._id]);
                if (fold._id == albumId) { albumId = keep._id; album = keep; }
            }
            return albumId;
        }

        /// <summary>Replaces an album's variants, keeping the links two-way.</summary>
        private static async Task SetVariants(Album album, List<DbLink> wanted)
        {
            var ids = wanted.Select(v => v._id).Where(v => !string.IsNullOrEmpty(v) && v != album._id).Distinct().ToList();
            var found = await Albums.Find(Builders<Album>.Filter.In(a => a._id, ids)).ToListAsync();
            if (found.Count != ids.Count) throw new EditException(404, "One or more variant albums weren't found.");
            var before = (album.Variants ?? []).Select(v => v._id).ToHashSet();
            var self = new DbLink(album);
            foreach (var gone in before.Except(ids))
                await Albums.UpdateOneAsync(a => a._id == gone, Builders<Album>.Update.PullFilter(a => a.Variants, l => l._id == album._id));
            foreach (var other in found.Where(f => !(f.Variants ?? []).Any(v => v._id == album._id)))
                await Albums.UpdateOneAsync(a => a._id == other._id, Builders<Album>.Update.Push(a => a.Variants, self));
            album.Variants = found.Select(f => new DbLink(f)).ToList();
        }

        // ---------------------------------------------------------------- artists

        /// <summary>Renaming to a name another artist already has merges this artist into that one.</summary>
        public static Task<EditResult> EditArtist(string id, ArtistEdit edit, string userId) => Exclusive(async () =>
        {
            var artist = await Artists.Find(a => a._id == id).FirstOrDefaultAsync() ?? throw new EditException(404, "Artist not found.");
            if (edit.Name != null && string.IsNullOrWhiteSpace(edit.Name)) throw new EditException(400, "An artist needs a name.");
            string? newName = edit.Name?.Trim();

            if (newName != null && newName != artist.Name)
            {
                var other = await Artists.Find(Builders<Artist>.Filter.Eq(a => a.Name, newName) & Builders<Artist>.Filter.Ne(a => a._id, id),
                                               new FindOptions { Collation = IgnoreCase }).FirstOrDefaultAsync();
                if (other != null)
                {
                    var moved = await MergeArtistsInternal(other._id, [id]);
                    await ApplyArtistFields(other._id, edit, userId, rename: false);
                    return Finish(NewEdit($"Merge \"{artist.Name}\" into \"{other.Name}\"", userId), moved, other._id,
                                  $"Merged into the existing artist \"{other.Name}\".");
                }
            }
            await ApplyArtistFields(id, edit, userId, rename: true);
            if (newName == null || newName == artist.Name)
                return Finish(NewEdit($"Edit artist \"{artist.Name}\"", userId), [], id, "Artist updated.");

            await RenameLinks("Artist", id, newName);
            return Finish(NewEdit($"Rename \"{artist.Name}\" to \"{newName}\"", userId), await TracksOfArtist(id), id, "Artist renamed.");
        });

        private static async Task ApplyArtistFields(string id, ArtistEdit edit, string userId, bool rename)
        {
            var artist = await Artists.Find(a => a._id == id).FirstOrDefaultAsync();
            if (rename && edit.Name != null) artist.Name = edit.Name.Trim();
            if (edit.Bio != null) artist.Bio = edit.Bio;
            if (edit.Genres != null) artist.Genres = edit.Genres;
            if (edit.ConnectedArtists != null)
                artist.ConnectedArtists = (await ResolveArtists(edit.ConnectedArtists)).Where(a => a._id != id).Select(a => new DbLink(a)).DistinctBy(a => a._id).ToList();
            if (edit.Ratings != null) artist.Ratings = MergeUserStat(artist.Ratings, edit.Ratings, userId);
            await Artists.ReplaceOneAsync(a => a._id == id, artist);
        }

        public static Task<EditResult> MergeArtists(string targetId, List<string> sourceIds, string userId) => Exclusive(async () =>
        {
            var moved = await MergeArtistsInternal(targetId, sourceIds);
            var target = await Artists.Find(a => a._id == targetId).FirstOrDefaultAsync();
            return Finish(NewEdit($"Merge {sourceIds.Count} artist(s) into \"{target?.Name}\"", userId), moved, targetId, "Artists merged.");
        });

        /// <summary>
        /// Folds <paramref name="sourceIds"/> into <paramref name="targetId"/>: every credit moves over, plays and ratings
        /// add up, artwork carries over, and the sources are removed. Albums that now match another album are put together.
        /// </summary>
        private static async Task<List<Track>> MergeArtistsInternal(string targetId, List<string> sourceIds)
        {
            sourceIds = (sourceIds ?? []).Where(s => s != targetId).Distinct().ToList();
            if (sourceIds.Count == 0) throw new EditException(400, "No artists to merge.");
            var target = await Artists.Find(a => a._id == targetId).FirstOrDefaultAsync() ?? throw new EditException(404, "Artist not found.");
            var sources = await Artists.Find(Builders<Artist>.Filter.In(a => a._id, sourceIds)).ToListAsync();
            if (sources.Count != sourceIds.Count) throw new EditException(404, "One or more artists to merge weren't found.");

            // Albums credited to a source, before the ids change, to look for twins afterwards.
            var albumsTouched = await Albums.Find(Builders<Album>.Filter.ElemMatch(a => a.AlbumArtists, Builders<DbLink>.Filter.In(l => l._id, sourceIds)))
                                            .Project(a => a._id).ToListAsync();
            var link = new DbLink(target);
            foreach (var s in sourceIds) await Relink("Artist", s, link);

            foreach (var s in sources)
            {
                target.PlayCounts = SumStats(target.PlayCounts, s.PlayCounts);
                target.SkipCounts = SumStats(target.SkipCounts, s.SkipCounts);
                target.Ratings = KeepStats(target.Ratings, s.Ratings);
                target.Genres = (target.Genres ?? []).Concat(s.Genres ?? []).Distinct().ToList();
                target.ArtistPfpPaths = (target.ArtistPfpPaths ?? []).Concat(s.ArtistPfpPaths ?? []).Distinct().ToList();
                target.ArtistBannerPaths = (target.ArtistBannerPaths ?? []).Concat(s.ArtistBannerPaths ?? []).Distinct().ToList();
                target.ConnectedArtists = (target.ConnectedArtists ?? []).Concat(s.ConnectedArtists ?? [])
                                          .Where(c => c._id != targetId && !sourceIds.Contains(c._id)).DistinctBy(c => c._id).ToList();
                if (string.IsNullOrEmpty(target.Bio)) target.Bio = s.Bio;
                if (string.IsNullOrEmpty(target.MusicBrainzArtistId)) target.MusicBrainzArtistId = s.MusicBrainzArtistId;
                if (s.DateAdded != default && (target.DateAdded == default || s.DateAdded < target.DateAdded)) target.DateAdded = s.DateAdded;
            }
            target.ArtistPfpArtCount = target.ArtistPfpPaths.Count;
            target.ArtistBannerArtCount = target.ArtistBannerPaths.Count;
            await Artists.ReplaceOneAsync(a => a._id == targetId, target);
            await Artists.DeleteManyAsync(Builders<Artist>.Filter.In(a => a._id, sourceIds));

            // Play history credits the target too. A play that credited both counts once.
            var stats = Db.GetCollection<BsonDocument>("Stats");
            var replace = new BsonDocument("$setUnion", new BsonArray { new BsonDocument("$map", new BsonDocument
            {
                { "input", "$ArtistIds" }, { "as", "a" },
                { "in", new BsonDocument("$cond", new BsonArray { new BsonDocument("$in", new BsonArray { "$$a", new BsonArray(sourceIds) }), targetId, "$$a" }) }
            }) });
            await stats.UpdateManyAsync(Builders<BsonDocument>.Filter.In("ArtistIds", sourceIds),
                new PipelineUpdateDefinition<BsonDocument>(new[] { new BsonDocument("$set", new BsonDocument("ArtistIds", replace)) }));

            foreach (var albumId in albumsTouched) await Reconcile(albumId);
            return await TracksOfArtist(targetId);
        }

        /// <summary>Tracks the artist is credited on, or on an album the artist is the album artist of.</summary>
        private static async Task<List<Track>> TracksOfArtist(string artistId)
        {
            var albumIds = await Albums.Find(Builders<Album>.Filter.ElemMatch(a => a.AlbumArtists, l => l._id == artistId)).Project(a => a._id).ToListAsync();
            return await Tracks.Find(Builders<Track>.Filter.ElemMatch(t => t.TrackArtists, l => l._id == artistId)
                                     | Builders<Track>.Filter.In(t => t.Album._id, albumIds)).ToListAsync();
        }

        /// <summary>
        /// The artists for a credit list: each link by id (must exist) or by name (an existing artist of that name,
        /// ignoring case, or a new one).
        /// </summary>
        private static async Task<List<Artist>> ResolveArtists(List<DbLink> links)
        {
            var result = new List<Artist>();
            foreach (var link in links)
            {
                Artist? artist;
                if (!string.IsNullOrEmpty(link._id))
                    artist = await Artists.Find(a => a._id == link._id).FirstOrDefaultAsync() ?? throw new EditException(404, $"Artist not found: {link._id}");
                else if (!string.IsNullOrWhiteSpace(link.Name))
                    artist = await FindOrCreateArtist(link.Name.Trim());
                else throw new EditException(400, "An artist needs an id or a name.");
                if (!result.Any(a => a._id == artist._id)) result.Add(artist);
            }
            if (result.Count == 0) throw new EditException(400, "At least one artist is needed.");
            return result;
        }

        /// <summary>The artist with this name (ignoring case), or a new one.</summary>
        public static async Task<Artist> FindOrCreateArtist(string name)
        {
            var existing = await Artists.Find(Builders<Artist>.Filter.Eq(a => a.Name, name), new FindOptions { Collation = IgnoreCase }).FirstOrDefaultAsync();
            if (existing != null) return existing;
            var artist = new Artist(name)
            {
                _id = ObjectId.GenerateNewId().ToString(), PlayCounts = [], SkipCounts = [], ArtistPfpPaths = [], ArtistBannerPaths = [], ServerURL = ""
            };
            await Artists.InsertOneAsync(artist);
            return artist;
        }

        // ---------------------------------------------------------------- shared upkeep

        /// <summary>
        /// Recounts an album from its tracks (track and disc counts, contributing artists, genres) and connects its
        /// artists to each other. An album left with no tracks is removed.
        /// </summary>
        private static async Task RefreshAlbum(string albumId)
        {
            var album = await Albums.Find(a => a._id == albumId).FirstOrDefaultAsync();
            if (album == null) return;
            var tracks = await Tracks.Find(t => t.Album._id == albumId).ToListAsync();
            if (tracks.Count == 0)
            {
                // Nothing points at an empty album; it would only be swept by the next scan.
                await Albums.DeleteOneAsync(a => a._id == albumId);
                await Albums.UpdateManyAsync(Builders<Album>.Filter.ElemMatch(a => a.Variants, l => l._id == albumId),
                                             Builders<Album>.Update.PullFilter(a => a.Variants, l => l._id == albumId));
                return;
            }
            var albumArtistIds = (album.AlbumArtists ?? []).Select(a => a._id).ToHashSet();
            album.TotalTracks = tracks.Count;
            album.TotalDiscs = Math.Max(1, tracks.Max(t => t.Disc));
            album.ContributingArtists = tracks.SelectMany(t => t.TrackArtists ?? []).Where(a => !albumArtistIds.Contains(a._id)).DistinctBy(a => a._id).ToList();
            album.AlbumGenres = tracks.SelectMany(t => t.TrackGenres ?? []).Distinct().ToList();
            var dated = tracks.Where(t => t.ReleaseDate.Year > 1).ToList();
            if (dated.Count > 0) album.ReleaseDate = dated.Min(t => t.ReleaseDate);
            await Albums.ReplaceOneAsync(a => a._id == albumId, album);

            var everyone = (album.AlbumArtists ?? []).Concat(album.ContributingArtists).DistinctBy(a => a._id).ToList();
            foreach (var a in everyone)
            {
                var others = everyone.Where(o => o._id != a._id).ToList();
                if (others.Count == 0) continue;
                await Artists.UpdateOneAsync(x => x._id == a._id, Builders<Artist>.Update.AddToSetEach(x => x.ConnectedArtists, others));
            }
        }

        /// <summary>The array fields that copy a link to each kind of document, by collection.</summary>
        private static readonly Dictionary<string, (string Collection, string Array, string? Inner)[]> LinkPaths = new()
        {
            ["Artist"] = [("Tracks", "TrackArtists", null), ("Albums", "AlbumArtists", null), ("Albums", "ContributingArtists", null),
                          ("Artists", "ConnectedArtists", null), ("Tracks", "Chapters", "Artists")],
            ["Album"] = [("Albums", "Variants", null), ("Tracks", "Chapters", "Albums")],
            ["Track"] = [("Playlists", "Tracks", null), ("Collections", "Tracks", null), ("Queues", "Tracks", null), ("Tracks", "Chapters", "Tracks")],
        };

        /// <summary>Updates the name copied into every link to this document.</summary>
        private static async Task RenameLinks(string kind, string id, string name)
        {
            if (kind == "Album")
                await Tracks.UpdateManyAsync(t => t.Album._id == id, Builders<Track>.Update.Set(t => t.Album.Name, name));
            await SetLinks(kind, id, new BsonDocument("Name", name));
        }

        /// <summary>Points every link to <paramref name="oldId"/> at <paramref name="to"/>, without leaving duplicates.</summary>
        private static async Task Relink(string kind, string oldId, DbLink to)
        {
            if (kind == "Album")
                await Tracks.UpdateManyAsync(t => t.Album._id == oldId, Builders<Track>.Update.Set(t => t.Album, to));
            await SetLinks(kind, oldId, new BsonDocument { { "_id", to._id }, { "Name", to.Name } });

            // A list that had both the old and the new id now has the new one twice.
            foreach (var (collection, array, inner) in LinkPaths[kind].Where(p => p.Inner == null))
            {
                var docs = await Db.GetCollection<BsonDocument>(collection)
                                   .Find(new BsonDocument($"{array}._id", to._id)).Project(new BsonDocument(array, 1)).ToListAsync();
                foreach (var doc in docs)
                {
                    var list = doc[array].AsBsonArray;
                    var unique = new BsonArray(list.Where(v => v.IsBsonDocument).GroupBy(v => v["_id"].ToString()).Select(g => g.First()));
                    // A self-link (an artist connected to itself after a merge) goes too.
                    if (collection == "Artists") unique = new BsonArray(unique.Where(v => v["_id"] != doc["_id"]));
                    if (unique.Count != list.Count)
                        await Db.GetCollection<BsonDocument>(collection).UpdateOneAsync(new BsonDocument("_id", doc["_id"]), new BsonDocument("$set", new BsonDocument(array, unique)));
                }
            }
        }

        private static async Task SetLinks(string kind, string id, BsonDocument fields)
        {
            foreach (var (collection, array, inner) in LinkPaths[kind])
            {
                var col = Db.GetCollection<BsonDocument>(collection);
                var set = new BsonDocument();
                string path = inner == null ? $"{array}.$[l]" : $"{array}.$[].{inner}.$[l]";
                foreach (var f in fields) set[$"{path}.{f.Name}"] = f.Value;
                var filter = new BsonDocument(inner == null ? $"{array}._id" : $"{array}.{inner}._id", id);
                await col.UpdateManyAsync(filter, new BsonDocument("$set", set), new UpdateOptions
                {
                    ArrayFilters = [new BsonDocumentArrayFilterDefinition<BsonDocument>(new BsonDocument("l._id", id))]
                });
            }
        }

        /// <summary>A real date. Clients that send a whole track send year 1 for "no date", which mustn't wipe one.</summary>
        private static bool HasDate(DateTime? date) => date != null && date.Value.Year > 1;

        private static List<UserStat> MergeUserStat(List<UserStat>? existing, List<UserStat> sent, string userId)
        {
            existing ??= [];
            var mine = sent.FirstOrDefault(s => s.UserId == userId);
            if (mine == null) return existing;
            var current = existing.FirstOrDefault(s => s.UserId == userId);
            if (current != null) current.Value = mine.Value;
            else existing.Add(new UserStat { UserId = userId, Value = mine.Value });
            return existing;
        }

        /// <summary>Plays and skips add up per user.</summary>
        private static List<UserStat> SumStats(List<UserStat>? a, List<UserStat>? b) =>
            (a ?? []).Concat(b ?? []).GroupBy(s => s.UserId).Select(g => new UserStat { UserId = g.Key, Value = g.Sum(s => s.Value) }).ToList();

        /// <summary>Ratings: the target's own rating wins; the source's fills in for users who hadn't rated the target.</summary>
        private static List<UserStat> KeepStats(List<UserStat>? target, List<UserStat>? source) =>
            (target ?? []).Concat((source ?? []).Where(s => !(target ?? []).Any(t => t.UserId == s.UserId))).ToList();
    }
}
