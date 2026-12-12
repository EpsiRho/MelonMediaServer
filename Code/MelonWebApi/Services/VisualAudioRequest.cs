using Melon.LocalClasses;
using Melon.Models;
using MelonWebApi.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace MelonWebApi.Services;

/// <summary>Playback settings only. The source path and EQ are always resolved by the server.</summary>
public sealed record VisualAudioRequest(string? AudioFormat = null, int TranscodeBitrate = 0,
    string? Container = null, string? Eq = null, string? Effect = null, int? SpeedPercent = null,
    int? ReverbPercent = null, int? RotationSeconds = null, int? DepthPercent = null,
    int? BassDb = null, int? DistancePercent = null)
{
    internal async Task<(string Path, ObjectResult? Error)> ResolveAsync(Track track, string? user, bool guest, CancellationToken ct)
    {
        if (!PlaybackEffect.TryParse(Effect, SpeedPercent, ReverbPercent, out var fx,
            RotationSeconds, DepthPercent, BassDb, DistancePercent))
            return ("", new BadRequestObjectResult("Invalid effect parameters."));

        string? format = AudioFormat?.Trim().ToLowerInvariant();
        if (format == null && fx == default && string.IsNullOrEmpty(Eq) && TranscodeBitrate == 0 && Container == null)
            return (track.Path, null);

        if (guest && (user == null || !PartyManager.PassMayStream(user, track._id)))
            return ("", new ObjectResult("This track is outside the party.") { StatusCode = 403 });

        format ??= fx == default && !string.IsNullOrEmpty(Eq) && TranscodeBitrate == 0 ? "wav" : "mp3";
        if (format is not ("mp3" or "opus" or "wav") || (format == "wav" && fx == default && string.IsNullOrEmpty(Eq)))
            return ("", new BadRequestObjectResult("Invalid audioFormat."));
        if (format == "opus")
        {
            var container = (Container ?? "ogg").Trim().ToLowerInvariant();
            if (container is not ("ogg" or "caf")) return ("", new BadRequestObjectResult("Invalid Opus container."));
            if (container == "caf") format = "opus-caf";
        }

        Nova.Dsp.EqualizerSettings? eq = null;
        if (!string.IsNullOrEmpty(Eq))
        {
            var filter = user == null ? null : EqFilters.FindUsable(Eq, user);
            if (filter == null) return ("", new NotFoundObjectResult("EQ filter not found"));
            eq = EqFilters.ToSettings(filter);
        }

        try
        {
            var path = await TranscodeCache.GetAsync(track._id, track.Path, TranscodeBitrate, eq, fx, format, ct);
            return (path, null);
        }
        catch (OperationCanceledException) { return ("", new ObjectResult("") { StatusCode = 499 }); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not prepare visual audio for {Id}", track._id);
            return ("", new ObjectResult("Could not render audio for visuals.") { StatusCode = 500 });
        }
    }
}
