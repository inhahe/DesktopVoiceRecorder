namespace VoiceRecorder.Audio;

/// <summary>
/// Software input gain for the capture path, and the clip detection that goes with it.
/// </summary>
/// <remarks>
/// Applied to every captured buffer before it reaches the encoder, the level meter or the spectrum
/// analyzer, so the file, the meters and the CLIP light always describe the same signal. It acts
/// after the converter, so boosting can't recover detail the converter never captured, and will
/// clip a source that is already hot; negative gain is the reliable direction.
/// </remarks>
public static class Gain
{
    /// <summary>Slider range in dB. 0 = untouched.</summary>
    public const int MinDb = -20;
    public const int MaxDb = 24;

    /// <summary>
    /// A sample at or beyond this magnitude counts as clipped. It is the largest value a 16-bit
    /// converter can deliver (32767/32768), so a converter driven into its own ceiling is caught as
    /// well as a sample that gain pushed past full scale.
    /// </summary>
    public const float ClipThreshold = 32767f / 32768f;

    /// <summary>Linear multiplier for <paramref name="db"/>; exactly 1 for 0 dB.</summary>
    public static float Linear(int db) => db == 0 ? 1f : MathF.Pow(10f, db / 20f);

    /// <summary>"+6 dB" / "0 dB" / "-3 dB": always signed, so the control reads unambiguously.</summary>
    public static string Label(int db) => db > 0 ? $"+{db} dB" : $"{db} dB";

    public static int Clamp(int db) => Math.Clamp(db, MinDb, MaxDb);

    /// <summary>
    /// Scales <paramref name="samples"/> by <paramref name="gain"/> in place and clamps them to
    /// [-1, 1]. Returns how many samples were at or beyond full scale (see <see cref="ClipThreshold"/>),
    /// whether gain put them there or the input already was.
    /// </summary>
    public static int Apply(Span<float> samples, float gain)
    {
        var clipped = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i] * gain;
            if (s >= ClipThreshold)
            {
                clipped++;
                if (s > 1f) s = 1f;
            }
            else if (s <= -ClipThreshold)
            {
                clipped++;
                if (s < -1f) s = -1f;
            }
            else if (float.IsNaN(s))
            {
                s = 0f;
            }
            samples[i] = s;
        }
        return clipped;
    }
}
