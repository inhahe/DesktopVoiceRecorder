using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Encoders;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Recording;

public enum RecorderState
{
    /// <summary>Nothing is open.</summary>
    Idle,

    /// <summary>The input is open for the meters only; nothing is written.</summary>
    Monitoring,

    /// <summary>A take is in progress (capturing, or paused).</summary>
    Recording,

    /// <summary>A take has been stopped and its file is being finalised.</summary>
    Saving,
}

/// <summary>How a take ended.</summary>
/// <param name="File">The file on disk, or null when there is none: a take that captured nothing is discarded.</param>
/// <param name="Error">Why it ended early, or null for a clean stop. Set together with <paramref name="File"/>
/// after a failure partway: the part before it was kept.</param>
/// <param name="ClippedSamples">Samples that were at or beyond full scale.</param>
/// <param name="Duration">Length of the audio written.</param>
/// <param name="Bytes">The file's size, read where the take was finished (off the UI thread, for a normal stop); null without a file, or when it couldn't be read.</param>
public sealed record StopReport(string? File, string? Error, long ClippedSamples, TimeSpan Duration, long? Bytes = null);

/// <summary>
/// Owns the recording: which input it captures from, what happens when that input goes, pausing,
/// and ending a take so that what was captured is kept. The desktop counterpart of the Android
/// app's RecordingService.
/// </summary>
/// <remarks>
/// <para>Single-threaded by contract: every public member is called on one thread (the UI's), and
/// everything that arrives from elsewhere (device notifications, a capture stream dying, the
/// encoder failing) is posted to that thread through the <c>post</c> delegate before it touches any
/// state. So no state here needs a lock. The one exception is <see cref="PrepareTake"/>, which
/// touches none of it and exists to be run elsewhere, since starting an encoder waits on the drive.</para>
/// <para>The rules for a chosen input are <see cref="InputDevices"/>': a missing input pauses and
/// asks, never falls back. <see cref="SyncInput"/> applies them after every device change and every
/// selection change.</para>
/// </remarks>
public sealed class Recorder : IMeterSource, IDisposable
{
    /// <summary>How long the CLIP light stays on after the last clipped sample.</summary>
    public static readonly TimeSpan ClipHold = TimeSpan.FromMilliseconds(1200);

    /// <summary>Recording stops by itself, keeping the file, when the drive has less than this left.</summary>
    public const long LowDiskBytes = 64L * 1024 * 1024;

    /// <summary>
    /// A device that drops its stream this many times within <see cref="FlakyWindow"/> of reopening
    /// is treated as gone: recording pauses and asks rather than reopening it forever.
    /// </summary>
    private const int FlakyLimit = 3;

    private static readonly TimeSpan FlakyWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// An open that fails as a lost device while the device is still listed is retried this many
    /// times, a retry delay apart, before it stays failed. Nothing else would retry it: the list
    /// shows no change when the endpoint was only being rebuilt (a reconfiguration whose
    /// notification has already been handled) or its driver keeps failing.
    /// </summary>
    private const int RetryLimit = 3;

    private readonly IAudioBackend _backend;
    private readonly EncoderFactory _encoders;
    private readonly Action<Action> _post;
    private readonly Action<Action> _discard;
    private readonly Func<string, long> _freeBytes;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly LevelMeter _meter = new();
    private readonly Timer _diskTimer;
    private readonly Timer _retryTimer;
    private readonly TimeSpan _retryDelay;
    private CaptureEngine? _engine;
    private ICaptureStream? _stream;
    private InputSelection _input = InputSelection.Automatic;
    private int _gainDb;
    private int _monitorRate;
    private int _monitorChannels;
    private CaptureMode _takeMode;
    private int _flakyCount;
    private int _retries;
    private DateTime _lastOpen;
    private volatile string? _takeDirectory;
    private int _checkingDisk;
    private bool _disposed;

