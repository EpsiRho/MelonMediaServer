using System.Collections.Concurrent;
using System.Security.Cryptography;
using SkiaSharp;

namespace MelonWebApi.Services;

/// <summary>
/// Animated artwork (GIF and WebP with more than one frame). It lives only in Melon's own artwork store (uploaded album,
/// artist, playlist, collection and profile pictures), never inside audio files: most players only show a GIF's first
/// frame there, and MP4's cover atom can't hold one at all. Art routes send a still first frame unless the client asks
/// for <c>animated=true</c>, so clients that don't know about animation keep working unchanged.
/// </summary>
internal static class AnimatedArt
{
    /// <summary>
    /// Largest animated upload, in bytes: GIFs are big (50 frames at 900 px easily pass 20 MB) and can't be re-encoded
    /// smaller here, so they get more room than still pictures. The administrator's artwork limit when that is larger.
    /// </summary>
    public static long MaxBytes => Math.Max(80L * 1024 * 1024, MelonWebApi.Middleware.UploadLimitAttribute.Bytes(MelonWebApi.Middleware.UploadKind.Artwork));

    /// <summary>Most frames an uploaded animation may have.</summary>
    public const int MaxFrames = 2000;
    /// <summary>Longest side an uploaded animation may have (it can't be scaled down without losing the animation).</summary>
    public const int MaxSide = 2048;
    // Width × height × frames: what a client has to decode to play it once. Keeps phones from running out of memory.
    private const long MaxTotalPixels = 600L * 1000 * 1000;

    private static readonly ConcurrentDictionary<string, bool> known = new();

    /// <summary>"image/gif" or "image/webp" from the bytes themselves, or null for anything else.</summary>
    public static string? MimeOf(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8') return "image/gif";
        if (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P') return "image/webp";
        return null;
    }

    /// <summary>True when the picture is a GIF or WebP with more than one frame. Remembered by content, so it's cheap to ask again.</summary>
    public static bool IsAnimated(byte[] bytes)
    {
        if (bytes == null || bytes.Length < 16) return false;
        var mime = MimeOf(bytes);
        if (mime == null) return false;
        // A WebP without the extended header's animation bit is a still picture: no need to open it.
        if (mime == "image/webp" && !(bytes.Length >= 21 && bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8'
                                      && bytes[15] == (byte)'X' && (bytes[20] & 0x02) != 0)) return false;
        var hash = Convert.ToHexString(SHA1.HashData(bytes))[..20];
        return known.GetOrAdd(hash, _ =>
        {
            try
            {
                using var data = SKData.CreateCopy(bytes);
                using var codec = SKCodec.Create(data);
                return codec != null && codec.FrameCount > 1;
            }
            catch (Exception) { return false; }
        });
    }

    /// <summary>
    /// Whether a download's <c>animated</c> parameter asks for this animation whole: "true"/"1"/"yes" for any, or a
    /// list of formats ("gif", "gif,webp") the client can play.
    /// </summary>
    public static bool Wanted(string? animated, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(animated)) return false;
        var a = animated.Trim().ToLowerInvariant();
        if (a is "true" or "1" or "yes") return true;
        var format = MimeOf(bytes)?.Replace("image/", "");
        return format != null && a.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(format);
    }

    /// <summary>Whether the client takes GIFs: "true"/"1"/"yes", or a format list that names gif.</summary>
    public static bool PlaysGif(string? animated)
    {
        if (string.IsNullOrWhiteSpace(animated)) return false;
        var a = animated.Trim().ToLowerInvariant();
        return a is "true" or "1" or "yes" || a.Split(',', StringSplitOptions.TrimEntries).Contains("gif");
    }

    /// <summary>How many frames a picture has (1 for still pictures and anything unreadable).</summary>
    public static int Frames(byte[] bytes)
    {
        if (!IsAnimated(bytes)) return 1;
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            return Math.Max(1, codec?.FrameCount ?? 1);
        }
        catch (Exception) { return 1; }
    }

    /// <summary>
    /// Checks an uploaded animation and keeps its own bytes (an animation can't be re-encoded without losing it). It must
    /// decode as a GIF or WebP, have at most <see cref="MaxFrames"/> frames and <see cref="MaxSide"/> pixels a side,
    /// and its first frame must decode. Null when the upload isn't an animation at all (it's then handled like any
    /// still picture); throws <see cref="InvalidDataException"/> when it is one but breaks a limit.
    /// </summary>
    public static ImageUpload.Result? Check(byte[] source)
    {
        var mime = MimeOf(source);
        if (mime == null) return null;
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.FrameCount <= 1) return null;
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp)) return null;

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) throw new InvalidDataException("Not a supported image");
        if (Math.Max(info.Width, info.Height) > MaxSide)
            throw new InvalidDataException($"Animated artwork can be at most {MaxSide}×{MaxSide} pixels");
        if (codec.FrameCount > MaxFrames)
            throw new InvalidDataException($"Animated artwork can have at most {MaxFrames} frames");
        if ((long)info.Width * info.Height * codec.FrameCount > MaxTotalPixels)
            throw new InvalidDataException("Animated artwork is too long for its size; try fewer frames or a smaller picture");

        var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var first = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, first.GetPixels(), new SKCodecOptions(0));
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) throw new InvalidDataException("Image could not be decoded");

        return new ImageUpload.Result(source, mime == "image/gif" ? "gif" : "webp", mime, Animated: true);
    }

    /// <summary>The first frame, re-encoded as a still JPEG (or PNG when transparent), at full size. For audio files.</summary>
    public static ImageUpload.Result Still(byte[] source) => ImageUpload.Encode(source);
}
