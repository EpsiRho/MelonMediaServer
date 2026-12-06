using Melon.Models;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Melon.LocalClasses;

/// <summary>A song's measured loudness, kept in the "Loudness" collection (one document per track).</summary>
[BsonIgnoreExtraElements]
public sealed class TrackLoudness
{
    public string _id { get; set; } = "";
    public string? AlbumId { get; set; }
    /// <summary>Integrated loudness (LUFS); null when the song is silent or couldn't be read.</summary>
    public double? Lufs { get; set; }
    /// <summary>Highest sample, linear (1.0 = full scale).</summary>
    public double Peak { get; set; }
    public double Seconds { get; set; }
    /// <summary>Block loudness histogram, sparse [bin, count, ...]: albums add these up.</summary>
    public int[]? Histogram { get; set; }
    /// <summary>The track's LastModified when it was measured: a newer file is measured again.</summary>
    public DateTime FileModified { get; set; }
    public int Version { get; set; }
    public DateTime MeasuredUtc { get; set; }
    public string? Error { get; set; }
}

/// <summary>An album's loudness, worked out from its songs' histograms as if it were one long file.</summary>
[BsonIgnoreExtraElements]
public sealed class AlbumLoudness
{
    public string _id { get; set; } = "";
    public double? Lufs { get; set; }
    public double Peak { get; set; }
    public int Measured { get; set; }
    public int Tracks { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

internal sealed class LoudnessConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>Measure the whole library in the background, not only the songs clients ask about.</summary>
    public bool Background { get; set; } = true;
    public int Workers { get; set; } = 1;
}

/// <summary>What a client gets for one track.</summary>
public sealed record LoudnessInfo(string Id, double? Lufs, double Peak, double? AlbumLufs, double? AlbumPeak, bool AlbumComplete,
    double? TrackGain, double? AlbumGain);

public sealed record LoudnessStatus(bool Enabled, bool Background, int Workers, long Measured, long Tracks, int Queued, int Running, string? Current);

/// <summary>
/// Volume leveling, server side: measures each song's loudness once (BS.1770, see <see cref="LoudnessMeter"/>) and
/// hands clients the numbers; clients turn them into a volume change for the target level the listener picked. The
/// audio itself is never changed, so originals, downloads and gapless joins are untouched.
///
/// Songs a client asks about jump the queue; the rest of the library is measured slowly in the background.
/// </summary>
public sealed class LoudnessService
{
    public static LoudnessService Instance { get; } = new();
    /// <summary>Bump when measurements change meaning, so everything is measured again.</summary>
    public const int Version = 1;
    /// <summary>ReplayGain 2's reference level: TrackGain/AlbumGain are what it takes to get a song here.</summary>
    public const double Reference = -18;
    public const int MaxIds = 500;
    private const string ConfigFile = "Loudness";

    private readonly object gate = new();
    private readonly LinkedList<string> urgent = new();
    private readonly LinkedList<string> background = new();
    private readonly HashSet<string> queued = [];
    private readonly SemaphoreSlim signal = new(0);
    private LoudnessConfig config = new();
    private int running;
    private string? current;
    private DateTime lastSweep = DateTime.MinValue;

    private LoudnessService() { }

    private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");
    private static IMongoCollection<TrackLoudness> TrackCol => Db.GetCollection<TrackLoudness>("Loudness");
    private static IMongoCollection<AlbumLoudness> AlbumCol => Db.GetCollection<AlbumLoudness>("AlbumLoudness");
    private static IMongoCollection<Track> Tracks => Db.GetCollection<Track>("Tracks");

    // ── Settings ─────────────────────────────────────────────────────────────

