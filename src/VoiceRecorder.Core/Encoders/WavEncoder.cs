using VoiceRecorder.Audio;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Encoders;

/// <summary>
/// Lossless PCM to .wav, 16- or 24-bit.
/// </summary>
/// <remarks>
/// A take that never reaches <see cref="Finish"/> (the app killed, the PC losing power) must still
/// open. So the header is written complete at <see cref="Start"/> with its sizes marked unknown, and
/// is rewritten with the true sizes about once a second while recording, flushing the file each
/// time. A reader that trusts the sizes then loses at most the last second; ffmpeg and libsndfile,
/// which read an unknown size as "to the end of the file", lose nothing during the first second.
/// </remarks>
public sealed class WavEncoder(AudioFormatSpec spec, string path) : IPcmEncoder
{
    private readonly int _bits = spec.BitDepth == 24 ? 24 : 16;
    private FileStream? _file;
    private byte[] _buffer = [];
    private long _dataBytes;
    private long _bytesSinceRefresh;

    public string Path { get; } = path;

    /// <summary>Bytes of audio written so far.</summary>
    public long DataBytes => _dataBytes;

    private long RefreshIntervalBytes => (long)spec.SampleRate * spec.Channels * (_bits / 8);

    public void Start()
    {
        var file = new FileStream(Path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        try
        {
            file.Write(WavHeader.Build(spec.SampleRate, spec.Channels, _bits, dataBytes: null));
            file.Flush(flushToDisk: false);
        }
        catch
        {
            file.Dispose();
            throw;
        }
        _file = file;
    }

    public void Encode(ReadOnlySpan<float> interleaved)
    {
        var file = _file ?? throw new InvalidOperationException("Encoder not started.");
        var bytes = interleaved.Length * (_bits / 8);
        if (_buffer.Length < bytes) _buffer = new byte[Math.Max(bytes, _buffer.Length * 2)];
        if (_bits == 24) SampleConvert.ToPcm24(interleaved, _buffer);
        else SampleConvert.ToPcm16(interleaved, _buffer);
        file.Write(_buffer, 0, bytes);
        _dataBytes += bytes;
        _bytesSinceRefresh += bytes;
        if (_bytesSinceRefresh >= RefreshIntervalBytes)
        {
            _bytesSinceRefresh = 0;
            WriteHeader(file);
        }
    }

    public void Finish()
    {
        var file = _file;
        if (file is null) return;
        _file = null;
        try
        {
            // An odd-sized data chunk is followed by a pad byte (24-bit mono can be odd).
            if ((_dataBytes & 1) != 0)
            {
                file.Seek(0, SeekOrigin.End);
                file.WriteByte(0);
            }
            WriteHeader(file);
        }
        finally
        {
            file.Dispose();
        }
    }

    public void Abort()
    {
        try { _file?.Dispose(); } catch (IOException) { }
        _file = null;
        try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _file?.Dispose();

    /// <summary>Rewrites the header with the sizes so far and puts the write position back at the end.</summary>
    private void WriteHeader(FileStream file)
    {
        var end = file.Position;
        file.Seek(0, SeekOrigin.Begin);
        file.Write(WavHeader.Build(spec.SampleRate, spec.Channels, _bits, _dataBytes));
        file.Seek(end, SeekOrigin.Begin);
        file.Flush(flushToDisk: false);
    }
}
