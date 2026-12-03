using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Melon.Interface;

namespace Melon.LocalClasses;

/// <summary>Spaces out requests to one web service.</summary>
internal sealed class Throttle(TimeSpan spacing)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTime next = DateTime.MinValue;

    public async Task WaitAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var wait = next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            next = DateTime.UtcNow + spacing;
        }
        finally { gate.Release(); }
    }
}

internal static class ArtistNames
{
    /// <summary>Compares names ignoring case, accents, punctuation and a leading "The".</summary>
    public static bool Same(string? a, string? b) => a != null && b != null && Key(a) == Key(b) && Key(a).Length > 0;

    public static string Key(string name)
    {
        var text = name.Trim();
        if (text.StartsWith("the ", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Replace("&", "and").Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }

    /// <summary>Whether any of their album titles is one of ours, edition notes aside ("Adventure (Deluxe)" is "Adventure").</summary>
    public static bool SharesAlbum(IEnumerable<string> theirs, IReadOnlyList<string> ours)
    {
        var keys = ours.SelectMany(t => new[] { Key(t), Key(AlbumTitles.Clean(t)) }).Where(k => k.Length > 0).ToHashSet();
        return theirs.Any(title => keys.Contains(Key(title)) || keys.Contains(Key(AlbumTitles.Clean(title))));
    }
}

internal static class AlbumTitles
{
    private static readonly System.Text.RegularExpressions.Regex Edition = new(
        @"\s*([\(\[][^\)\]]*(edition|deluxe|remaster|expanded|anniversary|bonus|version|special|reissue)[^\)\]]*[\)\]]|-\s*(single|ep)\s*$)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Compares album titles like artist names, ignoring edition notes ("(Deluxe Edition)", "[Remastered 2021]",
    /// "- Single").</summary>
    public static bool Same(string? a, string? b) => a != null && b != null &&
        (ArtistNames.Same(a, b) || ArtistNames.Same(Clean(a), Clean(b)));

    /// <summary>The title without edition notes, for searching: services often list only the plain title.</summary>
    public static string Clean(string title) => Edition.Replace(title, "").Trim() is { Length: > 0 } plain ? plain : title;
}

/// <summary>Resolves MusicBrainz artist IDs for providers that need them. MusicBrainz allows one request per second.</summary>
internal static class MusicBrainz
{
    private static readonly Throttle Limit = new(TimeSpan.FromMilliseconds(1100));

    public static async Task<string?> FindArtistIdAsync(HttpClient http, string name, IReadOnlyList<string> albums, CancellationToken token)
    {
        var phrase = name.Replace("\\", "\\\\").Replace("\"", "\\\"");
        using var search = await Get(http, $"https://musicbrainz.org/ws/2/artist/?query={Uri.EscapeDataString($"artist:\"{phrase}\"")}&fmt=json&limit=10", token);
        if (search == null) return null;
        var exact = search.RootElement.GetProperty("artists").EnumerateArray()
            .Where(a => a.TryGetProperty("score", out var s) && s.GetInt32() >= 90 && ArtistNames.Same(a.GetProperty("name").GetString(), name))
            .Select(a => a.GetProperty("id").GetString()!).ToList();
        // No albums to check against (an admin's test lookup): only a name nobody else has will do.
        if (albums.Count == 0) return exact.Count == 1 ? exact[0] : null;
        // Otherwise the artist has to have one of the library's albums, even when the name looks unique: MusicBrainz
        // may only know a different artist by that name.
        foreach (var id in exact.Take(3))
        {
            using var groups = await Get(http, $"https://musicbrainz.org/ws/2/release-group?artist={id}&fmt=json&limit=100", token);
            if (groups != null && ArtistNames.SharesAlbum(groups.RootElement.GetProperty("release-groups").EnumerateArray()
                    .Select(g => g.GetProperty("title").GetString() ?? ""), albums))
                return id;
        }
        return null;
    }

    /// <summary>The release group for an album by name, only when one is a clear match for both title and artist.</summary>
    public static async Task<string?> FindReleaseGroupIdAsync(HttpClient http, string album, string artist, string? artistId, CancellationToken token)
    {
        static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var lucene = $"releasegroup:{Quote(AlbumTitles.Clean(album))} AND " + (artistId != null ? $"arid:{artistId}" : $"artist:{Quote(artist)}");
        using var search = await Get(http, $"https://musicbrainz.org/ws/2/release-group/?query={Uri.EscapeDataString(lucene)}&fmt=json&limit=10", token);
        if (search == null) return null;
        var matches = search.RootElement.GetProperty("release-groups").EnumerateArray()
            .Where(g => g.TryGetProperty("score", out var s) && s.GetInt32() >= 90 && AlbumTitles.Same(g.GetProperty("title").GetString(), album))
            .Where(g => artistId != null || (g.TryGetProperty("artist-credit", out var credit) && credit.EnumerateArray()
                .Any(c => ArtistNames.Same(c.TryGetProperty("name", out var n) ? n.GetString() : null, artist))))
            .Select(g => g.GetProperty("id").GetString()!).Distinct().ToList();
        return matches.Count == 1 ? matches[0] : null; // Two release groups with this title and artist: no guess.
    }

    private static async Task<JsonDocument?> Get(HttpClient http, string url, CancellationToken token)
    {
        await Limit.WaitAsync(token);
        var response = await http.GetAsync(url, token);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            // MusicBrainz sheds load with 503s; back off once before giving up on this artist.
            response.Dispose();
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            await Limit.WaitAsync(token);
            response = await http.GetAsync(url, token);
        }
        using var _ = response;
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }
}

/// <summary>Artist pictures and album covers from Deezer's public API. No key, enabled by default.</summary>
internal sealed class DeezerProvider : IArtworkProvider
{
    private static readonly Throttle Limit = new(TimeSpan.FromMilliseconds(150)); // Deezer allows 50 requests per 5 seconds.
    public string Id => "deezer";
    public string Name => "Deezer";
    public string Description => "Artist pictures and album covers from Deezer. No account needed.";
    public IReadOnlyCollection<ArtworkKind> Kinds { get; } = [ArtworkKind.ArtistPicture, ArtworkKind.AlbumCover];
    public bool EnabledByDefault => true;

