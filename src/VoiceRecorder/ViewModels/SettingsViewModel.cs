using System.Collections.ObjectModel;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.App.ViewModels;

/// <summary>
/// The Settings window: the defaults each recording starts from, microphone processing, and files.
/// Edits a working copy; <see cref="Apply"/> writes it back when the window is confirmed.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly EncoderCatalog _catalog;
    private readonly InputOption? _device;
    private AudioFormatSpec _spec;
    private CaptureMode _mode;
    private string _folder;
    private string _pattern;
    private bool _reuseLast;

    /// <param name="device">The device recordings would use now, to say whether it has a raw mode.</param>
    public SettingsViewModel(AppSettings settings, EncoderCatalog catalog, InputOption? device)
    {
        _settings = settings;
        _catalog = catalog;
        _device = device;
        _spec = settings.DefaultSpec(catalog);
        _mode = settings.CaptureMode;
        _folder = settings.EffectiveSaveDirectory;
        _pattern = settings.FilenamePattern;
        _reuseLast = settings.ReuseLastFilename;
        RecentNames = new ObservableCollection<string>(settings.RecentBaseNames);
        Formats = AudioFormats.All.Select(f => new Choice<AudioFormat>(f, f.DisplayName(), catalog.For(f).IsAvailable, catalog.For(f).UnavailableReason)).ToList();
        Modes = Enum.GetValues<CaptureMode>().Select(m => new ModeChoice(m, m.DisplayName(), m.Description())).ToList();
        ClearNamesCommand = new RelayCommand(() => RecentNames.Clear(), () => RecentNames.Count > 0);
        RemoveNameCommand = new RelayCommand(p => RecentNames.Remove((string)p!), p => p is string);
        ResetPatternCommand = new RelayCommand(() => Pattern = FileNaming.DefaultPattern);
    }

    // --- defaults ---------------------------------------------------------------------

    public IReadOnlyList<Choice<AudioFormat>> Formats { get; }

    private FormatCapabilities Caps => _catalog.For(_spec.Format);

    private AudioFormatSpec Spec
    {
        get => _spec;
        set
        {
            if (!Set(ref _spec, value)) return;
            Raise(nameof(SampleRates), nameof(Bitrates), nameof(ChannelChoices), nameof(ShowBitrate), nameof(ShowBitDepth),
                nameof(Format), nameof(SampleRate), nameof(BitrateKbps), nameof(Channels), nameof(BitDepth), nameof(PatternPreview));
        }
    }

    public AudioFormat Format
    {
        get => _spec.Format;
        set
        {
            if (value != _spec.Format && _catalog.For(value).IsAvailable) Spec = _catalog.For(value).Resolve(_spec with { Format = value });
        }
    }

    public IReadOnlyList<Choice<int>> SampleRates => Caps.SampleRates(_spec.Channels).Select(r => new Choice<int>(r, AudioFormatSpec.HzLabel(r))).ToList();

    public int SampleRate
    {
        get => _spec.SampleRate;
        set
        {
            if (value != 0) Spec = Caps.Resolve(_spec with { SampleRate = value });
        }
    }

    public bool ShowBitrate => _spec.Format.IsCompressed();

    public IReadOnlyList<Choice<int>> Bitrates => Caps.Bitrates(_spec.SampleRate, _spec.Channels).Select(b => new Choice<int>(b, $"{b} kbps")).ToList();

    public int BitrateKbps
    {
        get => _spec.BitrateKbps;
        set
        {
            if (value != 0) Spec = Caps.Resolve(_spec with { BitrateKbps = value });
        }
    }

    public bool ShowBitDepth => _spec.Format == AudioFormat.Wav;

    public IReadOnlyList<Choice<int>> BitDepths { get; } = AudioFormatSpec.WavBitDepths.Select(b => new Choice<int>(b, $"{b}-bit")).ToList();

    public int BitDepth
    {
        get => _spec.BitDepth;
        set
        {
            if (value != 0) Spec = Caps.Resolve(_spec with { BitDepth = value });
        }
    }

    public IReadOnlyList<Choice<int>> ChannelChoices => Caps.ChannelCounts().Select(c => new Choice<int>(c, c == 1 ? "Mono" : "Stereo")).ToList();

    public int Channels
    {
        get => _spec.Channels;
        set
        {
            if (value != 0) Spec = Caps.Resolve(_spec with { Channels = value });
        }
    }

    // --- processing ----------------------------------------------------------------------

    public sealed record ModeChoice(CaptureMode Value, string Label, string Description);

    public IReadOnlyList<ModeChoice> Modes { get; }

    public CaptureMode Mode
    {
        get => _mode;
        set
        {
            if (Set(ref _mode, value)) Raise(nameof(ModeNote));
        }
    }

    /// <summary>Says so when Raw is chosen but the current device can't honour it.</summary>
    public string? ModeNote => _mode == CaptureMode.Raw && _device is { RawSupported: false }
        ? $"{_device.Name} has no raw mode, so standard processing will be used with it."
        : "Applies from the next recording.";

    // --- files ---------------------------------------------------------------------------

    public string Folder
    {
        get => _folder;
        set => Set(ref _folder, value);
    }

    public string Pattern
    {
        get => _pattern;
        set
        {
            if (Set(ref _pattern, value)) Raise(nameof(PatternPreview), nameof(PatternError), nameof(CanApply));
        }
    }

    public string? PatternError => FileNaming.ValidatePattern(_pattern, DateTime.Now);

    public string PatternPreview => PatternError is null
        ? $"Example: {FileNaming.FormatPattern(_pattern, DateTime.Now)}.{_spec.Format.Extension()}"
        : "";

    public RelayCommand ResetPatternCommand { get; }

    public bool ReuseLast
    {
        get => _reuseLast;
        set => Set(ref _reuseLast, value);
    }

    public ObservableCollection<string> RecentNames { get; }

    public RelayCommand ClearNamesCommand { get; }

    public RelayCommand RemoveNameCommand { get; }

    public bool CanApply => PatternError is null;

    /// <summary>Writes the working copy back. Returns the defaults as they were before, for the main window.</summary>
    public AudioFormatSpec Apply()
    {
        var old = _settings.DefaultSpec(_catalog);
        _settings.SetDefaults(_spec);
        _settings.CaptureMode = _mode;
        _settings.SaveDirectory = _folder;
        _settings.FilenamePattern = _pattern.Trim();
        _settings.ReuseLastFilename = _reuseLast;
        _settings.RecentBaseNames = RecentNames.ToList();
        return old;
    }
}
