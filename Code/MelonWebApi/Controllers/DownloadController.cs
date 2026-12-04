using Melon.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MongoDB.Bson;
using MongoDB.Driver;
using SharpCompress.Common;
using static System.Net.Mime.MediaTypeNames;
using System.Drawing;
using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using ATL.Playlist;
using NAudio.Wave;
using System.Diagnostics;
using Microsoft.AspNetCore.Components.Forms;
using NAudio.Lame;
using Concentus.Structs;
using Concentus.Enums;
using Concentus.Oggfile;
using NAudio.Wave.SampleProviders;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Http.HttpResults;
using System;
using MongoDB.Driver.Core.Events;
using System.Security.Claims;
using MongoDB.Bson.Serialization;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/download")]
    [MelonWebApi.Middleware.MediaAccess]
    public class DownloadController : ControllerBase
    {
        private readonly ILogger<DownloadController> _logger;

        public DownloadController(ILogger<DownloadController> logger)
        {
            _logger = logger;
        }
        private string GetMimeType(string extension)
        {
            switch (extension.ToLower())
            {
                case "mp3":
                    return "audio/mpeg";
                case "m4a":
                case "mp4":
                    return "audio/mp4";
                case "wav":
                    return "audio/wav";
                case "wma":
                    return "audio/x-ms-wma";
                case "flac":
                    return "audio/flac";
                case "ogg":
                case "oga":
                    return "audio/ogg";
                case "opus":
                    return "audio/ogg; codecs=opus";
                case "aac":
                    return "audio/aac";
                case "aif":
                case "aiff":
                    return "audio/aiff";
                default:
                    return "application/octet-stream"; // Fallback MIME type
            }
        }
        /// <summary>
        /// The track file as stored. With <paramref name="eq"/> (an EQ filter id the user owns or that is public), the
        /// server decodes the track, applies the filter and sends it as a WAV that starts at once and supports Range.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("track")]
        public async Task<IActionResult> DownloadTrack(string id, string eq = null)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/track", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "eq", eq }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var tFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
            var track = TCollection.Find(tFilter).FirstOrDefault();
            if (track == null)
            {
                args.SendEvent("Track not found", 404, Program.mWebApi);
                return NotFound();
            }

            if (!string.IsNullOrEmpty(eq))
            {
                var filter = EqFilters.FindUsable(eq, curId);
                if (filter == null)
                {
                    args.SendEvent("EQ filter not found", 404, Program.mWebApi);
                    return NotFound("EQ filter not found");
                }
                Services.EqWaveStream wave;
                try { wave = new Services.EqWaveStream(track.Path, EqFilters.ToSettings(filter), int.TryParse(track.BitsPerSample, out var bits) ? bits : 16); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidDataException or FormatException)
                {
                    args.SendEvent("EQ unavailable for this file", 415, Program.mWebApi);
                    return StatusCode(415, "EQ unavailable for this file format.");
                }
                args.SendEvent("Sent equalized track", 200, Program.mWebApi);
                return new FileStreamResult(wave, "audio/wav")
                {
                    EnableRangeProcessing = true,
                    FileDownloadName = Path.GetFileNameWithoutExtension(track.Path) + ".wav"
                };
            }

            // The file as stored, except a FLAC whose huge embedded cover pushes the audio past what Windows players
            // can open: that one is sent without its picture/padding blocks (the audio bytes are the same).
            Stream fileStream = AudioFiles.OpenRead(track.Path);

            string filename = Path.GetFileName(track.Path);
            args.SendEvent("Sent track file", 200, Program.mWebApi);
            return new FileStreamResult(fileStream, $"{GetMimeType(track.Format)}")
            {
                EnableRangeProcessing = true,
                FileDownloadName = filename
            };
        }
        /// <summary>
        /// The track re-encoded at <paramref name="transcodeBitrate"/> kbps, with the EQ filter <paramref name="eq"/> applied
        /// when given. <paramref name="format"/> is "mp3" (default, 32-320 kbps) or "opus" (16-256 kbps, default 128): Opus
        /// sounds about as good as MP3 at roughly half the bitrate, for metered or slow connections. Opus comes in
        /// <paramref name="container"/> "ogg" (default) or "caf": Apple devices can't open Ogg, but play Opus in CAF
        /// natively and gaplessly (the encoder's start-up delay is recorded for the player to trim).
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("track-transcode")]
        public async Task<IActionResult> DownloadTrackTranscode(string id, int transcodeBitrate = 0, string eq = null, string format = "mp3", string container = "ogg")
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/track-transcode", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "eq", eq },
                { "format", format },
                { "container", container }
            });

            format = (format ?? "mp3").Trim().ToLowerInvariant();
            if (format != "mp3" && format != "opus")
            {
                args.SendEvent("Unsupported transcode format", 400, Program.mWebApi);
                return BadRequest("format must be mp3 or opus.");
            }
            container = (container ?? "ogg").Trim().ToLowerInvariant();
            if (format == "opus" && container != "ogg" && container != "caf")
            {
                args.SendEvent("Unsupported transcode container", 400, Program.mWebApi);
                return BadRequest("container must be ogg or caf.");
            }
            // MP3 has only the one container; asking for "caf" with it is ignored.
            bool caf = format == "opus" && container == "caf";

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var tFilter = Builders<Track>.Filter.Eq(x => x._id, id);
            var track = TCollection.Find(tFilter).FirstOrDefault();
            if (track == null)
            {
                args.SendEvent("Track not found", 404, Program.mWebApi);
                return NotFound();
            }

            Nova.Dsp.EqualizerSettings eqSettings = null;
            if (!string.IsNullOrEmpty(eq))
            {
                var filter = EqFilters.FindUsable(eq, curId);
                if (filter == null)
                {
                    args.SendEvent("EQ filter not found", 404, Program.mWebApi);
                    return NotFound("EQ filter not found");
                }
                eqSettings = EqFilters.ToSettings(filter);
            }

            if (!System.IO.File.Exists(track.Path))
            {
                args.SendEvent("Track file not found", 404, Program.mWebApi);
                return NotFound();
            }

            // Only the extension changes ("Love.mp3.flac" used to become "Love.flac.flac" -> "Love.mp3.mp3").
            string filename = Path.ChangeExtension(Path.GetFileName(track.Path), caf ? "caf" : format == "opus" ? "opus" : "mp3");

            if (format == "opus")
            {
                if (transcodeBitrate == 0) transcodeBitrate = 128;
                transcodeBitrate = Math.Clamp(transcodeBitrate, 16, 256);
            }
            else if (transcodeBitrate < 32 || transcodeBitrate > 320) transcodeBitrate = 256;

            // Encode once into a cache file and serve that with range support. Media players (Windows Media Foundation,
            // browsers) issue several Range requests per track; previously each one re-encoded the whole file in
            // memory before sending a byte, which could stall playback start for many seconds under load.
            string cached;
            try { cached = await TranscodeCache.GetAsync(track._id, track.Path, transcodeBitrate, eqSettings, caf ? "opus-caf" : format, HttpContext.RequestAborted); }
            catch (OperationCanceledException) { return new EmptyResult(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("ffprobe", StringComparison.OrdinalIgnoreCase))
            {
                // This format needs FFmpeg to decode (Ogg/Opus on Windows, everything on Linux/macOS) and it isn't installed.
                args.SendEvent("Transcode needs FFmpeg", 501, Program.mWebApi);
                return StatusCode(501, ex.Message);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Transcode failed for {TrackId}", track._id);
                args.SendEvent("Transcode failed", 500, Program.mWebApi);
                return StatusCode(500, "Transcode failed");
            }

            args.SendEvent("Track file sent", 200, Program.mWebApi);
            return new FileStreamResult(new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, true), caf ? "audio/x-caf" : format == "opus" ? "audio/ogg; codecs=opus" : "audio/mpeg")
            {
                EnableRangeProcessing = true,
                FileDownloadName = filename
            };
        }
        /// <summary>Deprecated: use api/visuals/waveform. Kept so existing clients keep working.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("track-wave")]
        public ObjectResult DownloadTrackWaveform(string id, float width)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/track", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "width", width }
            });

            var w = (int)width;
            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            if(width == 0)
            {
                args.SendEvent("Width parameter is required", 400, Program.mWebApi);
                return new ObjectResult("Width parameter is required") { StatusCode = 400 };
            }

            var tFilter = Builders<Track>.Filter.Eq(x=>x._id, id);
            var track = TCollection.Find(tFilter).FirstOrDefault();
            if (track == null)
            {
                args.SendEvent("Track not found", 404, Program.mWebApi);
                return new ObjectResult("Track not found") { StatusCode = 404 };
            }

            float[] waveform;
            try { waveform = VisualsController.ComputeWaveform(track.Path, w); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidDataException or FormatException)
            {
                // Media Foundation can't decode every format; that isn't a server error.
                args.SendEvent("Waveform unavailable for this file", 415, Program.mWebApi);
                return new ObjectResult("Waveform unavailable for this file format.") { StatusCode = 415 };
            }
            args.SendEvent("Track waveform sent", 200, Program.mWebApi);
            return new ObjectResult(waveform) { StatusCode = 200 };
        }
                /// <summary>
        /// Sends artwork as is, or with <paramref name="size"/> &gt; 0 fitted within size×size pixels (cached; see
        /// <see cref="Services.ArtResizer"/>) so clients showing small cards don't download multi-megabyte originals.
        /// </summary>
        /// <summary>
        /// Sends a picture, fitted to <paramref name="size"/>, tagged with an ETag made from the picture's own bytes.
        /// Clients must revalidate before reusing a copy (no-cache), and a matching If-None-Match gets a bodiless 304.
        /// Because the tag follows the content, every way art can change (an upload, a delete, a new default, a
        /// replaced file, a folder cover, the artwork scan) shows up to clients without each one having to say so.
        /// </summary>
        private async Task<IActionResult> Art(byte[] bytes, string mime, int size)
        {
            var etag = Services.ArtTags.For(bytes, size);
            Response.Headers.CacheControl = "private, no-cache";
            Response.Headers.ETag = etag.ToString();
            if (Services.ArtTags.Matches(Request, etag)) return StatusCode(StatusCodes.Status304NotModified);
            var (data, type) = await Services.ArtResizer.Fit(bytes, mime, size);
            return File(data, type);
        }
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("track-art")]
        public async Task<IActionResult> DownloadTrackArt(string id, int index = -1, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/track-art", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "index", index }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");

            var tFilter = Builders<Track>.Filter.Eq(x => x._id, id);
            var track = TCollection.Find(tFilter).FirstOrDefault();


            ATL.Track file = null;
            try
            {
                file = new ATL.Track(track.Path);
                index = index == -1 ? track.TrackArtDefault : index;
                var pic = file.EmbeddedPictures[index];
                args.SendEvent("Track artwork sent", 200, Program.mWebApi);
                return await Art(pic.PictureData, pic.MimeType, size);
            }
            catch(Exception)
            {
                args.SendEvent("Default artwork sent", 200, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }
            
        }
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("album-art")]
        public async Task<IActionResult> DownloadAlbumArt(string id, int index = -1, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/album-art", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "index", index }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var TCollection = mongoDatabase.GetCollection<Track>("Tracks");
            var ACollection = mongoDatabase.GetCollection<Album>("Albums");

            var aFilter = Builders<Album>.Filter.Eq(x => x._id, id);
            var album = ACollection.Find(aFilter).FirstOrDefault();

            if(album == null)
            {
                args.SendEvent("Default artwork sent", 000, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }

            // If Album has uploaded art, use index to get it.
            if(album.AlbumArtCount >= 1)
            {
                try
                {
                    index = index == -1 ? album.AlbumArtDefault : index;
                    FileStream file = new FileStream(Services.SafePath.Combine($"{StateManager.melonPath}/AlbumArts", album.AlbumArtPaths[index]), FileMode.Open, FileAccess.Read);
                    byte[] bytes = new byte[file.Length];
                    file.Read(bytes, 0, (int)file.Length);
                    args.SendEvent("Album artwork sent", 200, Program.mWebApi);
                    file.Dispose();
                    var mime = album.AlbumArtPaths[index].Split(".")[1];
                    return await Art(bytes, $"image/{mime}", size);
                }
                catch (Exception)
                {
                    Serilog.Log.Error($"[MWAPI] ({DateTime.Now}) Album artwork should have override on <{album._id}> with index <{index}> and album artwork count <{album.AlbumArtCount}>");
                }
            }

            // Otherwise, the first track (in disc/track order) with embedded art, using index on that track
            var filter = Builders<Track>.Filter.Eq(x => x.Album._id, album._id);
            var trackDocs = TCollection.Find(filter).SortBy(track => track.Disc).ThenBy(track => track.Position).ToList();

            foreach (var track in trackDocs)
            {
                try
                {
                    var file = new ATL.Track(track.Path);
                    var pictures = file.EmbeddedPictures;
                    if (pictures == null || pictures.Count == 0)
                    {
                        continue;
                    }
                    // Each track gets its own index: one track's default used to leak into the next and miss its art.
                    int pick = index == -1 ? track.TrackArtDefault : index;
                    if (pick < 0 || pick >= pictures.Count) pick = 0;
                    var pic = pictures[pick];
                    args.SendEvent("Album artwork sent", 200, Program.mWebApi);
                    return await Art(pic.PictureData, pic.MimeType, size);
                }
                catch (Exception)
                {

                }
            }

            // No embedded art anywhere: a cover image next to the files ("cover.jpg", "folder.png", ...), as most rips have.
            foreach (var dir in trackDocs.Select(t => Path.GetDirectoryName(t.Path)).Where(d => !string.IsNullOrEmpty(d)).Distinct())
            {
                var cover = FolderCover(dir);
                if (cover == null) continue;
                try
                {
                    var bytes = await System.IO.File.ReadAllBytesAsync(cover);
                    var ext = Path.GetExtension(cover).TrimStart('.').ToLowerInvariant();
                    args.SendEvent("Album folder artwork sent", 200, Program.mWebApi);
                    return await Art(bytes, ext == "jpg" ? "image/jpeg" : $"image/{ext}", size);
                }
                catch (Exception)
                {

                }
            }

            // Nothing of its own: a cover the artwork scan found online.
            if (!string.IsNullOrEmpty(album.FetchedArtPath))
            {
                try
                {
                    var bytes = await System.IO.File.ReadAllBytesAsync(Services.SafePath.Combine($"{StateManager.melonPath}/AlbumArts", album.FetchedArtPath));
                    args.SendEvent("Album fetched artwork sent", 200, Program.mWebApi);
                    return await Art(bytes, $"image/{Path.GetExtension(album.FetchedArtPath).TrimStart('.')}", size);
                }
                catch (Exception)
                {

                }
            }

            args.SendEvent("Default artwork sent", 200, Program.mWebApi);
            return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
        }

        /// <summary>The usual cover image in a folder; see <see cref="ArtImages.FolderCover"/>.</summary>
        internal static string FolderCover(string dir) => ArtImages.FolderCover(dir);
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("artist-pfp")]
        public async Task<IActionResult> DownloadArtistPfp(string id, int index = -1, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/artist-pfp", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "index", index }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ACollection = mongoDatabase.GetCollection<Artist>("Artists");

            try
            {
                var aFilter = Builders<Artist>.Filter.Eq(x => x._id, id);
                var artist = ACollection.Find(aFilter).FirstOrDefault();

                index = index == -1 ? artist.ArtistPfpDefault : index;
                FileStream file = new FileStream(Services.SafePath.Combine($"{StateManager.melonPath}/ArtistPfps", artist.ArtistPfpPaths[index]), FileMode.Open, FileAccess.Read);
                byte[] bytes = new byte[file.Length];
                file.Read(bytes, 0, (int)file.Length);
                args.SendEvent("Artist pfp sent", 200, Program.mWebApi);
                file.Dispose();
                var mime = artist.ArtistPfpPaths[index].Split(".")[1];
                return await Art(bytes, $"image/{mime}", size);
            }
            catch (Exception)
            {
                args.SendEvent("Default artwork sent", 200, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }
        }
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("artist-banner")]
        public async Task<IActionResult> DownloadArtistBanner(string id, int index = -1, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/artist-banner", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "index", index }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var ACollection = mongoDatabase.GetCollection<Artist>("Artists");

            try
            {
                var aFilter = Builders<Artist>.Filter.Eq(x => x._id, id);
                var artist = ACollection.Find(aFilter).FirstOrDefault();

                index = index == -1 ? artist.ArtistBannerArtDefault : index;
                FileStream file = new FileStream(Services.SafePath.Combine($"{StateManager.melonPath}/ArtistBanners", artist.ArtistBannerPaths[index]), FileMode.Open, FileAccess.Read);
                byte[] bytes = new byte[file.Length];
                file.Read(bytes, 0, (int)file.Length);
                args.SendEvent("Artist banner sent", 200, Program.mWebApi);
                file.Dispose();
                var mime = artist.ArtistBannerPaths[index].Split(".")[1];
                return await Art(bytes, $"image/{mime}", size);
            }
            catch (Exception)
            {
                args.SendEvent("Default artwork sent", 200, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }
        }
        /// <summary>
        /// An artist's logo, on a transparent background, fitted within size×size when <paramref name="size"/> is set.
        /// 404 when the artist has no logo, so clients can show the name as text instead.
        /// </summary>
        /// <param name="id">The artist's id.</param>
        /// <param name="index">Which logo, starting at 0; -1 for the artist's chosen one.</param>
        /// <param name="size">The largest width or height to send, or 0 for the original.</param>
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("artist-logo")]
        public Task<IActionResult> DownloadArtistLogo(string id, int index = -1, int size = 0) =>
            ArtistArt("artist-logo", "ArtistLogos", id, index, size, a => (a.ArtistLogoPaths, a.ArtistLogoDefault), fallback: false);

        /// <summary>
        /// An artist's 16:9 background, for TVs and wide screens, fitted within size×size when <paramref name="size"/> is
        /// set. Melon's default artwork when the artist has none, like the other artist art.
        /// </summary>
        /// <param name="id">The artist's id.</param>
        /// <param name="index">Which background, starting at 0; -1 for the artist's chosen one.</param>
        /// <param name="size">The largest width or height to send, or 0 for the original.</param>
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("artist-landscape")]
        public Task<IActionResult> DownloadArtistLandscape(string id, int index = -1, int size = 0) =>
            ArtistArt("artist-landscape", "ArtistLandscapes", id, index, size, a => (a.ArtistLandscapePaths, a.ArtistLandscapeDefault), fallback: true);

        private async Task<IActionResult> ArtistArt(string route, string folder, string id, int index, int size,
            Func<Artist, (List<string> Paths, int Selected)> pick, bool fallback)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs($"api/download/{route}", curId, new Dictionary<string, object>()
            {
                { "id", id },
                { "index", index }
            });
            var artists = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<Artist>("Artists");
            var artist = artists.Find(Builders<Artist>.Filter.Eq(x => x._id, id)).FirstOrDefault();
            var (paths, selected) = artist == null ? (null, 0) : pick(artist);
            if (index == -1) index = selected;
            if (paths != null && index >= 0 && index < paths.Count)
            {
                try
                {
                    var name = paths[index];
                    var bytes = await System.IO.File.ReadAllBytesAsync(Services.SafePath.Combine($"{StateManager.melonPath}/{folder}", name));
                    args.SendEvent("Artist artwork sent", 200, Program.mWebApi);
                    return await Art(bytes, $"image/{Path.GetExtension(name).TrimStart('.')}", size);
                }
                catch (Exception)
                {

                }
            }
            if (!fallback)
            {
                args.SendEvent("No artist artwork", 404, Program.mWebApi);
                return NotFound();
            }
            args.SendEvent("Default artwork sent", 200, Program.mWebApi);
            return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
        }

        /// <summary>
        /// A user's profile picture, fitted within size×size when <paramref name="size"/> is set.
        /// 404 when they haven't set one, so clients can draw their own placeholder (initials).
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("user-pfp")]
        public async Task<IActionResult> DownloadUserPfp(string id, int size = 0)
        {
            var curId = User.FindFirstValue(ClaimTypes.UserData);
            id = string.IsNullOrEmpty(id) ? curId : id;
            var args = new WebApiEventArgs("api/download/user-pfp", curId, new Dictionary<string, object>() { { "id", id } });
            var users = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString).GetDatabase("Melon").GetCollection<User>("Users");
            var user = users.Find(Builders<User>.Filter.Eq(x => x._id, id)).FirstOrDefault();
            if (user == null || string.IsNullOrEmpty(user.ProfilePicPath))
            {
                args.SendEvent("No profile picture", 404, Program.mWebApi);
                return NotFound();
            }
            try
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(Services.SafePath.Combine($"{StateManager.melonPath}/UserPfps", user.ProfilePicPath));
                args.SendEvent("Profile picture sent", 200, Program.mWebApi);
                return await Art(bytes, $"image/{Path.GetExtension(user.ProfilePicPath).TrimStart('.')}", size);
            }
            catch (Exception)
            {
                args.SendEvent("No profile picture", 404, Program.mWebApi);
                return NotFound();
            }
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("playlist-art")]
        public async Task<IActionResult> DownloadPlaylistArt(string id, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/playlist-art", curId, new Dictionary<string, object>()
            {
                { "id", id }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var PCollection = mongoDatabase.GetCollection<Playlist>("Playlists");

            try
            {
                var pFilter = Builders<Playlist>.Filter.Eq(x => x._id, id);
                var playlist = PCollection.Find(pFilter).FirstOrDefault();
                if (playlist != null && !playlist.PublicViewing && !playlist.PublicEditing && playlist.Owner != curId && playlist.Editors?.Contains(curId) != true && playlist.Viewers?.Contains(curId) != true)
                    return NotFound();

                FileStream file = new FileStream(Services.SafePath.Combine($"{StateManager.melonPath}/PlaylistArts", playlist.ArtworkPath), FileMode.Open, FileAccess.Read);
                byte[] bytes = new byte[file.Length];
                file.Read(bytes, 0, (int)file.Length);
                args.SendEvent("Playlist artwork sent", 200, Program.mWebApi);
                file.Dispose();
                var mime = playlist.ArtworkPath.Split(".")[1];
                return await Art(bytes, $"image/{mime}", size);
            }
            catch (Exception)
            {
                args.SendEvent("Default artwork sent", 200, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }
        }
        [Authorize(Roles = "Admin,User,Pass")]
        [EnableRateLimiting(Program.AnonymousArtRateLimit)]
        [HttpGet("collection-art")]
        public async Task<IActionResult> DownloadCollectionArt(string id, int size = 0)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                      .Where(c => c.Type == ClaimTypes.UserData)
                      .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/download/collection-art", curId, new Dictionary<string, object>()
            {
                { "id", id }
            });

            var mongoClient = new MongoClient(StateManager.MelonSettings.MongoDbConnectionString);
            var mongoDatabase = mongoClient.GetDatabase("Melon");
            var CCollection = mongoDatabase.GetCollection<Collection>("Collections");

            try
            {
                var cFilter = Builders<Collection>.Filter.Eq(x => x._id, id);
                var collection = CCollection.Find(cFilter).FirstOrDefault();
                if (collection != null && !collection.PublicViewing && !collection.PublicEditing && collection.Owner != curId && collection.Editors?.Contains(curId) != true && collection.Viewers?.Contains(curId) != true)
                    return NotFound();

                FileStream file = new FileStream(Services.SafePath.Combine($"{StateManager.melonPath}/CollectionArts", collection.ArtworkPath), FileMode.Open, FileAccess.Read);
                byte[] bytes = new byte[file.Length];
                file.Read(bytes, 0, (int)file.Length);
                args.SendEvent("Collection artwork sent", 200, Program.mWebApi);
                file.Dispose();
                var mime = collection.ArtworkPath.Split(".")[1];
                return await Art(bytes, $"image/{mime}", size);
            }
            catch (Exception)
            {
                args.SendEvent("Default artwork sent", 200, Program.mWebApi);
                return await Art(StateManager.GetDefaultImage(), "image/jpeg", size);
            }
        }
    }
    /// <summary>
    /// Per-track transcode cache (one encode per id+format+bitrate+EQ, shared by concurrent requests, LRU-trimmed).
    /// Formats: "mp3", "opus" (Ogg Opus) and "opus-caf" (Opus in Apple's CAF).
    /// </summary>
    internal static class TranscodeCache
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> _inflight = new();
        private static readonly string Dir = Path.Combine(Path.GetTempPath(), "MelonTranscodes");
        private const long MaxBytes = 2L * 1024 * 1024 * 1024;

        public static async Task<string> GetAsync(string id, string sourcePath, int kbps, Nova.Dsp.EqualizerSettings eq, string format, CancellationToken ct)
        {
            Directory.CreateDirectory(Dir);
            var stamp = File.GetLastWriteTimeUtc(sourcePath).Ticks;
            // The EQ part is a hash of the filter's sound settings, so editing a filter gets a fresh encode.
            var eqKey = eq == null ? "" : "_eq" + EqFilters.Fingerprint(eq);
            // "_g": encodes from before the gapless header was written are left for Trim to clear, not served.
            var dest = format switch
            {
                "opus" => Path.Combine(Dir, $"{id}_{kbps}_{stamp}{eqKey}.opus"),
                "opus-caf" => Path.Combine(Dir, $"{id}_{kbps}_{stamp}{eqKey}.caf"),
                _ => Path.Combine(Dir, $"{id}_{kbps}_{stamp}{eqKey}_g.mp3"),
            };
            if (File.Exists(dest)) { try { File.SetLastAccessTimeUtc(dest, DateTime.UtcNow); } catch { } return dest; }
            var lazy = _inflight.GetOrAdd(dest, d => new Lazy<Task<string>>(() => Task.Run(() => format switch
            {
                "opus" => EncodeOpus(sourcePath, d, kbps, eq, caf: false),
                "opus-caf" => EncodeOpus(sourcePath, d, kbps, eq, caf: true),
                _ => Encode(sourcePath, d, kbps, eq),
            })));
            try { return await lazy.Value.WaitAsync(ct); }
            finally { if (lazy.Value.IsCompleted) _inflight.TryRemove(dest, out _); }
        }

        private static string Encode(string sourcePath, string dest, int kbps, Nova.Dsp.EqualizerSettings eq)
        {
            var part = dest + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var reader = AudioFiles.OpenDecoder(sourcePath))
                {
                    // LAME refuses input above 48 kHz outright (not just output), so hi-res sources are resampled first.
                    int rate = Mp3Rate(reader.WaveFormat.SampleRate);
                    // EQ runs at the source rate, before any resampling.
                    ISampleProvider samples = reader as ISampleProvider ?? reader.ToSampleProvider();
                    ISampleProvider source = eq == null ? samples : new Services.EqSampleProvider(samples, eq);
                    IWaveProvider input = rate == reader.WaveFormat.SampleRate
                        ? (eq == null ? reader : source.ToWaveProvider())
                        : new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(source, rate).ToWaveProvider();
                    // Read/write, not write-only: LAME only writes its gapless header (the Info frame recording the
                    // encoder delay and padding) on a stream it can read back. Without it every transcode starts and
                    // ends with ~25 ms of silence no player can trim, a cut and a click between songs of a continuous mix.
                    using var fs = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16);
                    using var writer = new LameMP3FileWriter(fs, input.WaveFormat, new LameConfig { BitRate = kbps, OutputSampleRate = rate });
                    var buffer = new byte[input.WaveFormat.AverageBytesPerSecond];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0) writer.Write(buffer, 0, read);
                    writer.Flush();
                }
                File.Move(part, dest, true);
            }
            catch
            {
                try { File.Delete(part); } catch { }
                throw;
            }
            _ = Task.Run(Trim);
            return dest;
        }

        /// <summary>
        /// Opus at <paramref name="kbps"/>, in Ogg or (<paramref name="caf"/>) in CAF. Opus runs at 48 kHz, so other rates
        /// are resampled; more than two channels are folded down to stereo (front left/right plus half the centre),
        /// which is what a phone on mobile data plays.
        /// </summary>
        private static string EncodeOpus(string sourcePath, string dest, int kbps, Nova.Dsp.EqualizerSettings eq, bool caf)
        {
            var part = dest + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var reader = AudioFiles.OpenDecoder(sourcePath))
                {
                    ISampleProvider source = reader as ISampleProvider ?? reader.ToSampleProvider();
                    if (eq != null) source = new Services.EqSampleProvider(source, eq);
                    if (source.WaveFormat.Channels > 2) source = new StereoFold(source);
                    if (source.WaveFormat.SampleRate != 48000) source = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(source, 48000);
                    int channels = source.WaveFormat.Channels;

                    var encoder = Concentus.OpusCodecFactory.CreateEncoder(48000, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
                    encoder.Bitrate = kbps * 1000;
                    encoder.Complexity = 10;
                    encoder.UseVBR = true;
                    encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;

                    using var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                    if (caf)
                    {
                        OpusCaf.Write(fs, encoder, source, channels);
                    }
                    else
                    {
                        var tags = new OpusTags();
                        tags.Fields["ENCODER"] = "Melon";
                        var ogg = new OpusOggWriteStream(encoder, fs, tags, 48000, 5, true);
                        var buffer = new float[48000 / 10 * channels]; // 100 ms
                        int read;
                        while ((read = source.Read(buffer, 0, buffer.Length)) > 0) ogg.WriteSamples(buffer, 0, read / channels);
                        ogg.Finish();
                    }
                }
                File.Move(part, dest, true);
            }
            catch
            {
                try { File.Delete(part); } catch { }
                throw;
            }
            _ = Task.Run(Trim);
            return dest;
        }

        /// <summary>
        /// Opus in a Core Audio Format file, which Apple's players open natively. Every packet is one 20 ms frame (960
        /// samples at 48 kHz). The packet table records the encoder's look-ahead as priming frames and the padding at the
        /// end as remainder frames, so a player trims both and songs join without a gap. The magic cookie is the
        /// standard OpusHead, as other CAF Opus writers use.
        /// </summary>
        internal static class OpusCaf
        {
            private const int Frame = 960;

            public static void Write(Stream output, Concentus.IOpusEncoder encoder, ISampleProvider source, int channels)
            {
                int lookahead = encoder.Lookahead;
                var pcm = new float[Frame * channels];
                var packet = new byte[4000];
                var packets = new List<byte[]>();
                int filled = 0;
                long samples = 0;

                void EncodeFrame()
                {
                    int len = encoder.Encode(pcm, Frame, packet, packet.Length);
                    packets.Add(packet.AsSpan(0, len).ToArray());
                    filled = 0;
                }

                var chunk = new float[48000 / 10 * channels]; // 100 ms
                int read;
                while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
                {
                    read -= read % channels;
                    samples += read / channels;
                    int pos = 0;
                    while (pos < read)
                    {
                        int n = Math.Min(read - pos, pcm.Length - filled);
                        Array.Copy(chunk, pos, pcm, filled, n);
                        filled += n;
                        pos += n;
                        if (filled == pcm.Length) EncodeFrame();
                    }
                }
                // Pad with silence until the encoder has let out the last real sample (it runs look-ahead behind).
                while (filled > 0 || (long)packets.Count * Frame < samples + lookahead)
                {
                    Array.Clear(pcm, filled, pcm.Length - filled);
                    filled = pcm.Length;
                    EncodeFrame();
                }

                long remainder = (long)packets.Count * Frame - lookahead - samples;
                var table = new MemoryStream();
                foreach (var p in packets) WriteVarint(table, p.Length);
                long dataBytes = 0;
                foreach (var p in packets) dataBytes += p.Length;

                var w = new BinaryWriter(output);
                // File header.
                w.Write("caff"u8);
                BigEndian16(w, 1);
                BigEndian16(w, 0);
                // Stream description.
                Chunk(w, "desc", 32);
                BigEndian64(w, BitConverter.DoubleToInt64Bits(48000.0));
                w.Write("opus"u8);
                BigEndian32(w, 0);                  // format flags
                BigEndian32(w, 0);                  // bytes per packet: variable
                BigEndian32(w, Frame);              // frames per packet
                BigEndian32(w, (uint)channels);
                BigEndian32(w, 0);                  // bits per channel: compressed
                // Magic cookie: OpusHead (little-endian fields, as in Ogg).
                var head = new byte[19];
                "OpusHead"u8.CopyTo(head);
                head[8] = 1;
                head[9] = (byte)channels;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)lookahead);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), 48000);
                // Output gain 0, channel mapping family 0 (mono or stereo).
                Chunk(w, "kuki", head.Length);
                w.Write(head);
                // Packet table: counts, then each packet's size.
                Chunk(w, "pakt", 24 + table.Length);
                BigEndian64(w, packets.Count);
                BigEndian64(w, samples);            // valid frames
                BigEndian32(w, (uint)lookahead);    // priming frames
                BigEndian32(w, (uint)remainder);    // remainder frames
                w.Write(table.ToArray());
                // Audio data.
                Chunk(w, "data", 4 + dataBytes);
                BigEndian32(w, 0);                  // edit count
                foreach (var p in packets) w.Write(p);
                w.Flush();
            }

            private static void Chunk(BinaryWriter w, string type, long size)
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes(type));
                BigEndian64(w, size);
            }
            private static void BigEndian16(BinaryWriter w, ushort v) { Span<byte> b = stackalloc byte[2]; System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b, v); w.Write(b); }
            private static void BigEndian32(BinaryWriter w, uint v) { Span<byte> b = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v); w.Write(b); }
            private static void BigEndian64(BinaryWriter w, long v) { Span<byte> b = stackalloc byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(b, v); w.Write(b); }

            /// <summary>CAF's variable-length integer: 7 bits a byte, most significant first, high bit set on all but the last.</summary>
            private static void WriteVarint(Stream s, long v)
            {
                Span<byte> tmp = stackalloc byte[10];
                int n = 0;
                do { tmp[n++] = (byte)(v & 0x7F); v >>= 7; } while (v > 0);
                for (int i = n - 1; i >= 0; i--) s.WriteByte((byte)(tmp[i] | (i > 0 ? 0x80 : 0)));
            }
        }

        /// <summary>Surround to stereo: L + 0.7 C (+ 0.5 side/rear L), R likewise, for the usual WAVE channel order.</summary>
        private sealed class StereoFold : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _in;
            private float[] _buffer = Array.Empty<float>();
            public StereoFold(ISampleProvider source)
            {
                _source = source;
                _in = source.WaveFormat.Channels;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
            }
            public WaveFormat WaveFormat { get; }
            public int Read(float[] buffer, int offset, int count)
            {
                int frames = count / 2;
                if (_buffer.Length < frames * _in) _buffer = new float[frames * _in];
                int got = _source.Read(_buffer, 0, frames * _in) / _in;
                for (int f = 0; f < got; f++)
                {
                    int b = f * _in;
                    float l = _buffer[b], r = _buffer[b + 1];
                    if (_in >= 3) { l += 0.7f * _buffer[b + 2]; r += 0.7f * _buffer[b + 2]; }
                    if (_in >= 6) { l += 0.5f * _buffer[b + 4]; r += 0.5f * _buffer[b + 5]; }
                    else if (_in >= 5) { l += 0.5f * _buffer[b + 3]; r += 0.5f * _buffer[b + 4]; }
                    buffer[offset + f * 2] = Math.Clamp(l * 0.6f, -1f, 1f);
                    buffer[offset + f * 2 + 1] = Math.Clamp(r * 0.6f, -1f, 1f);
                }
                return got * 2;
            }
        }

        /// <summary>
        /// MP3 tops out at 48 kHz, and LAME rejects hi-res input (88.2 / 96 / 192 kHz FLAC), which made every such
        /// transcode fail, so those tracks never played at an MP3 quality setting. Resample to the nearest rate MP3 allows, keeping the 44.1 kHz family together (88.2 / 176.4 → 44.1).
        /// </summary>
        private static int Mp3Rate(int rate)
        {
            int[] valid = { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 };
            if (valid.Contains(rate)) return rate;
            if (rate > 48000) return rate % 11025 == 0 ? 44100 : 48000;
            return valid.Where(v => v <= rate).DefaultIfEmpty(8000).Max();
        }

        private static void Trim()
        {
            try
            {
                var files = new DirectoryInfo(Dir).EnumerateFiles().Where(f => f.Extension is ".mp3" or ".opus" or ".caf").OrderBy(f => f.LastAccessTimeUtc).ToList();
                long total = files.Sum(f => f.Length);
                foreach (var f in files)
                {
                    if (total <= MaxBytes) break;
                    try { total -= f.Length; f.Delete(); } catch { }
                }
            }
            catch { }
        }
    }
}
