using VoiceRecorder.Encoders;

namespace VoiceRecorder.Formats;

/// <summary>
/// What every format can record on this machine. Built once at startup by <see cref="Probe"/>;
/// every picker, every snap and every rate advisory reads from it, so none of them can offer a
/// combination the encoder would refuse.
/// </summary>
public sealed class EncoderCatalog
{
    private readonly Dictionary<AudioFormat, FormatCapabilities> _capabilities;

    public EncoderCatalog(IEnumerable<FormatCapabilities> capabilities)
    {
        _capabilities = capabilities.ToDictionary(c => c.Format);
        foreach (var format in AudioFormats.All)
            _capabilities.TryAdd(format, new FormatCapabilities(format, [], "Not probed."));
    }

    public FormatCapabilities For(AudioFormat format) => _capabilities[format];

    /// <summary>Formats that can be recorded here, in picker order.</summary>
    public IReadOnlyList<AudioFormat> AvailableFormats =>
        AudioFormats.All.Where(f => _capabilities[f].IsAvailable).ToList();

    /// <summary>The fallback for an unavailable stored format: the first available one (WAV always is).</summary>
    public AudioFormat FirstAvailable() => AvailableFormats.FirstOrDefault(AudioFormat.Wav);

    /// <summary>
    /// Asks Windows' encoders what they accept. WAV and Opus are written by this app and need no
    /// probe; AAC and WMA are enumerated from Media Foundation.
    /// </summary>
    public static EncoderCatalog Probe() => new([
        FormatCapabilities.Wav(),
        FormatCapabilities.Opus(),
        MediaFoundationTypes.Capabilities(AudioFormat.M4a),
        MediaFoundationTypes.Capabilities(AudioFormat.Wma),
    ]);
}