    /// <param name="backend">The capture devices.</param>
    /// <param name="encoders">Makes the encoder for a take.</param>
    /// <param name="post">Runs an action on the owning thread, later. Everything from other threads goes through it.</param>
    /// <param name="freeBytes">Free bytes for a folder; checked every few seconds while recording.</param>
    /// <param name="retryDelay">How long after a failed open of a listed device it is tried again; a second by default.</param>
    /// <param name="discard">
    /// Runs the discarding of a take that couldn't start (its encoder aborted, its file removed),
    /// which waits on the drive: on the thread pool unless a test runs it in place.
    /// </param>
    public Recorder(IAudioBackend backend, EncoderFactory encoders, Action<Action> post, Func<string, long>? freeBytes = null,
        TimeSpan? retryDelay = null, Action<Action>? discard = null)
    {
        _backend = backend;
        _encoders = encoders;
        _post = post;
        _discard = discard ?? (work => Task.Run(work));
        _freeBytes = freeBytes ?? StorageInfo.FreeBytes;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
        _backend.InputsChanged += OnBackendInputsChanged;
        // On a timer thread, not the owning one: the free-space query can block for the OS's timeout
        // when the folder is on a network share that has dropped.
        _diskTimer = new Timer(_ => CheckDiskSpace(), null, Timeout.Infinite, Timeout.Infinite);
        _retryTimer = new Timer(_ => _post(RetryOpen), null, Timeout.Infinite, Timeout.Infinite);
    }

    // --- configuration ------------------------------------------------------------

    /// <summary>
    /// The chosen input. Setting it while capturing moves capture to it; while paused because the
    /// input was missing or failing, choosing one that is attached resumes. Choosing the same input
    /// again then is a retry (the prompt offers it): a device that is attached but couldn't be
    /// opened (taken exclusively by another app, say) produces no device change to retry on.
    /// </summary>
    public InputSelection Input
    {
        get => _input;
        set
        {
            if (_input == value && !PausedForInput) return;
            _input = value;
            _flakyCount = 0;
            _retries = 0;
            StopRetrying();
            SyncInput();
            StateChanged?.Invoke();
        }
    }

    /// <summary>Software gain in dB, applied from the next buffer on, recording or not.</summary>
    public int GainDb
    {
        get => _gainDb;
        set
        {
            _gainDb = Gain.Clamp(value);
            if (_engine is not null) _engine.Gain = Gain.Linear(_gainDb);
        }
    }

    /// <summary>Processing for the next take (or monitoring session). A take keeps the mode it started with.</summary>
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Standard;

    // --- state --------------------------------------------------------------------

    public RecorderState State { get; private set; } = RecorderState.Idle;

    public bool IsRecording => State == RecorderState.Recording;

    /// <summary>Recording, but not capturing: paused by the user or for a missing input.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>
    /// Paused because the chosen input isn't there (or kept failing), as opposed to by the user.
    /// Ends by itself when the input comes back or another is chosen; the UI asks while it's set.
    /// </summary>
    public bool PausedForInput { get; private set; }

    /// <summary>Why the input pause happened, for the prompt: the device's own error when there was one.</summary>
    public string? InputProblem { get; private set; }

    /// <summary>
    /// The device is listed but failed to open, and another try is due shortly. Asking the user
    /// would be premature: the window says it is reconnecting instead, until the tries run out.
    /// </summary>
    public bool RetryingInput { get; private set; }

    /// <summary>The file being written, while recording or saving.</summary>
    public string? CurrentFile { get; private set; }

    public AudioFormatSpec? CurrentSpec { get; private set; }

    /// <summary>The attached capture devices.</summary>
    public IReadOnlyList<InputOption> Inputs => _backend.Inputs;

    /// <summary>Length of audio written so far; paused spans aren't in it.</summary>
    public TimeSpan Elapsed => _engine is { } e && CurrentSpec is { } s && State is RecorderState.Recording or RecorderState.Saving
        ? TimeSpan.FromSeconds((double)e.Frames / s.SampleRate)
        : TimeSpan.Zero;

