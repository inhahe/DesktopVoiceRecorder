using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Formats;

namespace VoiceRecorder.App.ViewModels;

/// <summary>
/// The format, sample rate, bitrate (or bit depth) and channel pickers, over one spec. Used by the
/// next-recording panel and by Settings.
/// </summary>
/// <remarks>
/// Every change goes through <see cref="FormatCapabilities.Resolve"/>, so the spec is always one
/// the encoder accepts: picking Opus while 44.1 kHz is chosen lands on the nearest Opus rate rather
/// than failing at start.
/// </remarks>
public sealed class FormatPickerViewModel : ViewModelBase
{
    private readonly EncoderCatalog _catalog;
    private AudioFormatSpec _spec;

    public FormatPickerViewModel(EncoderCatalog catalog, AudioFormatSpec spec)
    {
        _catalog = catalog;
        _spec = catalog.For(spec.Format).Resolve(spec);
        Formats = AudioFormats.All.Select(f =>
        {
            var caps = catalog.For(f);
            return new Choice<AudioFormat>(f, f.DisplayName(), caps.IsAvailable, caps.UnavailableReason);
        }).ToList();
    }

    /// <summary>The spec changed, from the pickers or from <see cref="Spec"/>.</summary>
    public event Action? SpecChanged;

    /// <summary>The chosen spec. Setting it makes it valid for its format first.</summary>
    public AudioFormatSpec Spec
    {
        get => _spec;
        set
        {
            var resolved = _catalog.For(value.Format).Resolve(value);
            if (!Set(ref _spec, resolved)) return;
            // Lists before values: a ComboBox looks a new value up in its current list.
            Raise(nameof(SampleRates), nameof(Bitrates), nameof(ChannelChoices), nameof(ShowBitrate), nameof(ShowBitDepth),
                nameof(Format), nameof(SampleRate), nameof(Channels), nameof(BitrateKbps), nameof(BitDepth));
            SpecChanged?.Invoke();
        }
    }

    private FormatCapabilities Caps => _catalog.For(_spec.Format);

    public IReadOnlyList<Choice<AudioFormat>> Formats { get; }

    public AudioFormat Format
    {
        get => _spec.Format;
        set
        {
            if (value != _spec.Format && _catalog.For(value).IsAvailable) Spec = _spec with { Format = value };
        }
    }

    /// <summary>Rates the chosen format accepts at the chosen channel count.</summary>
    public IReadOnlyList<int> AcceptedRates => Caps.SampleRates(_spec.Channels);

    public IReadOnlyList<Choice<int>> SampleRates =>
        AcceptedRates.Select(r => new Choice<int>(r, AudioFormatSpec.HzLabel(r))).ToList();

    // A ComboBox briefly pushes 0 (no selection) while its list is replaced: ignore it.
    public int SampleRate
    {
        get => _spec.SampleRate;
        set
        {
            if (value != 0 && value != _spec.SampleRate) Spec = _spec with { SampleRate = value };
        }
    }

    public IReadOnlyList<Choice<int>> ChannelChoices =>
        Caps.ChannelCounts().Select(c => new Choice<int>(c, c switch { 1 => "Mono", 2 => "Stereo", _ => $"{c} channels" })).ToList();

    public int Channels
    {
        get => _spec.Channels;
        set
        {
            if (value != 0 && value != _spec.Channels) Spec = _spec with { Channels = value };
        }
    }

    public bool ShowBitrate => _spec.Format.IsCompressed();

    public IReadOnlyList<Choice<int>> Bitrates =>
        Caps.Bitrates(_spec.SampleRate, _spec.Channels).Select(b => new Choice<int>(b, $"{b} kbps")).ToList();

    public int BitrateKbps
    {
        get => _spec.BitrateKbps;
        set
        {
            if (value != 0 && value != _spec.BitrateKbps) Spec = _spec with { BitrateKbps = value };
        }
    }

    public bool ShowBitDepth => _spec.Format == AudioFormat.Wav;

    public IReadOnlyList<Choice<int>> BitDepths { get; } =
        AudioFormatSpec.WavBitDepths.Select(b => new Choice<int>(b, $"{b}-bit")).ToList();

    public int BitDepth
    {
        get => _spec.BitDepth;
        set
        {
            if (value != 0 && value != _spec.BitDepth) Spec = _spec with { BitDepth = value };
        }
    }
}
