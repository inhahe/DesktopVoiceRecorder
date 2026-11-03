using System.Buffers.Binary;
using VoiceRecorder.Encoders;

namespace VoiceRecorder.Files;

/// <summary>
/// Makes a recording cut off mid-take (or finished in a hurry) whole, so every player reads it
/// with its length: a WMA whose header still holds the placeholder written at the start, an M4A
/// left in fragments, a WAV whose sizes were never filled in. This app plays them as they are;
/// other players may not. Which recordings need it is <see cref="RecordingInfo.Inspect"/>'s
/// <see cref="RecordingInfo.Inspection.Unfinished"/>.
/// </summary>
public static class RecordingRepair
{
    /// <summary>Free space to leave on the drive beyond the copy itself: a take may be recording to it.</summary>
    private const long SpareBytes = 64L << 20;

    /// <summary>How far the copy's length may stray from the recording's: an AAC frame or two of priming and padding.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(0.1);

    /// <summary>
    /// Writes <paramref name="path"/> made whole to <paramref name="output"/>, leaving the
    /// recording itself as it is, and checks the copy reads back, as the recording's own type, as a
    /// finished recording as long as the recording; why it couldn't, or null. On failure nothing is
    /// left at <paramref name="output"/>. Waits on the drive: not for the UI thread.
    /// </summary>
    public static string? WriteRepaired(string path, string output)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            var before = RecordingInfo.Inspect(path);
            if (!before.Unfinished || before.Duration is not { } length) return "it doesn't need repairing, or can't be read";
            var size = new FileInfo(path).Length;
            var free = StorageInfo.FreeBytes(Path.GetDirectoryName(output)!);
            if (free < size + SpareBytes) return $"only {StorageInfo.FormatBytes(free)} free, too little for the copy";

            var problem = ext switch
            {
                ".wma" => Wma(path, output),
                ".m4a" or ".mp4" => Mp4(path, output, length),
                ".wav" => Wav(path, output),
                _ => "only WMA, M4A and WAV recordings can be repaired",
            };
            problem ??= RecordingInfo.Inspect(output, ext) switch
            {
                { Unfinished: true } => "the repaired copy still reads as unfinished",
                { Duration: null } => "the repaired copy can't be read back",
                { Duration: { } copied } when (copied - length).Duration() > Tolerance =>
                    $"the repaired copy is {copied.TotalSeconds:F2} s long, the recording {length.TotalSeconds:F2} s",
                _ => null,
            };
            if (problem is not null) TryDelete(output);
            return problem;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Runtime.InteropServices.COMException)
        {
            TryDelete(output);
            return e.Message;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover copy: the recordings list removes it later (it isn't audio it lists).
        }
    }

    /// <summary>The file read through its corrected header (<see cref="AsfPackets.OpenRepaired"/>), written out.</summary>
    private static string? Wma(string path, string output)
    {
        using var view = AsfPackets.OpenRepaired(path);
        if (view is null) return "its packets can't be read";
        using var copy = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);
        view.CopyTo(copy);
        copy.Flush(flushToDisk: true);
        return null;
    }

    /// <summary>A plain MP4 of the fragments, written straight to the copy (<see cref="Mp4Remux.WritePlain"/>).</summary>
    private static string? Mp4(string path, string output, TimeSpan length)
    {
        int rate;
        using (var reader = new NAudio.Wave.MediaFoundationReader(path)) rate = reader.WaveFormat.SampleRate;
        return Mp4Remux.WritePlain(path, output, length, rate);
    }

    /// <summary>A copy with both sizes filled in, ending after its last whole frame.</summary>
    private static string? Wav(string path, string output)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (WavLayout.Read(f) is not { IsRf64: false } layout) return "it isn't a WAV this app can repair";
        var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(layout.FormatChunk.AsSpan(12));
        var data = blockAlign > 0 ? layout.DataLength / blockAlign * blockAlign : layout.DataLength;
        if (layout.DataOffset + data - 8 > uint.MaxValue - 1) return "it is too long for a plain WAV";
        var header = new byte[layout.DataOffset];
        f.Position = 0;
        f.ReadExactly(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(layout.DataOffset + data + (data & 1) - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan((int)layout.DataOffset - 4), (uint)data);
        using var copy = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);
        copy.Write(header);
        var buffer = new byte[1 << 16];
        for (long left = data; left > 0;)
        {
            var n = f.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (n <= 0) throw new IOException("The recording ended sooner than its header said.");
            copy.Write(buffer, 0, n);
            left -= n;
        }
        if ((data & 1) != 0) copy.WriteByte(0); // a chunk is padded to an even length
        copy.Flush(flushToDisk: true);
        return null;
    }
}
