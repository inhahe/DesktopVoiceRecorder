using System.Buffers.Binary;
using System.Reflection;
using Concentus;
using Concentus.Enums;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Encoders;

/// <summary>
/// Opus in an Ogg container (RFC 7845), encoded with Concentus, a managed port of libopus.
/// </summary>
/// <remarks>
/// <para>Audio is cut into 20 ms frames. Granule positions are in 48 kHz units whatever the input
/// rate, as Opus requires; every rate Opus accepts divides 48000, so the conversion is exact.</para>
/// <para>The encoder delays its output by its lookahead. The header's pre-skip tells decoders to drop
/// that much from the start, and <see cref="Finish"/> feeds enough silence to push the last real
/// samples out, then sets the final granule position to exactly the captured length so decoders drop
/// the padding again.</para>
/// <para>Ogg is a streaming container, so a take that is never finished still plays up to its last
/// page. A page is written about once a second for that reason.</para>
/// </remarks>
public sealed class OggOpusEncoder(AudioFormatSpec spec, string path) : IPcmEncoder
{
    private const int FrameMs = 20;
    private const int MaxPacketBytes = 4000;

    private readonly int _frameSize = spec.SampleRate / (1000 / FrameMs);
    private readonly int _toGranule = 48000 / spec.SampleRate;
    private FileStream? _file;
    private OggPageWriter? _ogg;
    private IOpusEncoder? _opus;
    private float[] _frame = [];
    private int _frameFill; // samples (not frames) in _frame
    private readonly byte[] _packet = new byte[MaxPacketBytes];
    private long _inputFrames;
    private long _encodedFrames;
    private int _lookahead;
    private int _framesSincePage;

    public string Path { get; } = path;

    public void Start()
    {
        if (!FormatCapabilities.OpusRates.Contains(spec.SampleRate))
            throw new ArgumentException($"Opus can't encode at {AudioFormatSpec.HzLabel(spec.SampleRate)}.");

        // Managed code only: a native opus.dll found on PATH could be any version, built any way.
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        var opus = OpusCodecFactory.CreateEncoder(spec.SampleRate, spec.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        opus.Bitrate = Math.Clamp(spec.BitrateKbps * 1000, 6000, 510000);
        opus.UseVBR = true;
        opus.Complexity = 10;
        _lookahead = opus.Lookahead;
        _opus = opus;
        _frame = new float[_frameSize * spec.Channels];

        var file = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        try
        {
            var ogg = new OggPageWriter(file, (uint)Random.Shared.Next());
            ogg.AddPacket(OpusHead(spec.Channels, (ushort)(_lookahead * _toGranule), spec.SampleRate), 0);
            ogg.FlushPage();
            ogg.AddPacket(OpusTags(opus.GetVersionString()), 0);
            ogg.FlushPage();
            file.Flush();
            _ogg = ogg;
            _file = file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public void Encode(ReadOnlySpan<float> interleaved)
    {
        if (_opus is null) throw new InvalidOperationException("Encoder not started.");
        _inputFrames += interleaved.Length / spec.Channels;
        Append(interleaved);
    }

    private void Append(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            var n = Math.Min(samples.Length, _frame.Length - _frameFill);
            samples[..n].CopyTo(_frame.AsSpan(_frameFill));
            _frameFill += n;
            samples = samples[n..];
            if (_frameFill == _frame.Length) EncodeFrame(lastGranule: null);
        }
    }

    /// <param name="lastGranule">For the final packet: the exact end position, which trims the padding.</param>
    private void EncodeFrame(long? lastGranule)
    {
        var length = _opus!.Encode(_frame, _frameSize, _packet, _packet.Length);
        _frameFill = 0;
        _encodedFrames += _frameSize;
        _ogg!.AddPacket(_packet.AsSpan(0, length), lastGranule ?? _encodedFrames * _toGranule);
        if (++_framesSincePage >= 1000 / FrameMs && lastGranule is null)
        {
            _framesSincePage = 0;
            _ogg.FlushPage();
            _file!.Flush(flushToDisk: true);
        }
    }

    public void Finish()
    {
        if (_ogg is null) return;
        try
        {
            // The last real sample leaves the encoder once `needed` frames have gone in. Pad with
            // silence until then; the frame that gets there carries the exact end position, which
            // is what tells decoders to drop the padding.
            var needed = _inputFrames + _lookahead;
            var end = needed * _toGranule;
            do
            {
                Array.Clear(_frame, _frameFill, _frame.Length - _frameFill);
                _frameFill = _frame.Length;
                var isLast = _encodedFrames + _frameSize >= needed;
                EncodeFrame(isLast ? end : null);
            }
            while (_encodedFrames < needed);
            _ogg.FlushPage(endOfStream: true);
            _file!.Flush();
        }
        finally
        {
            _ogg = null;
            _file?.Dispose();
            _file = null;
        }
    }

    public void Abort()
    {
        _ogg = null;
        try { _file?.Dispose(); } catch (IOException) { }
        _file = null;
        try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _file?.Dispose();

    /// <summary>The identification header (RFC 7845 §5.1), channel mapping family 0.</summary>
    internal static byte[] OpusHead(int channels, ushort preSkip, int inputRate)
    {
        var h = new byte[19];
        "OpusHead"u8.CopyTo(h);
        h[8] = 1; // version
        h[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), preSkip);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), (uint)inputRate);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(16), 0); // output gain
        h[18] = 0; // mapping family
        return h;
    }

    /// <summary>The comment header (RFC 7845 §5.2).</summary>
    internal static byte[] OpusTags(string vendor)
    {
        var app = Assembly.GetEntryAssembly()?.GetName();
        var comments = new List<string> { $"ENCODER=Voice Recorder {app?.Version?.ToString(3) ?? ""}".Trim() };
        var vendorBytes = System.Text.Encoding.UTF8.GetBytes(vendor);
        using var ms = new MemoryStream();
        ms.Write("OpusTags"u8);
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(n, (uint)vendorBytes.Length);
        ms.Write(n);
        ms.Write(vendorBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(n, (uint)comments.Count);
        ms.Write(n);
        foreach (var c in comments)
        {
            var b = System.Text.Encoding.UTF8.GetBytes(c);
            BinaryPrimitives.WriteUInt32LittleEndian(n, (uint)b.Length);
            ms.Write(n);
            ms.Write(b);
        }
        return ms.ToArray();
    }
}
