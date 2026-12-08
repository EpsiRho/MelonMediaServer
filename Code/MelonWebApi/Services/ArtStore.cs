using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Security.Cryptography;
using Melon.LocalClasses;
using Melon.Models;
using MongoDB.Driver;

namespace MelonWebApi.Services;

/// <summary>The kinds of library artwork an item can have several of.</summary>
internal enum ArtKind { Track, Album, ArtistPfp, ArtistBanner, ArtistLogo, ArtistLandscape }

/// <summary>An art store failure with the HTTP status to answer with.</summary>
internal sealed class ArtException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// One place for track, album and artist artwork: adding, removing, listing, choosing the default, each user's own
/// pick, and finding the picture a download should send.
/// <para>
/// Pictures are named by <b>keys</b> that don't move when other pictures come and go (unlike positions, which shift
/// on every delete): "up:&lt;file&gt;" for uploaded art, whose new files are named after their content's hash;
/// "emb:&lt;hash&gt;" for a picture embedded in an audio file; "folder:&lt;hash&gt;" for a cover image beside the files;
/// and "fetched" for a cover the artwork scan found online.
/// </para>
/// </summary>
internal static class ArtStore
{
    private sealed record Slot(string Folder, Expression<Func<Artist, List<string>>> Paths, Expression<Func<Artist, int>> Count,
        Expression<Func<Artist, int>> Selected);

    private static readonly Dictionary<ArtKind, Slot> ArtistSlots = new()
    {
        [ArtKind.ArtistPfp] = new("ArtistPfps", a => a.ArtistPfpPaths, a => a.ArtistPfpArtCount, a => a.ArtistPfpDefault),
        [ArtKind.ArtistBanner] = new("ArtistBanners", a => a.ArtistBannerPaths, a => a.ArtistBannerArtCount, a => a.ArtistBannerArtDefault),
        [ArtKind.ArtistLogo] = new("ArtistLogos", a => a.ArtistLogoPaths, a => a.ArtistLogoArtCount, a => a.ArtistLogoDefault),
        [ArtKind.ArtistLandscape] = new("ArtistLandscapes", a => a.ArtistLandscapePaths, a => a.ArtistLandscapeArtCount, a => a.ArtistLandscapeDefault),
    };

    private static readonly SemaphoreSlim gate = new(1, 1);
    private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");
    private static IMongoCollection<Track> Tracks => Db.GetCollection<Track>("Tracks");
    private static IMongoCollection<Album> Albums => Db.GetCollection<Album>("Albums");
    private static IMongoCollection<Artist> Artists => Db.GetCollection<Artist>("Artists");
    private static IMongoCollection<ArtChoice> Choices => Db.GetCollection<ArtChoice>("ArtChoices");

    /// <summary>A picture's bytes and type.</summary>
    public sealed record Picture(byte[] Bytes, string Mime);

    // ------------------------------------------------------------------ names

    /// <summary>Reads "track-art", "album-art", "artist-pfp", "artist-banner", "artist-logo", "artist-landscape" (and "track", "album").</summary>
    public static bool TryParse(string? kind, out ArtKind result)
    {
        switch (kind?.Trim().ToLowerInvariant())
        {
            case "track": case "track-art": result = ArtKind.Track; return true;
            case "album": case "album-art": result = ArtKind.Album; return true;
            case "artist-pfp": result = ArtKind.ArtistPfp; return true;
            case "artist-banner": result = ArtKind.ArtistBanner; return true;
            case "artist-logo": result = ArtKind.ArtistLogo; return true;
            case "artist-landscape": result = ArtKind.ArtistLandscape; return true;
            default: result = default; return false;
        }
    }

    public static string Name(ArtKind kind) => kind switch
    {
        ArtKind.Track => "track-art",
        ArtKind.Album => "album-art",
        ArtKind.ArtistPfp => "artist-pfp",
        ArtKind.ArtistBanner => "artist-banner",
        ArtKind.ArtistLogo => "artist-logo",
        _ => "artist-landscape",
    };

    public static ArtKind Parse(string? kind) =>
        TryParse(kind, out var k) ? k : throw new ArtException(400, "Unknown artwork kind. Use track-art, album-art, artist-pfp, artist-banner, artist-logo or artist-landscape.");

