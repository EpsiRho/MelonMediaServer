using System.Collections.Concurrent;
using System.Security.Cryptography;
using SkiaSharp;

namespace MelonWebApi.Services;

/// <summary>
/// Smaller copies of animated artwork, as GIFs, for list and grid sizes: a 900 px, 22 MB GIF shown in a 150 pt tile
/// doesn't need to be downloaded whole. Skia can read GIF and WebP animations but has no animated encoder, so this
/// writes the GIF itself: each frame is decoded (composited the way a viewer would show it), scaled down, given its
/// own 256-colour palette (median cut) and LZW-compressed. Frames after the first only store the rectangle that
/// changed. Made once per picture and size, then kept in the art resize cache on disk.
/// </summary>
internal static class GifEncoder
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _inflight = new();
    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "MelonArtCache");

    /// <summary>The animation fitted within size×size as a GIF (cached), or null when it can't be made (send the original).</summary>
    public static async Task<byte[]?> Fit(byte[] source, int size)
    {
        var key = $"{Convert.ToHexString(SHA1.HashData(source))[..20]}_{size}_anim";
        var path = Path.Combine(Dir, key + ".gif");
        if (File.Exists(path))
        {
            try
            {
                var hit = await File.ReadAllBytesAsync(path);
                try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
                return hit;
            }
            catch { }
        }
        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<byte[]?>>(() => Task.Run(() => Make(source, size, path))));
        try { return await lazy.Value; }
        finally { if (lazy.Value.IsCompleted) _inflight.TryRemove(key, out _); }
    }

    private static byte[]? Make(byte[] source, int size, string path)
    {
        try
        {
            using var data = SKData.CreateCopy(source);
            using var codec = SKCodec.Create(data);
            if (codec == null || codec.FrameCount <= 1) return null;
            var info = codec.Info;
            if (Math.Max(info.Width, info.Height) <= size) return null;
            double k = (double)size / Math.Max(info.Width, info.Height);
            int w = Math.Max(1, (int)Math.Round(info.Width * k)), h = Math.Max(1, (int)Math.Round(info.Height * k));

            var frames = codec.FrameInfo;
            var full = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var canvasBmp = new SKBitmap(full);
            using var small = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));

            using var ms = new MemoryStream();
            var gif = new Writer(ms, w, h);
            byte[]? previous = null;
            bool anyAlpha = false;

            for (int i = 0; i < frames.Length; i++)
            {
                var fi = frames[i];
                // Decode on top of the previous frame when Skia allows it (cheap); otherwise let Skia rebuild this
                // frame from what it depends on.
                bool usePrior = i > 0 && fi.RequiredFrame != -1 && fi.RequiredFrame <= i - 1
                                && frames[i - 1].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious;
                var opts = usePrior ? new SKCodecOptions(i, i - 1) : new SKCodecOptions(i);
                if (!usePrior) canvasBmp.Erase(SKColors.Transparent);
                var r = codec.GetPixels(full, canvasBmp.GetPixels(), opts);
                if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    if (!usePrior) return null;
                    canvasBmp.Erase(SKColors.Transparent);
                    r = codec.GetPixels(full, canvasBmp.GetPixels(), new SKCodecOptions(i));
                    if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
                }
                if (!canvasBmp.ScalePixels(small, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))) return null;
                var rgba = small.Bytes;
                if (i == 0) for (int p = 3; p < rgba.Length; p += 4) if (rgba[p] < 128) { anyAlpha = true; break; }

                // With no transparency, later frames only store what changed and leave the rest in place.
                int x0 = 0, y0 = 0, x1 = w, y1 = h;
                if (!anyAlpha && previous != null && !ChangedRect(previous, rgba, w, h, out x0, out y0, out x1, out y1))
                { x0 = 0; y0 = 0; x1 = 1; y1 = 1; } // nothing changed: a 1×1 frame keeps the timing
                int delay = Math.Max(2, (int)Math.Round((fi.Duration <= 10 ? 100 : fi.Duration) / 10.0));
                gif.Frame(rgba, w, x0, y0, x1 - x0, y1 - y0, delay, anyAlpha);
                previous = rgba;
            }
            gif.End();
            var bytes = ms.ToArray();
            try
            {
                Directory.CreateDirectory(Dir);
                var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
                File.WriteAllBytes(part, bytes);
                File.Move(part, path, true);
            }
            catch { }
            return bytes;
        }
        catch (Exception e)
        {
            Serilog.Log.Warning($"[MWAPI] Animated art resize to {size}px failed, sending original: {e.Message}");
            return null;
        }
    }

    private static bool ChangedRect(byte[] a, byte[] b, int w, int h, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = w; y0 = h; x1 = 0; y1 = 0;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int p = row + x * 4;
                if (Math.Abs(a[p] - b[p]) + Math.Abs(a[p + 1] - b[p + 1]) + Math.Abs(a[p + 2] - b[p + 2]) <= 6) continue;
                if (x < x0) x0 = x; if (x >= x1) x1 = x + 1;
                if (y < y0) y0 = y; if (y >= y1) y1 = y + 1;
            }
        }
        return x1 > x0 && y1 > y0;
    }

    /// <summary>A GIF89a stream: header, then frames with their own palettes, then the trailer.</summary>
    private sealed class Writer
    {
        private readonly Stream s;
        public Writer(Stream s, int w, int h)
        {
            this.s = s;
            s.Write("GIF89a"u8);
            U16(w); U16(h);
            s.WriteByte(0x00); // no global colour table
            s.WriteByte(0); s.WriteByte(0);
            // Loop forever (NETSCAPE2.0).
            s.Write([0x21, 0xFF, 0x0B]); s.Write("NETSCAPE2.0"u8); s.Write([0x03, 0x01, 0x00, 0x00, 0x00]);
        }

        private void U16(int v) { s.WriteByte((byte)(v & 0xFF)); s.WriteByte((byte)(v >> 8)); }

        public void Frame(byte[] rgba, int stride, int fx, int fy, int fw, int fh, int delayCs, bool transparent)
        {
            var (palette, indices, transIndex) = Quantize(rgba, stride, fx, fy, fw, fh, transparent);
            // Graphic control: disposal 2 (clear) for transparent art, 1 (keep) otherwise.
            s.Write([0x21, 0xF9, 0x04]);
            byte flags = (byte)(((transparent ? 2 : 1) << 2) | (transIndex >= 0 ? 1 : 0));
            s.WriteByte(flags); U16(delayCs); s.WriteByte((byte)Math.Max(0, transIndex)); s.WriteByte(0);
            // Image descriptor with a 256-entry local colour table.
            s.WriteByte(0x2C); U16(fx); U16(fy); U16(fw); U16(fh);
            s.WriteByte(0x80 | 0x07);
            s.Write(palette);
            Lzw(indices, 8);
        }

        public void End() => s.WriteByte(0x3B);

        /// <summary>Median cut to at most 255 colours (one index kept for transparency), then nearest-colour mapping.</summary>
        private static (byte[] Palette, byte[] Indices, int Trans) Quantize(byte[] rgba, int stride, int fx, int fy, int fw, int fh, bool transparent)
        {
            // Histogram of 5-bit-per-channel colours.
            var counts = new Dictionary<int, int>();
            for (int y = fy; y < fy + fh; y++)
                for (int x = fx; x < fx + fw; x++)
                {
                    int p = (y * stride + x) * 4;
                    if (transparent && rgba[p + 3] < 128) continue;
                    int c = (rgba[p] >> 3) << 10 | (rgba[p + 1] >> 3) << 5 | (rgba[p + 2] >> 3);
                    counts[c] = counts.TryGetValue(c, out var n) ? n + 1 : 1;
                }
            var colours = MedianCut(counts.Select(kv => (kv.Key, kv.Value)).ToList(), transparent ? 255 : 256);
            int trans = transparent ? colours.Count : -1;
            var palette = new byte[256 * 3];
            for (int i = 0; i < colours.Count; i++) { palette[i * 3] = colours[i].R; palette[i * 3 + 1] = colours[i].G; palette[i * 3 + 2] = colours[i].B; }

            var lookup = new Dictionary<int, byte>();
            var indices = new byte[fw * fh];
            int o = 0;
            for (int y = fy; y < fy + fh; y++)
                for (int x = fx; x < fx + fw; x++, o++)
                {
                    int p = (y * stride + x) * 4;
                    if (transparent && rgba[p + 3] < 128) { indices[o] = (byte)trans; continue; }
                    int c = (rgba[p] >> 3) << 10 | (rgba[p + 1] >> 3) << 5 | (rgba[p + 2] >> 3);
                    if (!lookup.TryGetValue(c, out var idx))
                    {
                        int r = rgba[p], g = rgba[p + 1], b = rgba[p + 2], best = 0, bestD = int.MaxValue;
                        for (int i = 0; i < colours.Count; i++)
                        {
                            int dr = r - colours[i].R, dg = g - colours[i].G, db = b - colours[i].B;
                            int d = dr * dr * 2 + dg * dg * 4 + db * db * 3;
                            if (d < bestD) { bestD = d; best = i; }
                        }
                        lookup[c] = idx = (byte)best;
                    }
                    indices[o] = idx;
                }
            return (palette, indices, trans);
        }

        private sealed class Box
        {
            public readonly List<(int C, int N)> Items;
            public readonly long Score;
            public readonly int Channel;
            public Box(List<(int C, int N)> items)
            {
                Items = items;
                long n = 0;
                Span<int> lo = stackalloc int[] { 31, 31, 31 }, hi = stackalloc int[] { 0, 0, 0 };
                foreach (var (c, cnt) in items)
                {
                    n += cnt;
                    for (int ch = 0; ch < 3; ch++) { int v = (c >> (10 - ch * 5)) & 31; if (v < lo[ch]) lo[ch] = v; if (v > hi[ch]) hi[ch] = v; }
                }
                int best = 0;
                for (int ch = 1; ch < 3; ch++) if (hi[ch] - lo[ch] > hi[best] - lo[best]) best = ch;
                Channel = best;
                Score = items.Count < 2 ? 0 : (long)(hi[best] - lo[best]) * n;
            }
        }

        private static List<(byte R, byte G, byte B)> MedianCut(List<(int C, int N)> hist, int max)
        {
            if (hist.Count == 0) return [(0, 0, 0)];
            var boxes = new List<Box> { new(hist) };
            while (boxes.Count < max)
            {
                // Split the box with the widest channel range, weighted by how many pixels it holds.
                int pick = -1; long bestScore = 0;
                for (int i = 0; i < boxes.Count; i++) if (boxes[i].Score > bestScore) { bestScore = boxes[i].Score; pick = i; }
                if (pick < 0) break;
                var box = boxes[pick].Items;
                int shift = 10 - boxes[pick].Channel * 5;
                box.Sort((a, b) => ((a.C >> shift) & 31).CompareTo((b.C >> shift) & 31));
                long total = 0; foreach (var e in box) total += e.N;
                long acc = 0; int cut = box.Count - 1;
                for (int i = 0; i < box.Count - 1; i++) { acc += box[i].N; if (acc * 2 >= total) { cut = i + 1; break; } }
                boxes[pick] = new Box(box.GetRange(0, cut));
                boxes.Add(new Box(box.GetRange(cut, box.Count - cut)));
            }
            return boxes.Select(bx =>
            {
                long n = 0, r = 0, g = 0, b = 0;
                foreach (var (c, cnt) in bx.Items) { n += cnt; r += ((c >> 10) & 31) * cnt; g += ((c >> 5) & 31) * cnt; b += (c & 31) * cnt; }
                n = Math.Max(1, n);
                return ((byte)(r * 255 / (31 * n)), (byte)(g * 255 / (31 * n)), (byte)(b * 255 / (31 * n)));
            }).ToList();
        }

        /// <summary>GIF's variable-width LZW, written in 255-byte sub-blocks.</summary>
        private void Lzw(byte[] indices, int minCodeSize)
        {
            s.WriteByte((byte)minCodeSize);
            int clear = 1 << minCodeSize, eoi = clear + 1;
            int codeSize = minCodeSize + 1, next = eoi + 1;
            var dict = new Dictionary<int, int>();
            var block = new byte[255]; int blockLen = 0;
            int bitBuf = 0, bitCount = 0;

            void Emit(int code)
            {
                bitBuf |= code << bitCount; bitCount += codeSize;
                while (bitCount >= 8)
                {
                    block[blockLen++] = (byte)(bitBuf & 0xFF); bitBuf >>= 8; bitCount -= 8;
                    if (blockLen == 255) { s.WriteByte(255); s.Write(block, 0, 255); blockLen = 0; }
                }
            }

            Emit(clear);
            int prefix = indices.Length > 0 ? indices[0] : 0;
            for (int i = 1; i < indices.Length; i++)
            {
                int c = indices[i];
                int key = (prefix << 8) | c;
                if (dict.TryGetValue(key, out var code)) { prefix = code; continue; }
                Emit(prefix);
                if (next < 4096)
                {
                    dict[key] = next++;
                    if (next > (1 << codeSize) && codeSize < 12) codeSize++;
                }
                else
                {
                    Emit(clear);
                    dict.Clear(); codeSize = minCodeSize + 1; next = eoi + 1;
                }
                prefix = c;
            }
            Emit(prefix);
            Emit(eoi);
            if (bitCount > 0) { block[blockLen++] = (byte)(bitBuf & 0xFF); if (blockLen == 255) { s.WriteByte(255); s.Write(block, 0, 255); blockLen = 0; } }
            if (blockLen > 0) { s.WriteByte((byte)blockLen); s.Write(block, 0, blockLen); }
            s.WriteByte(0);
        }
    }
}
