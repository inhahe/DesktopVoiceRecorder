using NAudio.Wave;
using VoiceRecorder.Files;

namespace VoiceRecorder.Playback;

/// <summary>
/// A WAV file's samples for playback, between the bounds <see cref="WavLayout"/> finds: so an RF64
/// file plays whole, and one whose header sizes were never filled in plays what is on disk.
/// </summary>
public sealed class WavReader : WaveStream
{
    private readonly Stream _file;
    private readonly WavLayout _layout;
    private readonly long _length;
    private long _position;

    private WavReader(Stream file, WavLayout layout, WaveFormat format)
    {
        _file = file;
        _layout = layout;
        WaveFormat = format;
        _length = layout.DataLength / format.BlockAlign * format.BlockAlign;
    }

    /// <summary>Opens <paramref name="path"/> if it is a WAV file this can read; null otherwise.</summary>
    public static WavReader? TryOpen(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        try
        {
            if (WavLayout.Read(file) is { } layout)
            {
                using var chunk = new BinaryReader(new MemoryStream(layout.FormatChunk));
                var format = WaveFormat.FromFormatChunk(chunk, layout.FormatChunk.Length);
                // PCM and float only, which the player reads as they are; a compressed WAV (ADPCM,
                // µ-law, MP3 inside) is left to Media Foundation, which decodes them.
                if (format.BlockAlign > 0 && IsPlain(layout.FormatChunk)) return new WavReader(file, layout, format);
            }
            file.Dispose();
            return null;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public override WaveFormat WaveFormat { get; }

    /// <summary>
    /// Whether the fmt chunk says integer PCM (1) or float (3). An extensible chunk (0xFFFE) holds
    /// the real tag as the first field of its subformat GUID, at byte 24.
    /// </summary>
    private static bool IsPlain(byte[] fmt)
    {
        var tag = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(fmt);
        if (tag == 0xFFFE && fmt.Length >= 40) tag = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(24));
        return tag is 1 or 3;
    }

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value / WaveFormat.BlockAlign * WaveFormat.BlockAlign, 0, _length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var block = WaveFormat.BlockAlign;
        var wanted = (int)Math.Min(buffer.Length / block * block, _length - _position);
        if (wanted <= 0) return 0;
        _file.Position = _layout.DataOffset + _position;
        var read = _file.ReadAtLeast(buffer[..wanted], wanted, throwOnEndOfStream: false) / block * block;
        _position += read;
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file.Dispose();
        base.Dispose(disposing);
    }
}
