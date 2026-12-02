using System.Security.Cryptography;
using SkiaSharp;

namespace MelonWebApi.Services;

internal static class MixArtwork
{
    public static byte[] Render(string s)
    {
        const int size = 256;
        var palette = Generated(s);
        var rng = new Random(BitConverter.ToInt32(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)), 0));
        var pts = palette.Select(c => (x: rng.NextDouble(), y: rng.NextDouble(), c)).ToArray();
        double fx = 2 + rng.NextDouble() * 3, fy = 2 + rng.NextDouble() * 3, amp = 0.06 + rng.NextDouble() * 0.06;
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double u = x / (double)size, v = y / (double)size;
                double wu = u + amp * Math.Sin(v * fy * Math.PI), wv = v + amp * Math.Cos(u * fx * Math.PI);
                double r = 0, g = 0, bl = 0, wsum = 0;
                foreach (var p in pts)
                {
                    double d = (wu - p.x) * (wu - p.x) + (wv - p.y) * (wv - p.y);
                    double w = 1.0 / Math.Pow(d + 0.0025, 1.6);
                    r += p.c.R * w; g += p.c.G * w; bl += p.c.B * w; wsum += w;
                }
                // subtle grain keeps large gradients from banding
                double n = (Noise(x, y) - 0.5) * 4;
                int i = (y * size + x) * 4;
                px[i] = (byte)Math.Clamp(bl / wsum + n, 0, 255);
                px[i + 1] = (byte)Math.Clamp(g / wsum + n, 0, 255);
                px[i + 2] = (byte)Math.Clamp(r / wsum + n, 0, 255);
                px[i + 3] = 255;
            }

        using var bitmap = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Opaque);
        System.Runtime.InteropServices.Marshal.Copy(px, 0, bitmap.GetPixels(), px.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static double Noise(int x, int y) { uint h = (uint)(x * 374761393 + y * 668265263); h = (h ^ (h >> 13)) * 1274126177; return (h & 0xFFFF) / 65535.0; }

    private static (byte R, byte G, byte B)[] Generated(string seed)
    {
        var rng = new Random(seed.Aggregate(17, (h, c) => h * 31 + c));
        double baseHue = rng.NextDouble() * 360;
        var hues = new[] { baseHue, baseHue + 25 + rng.NextDouble() * 20, baseHue - 25 - rng.NextDouble() * 20, baseHue + 160 + rng.NextDouble() * 40 };
        return hues.Select((h, i) => Hsl((h + 360) % 360, 0.55 + rng.NextDouble() * 0.3, i == 3 ? 0.6 : 0.42 + rng.NextDouble() * 0.2)).ToArray();
    }

    private static (byte R, byte G, byte B) Hsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        (double r, double g, double b) = h switch { < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x), < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x) };
        return ( (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

}
