using System.Buffers.Binary;

namespace VoiceRecorder.Tests;

/// <summary>Signals and file helpers shared by the tests.</summary>
internal static class TestAudio
{
    /// <summary>Interleaved sine of <paramref name="frames"/> frames, the same in every channel.</summary>
    /// <summary>
    /// How long <paramref name="path"/> is, asked of an open handle: the directory entry a
    /// <see cref="FileInfo"/> reads can lag while a writer still has the file open.
    /// </summary>
    public static long LengthOnDisk(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return f.Length;
    }

    /// <summary>
    /// A 6 s WMA take cut off mid-way: encoded, then released unfinished once its writer has put a
    /// second's worth on disk. The writer works from a thread of its own, behind the encoding, and
    /// under load a release straight after encoding finds nothing written yet (a file Media
    /// Foundation can't open at all), which no recording would leave.
    /// </summary>
    public static string CutOffWma(TempDir dir, Formats.AudioFormatSpec spec)
    {
        var path = dir.File("cut.wma");
        var enc = Encoders.Takes.Create(spec, path);
        enc.Start();
        var frames = spec.SampleRate * 6;
        for (var done = 0; done < frames; done += 4800)
            enc.Encode(Sine(Math.Min(4800, frames - done), spec.Channels, spec.SampleRate, 440, startFrame: done));
        var promised = 2048 + spec.BitrateKbps * 1000 / 8; // the header, and a second of audio
        var deadline = Environment.TickCount64 + 10000;
        while (LengthOnDisk(path) < promised && Environment.TickCount64 < deadline) Thread.Sleep(20);
        enc.Dispose();
        return path;
    }

    /// <summary>
    /// A 16-bit mono WAV whose two sizes were never filled in (0xFFFFFFFF, as the Android app leaves a
    /// take it was killed in), <paramref name="seconds"/> of tone, plus a frame's odd byte cut short.
    /// </summary>
    public static string UnfinishedWav(string path, int rate, double seconds)
    {
        var frames = (int)(rate * seconds);
        var bytes = new byte[44 + frames * 2 + 1];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), uint.MaxValue);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)rate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), uint.MaxValue);
        var tone = Sine(frames, 1, rate, 440);
        for (var i = 0; i < frames; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + 2 * i), (short)(tone[i] * 32767));
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static float[] Sine(int frames, int channels, int sampleRate, double hz, float amplitude = 0.5f, long startFrame = 0)
    {
        var data = new float[frames * channels];
        for (var i = 0; i < frames; i++)
        {
            var v = (float)(amplitude * Math.Sin(2 * Math.PI * hz * (startFrame + i) / sampleRate));
            for (var c = 0; c < channels; c++) data[i * channels + c] = v;
        }
        return data;
    }

    /// <summary>A fresh empty directory under the temp folder, deleted when disposed.</summary>
    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vr-tests-" + Guid.NewGuid().ToString("N")[..8]);

        public TempDir() => Directory.CreateDirectory(Path);

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The chunks of a RIFF/RF64 file: id, payload offset, declared size.</summary>
    public static List<(string Id, long Offset, uint Size)> RiffChunks(byte[] file)
    {
        var chunks = new List<(string, long, uint)>();
        var o = 12;
        while (o + 8 <= file.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(file, o, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o + 4));
            chunks.Add((id, o + 8, size));
            if (id == "data") break; // the data size may be "unknown"
            o += 8 + (int)size + (int)(size & 1);
        }
        return chunks;
    }
}
