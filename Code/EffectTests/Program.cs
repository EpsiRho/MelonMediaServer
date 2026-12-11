using MelonWebApi.Services;
using NAudio.Wave;

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

Check(PlaybackEffect.TryParse(null, null, null, out var off) && off.CacheKey == "", "Legacy cache");
Check(PlaybackEffect.TryParse("Nightcore", null, null, out var fast) && fast.Speed == 20, "Nightcore");
Check(PlaybackEffect.TryParse("slowed-reverb", 20, 50, out var slow) && slow.Speed == -20, "Slowed");
Check(!PlaybackEffect.TryParse("nightcore", 10, 1, out _), "Unexpected wet mix");
Check(!PlaybackEffect.TryParse("unknown", null, null, out _), "Unknown effect");
Check(!PlaybackEffect.TryParse(null, 20, null, out _), "Missing effect");
Check(!PlaybackEffect.TryParse("slowed-reverb", 51, 25, out _), "Speed bound");
Check(!PlaybackEffect.TryParse("slowed-reverb", 20, -1, out _), "Wet bound");
var dry = slow with { Reverb = 0 };
Check(slow.CacheKey != dry.CacheKey && dry.CacheKey != fast.CacheKey, "Cache collision");

static float[] Render(PlaybackEffect effect, bool impulse)
{
    var source = effect.Apply(new TestSignal(impulse), 48000);
    List<float> result = [];
    float[] buffer = new float[1030];
    int read;
    while ((read = source.Read(buffer, 3, 1024)) > 0) result.AddRange(buffer.AsSpan(3, read));
    Check(result.All(float.IsFinite), "Finite output");
    Check(!result.Where((v, i) => i % 2 == 1 && v != 0).Any(), "Channel leakage");
    return result.ToArray();
}

foreach (var effect in new[] { fast, dry, slow })
{
    var signal = Render(effect, false);
    double factor = 1 + effect.Speed / 100.0;
    Check(Math.Abs(signal.Length / 2 - 48000 / factor) < 20, "Duration");
    int crossings = 0;
    for (int i = 2; i < signal.Length; i += 2)
        if (signal[i - 2] <= 0 && signal[i] > 0) crossings++;
    double hz = crossings * 96000.0 / signal.Length;
    Check(Math.Abs(hz - 440 * factor) < 3, "Pitch");
    Console.WriteLine($"{effect}: {signal.Length / 2} frames, {hz:F2} Hz");
}
Check(Render(dry, true).Skip(4800).All(x => x == 0), "Dry impulse");
Check(Render(slow, true).Skip(4800).Any(x => Math.Abs(x) > 0.0001), "Reverb tail");

sealed class TestSignal(bool impulse) : ISampleProvider
{
    private int _frame;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
    public int Read(float[] buffer, int offset, int count)
    {
        int frames = Math.Min(count / 2, 44100 - _frame);
        for (int i = 0; i < frames; i++, _frame++)
        {
            buffer[offset++] = impulse ? (_frame == 100 ? 1 : 0) : 0.25f * MathF.Sin(2 * MathF.PI * 440 * _frame / 44100);
            buffer[offset++] = 0;
        }
        return frames * 2;
    }
}