    /// <summary>The device audio is coming from right now, or null when nothing is being captured.</summary>
    public string? CapturingFrom => _stream?.DeviceName;

    /// <summary>The processing the open stream actually got (Raw falls back where unsupported).</summary>
    public CaptureMode? EffectiveMode => _stream?.EffectiveMode;

    /// <summary>Why the open stream didn't get the mode asked for, when it says.</summary>
    public string? ModeNote => _stream?.ModeNote;

    /// <summary>The processing asked for when the open stream was opened: the take's own mode while recording.</summary>
    public CaptureMode? RequestedMode => _stream is null ? null : State == RecorderState.Recording ? _takeMode : CaptureMode;

    /// <summary>
    /// The spectrum's bands (0..1), each at its peak since the previous call; flat when nothing is
    /// being captured. See <see cref="SpectrumAnalyzer.TakeBands"/>: for the one view that draws them.
    /// </summary>
    public float[] TakeSpectrumBands() => _analyzer.TakeBands();

    /// <summary>How many bands <see cref="TakeSpectrumBands"/> returns.</summary>
    public int SpectrumBandCount => _analyzer.BandCount;

    /// <summary>Peak per channel since the previous call; see <see cref="LevelMeter.TakePeaks"/>.</summary>
    public float[] TakePeaks() => _meter.TakePeaks();

    /// <summary>True while audio has hit full scale within the last <see cref="ClipHold"/>.</summary>
    public bool IsClipping =>
        _engine is { LastClipTicks: > 0 } e && Environment.TickCount64 - e.LastClipTicks < ClipHold.TotalMilliseconds;

    // --- events (raised on the owning thread) ---------------------------------------

    /// <summary>Anything above changed.</summary>
    public event Action? StateChanged;

    /// <summary>The recording paused because its input went (true), or resumed once it was back (false).</summary>
    public event Action<bool>? InputPauseChanged;

    /// <summary>A take ended, for any reason.</summary>
    public event Action<StopReport>? Stopped;

    /// <summary>The attached devices changed (after the recorder has applied the change).</summary>
    public event Action? InputsChanged;

    /// <summary>Monitoring stopped by itself because capture failed; the message says why.</summary>
    public event Action<string>? MonitoringFailed;

    // --- recording ------------------------------------------------------------------

    /// <summary>
    /// Starts a take into <paramref name="path"/>, an existing empty file the caller reserved (see
    /// <see cref="FileNaming.ReserveUniqueFile"/>). Stops monitoring first if it was on. If the take
    /// can't start, the reservation is removed again, so nothing is left behind. A device that is
    /// listed but fails to open as a lost one (just plugged in, its endpoint still being built)
    /// starts the take paused for it, with the open retried as mid-take (see <see cref="LostDuringOpen"/>).
    /// </summary>
    /// <exception cref="InputUnavailableException">The chosen input isn't attached. Nothing is recorded in its place.</exception>
    /// <exception cref="CaptureDeviceLostException">The device went during the open, and isn't listed any more.</exception>
    /// <exception cref="MicrophoneAccessDeniedException">Windows' privacy settings block the microphone.</exception>
    public void StartRecording(AudioFormatSpec spec, string path)
    {
        if (State is RecorderState.Recording or RecorderState.Saving) throw new InvalidOperationException("Already recording.");
        if (InputDevices.Effective(Inputs, _input) is null)
        {
            DeleteIfEmpty(path);
            throw new InputUnavailableException(_input); // before any encoder is started for nothing
        }
        StartRecording(PrepareTake(spec, path));
    }

