using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Nova.Dsp;

namespace MelonWebApi.Services;

internal enum Preset { Varispeed, Orbit, Bass, OtherRoom }

internal readonly record struct PlaybackEffect(int Speed, int Reverb, Preset Kind = Preset.Varispeed,
    int RotationSeconds = 0, int Depth = 0, int BassDb = 0, int Distance = 0)
{
    public string CacheKey => Kind switch
    {
        Preset.Orbit => FormattableString.Invariant($"_orbit1_{RotationSeconds}_{Depth}"),
        Preset.Bass => FormattableString.Invariant($"_bass1_{BassDb}"),
        Preset.OtherRoom => FormattableString.Invariant($"_room1_{Distance}"),
        _ => Speed == 0 ? "" : FormattableString.Invariant($"_fx1_{Speed}_{Reverb}")
    };

    public static bool TryParse(string? name, int? speed, int? reverb, out PlaybackEffect effect,
        int? rotationSeconds = null, int? depthPercent = null, int? bassDb = null, int? distancePercent = null)
    {
        effect = default;
        if (speed is < 1 or > 50 || reverb is < 0 or > 100 || rotationSeconds is < 3 or > 30
            || depthPercent is < 1 or > 100 || bassDb is < 1 or > 15 || distancePercent is < 1 or > 100)
            return false;

        var mode = name?.Trim().ToLowerInvariant();
        if ((speed != null && mode is not ("nightcore" or "slowed-reverb"))
            || (reverb != null && mode != "slowed-reverb")
            || ((rotationSeconds != null || depthPercent != null) && mode != "8d")
            || (bassDb != null && mode != "bass-boost")
            || (distancePercent != null && mode != "other-room")) return false;

        switch (mode)
        {
            case null or "" or "none": return true;
            case "nightcore": effect = new(speed ?? 20, 0); break;
            case "slowed-reverb": effect = new(-(speed ?? 15), reverb ?? 25); break;
            case "8d": effect = new(0, 0, Preset.Orbit, rotationSeconds ?? 10, depthPercent ?? 80); break;
            case "bass-boost": effect = new(0, 0, Preset.Bass, BassDb: bassDb ?? 6); break;
            case "other-room": effect = new(0, 0, Preset.OtherRoom, Distance: distancePercent ?? 65); break;
            default: return false;
        }
        return true;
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
        switch (Kind)
        {
            case Preset.Orbit:
                if (source.WaveFormat.Channels == 1) source = new MonoToStereoSampleProvider(source);
                return new Orbit(source, RotationSeconds, Depth / 100f);
            case Preset.Bass:
                return new EqSampleProvider(source, new EqualizerSettings
                {
                    AutoHeadroom = true,
                    Bands = [new EqBand { Type = EqBandType.LowShelf, Frequency = 125, Gain = BassDb }]
                });
            case Preset.OtherRoom:
                // Simulate a wall between the source and listener. Sweep the cutoff logarithmically,
                // retaining low frequencies as reflected sound overtakes the direct signal.
                double distance = Distance / 100.0;
                double cutoff = Math.Min(outputRate * 0.43, 7500 * Math.Pow(0.045, distance));
                source = new EqSampleProvider(source, LowPass(cutoff, 24));
                return new Room(source, (float)(0.12 + 0.50 * distance));
        }
        return Reverb == 0 ? source : new Room(source, Reverb / 100f);
    }

    // Horizontal headphone orbit. The far ear hears a quieter, fractionally delayed signal.
    // A moving low-pass shadow distinguishes the rear half of the orbit from the front.
    private sealed class Orbit : ISampleProvider
    {
        private readonly ISampleProvider _input;
        private readonly float _depth, _maxDelay, _smoothing;
        private readonly float[] _left, _right;
        private readonly double _step;
        private double _phase;
        private int _cursor;
        private float _lowL, _lowR;
        public WaveFormat WaveFormat => _input.WaveFormat;

        public Orbit(ISampleProvider input, int seconds, float depth)
        {
            _input = input;
            _depth = depth;
            int rate = WaveFormat.SampleRate;
            _step = Math.Tau / (seconds * (double)rate);
            _maxDelay = rate * 0.00065f;
            _smoothing = 1 - MathF.Exp(-MathF.Tau * 2400 / rate);
            _left = new float[(int)Math.Ceiling(_maxDelay) + 2];
            _right = new float[_left.Length];
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = _input.Read(buffer, offset, count - count % 2);
            for (int i = offset; i < offset + n; i += 2)
            {
                var (sin, cos) = Math.SinCos(_phase);
                float pan = (float)sin * _depth;
                float rear = (1 - (float)cos) * 0.32f * _depth;
                float cross = Math.Abs(pan) * 0.35f;
                float l = buffer[i], r = buffer[i + 1];
                buffer[i] = Ear(_left, ref _lowL, l + cross * (r - l), Math.Max(0, pan), rear);
                buffer[i + 1] = Ear(_right, ref _lowR, r + cross * (l - r), Math.Max(0, -pan), rear);
                if (++_cursor == _left.Length) _cursor = 0;
                _phase += _step;
                if (_phase >= Math.Tau) _phase -= Math.Tau;
            }
            return n;
        }

        private float Ear(float[] ring, ref float low, float input, float far, float rear)
        {
            ring[_cursor] = input;
            float delay = _maxDelay * far;
            int index = _cursor - (int)delay;
            if (index < 0) index += ring.Length;
            int previous = index == 0 ? ring.Length - 1 : index - 1;
            float sample = ring[index] + (delay - (int)delay) * (ring[previous] - ring[index]);
            low += _smoothing * (sample - low);
            return (sample + (rear + 0.30f * far) * (low - sample)) * (1 - 0.72f * far);
        }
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
