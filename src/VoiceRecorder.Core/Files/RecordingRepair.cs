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
    /// <summary>
    /// Writes <paramref name="path"/> made whole to <paramref name="output"/>, leaving the
    /// recording itself as it is, and checks the result plays; why it couldn't, or null. Waits on
    /// the drive: not for the UI thread.
    /// </summary>
    public static string? WriteRepaired(string path, string output)
    {
        try
        {
            var problem = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".wma" => Wma(path, output),
                ".m4a" or ".mp4" => Mp4(path, output),
                ".wav" => Wav(path, output),
                _ => "only WMA, M4A and WAV recordings can be repaired",
            };
            if (problem is not null) return problem;
            return RecordingInfo.Inspect(output) is { Unfinished: false, Duration: { } length } && length > TimeSpan.Zero
                ? null
                : "the repaired copy didn't read back as a whole recording";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Runtime.InteropServices.COMException)
        {
            return e.Message;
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

    /// <summary>A copy rewritten as a plain MP4 (<see cref="Mp4Remux"/>), checked against the length its fragments give.</summary>
    private static string? Mp4(string path, string output)
    {
        var recorded = Mp4Fragments.Duration(path);
        if (recorded is null) return "it has no whole fragment to keep";
        int rate;
        using (var reader = new NAudio.Wave.MediaFoundationReader(path)) rate = reader.WaveFormat.SampleRate;
        File.Copy(path, output, overwrite: true);
        return Mp4Remux.ToPlain(output, recorded.Value, rate);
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
