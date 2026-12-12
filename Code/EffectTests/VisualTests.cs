using System.Text.Json;
using Melon.LocalClasses;
using Melon.Models;
using MelonWebApi.Controllers;
using MelonWebApi.Services;
using NAudio.Wave;

// Run with --visuals on a host with FFmpeg and LAME.
static class VisualTests
{
    public static async Task Run()
    {
        string previous = StateManager.melonPath;
        var root = Directory.CreateTempSubdirectory();
        StateManager.melonPath = root.FullName;
        var track = new Track { _id = Guid.NewGuid().ToString("N"), Path = Path.Combine(root.FullName, "test.wav") };
        HashSet<string> renders = [];
        try
        {
            using (var writer = new WaveFileWriter(track.Path, new WaveFormat(44100, 16, 1)))
                for (int i = 0; i < 44100 * 6; i++)
                    writer.WriteSample(0.3f * MathF.Sin(i * 0.05f) * (i % 22050 < 8000 ? 1 : 0.1f));

            var service = VisualsService.Instance;
            var format = service.Resolve(null);
            HashSet<string> files = [];
            foreach (var request in new[] {
                new VisualAudioRequest("wav", Effect: "nightcore", SpeedPercent: 20),
                new VisualAudioRequest("wav", Effect: "nightcore", SpeedPercent: 50),
                new VisualAudioRequest("mp3", 128, Effect: "slowed-reverb", SpeedPercent: 20),
                new VisualAudioRequest("opus", 96, "caf", Effect: "8d"),
                new VisualAudioRequest("opus", 96, "ogg", Effect: "bass-boost"),
                new VisualAudioRequest("mp3", 192)
            })
            {
                var sources = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                    request.ResolveAsync(track, null, false, CancellationToken.None)));
                string path = sources[0].Path;
                if (sources.Any(s => s.Error != null || s.Path != path) || path == track.Path || !renders.Add(path))
                    throw new Exception("Visual sources did not share a unique render");
                PlaybackEffect.TryParse(request.Effect, request.SpeedPercent, null, out var fx);
                string codec = request.Container == "caf" ? "opus-caf" : request.AudioFormat!;
                var cached = await TranscodeCache.GetAsync(track._id, track.Path, request.TranscodeBitrate, null, fx, codec, default);
                if (cached != path) throw new Exception("Playback and visuals used different renders");
                var wave = VisualsController.ComputeWaveform(path, 72);
                var fvz = await service.GetFvzAsync(track._id, path, format, default, true);
                var (beats, moments) = await service.GetAnalysisAsync(track._id, path, default, true);
                if (wave.Max() != 1 || !files.Add(fvz) || new FileInfo(fvz).Length == 0) throw new Exception("Waveform or FVZ");
                foreach (string file in new[] { beats, moments })
                {
                    using var data = JsonDocument.Parse(File.ReadAllText(file));
                    double seconds = data.RootElement.GetProperty("duration").GetDouble();
                    if (!files.Add(file) || Math.Abs(seconds - 6 / (1 + fx.Speed / 100.0)) > 0.1)
                        throw new Exception($"Unexpected analysis duration {seconds} for {path}");
                }
                Console.WriteLine($"Visuals passed for {codec} {request.Effect} {fx.Speed}");
            }
        }
        finally
        {
            StateManager.melonPath = previous;
            foreach (var path in renders) File.Delete(path);
            root.Delete(true);
        }
    }
}
