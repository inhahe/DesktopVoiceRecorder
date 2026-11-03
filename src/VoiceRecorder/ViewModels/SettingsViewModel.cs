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
        Defaults = new FormatPickerViewModel(catalog, settings.DefaultSpec(catalog));
        Defaults.SpecChanged += () => Raise(nameof(PatternPreview)); // the preview shows the extension
        _mode = settings.CaptureMode;
        _folder = settings.EffectiveSaveDirectory;
        _pattern = settings.FilenamePattern;
        _reuseLast = settings.ReuseLastFilename;
        RecentNames = new ObservableCollection<string>(settings.RecentBaseNames);
        Modes = Enum.GetValues<CaptureMode>().Select(m => new ModeChoice(m, m.DisplayName(), m.Description())).ToList();
        ClearNamesCommand = new RelayCommand(() => RecentNames.Clear(), () => RecentNames.Count > 0);
        RemoveNameCommand = new RelayCommand(p => RecentNames.Remove((string)p!), p => p is string);
        ResetPatternCommand = new RelayCommand(() => Pattern = FileNaming.DefaultPattern);
    }

    /// <summary>The default format, rate, bitrate or bit depth, and channels.</summary>
    public FormatPickerViewModel Defaults { get; }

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
        ? $"Example: {FileNaming.FormatPattern(_pattern, DateTime.Now)}.{Defaults.Spec.Format.Extension()}"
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
        _settings.SetDefaults(Defaults.Spec);
        _settings.CaptureMode = _mode;
        _settings.SaveDirectory = _folder;
        _settings.FilenamePattern = _pattern.Trim();
        _settings.ReuseLastFilename = _reuseLast;
        _settings.RecentBaseNames = RecentNames.ToList();
        return old;
    }
}
