using NAudio.Wave;

namespace Melon.LocalClasses;

/// <summary>
/// Measures how loud a song sounds, the way ITU-R BS.1770 / EBU R128 define it (the measure behind ReplayGain 2,
/// Spotify's and Apple's volume leveling): the audio goes through a "K-weighting" filter that hears roughly like an
/// ear does (less bass, a bit more presence), then its power is taken over 400 ms blocks every 100 ms. Silence and
/// quiet passages are left out ("gating") so a long fade or a quiet intro doesn't make a song read as quiet.
///
/// Instead of the bare number, the meter keeps a histogram of block loudness (0.1 LU bins), so the loudness of a
/// whole album can be worked out later by adding up its songs' histograms: exactly as if the album were one file.
/// </summary>
internal sealed class LoudnessMeter
{
    /// <summary>Blocks quieter than this are silence, whatever else is playing (BS.1770 absolute gate).</summary>
    public const double AbsoluteGate = -70;
    /// <summary>Histogram range: -70 to +5 LUFS in 0.1 LU steps.</summary>
    public const int Bins = 750;
    private const double BinWidth = 0.1;

    private readonly int channels;
    private readonly double[] weights;
    private readonly Biquad[] shelf, highPass;
    private readonly int segment;          // samples per 100 ms
    private readonly double[] segments = new double[4]; // the last four 100 ms sums: one 400 ms block
    private int filled;                     // how many of them are real yet
    private int segIndex;
    private int inSegment;
    private double segSum;

    public long[] Histogram { get; } = new long[Bins];
    public float Peak { get; private set; }
    public long Frames { get; private set; }
    public int SampleRate { get; }

    public LoudnessMeter(int sampleRate, int channels)
    {
        SampleRate = sampleRate;
        this.channels = channels;
        weights = ChannelWeights(channels);
        segment = Math.Max(1, sampleRate / 10);
        shelf = new Biquad[channels];
        highPass = new Biquad[channels];
        for (int c = 0; c < channels; c++)
        {
            shelf[c] = Biquad.Shelf(sampleRate);
            highPass[c] = Biquad.HighPass(sampleRate);
        }
    }

    /// <summary>BS.1770 weights: 1 for the front channels, 1.41 for the surrounds, nothing for the LFE.</summary>
    private static double[] ChannelWeights(int channels)
    {
        var w = Enumerable.Repeat(1.0, channels).ToArray();
        if (channels is 5 or 6)
        {
            // WAVE order: L R C (LFE) Ls Rs.
            if (channels == 6) w[3] = 0;
            w[channels - 2] = 1.41;
            w[channels - 1] = 1.41;
        }
        return w;
    }

    /// <summary>Feeds interleaved samples (whole frames).</summary>
    public void Add(float[] buffer, int count)
    {
        float peak = Peak;
        for (int i = 0; i + channels <= count; i += channels)
        {
            double sum = 0;
            for (int c = 0; c < channels; c++)
            {
                float s = buffer[i + c];
                float a = Math.Abs(s);
                if (a > peak && float.IsFinite(a)) peak = a;
                double y = highPass[c].Process(shelf[c].Process(s));
                sum += weights[c] * y * y;
            }
            segSum += sum;
            if (++inSegment == segment) EndSegment();
        }
        Peak = peak;
        Frames += count / channels;
    }

    private void EndSegment()
    {
        segments[segIndex] = segSum;
        segIndex = (segIndex + 1) & 3;
        segSum = 0;
        inSegment = 0;
        if (filled < 4) filled++;
        if (filled < 4) return;
        double power = (segments[0] + segments[1] + segments[2] + segments[3]) / (4.0 * segment);
        AddBlock(Histogram, power);
    }

    private static void AddBlock(long[] histogram, double power)
    {
        if (power <= 0) return;
        double loudness = -0.691 + 10 * Math.Log10(power);
        if (loudness < AbsoluteGate) return;
        int bin = (int)((loudness - AbsoluteGate) / BinWidth);
        histogram[Math.Clamp(bin, 0, Bins - 1)]++;
    }

