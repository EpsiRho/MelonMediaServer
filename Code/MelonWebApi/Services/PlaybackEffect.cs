using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Nova.Dsp;

namespace MelonWebApi.Services;

/// <summary>Signed change in playback speed and wet mix, both in whole percent.</summary>
internal readonly record struct PlaybackEffect(int Speed, int Reverb)
{
    public string CacheKey => Speed == 0 ? "" : FormattableString.Invariant($"_fx1_{Speed}_{Reverb}");

    public static bool TryParse(string? name, int? speed, int? reverb, out PlaybackEffect effect)
    {
        effect = default;
        if (speed is < 1 or > 50 || reverb is < 0 or > 100) return false;
        switch (name?.Trim().ToLowerInvariant())
        {
            case null or "" or "none":
                return speed == null && reverb == null;
            case "nightcore" when reverb == null:
                effect = new(speed ?? 20, 0);
                return true;
            case "slowed-reverb":
                effect = new(-(speed ?? 15), reverb ?? 25);
                return true;
            default:
                return false;
        }
    }

    public ISampleProvider Apply(ISampleProvider source, int outputRate)
    {
        var rate = source.WaveFormat.SampleRate;
        var factor = 1 + Speed / 100.0;
        // Band-limit before speeding up so frequencies shifted above Nyquist don't fold back.
        if (rate * factor > outputRate)
            source = new EqSampleProvider(source, LowPass(outputRate * 0.46 / factor, 48));

        // Interpret the same frames at another clock, then resample once to the encoder's rate.
        // This shifts pitch and tempo together, unlike a pitch-preserving time stretch.
        var clock = (int)Math.Round(rate * factor);
        if (clock != rate) source = new RateView(source, clock);
        if (clock != outputRate) source = new Resampled(source, outputRate);
        return Reverb == 0 ? source : new Room(source, Reverb / 100f);
    }

    private static EqualizerSettings LowPass(double cutoff, int slope) => new()
    {
        AutoHeadroom = false,
        Bands = [new EqBand { Type = EqBandType.LowPass, Frequency = Math.Min(40000, cutoff), Slope = slope }]
    };

    // WDL's upsampling path can corrupt samples at a nonzero destination offset.
    // Encoders normally request offset zero, so the extra copy is only for partial buffers.
    private sealed class Resampled(ISampleProvider input, int rate) : ISampleProvider
    {
        private readonly WdlResamplingSampleProvider _wdl = new(input, rate);
        private float[] _scratch = [];
        public WaveFormat WaveFormat => _wdl.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            if (offset == 0) return _wdl.Read(buffer, 0, count);
            if (_scratch.Length < count) _scratch = new float[count];
            int read = _wdl.Read(_scratch, 0, count);
            _scratch.AsSpan(0, read).CopyTo(buffer.AsSpan(offset));
            return read;
        }
    }

    private sealed class RateView(ISampleProvider input, int rate) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, input.WaveFormat.Channels);
        public int Read(float[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    }

    // Schroeder room. Nova rolls off the wet path, four parallel feedback combs build the
    // decay and two serial all-pass filters diffuse the reflections. State lives per encode.
    private sealed class Room : ISampleProvider
    {
        private readonly ISampleProvider _input;
        private readonly float _mix;
        private readonly Equalizer _damping;
        private readonly Delay[][] _lines;
        private float[] _wet = [];
        public WaveFormat WaveFormat => _input.WaveFormat;

        public Room(ISampleProvider input, float mix)
        {
            _input = input;
            _mix = mix;
            int rate = WaveFormat.SampleRate;
            _damping = new Equalizer(LowPass(Math.Min(6500, rate * 0.4), 12), rate, WaveFormat.Channels);
            _lines = new Delay[WaveFormat.Channels][];
            for (int c = 0; c < _lines.Length; c++)
            {
                Delay Line(double ms) => new(Math.Max(1, (int)Math.Round(rate * (ms + c * 0.53) / 1000)));
                _lines[c] = [Line(29.7), Line(37.1), Line(41.1), Line(43.7), Line(5.0), Line(1.7)];
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = _input.Read(buffer, offset, count);
            if (_wet.Length < n) _wet = new float[n];
            buffer.AsSpan(offset, n).CopyTo(_wet);
            _damping.Process(_wet.AsSpan(0, n));
            for (int i = 0; i < n; i++)
            {
                var lines = _lines[i % _lines.Length];
                float sum = 0;
                for (int j = 0; j < 4; j++) sum += lines[j].Process(_wet[i], 0.78f, false);
                float wet = lines[4].Process(sum * 0.25f, 0.5f, true);
                wet = lines[5].Process(wet, 0.5f, true);
                buffer[offset + i] = Math.Clamp((1 - _mix) * buffer[offset + i] + _mix * wet, -1f, 1f);
            }
            return n;
        }

        private sealed class Delay(int length)
        {
            private readonly float[] _ring = new float[length];
            private int _index;

            public float Process(float input, float gain, bool allPass)
            {
                float delayed = _ring[_index];
                float next = input + gain * delayed;
                _ring[_index] = next;
                if (++_index == _ring.Length) _index = 0;
                return allPass ? delayed - gain * next : delayed;
            }
        }
    }
}
