using System.Linq.Expressions;
using Melon.Interface;
using Melon.Models;
using MongoDB.Driver;
using Newtonsoft.Json;

namespace Melon.LocalClasses;

/// <summary>Saved artwork settings. Keys are stored by provider id so plugin settings survive reloads.</summary>
internal sealed class ArtworkConfig
{
    public bool FetchAfterScan { get; set; } = true;
    public List<string> Order { get; set; } = [];
    public Dictionary<string, bool> Enabled { get; set; } = [];
    /// <summary>JSON object of provider id → API key, encrypted at rest. Never empty: Storage cannot decrypt "".</summary>
    public string Keys { get; set; } = "{}";
    /// <summary>Set once banners fetched as 16:9 backgrounds have moved to the landscape slot.</summary>
    public bool BannersSplit { get; set; }
    /// <summary>Set once MusicBrainz IDs looked up under the old, looser name matching have been forgotten.</summary>
    public bool NameMatchesConfirmed { get; set; }
}

/// <summary>Registry of artwork providers and the background job that fills in missing artist and album artwork.</summary>
public sealed class ArtworkService : IArtworkProviderRegistry
{
    public static ArtworkService Instance { get; } = new();
    private const string ConfigFile = "ArtworkProviders";
    private static readonly TimeSpan RetryAfter = TimeSpan.FromDays(30);
    private const long MaxImageBytes = 15 * 1024 * 1024;
    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // MusicBrainz rejects (503) agents that do not follow its "Name/version ( contact )" format.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MelonMediaServer/{StateManager.Version ?? "1.0"} ( https://github.com/EpsiRho/MelonMediaServer )");
        return http;
    });
    internal static HttpClient Http => SharedHttp.Value;

    private readonly object gate = new();
    private readonly List<IArtworkProvider> providers = [];
    private readonly HashSet<string> builtIn = [];
    private ArtworkConfig config = new();
    private Dictionary<string, string> keys = [];
    private CancellationTokenSource? fetch;
    private Task fetchTask = Task.CompletedTask;
    private int processed, total, updated;
    private string? lastResult;

    private ArtworkService()
    {
        // Registration order is the default priority: fanart.tv wins once it has a key; TheAudioDB and Deezer work out of the box.
        foreach (var provider in new IArtworkProvider[] { new FanartTvProvider(), new TheAudioDbProvider(), new DeezerProvider() })
        {
            Register(provider);
            builtIn.Add(provider.Id);
        }
    }

    public event Action<string>? Changed;
    private void Publish(string message) => Changed?.Invoke(message);

    // ── Settings ─────────────────────────────────────────────────────────────

    public void LoadConfig()
    {
        lock (gate)
        {
            ArtworkConfig? loaded = null;
            try { loaded = Storage.LoadConfigFile<ArtworkConfig>(ConfigFile, ["Keys"], out _); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Artwork provider settings could not be read; using defaults."); }
            config = loaded ?? new ArtworkConfig();
            config.Order ??= [];
            config.Enabled ??= [];
            try { keys = JsonConvert.DeserializeObject<Dictionary<string, string>>(config.Keys ?? "{}") ?? []; }
            catch (JsonException) { keys = []; }
            if (loaded == null) Save();
        }
    }

    private void Save()
    {
        config.Keys = JsonConvert.SerializeObject(keys);
        Storage.SaveConfigFile(ConfigFile, new ArtworkConfig
        {
            FetchAfterScan = config.FetchAfterScan, Order = [.. config.Order],
            Enabled = new(config.Enabled), Keys = config.Keys, BannersSplit = config.BannersSplit,
            NameMatchesConfirmed = config.NameMatchesConfirmed
        }, ["Keys"]);
    }

    private void Change(Action change, string message)
    {
        lock (gate)
        {
            var before = JsonConvert.SerializeObject(config);
            var beforeKeys = new Dictionary<string, string>(keys);
            change();
            try { Save(); }
            catch
            {
                config = JsonConvert.DeserializeObject<ArtworkConfig>(before)!;
                keys = beforeKeys;
                throw;
            }
        }
        Publish(message);
    }

    private string Known(string id)
    {
        id = (id ?? "").Trim().ToLowerInvariant();
        lock (gate)
            if (providers.Any(p => p.Id == id) || KnownIds().Contains(id)) return id;
        throw new ArgumentException("Unknown artwork provider.");
    }

    private HashSet<string> KnownIds() => [.. providers.Select(p => p.Id), .. config.Order, .. config.Enabled.Keys, .. keys.Keys];

    private bool HasKey(string id) => keys.TryGetValue(id, out var key) && key.Length > 0;

    private bool IsEnabled(IArtworkProvider provider) =>
        (config.Enabled.TryGetValue(provider.Id, out var on) ? on : provider.EnabledByDefault) &&
        (!provider.RequiresApiKey || HasKey(provider.Id));

    private List<string> OrderedIds()
    {
        var order = config.Order.Where(KnownIds().Contains).ToList();
        foreach (var provider in providers) if (!order.Contains(provider.Id)) order.Add(provider.Id);
        return order;
    }

    public IReadOnlyList<IArtworkProvider> Providers
    {
        get
        {
            lock (gate)
            {
                var order = OrderedIds();
                return providers.OrderBy(p => order.IndexOf(p.Id)).ToArray();
            }
        }
    }

    public ArtworkStatus GetStatus()
    {
        lock (gate)
        {
            var order = OrderedIds();
            var rows = order.Select((id, index) =>
            {
                var provider = providers.Find(p => p.Id == id);
                if (provider == null)
                    return new ArtworkProviderInfo(id, id, "Provided by a plugin that is not loaded.", [],
                        config.Enabled.GetValueOrDefault(id), index, false, HasKey(id), null, false, false, HasKey(id));
                return new ArtworkProviderInfo(provider.Id, provider.Name, provider.Description,
                    provider.Kinds.Select(k => k.ToString()).ToArray(), IsEnabled(provider), index, provider.RequiresApiKey,
                    HasKey(id), provider.ApiKeyUrl, builtIn.Contains(id), true, provider.AcceptsApiKey || provider.RequiresApiKey);
            }).ToArray();
            return new(config.FetchAfterScan, !fetchTask.IsCompleted, processed, total, updated, lastResult, rows);
        }
    }

    public void SetEnabled(string id, bool enabled)
    {
        id = Known(id);
        lock (gate)
        {
            var provider = providers.Find(p => p.Id == id);
            if (enabled && provider?.RequiresApiKey == true && !HasKey(id))
                throw new ArgumentException($"Add an API key for {provider.Name} first.");
        }
        Change(() => config.Enabled[id] = enabled, "Artwork provider settings changed.");
    }

    public void SetOrder(string[] ids)
    {
        var wanted = ids.Select(Known).Distinct().ToList();
        Change(() => config.Order = [.. wanted, .. OrderedIds().Where(id => !wanted.Contains(id))], "Artwork provider order changed.");
    }

    public void SetKey(string id, string apiKey)
    {
        id = Known(id);
        apiKey = (apiKey ?? "").Trim();
        Change(() =>
        {
            // Without its key a provider goes back to its default: off if it needs one, on if it works without.
            if (apiKey.Length == 0) { keys.Remove(id); config.Enabled.Remove(id); }
            else { keys[id] = apiKey; config.Enabled[id] = true; } // Entering a key is the admin opting in.
        }, "Artwork provider key changed.");
    }

    public void SetFetchAfterScan(bool enabled) => Change(() => config.FetchAfterScan = enabled, "Artwork settings changed.");

    public bool FetchAfterScan { get { lock (gate) return config.FetchAfterScan; } }

    // ── Registry ─────────────────────────────────────────────────────────────

    public void Register(IArtworkProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var id = provider.Id?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id) || id != provider.Id)
            throw new ArgumentException("Artwork provider ids must be non-empty, trimmed and lowercase.");
        lock (gate)
        {
            if (providers.Any(p => p.Id == id)) throw new InvalidOperationException($"An artwork provider named '{id}' is already registered.");
            providers.Add(provider);
        }
        Publish("Artwork providers changed.");
    }

    public bool Unregister(string id)
    {
        bool removed;
        lock (gate)
        {
            if (builtIn.Contains(id)) throw new InvalidOperationException("Built-in artwork providers cannot be removed; disable them instead.");
            removed = providers.RemoveAll(p => p.Id == id) > 0;
        }
        if (removed) Publish("Artwork providers changed.");
        return removed;
    }

    /// <summary>Drops providers whose code lives in an unloading plugin, in case the plugin did not unregister them.</summary>
    internal void UnregisterAssembly(System.Reflection.Assembly assembly)
    {
        string[] stale;
        lock (gate) stale = providers.Where(p => p.GetType().Assembly == assembly && !builtIn.Contains(p.Id)).Select(p => p.Id).ToArray();
        foreach (var id in stale) Unregister(id);
    }

    private (IArtworkProvider Provider, ArtworkProviderContext Context)[] Active()
    {
        lock (gate)
        {
            var order = OrderedIds();
            return providers.Where(IsEnabled).OrderBy(p => order.IndexOf(p.Id))
                .Select(p => (p, new ArtworkProviderContext { Http = Http, ApiKey = keys.GetValueOrDefault(p.Id) })).ToArray();
        }
    }

    // ── Fetching ─────────────────────────────────────────────────────────────

    public bool IsFetching { get { lock (gate) return !fetchTask.IsCompleted; } }

    /// <summary>Starts a background fetch. Never runs alongside a library scan, which rewrites artist and album documents.</summary>
    public bool StartFetch(bool force)
    {
        var active = Active();
        if (active.Length == 0) throw new InvalidOperationException("No artwork providers are enabled.");
        lock (gate)
        {
            if (!fetchTask.IsCompleted || MelonScanner.Scanning) return false;
            fetch?.Dispose();
            fetch = new CancellationTokenSource();
            var token = fetch.Token;
            processed = total = updated = 0;
            lastResult = null;
            fetchTask = Task.Run(() => RunAsync(active, force, token));
        }
        Publish("Artwork fetch started.");
        return true;
    }

    /// <summary>Stops a running fetch and waits for its current artist or album to finish.</summary>
    public void CancelAndWait()
    {
        Task running;
        lock (gate) { fetch?.Cancel(); running = fetchTask; }
        try { running.Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
    }

    private async Task RunAsync((IArtworkProvider Provider, ArtworkProviderContext Context)[] active, bool force, CancellationToken token)
    {
        string result;
        try
        {
            result = await FetchAll(active, force, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { result = "Artwork fetch stopped."; }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Artwork fetch failed");
            result = "Artwork fetch failed. Check the server logs.";
        }
        lock (gate) lastResult = result;
        Publish(result);
    }

    /// <summary>Where one kind of artist art lives on the artist document and on disk.</summary>
    private sealed record Slot(ArtworkKind Kind, Expression<Func<Artist, int>> Count, Expression<Func<Artist, List<string>>> Paths,
        Expression<Func<Artist, int>> Selected, string Folder);

    private static readonly Slot[] ArtistSlots =
    [
        new(ArtworkKind.ArtistPicture, a => a.ArtistPfpArtCount, a => a.ArtistPfpPaths, a => a.ArtistPfpDefault, "ArtistPfps"),
        new(ArtworkKind.ArtistLogo, a => a.ArtistLogoArtCount, a => a.ArtistLogoPaths, a => a.ArtistLogoDefault, "ArtistLogos"),
        new(ArtworkKind.ArtistBanner, a => a.ArtistBannerArtCount, a => a.ArtistBannerPaths, a => a.ArtistBannerArtDefault, "ArtistBanners"),
        new(ArtworkKind.ArtistLandscape, a => a.ArtistLandscapeArtCount, a => a.ArtistLandscapePaths, a => a.ArtistLandscapeDefault, "ArtistLandscapes"),
    ];

    /// <summary>No art of this kind yet. Documents from before a kind existed have no count at all.</summary>
    private static FilterDefinition<Artist> Empty(Slot slot) =>
        Builders<Artist>.Filter.Eq(slot.Count, 0) | Builders<Artist>.Filter.Exists(new ExpressionFieldDefinition<Artist, int>(slot.Count), false);

    private async Task<string> FetchAll((IArtworkProvider Provider, ArtworkProviderContext Context)[] active, bool force, CancellationToken token)
    {
        var database = StateManager.DbClient.GetDatabase("Melon");
        var artists = database.GetCollection<Artist>("Artists");
        var albums = database.GetCollection<Album>("Albums");
        var tracks = database.GetCollection<Track>("Tracks");
        SplitBanners(artists);
        ForgetLookedUpIds(artists);

        var kinds = active.SelectMany(a => a.Provider.Kinds).ToHashSet();
        var slots = ArtistSlots.Where(s => kinds.Contains(s.Kind)).ToArray();
        var artistQueue = slots.Length == 0 ? [] : FindArtists(artists, slots, force);
        var albumQueue = kinds.Contains(ArtworkKind.AlbumCover) ? FindAlbums(albums, force) : [];
        lock (gate) total = artistQueue.Count + albumQueue.Count;
        if (total == 0) return slots.Length == 0 && !kinds.Contains(ArtworkKind.AlbumCover)
            ? "The enabled providers cannot supply artwork." : "No artists or albums need artwork.";

        var rejected = new HashSet<string>();
        var notes = new List<string>();
        int artistsUpdated = 0, albumsUpdated = 0;
        var checkedKinds = slots.Select(s => s.Kind.ToString()).ToList();
        var f = Builders<Artist>.Filter;

        foreach (var artist in artistQueue)
        {
            token.ThrowIfCancellationRequested();
            var needed = slots.Where(s => s.Count.Compile()(artist) == 0).Select(s => s.Kind).ToHashSet();
            var library = albums.Find(Builders<Album>.Filter.ElemMatch(a => a.AlbumArtists, l => l.Name == artist.Name))
                .Project(a => new { a.Name, a.AlbumArtists, a.MusicBrainzArtistIds }).Limit(50).ToList();
            var albumNames = library.Select(a => a.Name).Distinct().Take(25).ToList();
            // An ID from the tags beats one looked up by name: only albums where this artist is the sole album artist count.
            var tagged = library.Where(a => a.AlbumArtists?.Count == 1 && a.MusicBrainzArtistIds?.Count == 1)
                .Select(a => a.MusicBrainzArtistIds![0]).GroupBy(id => id).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
            var mbid = tagged ?? artist.MusicBrainzArtistId;
            if (string.IsNullOrEmpty(mbid) && albumNames.Count == 0)
            {
                // No ID and no albums of their own (only on other artists' tracks): a match by name couldn't be
                // checked against anything, and a common name would pick up someone else's art. Leave them alone.
                artists.UpdateOne(f.Eq(a => a._id, artist._id), Builders<Artist>.Update
                    .Set(a => a.ArtworkCheckedUtc, DateTime.UtcNow).Set(a => a.ArtworkCheckedKinds, checkedKinds),
                    cancellationToken: CancellationToken.None);
                lock (gate) processed++;
                continue;
            }
            if (mbid == null)
            {
                try { mbid = await MusicBrainz.FindArtistIdAsync(Http, artist.Name, albumNames, token) ?? ""; }
                catch (HttpRequestException ex) { Serilog.Log.Warning(ex, "MusicBrainz lookup failed for {Artist}", artist.Name); }
            }
            var query = new ArtworkQuery(artist.Name, string.IsNullOrEmpty(mbid) ? null : mbid, albumNames);
            bool changed = false;
            foreach (var (provider, context) in active)
            {
                if (needed.Count == 0) break;
                if (rejected.Contains(provider.Id) || !needed.Overlaps(provider.Kinds)) continue;
                if (provider.RequiresMusicBrainzId && query.MusicBrainzArtistId == null) continue;
                var found = await Ask(provider, () => provider.FindArtistArtworkAsync(query, context, token), artist.Name, rejected, notes, token);
                foreach (var kind in needed.ToArray())
                    foreach (var candidate in found.Where(c => c.Kind == kind))
                        if (await TrySaveArtist(artists, artist._id, ArtistSlots.First(s => s.Kind == kind), candidate, token))
                        { needed.Remove(kind); changed = true; break; }
            }
            artists.UpdateOne(f.Eq(a => a._id, artist._id), Builders<Artist>.Update
                .Set(a => a.ArtworkCheckedUtc, DateTime.UtcNow).Set(a => a.ArtworkCheckedKinds, checkedKinds)
                .Set(a => a.MusicBrainzArtistId, mbid), cancellationToken: CancellationToken.None);
            if (changed) artistsUpdated++;
            lock (gate) { processed++; if (changed) updated++; } // Progress is read through GetStatus; no message per item.
        }

        var albumProviders = active.Where(a => a.Provider.Kinds.Contains(ArtworkKind.AlbumCover)).ToArray();
        foreach (var album in albumQueue)
        {
            token.ThrowIfCancellationRequested();
            bool changed = false;
            var update = Builders<Album>.Update.Set(a => a.ArtworkCheckedUtc, DateTime.UtcNow);
            if (!HasOwnCover(tracks, album))
            {
                var names = (album.AlbumArtists ?? []).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
                var artistId = album.MusicBrainzArtistIds?.FirstOrDefault();
                if (artistId == null && names.Count > 0)
                    artistId = artists.Find(f.Eq(a => a.Name, names[0])).Project(a => a.MusicBrainzArtistId).FirstOrDefault() is { Length: > 0 } known ? known : null;
                var group = album.MusicBrainzReleaseGroupId;
                if (group == null && names.Count > 0 && albumProviders.Any(a => a.Provider.RequiresMusicBrainzId && !rejected.Contains(a.Provider.Id)))
                {
                    try
                    {
                        group = await MusicBrainz.FindReleaseGroupIdAsync(Http, album.Name, names[0], artistId, token) ?? "";
                        update = update.Set(a => a.MusicBrainzReleaseGroupId, group);
                    }
                    catch (HttpRequestException ex) { Serilog.Log.Warning(ex, "MusicBrainz lookup failed for {Album}", album.Name); }
                }
                var query = new AlbumArtworkQuery(album.Name, names, string.IsNullOrEmpty(group) ? null : group, album.MusicBrainzReleaseId,
                    artistId, album.ReleaseDate.Year > 1 ? album.ReleaseDate.Year : null);
                foreach (var (provider, context) in albumProviders)
                {
                    if (changed) break;
                    if (rejected.Contains(provider.Id) || (provider.RequiresMusicBrainzId && query.MusicBrainzReleaseGroupId == null)) continue;
                    var found = await Ask(provider, () => provider.FindAlbumArtworkAsync(query, context, token), album.Name, rejected, notes, token);
                    foreach (var candidate in found.Where(c => c.Kind == ArtworkKind.AlbumCover))
                        if (await TrySaveAlbum(albums, album._id, candidate, token)) { changed = true; break; }
                }
            }
            albums.UpdateOne(Builders<Album>.Filter.Eq(a => a._id, album._id), update, cancellationToken: CancellationToken.None);
            if (changed) albumsUpdated++;
            lock (gate) { processed++; if (changed) updated++; }
        }

        var summary = new List<string>();
        if (artistQueue.Count > 0) summary.Add($"{artistsUpdated:N0} of {artistQueue.Count:N0} artists");
        if (albumQueue.Count > 0) summary.Add($"{albumsUpdated:N0} of {albumQueue.Count:N0} albums");
        return string.Join(" ", notes.Prepend($"Artwork added for {string.Join(" and ", summary)}."));
    }

    /// <summary>Artists missing a kind of art the providers can supply, and not asked about it recently.</summary>
    private static List<Artist> FindArtists(IMongoCollection<Artist> artists, Slot[] slots, bool force)
    {
        var f = Builders<Artist>.Filter;
        var due = f.Eq(a => a.ArtworkCheckedUtc, null) | f.Lt(a => a.ArtworkCheckedUtc, DateTime.UtcNow - RetryAfter);
        var filter = f.Or(slots.Select(slot => force ? Empty(slot)
            // A kind added since the last check is looked for now, not after the retry delay.
            : Empty(slot) & (due | f.Not(f.AnyEq(a => a.ArtworkCheckedKinds, slot.Kind.ToString())))));
        var projection = Builders<Artist>.Projection.Include(a => a._id).Include(a => a.Name).Include(a => a.MusicBrainzArtistId)
            .Include(a => a.ArtistPfpArtCount).Include(a => a.ArtistBannerArtCount).Include(a => a.ArtistLogoArtCount).Include(a => a.ArtistLandscapeArtCount);
        return artists.Find(filter).Project<Artist>(projection).ToList();
    }

    /// <summary>Albums with no uploaded or fetched cover, not asked about recently. Covers in their files are checked one by one.</summary>
    private static List<Album> FindAlbums(IMongoCollection<Album> albums, bool force)
    {
        var f = Builders<Album>.Filter;
        var filter = (f.Eq(a => a.AlbumArtCount, 0) | f.Exists(a => a.AlbumArtCount, false)) & f.Eq(a => a.FetchedArtPath, null);
        if (!force) filter &= f.Eq(a => a.ArtworkCheckedUtc, null) | f.Lt(a => a.ArtworkCheckedUtc, DateTime.UtcNow - RetryAfter);
        var projection = Builders<Album>.Projection.Include(a => a._id).Include(a => a.Name).Include(a => a.AlbumArtists)
            .Include(a => a.ReleaseDate).Include(a => a.MusicBrainzReleaseGroupId).Include(a => a.MusicBrainzReleaseId).Include(a => a.MusicBrainzArtistIds);
        return albums.Find(filter).Project<Album>(projection).ToList();
    }

    /// <summary>Whether the album already shows a cover: one embedded in a track, or an image in its folder.</summary>
    private static bool HasOwnCover(IMongoCollection<Track> tracks, Album album)
    {
        var mine = tracks.Find(Builders<Track>.Filter.Eq("Album._id", album._id))
            .Project(Builders<Track>.Projection.Include(t => t.Path).Include(t => t.TrackArtCount)).ToList()
            .Select(d => (Path: d.GetValue("Path", "").AsString, Art: d.GetValue("TrackArtCount", 0).ToInt32())).ToList();
        if (mine.Count == 0 || mine.Any(t => t.Art > 0)) return true; // No tracks: nothing would show the cover anyway.
        return mine.Select(t => Path.GetDirectoryName(t.Path)).Distinct().Any(dir => ArtImages.FolderCover(dir) != null);
    }

    /// <summary>Calls a provider, turning a rejected key into a note (and no more calls to it this run) and other failures into a log line.</summary>
    private static async Task<IReadOnlyList<ArtworkCandidate>> Ask(IArtworkProvider provider, Func<Task<IReadOnlyList<ArtworkCandidate>>> call,
        string subject, HashSet<string> rejected, List<string> notes, CancellationToken token)
    {
        try { return await call(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (UnauthorizedAccessException)
        {
            if (rejected.Add(provider.Id)) notes.Add($"{provider.Name} rejected its API key.");
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Artwork provider {Provider} failed for {Subject}", provider.Id, subject);
        }
        return [];
    }

    /// <summary>Whether an image's shape fits the kind it was offered as, so a square photo never lands in the banner slot.</summary>
    private static bool Fits(ArtworkKind kind, (int Width, int Height)? size)
    {
        if (size is not { Width: > 0, Height: > 0 } s) return kind is ArtworkKind.ArtistPicture or ArtworkKind.ArtistLogo;
        double ratio = (double)s.Width / s.Height;
        return kind switch
        {
            ArtworkKind.ArtistBanner => ratio >= 3,
            ArtworkKind.ArtistLandscape => ratio is >= 1.3 and <= 2.4,
            ArtworkKind.AlbumCover => ratio is >= 0.8 and <= 1.25 && Math.Min(s.Width, s.Height) >= 300,
            ArtworkKind.ArtistLogo => ratio >= 0.8,
            _ => Math.Min(s.Width, s.Height) >= 200,
        };
    }

    /// <summary>Downloads one candidate and attaches it, only if the artist still has no art of that kind.</summary>
    private static async Task<bool> TrySaveArtist(IMongoCollection<Artist> artists, string id, Slot slot, ArtworkCandidate candidate, CancellationToken token)
    {
        var image = await Download(candidate, token);
        if (image == null) return false;
        var folder = Path.Combine(StateManager.melonPath, slot.Folder);
        var name = $"{id}-0.{image.Value.Extension}";
        // Claim slot 0 atomically so an upload that lands meanwhile is never overwritten.
        var f = Builders<Artist>.Filter;
        var claimed = artists.UpdateOne(f.Eq(a => a._id, id) & Empty(slot), Builders<Artist>.Update.Set(slot.Count, 1));
        if (claimed.ModifiedCount == 0) return false;
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, name), image.Value.Bytes, CancellationToken.None);
            artists.UpdateOne(f.Eq(a => a._id, id), Builders<Artist>.Update.Set(slot.Paths, [name]).Set(slot.Selected, 0));
            return true;
        }
        catch
        {
            artists.UpdateOne(f.Eq(a => a._id, id) & f.Eq(slot.Count, 1), Builders<Artist>.Update.Set(slot.Count, 0));
            throw;
        }
    }

    /// <summary>Downloads one cover and attaches it as the album's fetched cover, only if it still has none.</summary>
    private static async Task<bool> TrySaveAlbum(IMongoCollection<Album> albums, string id, ArtworkCandidate candidate, CancellationToken token)
    {
        var image = await Download(candidate, token);
        if (image == null) return false;
        var name = $"{id}-fetched.{image.Value.Extension}";
        var folder = Path.Combine(StateManager.melonPath, "AlbumArts");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, name), image.Value.Bytes, CancellationToken.None);
        var f = Builders<Album>.Filter;
        var saved = albums.UpdateOne(f.Eq(a => a._id, id) & f.Eq(a => a.FetchedArtPath, null), Builders<Album>.Update.Set(a => a.FetchedArtPath, name));
        if (saved.ModifiedCount > 0) return true;
        File.Delete(Path.Combine(folder, name));
        return false;
    }

    private static async Task<(byte[] Bytes, string Extension)?> Download(ArtworkCandidate candidate, CancellationToken token)
    {
        var url = candidate.Url;
        if (url.Scheme != Uri.UriSchemeHttps) return null;
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + read > MaxImageBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            // Trust the bytes, not the provider's headers. The extension doubles as the MIME subtype on download.
            string? extension = bytes switch
            {
                [0xFF, 0xD8, 0xFF, ..] => "jpeg",
                [0x89, 0x50, 0x4E, 0x47, ..] => "png",
                [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
                _ => null
            };
            if (extension == null || !Fits(candidate.Kind, ArtImages.Size(bytes))) return null;
            return (bytes, extension);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            Serilog.Log.Warning(ex, "Artwork download failed: {Host}", url.Host);
            return null;
        }
    }

    /// <summary>
    /// "Banner" used to hold fanart.tv's 16:9 backgrounds; it now means the thin strip, and 16:9 art has its own
    /// landscape slot. Once, move every banner shaped like a background over, uploaded or fetched, unless the artist
    /// already has landscape art.
    /// </summary>
    private void SplitBanners(IMongoCollection<Artist> artists)
    {
        lock (gate) if (config.BannersSplit) return;
        var f = Builders<Artist>.Filter;
        var from = Path.Combine(StateManager.melonPath, "ArtistBanners");
        var to = Path.Combine(StateManager.melonPath, "ArtistLandscapes");
        int moved = 0;
        var withBanners = artists.Find(f.Gt(a => a.ArtistBannerArtCount, 0) & (f.Eq(a => a.ArtistLandscapeArtCount, 0) | f.Exists(a => a.ArtistLandscapeArtCount, false)))
            .Project<Artist>(Builders<Artist>.Projection.Include(a => a._id).Include(a => a.ArtistBannerPaths).Include(a => a.ArtistBannerArtDefault)).ToList();
        foreach (var artist in withBanners)
        {
            var paths = artist.ArtistBannerPaths ?? [];
            var wide = paths.Where(name =>
            {
                try
                {
                    var file = InFolder(from, name);
                    if (!File.Exists(file)) return false;
                    using var stream = File.OpenRead(file);
                    var head = new byte[64 * 1024];
                    int n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                    return ArtImages.Size(head.AsSpan(0, n)) is { Width: > 0, Height: > 0 } s && (double)s.Width / s.Height < 3;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
            }).ToList();
            if (wide.Count == 0) continue;
            Directory.CreateDirectory(to);
            foreach (var name in wide) File.Move(InFolder(from, name), InFolder(to, name), overwrite: true);
            var kept = paths.Except(wide).ToList();
            var selected = artist.ArtistBannerArtDefault < paths.Count ? paths[artist.ArtistBannerArtDefault] : null;
            artists.UpdateOne(f.Eq(a => a._id, artist._id), Builders<Artist>.Update
                .Set(a => a.ArtistLandscapePaths, wide).Set(a => a.ArtistLandscapeArtCount, wide.Count)
                .Set(a => a.ArtistLandscapeDefault, selected != null && wide.Contains(selected) ? wide.IndexOf(selected) : 0)
                .Set(a => a.ArtistBannerPaths, kept).Set(a => a.ArtistBannerArtCount, kept.Count)
                .Set(a => a.ArtistBannerArtDefault, selected != null && kept.Contains(selected) ? kept.IndexOf(selected) : 0));
            moved++;
        }
        if (moved > 0) Serilog.Log.Information("Moved 16:9 banners for {Count} artists to landscape art", moved);
        lock (gate) { config.BannersSplit = true; Save(); }
    }

    /// <summary>
    /// Artist IDs used to be accepted from MusicBrainz when only one artist had the name, without checking any albums.
    /// Once, forget every stored artist ID so each is looked up again under the stricter rule. IDs from tags aren't
    /// lost: they're read from the albums on every scan.
    /// </summary>
    private void ForgetLookedUpIds(IMongoCollection<Artist> artists)
    {
        lock (gate) if (config.NameMatchesConfirmed) return;
        var f = Builders<Artist>.Filter;
        var cleared = artists.UpdateMany(f.Ne(a => a.MusicBrainzArtistId, null), Builders<Artist>.Update.Unset(a => a.MusicBrainzArtistId));
        if (cleared.ModifiedCount > 0) Serilog.Log.Information("Forgot {Count} looked-up MusicBrainz artist IDs", cleared.ModifiedCount);
        lock (gate) { config.NameMatchesConfirmed = true; Save(); }
    }

    /// <summary>A stored file name inside its art folder; never a path that climbs out of it.</summary>
    private static string InFolder(string folder, string name) =>
        name.Length > 0 && Path.GetFileName(name) == name && name != ".." ? Path.Combine(folder, name) : throw new ArgumentException("Bad artwork file name.");

    /// <summary>Asks one provider about one artist without saving anything.</summary>
    public async Task<string> TestAsync(string id, string artistName)
    {
        id = Known(id);
        if (string.IsNullOrWhiteSpace(artistName)) throw new ArgumentException("Enter an artist name.");
        IArtworkProvider provider;
        ArtworkProviderContext context;
        lock (gate)
        {
            provider = providers.Find(p => p.Id == id) ?? throw new InvalidOperationException("That provider's plugin is not loaded.");
            if (provider.RequiresApiKey && !HasKey(id)) throw new ArgumentException($"Add an API key for {provider.Name} first.");
            context = new ArtworkProviderContext { Http = Http, ApiKey = keys.GetValueOrDefault(id) };
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            string? mbid = null;
            if (provider.RequiresMusicBrainzId)
            {
                mbid = await MusicBrainz.FindArtistIdAsync(Http, artistName.Trim(), [], timeout.Token);
                if (mbid == null) return $"MusicBrainz has no unambiguous match for \"{artistName.Trim()}\", which {provider.Name} needs.";
            }
            var found = await provider.FindArtistArtworkAsync(new ArtworkQuery(artistName.Trim(), mbid, []), context, timeout.Token);
            if (found.Count == 0) return $"{provider.Name} is working but has no artwork for \"{artistName.Trim()}\".";
            var kinds = found.Select(c => c.Kind).Distinct().Select(k => k switch
            {
                ArtworkKind.ArtistPicture => "a picture",
                ArtworkKind.ArtistLogo => "a logo",
                ArtworkKind.ArtistBanner => "a banner",
                ArtworkKind.ArtistLandscape => "a background",
                _ => "an album cover"
            }).ToList();
            var list = kinds.Count == 1 ? kinds[0] : string.Join(", ", kinds.SkipLast(1)) + " and " + kinds[^1];
            return $"{provider.Name} is working: found {list} for \"{artistName.Trim()}\".";
        }
        catch (UnauthorizedAccessException) { throw new ArgumentException($"{provider.Name} rejected the API key."); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Serilog.Log.Warning(ex, "Artwork provider test failed for {Provider}", id);
            throw new InvalidOperationException($"{provider.Name} could not be reached.");
        }
    }
}