    /// <summary>A short, stable fingerprint of a picture's bytes.</summary>
    public static string Hash(byte[] bytes) => ArtHash.Hex(bytes)[..16].ToLowerInvariant();

    public static string MimeFor(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return ext switch { "jpg" or "jpeg" => "image/jpeg", "" => "image/jpeg", _ => $"image/{ext}" };
    }

    private static string FolderOf(ArtKind kind) => kind == ArtKind.Album ? "AlbumArts" : ArtistSlots[kind].Folder;

    private static string FilePath(ArtKind kind, string name) =>
        SafePath.Combine(Path.Combine(StateManager.melonPath, FolderOf(kind)), name);

    // ------------------------------------------------------------------ reading

    private static Track? FindTrack(string id) => Tracks.Find(t => t._id == id).FirstOrDefault();
    private static Album? FindAlbum(string id) => Albums.Find(a => a._id == id).FirstOrDefault();
    private static Artist? FindArtist(string id) => Artists.Find(a => a._id == id).FirstOrDefault();

    private static IList<ATL.PictureInfo> Embedded(Track track)
    {
        try { return new ATL.Track(track.Path).EmbeddedPictures ?? []; }
        catch (Exception) { return []; }
    }

    private static string PictureMime(ATL.PictureInfo p) => string.IsNullOrEmpty(p.MimeType) ? "image/jpeg" : p.MimeType;

    /// <summary>The uploaded files of an album or artist art kind, and which of them is the default.</summary>
    private static (List<string> Paths, int Selected)? Uploaded(ArtKind kind, string id)
    {
        if (kind == ArtKind.Album)
        {
            var album = FindAlbum(id);
            return album == null ? null : (album.AlbumArtPaths ?? [], album.AlbumArtDefault);
        }
        var artist = FindArtist(id);
        if (artist == null) return null;
        var slot = ArtistSlots[kind];
        return (slot.Paths.Compile()(artist) ?? [], slot.Selected.Compile()(artist));
    }

    private static Picture? ReadUploaded(ArtKind kind, string name)
    {
        try { return new Picture(ArtFacts.ReadFile(FilePath(kind, name)), MimeFor(name)); }
        catch (Exception) { return null; }
    }

    /// <summary>An album's tracks in disc and track order.</summary>
    private static List<Track> AlbumTracks(string albumId) =>
        Tracks.Find(t => t.Album._id == albumId).SortBy(t => t.Disc).ThenBy(t => t.Position).ToList();

    /// <summary>The cover images beside an album's files, one per folder.</summary>
    private static IEnumerable<string> FolderCovers(List<Track> tracks) =>
        tracks.Select(t => Path.GetDirectoryName(t.Path)).Where(d => !string.IsNullOrEmpty(d)).Distinct()
              .Select(ArtImages.FolderCover).Where(c => c != null)!;

    private static Picture? ReadFile(string path)
    {
        try { return new Picture(ArtFacts.ReadFile(path), MimeFor(path)); }
        catch (Exception) { return null; }
    }

    private static string FetchedPath(Album album) =>
        SafePath.Combine(Path.Combine(StateManager.melonPath, "AlbumArts"), album.FetchedArtPath);

    private static Picture? Fetched(Album album)
    {
        if (string.IsNullOrEmpty(album.FetchedArtPath)) return null;
        try { return new Picture(ArtFacts.ReadFile(FetchedPath(album)), MimeFor(album.FetchedArtPath)); }
        catch (Exception) { return null; }
    }

    /// <summary>Where an album key's embedded picture was last found, so a user's pick doesn't reopen every file.</summary>
    private static readonly ConcurrentDictionary<string, (string TrackId, int Index)> embeddedSpots = new();

