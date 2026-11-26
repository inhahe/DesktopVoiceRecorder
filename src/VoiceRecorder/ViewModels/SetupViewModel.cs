using VoiceRecorder.Capture;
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
/// start from the defaults in Settings and stay as set until changed or reset, for further takes and
/// after a restart (<see cref="AppSettings.NextRecording"/>); "Reset to defaults" and "Make these the
/// defaults" say which is which.</para>
/// <para>While a take is in progress the panel describes it and is locked; Settings changes made
/// meanwhile reach it when the take ends.</para>
/// </remarks>
public sealed class SetupViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly EncoderCatalog _catalog;
    private readonly Func<IReadOnlyList<InputOption>> _inputs;
    private readonly Func<InputSelection> _selection;
    private readonly Func<DateTime> _now;
    private readonly Func<string, bool> _fileExists;
    private string _baseName = "";
    private string? _autoName;
    private bool _nameIsAppChoice;
    private readonly BackgroundQuery _nameQuery = new("Looking up the next file name");
    private readonly BackgroundQuery _storageQuery = new("Reading the free space");
    private (string BaseName, string Extension, string Folder)? _resolvedFor;
    private string? _resolvedName;
    private string? _freshChoice;
    private IReadOnlyList<NameChoice> _nameChoices = [];
    private bool _isLocked;
    private string? _lockedFileName;
    private long _freeBytes;
    private AudioFormatSpec? _defaultsBeforeLock;

    /// <param name="inputs">The attached devices, for the advice about the input.</param>
    /// <param name="selection">The chosen input.</param>
    /// <param name="now">The clock timestamp names are made from.</param>
    /// <param name="fileExists">Whether a file is at a path, for the name preview's suffix.</param>
    /// <param name="takeMode">How the take being recorded is really captured (null when none is): during a take, the panel describes that, not what the settings would ask for.</param>
    public SetupViewModel(AppSettings settings, EncoderCatalog catalog, Func<IReadOnlyList<InputOption>> inputs,
        Func<InputSelection> selection, Func<DateTime>? now = null, Func<string, bool>? fileExists = null,
        Func<CaptureMode?>? takeMode = null)
    {
        _takeMode = takeMode ?? (() => null);
        _settings = settings;
        _catalog = catalog;
        _inputs = inputs;
        _selection = selection;
        _now = now ?? (() => DateTime.Now);
        _fileExists = fileExists ?? File.Exists;
        Picker = new FormatPickerViewModel(catalog, settings.NextRecordingSpec(catalog));
        Picker.SpecChanged += OnSpecChanged;
        FixRateCommand = new RelayCommand(FixRate, () => RateWarningFix is not null && !IsLocked);
        ResetToDefaultsCommand = new RelayCommand(() => Picker.Spec = _settings.DefaultSpec(_catalog), () => CanResetToDefaults);
        MakeDefaultsCommand = new RelayCommand(MakeDefaults, () => DiffersFromDefaults);
        ResetName();
        RefreshAutoName();
        RefreshStorage();
    }

    // --- the name ---------------------------------------------------------------------

    /// <summary>The name in the box; set here, it is the user's (typed, or bound from the box).</summary>
    public string BaseName
    {
        get => _baseName;
        set => SetName(value, byUser: true);
    }

    /// <summary>
    /// The user picked <paramref name="value"/> from the ▾ list. Said separately from the box's text
    /// because a pick of what the box already holds changes no text, yet still makes it the user's.
    /// </summary>
    public void PickName(string value) => SetName(value, byUser: true);

    /// <param name="byUser">
    /// The user's choice (typed or picked), which a Settings change keeps; else the app's own (a
    /// reset, or a timestamp renewed), which leaves whose choice the name is as it was.
    /// </param>
    private void SetName(string value, bool byUser)
    {
        if (byUser)
        {
            _nameIsAppChoice = false;
            // Picking the ▾ list's fresh timestamp makes it a timestamp name again.
            if (value == _freshChoice) _autoName = value;
        }
        if (Set(ref _baseName, value, nameof(BaseName))) RaiseNameDerived();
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
            var lookup = NameLookup();
            // Until the lookup for this name is back, the name without a suffix: almost always the
            // answer, so the line doesn't flicker as the name is typed.
            return $"Will save as {(lookup == _resolvedFor ? _resolvedName : $"{lookup.BaseName}.{lookup.Extension}")}";
        }
    }

    /// <summary>What decides the suffix: the name, the format's extension and the folder.</summary>
    private (string BaseName, string Extension, string Folder) NameLookup() =>
        (BaseName.Trim(), Spec.Format.Extension(), _settings.EffectiveSaveDirectory);

    /// <summary>
    /// Finds the first free "_2", "_3", … for the name, in the background: each candidate is a check
    /// for an existing file, and this runs on every keystroke.
    /// </summary>
    private void ResolveName()
    {
        if (IsLocked || NameError is not null) return;
        var lookup = NameLookup();
        _nameQuery.Run(lookup,
            () => FileNaming.NextAvailableName(lookup.BaseName, lookup.Extension, n => _fileExists(Path.Combine(lookup.Folder, n))),
            name =>
            {
                (_resolvedFor, _resolvedName) = (lookup, name);
                Raise(nameof(ResolvedNameText));
            });
    }

    /// <summary>The ▾ list: a fresh timestamp, then the remembered names.</summary>
    public IReadOnlyList<NameChoice> NameChoices => _nameChoices;

    private string FreshName() => FileNaming.SuggestedBaseName(_settings.FilenamePattern, _now());

    /// <summary>
    /// True while the name box holds a timestamp the app made and nobody has typed over. Such a
    /// name stands for "now", so it is renewed rather than kept: a take started hours after the
    /// panel was reset is named for when it started.
    /// </summary>
    private bool NameIsTimestamp => _autoName is not null && BaseName == _autoName;

    /// <summary>The name box starts over: the previous recording's name when reuse is on, else a fresh timestamp.</summary>
    private void ResetName()
    {
        var recent = _settings.RecentBaseNames;
        if (_settings.ReuseLastFilename && recent.Count > 0)
        {
            _autoName = null;
            SetName(recent[0], byUser: false);
        }
        else
        {
            _autoName = FreshName();
            SetName(_autoName, byUser: false);
        }
        _nameIsAppChoice = true;
    }

    /// <summary>
    /// Brings timestamps up to date: an untouched timestamp name, and the ▾ list's fresh entry.
    /// Called when the list opens and when the window is brought back to the front.
    /// </summary>
    public void RefreshAutoName()
    {
        var fresh = FreshName();
        if (!IsLocked && NameIsTimestamp)
        {
            _autoName = fresh;
            SetName(fresh, byUser: false);
        }
        _freshChoice = fresh;
        _nameChoices = [new NameChoice($"New timestamp ({fresh})", fresh, IsFresh: true),
            .. _settings.RecentBaseNames.Select(n => new NameChoice(n, n))];
        Raise(nameof(NameChoices));
    }

    /// <summary>The base name to record under now; an untouched timestamp is renewed to this moment first.</summary>
    public string NameForTake()
    {
        if (NameIsTimestamp)
        {
            _autoName = FreshName();
            SetName(_autoName, byUser: false);
        }
        return BaseName.Trim();
    }

    // --- the format ------------------------------------------------------------------

    public FormatPickerViewModel Picker { get; }

    public AudioFormatSpec Spec => Picker.Spec;

    /// <summary>
    /// What the next run's panel starts with has been written to the settings (see
    /// <see cref="StoreSpec"/>); the owner saves them. Raised on every change of the spec or the
    /// defaults, many in a row while a list is being stepped through.
    /// </summary>
    public event Action? SpecStored;

    /// <summary>
    /// Writes what the next run's panel starts with: null while the panel follows the defaults, so
    /// that run starts from them as they are then, resolved for its encoders; else the panel's own
    /// choice. A panel locked for a take that was showing the defaults when Settings changed them is
    /// following them too, though it moves to them only once the take ends: a run cut short before
    /// then must not bring the old defaults back as a choice of the panel's.
    /// </summary>
    private void StoreSpec()
    {
        var follows = !DiffersFromDefaults || _defaultsBeforeLock is { } old && Normalised(Spec) == Normalised(old);
        _settings.NextRecording = follows ? null : StoredSpec.From(Spec);
        SpecStored?.Invoke();
    }

    private void OnSpecChanged()
    {
        StoreSpec();
        Raise(nameof(Spec), nameof(DiffersFromDefaults), nameof(CanResetToDefaults), nameof(DefaultsText));
        RaiseNameDerived();
        RaiseAdvice();
        RaiseStorage();
        RelayCommand.Refresh();
    }

    // --- defaults ----------------------------------------------------------------------

    public bool DiffersFromDefaults => Normalised(Spec) != Normalised(_settings.DefaultSpec(_catalog));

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

    private void MakeDefaults()
    {
        _settings.SetDefaults(Spec);
        StoreSpec();
        DefaultsChanged?.Invoke();
        RaiseDefaults();
    }

    /// <summary>The defaults were changed from here; the owner saves the settings.</summary>
    public event Action? DefaultsChanged;

    /// <summary>
    /// Settings changed elsewhere (the Settings window); <paramref name="oldDefaults"/> is what the
    /// defaults were. A panel that was showing the old defaults follows the new ones; one the user
    /// had changed keeps its choices. During a take the panel describes the take, so the change
    /// waits for it to end.
    /// </summary>
    public void OnSettingsChanged(AudioFormatSpec oldDefaults)
    {
        RaiseAdvice(); // the processing mode decides whether the rate is captured as it is
        if (IsLocked)
        {
            _defaultsBeforeLock ??= oldDefaults;
            StoreSpec();
            RaiseDefaults();
            return;
        }
        ApplySettings(oldDefaults);
    }

    private void ApplySettings(AudioFormatSpec oldDefaults)
    {
        Picker.Spec = Normalised(Spec) == Normalised(oldDefaults) ? _settings.DefaultSpec(_catalog) : Spec;
        StoreSpec(); // a choice kept may now be the defaults, and then follows them
        // A name the app chose starts again under the new settings (reuse turned off, the remembered
        // names forgotten, a new pattern); one the user typed or picked from the list is kept.
        if (_nameIsAppChoice) ResetName();
        RefreshAutoName();
        RaiseDefaults();
        RaiseNameDerived();
        RefreshStorage();
    }

    private void RaiseDefaults()
    {
        Raise(nameof(DiffersFromDefaults), nameof(CanResetToDefaults), nameof(DefaultsText));
        RelayCommand.Refresh();
    }

    // --- advice about the input --------------------------------------------------------------

    /// <summary>The device a take started now would capture from.</summary>
    private InputOption? EffectiveInput => InputDevices.Effective(_inputs(), _selection());

    private readonly Func<CaptureMode?> _takeMode;

    /// <summary>
    /// Exclusive capture straight from the hardware at the recording's rate: nothing to warn about.
    /// During a take, as it is really captured (Exclusive may have been refused), not as the settings ask.
    /// </summary>
    private bool Native => InputDevices.CapturedNatively(EffectiveInput, Spec.SampleRate, _takeMode() ?? _settings.CaptureMode);

    private InputDevices.RateAdvice? Advice => InputDevices.RateAdviceFor(EffectiveInput, Spec.SampleRate, Picker.AcceptedRates, Native);

    /// <summary>The red warning: upsampling, or a resample for no real saving. Null when there's nothing to say.</summary>
    public string? RateWarning
    {
        get
        {
            var device = EffectiveInput;
            if (Advice is not { } advice || device is null) return null;
            var rate = AudioFormatSpec.HzLabel(Spec.SampleRate);
            var why = Spec.SampleRate > advice.DeviceRate
                ? $"so {rate} would be upsampled: a bigger file with nothing more in it."
                : $"so {rate} costs a resample for almost no saving.";
            var hardware = advice.HardwareSupportsRequested
                ? $" Its hardware can run at {rate}: set that as its format in Sound settings."
                : "";
            return $"{device.Name} runs at {AudioFormatSpec.HzLabel(advice.DeviceRate)}, {why}{hardware}";
        }
    }

    /// <summary>The rate the warning's fix would switch to, or null when the format can't encode it.</summary>
    public int? RateWarningFix => Advice?.Suggested;

    public string? RateWarningFixText => RateWarningFix is { } r ? $"Record at {AudioFormatSpec.HzLabel(r)} instead" : null;

    public bool RateWarningMentionsSoundSettings => Advice?.HardwareSupportsRequested == true;

    public RelayCommand FixRateCommand { get; }

    private void FixRate()
    {
        if (RateWarningFix is { } r) Picker.SampleRate = r;
    }

    /// <summary>The quiet note: a deliberate lower rate, resampled down from the device's own.</summary>
    public string? RateNote
    {
        get
        {
            var device = EffectiveInput;
            if (device is null) return null;
            if (Native) return $"Captured straight from {device.Name}'s hardware at {AudioFormatSpec.HzLabel(Spec.SampleRate)}, with no other app using it.";
            var rate = AudioFormatSpec.HzLabel(Spec.SampleRate);
            // During a take, the window's processing note says how it is actually being captured.
            var shared = !IsLocked && _settings.CaptureMode == CaptureMode.Exclusive && device.NativeRates.Count > 0
                ? $"{device.Name}'s hardware doesn't run at {rate}, so this recording will be shared, not exclusive. "
                : "";
            return InputDevices.DownsampleFrom(device, Spec.SampleRate) is { } from
                ? $"{shared}{device.Name} captures at {AudioFormatSpec.HzLabel(from)}; this will be resampled down to {rate}."
                : shared.Length > 0 ? shared.TrimEnd() : null;
        }
    }

    /// <summary>Stereo asked of a mono microphone.</summary>
    public string? ChannelNote => InputDevices.StereoFromMono(EffectiveInput, Spec.Channels)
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

    public string StorageText => _freeBytes <= 0
        ? "Free space unknown"
        : $"{StorageInfo.FormatDuration(StorageInfo.AvailableSeconds(_freeBytes, Spec))} of audio fits ({StorageInfo.FormatBytes(_freeBytes)} free)";

    /// <summary>Re-reads the free space, in the background (see <see cref="BackgroundQuery"/>). Call every few seconds.</summary>
    public void RefreshStorage()
    {
        var folder = _settings.EffectiveSaveDirectory;
        _storageQuery.Run(folder, () => StorageInfo.FreeBytes(folder), free =>
        {
            _freeBytes = free;
            RaiseStorage();
        });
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
        RaiseAdvice(); // the rate note says less during a take
        RelayCommand.Refresh();
    }

    /// <summary>
    /// A take is starting (which can take a dropped share's timeout): nothing in the panel changes
    /// under it, so what it describes once locked is what the take records. Settings applied
    /// meanwhile wait, as during a take. <see cref="Lock"/> follows if it starts, <see cref="Thaw"/> if not.
    /// </summary>
    public void Freeze()
    {
        if (IsLocked) return;
        IsLocked = true;
        RaiseNameDerived();
        RaiseAdvice();
        RelayCommand.Refresh();
    }

    /// <summary>The take didn't start: the panel is as it was, name and all, with settings changed meanwhile applied.</summary>
    public void Thaw()
    {
        if (!IsLocked || _lockedFileName is not null) return; // locked for a take that did start
        IsLocked = false;
        if (_defaultsBeforeLock is { } old)
        {
            _defaultsBeforeLock = null;
            ApplySettings(old);
        }
        RaiseNameDerived();
        RaiseAdvice();
        RelayCommand.Refresh();
    }

    /// <summary>A take ended: settings changed meanwhile apply, and the next name starts afresh.</summary>
    public void Unlock()
    {
        _lockedFileName = null;
        IsLocked = false;
        RaiseAdvice();
        if (_defaultsBeforeLock is { } old)
        {
            _defaultsBeforeLock = null;
            ApplySettings(old);
        }
        ResetName();
        RefreshAutoName();
        RaiseNameDerived();
        RefreshStorage();
        RelayCommand.Refresh();
    }

    /// <summary>Files appeared or went: the "will save as" suffix may have changed.</summary>
    public void OnFilesChanged() => RaiseNameDerived();

    private void RaiseNameDerived()
    {
        Raise(nameof(NameError), nameof(ResolvedNameText));
        ResolveName();
    }
}
