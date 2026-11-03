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
    /// directly; anything else is asked of Media Foundation, and an MP4 or WMA it gives no length
    /// (one cut off mid-recording) is measured from its data: its fragments, its packets.
    /// </summary>
    public static TimeSpan? Duration(string path) => Inspect(path).Duration;

    /// <summary>
    /// What the recordings list shows of a recording: its length (null when it can't be told), and
    /// whether it was left unfinished: cut off mid-take, or finished in a hurry. This app plays such
    /// a file, but other players may not, or not all of it; <see cref="RecordingRepair"/> makes it whole.
    /// </summary>
    public readonly record struct Inspection(TimeSpan? Duration, bool Unfinished);

    /// <summary>
    /// The length of the audio in <paramref name="path"/> (see <see cref="Duration"/>), and whether
    /// it is unfinished: a WAV whose sizes were never filled in, an M4A in fragments, a WMA whose
    /// header has no length; one with audio to keep, which a repair can make whole. Any file can sit
    /// in the folder, damaged or not: a file that can't be read is of unknown length, not an error.
    /// </summary>
    /// <param name="asExtension">Read it as this type (".wav", say) rather than by its own extension: a repair's copy, named <c>.repairing</c> until it takes the recording's place.</param>
    public static Inspection Inspect(string path, string? asExtension = null)
    {
        try
        {
            switch ((asExtension ?? Path.GetExtension(path)).ToLowerInvariant())
            {
                case ".wav":
                {
                    using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return WavLayout.Read(f) is { } wav
                        ? new(TimeSpan.FromSeconds((double)wav.DataLength / wav.ByteRate), !wav.SizesRight && !wav.IsRf64)
                        : new(null, false);
                }
                case ".opus" or ".ogg":
                    return new(OggOpusDuration(path) ?? MediaFoundationDuration(path), false);
                // Media Foundation's 0 for these means "doesn't know" (a take cut off mid-way): the
                // data says, or the length is unknown, never 0.
                case ".m4a" or ".mp4":
                {
                    // The fragments are only measured when Media Foundation doesn't know the length:
                    // otherwise the walk reads box headers, not a finished file's whole index.
                    var d = MediaFoundationDuration(path);
                    var known = d > TimeSpan.Zero;
                    var (measured, fragmented) = Mp4Fragments.Read(path, measure: !known);
                    var length = known ? d : measured;
                    return new(length, fragmented && length is not null);
                }
                case ".wma":
                {
                    var d = MediaFoundationDuration(path);
                    if (d > TimeSpan.Zero) return new(d, false);
                    var measured = AsfPackets.Duration(path);
                    return new(measured, measured is not null);
                }
                default:
                    return new(MediaFoundationDuration(path), false);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new(null, false);
        }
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

    private static TimeSpan MediaFoundationDuration(string path)
    {
        using var reader = new NAudio.Wave.MediaFoundationReader(path);
        return reader.TotalTime;
    }

    /// <summary>
    /// The length of a recording cut off mid-take, whose header was never told it, measured from
    /// the data on disk: an MP4's fragments, a WMA's packets. Null for other types, or when the
    /// data doesn't say. For the files Media Foundation reports as 0 long.
    /// </summary>
    internal static TimeSpan? FromData(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".m4a" or ".mp4" => Mp4Fragments.Duration(path),
        ".wma" => AsfPackets.Duration(path),
        _ => null,
    };
}
