using System.Buffers.Binary;

namespace VoiceRecorder.Audio;

/// <summary>How a device lays out its samples.</summary>
/// <param name="Channels">Samples per frame.</param>
/// <param name="ContainerBits">Bits each sample takes: 16, 24 or 32.</param>
/// <param name="IsFloat">32-bit IEEE float rather than integers.</param>
public readonly record struct PcmLayout(int Channels, int ContainerBits, bool IsFloat);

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

    /// <summary>
    /// Reads <paramref name="frames"/> frames of interleaved PCM in <paramref name="layout"/> (what a
    /// device delivers in exclusive mode) as float with <paramref name="channels"/> channels: a mono
    /// recording from a stereo device averages the first two channels, a stereo one from a mono
    /// device repeats the one, and from more channels the first ones are taken. Integer samples are
    /// read left-justified in their container, as WAVEFORMATEXTENSIBLE has them, so 24 valid bits in
    /// a 32-bit container read like 32-bit samples.
    /// </summary>
    /// <param name="destination">Needs <paramref name="frames"/> × <paramref name="channels"/> samples.</param>
    public static void FromPcm(ReadOnlySpan<byte> source, PcmLayout layout, int frames, Span<float> destination, int channels)
    {
        var bytes = layout.ContainerBits / 8;
        Span<float> frame = stackalloc float[layout.Channels];
        for (var f = 0; f < frames; f++)
        {
            var o = f * layout.Channels * bytes;
            for (var c = 0; c < layout.Channels; c++) frame[c] = Read(source[(o + c * bytes)..], layout);
            var d = destination.Slice(f * channels, channels);
            if (channels == 1 && layout.Channels >= 2) d[0] = (frame[0] + frame[1]) * 0.5f;
            else for (var c = 0; c < channels; c++) d[c] = frame[Math.Min(c, layout.Channels - 1)];
        }
    }

    private static float Read(ReadOnlySpan<byte> s, PcmLayout layout) => layout switch
    {
        { IsFloat: true } => BinaryPrimitives.ReadSingleLittleEndian(s),
        { ContainerBits: 16 } => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
        { ContainerBits: 24 } => ((s[0] | (s[1] << 8) | (s[2] << 16)) << 8 >> 8) / 8388608f,
        { ContainerBits: 32 } => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
        _ => throw new ArgumentOutOfRangeException(nameof(layout), $"{layout.ContainerBits}-bit samples"),
    };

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
