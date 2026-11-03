using System.Buffers.Binary;
using System.Text;

namespace VoiceRecorder.Encoders;

/// <summary>
/// The header of the WAV files this app writes, before and after their sizes are known.
/// </summary>
/// <remarks>
/// Layout: <c>RIFF</c>, <c>JUNK</c> (28 bytes, reserved), <c>fmt </c>, <c>data</c>. The JUNK chunk
/// is the room a <c>ds64</c> chunk needs, so a file that outgrows the 4 GB a RIFF size field can
/// describe is rewritten as RF64 in place (EBU Tech 3306), header length unchanged. Readers skip
/// JUNK. 16-bit files use the plain PCM format tag; deeper ones use WAVE_FORMAT_EXTENSIBLE, which
/// the WAV specification calls for above 16 bits.
/// </remarks>
public static class WavHeader
{
    /// <summary>Written in both 32-bit size fields while the sizes aren't known yet, and in RF64 files.</summary>
    public const uint UnknownSize = 0xFFFFFFFF;

    private const int JunkPayload = 28;

    /// <summary>The header's length in bytes; the audio starts here.</summary>
    public static int Length(int bitsPerSample) => 12 + (8 + JunkPayload) + 8 + FmtPayload(bitsPerSample) + 8;

    private static int FmtPayload(int bitsPerSample) => bitsPerSample > 16 ? 40 : 16;

    /// <summary>
    /// The header for <paramref name="dataBytes"/> of audio, or for an unknown amount when null.
    /// Unknown sizes are written as <see cref="UnknownSize"/>, which ffmpeg and libsndfile read as
    /// "to the end of the file", so a recording cut off before it could be finished still opens.
    /// Data that doesn't fit a 32-bit RIFF size produces an RF64 header.
    /// </summary>
    /// <param name="dataBytes">Bytes of audio after the header, excluding any pad byte.</param>
    public static byte[] Build(int sampleRate, int channels, int bitsPerSample, long? dataBytes)
    {
        var length = Length(bitsPerSample);
        var h = new byte[length];
        var s = h.AsSpan();
        var blockAlign = channels * bitsPerSample / 8;

        // The RIFF size counts everything after its own field, including the pad byte that ends an
        // odd-sized data chunk.
        long? riffSize = dataBytes is { } d ? length - 8 + d + (d & 1) : null;
        var rf64 = riffSize > uint.MaxValue - 1 || dataBytes > uint.MaxValue - 1;

        var o = 0;
        Ascii(s, ref o, rf64 ? "RF64" : "RIFF");
        U32(s, ref o, riffSize is { } r && !rf64 ? (uint)r : UnknownSize);
        Ascii(s, ref o, "WAVE");

        if (rf64)
        {
            Ascii(s, ref o, "ds64");
            U32(s, ref o, JunkPayload);
            U64(s, ref o, (ulong)riffSize!.Value);
            U64(s, ref o, (ulong)dataBytes!.Value);
            U64(s, ref o, (ulong)(dataBytes.Value / blockAlign));
            U32(s, ref o, 0); // no table entries
        }
        else
        {
            Ascii(s, ref o, "JUNK");
            U32(s, ref o, JunkPayload);
            o += JunkPayload;
        }

        Ascii(s, ref o, "fmt ");
        U32(s, ref o, (uint)FmtPayload(bitsPerSample));
        U16(s, ref o, bitsPerSample > 16 ? (ushort)0xFFFE : (ushort)1);
        U16(s, ref o, (ushort)channels);
        U32(s, ref o, (uint)sampleRate);
        U32(s, ref o, (uint)(sampleRate * blockAlign));
        U16(s, ref o, (ushort)blockAlign);
        U16(s, ref o, (ushort)bitsPerSample);
        if (bitsPerSample > 16)
        {
            U16(s, ref o, 22); // cbSize
            U16(s, ref o, (ushort)bitsPerSample); // valid bits
            U32(s, ref o, channels == 1 ? 0x4u : channels == 2 ? 0x3u : 0u); // FRONT_CENTER / FRONT_LEFT|RIGHT
            KsDataFormatSubtypePcm.CopyTo(s[o..]);
            o += 16;
        }

        Ascii(s, ref o, "data");
        U32(s, ref o, dataBytes is { } db && !rf64 ? (uint)db : UnknownSize);
        return h;
    }

    /// <summary>KSDATAFORMAT_SUBTYPE_PCM, {00000001-0000-0010-8000-00AA00389B71}, in its on-disk byte order.</summary>
    private static ReadOnlySpan<byte> KsDataFormatSubtypePcm =>
        [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    private static void Ascii(Span<byte> s, ref int o, string text) => o += Encoding.ASCII.GetBytes(text, s[o..]);

    private static void U16(Span<byte> s, ref int o, ushort v)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(s[o..], v);
        o += 2;
    }

    private static void U32(Span<byte> s, ref int o, uint v)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(s[o..], v);
        o += 4;
    }

    private static void U64(Span<byte> s, ref int o, ulong v)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(s[o..], v);
        o += 8;
    }
}