    public async Task<IReadOnlyList<ArtworkCandidate>> FindArtistArtworkAsync(ArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        using var search = await Get(context.Http, $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(query.ArtistName)}&limit=10", token);
        var matches = search.RootElement.GetProperty("data").EnumerateArray()
            .Where(a => ArtistNames.Same(a.GetProperty("name").GetString(), query.ArtistName))
            .OrderByDescending(a => a.TryGetProperty("nb_fan", out var fans) ? fans.GetInt64() : 0)
            .Select(a => (Id: a.GetProperty("id").GetInt64(), Picture: a.TryGetProperty("picture_xl", out var p) ? p.GetString() : null))
            .ToList();
        var match = matches.Count == 1 ? matches[0] : default;
        if (query.AlbumNames.Count > 0)
        {
            // A name alone doesn't prove it's the same artist: pick the one whose albums overlap the library.
            match = default;
            foreach (var candidate in matches.Take(3))
            {
                using var albums = await Get(context.Http, $"https://api.deezer.com/artist/{candidate.Id}/albums?limit=100", token);
                if (ArtistNames.SharesAlbum(albums.RootElement.GetProperty("data").EnumerateArray()
                        .Select(a => a.GetProperty("title").GetString() ?? ""), query.AlbumNames)) { match = candidate; break; }
            }
        }
        // Deezer returns a placeholder silhouette with an empty image hash when it has no picture.
        if (match.Picture is not { Length: > 0 } url || url.Contains("/artist//", StringComparison.Ordinal)) return [];
        return [new ArtworkCandidate(new Uri(url), ArtworkKind.ArtistPicture, 1000, 1000)];
    }

