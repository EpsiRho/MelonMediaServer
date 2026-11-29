using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NAudio.Wave;

namespace Melon.LocalClasses;

/// <summary>Streams the first audio track as interleaved 32-bit float PCM.</summary>
internal sealed class FfmpegAudioReader : WaveStream
{
    private readonly Process decoder;
    private readonly Stream output;
    private readonly StreamReader errorReader;
    private readonly Task<string> errors;
    private long position;
    private bool finished;
    private bool disposed;

    public FfmpegAudioReader(string path)
    {
        path = Path.GetFullPath(path);
        using var probe = Start("ffprobe", "-v", "error", "-protocol_whitelist", "file", "-select_streams", "a:0", "-show_entries",
            "stream=sample_rate,channels,duration:format=duration", "-of", "json", path);
        using var probeErrorReader = probe.StandardError;
        using var probeOutput = probe.StandardOutput;
        var probeErrors = probeErrorReader.ReadToEndAsync();
        string metadata = probeOutput.ReadToEnd();
        CheckExit(probe, probeErrors);

        using var info = JsonDocument.Parse(metadata);
        var root = info.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            throw new InvalidDataException("The file has no audio stream.");
        var audio = streams[0];
        if (!audio.TryGetProperty("sample_rate", out var rate)
            || !int.TryParse(rate.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out int sampleRate)
            || !audio.TryGetProperty("channels", out var count) || !count.TryGetInt32(out int channels)
            || sampleRate <= 0 || channels <= 0)
            throw new InvalidDataException("The audio stream has an invalid sample rate or channel count.");

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        double duration = Duration(audio);
        if (duration == 0 && root.TryGetProperty("format", out var format)) duration = Duration(format);
        Length = (long)Math.Round(duration * sampleRate) * WaveFormat.BlockAlign;

        decoder = Start("ffmpeg", "-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file", "-i", path,
            "-map", "0:a:0", "-c:a", "pcm_f32le", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", channels.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "pipe:1");
        output = decoder.StandardOutput.BaseStream;
        errorReader = decoder.StandardError;
        errors = errorReader.ReadToEndAsync();
    }

    public override WaveFormat WaveFormat { get; }
    public override long Length { get; }
    public override bool CanSeek => false;
    public override long Position { get => position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (finished || count == 0) return 0;
        // Pipe reads can split samples. Fill the request before handing it to NAudio.
        int read = output.ReadAtLeast(buffer.AsSpan(offset, count), count, false);
        if (read < count)
        {
            CheckExit(decoder, errors);
            finished = true;
        }
        position += read;
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            using (decoder)
            using (errorReader)
            using (output)
            {
                // A waveform can stop reading before EOF, while FFmpeg is blocked on the pipe.
                if (!decoder.HasExited)
                {
                    try { decoder.Kill(); }
                    catch (InvalidOperationException) when (decoder.HasExited) { }
                    decoder.WaitForExit();
                }
                errors.GetAwaiter().GetResult();
            }
        }
        base.Dispose(disposing);
    }

    private static double Duration(JsonElement section) =>
        section.TryGetProperty("duration", out var value)
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
        && double.IsFinite(seconds) && seconds > 0 ? seconds : 0;

    private static Process Start(string executable, params string[] arguments)
    {
        string? binary = FfmpegTools.Find(executable, AppContext.BaseDirectory);
        if (binary == null) throw new InvalidOperationException($"Could not find {executable}. {FfmpegTools.InstallHint}");
        var startInfo = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        try { return Process.Start(startInfo)!; }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not start {binary}. {FfmpegTools.InstallHint}", ex);
        }
    }

    private static void CheckExit(Process process, Task<string> errors)
    {
        process.WaitForExit();
        string message = errors.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new InvalidDataException($"Audio decoding failed: {message}");
    }
}