    /// <summary>
    /// Makes a take ready to start: its engine built and its encoder started, which opens
    /// <paramref name="path"/> (an existing empty file the caller reserved). Starting the encoder
    /// touches the drive, which on a network share that has dropped can take the OS's timeout, so
    /// this may run on any thread: it touches none of the recorder's state. If the encoder can't
    /// start, the reservation is removed and the error thrown.
    /// </summary>
    public PreparedTake PrepareTake(AudioFormatSpec spec, string path)
    {
        try
        {
            // Unity gain: the gain is the owning thread's, and StartRecording sets it.
            return new PreparedTake(spec, path, NewEngine(spec.SampleRate, spec.Channels, _encoders(spec, path), 1f));
        }
        catch
        {
            DeleteIfEmpty(path);
            throw;
        }
    }

    /// <summary>
    /// Starts recording <paramref name="take"/> (see <see cref="PrepareTake"/>): stops monitoring if
    /// it was on and opens the chosen input. The take is the recorder's from here: if it can't
    /// start, it is discarded, reservation and all, and the error thrown.
    /// </summary>
    /// <exception cref="InputUnavailableException">The chosen input isn't attached. Nothing is recorded in its place.</exception>
    /// <exception cref="CaptureDeviceLostException">The device went during the open, and isn't listed any more.</exception>
    /// <exception cref="MicrophoneAccessDeniedException">Windows' privacy settings block the microphone.</exception>
    public void StartRecording(PreparedTake take)
    {
        var (spec, path) = (take.Spec, take.Path);
        CaptureEngine? engine = null;
        InputOption target;
        CaptureDeviceLostException? lost = null;
        try
        {
            if (State is RecorderState.Recording or RecorderState.Saving) throw new InvalidOperationException("Already recording.");
            target = InputDevices.Effective(Inputs, _input) ?? throw new InputUnavailableException(_input);
            if (State == RecorderState.Monitoring) StopMonitoring();
            engine = take.Claim();
            engine.Gain = Gain.Linear(_gainDb); // may have changed since the take was prepared
            engine.ResetMeters(); // queued: cleared on its thread before any audio, now nothing else feeds them
            try
            {
                _stream = _backend.Open(target.Id, spec.SampleRate, spec.Channels, CaptureMode, engine);
            }
            catch (CaptureDeviceLostException e) when (Inputs.Any(o => o.Id == target.Id))
            {
                lost = e;
            }
        }
        catch
        {
            // Aborting the encoder deletes its output, which waits on the drive: not on this thread.
            // Unclaimed, the take still has the engine and disposing it does both; claimed, the
            // engine is the recorder's, and the reservation is removed here.
            var claimed = engine;
            _discard(() =>
            {
                if (claimed is null)
                {
                    take.Dispose();
                    return;
                }
                claimed.Dispose();
                DeleteIfEmpty(path);
            });
            throw;
        }
        _engine = engine;
        _lastOpen = DateTime.UtcNow;
        _flakyCount = 0;
        _retries = 0;
        StopRetrying();
        _takeMode = CaptureMode;
        CurrentFile = path;
        CurrentSpec = spec;
        _takeDirectory = Path.GetDirectoryName(path);
        IsPaused = PausedForInput = lost is not null;
        InputProblem = null;
        State = RecorderState.Recording;
        if (lost is not null) LostDuringOpen(target, lost);
        _diskTimer.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        StateChanged?.Invoke();
        if (lost is not null) InputPauseChanged?.Invoke(true);
    }

