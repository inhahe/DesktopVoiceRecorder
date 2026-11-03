using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;
using VoiceRecorder.Encoders;

namespace VoiceRecorder.Playback;

/// <summary>
/// Decodes an Ogg Opus file for playback: 32-bit float at 48 kHz (Opus decodes at that rate
/// whatever it was recorded at), from after the encoder's pre-skip to the end the last page's
/// granule position gives. Seekable to the sample. Not thread-safe: one reader at a time.
/// </summary>
/// <remarks>
/// Opening indexes the pages (their headers only), so a seek finds its page without reading the
/// audio before it. A file cut off mid-page (a take that never finished) ends at its last whole
/// page; a page whose CRC fails is skipped.
/// </remarks>
public sealed class OggOpusReader : WaveStream
{
    private const int Rate = 48000;

    /// <summary>What RFC 7845 asks a decoder to run before a seek point so its output has converged: 80 ms.</summary>
    private const int PreRoll = 3840;

    /// <summary>The longest Opus packet: 120 ms.</summary>
    private const int MaxPacketFrames = 5760;

    /// <param name="Offset">Where the page starts in the file.</param>
    /// <param name="Length">The whole page: header, lacing and body.</param>
    /// <param name="Granule">The granule position at the end of the last packet it completes; -1 if it completes none.</param>
    /// <param name="Continued">It starts with the rest of a packet from the page before.</param>
    private readonly record struct Page(long Offset, int Length, long Granule, bool Continued);

    private readonly Stream _file;
    private readonly List<Page> _pages = []; // audio pages only: after the headers
    private readonly int _channels;
    private readonly int _preSkip;
    private readonly long _frames; // output frames: the end granule less the pre-skip
    private readonly IOpusDecoder _decoder;
    private readonly WaveFormat _format;

    private int _nextPage;
    private readonly List<byte> _partial = []; // a packet whose start is on a page already read
    private bool _dropPartial; // the packet in _partial began before the point decoding started
    private readonly Queue<byte[]> _packets = new();
    private long _decodedGranule; // where the next packet's output starts, in granule units
    private readonly float[] _pcm;
    private int _pcmStart, _pcmCount; // decoded frames not yet read
    private long _position; // output frames read so far