    /// <summary>The picture a key names, or null when it no longer exists.</summary>
    public static Picture? Resolve(ArtKind kind, string id, string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key.StartsWith("up:"))
        {
            if (kind == ArtKind.Track) return null;
            var name = key[3..];
            var up = Uploaded(kind, id);
            return up != null && up.Value.Paths.Contains(name) ? ReadUploaded(kind, name) : null;
        }
        if (key.StartsWith("emb:"))
        {
            var hash = key[4..];
            if (kind == ArtKind.Track)
            {
                var track = FindTrack(id);
                return track == null ? null : Embedded(track).Where(p => Hash(p.PictureData) == hash).Select(p => new Picture(p.PictureData, PictureMime(p))).FirstOrDefault();
            }
            if (kind != ArtKind.Album) return null;
            var spotKey = $"{id}|{hash}";
            if (embeddedSpots.TryGetValue(spotKey, out var spot))
            {
                var t = FindTrack(spot.TrackId);
                if (t != null && t.Album?._id == id)
                {
                    var pics = Embedded(t);
                    if (spot.Index < pics.Count && Hash(pics[spot.Index].PictureData) == hash) return new Picture(pics[spot.Index].PictureData, PictureMime(pics[spot.Index]));
                }
                embeddedSpots.TryRemove(spotKey, out _);
            }
            foreach (var t in AlbumTracks(id))
            {
                var pics = Embedded(t);
                for (int i = 0; i < pics.Count; i++)
                {
                    if (Hash(pics[i].PictureData) != hash) continue;
                    embeddedSpots[spotKey] = (t._id, i);
                    return new Picture(pics[i].PictureData, PictureMime(pics[i]));
                }
            }
            return null;
        }
        if (kind != ArtKind.Album) return null;
        if (key.StartsWith("folder:"))
        {
            var hash = key[7..];
            foreach (var cover in FolderCovers(AlbumTracks(id)))
            {
                var pic = ReadFile(cover);
                if (pic != null && Hash(pic.Bytes) == hash) return pic;
            }
            return null;
        }
        if (key == "fetched")
        {
            var album = FindAlbum(id);
            return album == null ? null : Fetched(album);
        }
        return null;
    }

    /// <summary>The picture at an older-style position: in the uploaded list, or among a track's embedded pictures.</summary>
    private static Picture? AtIndex(ArtKind kind, string id, int index)
    {
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id);
            if (track == null) return null;
            var pics = Embedded(track);
            return index >= 0 && index < pics.Count ? new Picture(pics[index].PictureData, PictureMime(pics[index])) : null;
        }
        var up = Uploaded(kind, id);
        if (up == null || index < 0 || index >= up.Value.Paths.Count) return null;
        return ReadUploaded(kind, up.Value.Paths[index]);
    }

    /// <summary>
    /// What everyone sees: the chosen default. Albums without uploaded art fall back to the first track with
    /// embedded art (its own default picture), then a cover image beside the files, then a cover found online.
    /// </summary>
    private static (Picture Picture, string Key)? Default(ArtKind kind, string id)
    {
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id);
            if (track == null) return null;
            var pics = Embedded(track);
            if (pics.Count == 0) return null;
            int pick = track.TrackArtDefault >= 0 && track.TrackArtDefault < pics.Count ? track.TrackArtDefault : 0;
            return (new Picture(pics[pick].PictureData, PictureMime(pics[pick])), $"emb:{Hash(pics[pick].PictureData)}");
        }

        var up = Uploaded(kind, id);
        if (up == null) return null;
        var (paths, selected) = up.Value;
        if (paths.Count > 0)
        {
            int pick = selected >= 0 && selected < paths.Count ? selected : 0;
            var pic = ReadUploaded(kind, paths[pick]);
            if (pic != null) return (pic, $"up:{paths[pick]}");
            if (kind != ArtKind.Album) return null;
        }
        if (kind != ArtKind.Album) return null;

        var album = FindAlbum(id)!;
        var tracks = AlbumTracks(id);
        foreach (var t in tracks)
        {
            var pics = Embedded(t);
            if (pics.Count == 0) continue;
            int pick = t.TrackArtDefault >= 0 && t.TrackArtDefault < pics.Count ? t.TrackArtDefault : 0;
            return (new Picture(pics[pick].PictureData, PictureMime(pics[pick])), $"emb:{Hash(pics[pick].PictureData)}");
        }
        foreach (var cover in FolderCovers(tracks))
        {
            var pic = ReadFile(cover);
            if (pic != null) return (pic, $"folder:{Hash(pic.Bytes)}");
        }
        var fetched = Fetched(album);
        return fetched == null ? null : (fetched, "fetched");
    }

    /// <summary>The key of the picture <see cref="Default"/> would send, from <see cref="ArtFacts"/> (no picture is read twice).</summary>
    private static string? DefaultKey(ArtKind kind, string id, List<Track>? albumTracks = null)
    {
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id);
            if (track == null) return null;
            var pics = ArtFacts.OfEmbedded(track.Path);
            if (pics.Count == 0) return null;
            int pick = track.TrackArtDefault >= 0 && track.TrackArtDefault < pics.Count ? track.TrackArtDefault : 0;
            return $"emb:{pics[pick].Key16}";
        }

        var up = Uploaded(kind, id);
        if (up == null) return null;
        var (paths, selected) = up.Value;
        if (paths.Count > 0)
        {
            int pick = selected >= 0 && selected < paths.Count ? selected : 0;
            if (File.Exists(FilePath(kind, paths[pick]))) return $"up:{paths[pick]}";
            if (kind != ArtKind.Album) return null;
        }
        if (kind != ArtKind.Album) return null;

        var album = FindAlbum(id)!;
        var tracks = albumTracks ?? AlbumTracks(id);
        foreach (var t in tracks)
        {
            var pics = ArtFacts.OfEmbedded(t.Path);
            if (pics.Count == 0) continue;
            int pick = t.TrackArtDefault >= 0 && t.TrackArtDefault < pics.Count ? t.TrackArtDefault : 0;
            return $"emb:{pics[pick].Key16}";
        }
        foreach (var cover in FolderCovers(tracks))
        {
            var facts = ArtFacts.OfFile(cover, MimeFor(cover));
            if (facts != null) return $"folder:{facts.Key16}";
        }
        return !string.IsNullOrEmpty(album.FetchedArtPath) && File.Exists(FetchedPath(album)) ? "fetched" : null;
    }

    /// <summary>
    /// The picture a download should send: the one <paramref name="key"/> names, else the one at
    /// <paramref name="index"/>, else (index -1) the user's own pick, else the default. Null when there's none.
    /// </summary>
    public static Picture? Serve(ArtKind kind, string id, int index, string? key, string? userId)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!string.IsNullOrEmpty(key)) return Resolve(kind, id, key);
        if (index >= 0)
        {
            var at = AtIndex(kind, id, index);
            if (at != null || kind != ArtKind.Album) return at;
        }
        var pick = UserPick(userId, kind, id);
        if (pick != null)
        {
            var mine = Resolve(kind, id, pick);
            if (mine != null) return mine;
        }
        return Default(kind, id)?.Picture;
    }

    // ------------------------------------------------------------------ listing

    private static ArtItem Item(string key, string source, ArtFacts f, int? index = null, string? trackId = null, bool canDelete = false) =>
        new() { Key = key, Source = source, Index = index, TrackId = trackId, Mime = f.Mime, Width = f.Width, Height = f.Height,
            Bytes = f.Bytes, CanDelete = canDelete, Animated = f.Frames > 1, Frames = f.Frames > 1 ? f.Frames : null };

    /// <summary>
    /// Every picture the item could show. Albums list uploaded art, then pictures in their files, folder covers and a
    /// fetched cover. Built from <see cref="ArtFacts"/>, so after the first look it reads no picture or audio file
    /// that hasn't changed (animated covers can be tens of megabytes, and an album can have dozens of songs).
    /// </summary>
    public static ArtListing List(ArtKind kind, string id, string? userId)
    {
        var listing = new ArtListing { Kind = Name(kind), Id = id };
        List<Track>? tracks = null;
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id) ?? throw new ArtException(404, "Track not found");
            var pics = ArtFacts.OfEmbedded(track.Path);
            for (int i = 0; i < pics.Count; i++)
                listing.Items.Add(Item($"emb:{pics[i].Key16}", "embedded", pics[i], i, track._id, canDelete: true));
        }
        else
        {
            var up = Uploaded(kind, id) ?? throw new ArtException(404, kind == ArtKind.Album ? "Album not found" : "Artist not found");
            for (int i = 0; i < up.Paths.Count; i++)
            {
                var name = up.Paths[i];
                var facts = ArtFacts.OfFile(FilePath(kind, name), MimeFor(name));
                listing.Items.Add(facts == null
                    ? new ArtItem { Key = $"up:{name}", Source = "uploaded", Index = i, Mime = MimeFor(name), CanDelete = true }
                    : Item($"up:{name}", "uploaded", facts, i, canDelete: true));
            }
            if (kind == ArtKind.Album)
            {
                var album = FindAlbum(id)!;
                tracks = AlbumTracks(id);
                // Pictures already copied into the uploaded art (made default) show once, as uploaded.
                var seen = new HashSet<string>(up.Paths.Select(n => Path.GetFileNameWithoutExtension(n)).Where(n => n.StartsWith(id + "-"))
                    .SelectMany(n => new[] { $"emb:{n[(id.Length + 1)..]}", $"folder:{n[(id.Length + 1)..]}" }));
                int found = 0;
                foreach (var t in tracks)
                {
                    foreach (var p in ArtFacts.OfEmbedded(t.Path))
                    {
                        var key = $"emb:{p.Key16}";
                        if (seen.Add(key)) { listing.Items.Add(Item(key, "embedded", p, trackId: t._id)); found++; }
                        if (found >= 24) break;
                    }
                    if (found >= 24) break;
                }
                foreach (var cover in FolderCovers(tracks))
                {
                    var facts = ArtFacts.OfFile(cover, MimeFor(cover));
                    if (facts == null) continue;
                    var key = $"folder:{facts.Key16}";
                    if (seen.Add(key)) listing.Items.Add(Item(key, "folder", facts));
                }
                if (!string.IsNullOrEmpty(album.FetchedArtPath))
                {
                    var fetched = ArtFacts.OfFile(FetchedPath(album), MimeFor(album.FetchedArtPath));
                    if (fetched != null) listing.Items.Add(Item("fetched", "fetched", fetched));
                }
            }
        }

        listing.DefaultKey = DefaultKey(kind, id, tracks);
        var pick = UserPick(userId, kind, id);
        if (pick != null && listing.Items.Any(i => i.Key == pick)) listing.UserKey = pick;
        else if (pick != null && pick.Contains(':'))
        {
            // A picked file or folder picture that was copied into the uploaded art shows as that copy.
            var copy = listing.Items.FirstOrDefault(i => i.Source == "uploaded" && Path.GetFileNameWithoutExtension(i.Key).EndsWith("-" + pick[(pick.IndexOf(':') + 1)..]));
            listing.UserKey = copy?.Key;
        }
        foreach (var item in listing.Items)
        {
            item.IsDefault = item.Key == listing.DefaultKey;
            item.IsUserPick = item.Key == listing.UserKey;
        }
        return listing;
    }

    // ------------------------------------------------------------------ changing

    private static async Task<T> Exclusive<T>(Func<Task<T>> work)
    {
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Adds a picture (already checked and re-encoded) to an album or artist art kind, or embeds it in a track's
    /// file. Uploaded files are named after their content, so a name is never reused for a different picture.
    /// Returns the new picture's key.
    /// </summary>
    public static Task<string> Add(ArtKind kind, string id, ImageUpload.Result image) => Exclusive(async () =>
    {
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id) ?? throw new ArtException(404, "Track not found");
            ATL.Track file;
            try { file = new ATL.Track(track.Path); }
            catch (Exception) { throw new ArtException(404, "Track file not found"); }
            try
            {
                // ATL replaces a picture with the same type and position, and every new picture defaults to
                // position 1, so adding used to overwrite the track's first picture. Put it after the others.
                int next = file.EmbeddedPictures.Where(p => p.PicType == ATL.PictureInfo.PIC_TYPE.Generic).Select(p => p.Position).DefaultIfEmpty(0).Max() + 1;
                file.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(image.Bytes, ATL.PictureInfo.PIC_TYPE.Generic,
                    ATL.AudioData.MetaDataIOFactory.TagType.ANY, null, next));
                file.Save();
            }
            catch (Exception) { throw new ArtException(400, "Image error"); }
            var count = Embedded(track).Count;
            await Tracks.UpdateOneAsync(t => t._id == id, Builders<Track>.Update.Set(t => t.TrackArtCount, count));
            return $"emb:{Hash(image.Bytes)}";
        }

        var up = Uploaded(kind, id) ?? throw new ArtException(404, kind == ArtKind.Album ? "Album not found" : "Artist not found");
        var name = $"{id}-{Hash(image.Bytes)}.{image.Extension}";
        if (up.Paths.Contains(name)) return $"up:{name}";

        var dir = Path.Combine(StateManager.melonPath, FolderOf(kind));
        Directory.CreateDirectory(dir);
        try { await File.WriteAllBytesAsync(SafePath.Combine(dir, name), image.Bytes); }
        catch (Exception) { throw new ArtException(400, "Image error"); }

        // The whole list is written rather than pushed to: older documents hold null in these fields, which $push refuses.
        var paths = new List<string>(up.Paths) { name };
        if (kind == ArtKind.Album)
            await Albums.UpdateOneAsync(a => a._id == id, Builders<Album>.Update.Set(a => a.AlbumArtPaths, paths).Set(a => a.AlbumArtCount, paths.Count));
        else
        {
            var slot = ArtistSlots[kind];
            await Artists.UpdateOneAsync(a => a._id == id, Builders<Artist>.Update.Set(slot.Paths, paths).Set(slot.Count, paths.Count));
        }
        return $"up:{name}";
    });

    /// <summary>Where a key (or an older-style position) sits among the pictures that can be deleted or made default.</summary>
    private static int Position(List<string> hashesOrNames, string? key, int? pos, string prefix)
    {
        if (!string.IsNullOrEmpty(key))
        {
            if (!key.StartsWith(prefix)) return -1;
            return hashesOrNames.IndexOf(key[prefix.Length..]);
        }
        return pos != null && pos.Value >= 0 && pos.Value < hashesOrNames.Count ? pos.Value : -1;
    }

    /// <summary>After removing the picture at <paramref name="removed"/>, the default keeps pointing at the same picture; removing the default falls back to the first.</summary>
    private static int Shift(int selected, int removed, int newCount) =>
        Math.Clamp(selected == removed ? 0 : selected > removed ? selected - 1 : selected, 0, Math.Max(0, newCount - 1));

    /// <summary>Removes an uploaded picture (or one embedded in a track's file), by key or by position.</summary>
    public static Task<string> Remove(ArtKind kind, string id, string? key, int? pos) => Exclusive(async () =>
    {
        string removedKey;
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id) ?? throw new ArtException(404, "Track not found");
            ATL.Track file;
            try { file = new ATL.Track(track.Path); }
            catch (Exception) { throw new ArtException(404, "Track file not found"); }
            var pics = file.EmbeddedPictures;
            int at = Position(pics.Select(p => Hash(p.PictureData)).ToList(), key, pos, "emb:");
            if (at < 0) throw new ArtException(400, "Invalid position");
            removedKey = $"emb:{Hash(pics[at].PictureData)}";
            pics.RemoveAt(at);
            int left = pics.Count; // read before saving: ATL reloads the list on save
            try { file.Save(); }
            catch (Exception) { throw new ArtException(500, "Couldn't write the track's file"); }
            await Tracks.UpdateOneAsync(t => t._id == id, Builders<Track>.Update
                .Set(t => t.TrackArtCount, left).Set(t => t.TrackArtDefault, Shift(track.TrackArtDefault, at, left)));
        }
        else
        {
            var up = Uploaded(kind, id) ?? throw new ArtException(404, kind == ArtKind.Album ? "Album not found" : "Artist not found");
            var (paths, selected) = up;
            int at = Position(paths, key, pos, "up:");
            if (at < 0) throw new ArtException(400, "Invalid position");
            var name = paths[at];
            paths.RemoveAt(at);
            int chosen = Shift(selected, at, paths.Count);
            if (kind == ArtKind.Album)
                await Albums.UpdateOneAsync(a => a._id == id, Builders<Album>.Update
                    .Set(a => a.AlbumArtPaths, paths).Set(a => a.AlbumArtCount, paths.Count).Set(a => a.AlbumArtDefault, chosen));
            else
            {
                var slot = ArtistSlots[kind];
                await Artists.UpdateOneAsync(a => a._id == id, Builders<Artist>.Update
                    .Set(slot.Paths, paths).Set(slot.Count, paths.Count).Set(slot.Selected, chosen));
            }
            // Another album can share the file after a merge kept both lists; only delete it once nothing names it.
            bool shared = kind == ArtKind.Album && Albums.Find(Builders<Album>.Filter.AnyEq(a => a.AlbumArtPaths, name)).Any();
            if (!shared)
            {
                try { File.Delete(FilePath(kind, name)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            removedKey = $"up:{name}";
        }
        await Choices.DeleteManyAsync(c => c.Kind == Name(kind) && c.ItemId == id && c.Key == removedKey);
        ForgetPicks(kind, id);
        return removedKey;
    });

    /// <summary>
    /// Makes a picture the default everyone sees. An album's embedded, folder or fetched picture is first copied into
    /// its uploaded art (that's the list the default points into), so it stays even if the files change.
    /// </summary>
    public static Task<string> SetDefault(ArtKind kind, string id, string? key, int? index) => Exclusive(async () =>
    {
        if (kind == ArtKind.Track)
        {
            var track = FindTrack(id) ?? throw new ArtException(404, "Track not found");
            var hashes = Embedded(track).Select(p => Hash(p.PictureData)).ToList();
            int at = Position(hashes, key, index, "emb:");
            if (at < 0) throw new ArtException(404, "That picture isn't on this track");
            await Tracks.UpdateOneAsync(t => t._id == id, Builders<Track>.Update.Set(t => t.TrackArtDefault, at));
            return $"emb:{hashes[at]}";
        }

        var up = Uploaded(kind, id) ?? throw new ArtException(404, kind == ArtKind.Album ? "Album not found" : "Artist not found");
        var paths = up.Paths;
        int pos = Position(paths, key, index, "up:");
        if (pos < 0 && kind == ArtKind.Album && !string.IsNullOrEmpty(key) && !key.StartsWith("up:"))
        {
            var pic = Resolve(kind, id, key) ?? throw new ArtException(404, "That picture isn't on this album");
            var ext = pic.Mime.Replace("image/", "");
            var name = $"{id}-{Hash(pic.Bytes)}.{(ext == "jpeg" ? "jpg" : ext)}";
            if (!paths.Contains(name))
            {
                var dir = Path.Combine(StateManager.melonPath, "AlbumArts");
                Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(SafePath.Combine(dir, name), pic.Bytes);
                paths = new List<string>(paths) { name };
                await Albums.UpdateOneAsync(a => a._id == id, Builders<Album>.Update.Set(a => a.AlbumArtPaths, paths).Set(a => a.AlbumArtCount, paths.Count));
            }
            pos = paths.IndexOf(name);
        }
        if (pos < 0) throw new ArtException(404, "That picture wasn't found");
        if (kind == ArtKind.Album)
        {
            await Albums.UpdateOneAsync(a => a._id == id, Builders<Album>.Update.Set(a => a.AlbumArtDefault, pos));
            var chosen = ReadUploaded(kind, paths[pos]);
            if (chosen != null) await FollowAlbumDefault(id, chosen);
        }
        else
            await Artists.UpdateOneAsync(a => a._id == id, Builders<Artist>.Update.Set(ArtistSlots[kind].Selected, pos));
        return $"up:{paths[pos]}";
    });

    /// <summary>
    /// After an album's default changes, its songs that carry pictures of their own show the new cover too: each one's
    /// default becomes that picture, embedded in the file first when it isn't there yet. Songs without pictures of
    /// their own already show the album's, so their files aren't touched. An animated cover goes in as its first frame.
    /// </summary>
    private static async Task FollowAlbumDefault(string albumId, Picture picture)
    {
        // Animated covers stay in Melon's store; audio files get the still first frame.
        if (AnimatedArt.IsAnimated(picture.Bytes))
        {
            try { var still = AnimatedArt.Still(picture.Bytes); picture = new Picture(still.Bytes, still.Mime); }
            catch (Exception) { return; }
        }
        var hash = Hash(picture.Bytes);
        foreach (var track in AlbumTracks(albumId))
        {
            try
            {
                var file = new ATL.Track(track.Path);
                var pics = file.EmbeddedPictures ?? [];
                if (pics.Count == 0) continue;
                int at = pics.ToList().FindIndex(p => Hash(p.PictureData) == hash);
                if (at < 0)
                {
                    // Same placement as Add: after the others, so no existing picture is replaced.
                    int next = pics.Where(p => p.PicType == ATL.PictureInfo.PIC_TYPE.Generic).Select(p => p.Position).DefaultIfEmpty(0).Max() + 1;
                    file.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(picture.Bytes, ATL.PictureInfo.PIC_TYPE.Generic,
                        ATL.AudioData.MetaDataIOFactory.TagType.ANY, null, next));
                    if (!file.Save()) continue;
                    var now = Embedded(track);
                    at = now.ToList().FindIndex(p => Hash(p.PictureData) == hash);
                    if (at < 0) continue;
                    await Tracks.UpdateOneAsync(t => t._id == track._id, Builders<Track>.Update.Set(t => t.TrackArtCount, now.Count)
                                                                                                .Set(t => t.LastModified, File.GetLastWriteTimeUtc(track.Path)));
                }
                if (at != track.TrackArtDefault)
                    await Tracks.UpdateOneAsync(t => t._id == track._id, Builders<Track>.Update.Set(t => t.TrackArtDefault, at));
            }
            catch (Exception ex)
            {
                // One unwritable file shouldn't undo the album's new default.
                Serilog.Log.Warning("Couldn't give {Path} its album's new cover: {Error}", track.Path, ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ each user's pick

    /// <summary>Each user's picks, loaded on first use: user → "kind|item" → key.</summary>
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> picks = new();

    private static ConcurrentDictionary<string, string> PicksOf(string userId) =>
        picks.GetOrAdd(userId, u => new ConcurrentDictionary<string, string>(
            Choices.Find(c => c.UserId == u).ToList().Select(c => new KeyValuePair<string, string>($"{c.Kind}|{c.ItemId}", c.Key))));

    /// <summary>The user's own pick for an item, if they made one.</summary>
    public static string? UserPick(string? userId, ArtKind kind, string id)
    {
        if (string.IsNullOrEmpty(userId)) return null;
        try { return PicksOf(userId).TryGetValue($"{Name(kind)}|{id}", out var key) ? key : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Every pick the user made that still names a picture.</summary>
    public static List<ArtPick> UserPicks(string? userId)
    {
        if (string.IsNullOrEmpty(userId)) return [];
        return PicksOf(userId).Select(kv =>
        {
            int bar = kv.Key.IndexOf('|');
            return new ArtPick { Kind = kv.Key[..bar], Id = kv.Key[(bar + 1)..], Key = kv.Value };
        }).OrderBy(p => p.Kind).ThenBy(p => p.Id).ToList();
    }

    private static void ForgetPicks(ArtKind kind, string id)
    {
        // Picks are reloaded from the database on next use, so removed ones drop out for every user.
        picks.Clear();
    }

    /// <summary>Sets (or, with an empty key, clears) the user's own pick for an item. The key must name a picture the item has.</summary>
    public static async Task SetUserPick(string userId, ArtKind kind, string id, string? key)
    {
        if (string.IsNullOrEmpty(userId)) throw new ArtException(401, "Sign in to choose artwork");
        var docId = $"{userId}|{Name(kind)}|{id}";
        if (string.IsNullOrEmpty(key))
        {
            await Choices.DeleteOneAsync(c => c._id == docId);
            PicksOf(userId).TryRemove($"{Name(kind)}|{id}", out _);
            return;
        }
        if (Resolve(kind, id, key) == null) throw new ArtException(404, "That picture isn't on this item");
        await Choices.ReplaceOneAsync(c => c._id == docId,
            new ArtChoice { _id = docId, UserId = userId, Kind = Name(kind), ItemId = id, Key = key, SetUtc = DateTime.UtcNow },
            new ReplaceOptions { IsUpsert = true });
        PicksOf(userId)[$"{Name(kind)}|{id}"] = key;
    }
}
