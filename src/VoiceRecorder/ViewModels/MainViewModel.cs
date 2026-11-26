using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Recording;
using VoiceRecorder.Settings;

namespace VoiceRecorder.App.ViewModels;

/// <summary>What the main view model asks of its window.</summary>
public interface IMainView
{
    void ShowError(string title, string message);

    /// <summary>Asks for a folder; null when cancelled.</summary>
    string? PickFolder(string initial);

    /// <summary>
    /// Draws the user's eye to <paramref name="message"/> when the window isn't in front: the
    /// taskbar button flashes and a sound plays, or, hidden in the notification area, a
    /// notification says it.
    /// </summary>
    void Attention(string message);

    /// <summary>Puts the keyboard in the file-name box.</summary>
    void FocusName();
}

/// <summary>One row of the input selector.</summary>
/// <param name="Selection">What choosing it selects.</param>
/// <param name="Name">The first line.</param>
/// <param name="Detail">The second line: bus, rate, channels.</param>
/// <param name="IsMissing">A remembered device that isn't attached; shown so the selector can say so.</param>
public sealed record InputItem(InputSelection Selection, string Name, string Detail, bool IsMissing = false)
{
    public override string ToString() => Name;
}

/// <summary>Why the input prompt is up; see <see cref="MainViewModel.SyncPrompt"/>.</summary>
public enum PromptKind
{
    None,

    /// <summary>Record was pressed while the chosen input is unplugged. Choosing an input carries on.</summary>
    BeforeRecording,

    /// <summary>The input went mid-recording and the recorder paused. Mirrors <see cref="Recorder.PausedForInput"/>.</summary>
    DuringRecording,
}

/// <summary>What the taskbar shows.</summary>
public enum TaskbarState
{
    Idle,
    Recording,
    Paused,
    NeedsAttention,
}

