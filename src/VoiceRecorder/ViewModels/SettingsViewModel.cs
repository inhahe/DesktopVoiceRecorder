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
    private bool _trayIcon;
    private bool _minimizeToTray;
    private bool _globalHotkeys;
    private string _recordStopHotkey;
    private string _pauseResumeHotkey;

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
        _trayIcon = settings.TrayIcon;
        _minimizeToTray = settings.MinimizeToTray;
        _globalHotkeys = settings.GlobalHotkeys;
        _recordStopHotkey = Hotkey.TryParse(settings.RecordStopHotkey)?.ToString() ?? "";
        _pauseResumeHotkey = Hotkey.TryParse(settings.PauseResumeHotkey)?.ToString() ?? "";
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

    /// <summary>Says so when the mode chosen can't be honoured, or what it costs; otherwise when it applies.</summary>
    public string? ModeNote => _mode switch
    {
        CaptureMode.Raw when _device is { RawSupported: false } => $"{_device.Name} has no raw mode, so standard processing will be used with it.",
        CaptureMode.Exclusive when _device is { NativeRates.Count: > 0 } d =>
            $"{d.Name}'s hardware runs at {string.Join(", ", d.NativeRates.Select(AudioFormatSpec.HzLabel))}. At other rates, and while another app is using it, recordings are shared as in Standard. Applies from the next recording.",
        CaptureMode.Exclusive => "Recordings at a rate the hardware doesn't run at, or while another app is using the microphone, are shared as in Standard. Applies from the next recording.",
        _ => "Applies from the next recording.",
    };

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

    // --- notification area and shortcuts ------------------------------------------------------

    public bool TrayIcon
    {
        get => _trayIcon;
        set => Set(ref _trayIcon, value);
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set => Set(ref _minimizeToTray, value);
    }

    public bool GlobalHotkeys
    {
        get => _globalHotkeys;
        set
        {
            if (Set(ref _globalHotkeys, value)) Raise(nameof(HotkeyError), nameof(CanApply));
        }
    }

    /// <summary>The Record / stop shortcut, as <see cref="Hotkey"/> text; empty for none.</summary>
    public string RecordStopHotkey
    {
        get => _recordStopHotkey;
        set
        {
            if (Set(ref _recordStopHotkey, value)) Raise(nameof(HotkeyError), nameof(CanApply));
        }
    }

    /// <summary>The Pause / resume shortcut, as <see cref="Hotkey"/> text; empty for none.</summary>
    public string PauseResumeHotkey
    {
        get => _pauseResumeHotkey;
        set
        {
            if (Set(ref _pauseResumeHotkey, value)) Raise(nameof(HotkeyError), nameof(CanApply));
        }
    }

    /// <summary>Why the shortcuts can't be used as they stand, or null.</summary>
    public string? HotkeyError => _globalHotkeys && _recordStopHotkey.Length > 0
        && string.Equals(_recordStopHotkey, _pauseResumeHotkey, StringComparison.OrdinalIgnoreCase)
            ? "The two shortcuts must be different."
            : null;

    public bool CanApply => PatternError is null && HotkeyError is null;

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
        _settings.TrayIcon = _trayIcon;
        _settings.MinimizeToTray = _minimizeToTray;
        _settings.GlobalHotkeys = _globalHotkeys;
        _settings.RecordStopHotkey = _recordStopHotkey;
        _settings.PauseResumeHotkey = _pauseResumeHotkey;
        return old;
    }
}
