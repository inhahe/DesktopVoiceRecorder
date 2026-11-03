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