    /// <summary>
    /// Integrated loudness in LUFS from a histogram of blocks (one song's, or several added together), or null when
    /// there's nothing above silence. Mean power of the blocks above -70, then again of those within 10 LU of that.
    /// </summary>
    public static double? Integrated(IReadOnlyList<long> histogram)
    {
        static double Power(int bin) => Math.Pow(10, (AbsoluteGate + (bin + 0.5) * BinWidth + 0.691) / 10);
        double sum = 0; long n = 0;
        for (int b = 0; b < histogram.Count; b++) { if (histogram[b] == 0) continue; sum += histogram[b] * Power(b); n += histogram[b]; }
        if (n == 0) return null;
        double relative = -0.691 + 10 * Math.Log10(sum / n) - 10;
        int first = (int)Math.Ceiling((relative - AbsoluteGate) / BinWidth - 0.5);
        sum = 0; n = 0;
        for (int b = Math.Max(0, first); b < histogram.Count; b++) { if (histogram[b] == 0) continue; sum += histogram[b] * Power(b); n += histogram[b]; }
        if (n == 0) return null;
        return Math.Round(-0.691 + 10 * Math.Log10(sum / n), 2);
    }

    /// <summary>Reads a whole decoded stream through the meter.</summary>
    public static LoudnessMeter Measure(WaveStream reader, CancellationToken token)
    {
        ISampleProvider provider = reader as ISampleProvider ?? reader.ToSampleProvider();
        var f = provider.WaveFormat;
        var meter = new LoudnessMeter(f.SampleRate, f.Channels);
        var buffer = new float[f.SampleRate / 10 * f.Channels * 4];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            meter.Add(buffer, read - read % f.Channels);
        }
        return meter;
    }

    /// <summary>Histogram as [bin, count, bin, count, ...] for the bins that have blocks: small enough to store.</summary>
    public int[] Sparse()
    {
        var list = new List<int>();
        for (int b = 0; b < Bins; b++)
            if (Histogram[b] > 0) { list.Add(b); list.Add((int)Math.Min(int.MaxValue, Histogram[b])); }
        return list.ToArray();
    }

    public static void AddSparse(long[] into, int[]? sparse)
    {
        if (sparse == null) return;
        for (int i = 0; i + 1 < sparse.Length; i += 2)
            if (sparse[i] >= 0 && sparse[i] < into.Length) into[sparse[i]] += sparse[i + 1];
    }

    /// <summary>A second-order IIR filter (direct form I, doubles): the two stages of K-weighting.</summary>
    private struct Biquad
    {
        private double b0, b1, b2, a1, a2, x1, x2, y1, y2;

        // Coefficients worked out for any sample rate from the filters BS.1770 gives at 48 kHz (as libebur128 does).
        public static Biquad Shelf(int rate)
        {
            const double f0 = 1681.974450955533, G = 3.999843853973347, Q = 0.7071752369554196;
            double K = Math.Tan(Math.PI * f0 / rate);
            double Vh = Math.Pow(10, G / 20), Vb = Math.Pow(Vh, 0.4996667741545416);
            double a0 = 1 + K / Q + K * K;
            return new Biquad
            {
                b0 = (Vh + Vb * K / Q + K * K) / a0,
                b1 = 2 * (K * K - Vh) / a0,
                b2 = (Vh - Vb * K / Q + K * K) / a0,
                a1 = 2 * (K * K - 1) / a0,
                a2 = (1 - K / Q + K * K) / a0,
            };
        }

        public static Biquad HighPass(int rate)
        {
            const double f0 = 38.13547087602444, Q = 0.5003270373238773;
            double K = Math.Tan(Math.PI * f0 / rate);
            double a0 = 1 + K / Q + K * K;
            return new Biquad { b0 = 1, b1 = -2, b2 = 1, a1 = 2 * (K * K - 1) / a0, a2 = (1 - K / Q + K * K) / a0 };
        }

        public double Process(double x)
        {
            double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x; y2 = y1; y1 = y;
            return y;
        }
    }
}
