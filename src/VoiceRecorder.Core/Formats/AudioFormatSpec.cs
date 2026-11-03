using System.Globalization;

namespace VoiceRecorder.Formats;

/// <summary>
/// A fully-resolved recording configuration.
/// </summary>
/// <param name="Format">Container and codec.</param>
/// <param name="SampleRate">Frames per second the file is written at.</param>
/// <param name="Channels">1 = mono, 2 = stereo.</param>
/// <param name="BitrateKbps">Target bitrate; only meaningful for compressed formats.</param>
/// <param name="BitDepth">Bits per sample; only meaningful for WAV (16 or 24).</param>
public sealed record AudioFormatSpec(
    AudioFormat Format,
    int SampleRate,
    int Channels,
    int BitrateKbps,
    int BitDepth = 16)
{
    /// <summary>
    /// Estimated encoded size of one second of audio, in bytes. Exact for WAV; for the lossy
    /// formats it is the target bitrate and ignores container overhead. Used for the "hours of
    /// audio that fit" estimate.
    /// </summary>
    public long BytesPerSecond() => Format.IsCompressed()
        ? BitrateKbps * 1000L / 8L
        : (long)SampleRate * Channels * (BitDepth / 8);

    /// <summary>"M4A (AAC) · 44.1 kHz · mono · 128 kbps" — one line describing the whole spec.</summary>
    public string Summary()
    {
        var quality = Format.IsCompressed() ? $"{BitrateKbps} kbps" : $"{BitDepth}-bit";
        return $"{Format.DisplayName()} · {HzLabel(SampleRate)} · {ChannelsLabel(Channels)} · {quality}";
    }

    /// <summary>
    /// <em>Candidate</em> rates. This is not what any given recording can use: each format's
    /// <see cref="FormatCapabilities"/> narrows it to what its encoder accepts (Opus is a
    /// 48 kHz-family codec; Windows' AAC encoder takes only 44.1 and 48 kHz; WAV takes anything).
    /// </summary>
    public static IReadOnlyList<int> SampleRateCandidates { get; } =
        [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 88200, 96000, 176400, 192000];

    /// <summary>Bitrates offered where the encoder accepts any (Opus).</summary>
    public static IReadOnlyList<int> FreeBitratesKbps { get; } = [16, 24, 32, 48, 64, 96, 128, 192, 256];

    /// <summary>Bit depths offered for WAV.</summary>
    public static IReadOnlyList<int> WavBitDepths { get; } = [16, 24];

    /// <summary>
    /// The entry of <paramref name="supported"/> closest to <paramref name="value"/>, preferring an
    /// exact match; <paramref name="value"/> itself when <paramref name="supported"/> is empty. Used
    /// wherever a format change can strand the chosen rate or bitrate: landing on the nearest thing
    /// that works beats both recording at the wrong rate and failing at start.
    /// </summary>
    public static int Snap(int value, IReadOnlyList<int> supported)
    {
        if (supported.Count == 0 || supported.Contains(value)) return value;
        var best = supported[0];
        foreach (var candidate in supported)
            if (Math.Abs(candidate - value) < Math.Abs(best - value)) best = candidate;
        return best;
    }

    /// <summary>
    /// "48 kHz", "44.1 kHz", "22.05 kHz", "11.025 kHz" — one implementation for every screen.
    /// Three decimals with trailing zeros trimmed, so 11025 doesn't round to an odd "11.03 kHz".
    /// </summary>
    public static string HzLabel(int hz)
    {
        if (hz % 1000 == 0) return $"{hz / 1000} kHz";
        var k = (hz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        return $"{k} kHz";
    }

    /// <summary>"48 kHz" / "44.1 / 48 kHz" — for describing what a device supports.</summary>
    public static string HzListLabel(IEnumerable<int> rates)
    {
        var sorted = rates.Distinct().Order().ToList();
        return sorted.Count switch
        {
            0 => "",
            1 => HzLabel(sorted[0]),
            _ => string.Join(" / ", sorted.Select(r => HzLabel(r).Replace(" kHz", ""))) + " kHz",
        };
    }

    public static string ChannelsLabel(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        _ => $"{channels} channels",
    };
}