    public void LoadConfig()
    {
        lock (gate)
        {
            LoudnessConfig? loaded = null;
            try { loaded = Storage.LoadConfigFile<LoudnessConfig>(ConfigFile, null, out _); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Loudness settings could not be read; using defaults."); }
            config = loaded ?? new LoudnessConfig();
            config.Workers = Math.Clamp(config.Workers, 1, 8);
            if (loaded == null) Storage.SaveConfigFile(ConfigFile, config, null);
        }
    }

    public bool Enabled { get { lock (gate) return config.Enabled; } }

    public void Configure(bool? enabled, bool? backgroundOn, int? workers)
    {
        if (workers is < 1 or > 8) throw new ArgumentException("Workers must be 1–8.");
        lock (gate)
        {
            if (enabled.HasValue) config.Enabled = enabled.Value;
            if (backgroundOn.HasValue) config.Background = backgroundOn.Value;
            if (workers.HasValue) config.Workers = workers.Value;
            Storage.SaveConfigFile(ConfigFile, config, null);
            if (!config.Background) { foreach (var id in background) queued.Remove(id); background.Clear(); }
            else lastSweep = DateTime.MinValue;
        }
        signal.Release();
    }

    public LoudnessStatus GetStatus()
    {
        long measured = 0, tracks = 0;
        try
        {
            measured = TrackCol.CountDocuments(Builders<TrackLoudness>.Filter.Eq(x => x.Version, Version));
            tracks = Tracks.EstimatedDocumentCount();
        }
        catch (Exception) { }
        lock (gate) return new LoudnessStatus(config.Enabled, config.Background, config.Workers, measured, tracks, queued.Count, running, current);
    }

    /// <summary>Forgets every measurement (they're made again).</summary>
    public void Reset()
    {
        TrackCol.DeleteMany(FilterDefinition<TrackLoudness>.Empty);
        AlbumCol.DeleteMany(FilterDefinition<AlbumLoudness>.Empty);
        lock (gate) lastSweep = DateTime.MinValue;
        signal.Release();
    }

    // ── Lookups ──────────────────────────────────────────────────────────────

    /// <summary>
    /// What's known for these tracks, in the order asked. Songs not measured yet (or changed since) are queued ahead of
    /// the background work, and so are the rest of their albums, so album leveling has its numbers soon after.
    /// </summary>
    public (List<LoudnessInfo> Known, List<string> Pending) Lookup(IReadOnlyList<string> ids)
    {
        var tracks = Tracks.Find(Builders<Track>.Filter.In(x => x._id, ids))
            .Project<Track>(Builders<Track>.Projection.Include(x => x._id).Include(x => x.Album).Include(x => x.LastModified))
            .ToList().ToDictionary(t => t._id);
        var measured = TrackCol.Find(Builders<TrackLoudness>.Filter.In(x => x._id, ids)).ToList().ToDictionary(t => t._id);
        var albumIds = tracks.Values.Select(t => t.Album?._id).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
        var albums = AlbumCol.Find(Builders<AlbumLoudness>.Filter.In(x => x._id, albumIds)).ToList().ToDictionary(a => a._id);

        var known = new List<LoudnessInfo>();
        var pending = new List<string>();
        var incompleteAlbums = new HashSet<string>();
        foreach (var id in ids.Distinct())
        {
            if (!tracks.TryGetValue(id, out var t)) continue;
            measured.TryGetValue(id, out var m);
            if (m == null || Stale(m, t)) pending.Add(id);
            string? albumId = t.Album?._id;
            AlbumLoudness? a = albumId != null && albums.TryGetValue(albumId, out var found) ? found : null;
            if (albumId != null && (a == null || a.Measured < a.Tracks)) incompleteAlbums.Add(albumId);
            if (m == null || m.Error != null && m.Lufs == null) continue;
            known.Add(new LoudnessInfo(id, m.Lufs, m.Peak, a?.Lufs, a?.Peak, a != null && a.Measured >= a.Tracks,
                m.Lufs is double l ? Math.Round(Reference - l, 2) : null,
                a?.Lufs is double al ? Math.Round(Reference - al, 2) : null));
        }

        if (pending.Count > 0 || incompleteAlbums.Count > 0)
        {
            // The rest of those albums: after the songs asked for.
            var siblings = incompleteAlbums.Count == 0 ? [] : Tracks.Find(Builders<Track>.Filter.In("Album._id", incompleteAlbums))
                .Project<Track>(Builders<Track>.Projection.Include(x => x._id).Include(x => x.LastModified)).Limit(2000).ToList();
            var siblingIds = siblings.Select(s => s._id).Where(s => !measured.ContainsKey(s)).ToList();
            if (siblingIds.Count > 0)
            {
                var have = TrackCol.Find(Builders<TrackLoudness>.Filter.In(x => x._id, siblingIds))
                    .Project<TrackLoudness>(Builders<TrackLoudness>.Projection.Include(x => x._id).Include(x => x.FileModified).Include(x => x.Version))
                    .ToList().ToDictionary(x => x._id);
                siblingIds = siblings.Where(s => !have.TryGetValue(s._id, out var h) || Stale(h, s)).Select(s => s._id).ToList();
            }
            Enqueue(pending, true);
            Enqueue(siblingIds, true);
        }
        return (known, pending);
    }

    private static bool Stale(TrackLoudness m, Track t) => m.Version != Version || t.LastModified > m.FileModified.AddSeconds(1);

    private void Enqueue(IEnumerable<string> ids, bool first)
    {
        int added = 0;
        lock (gate)
        {
            if (!config.Enabled) return;
            foreach (var id in ids)
            {
                if (first)
                {
                    if (queued.Contains(id))
                    {
                        // Already waiting in the background lane: move it up.
                        if (background.Remove(id)) { urgent.AddLast(id); added++; }
                        continue;
                    }
                    queued.Add(id); urgent.AddLast(id); added++;
                }
                else if (queued.Add(id)) { background.AddLast(id); added++; }
            }
        }
        if (added > 0) signal.Release(Math.Min(added, 8));
    }

    // ── Workers ──────────────────────────────────────────────────────────────

    /// <summary>Runs for the life of the server: measures queued songs, and every so often looks for unmeasured ones.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stopping); } catch (OperationCanceledException) { return; }
        var workers = new List<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                int want;
                lock (gate) want = config.Enabled ? config.Workers : 0;
                workers.RemoveAll(w => w.IsCompleted);
                while (workers.Count < want) workers.Add(Task.Run(() => Worker(stopping), stopping));
                if (ShouldSweep()) _ = Task.Run(() => Sweep(stopping), stopping);
                try { await Task.Delay(TimeSpan.FromSeconds(30), stopping); } catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            signal.Release(64);
            try { await Task.WhenAll(workers); } catch { }
        }
    }

