using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Melon.LocalClasses;

/// <summary>
/// Opens track files for decoding and serving. Windows Media Foundation (which NAudio's AudioFileReader uses, and so do
/// Windows clients) won't open a FLAC whose first audio frame starts past 4 MiB: it fails with 0xC00D36C4 "byte stream
/// type unsupported". That happens when the file embeds a huge cover (seen: 4–6 MB PNGs) or padding. For those files
/// the audio is read through a view of the file without its PICTURE and PADDING blocks; the audio bytes are untouched,
/// and seek tables stay valid because their offsets count from the first frame.
/// </summary>
public static class AudioFiles
{
    /// <summary>Largest first-frame offset Media Foundation accepts (measured: 4,194,281 opened, 4,194,329 didn't).</summary>
    private const long MediaFoundationLimit = 4L * 1024 * 1024 - 64;

    /// <summary>The file as a seekable read-only stream that Media Foundation can open (the file itself unless it needs trimming).</summary>
    public static Stream OpenRead(string path)
    {
        var header = FlacHeaderFor(path, out var audioOffset);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
        return header == null ? file : new FlacViewStream(header, file, audioOffset);
    }

    /// <summary>True if the file is a FLAC that Media Foundation can only open through <see cref="OpenRead"/>.</summary>
    public static bool NeedsTrim(string path) => FlacHeaderFor(path, out _) != null;

    /// <summary>A replacement for NAudio's AudioFileReader that also opens FLACs with oversized metadata.</summary>
    public static AudioReader OpenReader(string path) => new(path);

    /// <summary>
    /// Opens a track for one front-to-back decode (transcoding). Windows uses Media Foundation, which can't open Ogg
    /// Vorbis or Opus without an optional Store extension; those, and every file on Linux and macOS, go through FFmpeg.
    /// Float samples either way.
    /// </summary>
    public static WaveStream OpenDecoder(string path)
    {
        if (!OperatingSystem.IsWindows()) return OpenVisualReader(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".ogg" or ".oga" or ".opus" or ".ape" or ".wv") return new FfmpegAudioReader(path);
        try { return OpenReader(path); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidDataException or FormatException or ArgumentException)
        {
            return new FfmpegAudioReader(path);
        }
    }

