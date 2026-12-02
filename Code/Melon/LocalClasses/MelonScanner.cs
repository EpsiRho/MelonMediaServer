using Melon.Models;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Handles scanning local files and displaying scan progress.
    /// </summary>
    public static class MelonScanner
    {
        // Vars
        public static string CurrentFolder { get; set; }
        public static string CurrentFile { get; set; }
        public static string CurrentStatus { get; set; }
        public static double ScannedFiles { get; set; }
        public static double FoundFiles { get; set; }
        public static long averageMilliseconds { get; set; }
        public static List<long> fileTimes { get; set; }
        public static bool Indexed { get; set; }
        private static int running;
        public static bool Scanning => Volatile.Read(ref running) != 0;
        /// <summary>Set by <see cref="StopAndWait"/>: reading stops, and what was already read is still written.</summary>
        private static CancellationTokenSource stopping = new();
        public const string StoppedStatus = "Scan stopped";

        /// <summary>
        /// Stops a running scan and waits for it to finish writing. Files already read are saved; the delete pass and the
        /// scanner version are skipped, so the next scan (even a quick one) picks up where this one left off.
        /// </summary>
        /// <returns>True when no scan is running any more.</returns>
        public static bool StopAndWait(TimeSpan timeout)
        {
            if (!Scanning) return true;
            stopping.Cancel();
            var deadline = DateTime.UtcNow + timeout;
            while (Scanning && DateTime.UtcNow < deadline) Thread.Sleep(100);
            return !Scanning;
        }
        /// <summary>Lyrics files by their path without extension, so "Song.lrc" goes with "Song.flac" only.</summary>
        private static ConcurrentDictionary<string, string> LyricFiles { get; set; }
        private static ConcurrentDictionary<string, List<Album>> albumsByName { get; set; }
        /// <summary>Albums whose release type this scan guessed, so a later chunk can guess again with more tracks.</summary>
        private static HashSet<string> guessedThisScan = new();
        /// <summary>
        /// Tracks read this scan that have an album tag but no album artist tag. Their album artist is settled per folder
        /// (see SettleUntaggedAlbums) so a mix or compilation isn't split into one album per track artist.
        /// </summary>
        private static ConcurrentDictionary<string, byte> untaggedAlbumArtist = new();
        /// <summary>Tracks read this scan with neither an album nor an artist tag (often a broken or untagged file).</summary>
        private static ConcurrentDictionary<string, byte> taglessFiles = new();
        /// <summary>Files of tracks waiting to be deleted. They stay out of the library until they're purged or recovered.</summary>
        private static HashSet<string> trashedPaths = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Artist names that have a comma in them ("Tyler, The Creator"). The "," separator never splits these. The list
        /// grows from multi-artist tags (ARTISTS), which give each name whole.
        /// </summary>
        private static readonly string[] KnownCommaNames =
        [
            "Tyler, The Creator", "Earth, Wind & Fire", "Crosby, Stills, Nash & Young", "Crosby, Stills & Nash",
            "Emerson, Lake & Palmer", "Blood, Sweat & Tears", "Peter, Paul and Mary", "Now, Now", "nothing,nowhere."
        ];
        private static ConcurrentDictionary<string, byte> commaNames =
            new(KnownCommaNames.Select(n => KeyValuePair.Create(n, (byte)0)), StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Artist names seen on their own (not joined with "&" or "/"). "Rezz & Deathpact" splits because Rezz is here;
        /// "King Gizzard & The Lizard Wizard" stays whole because neither side is.
        /// </summary>
        private static ConcurrentDictionary<string, byte> soloNames = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The unsplit artists of tracks read this scan that have an "&" or "/" name, so they can be split again once every name is known.</summary>
        private static ConcurrentDictionary<string, JoinedArtists> joinedNames = new();
        private record JoinedArtists(List<string> Track, List<string> Album, bool AlbumFromTrack);
        /// <summary>Every album by id, and the album each track was on when the scan started (so a copy keeps its album).</summary>
        private static ConcurrentDictionary<string, Album> albumById = new();
        private static ConcurrentDictionary<string, string> previousAlbumId = new();
        public const string VariousArtistsName = "Various Artists";
        private static IMongoDatabase newMelonDB { get; set; }
        private static IMongoCollection<Artist> artistsCollection { get; set; }
        private static IMongoCollection<Album> albumsCollection { get; set; }
        private static IMongoCollection<Track> tracksCollection { get; set; }
        private static ConcurrentDictionary<string, ProtoTrack> tracks { get; set; }
        private static ConcurrentDictionary<string, Album> albums { get; set; }
        private static ConcurrentDictionary<string, Artist> artists { get; set; }
        private static ConcurrentDictionary<string, string> threads { get; set; }

        // DB Functions
        private static void IndexCollections() => EnsureSearchIndexes(StateManager.DbClient.GetDatabase("Melon"));

        // Search filters are built without a collation, so these indexes must not have one either:
        // a collated index can't evaluate the regex on its keys or provide the sort, which forces a full fetch + in-memory sort.
        private static readonly (string Collection, string[] Fields)[] SearchIndexes =
        [
            ("Tracks", ["Name", "Album.Name", "TrackArtists.Name", "DateAdded", "PlayCounts.UserId"]),
            ("Albums", ["Name", "AlbumArtists.Name", "DateAdded"]),
            ("Artists", ["Name", "DateAdded"]),
        ];

        public static void EnsureSearchIndexes(IMongoDatabase db)
        {
            foreach (var (name, fields) in SearchIndexes)
            {
                try
                {
                    var collection = db.GetCollection<BsonDocument>(name);
                    // Replace the old collated Name index, which has the same key name.
                    foreach (var index in collection.Indexes.List().ToList())
                        if (index.Contains("collation") && index["name"].AsString != "_id_")
                            collection.Indexes.DropOne(index["name"].AsString);

                    collection.Indexes.CreateMany(fields.Select(f => new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending(f))));
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Could not create search indexes on {Collection}", name);
                }
            }
        }
        public static void ResetDb()
        {
            newMelonDB = StateManager.DbClient.GetDatabase("Melon");

            var TracksCollection = newMelonDB.GetCollection<Track>("Tracks");
            TracksCollection.DeleteMany(Builders<Track>.Filter.Empty);
            TracksCollection.Indexes.DropAll();

            var ArtistCollection = newMelonDB.GetCollection<Artist>("Artists");
            ArtistCollection.DeleteMany(Builders<Artist>.Filter.Empty);
            ArtistCollection.Indexes.DropAll();

            var AlbumCollection = newMelonDB.GetCollection<Album>("Albums");
            AlbumCollection.DeleteMany(Builders<Album>.Filter.Empty);
            AlbumCollection.Indexes.DropAll();

            var QueueCollection = newMelonDB.GetCollection<PlayQueue>("Queues");
            QueueCollection.DeleteMany(Builders<PlayQueue>.Filter.Empty);

            var PlaylistCollection = newMelonDB.GetCollection<Playlist>("Playlists");
            PlaylistCollection.DeleteMany(Builders<Playlist>.Filter.Empty);

            var collectionCollection = newMelonDB.GetCollection<Collection>("Collections");
            collectionCollection.DeleteMany(Builders<Collection>.Filter.Empty);

            var failedCollection = newMelonDB.GetCollection<FailedFile>("FailedFiles");
            failedCollection.DeleteMany(Builders<FailedFile>.Filter.Empty);

            var metadataCollection = newMelonDB.GetCollection<DbMetadata>("Metadata");
            metadataCollection.DeleteMany(Builders<DbMetadata>.Filter.Empty);

            var statsCollection = newMelonDB.GetCollection<PlayStat>("Stats");
            statsCollection.DeleteMany(Builders<PlayStat>.Filter.Empty);

            // A reset starts over from the files: pending deletions are called off (no file is deleted), and queued
            // tag writes and the edit history go with the library they belonged to.
            foreach (var name in new[] { "Trash", "TrashDocs", "RemovedTracks", "TagJobs", "Edits" })
                newMelonDB.DropCollection(name);

            if (Directory.Exists($"{StateManager.melonPath}/AlbumArts/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/AlbumArts/"))
                {
                    File.Delete(file);
                }
            }
            if (Directory.Exists($"{StateManager.melonPath}/ArtistBanners/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/ArtistBanners/"))
                {
                    File.Delete(file);
                }
            }
            if (Directory.Exists($"{StateManager.melonPath}/ArtistPfps/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/ArtistPfps/"))
                {
                    File.Delete(file);
                }
            }
            foreach (var folder in new[] { "ArtistLogos", "ArtistLandscapes" })
            {
                var dir = Path.Combine(StateManager.melonPath, folder);
                if (Directory.Exists(dir)) foreach (var file in Directory.GetFiles(dir)) File.Delete(file);
            }
            if (Directory.Exists($"{StateManager.melonPath}/Assets/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/Assets/"))
                {
                    File.Delete(file);
                }
            }
            if (Directory.Exists($"{StateManager.melonPath}/CollectionArts/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/CollectionArts/"))
                {
                    File.Delete(file);
                }
            }
            if (Directory.Exists($"{StateManager.melonPath}/PlaylistArts/"))
            {
                foreach (var file in Directory.GetFiles($"{StateManager.melonPath}/PlaylistArts/"))
                {
                    File.Delete(file);
                }
            }

        }

        // Main Scanning Functions
        public static bool TryStartScan(bool skip)
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
                return false;
            stopping = new CancellationTokenSource();
            ServerAdministration.Instance.Messages.Publish("scan", "Library scan started.");
            _ = Task.Run(() =>
            {
                bool finished = false;
                try
                {
                    // The scan rewrites artist documents from memory; let any artwork fetch finish its current artist first.
                    ArtworkService.Instance.CancelAndWait();
                    Scan(skip);
                    finished = CurrentStatus is not ("Library folder unavailable" or StoppedStatus);
                }
                catch (Exception error)
                {
                    CurrentStatus = "Scan failed";
                    Serilog.Log.Error(error, "Library scan failed");
                }
                finally
                {
                    Volatile.Write(ref running, 0);
                    ServerAdministration.Instance.Messages.Publish("scan", CurrentStatus ?? "Scan finished.");
                }
                if (finished && ArtworkService.Instance.FetchAfterScan)
                {
                    try { ArtworkService.Instance.StartFetch(force: false); }
                    catch (InvalidOperationException) { } // No providers enabled.
                }
            });
            return true;
        }

        /// <summary>
        /// Files read before each database write. The first chunk lands within seconds, so a new library starts showing
        /// up while the rest is still being read; everything stays in memory until the scan ends so albums that span
        /// chunks are still put together correctly (later chunks update the albums earlier ones created).
        /// </summary>
        public static int ChunkSize { get; set; } = 2000;

        private static void Scan(bool skip)
        {
            var roots = StateManager.MelonSettings.LibraryPaths.ToArray();
            if (roots.Length == 0 || roots.Any(path => !Directory.Exists(path)))
            {
                CurrentStatus = "Library folder unavailable";
                return;
            }
            CurrentStatus = StateManager.StringsManager.GetString("LoadDbStatus");

            // An edit in progress finishes first, and its files are written before anything is read, so the scan
            // reads what the edit set (and doesn't load a library that's about to change under it).
            LibraryEditor.WaitForEdits();
            TagWriter.Drain();
            trashedPaths = LibraryEditor.TrashedPaths().Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Get MongoDB collections into memory
            newMelonDB = StateManager.DbClient.GetDatabase("Melon");
            artistsCollection = newMelonDB.GetCollection<Artist>("Artists");
            albumsCollection = newMelonDB.GetCollection<Album>("Albums");
            tracksCollection = newMelonDB.GetCollection<Track>("Tracks");
            LoadLibrary();
            guessedThisScan = new HashSet<string>();
            untaggedAlbumArtist = new ConcurrentDictionary<string, byte>();
            taglessFiles = new ConcurrentDictionary<string, byte>();
            // Failed files have no track, so every scan reads them again and logs them afresh; old entries would only
            // pile up (and keep listing files that have since been fixed).
            newMelonDB.GetCollection<FailedFile>("FailedFiles").DeleteMany(Builders<FailedFile>.Filter.Empty);

            // A library last scanned by an older scanner is read in full once, so the new rules (album artist, singles,
            // disc/track 1, release types) reach files that haven't changed. Quick scans skip unchanged files otherwise.
            var scannerState = newMelonDB.GetCollection<BsonDocument>("ScannerState");
            int storedVersion = scannerState.Find(Builders<BsonDocument>.Filter.Eq("_id", "scanner")).FirstOrDefault()?.GetValue("Version", 0).ToInt32() ?? 0;
            if (skip && storedVersion < ScannerVersion) skip = false;
            // Quick scans don't re-read unchanged files, so their artists count as known names. A full read starts
            // clean, since an older scanner may have split names like "Chase & Status" into "Chase" and "Status".
            soloNames = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            joinedNames = new ConcurrentDictionary<string, JoinedArtists>();
            if (skip) foreach (var name in artists.Keys.Where(n => !IsJoined(n))) soloNames.TryAdd(name, 0);

            // Setup vars
            LyricFiles = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            WalkTimes = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            WalkSeen = new HashSet<string>();
            ScannedFiles = 1; // Set to 1 to avoid divide by 0 errors
            FoundFiles = 1; // Set to 1 to avoid divide by 0 errors
            averageMilliseconds = 0;
            Indexed = false;
            fileTimes = new List<long>();

            CurrentFolder = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");

            // Collect files to process (one walk: it also counts what it finds for the progress bar)
            CurrentStatus = StateManager.StringsManager.GetString("ScannerFinding");
            List<string> filesToProcess = new List<string>();
            foreach (var path in roots)
            {
                filesToProcess.AddRange(ScanFolder(path, skip));
            }

            if (stopping.IsCancellationRequested) { Stopped(); return; }

            // Lyrics first, so a track in any chunk can find its .lrc whichever chunk the .lrc file would have fallen in.
            foreach (var lrc in filesToProcess.Where(IsLyricsFile))
            {
                LyricFiles[LyricsKey(lrc)] = lrc;
            }
            var audioFiles = filesToProcess.Where(f => !IsLyricsFile(f)).ToList();
            FoundFiles = Math.Max(1, filesToProcess.Count);
            ScannedFiles = filesToProcess.Count - audioFiles.Count;

            // Indexes exist before the first write, so the library is searchable as soon as the first chunk lands.
            IndexCollections();

            // Each disk is read by its own workers, all disks at once: hard drives front to back with a few reads in
            // flight, SSDs with many (see DiskLayout). Workers take the next file one at a time (NoBuffering), so the
            // reads in flight stay next to each other on the platter instead of each worker owning a distant slice.
            // Finished files are written to the database in batches while reading carries on.
            CurrentStatus = StateManager.StringsManager.GetString("ScannerScanning");
            var queues = DiskLayout.Plan(audioFiles);
            var done = new ConcurrentQueue<string>();
            var readers = Task.WhenAll(queues.Select(q => Task.Run(() =>
                Parallel.ForEach(Partitioner.Create(q.Files, EnumerablePartitionerOptions.NoBuffering),
                                 new ParallelOptions { MaxDegreeOfParallelism = q.Parallelism, CancellationToken = stopping.Token },
                                 file => { ScanInTrack(file); done.Enqueue(file); }))));
            while (true)
            {
                bool finished = readers.IsCompleted;
                if (done.Count >= ChunkSize || (finished && !done.IsEmpty))
                {
                    var batch = new List<string>(ChunkSize);
                    while (batch.Count < ChunkSize && done.TryDequeue(out var file)) batch.Add(NormalizePath(file));
                    CommitTracks(batch);
                    CurrentStatus = StateManager.StringsManager.GetString("ScannerScanning");
                    continue;
                }
                if (finished) break;
                ((IAsyncResult)readers).AsyncWaitHandle.WaitOne(250); // doesn't throw when a stop cancels the readers
            }
            if (stopping.IsCancellationRequested)
            {
                // Everything read before the stop was committed above; the rest waits for the next scan.
                try { readers.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                Stopped();
                return;
            }
            readers.GetAwaiter().GetResult();
            CurrentFolder = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");

            // Lyrics that changed for tracks whose audio didn't (skip mode leaves those tracks out of the chunks).
            var lyricsOnly = tracks.Values.Where(t => LyricFiles.TryGetValue(LyricsKey(t.Path), out var l) && t.LyricsPath != l)
                                          .Select(t => t.Path).ToList();
            if (lyricsOnly.Count > 0) CommitTracks(lyricsOnly);

            // "&" / "/" names were split with the names known at the time; split them again now every file is in.
            var rejoined = new List<string>();
            foreach (var (p, raw) in joinedNames)
            {
                if (!tracks.TryGetValue(p, out var t)) continue;
                bool changed = false;
                if (raw.Track != null)
                {
                    var names = ResolveJoinedNames(raw.Track);
                    if (!names.SequenceEqual(t.TrackArtists.Select(a => a.Name), StringComparer.OrdinalIgnoreCase))
                    {
                        t.TrackArtists = names.Select(n => new Artist(n)).ToList();
                        changed = true;
                    }
                }
                var album = raw.AlbumFromTrack ? t.TrackArtists.Take(1).Select(a => a.Name).ToList()
                          : raw.Album != null ? ResolveJoinedNames(raw.Album) : null;
                // Albums with no album artist tag are settled from their tracks inside CommitTracks.
                if (album != null && !untaggedAlbumArtist.ContainsKey(p)
                    && !album.SequenceEqual((t.Album.AlbumArtists ?? new()).Select(a => a.Name), StringComparer.OrdinalIgnoreCase))
                {
                    t.Album = CopyAlbum(t.Album, album);
                    changed = true;
                }
                if (changed) rejoined.Add(p);
            }
            if (rejoined.Count > 0) CommitTracks(rejoined);

            // Albums with no album artist tag were settled with the tracks read so far; settle them again now every
            // track is in, in case a chunk only had part of a folder. Albums left with no tracks are swept below.
            var resettled = SettleUntaggedAlbums(untaggedAlbumArtist.Keys.ToList()).Concat(AdoptFolderAlbums(taglessFiles.Keys.ToList())).Distinct().ToList();
            if (resettled.Count > 0) CommitTracks(resettled);

            // Delete any documents that should no longer exist
            CurrentFolder = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentStatus = StateManager.StringsManager.GetString("DeletionStepStatus");
            DeletePass();
            SweepOrphans();

            // Update any collections with new track lists
            CurrentFolder = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentStatus = StateManager.StringsManager.GetString("CollectionStepStatus");
            UpdateCollections();

            // Set Indexes for mongodb
            FoundFiles = 100;
            ScannedFiles = 99;
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentStatus = StateManager.StringsManager.GetString("CompletionStatus");
            IndexCollections();
            scannerState.ReplaceOne(Builders<BsonDocument>.Filter.Eq("_id", "scanner"),
                                    new BsonDocument { { "_id", "scanner" }, { "Version", ScannerVersion }, { "LastScan", DateTime.UtcNow } },
                                    new ReplaceOptions { IsUpsert = true });

            tracks = null;
            albums = null;
            albumsByName = null;
            artists = null;
            LyricFiles = null;
            WalkTimes = new();
            WalkSeen = new();
        }

        private static void Stopped()
        {
            CurrentStatus = StoppedStatus;
            CurrentFolder = StateManager.StringsManager.GetString("NotApplicableStatus");
            CurrentFile = StateManager.StringsManager.GetString("NotApplicableStatus");
            tracks = null;
            albums = null;
            albumsByName = null;
            artists = null;
            LyricFiles = null;
            WalkTimes = new();
            WalkSeen = new();
        }

        /// <summary>
        /// Loads the current library into memory. Lookups are by dictionary (the old per-track scan over every album
        /// was quadratic), and duplicate names already in the database no longer make the load throw.
        /// </summary>
        private static void LoadLibrary()
        {
            var dbAlbums = albumsCollection.AsQueryable().ToList();
            var albumsById = dbAlbums.GroupBy(a => a._id).ToDictionary(g => g.Key, g => g.First());
            albumById = new ConcurrentDictionary<string, Album>(albumsById);
            previousAlbumId = new ConcurrentDictionary<string, string>();
            // Names match ignoring case, so "keshi" and "Keshi" are one artist and one album.
            albums = new ConcurrentDictionary<string, Album>(dbAlbums.GroupBy(AlbumKey).Select(g => KeyValuePair.Create(g.Key, g.First())));
            albumsByName = new ConcurrentDictionary<string, List<Album>>(dbAlbums.GroupBy(a => a.Name ?? "", StringComparer.OrdinalIgnoreCase)
                                                                               .Select(g => KeyValuePair.Create(g.Key, g.ToList())), StringComparer.OrdinalIgnoreCase);
            artists = new ConcurrentDictionary<string, Artist>(artistsCollection.AsQueryable().ToList()
                                                                .GroupBy(a => a.Name ?? "", StringComparer.OrdinalIgnoreCase)
                                                                .Select(g => KeyValuePair.Create(g.Key, g.First())), StringComparer.OrdinalIgnoreCase);

            tracks = new ConcurrentDictionary<string, ProtoTrack>();
            foreach (var t in tracksCollection.AsQueryable())
            {
                if (string.IsNullOrEmpty(t.Path)) continue;
                var proto = new ProtoTrack(t);
                if (!string.IsNullOrEmpty(t.Album?._id)) previousAlbumId[NormalizePath(t.Path)] = t.Album._id;
                if (t.Album != null && t.Album._id != null && albumsById.TryGetValue(t.Album._id, out var album))
                {
                    proto.Album = album;
                }
                else
                {
                    // The track points at an album that is gone: rebuild a stand-in so the next commit can re-home it.
                    proto.Album = NewAlbum(t.Album?.Name ?? StateManager.StringsManager.GetString("UnknownAlbumStatus"),
                                           proto.TrackArtists.Take(1).Select(a => a.Name).ToList(), proto.TrackArtists.Select(a => a.Name).ToList());
                }
                tracks[NormalizePath(t.Path)] = proto;
            }
        }

        /// <summary>Last-write times from the folder walk, so neither skip mode nor the read has to ask the disk again.</summary>
        private static ConcurrentDictionary<string, DateTime> WalkTimes = new();

        /// <summary>Every audio file the walk saw, skipped or not (normalized paths): the delete pass checks against it.</summary>
        private static HashSet<string> WalkSeen = new();

        /// <summary>
        /// Bumped when the scanner starts filling in fields differently. A library stored by an older version gets one
        /// full read even when a quick scan is asked for. 2: album artist / singles / numbering / release-type rules.
        /// 3: albums with no album artist tag are grouped per folder (compilations and mixes stay whole).
        /// </summary>
        public const int ScannerVersion = 6;

        private static List<string> ScanFolder(string path, bool skip)
        {
            List<string> filesToProcess = new List<string>();
            ScanFolder(new DirectoryInfo(path), skip, filesToProcess);
            return filesToProcess;
        }

        private static void ScanFolder(DirectoryInfo dir, bool skip, List<string> filesToProcess)
        {
            CurrentFolder = dir.FullName;
            // One listing per folder. The entries come with their times and attributes from the directory itself
            // (NTFS index / getdents + stat batch), where File.GetLastWriteTimeUtc cost a metadata read per file.
            var subfolders = new List<DirectoryInfo>();
            foreach (var entry in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                if (entry is DirectoryInfo sub) { subfolders.Add(sub); continue; }
                var file = entry.FullName;
                if (IsAudioFile(file)) WalkSeen.Add(NormalizePath(file));
                if (IsAudioFile(file) || IsLyricsFile(file))
                {
                    var written = entry.LastWriteTimeUtc;
                    if (skip && tracks.TryGetValue(NormalizePath(file), out var known))
                    {
                        // Mongo stores milliseconds; the file system has ticks. Compare at the precision that survives.
                        if (Math.Abs((written - known.LastModified.ToUniversalTime()).TotalMilliseconds) < 1) continue;
                    }
                    WalkTimes[file] = written;
                    filesToProcess.Add(file);
                }
                FoundFiles++;
            }
            // Linked folders are still followed, as Directory.GetDirectories did (.NET's own recursion would skip them).
            foreach (var sub in subfolders.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                ScanFolder(sub, skip, filesToProcess);
            }
        }
        private static void ScanInTrack(string file)
        {
            try
            {
                // Move on if the file is not an audio file, or is waiting to be deleted (it's out of the library).
                if (!IsAudioFile(file) || trashedPaths.Contains(NormalizePath(file)))
                {
                    ScannedFiles++;
                    return;
                }

                ATL.Settings.FileBufferSize = 32768;
                var fileMetadata = new ATL.Track(file);
                // ATL reports missing numbers as 0 and can stop early on malformed tags; recover what we can.
                var numbers = TagRepair.Resolve(fileMetadata, file);
                string path = NormalizePath(file);

                string unknownArtist = StateManager.StringsManager.GetString("UnknownArtistStatus");
                string title = ScannerInference.Title(fileMetadata.Title, file);
                // A multi-artist tag (ARTISTS, written by Picard and others) already lists each name whole, so it wins
                // over splitting the display ARTIST tag.
                var taggedArtists = MultiArtistTag(fileMetadata, "ARTISTS", "WM/ARTISTS");
                var taggedAlbumArtists = MultiArtistTag(fileMetadata, "ALBUMARTISTS", "ALBUM_ARTISTS", "WM/ALBUMARTISTS");
                List<string> trackArtists = taggedArtists ?? SplitArtists(fileMetadata.Artist ?? "");
                // No album artist tag: the release belongs to the track's (first) artist, not "Unknown Artist".
                List<string> albumArtists = taggedAlbumArtists
                    ?? (string.IsNullOrWhiteSpace(fileMetadata.AlbumArtist)
                        ? trackArtists.Take(1).ToList()
                        : SplitArtists(fileMetadata.AlbumArtist));
                if (albumArtists.Count == 0) albumArtists.Add(unknownArtist);
                List<string> trackGenres = SplitGenres(fileMetadata.Genre ?? "");

                // No album tag: the track is its own single, named after the track.
                bool noAlbum = string.IsNullOrWhiteSpace(fileMetadata.Album);
                string albumName = noAlbum ? title : fileMetadata.Album.Trim();
                // Taggers name these differently by format ("RELEASETYPE" in FLAC, "MusicBrainz Album Type" in MP3).
                string rt = TagWriter.Field(fileMetadata, "RELEASETYPE", "MusicBrainz Album Type");
                string releaseType = !string.IsNullOrWhiteSpace(rt)
                    ? ScannerInference.NormalizeReleaseType(rt)
                    : (noAlbum ? "single" : "");

                // No album artist tag on an album: a compilation flag or release type makes it Various Artists. Otherwise it's
                // settled later from the other tracks of the album in the same folder (SettleUntaggedAlbums).
                bool noAlbumArtistTag = string.IsNullOrWhiteSpace(fileMetadata.AlbumArtist);
                if (noAlbumArtistTag && !noAlbum && (IsCompilationTagged(fileMetadata) || releaseType == "compilation"))
                    albumArtists = new List<string>() { VariousArtistsName };
                else if (noAlbumArtistTag && !noAlbum) untaggedAlbumArtist[path] = 0;
                else untaggedAlbumArtist.TryRemove(path, out _);
                if (noAlbum && string.IsNullOrWhiteSpace(fileMetadata.Artist)) taglessFiles[path] = 0;
                else taglessFiles.TryRemove(path, out _);

                // "&" and "/" split only when a side is an artist known on its own. Names from an ARTISTS tag are
                // already whole: they're never split and always count as known.
                foreach (var n in (taggedArtists ?? new()).Concat(taggedAlbumArtists ?? new())) soloNames.TryAdd(n, 0);
                foreach (var n in trackArtists.Concat(albumArtists).Where(n => !IsJoined(n))) soloNames.TryAdd(n, 0);
                bool albumFromTrack = noAlbumArtistTag && taggedAlbumArtists == null && albumArtists.FirstOrDefault() != VariousArtistsName;
                var rawTrack = taggedArtists == null ? trackArtists : null;
                var rawAlbum = taggedAlbumArtists == null && !albumFromTrack ? albumArtists : null;
                if ((rawTrack ?? new()).Concat(rawAlbum ?? new()).Any(IsJoined)) joinedNames[path] = new JoinedArtists(rawTrack, rawAlbum, albumFromTrack);
                else joinedNames.TryRemove(path, out _);
                if (rawTrack != null) trackArtists = ResolveJoinedNames(trackArtists);
                if (albumFromTrack) albumArtists = trackArtists.Take(1).ToList();
                else if (rawAlbum != null) albumArtists = ResolveJoinedNames(albumArtists);

                var album = NewAlbum(albumName, albumArtists, trackArtists);
                album.TotalDiscs = numbers.DiscTotal;
                album.TotalTracks = numbers.TrackTotal;
                album.Publisher = fileMetadata.Publisher ?? "";
                album.ReleaseStatus = TagWriter.Field(fileMetadata, "RELEASESTATUS", "MusicBrainz Album Status");
                album.ReleaseType = releaseType;
                album.ReleaseDate = fileMetadata.Date ?? DateTime.MinValue;
                album.AlbumGenres = trackGenres;
                album.MusicBrainzReleaseGroupId = MusicBrainzTags.One(fileMetadata, "MUSICBRAINZ_RELEASEGROUPID", "MusicBrainz Release Group Id");
                album.MusicBrainzReleaseId = MusicBrainzTags.One(fileMetadata, "MUSICBRAINZ_ALBUMID", "MusicBrainz Album Id");
                album.MusicBrainzArtistIds = MusicBrainzTags.Many(fileMetadata, "MUSICBRAINZ_ALBUMARTISTID", "MusicBrainz Album Artist Id");

                var trackDoc = new ProtoTrack()
                {
                    _id = ObjectId.GenerateNewId().ToString(),
                    LastModified = WalkTimes.TryGetValue(file, out var written) ? written : File.GetLastWriteTimeUtc(file),
                    DateAdded = DateTime.UtcNow,
                    Name = title,
                    Album = album,
                    Path = path,
                    Position = numbers.Track,
                    Format = Path.GetExtension(file)?.TrimStart('.').ToLowerInvariant() ?? "",
                    Bitrate = fileMetadata.Bitrate.ToString(),
                    SampleRate = fileMetadata.SampleRate.ToString(),
                    Channels = fileMetadata.ChannelsArrangement?.NbChannels.ToString() ?? "",
                    BitsPerSample = fileMetadata.BitDepth.ToString(),
                    Disc = numbers.Disc,
                    MusicBrainzID = TagWriter.Field(fileMetadata, "MUSICBRAINZ_RELEASETRACKID", "MusicBrainz Release Track Id"),
                    ISRC = TagWriter.Field(fileMetadata, "ISRC", "TSRC"),
                    Year = fileMetadata.Year?.ToString() ?? "",
                    Ratings = new List<UserStat>(),
                    PlayCounts = new List<UserStat>(),
                    SkipCounts = new List<UserStat>(),
                    // Counted from headers; ATL's EmbeddedPictures would read every picture off the disk again.
                    TrackArtCount = PictureCount.TryCount(file) ?? fileMetadata.EmbeddedPictures?.Count ?? 0,
                    TrackArtDefault = 0,
                    Duration = fileMetadata.DurationMs.ToString(),
                    TrackArtists = trackArtists.Select(x => new Artist(x)).ToList(),
                    TrackGenres = trackGenres,
                    ReleaseDate = fileMetadata.Date ?? DateTime.MinValue,
                    LyricsPath = "",
                    nextTrack = "",
                    ServerURL = "",
                    Chapters = fileMetadata.Chapters != null ? fileMetadata.Chapters.Select(x => new Chapter()
                    {
                        _id = ObjectId.GenerateNewId().ToString(),
                        Title = x.Title,
                        Timestamp = x.UseOffset ? TimeSpan.FromMilliseconds(x.StartOffset) : TimeSpan.FromMilliseconds(x.StartTime),
                        Description = x.Subtitle,
                        Tracks = new List<DbLink>(),
                        Albums = new List<DbLink>(),
                        Artists = new List<DbLink>()
                    }).ToList() : new List<Chapter>()
                };

                // A file seen before keeps its id, stats, art choice, date added and lyrics. Its chapters come from the
                // file when it has some; otherwise the stored ones stay (formats without chapter tags keep DB-only edits).
                if (tracks.TryGetValue(path, out var existing))
                {
                    trackDoc._id = existing._id;
                    trackDoc.Ratings = existing.Ratings ?? new List<UserStat>();
                    trackDoc.PlayCounts = existing.PlayCounts ?? new List<UserStat>();
                    trackDoc.SkipCounts = existing.SkipCounts ?? new List<UserStat>();
                    trackDoc.TrackArtDefault = existing.TrackArtDefault;
                    trackDoc.nextTrack = existing.nextTrack;
                    trackDoc.LyricsPath = existing.LyricsPath ?? "";
                    if (existing.DateAdded > DateTime.MinValue) trackDoc.DateAdded = existing.DateAdded;
                    if (trackDoc.Chapters.Count == 0 && existing.Chapters != null) trackDoc.Chapters = existing.Chapters;
                }
                tracks[path] = trackDoc;
            }
            catch (Exception e)
            {
                // If something fails, log the track, its error and stack trace to the failed files collection
                var FailedCollection = newMelonDB.GetCollection<FailedFile>("FailedFiles");

                var failed = new FailedFile()
                {
                    _id = ObjectId.GenerateNewId().ToString(),
                    Path = file,
                    ErrorMessage = e.Message,
                    StackTrace = e.StackTrace
                };

                FailedCollection.InsertOne(failed);
            }

            ScannedFiles++;
        }

        private static Album NewAlbum(string name, List<string> albumArtists, List<string> contributingArtists) => new Album()
        {
            _id = "",
            Name = name,
            DateAdded = DateTime.UtcNow,
            Bio = "",
            TotalDiscs = 1,
            TotalTracks = 0,
            Publisher = "",
            ReleaseStatus = "",
            ReleaseType = "",
            ReleaseDate = DateTime.MinValue,
            AlbumArtists = albumArtists.Distinct().Select(x => new DbLink() { Name = x }).ToList(),
            AlbumArtPaths = new List<string>(),
            ContributingArtists = contributingArtists.Distinct().Select(x => new DbLink() { Name = x }).ToList(),
            AlbumGenres = new List<string>(),
            AlbumArtCount = 0,
            AlbumArtDefault = 0,
            PlayCounts = new List<UserStat>(),
            Ratings = new List<UserStat>(),
            SkipCounts = new List<UserStat>(),
            ServerURL = ""
        };

        /// <summary>The compilation flag (iTunes "cpil", ID3 "TCMP", Vorbis "COMPILATION") set to 1 or true.</summary>
        private static bool IsCompilationTagged(ATL.Track t)
        {
            foreach (var kv in t.AdditionalFields)
            {
                var key = kv.Key.ToUpperInvariant();
                if (key is "COMPILATION" or "TCMP" or "CPIL" or "ITUNESCOMPILATION")
                {
                    var v = (kv.Value ?? "").Trim();
                    if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Gives tracks with an album tag but no album artist tag one shared album artist per album name and folder: the
        /// artist on at least 3 in 4 of those tracks, or Various Artists. Before this, each track went under its own artist,
        /// so a DJ mix or compilation became many one-track albums. Only folders touched by `paths` are looked at; returns
        /// the paths whose album changed, so the caller can commit them.
        /// </summary>
        private static List<string> SettleUntaggedAlbums(IEnumerable<string> paths)
        {
            static string FolderKey(ProtoTrack t) => $"{Path.GetDirectoryName(t.Path)}|{t.Album?.Name}";
            var touched = new HashSet<string>();
            foreach (var p in paths)
                if (untaggedAlbumArtist.ContainsKey(p) && tracks.TryGetValue(p, out var t)) touched.Add(FolderKey(t));
            var changed = new List<string>();
            if (touched.Count == 0) return changed;

            var groups = untaggedAlbumArtist.Keys.Select(p => tracks.TryGetValue(p, out var t) ? t : null)
                                            .Where(t => t?.Album != null && touched.Contains(FolderKey(t)))
                                            .GroupBy(FolderKey);
            foreach (var group in groups)
            {
                var members = group.ToList();
                var top = members.SelectMany(t => (t.TrackArtists ?? new()).Select(a => a.Name).Distinct())
                                 .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault();
                string owner = top != null && top.Count() * 4 >= members.Count * 3 ? top.Key : VariousArtistsName;

                foreach (var t in members)
                {
                    var current = t.Album.AlbumArtists ?? new List<DbLink>();
                    if (current.Count == 1 && string.Equals(current[0].Name, owner, StringComparison.OrdinalIgnoreCase)) continue;
                    t.Album = CopyAlbum(t.Album, new List<string>() { owner });
                    changed.Add(t.Path);
                }
            }
            return changed;
        }

        /// <summary>
        /// A fresh copy of an album with new album artists, so an album already stored and shared with other tracks isn't
        /// changed under them. A "single" type is dropped: it was the lone-track guess.
        /// </summary>
        private static Album CopyAlbum(Album old, List<string> albumArtists)
        {
            var copy = NewAlbum(old.Name, albumArtists, (old.ContributingArtists ?? new()).Select(a => a.Name).ToList());
            copy.TotalDiscs = old.TotalDiscs;
            copy.TotalTracks = old.TotalTracks;
            copy.Publisher = old.Publisher;
            copy.ReleaseStatus = old.ReleaseStatus;
            copy.ReleaseType = old.ReleaseType == "single" ? "" : old.ReleaseType;
            copy.ReleaseDate = old.ReleaseDate;
            copy.AlbumGenres = old.AlbumGenres;
            return copy;
        }

        /// <summary>
        /// A file with no album or artist tag, in a folder where every other track is on one album, joins that album instead
        /// of becoming an "Unknown Artist" single named after the file. An "Artist - Title" file name gives the artist and
        /// title when that artist is already in the folder. Returns the paths whose album changed.
        /// </summary>
        private static List<string> AdoptFolderAlbums(IEnumerable<string> paths)
        {
            var changed = new List<string>();
            if (taglessFiles.IsEmpty) return changed;
            var dirs = paths.Select(p => Path.GetDirectoryName(p)).ToHashSet();
            var lone = taglessFiles.Keys.Where(p => dirs.Contains(Path.GetDirectoryName(p))).ToList();
            if (lone.Count == 0) return changed;

            var loneDirs = lone.Select(p => Path.GetDirectoryName(p)).ToHashSet();
            var siblings = tracks.Values.Where(t => t.Album != null && !taglessFiles.ContainsKey(t.Path) && loneDirs.Contains(Path.GetDirectoryName(t.Path)))
                                        .GroupBy(t => Path.GetDirectoryName(t.Path)).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var p in lone)
            {
                if (!tracks.TryGetValue(p, out var t) || !siblings.TryGetValue(Path.GetDirectoryName(p), out var others)) continue;
                var onAlbums = others.GroupBy(o => AlbumKey(o.Album)).ToList();
                if (onAlbums.Count != 1 || AlbumKey(t.Album) == onAlbums[0].Key) continue;
                var target = onAlbums[0].First().Album;

                var albumArtists = (target.AlbumArtists ?? new()).Select(a => a.Name).ToList();
                var known = others.SelectMany(o => o.TrackArtists.Select(a => a.Name)).Concat(albumArtists).ToHashSet(StringComparer.OrdinalIgnoreCase);
                int dash = t.Name.IndexOf(" - ", StringComparison.Ordinal);
                var fromName = dash > 0 ? SplitArtists(t.Name[..dash]) : new List<string>();
                if (fromName.Count > 0 && known.Contains(fromName[0]))
                {
                    t.TrackArtists = fromName.Select(n => new Artist(n)).ToList();
                    t.Name = t.Name[(dash + 3)..].Trim();
                }
                else t.TrackArtists = albumArtists.Select(n => new Artist(n)).ToList();
                t.Album = CopyAlbum(target, albumArtists);
                changed.Add(p);
            }
            return changed;
        }

        /// <summary>The key albums are matched by: name plus album artists, as "name + artist1,artist2", ignoring case.</summary>
        private static string AlbumKey(Album a) => $"{a.Name} + {String.Join(",", (a.AlbumArtists ?? new List<DbLink>()).Select(x => x.Name))}".ToLowerInvariant();

        private static Artist GetOrAddArtist(string name, Dictionary<string, Artist> touched)
        {
            var artist = artists.GetOrAdd(name, n => new Artist(n, ObjectId.GenerateNewId().ToString())
            {
                Genres = new List<string>(),
                ConnectedArtists = new List<DbLink>(),
                ArtistBannerPaths = new List<string>(),
                ArtistPfpPaths = new List<string>(),
                PlayCounts = new List<UserStat>(),
                SkipCounts = new List<UserStat>(),
                Ratings = new List<UserStat>(),
                ServerURL = ""
            });
            artist.Genres ??= new List<string>();
            artist.ConnectedArtists ??= new List<DbLink>();
            touched[artist.Name] = artist;
            return artist;
        }

        private static readonly System.Text.RegularExpressions.Regex DiscFolder =
            new(@"^(cd|disc|disk)\s*\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>The folder a release lives in: a CD1 / Disc 2 folder counts as its parent.</summary>
        private static string ReleaseFolder(string path)
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            return DiscFolder.IsMatch(Path.GetFileName(dir)) ? Path.GetDirectoryName(dir) ?? dir : dir;
        }

        private static string CurrentAlbumId(ProtoTrack t) =>
            !string.IsNullOrEmpty(t.Album?._id) ? t.Album._id : previousAlbumId.TryGetValue(NormalizePath(t.Path), out var id) ? id : null;

        /// <summary>
        /// Splits one album's tracks into copies of the release. Folders whose disc/track numbers clash (both have disc
        /// 1 track 3) are separate copies, like a CD rip and a vinyl rip; folders that don't clash stay one album.
        /// Biggest copy first.
        /// </summary>
        private static List<List<ProtoTrack>> SplitCopies(List<ProtoTrack> group)
        {
            var folders = group.GroupBy(t => ReleaseFolder(t.Path), StringComparer.OrdinalIgnoreCase)
                               .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                               .Select(g => g.ToList()).ToList();
            if (folders.Count < 2) return new List<List<ProtoTrack>> { group };
            var copies = new List<(List<ProtoTrack> Tracks, HashSet<(int, int)> Slots)>();
            foreach (var folder in folders)
            {
                var slots = folder.Where(t => t.Position > 0).Select(t => (Math.Max(1, t.Disc), t.Position)).ToHashSet();
                var home = copies.FirstOrDefault(c => !c.Slots.Overlaps(slots));
                if (home.Tracks == null) copies.Add((new List<ProtoTrack>(folder), slots));
                else { home.Tracks.AddRange(folder); home.Slots.UnionWith(slots); }
            }
            return copies.Select(c => c.Tracks).ToList();
        }

        /// <summary>
        /// Builds the album and artist documents for the given tracks (and every other track on the same albums, so an
        /// album split across chunks still comes out whole) and writes them. Only touched documents are written.
        /// </summary>
        private static void CommitTracks(IEnumerable<string> paths)
        {
            paths = paths.ToList();
            paths = paths.Concat(SettleUntaggedAlbums(paths)).Concat(AdoptFolderAlbums(paths)).Distinct().ToList();
            var keys = new HashSet<string>();
            foreach (var p in paths)
                if (tracks.TryGetValue(p, out var t)) keys.Add(AlbumKey(t.Album));
            if (keys.Count == 0) return;

            var groups = tracks.Values.Where(t => keys.Contains(AlbumKey(t.Album))).GroupBy(t => AlbumKey(t.Album)).ToList();
            var touchedArtists = new Dictionary<string, Artist>(StringComparer.OrdinalIgnoreCase);
            var dbAlbums = new List<Album>();
            var dbTracks = new List<Track>();

            CurrentStatus = StateManager.StringsManager.GetString("CreateAlbumsStatus");
            foreach (var group in groups)
            {
                // Two copies of one release (a CD rip and a vinyl rip) are separate albums, linked as variants.
                var copies = SplitCopies(group.ToList());
                var foundFor = new Album[copies.Count];
                var claimed = new HashSet<string>();
                if (copies.Count > 1)
                {
                    // Each copy keeps the album most of its tracks were already on, so plays and ratings stay put.
                    for (int ci = 0; ci < copies.Count; ci++)
                    {
                        foundFor[ci] = copies[ci].Select(CurrentAlbumId).Where(id => id != null && !claimed.Contains(id))
                                                 .GroupBy(id => id).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                                                 .Select(g => albumById.TryGetValue(g.Key, out var a) ? a : null).FirstOrDefault(a => a != null);
                        if (foundFor[ci] != null) claimed.Add(foundFor[ci]._id);
                    }
                }
                var built = new List<Album>();
                for (int ci = 0; ci < copies.Count; ci++)
                {
                    var sTracks = copies[ci].OrderBy(x => x.Disc).ThenBy(x => x.Position).ThenBy(x => x.Name).ToList();
                    var proto = sTracks[0].Album;

                    // Spelled as the artist was first stored, whatever case this file used.
                    var albumArtistNames = proto.AlbumArtists.Select(a => GetOrAddArtist(a.Name, touchedArtists).Name).Distinct().ToList();
                    var aArtists = albumArtistNames.Select(n => new DbLink(GetOrAddArtist(n, touchedArtists))).ToList();
                    var cArtists = sTracks.SelectMany(t => t.TrackArtists.Select(a => a.Name)).Concat(sTracks.SelectMany(t => t.Album.ContributingArtists.Select(a => a.Name)))
                                          .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !albumArtistNames.Contains(n, StringComparer.OrdinalIgnoreCase))
                                          .Select(n => new DbLink(GetOrAddArtist(n, touchedArtists))).ToList();

                    // Same key, or (for albums stored before) the same name sharing an album artist.
                    var found = foundFor[ci];
                    if (found == null && albums.TryGetValue(group.Key, out var byKey) && !claimed.Contains(byKey._id)) found = byKey;
                    if (found == null && albumsByName.TryGetValue(proto.Name ?? "", out var sameName))
                    {
                        lock (sameName)
                        {
                            found = sameName.FirstOrDefault(x => !claimed.Contains(x._id) && x.AlbumArtists != null && x.AlbumArtists.Any(y => albumArtistNames.Contains(y.Name, StringComparer.OrdinalIgnoreCase)));
                            // Older scans filed albums with no album artist tag under "Unknown Artist"; they now go under the
                            // track artist. Take the old album over (its id, plays and ratings) instead of starting a new one.
                            var unknown = StateManager.StringsManager.GetString("UnknownArtistStatus");
                            found ??= sameName.FirstOrDefault(x => !claimed.Contains(x._id) && x.AlbumArtists != null && x.AlbumArtists.Count > 0
                                                                    && x.AlbumArtists.All(y => y.Name == unknown)
                                                                    && !albumArtistNames.Contains(unknown));
                        }
                    }

                    var album = found ?? NewAlbum(proto.Name, albumArtistNames, new List<string>());
                    if (found == null)
                    {
                        album._id = ObjectId.GenerateNewId().ToString();
                        albumsByName.GetOrAdd(album.Name ?? "", _ => new List<Album>()).Add(album);
                        albumById[album._id] = album;
                    }
                    else
                    {
                        // Re-keyed if its artists changed, so the next lookup finds it under the new key.
                        albums.TryRemove(AlbumKey(found), out _);
                    }
                    claimed.Add(album._id);
                    built.Add(album);

                    // Tracks read from their files this scan carry their own Album object; unchanged ones share the stored one.
                    var fresh = sTracks.Where(t => !ReferenceEquals(t.Album, found)).ToList();
                    string taggedType = fresh.Select(t => t.Album.ReleaseType).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r) && r != "single") ?? "";
                    bool allSingles = fresh.Count > 0 && fresh.All(t => t.Album.ReleaseType == "single");
                    var length = TimeSpan.FromMilliseconds(sTracks.Sum(t => double.TryParse(t.Duration, out var ms) ? ms : 0));
                    var inferred = ScannerInference.ReleaseType(proto.Name, albumArtistNames, sTracks.Count, length);
                    // The stored type stands (it came from tags, or from api/update/album, which writes the tags too) unless
                    // it was this scan's own guess from an earlier chunk, or a size guess for an album that has since grown.
                    string stored = ScannerInference.NormalizeReleaseType(found?.ReleaseType); // older scans kept the raw tag
                    bool storedIsStale = found != null && (guessedThisScan.Contains(found._id)
                                         || (found.TotalTracks != sTracks.Count && stored is "single" or "ep" or "album"));
                    if (storedIsStale || string.IsNullOrWhiteSpace(stored)) stored = "";

                    album.Name = proto.Name;
                    album.AlbumArtists = aArtists;
                    album.ContributingArtists = cArtists;
                    album.TotalDiscs = Math.Max(1, sTracks.Max(t => Math.Max(t.Disc, t.Album.TotalDiscs)));
                    album.TotalTracks = sTracks.Count;
                    album.Publisher = sTracks.Select(t => t.Album.Publisher).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "";
                    album.ReleaseStatus = sTracks.Select(t => t.Album.ReleaseStatus).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "";
                    // A type from the tags always wins, then the stored one. Untagged: a "single" guessed for a lone untagged
                    // track only holds if no other track joined it under the same name; otherwise the name and size decide.
                    if (taggedType != "") album.ReleaseType = taggedType;
                    else if (stored != "") album.ReleaseType = stored;
                    else
                    {
                        album.ReleaseType = allSingles && sTracks.Count == 1 ? "single" : inferred;
                        guessedThisScan.Add(album._id);
                    }
                    album.ReleaseDate = sTracks.Select(t => t.Album.ReleaseDate).Where(d => d > DateTime.MinValue).DefaultIfEmpty(DateTime.MinValue).Min();
                    album.AlbumGenres = sTracks.SelectMany(t => t.TrackGenres ?? new List<string>()).Distinct().ToList();
                    // Tagged IDs win; without tags, an ID the artwork scan looked up stays.
                    album.MusicBrainzReleaseGroupId = sTracks.Select(t => t.Album.MusicBrainzReleaseGroupId).FirstOrDefault(id => !string.IsNullOrEmpty(id)) ?? album.MusicBrainzReleaseGroupId;
                    album.MusicBrainzReleaseId = sTracks.Select(t => t.Album.MusicBrainzReleaseId).FirstOrDefault(id => !string.IsNullOrEmpty(id)) ?? album.MusicBrainzReleaseId;
                    album.MusicBrainzArtistIds = sTracks.Select(t => t.Album.MusicBrainzArtistIds).FirstOrDefault(ids => ids is { Count: > 0 }) ?? album.MusicBrainzArtistIds;
                    album.AlbumArtPaths ??= new List<string>();
                    album.PlayCounts ??= new List<UserStat>();
                    album.Ratings ??= new List<UserStat>();
                    album.SkipCounts ??= new List<UserStat>();
                    albums[AlbumKey(album)] = album;
                    dbAlbums.Add(album);

                    // Artists: genres from their tracks here, connected to everyone else on the album.
                    var everyone = aArtists.Concat(cArtists).ToList();
                    foreach (var link in everyone)
                    {
                        var artist = touchedArtists[link.Name];
                        var genres = sTracks.Where(t => t.TrackArtists.Any(a => string.Equals(a.Name, link.Name, StringComparison.OrdinalIgnoreCase)) || albumArtistNames.Contains(link.Name))
                                            .SelectMany(t => t.TrackGenres ?? new List<string>());
                        artist.Genres = artist.Genres.Concat(genres).Distinct().ToList();
                        artist.ConnectedArtists = artist.ConnectedArtists.Concat(everyone.Where(o => o.Name != link.Name)).DistinctBy(x => x._id).ToList();
                    }

                    foreach (var track in sTracks)
                    {
                        track.Album = album;
                        if (LyricFiles.TryGetValue(LyricsKey(track.Path), out var lrc)) track.LyricsPath = lrc;
                        Track t = new Track(track);
                        t.Album = new DbLink(album);
                        t.TrackArtists = track.TrackArtists.Select(a => new DbLink(GetOrAddArtist(a.Name, touchedArtists))).DistinctBy(a => a._id).ToList();
                        dbTracks.Add(t);
                    }
                }
                foreach (var a in built) a.Variants = built.Where(o => o != a).Select(o => new DbLink(o)).ToList();
                albums[AlbumKey(built[0])] = built[0]; // copies share a key; lookups by key land on the biggest one
            }

            Upload(dbTracks, dbAlbums, touchedArtists.Values.ToList());
        }
        private static void Upload(List<Track> DbTracks, List<Album> DbAlbums, List<Artist> DbArtists)
        {
            CurrentStatus = StateManager.StringsManager.GetString("WritingTracksStatus");
            if (DbTracks.Count != 0)
            {
                tracksCollection.BulkWrite(DbTracks.Select(t => new ReplaceOneModel<Track>(Builders<Track>.Filter.Eq(a => a._id, t._id), t) { IsUpsert = true }),
                                           new BulkWriteOptions { IsOrdered = false });
            }

            CurrentStatus = StateManager.StringsManager.GetString("WritingAlbumsStatus");
            if (DbAlbums.Count != 0)
            {
                albumsCollection.BulkWrite(DbAlbums.Select(a => new ReplaceOneModel<Album>(Builders<Album>.Filter.Eq(x => x._id, a._id), a) { IsUpsert = true }),
                                           new BulkWriteOptions { IsOrdered = false });
            }

            CurrentStatus = StateManager.StringsManager.GetString("WritingArtistsStatus");
            if (DbArtists.Count != 0)
            {
                artistsCollection.BulkWrite(DbArtists.Select(a => new ReplaceOneModel<Artist>(Builders<Artist>.Filter.Eq(x => x._id, a._id), a) { IsUpsert = true }),
                                            new BulkWriteOptions { IsOrdered = false });
            }
        }
        private static void DeletePass()
        {
            var NewMelonDB = StateManager.DbClient.GetDatabase("Melon");
            var ArtistCollection = NewMelonDB.GetCollection<Artist>("Artists");
            var AlbumCollection = NewMelonDB.GetCollection<Album>("Albums");
            var TracksCollection = NewMelonDB.GetCollection<Track>("Tracks");

            // The walk already listed every file; only ask the disk about tracks it didn't see (a path stored with other
            // slashes or casing still counts as present if the file is there).
            var tracksToDelete = tracks.Values.Where(t => !WalkSeen.Contains(NormalizePath(t.Path)) && !File.Exists(t.Path)).ToList();

            ScannedFiles = 0;
            FoundFiles = tracks.Count();
            foreach (var track in tracksToDelete)
            {
                // Remove track from database
                var tFilter = Builders<Track>.Filter.Eq(x => x._id, track._id);
                tracksCollection.DeleteOne(tFilter);

                // Check if album has no more tracks
                var albumFilter = Builders<Track>.Filter.Eq(x => x.Album._id, track.Album._id);
                if (!tracksCollection.Find(albumFilter).Any())
                {
                    // Remove album
                    var aFilter = Builders<Album>.Filter.Eq(x => x._id, track.Album._id);
                    albumsCollection.DeleteOne(aFilter);
                }

                // Check if artist has no more tracks
                foreach (var artist in track.TrackArtists)
                {
                    var artistFilter = Builders<Track>.Filter.ElemMatch(x => x.TrackArtists, a => a._id == artist._id);
                    if (!tracksCollection.Find(artistFilter).Any())
                    {
                        var arFilter = Builders<Artist>.Filter.Eq(x => x._id, artist._id);
                        artistsCollection.DeleteOne(arFilter);
                    }
                }
                ScannedFiles++;
            }

           
        }
        /// <summary>
        /// Albums no track points to and artists nothing points to. A rescan that moves tracks to another album (an old
        /// "Unknown Album" split into singles, an album artist fixed in the tags) used to leave the old documents behind.
        /// </summary>
        private static void SweepOrphans()
        {
            var usedAlbums = tracksCollection.Distinct<string>("Album._id", Builders<Track>.Filter.Empty).ToList().ToHashSet();
            var orphanAlbums = albumsCollection.Find(Builders<Album>.Filter.Nin(a => a._id, usedAlbums)).Project(a => a._id).ToList();
            if (orphanAlbums.Count > 0) albumsCollection.DeleteMany(Builders<Album>.Filter.In(a => a._id, orphanAlbums));
            // A copy whose files are gone leaves no link behind on the others.
            var albumIds = albumsCollection.Find(Builders<Album>.Filter.Empty).Project(a => a._id).ToList();
            albumsCollection.UpdateMany(Builders<Album>.Filter.SizeGt(a => a.Variants, 0),
                Builders<Album>.Update.PullFilter(a => a.Variants, Builders<DbLink>.Filter.Nin(l => l._id, albumIds)));

            var usedArtists = tracksCollection.Distinct<string>("TrackArtists._id", Builders<Track>.Filter.Empty).ToList()
                .Concat(albumsCollection.Distinct<string>("AlbumArtists._id", Builders<Album>.Filter.Empty).ToList())
                .Concat(albumsCollection.Distinct<string>("ContributingArtists._id", Builders<Album>.Filter.Empty).ToList())
                .ToHashSet();
            var orphanArtists = artistsCollection.Find(Builders<Artist>.Filter.Nin(a => a._id, usedArtists)).Project(a => a._id).ToList();
            if (orphanArtists.Count > 0)
            {
                artistsCollection.DeleteMany(Builders<Artist>.Filter.In(a => a._id, orphanArtists));
                artistsCollection.UpdateMany(Builders<Artist>.Filter.Empty,
                    Builders<Artist>.Update.PullFilter(a => a.ConnectedArtists, Builders<DbLink>.Filter.In(l => l._id, orphanArtists)));
            }
        }

        public static void UpdateCollections()
        {
            var NewMelonDB = StateManager.DbClient.GetDatabase("Melon");
            var ColCollection = NewMelonDB.GetCollection<Collection>("Collections");
            int page = 0;
            int count = 100;
            FoundFiles = ColCollection.Count(Builders<Collection>.Filter.Empty);
            ScannedFiles = 1;
            while (true)
            {
                var collections = ColCollection.Find(Builders<Collection>.Filter.Empty).Skip(page * count).Limit(count).ToList();
                // Sort the album's and artist's tracks and releases
                foreach (var collection in collections)
                {
                    if (collection.StaticMembership) continue;
                    var tracks = MelonAPI.FindTracks(collection.AndFilters, collection.OrFilters, collection.Owner, -1, -1);
                    if (tracks == null)
                    {
                        continue;
                    }
                    collection.Tracks = tracks.Select(x=>new DbLink(x)).ToList();
                    collection.TrackCount = collection.Tracks.Count();
                    ColCollection.ReplaceOne(Builders<Collection>.Filter.Eq(x => x._id, collection._id), collection);
                    ScannedFiles++;
                }

                page++;
                if (collections.Count() != 100)
                {
                    break;
                }
            }
        }

        // Utility Functions
        /// <summary>Extensions the scanner reads (any case: "SONG.MP3" used to be skipped).</summary>
        private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".flac", ".aac", ".wma", ".wav", ".mp3", ".m4a", ".ogg", ".oga", ".opus", ".aif", ".aiff", ".alac", ".ape", ".wv",
        };
        private static bool IsAudioFile(string path) => AudioExtensions.Contains(Path.GetExtension(path) ?? "");
        private static bool IsLyricsFile(string path) => path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase);
        private static string NormalizePath(string path) => path.Replace("\\", "/");
        private static string LyricsKey(string path)
        {
            path = NormalizePath(path);
            var ext = Path.GetExtension(path);
            return string.IsNullOrEmpty(ext) ? path : path[..^ext.Length];
        }
        /// <summary>
        /// Artist names from a tag. Separate tag values (several ARTIST fields, or an ARTISTS list) are always separate
        /// artists; each value is then split on the artist split indicators.
        /// Empty pieces are skipped: "A // B" splits on "/" into A, "", B, and the empty one is not an artist.
        /// Separators inside brackets don't split: "Ninja Sex Party (Brian Wecht, Dan Avidan)" is one credit, but
        /// "(feat. X)" / "(ft. X)" still credits X.
        /// </summary>
        private static List<string> SplitArtists(string artistsStr)
        {
            var artists = (artistsStr ?? "").Split(ATL.Settings.DisplayValueSeparator)
                                           .Select(v => FeatInBrackets.Replace(v, " feat. $1"))
                                           .SelectMany(SplitProtectingCommaNames)
                                           .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (artists.Count == 0) artists.Add(StateManager.StringsManager.GetString("UnknownArtistStatus"));
            return artists;
        }

        /// <summary>
        /// The values of the first multi-artist field found (ARTISTS and the like), or null when the file has none. Any
        /// value with a comma in it is remembered so the same name in a plain ARTIST tag isn't split.
        /// </summary>
        private static List<string> MultiArtistTag(ATL.Track file, params string[] keys)
        {
            foreach (var kv in file.AdditionalFields)
            {
                if (!keys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) continue;
                var values = (kv.Value ?? "").Split(ATL.Settings.DisplayValueSeparator)
                                             .Select(v => v.Trim()).Where(v => v.Length > 0)
                                             .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (values.Count == 0) continue;
                foreach (var v in values.Where(v => v.Contains(','))) commaNames.TryAdd(v, 0);
                return values;
            }
            return null;
        }

        /// <summary>A name joined with " & " or "/" that might be two artists (comma names like "Earth, Wind & Fire" aren't).</summary>
        private static bool IsJoined(string name) => !commaNames.ContainsKey(name) && (name.Contains(" & ") || name.Contains('/'));

        private static readonly System.Text.RegularExpressions.Regex JoinSeparator = new(@"\s+&\s+|\s*/\s*");

        /// <summary>
        /// Splits "A & B" or "A / B" when any side is an artist known on its own, so "Rezz & Deathpact" credits Rezz.
        /// Names known whole ("Chase & Status" from an ARTISTS tag) and names with no known side stay as they are.
        /// </summary>
        private static List<string> ResolveJoinedNames(List<string> names)
        {
            return names.SelectMany(n =>
            {
                if (!IsJoined(n) || soloNames.ContainsKey(n)) return new[] { n };
                var parts = JoinSeparator.Split(n).Select(p => p.Trim()).ToArray();
                if (parts.Any(p => p.Length == 0)) return new[] { n }; // "Psalm//Trees"
                return parts.Any(p => p.Length >= 2 && soloNames.ContainsKey(p)) ? parts : new[] { n };
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Splits on the artist separators, but a known name with a comma in it stays whole.</summary>
        private static List<string> SplitProtectingCommaNames(string text)
        {
            var kept = new List<string>();
            if (text.Contains(','))
            {
                foreach (var name in commaNames.Keys.OrderByDescending(n => n.Length))
                {
                    int at, from = 0;
                    while ((at = text.IndexOf(name, from, StringComparison.OrdinalIgnoreCase)) >= 0)
                    {
                        int end = at + name.Length;
                        // Whole words only: "Now, Now" isn't inside "Snow, Nowhere".
                        if ((at > 0 && char.IsLetterOrDigit(text[at - 1])) || (end < text.Length && char.IsLetterOrDigit(text[end])))
                        {
                            from = at + 1;
                            continue;
                        }
                        kept.Add(text[at..end]);
                        string token = $"\u0001{kept.Count - 1}\u0001";
                        text = text[..at] + token + text[end..];
                        from = at + token.Length;
                    }
                }
            }
            var parts = SplitOutsideBrackets(text, StateManager.MelonSettings.ArtistSplitIndicators);
            if (kept.Count == 0) return parts;
            return parts.Select(p => System.Text.RegularExpressions.Regex.Replace(p, "\u0001(\\d+)\u0001", m => kept[int.Parse(m.Groups[1].Value)])).ToList();
        }
        private static readonly System.Text.RegularExpressions.Regex FeatInBrackets =
            new(@"[\(\[]\s*(?:feat\.|ft\.|featuring)\s*([^\)\]]+)[\)\]]",System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static List<string> SplitOutsideBrackets(string text, List<string> separators)
        {
            var parts = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '(' or '[' or '{') { depth++; continue; }
                if (c is ')' or ']' or '}') { if (depth > 0) depth--; continue; }
                if (depth > 0) continue;
                // Case doesn't matter ("Feat.", "FT."), and a word separator only counts at the start of a word.
                var sep = separators.FirstOrDefault(x => !string.IsNullOrEmpty(x)
                                                         && string.Compare(text, i, x, 0, x.Length, StringComparison.OrdinalIgnoreCase) == 0
                                                         && (!char.IsLetter(x[0]) || i == 0 || !char.IsLetter(text[i - 1])));
                if (sep == null) continue;
                parts.Add(text[start..i]);
                start = i + sep.Length;
                i = start - 1;
            }
            parts.Add(text[start..]);
            return parts.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }
        private static List<string> SplitGenres(string genresStr)
        {
            // TODO: Allow changing the list of delimiters
            HashSet<string> genres = new HashSet<string>();
            var gSplit = genresStr.Split(StateManager.MelonSettings.GenreSplitIndicators.ToArray(), StringSplitOptions.TrimEntries);
            foreach (var name in gSplit)
            {
                if (name == "")
                {
                    continue;
                }
                genres.Add(name);
            }

            return genres.ToList();
        }


        // UI
    }
}
