namespace VoiceRecorder.Formats;

/// <summary>
/// One configuration an encoder accepts: a sample rate, a channel count and (for lossy formats) a
/// bitrate. <paramref name="BitrateKbps"/> is 0 for a lossless format.
/// </summary>
public readonly record struct EncoderMode(int SampleRate, int Channels, int BitrateKbps);

/// <summary>
/// What one format can record on this machine, as the set of <see cref="EncoderMode"/>s its
/// encoder accepts, and the queries the pickers need over it.
/// </summary>
/// <remarks>
/// Windows' encoders don't take independent rate, channel and bitrate settings: the WMA encoder in
/// particular offers each bitrate only at some rates and channel counts. So the capability is the
/// list of whole combinations, and the rate and bitrate lists are derived from it. This class is
/// pure; <c>EncoderCatalog</c> builds instances from what the encoders report.
/// </remarks>
public sealed class FormatCapabilities
{
    private readonly IReadOnlyList<EncoderMode> _modes;

    public FormatCapabilities(AudioFormat format, IEnumerable<EncoderMode> modes, string? unavailableReason = null)
    {
        Format = format;
        _modes = modes.Distinct().ToList();
        UnavailableReason = _modes.Count == 0 ? unavailableReason ?? "No encoder for this format was found." : null;
    }

    public AudioFormat Format { get; }

    /// <summary>All accepted combinations.</summary>
    public IReadOnlyList<EncoderMode> Modes => _modes;

    /// <summary>False when this machine can't record the format at all.</summary>
    public bool IsAvailable => _modes.Count > 0;

    /// <summary>Why <see cref="IsAvailable"/> is false; null when it's true.</summary>
    public string? UnavailableReason { get; }

    /// <summary>Channel counts accepted at any rate, ascending.</summary>
    public IReadOnlyList<int> ChannelCounts() =>
        _modes.Select(m => m.Channels).Distinct().Order().ToList();

    /// <summary>Sample rates accepted with <paramref name="channels"/> channels, ascending.</summary>
    public IReadOnlyList<int> SampleRates(int channels) =>
        _modes.Where(m => m.Channels == channels).Select(m => m.SampleRate).Distinct().Order().ToList();

    /// <summary>Bitrates accepted at this rate and channel count, ascending (just 0 for lossless).</summary>
    public IReadOnlyList<int> Bitrates(int sampleRate, int channels) =>
        _modes.Where(m => m.Channels == channels && m.SampleRate == sampleRate)
            .Select(m => m.BitrateKbps).Distinct().Order().ToList();

    /// <summary>True when the encoder accepts exactly this combination.</summary>
    public bool Supports(AudioFormatSpec spec) =>
        spec.Format == Format &&
        _modes.Contains(new EncoderMode(spec.SampleRate, spec.Channels, Format.IsCompressed() ? spec.BitrateKbps : 0));

    /// <summary>
    /// The nearest spec this encoder accepts: channels first (stereo stays stereo if it can), then
    /// the rate among those the channel count allows, then the bitrate among those the rate allows.
    /// Returns <paramref name="wanted"/> re-labelled with this format, unchanged, when nothing is
    /// available; the caller is expected to have checked <see cref="IsAvailable"/>.
    /// </summary>
    /// <remarks>
    /// This is the one place a stored or chosen value is made valid, applied wherever one can enter
    /// a recording: a format change in the next-recording panel, the defaults in Settings, and the
    /// defaults and the panel's last spec as loaded (they can come from an older build, or a machine
    /// with other encoders).
    /// </remarks>
    public AudioFormatSpec Resolve(AudioFormatSpec wanted)
    {
        var spec = wanted with { Format = Format };
        if (!IsAvailable) return spec;

        var channels = AudioFormatSpec.Snap(spec.Channels, ChannelCounts());
        var rate = AudioFormatSpec.Snap(spec.SampleRate, SampleRates(channels));
        var bitrate = Format.IsCompressed()
            ? AudioFormatSpec.Snap(spec.BitrateKbps, Bitrates(rate, channels))
            : spec.BitrateKbps;
        var depth = Format == AudioFormat.Wav
            ? AudioFormatSpec.Snap(spec.BitDepth, AudioFormatSpec.WavBitDepths)
            : spec.BitDepth;
        return spec with { Channels = channels, SampleRate = rate, BitrateKbps = bitrate, BitDepth = depth };
    }

    /// <summary>WAV: any candidate rate, mono or stereo. The capture engine converts to whatever is asked for.</summary>
    public static FormatCapabilities Wav() => new(
        AudioFormat.Wav,
        from rate in AudioFormatSpec.SampleRateCandidates
        from channels in new[] { 1, 2 }
        select new EncoderMode(rate, channels, 0));

    /// <summary>
    /// Opus: the codec's own five input rates, mono or stereo, at any of the offered bitrates. Opus
    /// cannot encode 44.1 kHz or 22.05 kHz at all, so they are never offered.
    /// </summary>
    public static FormatCapabilities Opus() => new(
        AudioFormat.Opus,
        from rate in OpusRates
        from channels in new[] { 1, 2 }
        from kbps in AudioFormatSpec.FreeBitratesKbps
        select new EncoderMode(rate, channels, kbps));

    /// <summary>The input rates an Opus encoder accepts.</summary>
    public static IReadOnlyList<int> OpusRates { get; } = [8000, 12000, 16000, 24000, 48000];
}