    internal static bool RequiresOpusDecoder(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".opus" or ".caf" or ".ogg";

    /// <summary>Opens a track for sequential analysis and reports its decoded PCM length.</summary>
    public static WaveStream OpenVisualReader(string path)
    {
        if (OperatingSystem.IsWindows()) return RequiresOpusDecoder(path) ? new FfmpegAudioReader(path) : OpenReader(path);
        string extension = Path.GetExtension(path);
        if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".aiff", StringComparison.OrdinalIgnoreCase))
        {
            try { return OpenReader(path); }
            catch (DllNotFoundException)
            {
                // Some WAV encodings still make NAudio try the Windows ACM decoder.
            }
        }
        return new FfmpegAudioReader(path);
    }

    /// <summary>
    /// For a FLAC Media Foundation won't open, the metadata to put in front of the audio instead (STREAMINFO, SEEKTABLE,
    /// tags and cue sheet; never pictures or padding). Null when the file isn't such a FLAC. Two cases:
    /// <list type="bullet">
    /// <item>The audio starts too far in (see <see cref="MediaFoundationLimit"/>).</item>
    /// <item>The tag block's comment count doesn't match the comments it holds. Media Foundation rejects those with
    /// 0xC00D36C4 while ffmpeg plays them. ATL (the tag writer) has left files like that: two multi-value fields
    /// written, count two short. The tags go out with the count corrected.</item>
    /// </list>
    /// </summary>
    private static byte[]? FlacHeaderFor(string path, out long audioOffset)
    {
        audioOffset = 0;
        if (!path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
            var head = new byte[10];
            if (fs.Read(head, 0, 10) < 10) return null;
            long start = 0;
            if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                start = 10 + ((head[6] & 0x7f) << 21 | (head[7] & 0x7f) << 14 | (head[8] & 0x7f) << 7 | (head[9] & 0x7f));
            fs.Position = start;
            var magic = new byte[4];
            if (fs.Read(magic, 0, 4) < 4 || magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C') return null;

            var keep = new List<(int Type, byte[] Body)>();
            bool badTags = false;
            long pos = start + 4;
            var bh = new byte[4];
            while (true)
            {
                fs.Position = pos;
                if (fs.Read(bh, 0, 4) < 4) return null;
                int type = bh[0] & 0x7f;
                int len = bh[1] << 16 | bh[2] << 8 | bh[3];
                bool last = (bh[0] & 0x80) != 0;
                if (type is 0 or 3 or 4 or 5 && len <= 1024 * 1024)
                {
                    var body = new byte[len];
                    fs.ReadExactly(body);
                    if (type == 4 && RepairComments(body) is { } repaired) { body = repaired; badTags = true; }
                    keep.Add((type, body));
                }
                pos += 4 + len;
                if (last) break;
                if (pos >= fs.Length) return null;
            }
            if (pos <= MediaFoundationLimit && !badTags) return null;
            if (keep.Count == 0 || keep[0].Type != 0) return null; // STREAMINFO must come first
            audioOffset = pos;

            using var ms = new MemoryStream();
            ms.Write("fLaC"u8);
            for (int i = 0; i < keep.Count; i++)
            {
                var (type, body) = keep[i];
                ms.WriteByte((byte)(type | (i == keep.Count - 1 ? 0x80 : 0)));
                ms.WriteByte((byte)(body.Length >> 16)); ms.WriteByte((byte)(body.Length >> 8)); ms.WriteByte((byte)body.Length);
                ms.Write(body);
            }
            return ms.ToArray();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Checks a VORBIS_COMMENT block body (vendor string, comment count, then length-prefixed comments, little-endian).
    /// Null when it's well formed. When the count is wrong, a copy that holds every whole comment with the right count;
    /// bytes after the last whole comment are dropped. Null too when the block is too broken to tell (no vendor string).
    /// </summary>
    internal static byte[]? RepairComments(byte[] body)
    {
        if (body.Length < 8) return null;
        long vendor = BitConverter.ToUInt32(body, 0);
        if (4 + vendor + 4 > body.Length) return null;
        int countAt = 4 + (int)vendor;
        uint declared = BitConverter.ToUInt32(body, countAt);
        int p = countAt + 4;
        uint found = 0;
        while (p + 4 <= body.Length)
        {
            long len = BitConverter.ToUInt32(body, p);
            if (p + 4 + len > body.Length) break;
            p += 4 + (int)len;
            found++;
        }
        if (found == declared && p == body.Length) return null;
        var fixedBody = body[..p];
        BitConverter.GetBytes(found).CopyTo(fixedBody, countAt);
        return fixedBody;
    }

    /// <summary>
    /// Fixes a FLAC's tag block in place when its comment count is wrong (see <see cref="RepairComments"/>): only the
    /// 4-byte count changes, so nothing moves. Leaves the file alone when the block has stray bytes after the last
    /// comment, which can't be fixed without rewriting the file. True when it changed the file.
    /// </summary>
    public static bool RepairTagCountInPlace(string path)
    {
        if (!path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096);
            var head = new byte[10];
            if (fs.Read(head, 0, 10) < 10) return false;
            long start = 0;
            if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                start = 10 + ((head[6] & 0x7f) << 21 | (head[7] & 0x7f) << 14 | (head[8] & 0x7f) << 7 | (head[9] & 0x7f));
            fs.Position = start;
            var magic = new byte[4];
            if (fs.Read(magic, 0, 4) < 4 || magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C') return false;
            long pos = start + 4;
            var bh = new byte[4];
            while (pos + 4 <= fs.Length)
            {
                fs.Position = pos;
                fs.ReadExactly(bh);
                int type = bh[0] & 0x7f;
                int len = bh[1] << 16 | bh[2] << 8 | bh[3];
                if (type == 4)
                {
                    if (len > 16 * 1024 * 1024) return false;
                    var body = new byte[len];
                    fs.ReadExactly(body);
                    var fixedBody = RepairComments(body);
                    if (fixedBody == null || fixedBody.Length != body.Length) return false;
                    int countAt = 4 + (int)BitConverter.ToUInt32(body, 0);
                    fs.Position = pos + 4 + countAt;
                    fs.Write(fixedBody, countAt, 4);
                    return true;
                }
                if ((bh[0] & 0x80) != 0) return false;
                pos += 4 + len;
            }
            return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>A rebuilt FLAC header followed by the original file from its first audio frame.</summary>
    private sealed class FlacViewStream : Stream
    {
        private readonly byte[] _header;
        private readonly FileStream _file;
        private readonly long _audioOffset;
        private long _pos;

        public FlacViewStream(byte[] header, FileStream file, long audioOffset)
        {
            _header = header; _file = file; _audioOffset = audioOffset;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _header.Length + _file.Length - _audioOffset;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, Length); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int total = 0;
            if (_pos < _header.Length && buffer.Length > 0)
            {
                int n = (int)Math.Min(buffer.Length, _header.Length - _pos);
                _header.AsSpan((int)_pos, n).CopyTo(buffer);
                _pos += n; total += n; buffer = buffer[n..];
            }
            if (buffer.Length > 0 && _pos < Length)
            {
                _file.Position = _audioOffset + (_pos - _header.Length);
                int n = _file.Read(buffer);
                _pos += n; total += n;
            }
            return total;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < _header.Length) return Read(buffer.Span);
            if (buffer.Length == 0 || _pos >= Length) return 0;
            _file.Position = _audioOffset + (_pos - _header.Length);
            int n = await _file.ReadAsync(buffer, ct);
            _pos += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => Length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _file.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>
    /// Interleaved 32-bit float samples, like NAudio's AudioFileReader (which it is, for every file that doesn't need
    /// trimming). Length and Position are in bytes of float output.
    /// </summary>
    public sealed class AudioReader : WaveStream, ISampleProvider
    {
        private readonly AudioFileReader? _plain;
        private readonly StreamMediaFoundationReader? _mf;
        private readonly SampleChannel? _channel;
        private readonly Stream? _stream;
        private readonly int _sourceBytesPerFrame, _destBytesPerFrame;
        private readonly object _lock = new();

        public AudioReader(string path)
        {
            if (!NeedsTrim(path)) { _plain = new AudioFileReader(path); return; }
            var stream = _stream = OpenRead(path);
            try
            {
                _mf = new StreamMediaFoundationReader(stream);
                _channel = new SampleChannel(_mf, false);
                _sourceBytesPerFrame = _mf.WaveFormat.BlockAlign;
                _destBytesPerFrame = sizeof(float) * _channel.WaveFormat.Channels;
            }
            catch
            {
                _mf?.Dispose();
                stream.Dispose();
                throw;
            }
        }

        public override WaveFormat WaveFormat => _plain?.WaveFormat ?? _channel!.WaveFormat;

        public override long Length => _plain?.Length ?? _mf!.Length / _sourceBytesPerFrame * _destBytesPerFrame;

        public override long Position
        {
            get => _plain?.Position ?? _mf!.Position / _sourceBytesPerFrame * _destBytesPerFrame;
            set
            {
                if (_plain != null) { _plain.Position = value; return; }
                lock (_lock) _mf!.Position = value / _destBytesPerFrame * _sourceBytesPerFrame;
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (_plain != null) return _plain.Read(buffer, offset, count);
            lock (_lock) return _channel!.Read(buffer, offset, count);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_plain != null) return _plain.Read(buffer, offset, count);
            var wb = new WaveBuffer(buffer);
            return Read(wb.FloatBuffer, offset / 4, count / 4) * 4;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _plain?.Dispose();
                _mf?.Dispose();
                _stream?.Dispose(); // StreamMediaFoundationReader doesn't dispose the stream it was given
            }
            base.Dispose(disposing);
        }
    }
}