    public async Task<IReadOnlyList<ArtworkCandidate>> FindAlbumArtworkAsync(AlbumArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        var artist = query.ArtistNames.FirstOrDefault();
        if (artist == null) return [];
        var q = $"artist:\"{artist.Replace("\"", "")}\" album:\"{AlbumTitles.Clean(query.AlbumName).Replace("\"", "")}\"";
        using var search = await Get(context.Http, $"https://api.deezer.com/search/album?q={Uri.EscapeDataString(q)}&limit=10", token);
        var covers = search.RootElement.GetProperty("data").EnumerateArray()
            .Where(a => AlbumTitles.Same(a.GetProperty("title").GetString(), query.AlbumName)
                        && a.TryGetProperty("artist", out var by) && ArtistNames.Same(by.GetProperty("name").GetString(), artist))
            .Select(a => a.TryGetProperty("cover_xl", out var c) ? c.GetString() : null)
            .Where(url => url is { Length: > 0 } && !url.Contains("/cover//", StringComparison.Ordinal))
            .ToList();
        // Deezer lists the main release first; a reissue under the same title comes after it.
        return covers.Take(1).Select(url => new ArtworkCandidate(new Uri(url!), ArtworkKind.AlbumCover, 1000, 1000)).ToList();
    }

    private static async Task<JsonDocument> Get(HttpClient http, string url, CancellationToken token)
    {
        await Limit.WaitAsync(token);
        var document = JsonDocument.Parse(await http.GetStringAsync(url, token));
        if (document.RootElement.TryGetProperty("error", out var error))
        {
            document.Dispose();
            throw new HttpRequestException("Deezer: " + (error.TryGetProperty("message", out var m) ? m.GetString() : "request failed"));
        }
        return document;
    }
}

/// <summary>Curated art from fanart.tv: pictures, backgrounds, banners, logos and album covers. Needs a free personal
/// API key and MusicBrainz IDs.</summary>
internal sealed class FanartTvProvider : IArtworkProvider
{
    private static readonly Throttle Limit = new(TimeSpan.FromMilliseconds(250));
    public string Id => "fanarttv";
    public string Name => "fanart.tv";
    public string Description => "Curated artist pictures, backgrounds, banners, logos and album covers. Needs a free personal API key.";
    public IReadOnlyCollection<ArtworkKind> Kinds { get; } =
        [ArtworkKind.ArtistPicture, ArtworkKind.ArtistBanner, ArtworkKind.ArtistLandscape, ArtworkKind.ArtistLogo, ArtworkKind.AlbumCover];
    public bool RequiresApiKey => true;
    public string? ApiKeyUrl => "https://fanart.tv/get-an-api-key/";
    public bool RequiresMusicBrainzId => true;

    public async Task<IReadOnlyList<ArtworkCandidate>> FindArtistArtworkAsync(ArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        if (query.MusicBrainzArtistId == null) return [];
        using var document = await Get(context, $"music/{Uri.EscapeDataString(query.MusicBrainzArtistId)}", token);
        if (document == null) return [];
        var root = document.RootElement;
        return [.. Images(root, "artistthumb", ArtworkKind.ArtistPicture, 1000, 1000),
                .. Images(root, "artistbackground", ArtworkKind.ArtistLandscape, 1920, 1080),
                .. Images(root, "musicbanner", ArtworkKind.ArtistBanner, 1000, 185),
                .. Images(root, "hdmusiclogo", ArtworkKind.ArtistLogo, 800, 310),
                .. Images(root, "musiclogo", ArtworkKind.ArtistLogo, 400, 155)];
    }

