using System.Buffers.Binary;

namespace VoiceRecorder.Files;

/// <summary>Reads how long a recording is, without decoding it.</summary>
public static class RecordingInfo
{
    /// <summary>Extensions the recordings list shows: this app's formats, and the common others.</summary>
    public static readonly IReadOnlySet<string> AudioExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".wav", ".m4a", ".opus", ".wma", ".mp3", ".flac", ".ogg", ".aac" };

    /// <summary>
    /// The length of the audio in <paramref name="path"/>, or null when it can't be told. WAV
    /// (including RF64, and a header whose sizes were never filled in) and Ogg Opus are read
    /// directly; anything else is asked of Media Foundation.
    /// </summary>
    public static TimeSpan? Duration(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".wav" => WavDuration(path),
                ".opus" or ".ogg" => OggOpusDuration(path) ?? MediaFoundationDuration(path),
                _ => MediaFoundationDuration(path),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Any file can sit in the folder, damaged or not; its length just isn't known.
            return null;
        }
    }

    internal static TimeSpan? WavDuration(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[12];
        if (f.Read(head) < 12) return null;
        var riff = System.Text.Encoding.ASCII.GetString(head[..4]);
        if (riff is not ("RIFF" or "RF64") || System.Text.Encoding.ASCII.GetString(head[8..12]) != "WAVE") return null;

        long? ds64Data = null;
        var byteRate = 0;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> body = stackalloc byte[16];
        while (f.Read(chunk) == 8)
        {
            var id = System.Text.Encoding.ASCII.GetString(chunk[..4]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var payload = f.Position;
            if (id == "ds64" && size >= 16)
            {
                f.ReadExactly(body);
                ds64Data = (long)BinaryPrimitives.ReadUInt64LittleEndian(body[8..]); // the data size
            }
            else if (id == "fmt " && size >= 16)
            {
                f.ReadExactly(body);
                byteRate = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
            }
            else if (id == "data")
            {
                if (byteRate <= 0) return null;
                var onDisk = f.Length - payload;
                long bytes = size == uint.MaxValue ? ds64Data ?? onDisk : size;
                return TimeSpan.FromSeconds((double)Math.Min(bytes, onDisk) / byteRate);
            }
            f.Position = payload + size + (size & 1);
        }
        return null;
    }

    /// <summary>
    /// Ogg Opus: the last page's granule position less the pre-skip, in 48 kHz units. Null for an
    /// Ogg file that isn't Opus.
    /// </summary>
    internal static TimeSpan? OggOpusDuration(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var first = new byte[Math.Min(f.Length, 512)];
        f.ReadExactly(first);
        if (first.Length < 47 || System.Text.Encoding.ASCII.GetString(first, 0, 4) != "OggS") return null;
        var bodyStart = 27 + first[26];
        if (bodyStart + 19 > first.Length || System.Text.Encoding.ASCII.GetString(first, bodyStart, 8) != "OpusHead") return null;
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(first.AsSpan(bodyStart + 10));

        // The last page is the last "OggS" that starts a whole page with a valid CRC: the bytes
        // "OggS" can also turn up inside compressed audio, and a cut-off file ends mid-page.
        var tailLength = (int)Math.Min(f.Length, 65536 + 27 + 255);
        var tail = new byte[tailLength];
        f.Position = f.Length - tailLength;
        f.ReadExactly(tail);
        for (var i = tailLength - 27; i >= 0; i--)
        {
            if (tail[i] != 'O' || tail[i + 1] != 'g' || tail[i + 2] != 'g' || tail[i + 3] != 'S') continue;
            var granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6));
            if (granule < 0 || !IsWholePage(tail.AsSpan(i))) continue; // -1: a page that completes no packet
            return TimeSpan.FromSeconds(Math.Max(0, granule - preSkip) / 48000.0);
        }
        return null;
    }

    /// <summary>True when <paramref name="data"/> starts with a complete Ogg page whose CRC matches.</summary>
    private static bool IsWholePage(ReadOnlySpan<byte> data)
    {
        if (data.Length < 27) return false;
        int segments = data[26];
        if (data.Length < 27 + segments) return false;
        var length = 27 + segments;
        foreach (var lace in data.Slice(27, segments)) length += lace;
        if (data.Length < length) return false;
        var page = data[..length].ToArray();
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(22));
        page.AsSpan(22, 4).Clear();
        return Encoders.OggPageWriter.Crc(page) == crc;
    }

    private static TimeSpan? MediaFoundationDuration(string path)
    {
        using var reader = new NAudio.Wave.MediaFoundationReader(path);
        return reader.TotalTime;
    }
}
