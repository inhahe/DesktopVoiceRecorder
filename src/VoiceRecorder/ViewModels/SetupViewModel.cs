using System.IO;
using VoiceRecorder.App.Controls;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Devices;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.App.ViewModels;

/// <summary>
/// The "next recording" panel: its name and the format it will be written in.
/// </summary>
/// <remarks>
/// <para>The desktop counterpart of the Android app's pre-record dialog. On a phone a dialog before
/// every take made sense; on a desktop the same choices sit in the window, always visible. They
/// start from the defaults in Settings and stay as set until changed or reset, so several takes in
/// a row keep their format; "Reset to defaults" and "Make these the defaults" say which is which.</para>
/// <para>Every format change snaps the rate, channels and bitrate to what the new format's encoder
/// accepts (<see cref="FormatCapabilities.Resolve"/>) rather than failing at start.</para>
/// </remarks>
public sealed class SetupViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly EncoderCatalog _catalog;
    private readonly Func<IReadOnlyList<InputOption>> _inputs;
    private readonly Func<InputSelection> _selection;
    private AudioFormatSpec _spec;
    private string _baseName = "";
    private bool _isLocked;
    private string? _lockedFileName;
    private long _freeBytes;

    public SetupViewModel(AppSettings settings, EncoderCatalog catalog, Func<IReadOnlyList<InputOption>> inputs, Func<InputSelection> selection)
    {
        _settings = settings;
        _catalog = catalog;
        _inputs = inputs;
        _selection = selection;
        _spec = settings.DefaultSpec(catalog);
        _baseName = FileNaming.StartingBaseName(settings.ReuseLastFilename, settings.RecentBaseNames, settings.FilenamePattern, DateTime.Now);
        Formats = AudioFormats.All.Select(f =>
        {
            var caps = catalog.For(f);
            return new Choice<AudioFormat>(f, f.DisplayName(), caps.IsAvailable, caps.UnavailableReason);
        }).ToList();
        FixRateCommand = new RelayCommand(FixRate, () => RateWarningFix is not null);
        ResetToDefaultsCommand = new RelayCommand(ResetToDefaults, () => DiffersFromDefaults && !IsLocked);
        MakeDefaultsCommand = new RelayCommand(MakeDefaults, () => DiffersFromDefaults);
        RefreshStorage();
    }

    // --- the name ---------------------------------------------------------------------

    public string BaseName
    {
        get => _baseName;
        set
        {
            if (Set(ref _baseName, value)) RaiseNameDerived();
        }
    }

    /// <summary>Why the name can't be used, or null.</summary>
    public string? NameError => IsLocked ? null : FileNaming.Validate(BaseName);

    /// <summary>"Will save as Interview_3.m4a": the file a take started now would actually write.</summary>
    public string? ResolvedNameText
    {
        get
        {
            if (IsLocked) return _lockedFileName is null ? null : $"Recording to {_lockedFileName}";
            if (NameError is not null) return null;
            var name = FileNaming.NextAvailableName(BaseName.Trim(), Spec.Format.Extension(),
                n => File.Exists(Path.Combine(_settings.EffectiveSaveDirectory, n)));
            return $"Will save as {name}";
        }
    }

    /// <summary>The ▾ list: a fresh timestamp, then the remembered names.</summary>
    public IReadOnlyList<NameChoice> NameChoices
    {
        get
        {
            var fresh = FileNaming.SuggestedBaseName(_settings.FilenamePattern, DateTime.Now);
            return [new NameChoice($"New timestamp ({fresh})", fresh, IsFresh: true),
                .. _settings.RecentBaseNames.Select(n => new NameChoice(n, n))];
        }
    }

    // --- the format ------------------------------------------------------------------

    public AudioFormatSpec Spec
    {
        get => _spec;
        private set
        {
            if (!Set(ref _spec, value)) return;
            // Lists before values: a ComboBox looks a new value up in its current list.
            Raise(nameof(SampleRates), nameof(Bitrates), nameof(ChannelChoices), nameof(ShowBitrate), nameof(ShowBitDepth),
                nameof(Format), nameof(SampleRate), nameof(Channels), nameof(BitrateKbps), nameof(BitDepth),
                nameof(DiffersFromDefaults), nameof(CanResetToDefaults), nameof(DefaultsText));
            RaiseNameDerived();
            RaiseAdvice();
            RaiseStorage();
            RelayCommand.Refresh();
        }
    }

    public IReadOnlyList<Choice<AudioFormat>> Formats { get; }

    public AudioFormat Format
    {
        get => _spec.Format;
        set
        {
            if (value == _spec.Format || !_catalog.For(value).IsAvailable) return;
            Spec = _catalog.For(value).Resolve(_spec with { Format = value });
        }
    }

    private FormatCapabilities Caps => _catalog.For(_spec.Format);

    public IReadOnlyList<Choice<int>> SampleRates =>
        Caps.SampleRates(_spec.Channels).Select(r => new Choice<int>(r, AudioFormatSpec.HzLabel(r))).ToList();

    public int SampleRate
    {
        get => _spec.SampleRate;
        set
        {
            if (value != 0 && value != _spec.SampleRate) Spec = Caps.Resolve(_spec with { SampleRate = value });
        }
    }

    public IReadOnlyList<Choice<int>> ChannelChoices =>
        Caps.ChannelCounts().Select(c => new Choice<int>(c, c == 1 ? "Mono" : c == 2 ? "Stereo" : $"{c} channels")).ToList();

    public int Channels
    {
        get => _spec.Channels;
        set
        {
            if (value != 0 && value != _spec.Channels) Spec = Caps.Resolve(_spec with { Channels = value });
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
            if (value != 0 && value != _spec.BitrateKbps) Spec = Caps.Resolve(_spec with { BitrateKbps = value });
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
            if (value != 0 && value != _spec.BitDepth) Spec = Caps.Resolve(_spec with { BitDepth = value });
        }
    }

    // --- defaults ----------------------------------------------------------------------

    public bool DiffersFromDefaults => Normalised(_spec) != Normalised(_settings.DefaultSpec(_catalog));

    /// <summary>"Reset to defaults" only means something while the panel can be edited.</summary>
    public bool CanResetToDefaults => DiffersFromDefaults && !IsLocked;

    /// <summary>Bitrate means nothing for WAV, bit depth nothing for the rest: ignore them when comparing.</summary>
    private static AudioFormatSpec Normalised(AudioFormatSpec s) => s with
    {
        BitrateKbps = s.Format.IsCompressed() ? s.BitrateKbps : 0,
        BitDepth = s.Format == AudioFormat.Wav ? s.BitDepth : 0,
    };

    public string DefaultsText => DiffersFromDefaults
        ? $"Default: {_settings.DefaultSpec(_catalog).Summary()}"
        : "These are your default settings.";

    public RelayCommand ResetToDefaultsCommand { get; }

    public RelayCommand MakeDefaultsCommand { get; }

    private void ResetToDefaults() => Spec = _settings.DefaultSpec(_catalog);

    private void MakeDefaults()
    {
        _settings.SetDefaults(_spec);
        DefaultsChanged?.Invoke();
        Raise(nameof(DiffersFromDefaults), nameof(CanResetToDefaults), nameof(DefaultsText));
        RelayCommand.Refresh();
    }

    /// <summary>The defaults were changed from here; the owner saves the settings.</summary>
    public event Action? DefaultsChanged;

    /// <summary>
    /// Settings changed elsewhere (the Settings window). A panel that was showing the old defaults
    /// follows the new ones; one the user had changed keeps its choices, made valid again.
    /// </summary>
    public void OnSettingsChanged(AudioFormatSpec oldDefaults)
    {
        Spec = Normalised(_spec) == Normalised(oldDefaults) ? _settings.DefaultSpec(_catalog) : _catalog.For(_spec.Format).Resolve(_spec);
        Raise(nameof(NameChoices), nameof(DiffersFromDefaults), nameof(CanResetToDefaults), nameof(DefaultsText));
        RaiseNameDerived();
        RefreshStorage();
    }

    // --- advice about the input --------------------------------------------------------------

    /// <summary>The device a take started now would capture from.</summary>
    private InputOption? EffectiveInput => InputDevices.Effective(_inputs(), _selection());

    /// <summary>The red warning: upsampling, or a resample for no real saving. Null when there's nothing to say.</summary>
    public string? RateWarning
    {
        get
        {
            var device = EffectiveInput;
            var advice = InputDevices.RateAdviceFor(device, _spec.SampleRate, Caps.SampleRates(_spec.Channels));
            if (advice is null || device is null) return null;
            var runs = $"{device.Name} runs at {AudioFormatSpec.HzLabel(advice.DeviceRate)}";
            var why = _spec.SampleRate > advice.DeviceRate
                ? $"so {AudioFormatSpec.HzLabel(_spec.SampleRate)} would be upsampled: a bigger file with nothing more in it."
                : $"so {AudioFormatSpec.HzLabel(_spec.SampleRate)} costs a resample for almost no saving.";
            var hardware = advice.HardwareSupportsRequested
                ? $" Its hardware can run at {AudioFormatSpec.HzLabel(_spec.SampleRate)}: set that as its format in Sound settings."
                : "";
            return $"{runs}, {why}{hardware}";
        }
    }

    /// <summary>The rate the warning's fix would switch to, or null when the format can't encode it.</summary>
    public int? RateWarningFix => InputDevices.RateAdviceFor(EffectiveInput, _spec.SampleRate, Caps.SampleRates(_spec.Channels))?.Suggested;

    public string? RateWarningFixText => RateWarningFix is { } r ? $"Record at {AudioFormatSpec.HzLabel(r)} instead" : null;

    public bool RateWarningMentionsSoundSettings =>
        InputDevices.RateAdviceFor(EffectiveInput, _spec.SampleRate, Caps.SampleRates(_spec.Channels))?.HardwareSupportsRequested == true;

    public RelayCommand FixRateCommand { get; }

    private void FixRate()
    {
        if (RateWarningFix is { } r) SampleRate = r;
    }

    /// <summary>The quiet note: a deliberate lower rate, resampled down from the device's own.</summary>
    public string? RateNote
    {
        get
        {
            var device = EffectiveInput;
            return InputDevices.DownsampleFrom(device, _spec.SampleRate) is { } from && device is not null
                ? $"{device.Name} captures at {AudioFormatSpec.HzLabel(from)}; this will be resampled down to {AudioFormatSpec.HzLabel(_spec.SampleRate)}."
                : null;
        }
    }

    /// <summary>Stereo asked of a mono microphone.</summary>
    public string? ChannelNote => InputDevices.StereoFromMono(EffectiveInput, _spec.Channels)
        ? $"{EffectiveInput!.Name} is a mono microphone, so both stereo channels will carry the same sound at twice the size."
        : null;

    /// <summary>The attached devices or the selection changed.</summary>
    public void OnInputsChanged() => RaiseAdvice();

    private void RaiseAdvice()
    {
        Raise(nameof(RateWarning), nameof(RateWarningFix), nameof(RateWarningFixText), nameof(RateWarningMentionsSoundSettings),
            nameof(RateNote), nameof(ChannelNote));
        RelayCommand.Refresh();
    }

    // --- folder and space -------------------------------------------------------------------

    public string Folder => _settings.EffectiveSaveDirectory;

    public string StorageText
    {
        get
        {
            if (_freeBytes <= 0) return "Free space unknown";
            return $"{StorageInfo.FormatDuration(StorageInfo.AvailableSeconds(_freeBytes, _spec))} of audio fits ({StorageInfo.FormatBytes(_freeBytes)} free)";
        }
    }

    /// <summary>Re-reads the free space (cheap, but not free: it's a system call). Call every few seconds.</summary>
    public void RefreshStorage()
    {
        _freeBytes = StorageInfo.FreeBytes(_settings.EffectiveSaveDirectory);
        RaiseStorage();
    }

    public void OnFolderChanged()
    {
        Raise(nameof(Folder));
        RefreshStorage();
        RaiseNameDerived();
    }

    private void RaiseStorage() => Raise(nameof(StorageText));

    // --- recording in progress ------------------------------------------------------------------

    /// <summary>True while a take is in progress: the panel then describes it and can't be edited.</summary>
    public bool IsLocked
    {
        get => _isLocked;
        private set
        {
            if (Set(ref _isLocked, value)) Raise(nameof(IsEditable), nameof(Heading), nameof(CanResetToDefaults));
        }
    }

    public bool IsEditable => !IsLocked;

    public string Heading => IsLocked ? "This recording" : "Next recording";

    public void Lock(string fileName)
    {
        _lockedFileName = fileName;
        IsLocked = true;
        RaiseNameDerived();
        RelayCommand.Refresh();
    }

    /// <summary>A take ended: start the next one's name afresh (the previous name again, when reuse is on).</summary>
    public void Unlock()
    {
        _lockedFileName = null;
        IsLocked = false;
        BaseName = FileNaming.StartingBaseName(_settings.ReuseLastFilename, _settings.RecentBaseNames, _settings.FilenamePattern, DateTime.Now);
        Raise(nameof(NameChoices));
        RaiseNameDerived();
        RefreshStorage();
        RelayCommand.Refresh();
    }

    /// <summary>Files appeared or went: the "will save as" suffix may have changed.</summary>
    public void OnFilesChanged() => RaiseNameDerived();

    private void RaiseNameDerived() => Raise(nameof(NameError), nameof(ResolvedNameText));
}
