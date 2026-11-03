using System.Buffers.Binary;

namespace VoiceRecorder.Audio;

/// <summary>
/// Float samples in [-1, 1] to the integer PCM the files hold. Inputs are expected to be clamped
/// already (<see cref="Gain.Apply"/> does that); out-of-range values are clamped again regardless,
/// so a stray sample can never wrap around.
/// </summary>
public static class SampleConvert
{
    /// <summary>Writes 16-bit little-endian PCM; <paramref name="destination"/> needs 2 bytes per sample.</summary>
    public static void ToPcm16(ReadOnlySpan<float> source, Span<byte> destination)
    {
        for (var i = 0; i < source.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(destination[(i * 2)..], ToInt16(source[i]));
    }

    /// <summary>Writes 24-bit little-endian PCM; <paramref name="destination"/> needs 3 bytes per sample.</summary>
    public static void ToPcm24(ReadOnlySpan<float> source, Span<byte> destination)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var v = ToInt24(source[i]);
            var o = i * 3;
            destination[o] = (byte)v;
            destination[o + 1] = (byte)(v >> 8);
            destination[o + 2] = (byte)(v >> 16);
        }
    }

    public static short ToInt16(float sample)
    {
        var v = MathF.Round(sample * 32767f);
        return (short)Math.Clamp(v, -32767f, 32767f);
    }

    public static int ToInt24(float sample)
    {
        var v = MathF.Round(sample * 8388607f);
        return (int)Math.Clamp(v, -8388607f, 8388607f);
    }
}