/// <summary>The main window's state and commands.</summary>
public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly EncoderCatalog _catalog;
    private readonly Recorder _recorder;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _saveSoon;
    private IMainView? _view;
    private bool _rebuildingInputs;
    private InputItem? _selectedInput;
    private PromptKind _prompt;
    private Action? _promptThen;
    private string? _statusMessage;
    private string? _statusFile;
    private readonly BackgroundQuery _sizeQuery = new("Reading the recording's size");
    private bool _statusIsError;
    private string? _privacyMessage;
    private string _timerText = "00:00";
    private bool _isClipping;
    private string? _liveFileText;
    private int _ticks;
    private bool _isStarting;
    private bool _startCancelled;
    private TaskCompletionSource? _startSettled;
    private int _startAttempt; // which Begin is the current one: an earlier one's end mustn't end it
    private int _folderRequest; // which SetFolderAsync is the latest: only its check may apply
    private bool _disposed;

    public MainViewModel(AppSettings settings, SettingsStore store, EncoderCatalog catalog, Recorder recorder, Dispatcher dispatcher)
    {
        _settings = settings;
        _store = store;
        _catalog = catalog;
        _recorder = recorder;

        recorder.Input = settings.Input;
        recorder.GainDb = settings.ClampedGainDb;
        recorder.CaptureMode = settings.CaptureMode;
        recorder.StateChanged += OnRecorderStateChanged;
        recorder.InputPauseChanged += OnInputPauseChanged;
        recorder.InputsChanged += OnInputsChanged;
        recorder.Stopped += OnStopped;
        recorder.MonitoringFailed += message => _view?.ShowError("Monitoring stopped", message);

        Setup = new SetupViewModel(settings, catalog, () => recorder.Inputs, () => recorder.Input,
            takeMode: () => recorder.State == RecorderState.Recording ? recorder.EffectiveMode : null);
        Setup.DefaultsChanged += () =>
        {
            Save();
            SetStatus("Saved these settings as the defaults.");
        };
        Recordings = new RecordingsViewModel(dispatcher);
        Recordings.FilesChanged += Setup.OnFilesChanged;
        Recordings.Player.PropertyChanged += (_, e) =>
        {
            // A recording loaded, playing or paused moves the meters to it, or back.
            if (e.PropertyName is nameof(PlayerViewModel.IsPlaying) or nameof(PlayerViewModel.Meters))
                Raise(nameof(MetersActive), nameof(MeterSource), nameof(MeterSampleRate), nameof(MeterChannels));
        };
        Recordings.SetFolder(settings.EffectiveSaveDirectory);

        RecordCommand = new RelayCommand(Record, () => IsIdle && !IsStarting && !IsCheckingFolder);
        PauseCommand = new RelayCommand(PauseOrResume, () => _recorder.IsRecording);
        StopCommand = new RelayCommand(() => _ = _recorder.StopAsync(), () => _recorder.IsRecording);
        ResetGainCommand = new RelayCommand(() =>
        {
            GainDb = 0;
            SetStatus("Gain reset to 0 dB.");
        }, () => GainDb != 0);
        PromptChooseCommand = new RelayCommand(p => ChooseFromPrompt((InputItem)p!), p => p is InputItem);
        PromptDismissCommand = new RelayCommand(DismissPrompt);
        OpenPrivacySettingsCommand = new RelayCommand(() => Shell.Open(MicrophonePrivacy.SettingsUri));
        OpenSoundSettingsCommand = new RelayCommand(Shell.OpenSoundRecordingSettings);
        ShowStatusFileCommand = new RelayCommand(ShowStatusFile, () => _statusFile is not null);
        ChangeFolderCommand = new RelayCommand(ChangeFolder, () => !_recorder.IsRecording && !IsStarting && !IsCheckingFolder);
        OpenFolderCommand = new RelayCommand(OpenFolder);

        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Tick(), dispatcher);
        _saveSoon = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _saveSoon!.Stop();
            Save();
        }, dispatcher);
        _saveSoon.Stop();
        Setup.SpecStored += SaveSoon;

        RebuildInputItems();
        CheckPrivacy();
    }

    public void Attach(IMainView view) => _view = view;

    public SetupViewModel Setup { get; }

    public RecordingsViewModel Recordings { get; }

    public Recorder Recorder => _recorder;

    public AppSettings Settings => _settings;

    public EncoderCatalog Catalog => _catalog;

    // --- the input --------------------------------------------------------------------

    public ObservableCollection<InputItem> InputItems { get; } = [];

    public InputItem? SelectedInput
    {
        get => _selectedInput;
        set
        {
            if (_rebuildingInputs || value is null || value == _selectedInput) return;
            _selectedInput = value;
            Raise();
            if (value.IsMissing) return; // re-selecting the absent device changes nothing
            ApplyInput(value.Selection);
        }
    }

    /// <summary>The chosen input isn't attached: Record will ask rather than use another mic.</summary>
    public bool InputMissing => InputDevices.IsUnavailable(_recorder.Inputs, _recorder.Input);

    private void ApplyInput(InputSelection selection)
    {
        _settings.Input = selection;
        Save();
        _recorder.Input = selection; // moves a running capture, or resumes a pause that waited for an input
        AppLog.Info($"Input set to {InputDevices.DisplayName(selection)}");
        RebuildInputItems();
        Setup.OnInputsChanged();
        SyncPrompt();
    }

    private void RebuildInputItems()
    {
        _rebuildingInputs = true;
        try
        {
            var inputs = _recorder.Inputs;
            var selection = _recorder.Input;
            var current = InputDevices.Effective(inputs, InputSelection.Automatic);
            var items = new List<InputItem>
            {
                new(InputSelection.Automatic, InputDevices.AutomaticLabel,
                    current is null ? "No microphone connected" : $"Currently {current.Name}"),
            };
            items.AddRange(inputs.Select(o => new InputItem(InputSelection.Of(o), o.Name, o.Detail)));
            InputItem? selected;
            if (selection.IsAutomatic) selected = items[0];
            else if (InputDevices.Match(inputs, selection) is { } match) selected = items.First(i => i.Selection.Id == match.Id);
            else
            {
                selected = new InputItem(selection, InputDevices.DisplayName(selection) + InputDevices.DisconnectedSuffix,
                    "Not connected: plug it in, or choose another input", IsMissing: true);
                items.Add(selected);
            }

            InputItems.Clear();
            foreach (var i in items) InputItems.Add(i);
            _selectedInput = selected;
        }
        finally
        {
            _rebuildingInputs = false;
        }
        Raise(nameof(SelectedInput), nameof(InputMissing), nameof(PromptChoices), nameof(CapturingFromText), nameof(ProcessingNote));
    }

    private void OnInputsChanged()
    {
        RebuildInputItems();
        Setup.OnInputsChanged();
        SyncPrompt();
    }

    /// <summary>"Recording from: X", "Monitoring: X", or why nothing is being captured.</summary>
    public string? CapturingFromText => _recorder.State switch
    {
        RecorderState.Recording when _recorder.CapturingFrom is { } d => $"Recording from {d}",
        RecorderState.Recording or RecorderState.Monitoring when _recorder.RetryingInput =>
            $"Reconnecting to {InputDevices.DisplayName(_recorder.Input)}…",
        RecorderState.Recording when _recorder.PausedForInput => $"Waiting for {InputDevices.DisplayName(_recorder.Input)}",
        RecorderState.Monitoring when _recorder.CapturingFrom is { } d => $"Monitoring {d}",
        RecorderState.Monitoring when _recorder.InputProblem is { } problem && !InputMissing =>
            $"Couldn't open {InputDevices.DisplayName(_recorder.Input)} ({problem}). Turn Monitor off and on again to retry.",
        RecorderState.Monitoring => $"Waiting for {InputDevices.DisplayName(_recorder.Input)} to be connected",
        _ => null,
    };

    /// <summary>Says so when the processing asked for isn't the one had: Raw on a device without it, Exclusive refused.</summary>
    public string? ProcessingNote => _recorder.ModeNote;

    // --- the input prompt ---------------------------------------------------------------------

    public PromptKind Prompt => _prompt;

    public bool PromptVisible => _prompt != PromptKind.None;

    public string PromptTitle => _prompt == PromptKind.BeforeRecording ? "Input not connected" : "Input disconnected — recording paused";

    public string PromptMessage
    {
        get
        {
            var name = InputDevices.DisplayName(_recorder.Input);
            if (_prompt == PromptKind.BeforeRecording)
                return _recorder.Input.IsAutomatic
                    ? "No microphone is connected. Plug one in to record."
                    : $"{name} isn't connected. Plug it in, or choose another input to record from.";
            // Attached but unusable (taken exclusively by another app, say, or dropping out
            // repeatedly): plugging it in isn't the remedy, and choosing it again retries.
            if (!InputMissing && _recorder.InputProblem is { } problem)
                return $"{name} stopped working ({problem}), so recording is paused. Choose it below to try again, or choose another input.";
            return _recorder.Input.IsAutomatic
                ? "The microphone was disconnected, so recording is paused. It carries on when one is connected."
                : $"{name} was disconnected, so recording is paused. Plug it back in to carry on, or choose another input.";
        }
    }

    public string PromptDismissText => _prompt == PromptKind.BeforeRecording ? "Cancel" : "Stay paused";

    /// <summary>The inputs the prompt offers: everything attached, and Automatic.</summary>
    public IReadOnlyList<InputItem> PromptChoices => InputItems.Where(i => !i.IsMissing && (i.Selection.IsAutomatic ? _recorder.Inputs.Count > 0 : true)).ToList();

    public RelayCommand PromptChooseCommand { get; }

    public RelayCommand PromptDismissCommand { get; }

    /// <summary>Record was pressed (or was carrying on) while the chosen input is unplugged.</summary>
    private void RequireInput(Action then)
    {
        _prompt = PromptKind.BeforeRecording;
        _promptThen = then;
        RaisePrompt();
        _view?.Attention(PromptMessage);
    }

    /// <summary>
    /// Keeps the prompt in step with the recorder and the devices: raises it whenever the recorder
    /// is paused for its input, takes it down once it no longer applies, and carries on with an
    /// interrupted Record once the input is there.
    /// </summary>
    private void SyncPrompt()
    {
        // While another try at a listed device is due, asking (and the alert that comes with it)
        // would be premature: the status line says it is reconnecting instead.
        var waiting = _recorder.PausedForInput && !_recorder.RetryingInput;
        switch (_prompt)
        {
            case PromptKind.None when waiting:
                _prompt = PromptKind.DuringRecording;
                _view?.Attention(PromptMessage);
                break;
            case PromptKind.DuringRecording when !waiting:
                ClosePrompt();
                break;
            case PromptKind.BeforeRecording when _recorder.IsRecording:
                ClosePrompt();
                break;
            case PromptKind.BeforeRecording when !InputMissing:
                var then = _promptThen;
                ClosePrompt();
                then?.Invoke();
                break;
        }
        RaisePrompt();
    }

    private void ChooseFromPrompt(InputItem item)
    {
        var then = _prompt == PromptKind.BeforeRecording ? _promptThen : null;
        ClosePrompt();
        ApplyInput(item.Selection); // mid-recording, this alone resumes
        then?.Invoke();
    }

    /// <summary>
    /// Cancel before recording; "Stay paused" during one, which makes the pause the user's own, so
    /// the input coming back doesn't resume the take behind their back.
    /// </summary>
    private void DismissPrompt()
    {
        var during = _prompt == PromptKind.DuringRecording;
        ClosePrompt();
        if (during) _recorder.HoldPause();
    }

    private void ClosePrompt()
    {
        _prompt = PromptKind.None;
        _promptThen = null;
        RaisePrompt();
    }

    private void RaisePrompt()
    {
        Raise(nameof(Prompt), nameof(PromptVisible), nameof(PromptTitle), nameof(PromptMessage), nameof(PromptDismissText),
            nameof(PromptChoices), nameof(TaskbarState));
        RelayCommand.Refresh();
    }

    private void OnInputPauseChanged(bool paused)
    {
        if (paused)
        {
            AppLog.Info($"Paused: {InputDevices.DisplayName(_recorder.Input)} was lost ({_recorder.InputProblem ?? "disconnected"})");
            SyncPrompt();
        }
        else
        {
            AppLog.Info($"Resumed on {_recorder.CapturingFrom}");
            SyncPrompt();
            SetStatus($"Recording resumed — {_recorder.CapturingFrom}");
        }
    }

    // --- transport --------------------------------------------------------------------

    public RelayCommand RecordCommand { get; }

    public RelayCommand PauseCommand { get; }

    public RelayCommand StopCommand { get; }

    public bool IsRecording => _recorder.IsRecording;

    public bool IsIdle => _recorder.State is RecorderState.Idle or RecorderState.Monitoring;

    public bool IsPaused => _recorder.IsPaused;

    /// <summary>Recording and not paused: audio is going into the file.</summary>
    public bool IsCapturing => _recorder.IsRecording && !_recorder.IsPaused;

    public string PauseText => _recorder.IsPaused ? "Resume" : "Pause";

    public string TimerText
    {
        get => _timerText;
        private set => Set(ref _timerText, value);
    }

    public string StateText => IsStarting ? "Starting…" : _recorder.State switch
    {
        RecorderState.Recording when _recorder.PausedForInput && _recorder.RetryingInput => "Paused — reconnecting",
        RecorderState.Recording when _recorder.PausedForInput => "Paused — input disconnected",
        RecorderState.Recording when _recorder.IsPaused => "Paused",
        RecorderState.Recording => "Recording",
        RecorderState.Saving => "Saving…",
        RecorderState.Monitoring => "Monitoring input",
        _ => "Ready",
    };

    public TaskbarState TaskbarState => _recorder.State switch
    {
        // Reconnecting isn't yet something for the user to act on: paused, not a warning.
        RecorderState.Recording when _recorder.PausedForInput && !_recorder.RetryingInput || _prompt != PromptKind.None => TaskbarState.NeedsAttention,
        RecorderState.Recording when _recorder.IsPaused => TaskbarState.Paused,
        RecorderState.Recording => TaskbarState.Recording,
        _ => _prompt != PromptKind.None ? TaskbarState.NeedsAttention : TaskbarState.Idle,
    };

    public string WindowTitle => _recorder.State switch
    {
        RecorderState.Recording when _recorder.IsPaused => $"Paused {TimerText} — Voice Recorder",
        RecorderState.Recording => $"● {TimerText} — Voice Recorder",
        RecorderState.Saving => "Saving — Voice Recorder",
        _ => "Voice Recorder",
    };

    /// <summary>"Interview_2.m4a · 1.2 MB" while recording.</summary>
    public string? LiveFileText
    {
        get => _liveFileText;
        private set => Set(ref _liveFileText, value);
    }

    /// <summary>
    /// From Record until the take has started or failed. The file is reserved and the encoder
    /// started off the UI thread meanwhile: both touch the drive, which on a network share that has
    /// dropped can take the OS's timeout (tens of seconds) to answer, and the window must stay alive.
    /// </summary>
    public bool IsStarting
    {
        get => _isStarting;
        private set
        {
            if (!Set(ref _isStarting, value)) return;
            Raise(nameof(StateText));
            RelayCommand.Refresh();
        }
    }

    /// <summary>Completes once a take that was starting has started or failed; at once when none is.</summary>
    public Task WhenStartSettled => _startSettled?.Task ?? Task.CompletedTask;

    /// <summary>The window is closing: a take still starting is discarded instead of started.</summary>
    public void CancelStart() => _startCancelled = true;

    private void Record()
    {
        if (!IsIdle || IsStarting) return;
        if (IsCheckingFolder)
        {
            // The take would go to the folder being replaced.
            const string wait = "Recording can start once the new save folder has been checked.";
            SetStatus(wait, error: true);
            _view?.Attention(wait);
            return;
        }
        if (Setup.NameError is { } problem)
        {
            SetStatus(problem, error: true);
            _view?.FocusName();
            _view?.Attention($"Nothing is being recorded: {problem}"); // Record may have come from a shortcut or the tray
            return;
        }
        if (InputMissing)
        {
            RequireInput(Record);
            return;
        }
        Begin();
    }

    /// <summary>Starts the take Record asked for; see <see cref="IsStarting"/>.</summary>
    private async void Begin()
    {
        // Each start keeps its own completion: one that failed (and cleared IsStarting before its
        // dialog) may still be ending while the next has begun.
        var attempt = ++_startAttempt;
        var settled = new TaskCompletionSource();
        _startCancelled = false;
        _startSettled = settled;
        IsStarting = true;
        var spec = Setup.Spec;
        var name = Setup.NameForTake();
        Setup.Freeze(); // what the panel shows is what is being started
        var started = false;
        try
        {
            started = await StartTakeAsync(spec, name, _settings.EffectiveSaveDirectory);
        }
        finally
        {
            // An earlier start that failed ends while a later one may be starting: only the current
            // one's end gives the panel back.
            if (!started && attempt == _startAttempt) Setup.Thaw();
            if (attempt == _startAttempt) IsStarting = false;
            settled.TrySetResult();
        }
    }

    /// <returns>Whether the take started.</returns>
    private async Task<bool> StartTakeAsync(AudioFormatSpec spec, string baseName, string folder)
    {
        // Not "Starting…" behind the dialog that says it didn't; and no dialog at all for a start
        // the window closing called off.
        void Fail(string title, string message)
        {
            IsStarting = false;
            if (!_startCancelled && !_disposed) _view?.ShowError(title, message);
        }

        string path;
        try
        {
            path = await Task.Run(() => FileNaming.ReserveUniqueFile(folder, baseName, spec.Format.Extension()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Fail("Can't save here", $"A recording can't be created in {folder}:\n\n{e.Message}\n\nChoose another folder.");
            return false;
        }
        if (_startCancelled || _disposed)
        {
            await Task.Run(() => Recorder.DeleteIfEmpty(path)); // the reservation, without an encoder started in it
            return false;
        }

        PreparedTake take;
        try
        {
            take = await Task.Run(() => _recorder.PrepareTake(spec, path));
        }
        catch (Exception e)
        {
            AppLog.Error($"Starting a recording to {path} failed", e);
            Fail("Recording failed", e.Message);
            return false;
        }
        if (_startCancelled || _disposed)
        {
            await Task.Run(take.Dispose); // discards it, reserved file and all
            return false;
        }

        try
        {
            _recorder.StartRecording(take);
        }
        catch (Exception e) when (e is InputUnavailableException or CaptureDeviceLostException)
        {
            // Unplugged between the check and the open. (One lost during the open but still listed
            // doesn't throw: the take starts paused for it and the open is retried.)
            RequireInput(Record);
            return false;
        }
        catch (MicrophoneAccessDeniedException e)
        {
            CheckPrivacy(denied: true);
            Fail("Microphone blocked", e.Message);
            return false;
        }
        catch (Exception e)
        {
            AppLog.Error($"Starting a recording to {path} failed", e);
            Fail("Recording failed", e.Message);
            return false;
        }

        // Remember what was typed, not the suffixed result, so the next take starts from the same name.
        _settings.RememberBaseName(baseName);
        Save();
        AppLog.Info($"Recording {path} ({spec.Summary()}) from {_recorder.CapturingFrom}, {_recorder.EffectiveMode}");
        Setup.Lock(Path.GetFileName(path));
        Recordings.SetFolder(folder);
        Recordings.SetRecording(path);
        ClearStatus();
        return true;
    }

    /// <summary>The Record / stop shortcut: records when nothing is being recorded, stops the take when one is.</summary>
    public void RecordOrStop()
    {
        if (_recorder.IsRecording) StopCommand.Execute(null);
        else Record(); // which says why when it can't, unlike a command that is merely disabled
    }

    /// <summary>The Pause / resume shortcut: does nothing when no take is being recorded.</summary>
    public void PauseOrResumeIfRecording()
    {
        if (PauseCommand.CanExecute(null)) PauseCommand.Execute(null);
    }

    private void PauseOrResume()
    {
        if (!_recorder.IsRecording) return;
        if (_recorder.IsPaused)
        {
            // Refused while the chosen input is missing; the recorder then waits for it, and the
            // prompt comes up to ask for it.
            if (!_recorder.Resume()) SyncPrompt();
        }
        else
        {
            _recorder.Pause();
        }
    }

    private void OnStopped(StopReport report)
    {
        Setup.Unlock();
        Recordings.SetRecording(null);
        var name = report.File is null ? null : Path.GetFileName(report.File);
        AppLog.Info($"Stopped: {report.File ?? "(no file)"}, {report.Duration}, clipped {report.ClippedSamples}, error {report.Error ?? "none"}");
        if (report.Error is not null && name is not null)
        {
            _view?.ShowError("Recording ended with an error",
                $"The recording hit an error: {report.Error}\n\nEverything recorded up to that point was saved as {name}.");
            SetStatus($"Saved {name} after an error.", error: true, file: report.File);
        }
        else if (report.Error is not null)
        {
            _view?.ShowError("Recording failed", report.Error);
        }
        else if (name is not null)
        {
            var clipped = report.ClippedSamples > 0 ? " — the audio clipped; try a lower gain" : "";
            var size = report.Bytes is { } bytes ? $", {StorageInfo.FormatBytes(bytes)}" : ""; // unknown: left out
            SetStatus($"Saved {name} ({StorageInfo.FormatClock(report.Duration)}{size}){clipped}",
                error: report.ClippedSamples > 0, file: report.File);
        }
        else
        {
            SetStatus("Nothing was recorded, so no file was kept.");
        }
    }

    /// <summary>Finalises a take synchronously: Windows is ending the session, or the app crashed.</summary>
    /// <param name="onUiThread">
    /// False for the last resort after a fatal error, run on the faulting thread because the UI
    /// thread is stuck: the file is finished and logged, and the window, which belongs to the stuck
    /// thread, is left alone.
    /// </param>
    public void SaveNow(bool onUiThread = true)
    {
        if (_recorder.StopNow(notify: onUiThread) is not { } report) return;
        AppLog.Info($"Saved on the way out: {report.File}, {report.Duration}, error {report.Error ?? "none"}");
        if (!onUiThread) return;
        // Windows may yet cancel the shutdown, and then the window carries on: it must describe the
        // take as ended. The status line only; a dialog could hold up the shutdown.
        Setup.Unlock();
        Recordings.SetRecording(null);
        if (report.File is { } file)
            SetStatus($"The recording was stopped and saved as {Path.GetFileName(file)}.", file: file);
    }

    /// <summary>Stops a take and waits for its file, for the window closing.</summary>
    public Task StopForExitAsync() => _recorder.IsRecording ? _recorder.StopAsync() : Task.CompletedTask;

    // --- monitoring ------------------------------------------------------------------------

    /// <summary>The input is open for the meters, without recording.</summary>
    public bool IsMonitoring
    {
        get => _recorder.State == RecorderState.Monitoring;
        set
        {
            if (value == IsMonitoring) return;
            if (!value)
            {
                _recorder.StopMonitoring();
                return;
            }
            try
            {
                _recorder.StartMonitoring(48000, Setup.Spec.Channels);
            }
            catch (MicrophoneAccessDeniedException e)
            {
                CheckPrivacy(denied: true);
                _view?.ShowError("Microphone blocked", e.Message);
            }
            catch (Exception e)
            {
                _view?.ShowError("Can't monitor the input", e.Message);
            }
            Raise();
        }
    }

    /// <summary>The microphone is open (recording or monitoring): the meters show it, whatever plays.</summary>
    private bool MicrophoneOpen => _recorder.State is RecorderState.Recording or RecorderState.Monitoring && _recorder.CapturingFrom is not null;

    /// <summary>
    /// Nothing is captured and a recording is loaded in the player: the meters are its, playing or
    /// paused, so a pause or the end lets the bars ease down rather than switching them away.
    /// </summary>
    private bool ShowingPlayer => !MicrophoneOpen && Recordings.Player.Meters is not null;

    /// <summary>What the meters read: the recorder while it captures, otherwise the player's recording.</summary>
    public IMeterSource MeterSource => ShowingPlayer ? Recordings.Player.Meters! : _recorder;

    public bool MetersActive => MicrophoneOpen || ShowingPlayer && Recordings.Player.IsPlaying;

    public int MeterSampleRate => ShowingPlayer ? Recordings.Player.SampleRate : _recorder.CurrentSpec?.SampleRate ?? 48000;

    public int MeterChannels => ShowingPlayer ? Recordings.Player.Channels : _recorder.CurrentSpec?.Channels ?? Setup.Spec.Channels;

    public bool IsClipping
    {
        get => _isClipping;
        private set => Set(ref _isClipping, value);
    }

    // --- gain -------------------------------------------------------------------------------

    public int GainMin => Gain.MinDb;

    public int GainMax => Gain.MaxDb;

    public int GainDb
    {
        get => _recorder.GainDb;
        set
        {
            var db = Gain.Clamp(value);
            if (db == _recorder.GainDb) return;
            _recorder.GainDb = db;
            _settings.GainDb = db;
            SaveSoon();
            Raise(nameof(GainDb), nameof(GainLabel));
            RelayCommand.Refresh();
        }
    }

    public string GainLabel => Gain.Label(GainDb);

    public RelayCommand ResetGainCommand { get; }

    // --- folder -------------------------------------------------------------------------------

    public RelayCommand ChangeFolderCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    private async void ChangeFolder()
    {
        if (_view?.PickFolder(_settings.EffectiveSaveDirectory) is { } folder) await SetFolderAsync(folder);
    }

    /// <summary>While a folder just chosen is being checked (see <see cref="SetFolderAsync"/>).</summary>
    public bool IsCheckingFolder
    {
        get => _isCheckingFolder;
        private set
        {
            if (Set(ref _isCheckingFolder, value)) RelayCommand.Refresh();
        }
    }

    private bool _isCheckingFolder;

    /// <summary>
    /// Makes <paramref name="folder"/> the save folder if recordings can be written there. The check
    /// (a test write) runs off the UI thread: a network folder that doesn't answer takes the OS's
    /// timeout to fail, and the window says it is checking meanwhile.
    /// </summary>
    /// <returns>Whether the folder was taken.</returns>
    public async Task<bool> SetFolderAsync(string folder)
    {
        if (_recorder.IsRecording || IsStarting)
        {
            // Settings can be open while idle when a take starts from the tray or a shortcut.
            SetStatus("The save folder can't be changed while recording.", error: true);
            return false;
        }
        var request = ++_folderRequest;
        IsCheckingFolder = true;
        var checking = $"Checking {folder}…";
        SetStatus(checking);
        string? problem;
        try
        {
            problem = await CheckFolderAsync(folder);
        }
        finally
        {
            if (request == _folderRequest)
            {
                IsCheckingFolder = false;
                if (StatusMessage == checking) ClearStatus(); // not what was said meanwhile
            }
        }
        if (request != _folderRequest) return false; // chosen again since: the later choice decides
        if (problem is not null)
        {
            _view?.ShowError("Can't save there", $"Recordings can't be saved in {folder}:\n\n{problem}");
            return false;
        }
        _settings.SaveDirectory = folder;
        _settings.FirstRunComplete = true;
        Save();
        AppLog.Info($"Save folder set to {folder}");
        Setup.OnFolderChanged();
        Recordings.SetFolder(folder);
        RelayCommand.Refresh();
        return true;
    }

    /// <summary><see cref="CanWriteTo"/>, off the UI thread.</summary>
    public static Task<string?> CheckFolderAsync(string folder) => Task.Run(() => CanWriteTo(folder));

    /// <summary>Why files can't be created in <paramref name="folder"/>, or null when they can (checked by creating one).</summary>
    public static string? CanWriteTo(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".voicerecorder-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return e.Message;
        }
    }

    /// <summary>Opens the save folder in Explorer, creating it first; off the UI thread, since both wait on the drive.</summary>
    private async void OpenFolder()
    {
        var folder = _settings.EffectiveSaveDirectory;
        var problem = await Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Opening it says what is wrong, if anything.
            }
            return Shell.TryOpen(folder);
        });
        if (problem is not null) _view?.ShowError("Can't open the folder", $"Windows couldn't open {folder}:\n\n{problem}");
    }

    // --- settings -------------------------------------------------------------------------------

    /// <summary>The Settings window changed the settings; <paramref name="oldDefaults"/> is what the defaults were.</summary>
    public void OnSettingsApplied(AudioFormatSpec oldDefaults, string oldFolder)
    {
        _recorder.CaptureMode = _settings.CaptureMode;
        Setup.OnSettingsChanged(oldDefaults);
        Save(); // once the panel has followed new defaults, so the file never holds one without the other
        if (!string.Equals(oldFolder, _settings.EffectiveSaveDirectory, StringComparison.OrdinalIgnoreCase))
        {
            Setup.OnFolderChanged();
            Recordings.SetFolder(_settings.EffectiveSaveDirectory);
        }
        Raise(nameof(ProcessingNote));
    }

    public void Save()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Saving settings failed", e);
        }
    }

    /// <summary>
    /// Saves once changes stop for a second: for settings that change in quick runs (the gain
    /// slider, a format list stepped through with the arrow keys). Exiting saves anything still waiting.
    /// </summary>
    private void SaveSoon()
    {
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    // --- privacy --------------------------------------------------------------------------------

    public string? PrivacyMessage
    {
        get => _privacyMessage;
        private set => Set(ref _privacyMessage, value);
    }

    public RelayCommand OpenPrivacySettingsCommand { get; }

    public RelayCommand OpenSoundSettingsCommand { get; }

    /// <summary>Re-reads Windows' microphone privacy switches; the window calls this when it is activated.</summary>
    public void CheckPrivacy(bool denied = false)
    {
        var access = MicrophonePrivacy.Check();
        PrivacyMessage = access != MicrophoneAccess.Allowed ? MicrophonePrivacy.Explain(access)
            : denied ? new MicrophoneAccessDeniedException().Message
            : null;
    }

    // --- status line ------------------------------------------------------------------------------

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => Set(ref _statusMessage, value);
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => Set(ref _statusIsError, value);
    }

    public bool StatusHasFile => _statusFile is not null;

    public RelayCommand ShowStatusFileCommand { get; }

    public void SetStatus(string message, bool error = false, string? file = null)
    {
        StatusMessage = message;
        StatusIsError = error;
        _statusFile = file;
        Raise(nameof(StatusHasFile));
        RelayCommand.Refresh();
    }

    private void ClearStatus() => SetStatus("", file: null);

    /// <summary>
    /// "Show in folder" on the status line. Whether the file is still there is checked on the
    /// click, off the UI thread, not in the command's CanExecute: WPF re-evaluates that on every
    /// input event, and either way a check waits on the drive, which on a share that has dropped
    /// takes the OS's timeout.
    /// </summary>
    private async void ShowStatusFile()
    {
        if (_statusFile is not { } file) return;
        if (await Task.Run(() => File.Exists(file))) Shell.Reveal(file);
        else if (_statusFile == file) SetStatus($"{Path.GetFileName(file)} is no longer there: it was moved, renamed or deleted.");
    }

    public string VersionText => "v" + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "?");

    // --- refresh ---------------------------------------------------------------------------------

    private void OnRecorderStateChanged()
    {
        if (_recorder.State is RecorderState.Recording or RecorderState.Monitoring or RecorderState.Saving) _tick.Start();
        if (_recorder.CurrentFile is null) LiveFileText = null;
        Raise(nameof(IsRecording), nameof(IsIdle), nameof(IsPaused), nameof(IsCapturing), nameof(PauseText), nameof(StateText), nameof(TaskbarState),
            nameof(WindowTitle), nameof(IsMonitoring), nameof(MetersActive), nameof(MeterSource), nameof(MeterSampleRate), nameof(MeterChannels),
            nameof(CapturingFromText), nameof(ProcessingNote));
        Setup.OnInputsChanged(); // its rate notes follow how the take is captured (a reopen may change it)
        SyncPrompt();
        Tick();
        RelayCommand.Refresh();
    }

    private void Tick()
    {
        TimerText = StorageInfo.FormatTimer(_recorder.Elapsed);
        IsClipping = _recorder.IsClipping;
        Raise(nameof(WindowTitle));
        if (_ticks++ % 10 == 0)
        {
            if (_recorder.CurrentFile is { } f)
            {
                _sizeQuery.Run(f, () => StorageInfo.FileLength(f), length =>
                {
                    // Skipped when the take ended meanwhile, and when the size couldn't be read (the
                    // drive dropped): the last size stays up rather than a false 0.
                    if (_recorder.CurrentFile != f || length is not { } bytes) return;
                    LiveFileText = $"{Path.GetFileName(f)} · {StorageInfo.FormatBytes(bytes)}";
                    Recordings.UpdateRecordingSize(bytes);
                });
            }
            else
            {
                LiveFileText = null;
            }
        }
        if (_ticks % 50 == 0) Setup.RefreshStorage();
        if (_recorder.State is RecorderState.Idle && !IsClipping) _tick.Stop();
    }

    public void Dispose()
    {
        _disposed = true;
        _tick.Stop();
        _saveSoon.Stop();
        Save();
        Recordings.Dispose();
    }
}