    public async Task<IReadOnlyList<ArtworkCandidate>> FindAlbumArtworkAsync(AlbumArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        if (query.MusicBrainzReleaseGroupId == null) return [];
        using var document = await Get(context, $"music/albums/{Uri.EscapeDataString(query.MusicBrainzReleaseGroupId)}", token);
        if (document == null || !document.RootElement.TryGetProperty("albums", out var albums) || albums.ValueKind != JsonValueKind.Object) return [];
        return albums.TryGetProperty(query.MusicBrainzReleaseGroupId, out var album)
            ? Images(album, "albumcover", ArtworkKind.AlbumCover, 1000, 1000).ToList()
            : [];
    }

    private static async Task<JsonDocument?> Get(ArtworkProviderContext context, string path, CancellationToken token)
    {
        if (string.IsNullOrEmpty(context.ApiKey)) return null;
        await Limit.WaitAsync(token);
        using var response = await context.Http.GetAsync($"https://webservice.fanart.tv/v3/{path}?api_key={Uri.EscapeDataString(context.ApiKey)}", token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new UnauthorizedAccessException();
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    private static IEnumerable<ArtworkCandidate> Images(JsonElement root, string property, ArtworkKind kind, int width, int height)
    {
        if (!root.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) return [];
        return list.EnumerateArray()
            .OrderByDescending(i => i.TryGetProperty("likes", out var l) && int.TryParse(l.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Select(i => i.TryGetProperty("url", out var u) && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => uri != null)
            // Older fanart.tv entries list http:// asset URLs; the same files are served over HTTPS.
            .Select(uri => uri!.Scheme == Uri.UriSchemeHttp ? new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri : uri)
            .Select(uri => new ArtworkCandidate(uri!, kind, width, height))
            .ToList();
    }
}

/// <summary>
/// TheAudioDB: logos, pictures, banners, backgrounds and album covers. Works out of the box on TheAudioDB's shared free
/// key (30 requests a minute); an admin's own key from a TheAudioDB supporter account raises that to 100.
/// </summary>
internal sealed class TheAudioDbProvider : IArtworkProvider
{
    private const string FreeKey = "123";
    private static readonly Throttle Free = new(TimeSpan.FromMilliseconds(2100));
    private static readonly Throttle Supporter = new(TimeSpan.FromMilliseconds(650));
    public string Id => "theaudiodb";
    public string Name => "TheAudioDB";
    public string Description => "Artist logos, pictures, banners, backgrounds and album covers. Works without a key; a supporter key makes it faster.";
    public IReadOnlyCollection<ArtworkKind> Kinds { get; } =
        [ArtworkKind.ArtistLogo, ArtworkKind.ArtistPicture, ArtworkKind.ArtistBanner, ArtworkKind.ArtistLandscape, ArtworkKind.AlbumCover];
    public bool AcceptsApiKey => true;
    public string? ApiKeyUrl => "https://www.theaudiodb.com/pricing";
    public bool EnabledByDefault => true;

    public async Task<IReadOnlyList<ArtworkCandidate>> FindArtistArtworkAsync(ArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        JsonDocument? document;
        JsonElement? artist;
        if (query.MusicBrainzArtistId != null)
        {
            document = await Get(context, $"artist-mb.php?i={Uri.EscapeDataString(query.MusicBrainzArtistId)}", token);
            artist = First(document, "artists");
        }
        else
        {
            document = await Get(context, $"search.php?s={Uri.EscapeDataString(query.ArtistName)}", token);
            artist = First(document, "artists");
            if (artist is { } found && !ArtistNames.Same(Text(found, "strArtist"), query.ArtistName)) artist = null;
            // Search gives one artist per name. With nothing else to go on, check it's the one whose albums are here.
            if (artist is { } named && query.AlbumNames.Count > 0)
            {
                using var albums = await Get(context, $"searchalbum.php?s={Uri.EscapeDataString(Text(named, "strArtist") ?? query.ArtistName)}", token);
                var titles = albums != null && albums.RootElement.TryGetProperty("album", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(a => Text(a, "strAlbum") ?? "").ToList() : [];
                // No album list proves nothing either.
                if (!titles.Any(t => query.AlbumNames.Any(a => AlbumTitles.Same(a, t)))) artist = null;
            }
        }
        using var _ = document;
        if (artist is not { } a) return [];
        // A different MusicBrainz artist under the same name is a different artist.
        if (Differs(Text(a, "strMusicBrainzID"), query.MusicBrainzArtistId)) return [];
        return [.. Image(a, "strArtistLogo", ArtworkKind.ArtistLogo, 400, 155),
                .. Image(a, "strArtistThumb", ArtworkKind.ArtistPicture, 1000, 1000),
                .. Image(a, "strArtistBanner", ArtworkKind.ArtistBanner, 1000, 185),
                .. Image(a, "strArtistFanart", ArtworkKind.ArtistLandscape, 1280, 720),
                .. Image(a, "strArtistFanart2", ArtworkKind.ArtistLandscape, 1280, 720),
                .. Image(a, "strArtistWideThumb", ArtworkKind.ArtistLandscape, 1000, 562)];
    }

    public async Task<IReadOnlyList<ArtworkCandidate>> FindAlbumArtworkAsync(AlbumArtworkQuery query, ArtworkProviderContext context, CancellationToken token)
    {
        var artist = query.ArtistNames.FirstOrDefault();
        JsonDocument? document = null;
        JsonElement? album = null;
        if (query.MusicBrainzReleaseGroupId != null)
        {
            document = await Get(context, $"album-mb.php?i={Uri.EscapeDataString(query.MusicBrainzReleaseGroupId)}", token);
            album = First(document, "album");
        }
        if (album == null && artist != null)
        {
            document?.Dispose();
            document = await Get(context, $"searchalbum.php?s={Uri.EscapeDataString(artist)}&a={Uri.EscapeDataString(AlbumTitles.Clean(query.AlbumName))}", token);
            if (document != null && document.RootElement.TryGetProperty("album", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var candidate in list.EnumerateArray())
                {
                    if (!AlbumTitles.Same(Text(candidate, "strAlbum"), query.AlbumName) || !ArtistNames.Same(Text(candidate, "strArtist"), artist)) continue;
                    // Matched by name: when both sides know the release group or artist, they have to agree.
                    if (Differs(Text(candidate, "strMusicBrainzID"), query.MusicBrainzReleaseGroupId)
                        || Differs(Text(candidate, "strMusicBrainzArtistID"), query.MusicBrainzArtistId)) continue;
                    album = candidate;
                    break;
                }
        }
        using var _ = document;
        if (album is not { } found) return [];
        return [.. Image(found, "strAlbumThumbHQ", ArtworkKind.AlbumCover, null, null),
                .. Image(found, "strAlbumThumb", ArtworkKind.AlbumCover, 700, 700)];
    }

    private static bool Differs(string? theirs, string? ours) =>
        theirs != null && ours != null && !theirs.Equals(ours, StringComparison.OrdinalIgnoreCase);

    private static async Task<JsonDocument?> Get(ArtworkProviderContext context, string path, CancellationToken token)
    {
        var key = string.IsNullOrEmpty(context.ApiKey) ? FreeKey : context.ApiKey;
        await (key == FreeKey ? Free : Supporter).WaitAsync(token);
        using var response = await context.Http.GetAsync($"https://www.theaudiodb.com/api/v1/json/{Uri.EscapeDataString(key)}/{path}", token);
        // A rejected key answers 401/403, or 404 for the whole API path.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            || (response.StatusCode == HttpStatusCode.NotFound && key != FreeKey)) throw new UnauthorizedAccessException();
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(token);
        return string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);
    }

    private static JsonElement? First(JsonDocument? document, string property) =>
        document != null && document.RootElement.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
            ? list[0] : null;

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static IEnumerable<ArtworkCandidate> Image(JsonElement element, string property, ArtworkKind kind, int? width, int? height) =>
        Text(element, property) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? [new ArtworkCandidate(uri, kind, width, height)] : [];
}