    /// <summary>
    /// Removes a file with nothing in it: a reservation a take never wrote to, or what a take that
    /// failed to finalise left before writing anything. Never touches one with data in it.
    /// </summary>
    /// <returns>Whether the file was empty and is gone.</returns>
    public static bool DeleteIfEmpty(string path)
    {
        if (StorageInfo.FileLength(path) != 0) return false; // data in it, gone, or unreadable
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // left behind as an empty file, which harms nothing
        }
    }

    /// <summary>Pauses capture without finalising. The input is released while paused.</summary>
    public void Pause()
    {
        if (State != RecorderState.Recording || IsPaused) return;
        PauseCapture(forInput: false, problem: null);
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Resumes after a pause. Returns false, and stays paused, when the chosen input isn't
    /// attached (resuming would record from another mic); the pause then becomes one that waits for
    /// the input, so the UI asks and a reconnect finishes the resume.
    /// </summary>
    public bool Resume()
    {
        if (State != RecorderState.Recording || !IsPaused) return true;
        var target = InputDevices.Effective(Inputs, _input);
        if (target is null || !TryOpen(target))
        {
            PausedForInput = true;
            StateChanged?.Invoke();
            return false;
        }
        IsPaused = PausedForInput = false;
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Makes a pause that waits for the input the user's own pause: the input coming back no longer
    /// resumes the take, only <see cref="Resume"/> does. This is what "Stay paused" means; a pause
    /// that ended by itself later (when the mic is plugged in for some other purpose) would record
    /// what the user chose not to.
    /// </summary>
    public void HoldPause()
    {
        if (!PausedForInput) return;
        PausedForInput = false;
        InputProblem = null;
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Stops the take and finalises its file in the background. The returned task completes on the
    /// owning thread, after <see cref="Stopped"/>.
    /// </summary>
    /// <param name="error">Why the take is being stopped, when it isn't the user's choice.</param>
    public Task<StopReport> StopAsync(string? error = null) => StopCore(error is null ? null : new IOException(error));

    private Task<StopReport> StopCore(Exception? failure)
    {
        if (State != RecorderState.Recording || _engine is null)
            return Task.FromResult(new StopReport(null, null, 0, TimeSpan.Zero));
        State = RecorderState.Saving;
        _diskTimer.Change(Timeout.Infinite, Timeout.Infinite);
        CloseStream();
        IsPaused = PausedForInput = false;
        InputProblem = null;
        StateChanged?.Invoke();

        var (engine, path, rate) = (_engine, CurrentFile!, CurrentSpec!.SampleRate);
        var done = new TaskCompletionSource<StopReport>();
        var worker = new Thread(() =>
        {
            var report = FinishTake(engine, failure, path, rate);
            _post(() =>
            {
                if (ReferenceEquals(_engine, engine)) ClearTake();
                StateChanged?.Invoke();
                Stopped?.Invoke(report);
                done.SetResult(report);
            });
        })
        {
            Name = "finish-take",
            IsBackground = false, // a take being finalised must not be cut off by the process exiting
        };
        worker.Start();
        return done.Task;
    }

    /// <summary>
    /// Stops and finalises synchronously, for when there is no later: Windows is ending the session
    /// or the app is exiting. Raises <see cref="StateChanged"/> (the session end can still be
    /// cancelled, and the window must not go on describing a take that has ended) but not
    /// <see cref="Stopped"/>: the caller reports the result itself, without dialogs, because Windows
    /// may be waiting on it.
    /// </summary>
    /// <param name="notify">
    /// False only for the last resort after a fatal error, when this runs on the faulting thread
    /// because the owning one is stuck: nothing listening to <see cref="StateChanged"/> may be
    /// touched from there, and the process is ending anyway.
    /// </param>
    public StopReport? StopNow(bool notify = true)
    {
        if (State != RecorderState.Recording || _engine is null) return null;
        _diskTimer.Change(Timeout.Infinite, Timeout.Infinite);
        CloseStream();
        // Windows ending the session, or the app exiting, is waiting: the file is finished as soon as
        // it is whole (an M4A isn't rewritten as plain MP4; its fragmented form plays).
        var report = FinishTake(_engine, null, CurrentFile!, CurrentSpec!.SampleRate, quickly: true);
        ClearTake();
        if (notify) StateChanged?.Invoke();
        return report;
    }

    /// <summary>
    /// Ends a take on <paramref name="engine"/>, blocking while its file is finalised, and says what
    /// it left. The one end of a take that <see cref="StopAsync"/> and <see cref="StopNow"/> share.
    /// </summary>
    /// <param name="failure">Why capture ended early, or null for a stop the user (or the app) chose.</param>
    /// <param name="path">The take's file.</param>
    /// <param name="rate">The take's sample rate, which turns the frames captured into its length.</param>
    /// <returns>
    /// The report: the file only if it holds something (a take that captured nothing was discarded,
    /// and one that failed before writing anything leaves an empty file, which is removed), its size
    /// when it could be read, and the error, if any.
    /// </returns>
    /// <param name="quickly">Finish as soon as the file is whole (<see cref="IPcmEncoder.FinishQuickly"/>).</param>
    private static StopReport FinishTake(CaptureEngine engine, Exception? failure, string path, int rate, bool quickly = false)
    {
        Exception? error;
        try
        {
            error = engine.Complete(failure, quickly);
        }
        catch (Exception e)
        {
            error = e;
        }
        var frames = engine.Frames;
        var duration = TimeSpan.FromSeconds((double)frames / rate);
        var clipped = engine.ClippedSamples;
        engine.Dispose();
        // Kept is known from what the take did, not asked of the drive: a take that captured nothing
        // was discarded, and one whose file is still empty after an error is removed. Asking would
        // cost a second call on a drive that may hang, and File.Exists says "no" for one that has
        // dropped, which would report a saved take as nothing recorded.
        var kept = frames > 0 && !(error is not null && DeleteIfEmpty(path));
        return new StopReport(kept ? path : null, error?.Message, clipped, duration, kept ? StorageInfo.FileLength(path) : null);
    }

    /// <summary>Back to idle once a take is over.</summary>
    private void ClearTake()
    {
        StopRetrying();
        _engine = null;
        CurrentFile = null;
        CurrentSpec = null;
        _takeDirectory = null;
        IsPaused = PausedForInput = false;
        InputProblem = null;
        State = RecorderState.Idle;
    }

    // --- monitoring -------------------------------------------------------------------

    /// <summary>
    /// Opens the input for the meters without recording, so gain can be set before a take. Waits
    /// for the input if it isn't attached, including when it goes between the device list and the
    /// open. One that is listed but fails to open as a lost device is retried (see
    /// <see cref="LostDuringOpen"/>), with the reason in <see cref="InputProblem"/>. Any other
    /// failure to open is thrown.
    /// </summary>
    public void StartMonitoring(int sampleRate, int channels)
    {
        if (State != RecorderState.Idle) return;
        _monitorRate = sampleRate;
        _monitorChannels = channels;
        _engine = NewEngine(sampleRate, channels, encoder: null, Gain.Linear(_gainDb));
        _engine.ResetMeters();
        State = RecorderState.Monitoring;
        InputProblem = null;
        _flakyCount = 0;
        _retries = 0;
        StopRetrying();
        var target = InputDevices.Effective(Inputs, _input);
        if (target is not null)
        {
            try
            {
                _stream = _backend.Open(target.Id, sampleRate, channels, CaptureMode, _engine);
                _lastOpen = DateTime.UtcNow;
            }
            catch (CaptureDeviceLostException e)
            {
                LostDuringOpen(target, e);
            }
            catch
            {
                _engine.Dispose();
                _engine = null;
                State = RecorderState.Idle;
                throw;
            }
        }
        StateChanged?.Invoke();
    }

    public void StopMonitoring()
    {
        if (State != RecorderState.Monitoring) return;
        StopRetrying();
        CloseStream();
        _engine?.Dispose();
        _engine = null;
        InputProblem = null;
        State = RecorderState.Idle;
        StateChanged?.Invoke();
    }

    // --- the input --------------------------------------------------------------------

    private void OnBackendInputsChanged() => _post(() =>
    {
        if (_disposed) return;
        SyncInput();
        InputsChanged?.Invoke();
        StateChanged?.Invoke();
    });

    /// <summary>
    /// Brings capture into line with the chosen input after the devices or the selection change:
    /// pause when it has gone, resume a pause that was waiting for it, and move capture when the
    /// device it should come from is no longer the one it comes from (another device chosen, or
    /// under Automatic a new Windows default).
    /// </summary>
    private void SyncInput()
    {
        var target = InputDevices.Effective(Inputs, _input);
        if (target is null)
        {
            // Gone, not failing: no retry is due, and whatever its problem was, it is now simply
            // missing, which the prompt says as such.
            StopRetrying();
            InputProblem = null;
        }
        switch (State)
        {
            case RecorderState.Recording:
                switch (InputDevices.StepFor(target is not null, IsPaused, PausedForInput))
                {
                    case InputDevices.Step.Pause:
                        PauseCapture(forInput: true, problem: null);
                        InputPauseChanged?.Invoke(true);
                        break;
                    case InputDevices.Step.Resume:
                        if (TryOpen(target!))
                        {
                            IsPaused = PausedForInput = false;
                            InputProblem = null;
                            InputPauseChanged?.Invoke(false);
                        }
                        break;
                    case InputDevices.Step.Keep:
                        if (!IsPaused && target is not null && _stream?.DeviceId != target.Id && !TryOpen(target))
                        {
                            PauseCapture(forInput: true, problem: InputProblem);
                            InputPauseChanged?.Invoke(true);
                        }
                        break;
                }
                break;

            case RecorderState.Monitoring:
                if (target is null) CloseStream();
                else if (_stream?.DeviceId != target.Id) TryOpen(target);
                break;
        }
    }

    /// <summary>
    /// Opens capture on <paramref name="target"/> for the current engine, replacing any open stream.
    /// On failure leaves no stream open, records why in <see cref="InputProblem"/>, and returns false.
    /// </summary>
    private bool TryOpen(InputOption target)
    {
        CloseStream();
        if (_engine is null) return false;
        var (rate, channels, mode) = State == RecorderState.Monitoring
            ? (_monitorRate, _monitorChannels, CaptureMode)
            : (CurrentSpec!.SampleRate, CurrentSpec.Channels, _takeMode);
        try
        {
            _stream = _backend.Open(target.Id, rate, channels, mode, _engine);
            _lastOpen = DateTime.UtcNow;
            _retries = 0;
            StopRetrying(); // one still pending would reopen later, past the flaky limit say
            InputProblem = null;
            return true;
        }
        catch (CaptureDeviceLostException e)
        {
            LostDuringOpen(target, e);
            return false;
        }
        catch (Exception e)
        {
            InputProblem = e.Message;
            return false;
        }
    }

    /// <summary>
    /// An open of <paramref name="target"/> failed as a lost device. Not listed any more, it is
    /// waited for, like any missing input. Still listed, either the list hasn't caught up yet (a
    /// change will follow) or the endpoint was being rebuilt or its driver is failing, which nothing
    /// would retry: so the reason becomes the device's problem and the open is retried shortly, up
    /// to <see cref="RetryLimit"/> times.
    /// </summary>
    private void LostDuringOpen(InputOption target, CaptureDeviceLostException e)
    {
        if (!Inputs.Any(o => o.Id == target.Id))
        {
            InputProblem = null;
            return;
        }
        InputProblem = e.Message;
        if (_retries++ < RetryLimit)
        {
            RetryingInput = true;
            _retryTimer.Change(_retryDelay, Timeout.InfiniteTimeSpan);
        }
        else
        {
            StopRetrying(); // one an earlier failure armed would try past the limit
        }
    }

    /// <summary>The retry <see cref="LostDuringOpen"/> scheduled: opens again if capture is still waiting for the device.</summary>
    private void RetryOpen()
    {
        if (_disposed || !RetryingInput) return; // cancelled after the timer fired
        RetryingInput = false;
        var waiting = State == RecorderState.Recording ? PausedForInput : State == RecorderState.Monitoring && _stream is null;
        if (waiting) SyncInput();
        StateChanged?.Invoke(); // also when the retries are used up: the prompt can come up now
    }

    private void StopRetrying()
    {
        _retryTimer.Change(Timeout.Infinite, Timeout.Infinite);
        RetryingInput = false;
    }

    private void PauseCapture(bool forInput, string? problem)
    {
        CloseStream();
        IsPaused = true;
        PausedForInput = forInput;
        InputProblem = forInput ? problem : null;
    }

    private void CloseStream()
    {
        var stream = _stream;
        _stream = null;
        stream?.Dispose();
        _engine?.ResetMeters();
    }

    /// <param name="gain">The linear gain to start with.</param>
    private CaptureEngine NewEngine(int sampleRate, int channels, IPcmEncoder? encoder, float gain)
    {
        CaptureEngine? engine = null;
        engine = new CaptureEngine(sampleRate, channels, encoder, _analyzer, _meter,
            onStreamEnded: (stream, error) => _post(() => OnStreamEnded(engine!, stream, error)),
            onEncoderFailed: error => _post(() => OnEncoderFailed(engine!, error)))
        {
            Gain = gain,
        };
        return engine;
    }

    /// <summary>
    /// A capture stream stopped by itself. A lost device is the input going (or being
    /// reconfigured): reopen if it's still there, else pause and ask. Any other error ends the take,
    /// keeping what it captured.
    /// </summary>
    private void OnStreamEnded(CaptureEngine engine, ICaptureStream stream, Exception error)
    {
        if (!ReferenceEquals(engine, _engine) || !ReferenceEquals(stream, _stream)) return; // already replaced or closed
        CloseStream();

        if (error is not CaptureDeviceLostException)
        {
            if (State == RecorderState.Recording) _ = StopCore(error);
            else if (State == RecorderState.Monitoring)
            {
                StopMonitoring();
                MonitoringFailed?.Invoke(error.Message);
            }
            return;
        }

        _flakyCount = DateTime.UtcNow - _lastOpen < FlakyWindow ? _flakyCount + 1 : 1;
        var target = InputDevices.Effective(Inputs, _input);
        var reopened = _flakyCount < FlakyLimit && target is not null && TryOpen(target);
        if (!reopened)
        {
            if (_flakyCount >= FlakyLimit) StopRetrying(); // given up on: no retry reopens it behind the limit
            var problem = _flakyCount >= FlakyLimit ? error.Message : InputProblem;
            if (State == RecorderState.Recording)
            {
                PauseCapture(forInput: true, problem);
                InputPauseChanged?.Invoke(true);
            }
            else
            {
                InputProblem = problem; // monitoring: said in the status line
            }
        }
        StateChanged?.Invoke();
    }

    private void OnEncoderFailed(CaptureEngine engine, Exception error)
    {
        if (!ReferenceEquals(engine, _engine) || State != RecorderState.Recording) return;
        _ = StopCore(new IOException($"Writing the file failed: {error.Message}", error));
    }

    /// <summary>
    /// Runs on the timer's thread (see the constructor): only the decision is posted to the owning
    /// thread. A query still blocked from last time makes this one skip, so a dead share can't pile
    /// queries up.
    /// </summary>
    private void CheckDiskSpace()
    {
        var dir = _takeDirectory;
        if (dir is null || Interlocked.Exchange(ref _checkingDisk, 1) == 1) return;
        try
        {
            var free = _freeBytes(dir);
            if (free is > 0 and < LowDiskBytes)
                _post(() =>
                {
                    if (State == RecorderState.Recording && _takeDirectory == dir)
                        _ = StopAsync($"The drive holding {dir} is almost full ({StorageInfo.FormatBytes(free)} left), so recording stopped.");
                });
        }
        catch (Exception e)
        {
            AppLog.Error($"Checking the free space of {dir} failed", e);
        }
        finally
        {
            Volatile.Write(ref _checkingDisk, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backend.InputsChanged -= OnBackendInputsChanged;
        StopNow();
        StopMonitoring();
        // Last: stopping still sets them.
        _diskTimer.Dispose();
        _retryTimer.Dispose();
    }
}