    private OggOpusReader(Stream file, int channels, int preSkip, long endGranule, List<Page> pages)
    {
        _file = file;
        _channels = channels;
        _preSkip = preSkip;
        _pages = pages;
        _frames = Math.Max(0, endGranule - preSkip);
        // Managed code only, as the encoder: a native opus.dll found on PATH could be any version, built any way.
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        _decoder = OpusCodecFactory.CreateDecoder(Rate, channels);
        _format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, channels);
        _pcm = new float[MaxPacketFrames * channels];
        SeekTo(0);
    }

    /// <summary>
    /// Opens <paramref name="path"/> if it is Ogg Opus; null if it is another kind of file (Ogg
    /// Vorbis, say). Reads the whole file's page headers, so call it off the UI thread.
    /// </summary>
    /// <exception cref="NotSupportedException">Opus with more than two channels.</exception>
    public static OggOpusReader? TryOpen(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        try
        {
            if (TryOpen(file) is { } reader) return reader;
            file.Dispose();
            return null;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>As <see cref="TryOpen(string)"/>, over a stream it takes ownership of when it returns a reader.</summary>
    internal static OggOpusReader? TryOpen(Stream file)
    {
        var header = new byte[27 + 255];
        var pages = new List<Page>();
        int? channels = null;
        var preSkip = 0;
        var headerPackets = 0; // OpusHead, then OpusTags (which may span pages)
        uint serial = 0;
        long endGranule = 0;
        long offset = 0;
        var first = true;
        var resynced = false; // the page at offset was found by searching, not by following the last
        while (offset + 27 <= file.Length)
        {
            file.Position = offset;
            if (file.ReadAtLeast(header.AsSpan(0, 27), 27, throwOnEndOfStream: false) < 27) break;
            if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0)
            {
                // A damaged page header: the pages after it are found again rather than lost.
                if (first || NextCapture(file, offset + 1) is not (>= 0 and var next)) break;
                (offset, resynced) = (next, true);
                continue;
            }
            int segments = header[26];
            if (file.ReadAtLeast(header.AsSpan(27, segments), segments, throwOnEndOfStream: false) < segments) break;
            var body = 0;
            foreach (var lace in header.AsSpan(27, segments)) body += lace;
            var length = 27 + segments + body;
            if (offset + length > file.Length && !resynced) break; // cut off mid-page: what came before still plays
            if (resynced)
            {
                // "OggS" can also turn up inside compressed audio: only a whole page with a good CRC counts.
                if (offset + length > file.Length || !IsWholePage(file, offset, length))
                {
                    if (NextCapture(file, offset + 1) is not (>= 0 and var further)) break;
                    offset = further;
                    continue;
                }
                resynced = false;
            }

            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
            var granule = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(6));
            if (first)
            {
                serial = pageSerial;
                first = false;
            }
            if (pageSerial == serial)
            {
                if (headerPackets < 2)
                {
                    if (channels is null)
                    {
                        // The identification header is alone on the first page.
                        var head = new byte[Math.Min(body, 64)];
                        file.ReadExactly(head);
                        if (head.Length < 19 || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8)) return null;
                        channels = head[9];
                        preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
                        if (channels is < 1 or > 2) throw new NotSupportedException($"Opus with {channels} channels");
                    }
                    foreach (var lace in header.AsSpan(27, segments))
                        if (lace < 255) headerPackets++;
                }
                else
                {
                    pages.Add(new Page(offset, length, granule, (header[5] & 0x01) != 0));
                    if (granule >= 0) endGranule = granule;
                }
            }
            offset += length;
        }
        if (channels is null) return null;
        return new OggOpusReader(file, channels.Value, preSkip, endGranule, pages);
    }

    /// <summary>Where the next "OggS" at or after <paramref name="from"/> starts, or -1.</summary>
    private static long NextCapture(Stream file, long from)
    {
        var buffer = new byte[1 << 16];
        for (var at = from; at < file.Length; at += buffer.Length - 3)
        {
            file.Position = at;
            var n = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var i = buffer.AsSpan(0, n).IndexOf("OggS"u8);
            if (i >= 0) return at + i;
            if (n < buffer.Length) break;
        }
        return -1;
    }

    /// <summary>Whether the <paramref name="length"/> bytes at <paramref name="offset"/> are a page whose CRC matches.</summary>
    private static bool IsWholePage(Stream file, long offset, int length)
    {
        var page = new byte[length];
        file.Position = offset;
        if (file.ReadAtLeast(page, length, throwOnEndOfStream: false) < length) return false;
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(22));
        page.AsSpan(22, 4).Clear();
        return OggPageWriter.Crc(page) == crc;
    }

    public override WaveFormat WaveFormat => _format;

    public override long Length => _frames * _channels * sizeof(float);

    public override long Position
    {
        get => _position * _channels * sizeof(float);
        set => SeekTo(Math.Clamp(value / (_channels * sizeof(float)), 0, _frames));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var output = MemoryMarshal.Cast<byte, float>(buffer[..(buffer.Length / (_channels * sizeof(float)) * _channels * sizeof(float))]);
        var written = 0; // frames
        var wanted = output.Length / _channels;
        while (written < wanted && _position < _frames)
        {
            if (_pcmCount == 0 && !DecodeNext()) break;
            var n = (int)Math.Min(Math.Min(_pcmCount, wanted - written), _frames - _position);
            _pcm.AsSpan(_pcmStart * _channels, n * _channels).CopyTo(output[(written * _channels)..]);
            _pcmStart += n;
            _pcmCount -= n;
            _position += n;
            written += n;
        }
        return written * _channels * sizeof(float);
    }

    /// <summary>
    /// Starts decoding so that the next read returns output frame <paramref name="frame"/>: from the
    /// latest page that starts a fresh packet at least <see cref="PreRoll"/> before it, discarding
    /// what comes before the frame.
    /// </summary>
    private void SeekTo(long frame)
    {
        var target = frame + _preSkip; // in granule units
        var start = 0;
        for (var i = _pages.Count - 1; i > 0; i--)
        {
            if (_pages[i].Continued || _pages[i - 1].Granule < 0) continue;
            if (_pages[i - 1].Granule <= target - PreRoll)
            {
                start = i;
                break;
            }
        }
        _decoder.ResetState();
        _nextPage = start;
        _decodedGranule = start == 0 ? 0 : _pages[start - 1].Granule;
        _packets.Clear();
        _partial.Clear();
        _dropPartial = false;
        _pcmStart = _pcmCount = 0;
        _position = frame;
    }

    /// <summary>Decodes the next packet into the output buffer, less what lies before the position; false at the end.</summary>
    private bool DecodeNext()
    {
        while (true)
        {
            while (_packets.Count == 0)
            {
                if (_nextPage >= _pages.Count) return false;
                ReadPage(_pages[_nextPage++]);
            }
            var packet = _packets.Dequeue();
            int frames;
            try
            {
                frames = _decoder.Decode(packet, _pcm, MaxPacketFrames, false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                continue; // a damaged packet: play on from the next
            }
            var from = _decodedGranule;
            _decodedGranule += frames;
            var skip = (int)Math.Clamp(_position + _preSkip - from, 0, frames);
            if (skip == frames) continue; // all before the position: pre-roll, or pre-skip
            _pcmStart = skip;
            _pcmCount = frames - skip;
            return true;
        }
    }

    /// <summary>Splits a page into packets, joining one that runs on from the page before.</summary>
    private void ReadPage(Page page)
    {
        var data = new byte[page.Length];
        _file.Position = page.Offset;
        _file.ReadExactly(data);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(22));
        data.AsSpan(22, 4).Clear();
        if (OggPageWriter.Crc(data) != crc)
        {
            // Damaged: lose its packets, and whatever ran on into it.
            _partial.Clear();
            _dropPartial = true;
            return;
        }

        int segments = data[26];
        var body = 27 + segments;
        if (page.Continued)
        {
            // The rest of a packet whose start wasn't read (lost with a damaged page) can't decode.
            if (_partial.Count == 0) _dropPartial = true;
        }
        else
        {
            // A fresh start: a packet left unfinished on the page before never will be.
            _partial.Clear();
            _dropPartial = false;
        }
        for (var s = 0; s < segments; s++)
        {
            int lace = data[27 + s];
            _partial.AddRange(data.AsSpan(body, lace));
            body += lace;
            if (lace == 255) continue;
            if (!_dropPartial && _partial.Count > 0) _packets.Enqueue([.. _partial]);
            _partial.Clear();
            _dropPartial = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file.Dispose();
            _decoder.Dispose();
        }
        base.Dispose(disposing);
    }
}
