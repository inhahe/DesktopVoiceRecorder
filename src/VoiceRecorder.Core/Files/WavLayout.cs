using System.Buffers.Binary;
using System.Text;

namespace VoiceRecorder.Files;

/// <summary>
/// Where a WAV file's samples are and what they are, as both the recordings list (for a length)
/// and the player need it. RF64 is read through its ds64 chunk, and a size that was never filled
/// in (a take cut off before its first header update) or that claims more than is on disk gives
/// way to what is on disk.
/// </summary>
/// <param name="FormatChunk">The fmt chunk's body: a WAVEFORMATEX, possibly extensible.</param>
/// <param name="DataOffset">Where the first sample starts, from the start of the file.</param>
/// <param name="DataLength">The bytes of samples there really are.</param>
/// <param name="IsRf64">The file is RF64, its sizes in a ds64 chunk.</param>
/// <param name="SizesRight">The header's data size is filled in and within the file: other players read it as it is.</param>
internal sealed record WavLayout(byte[] FormatChunk, long DataOffset, long DataLength, bool IsRf64 = false, bool SizesRight = true)
{
    /// <summary>Bytes per second of audio, from the fmt chunk.</summary>
    public int ByteRate => BinaryPrimitives.ReadInt32LittleEndian(FormatChunk.AsSpan(8));

    /// <summary>The layout of the WAV file open in <paramref name="f"/>; null if it isn't one, or has no fmt before its data.</summary>
    public static WavLayout? Read(Stream f)
    {
        Span<byte> head = stackalloc byte[12];
        f.Position = 0;
        if (f.ReadAtLeast(head, 12, throwOnEndOfStream: false) < 12) return null;
        var kind = Encoding.ASCII.GetString(head[..4]);
        if (kind is not ("RIFF" or "RF64") || Encoding.ASCII.GetString(head[8..12]) != "WAVE")
            return null;

        long? ds64Data = null;
        byte[]? format = null;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> ds64 = stackalloc byte[16];
        while (f.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) == 8)
        {
            var id = Encoding.ASCII.GetString(chunk[..4]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var payload = f.Position;
            if (id == "ds64" && size >= 16)
            {
                f.ReadExactly(ds64);
                ds64Data = (long)BinaryPrimitives.ReadUInt64LittleEndian(ds64[8..]);
            }
            else if (id == "fmt " && size is >= 16 and <= 1024)
            {
                format = new byte[size];
                f.ReadExactly(format);
            }
            else if (id == "data")
            {
                if (format is null || BinaryPrimitives.ReadInt32LittleEndian(format.AsSpan(8)) <= 0) return null;
                var onDisk = Math.Max(0, f.Length - payload);
                long claimed = size == uint.MaxValue ? ds64Data ?? onDisk : size;
                var right = size == uint.MaxValue ? ds64Data is { } d && d <= onDisk : size <= onDisk;
                return new WavLayout(format, payload, Math.Min(claimed, onDisk), kind == "RF64", right);
            }
            f.Position = payload + size + (size & 1);
        }
        return null;
    }
}