    private bool ShouldSweep()
    {
        if (!ServerAdministration.Instance.GetStatus().DatabaseConnected || MelonScanner.Scanning) return false;
        lock (gate)
        {
            if (!config.Enabled || !config.Background || background.Count > 0) return false;
            if (DateTime.UtcNow - lastSweep < TimeSpan.FromMinutes(30)) return false;
            lastSweep = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>Queues every track with no measurement, or one older than its file.</summary>
    private void Sweep(CancellationToken stopping)
    {
        try
        {
            var have = TrackCol.Find(FilterDefinition<TrackLoudness>.Empty)
                .Project<TrackLoudness>(Builders<TrackLoudness>.Projection.Include(x => x._id).Include(x => x.FileModified).Include(x => x.Version))
                .ToEnumerable(stopping).ToDictionary(x => x._id);
            var todo = new List<string>();
            foreach (var t in Tracks.Find(FilterDefinition<Track>.Empty)
                         .Project<Track>(Builders<Track>.Projection.Include(x => x._id).Include(x => x.LastModified)
                             ).ToEnumerable(stopping))
            {
                if (!have.TryGetValue(t._id, out var m) || Stale(m, t)) todo.Add(t._id);
            }
            if (todo.Count > 0) Serilog.Log.Information("Loudness: {Count} tracks to measure.", todo.Count);
            Enqueue(todo, false);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            Serilog.Log.Warning(ex, "Loudness sweep failed.");
        }
    }

    private async Task Worker(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try { await signal.WaitAsync(TimeSpan.FromSeconds(30), stopping); } catch (OperationCanceledException) { return; }
            while (!stopping.IsCancellationRequested)
            {
                string? id;
                bool isUrgent;
                lock (gate)
                {
                    if (!config.Enabled) break;
                    // Too many workers now (the setting went down): this one stops.
                    if (running >= config.Workers) break;
                    isUrgent = urgent.Count > 0;
                    // Background work waits while a scan is changing the library.
                    if (!isUrgent && (background.Count == 0 || MelonScanner.Scanning)) break;
                    var list = isUrgent ? urgent : background;
                    id = list.First!.Value;
                    list.RemoveFirst();
                    running++;
                    current = id;
                }
                try { Measure(id, stopping); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception ex) { Serilog.Log.Warning(ex, "Loudness: measuring {Track} failed.", id); }
                finally
                {
                    lock (gate) { running--; queued.Remove(id); if (current == id) current = null; }
                }
                // Background measuring is a guest: leave the CPU some room for playback and transcodes.
                if (!isUrgent) await Task.Delay(50, stopping).ContinueWith(_ => { });
            }
        }
    }

    private void Measure(string id, CancellationToken stopping)
    {
        var t = Tracks.Find(Builders<Track>.Filter.Eq(x => x._id, id))
            .Project<Track>(Builders<Track>.Projection.Include(x => x._id).Include(x => x.Path).Include(x => x.Album).Include(x => x.LastModified))
            .FirstOrDefault();
        if (t == null) { TrackCol.DeleteOne(x => x._id == id); return; }
        var doc = new TrackLoudness
        {
            _id = id, AlbumId = t.Album?._id, FileModified = t.LastModified, Version = Version, MeasuredUtc = DateTime.UtcNow,
        };
        try
        {
            if (string.IsNullOrEmpty(t.Path) || !File.Exists(t.Path)) throw new FileNotFoundException("The file is missing.");
            using var reader = AudioFiles.OpenVisualReader(t.Path);
            var meter = LoudnessMeter.Measure(reader, stopping);
            doc.Lufs = LoudnessMeter.Integrated(meter.Histogram);
            doc.Peak = Math.Round(meter.Peak, 6);
            doc.Seconds = Math.Round(meter.Frames / (double)meter.SampleRate, 2);
            doc.Histogram = meter.Sparse();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            doc.Error = ex.Message;
            Serilog.Log.Debug(ex, "Loudness: couldn't read {Track}.", id);
        }
        TrackCol.ReplaceOne(x => x._id == id, doc, new ReplaceOptions { IsUpsert = true });
        if (!string.IsNullOrEmpty(doc.AlbumId)) UpdateAlbum(doc.AlbumId);
    }

    /// <summary>Works out an album's loudness again from what's measured of it so far.</summary>
    private static void UpdateAlbum(string albumId)
    {
        var ids = Tracks.Find(Builders<Track>.Filter.Eq("Album._id", albumId))
            .Project<Track>(Builders<Track>.Projection.Include(x => x._id)).ToList().Select(x => x._id).ToList();
        var measured = TrackCol.Find(Builders<TrackLoudness>.Filter.In(x => x._id, ids) & Builders<TrackLoudness>.Filter.Eq(x => x.Version, Version)).ToList();
        var histogram = new long[LoudnessMeter.Bins];
        double peak = 0;
        foreach (var m in measured)
        {
            LoudnessMeter.AddSparse(histogram, m.Histogram);
            peak = Math.Max(peak, m.Peak);
        }
        var album = new AlbumLoudness
        {
            _id = albumId, Lufs = LoudnessMeter.Integrated(histogram), Peak = peak,
            Measured = measured.Count, Tracks = ids.Count, UpdatedUtc = DateTime.UtcNow,
        };
        AlbumCol.ReplaceOne(x => x._id == albumId, album, new ReplaceOptions { IsUpsert = true });
    }
}
