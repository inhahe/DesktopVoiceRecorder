using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Encoders;
using VoiceRecorder.Formats;
using VoiceRecorder.Recording;

namespace VoiceRecorder.Tests;

/// <summary>An audio backend whose devices come and go, and whose streams fail, on cue.</summary>
internal sealed class FakeBackend : IAudioBackend
{
    private List<InputOption> _inputs = [];

    public IReadOnlyList<InputOption> Inputs => _inputs;

    public event Action? InputsChanged;

    public List<FakeStream> Opened { get; } = [];

    private Exception? _failure;
    private int _failures;

    /// <summary>The next open throws this.</summary>
    public Exception? FailNextOpen
    {
        get => _failures > 0 ? _failure : null;
        set => FailOpens(value, value is null ? 0 : 1);
    }

    /// <summary>The next <paramref name="times"/> opens throw <paramref name="error"/>.</summary>
    public void FailOpens(Exception? error, int times) => (_failure, _failures) = (error, times);

    /// <summary>Opens tried, failed ones included.</summary>
    public int OpenAttempts { get; private set; }

    public FakeStream? Live => Opened.LastOrDefault(s => !s.Disposed);

    public void SetInputs(params InputOption[] inputs)
    {
        _inputs = inputs.ToList();
        InputsChanged?.Invoke();
    }

    /// <summary>When set, an Exclusive open is refused for this reason and the stream is shared.</summary>
    public string? ExclusiveRefusal { get; set; }

    public ICaptureStream Open(string deviceId, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink)
    {
        OpenAttempts++;
        if (_failures > 0 && _failure is { } e)
        {
            _failures--;
            throw e;
        }
        var option = _inputs.FirstOrDefault(o => o.Id == deviceId) ?? throw new CaptureDeviceLostException($"{deviceId} isn't connected.");
        var stream = mode == CaptureMode.Exclusive && ExclusiveRefusal is { } refusal
            ? new FakeStream(option, channels, CaptureMode.Standard, sink) { ModeNote = refusal }
            : new FakeStream(option, channels, mode, sink);
        Opened.Add(stream);
        return stream;
    }

    public void Dispose() { }
}

internal sealed class FakeStream(InputOption device, int channels, CaptureMode mode, ICaptureSink sink) : ICaptureStream
{
    public string DeviceId => device.Id;

    public string DeviceName => device.Name;

    public CaptureMode EffectiveMode => mode;

    public string? ModeNote { get; init; }

    public bool Disposed { get; private set; }

    public void Push(int frames, float value = 0.25f)
    {
        if (Disposed) throw new InvalidOperationException("Pushing into a closed stream.");
        sink.OnAudio(this, Enumerable.Repeat(value, frames * channels).ToArray());
    }

    /// <summary>Delivers these interleaved samples, as the device would.</summary>
    public void Push(float[] interleaved)
    {
        if (Disposed) throw new InvalidOperationException("Pushing into a closed stream.");
        sink.OnAudio(this, interleaved);
    }

    public void End(Exception error) => sink.OnStreamEnded(this, error);

    public void Lose() => End(new CaptureDeviceLostException($"{device.Name} was disconnected."));

    public void Dispose() => Disposed = true;
}

/// <summary>An encoder that counts frames and can be told to fail.</summary>
internal sealed class FakeEncoder(AudioFormatSpec spec, string path) : IPcmEncoder
{
    public string Path { get; } = path;

    public long Frames;

    public int FailAfterBuffers = int.MaxValue;

    public bool Finished;

    public bool Aborted;

    /// <summary>Finishing throws, before anything is written: the file stays as it was reserved, empty.</summary>
    public bool FailFinish;

    public float LastSample;

    /// <summary>Starting throws this, as an encoder that can't open its file would.</summary>
    public Exception? FailStart;

    private int _buffers;

    public void Start()
    {
        if (FailStart is { } e) throw e;
    }

    public void Encode(ReadOnlySpan<float> interleaved)
    {
        if (++_buffers > FailAfterBuffers) throw new IOException("disk full");
        Frames += interleaved.Length / spec.Channels;
        LastSample = interleaved[^1];
    }

    public void Finish()
    {
        if (FailFinish) throw new IOException("finalising failed");
        Finished = true;
        File.WriteAllText(Path, $"{Frames}");
    }

    /// <summary>Finished in a hurry (Windows ending the session), as FinishQuickly was asked.</summary>
    public bool FinishedQuickly;

    public void FinishQuickly()
    {
        FinishedQuickly = true;
        Finish();
    }

    public void Abort()
    {
        Aborted = true;
        File.Delete(Path);
    }

    public void Dispose() { }
}

public class RecorderTests : IDisposable
{
    private static readonly InputOption Mic = new("{mic}", "Microphone (USB Audio CODEC)", InputBus.Usb, 48000, 2, IsDefault: true);
    private static readonly InputOption Webcam = new("{cam}", "Microphone (Webcam)", InputBus.Usb, 48000, 2);
    private static readonly AudioFormatSpec Spec = new(AudioFormat.Wav, 48000, 1, 0, 16);

    private readonly FakeBackend _backend = new();
    private readonly Queue<Action> _posted = new();
    private readonly TestAudio.TempDir _dir = new();
    private readonly List<FakeEncoder> _encoders = [];
    private readonly Recorder _recorder;
    private readonly List<StopReport> _stops = [];
    private readonly List<bool> _inputPauses = [];
    private long _freeBytes = long.MaxValue;

    public RecorderTests()
    {
        _backend.SetInputs(Mic, Webcam);
        _recorder = NewRecorder();
        _recorder.Stopped += _stops.Add;
        _recorder.InputPauseChanged += _inputPauses.Add;
    }

    /// <summary>A recorder on the fixture's backend, encoders, post queue and free space.</summary>
    private Recorder NewRecorder(TimeSpan? retryDelay = null, Action<Action>? discard = null) => new(_backend, (spec, path) =>
    {
        var e = new FakeEncoder(spec, path);
        _encoders.Add(e);
        return e;
    }, a => { lock (_posted) _posted.Enqueue(a); }, _ => _freeBytes, retryDelay, discard ?? (a => a()));

    /// <summary>A recorder whose retries of a listed device come quickly.</summary>
    private Recorder QuickRetrying() => NewRecorder(TimeSpan.FromMilliseconds(20));

    public void Dispose()
    {
        _recorder.Dispose();
        _dir.Dispose();
    }

    /// <summary>Runs posted work until <paramref name="until"/> holds (or everything posted has run).</summary>
    private void Pump(Func<bool>? until = null, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Action? next = null;
            lock (_posted) if (_posted.Count > 0) next = _posted.Dequeue();
            if (next is not null)
            {
                next();
                continue;
            }
            if (until is null || until()) return;
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition never held.");
            Thread.Sleep(5);
        }
    }

    private void WaitForFrames(long frames) => Pump(() => _encoders.Last().Frames >= frames);

    private string Start(InputSelection? input = null)
    {
        if (input is { } i) _recorder.Input = i;
        var path = _dir.File($"take{_encoders.Count}.wav");
        File.WriteAllText(path, "");
        _recorder.StartRecording(Spec, path);
        return path;
    }

    private StopReport Stop()
    {
        var task = _recorder.StopAsync();
        Pump(() => task.IsCompleted);
        return task.Result;
    }

    [Fact]
    public void Records_what_is_captured_and_finishes_the_file()
    {
        var path = Start(InputSelection.Of(Mic));
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
        _backend.Live.Push(4800);
        _backend.Live.Push(4800);
        WaitForFrames(9600);
        Assert.Equal(0.2, _recorder.Elapsed.TotalSeconds, 3);

        var report = Stop();
        Assert.Equal(path, report.File);
        Assert.Null(report.Error);
        Assert.Equal(0.2, report.Duration.TotalSeconds, 3);
        Assert.True(_encoders.Single().Finished);
        Assert.Equal(RecorderState.Idle, _recorder.State);
        Assert.All(_backend.Opened, s => Assert.True(s.Disposed));
    }

    [Fact]
    public void A_missing_chosen_input_refuses_to_start_and_opens_nothing()
    {
        _backend.SetInputs(Webcam);
        Pump();
        _recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("x.wav");
        Assert.Throws<InputUnavailableException>(() => _recorder.StartRecording(Spec, path));
        Assert.Empty(_backend.Opened);
        Assert.Empty(_encoders);
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }

    [Fact]
    public void Unplugging_the_chosen_input_pauses_and_replugging_resumes_into_the_same_file()
    {
        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(4800);
        WaitForFrames(4800);

        // Windows kills the stream, then the device list catches up.
        var first = _backend.Live;
        _backend.SetInputs(Webcam); // the stale list is gone by the time the loss is handled
        first.Lose();
        Pump();
        Assert.True(_recorder.IsPaused);
        Assert.True(_recorder.PausedForInput);
        Assert.Null(_backend.Live); // nothing captures from the webcam in the mic's place
        Assert.Equal([true], _inputPauses);

        _backend.SetInputs(Webcam, Mic);
        Pump();
        Assert.False(_recorder.IsPaused);
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
        Assert.Equal([true, false], _inputPauses);
        _backend.Live.Push(4800);
        WaitForFrames(9600);
        Assert.Single(_encoders); // one file throughout
        Assert.Equal(0.2, Stop().Duration.TotalSeconds, 3);
    }

    [Fact]
    public void A_device_list_change_alone_also_pauses()
    {
        Start(InputSelection.Of(Mic));
        _backend.SetInputs(Webcam);
        Pump();
        Assert.True(_recorder.PausedForInput);
    }

    [Fact]
    public void The_same_device_back_on_another_port_resumes()
    {
        Start(InputSelection.Of(Mic));
        _backend.SetInputs(Webcam);
        Pump();
        var moved = Mic with { Id = "{mic-port-2}" };
        _backend.SetInputs(Webcam, moved);
        Pump();
        Assert.False(_recorder.IsPaused);
        Assert.Equal(moved.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void A_pause_the_user_made_survives_an_unplug_and_replug()
    {
        Start(InputSelection.Of(Mic));
        _recorder.Pause();
        Assert.Null(_backend.Live); // the input is released while paused
        _backend.SetInputs(Webcam);
        Pump();
        _backend.SetInputs(Webcam, Mic);
        Pump();
        Assert.True(_recorder.IsPaused);
        Assert.False(_recorder.PausedForInput);
        Assert.Empty(_inputPauses);
        Assert.True(_recorder.Resume());
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void Resume_while_the_input_is_missing_waits_for_it()
    {
        Start(InputSelection.Of(Mic));
        _recorder.Pause();
        _backend.SetInputs(Webcam);
        Pump();
        Assert.False(_recorder.Resume());
        Assert.True(_recorder.PausedForInput);
        _backend.SetInputs(Webcam, Mic);
        Pump();
        Assert.False(_recorder.IsPaused); // the resume the user asked for, finished by the reconnect
    }

    [Fact]
    public void Choosing_another_input_while_waiting_resumes_on_it()
    {
        Start(InputSelection.Of(Mic));
        _backend.SetInputs(Webcam);
        Pump();
        _recorder.Input = InputSelection.Of(Webcam);
        Assert.False(_recorder.IsPaused);
        Assert.Equal(Webcam.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void Switching_input_mid_recording_moves_capture_without_a_new_file()
    {
        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        _recorder.Input = InputSelection.Of(Webcam);
        Assert.Equal(Webcam.Id, _backend.Live!.DeviceId);
        Assert.Equal(2, _backend.Opened.Count);
        Assert.True(_backend.Opened[0].Disposed);
        _backend.Live.Push(480);
        WaitForFrames(960);
        Assert.Single(_encoders);
    }

    [Fact]
    public void Automatic_follows_a_new_windows_default_without_pausing()
    {
        Start(InputSelection.Automatic);
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
        _backend.SetInputs(Mic with { IsDefault = false }, Webcam with { IsDefault = true });
        Pump();
        Assert.False(_recorder.IsPaused);
        Assert.Equal(Webcam.Id, _backend.Live!.DeviceId);
        Assert.Empty(_inputPauses);
    }

    [Fact]
    public void Automatic_with_every_device_gone_pauses_until_one_appears()
    {
        Start(InputSelection.Automatic);
        _backend.SetInputs();
        Pump();
        Assert.True(_recorder.PausedForInput);
        _backend.SetInputs(Webcam);
        Pump();
        Assert.False(_recorder.IsPaused);
        Assert.Equal(Webcam.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void A_reconfigured_device_that_is_still_attached_is_reopened_at_once()
    {
        Start(InputSelection.Of(Mic));
        _backend.Live!.Lose(); // e.g. its format changed in Sound settings
        Pump();
        Assert.False(_recorder.IsPaused);
        Assert.Equal(2, _backend.Opened.Count);
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void A_device_that_keeps_dropping_out_pauses_instead_of_looping()
    {
        Start(InputSelection.Of(Mic));
        for (var i = 0; i < 3; i++)
        {
            _backend.Live!.Lose();
            Pump();
        }
        Assert.True(_recorder.PausedForInput);
        Assert.NotNull(_recorder.InputProblem);
        Assert.Null(_backend.Live);
    }

    /// <summary>Monitoring too: it stops reopening, and says why rather than "waiting to be connected".</summary>
    [Fact]
    public void Monitoring_a_device_that_keeps_dropping_out_says_why()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        for (var i = 0; i < 3; i++)
        {
            _backend.Live!.Lose();
            Pump();
        }
        Assert.Null(_backend.Live);
        Assert.Contains("disconnected", _recorder.InputProblem);
    }

    [Fact]
    public void A_capture_error_partway_stops_and_keeps_the_take()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.Push(4800);
        WaitForFrames(4800);
        _backend.Live.End(new InvalidOperationException("read error"));
        Pump(() => _stops.Count == 1);
        Assert.Equal(path, _stops[0].File);
        Assert.Equal("read error", _stops[0].Error);
        Assert.True(_encoders[0].Finished);
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }

    [Fact]
    public void A_capture_error_before_any_audio_leaves_no_file()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.End(new InvalidOperationException("broken"));
        Pump(() => _stops.Count == 1);
        Assert.Null(_stops[0].File);
        Assert.Equal("broken", _stops[0].Error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void An_encoder_failure_stops_and_keeps_what_was_written()
    {
        var path = Start(InputSelection.Of(Mic));
        _encoders[0].FailAfterBuffers = 2;
        for (var i = 0; i < 4; i++) _backend.Live!.Push(480);
        Pump(() => _stops.Count == 1);
        Assert.Contains("disk full", _stops[0].Error);
        Assert.Equal(path, _stops[0].File);
        Assert.Equal(960, _encoders[0].Frames);
    }

    [Fact]
    public void Low_disk_space_stops_and_keeps_the_file()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        _freeBytes = 10 * 1024 * 1024;
        Pump(() => _stops.Count == 1, timeoutMs: 6000); // the check runs every 2 s
        Assert.Equal(path, _stops[0].File);
        Assert.Contains("almost full", _stops[0].Error);
    }

    [Fact]
    public void Gain_applies_live_and_clipping_is_counted()
    {
        Start(InputSelection.Of(Mic));
        _recorder.GainDb = 6;
        _backend.Live!.Push(480, 0.25f);
        WaitForFrames(480);
        Assert.Equal(0.25f * 1.995f, _encoders[0].LastSample, 2);
        Assert.False(_recorder.IsClipping);

        _recorder.GainDb = 24;
        _backend.Live.Push(480, 0.25f);
        WaitForFrames(960);
        Assert.Equal(1f, _encoders[0].LastSample);
        Assert.True(_recorder.IsClipping);
        Assert.Equal(480, Stop().ClippedSamples);
    }

    [Fact]
    public void Monitoring_meters_without_writing_and_gives_way_to_recording()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        Assert.Equal(RecorderState.Monitoring, _recorder.State);
        _backend.Live!.Push(4800, 0.5f);
        Pump(() => _recorder.TakePeaks() is [> 0.4f]);
        Assert.Empty(_encoders);

        var monitor = _backend.Live;
        Start();
        Assert.True(monitor.Disposed);
        Assert.Equal(RecorderState.Recording, _recorder.State);
        Assert.Single(_encoders);
    }

    [Fact]
    public void Monitoring_waits_for_a_missing_input()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        _backend.SetInputs(Webcam);
        Pump();
        Assert.Null(_recorder.CapturingFrom); // waiting for it
        _backend.SetInputs(Webcam, Mic);
        Pump();
        Assert.NotNull(_recorder.CapturingFrom);
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void A_failed_open_at_start_discards_the_reserved_file()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new MicrophoneAccessDeniedException();
        var path = _dir.File("denied.wav");
        File.WriteAllText(path, "");
        Assert.Throws<MicrophoneAccessDeniedException>(() => _recorder.StartRecording(Spec, path));
        Assert.True(_encoders[0].Aborted);
        Assert.False(File.Exists(path));
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }

    [Fact]
    public void Choosing_the_same_attached_input_again_retries_a_failed_reopen()
    {
        Start(InputSelection.Of(Mic));
        _backend.FailNextOpen = new IOException("Microphone (USB Audio CODEC) is being used exclusively by another app.");
        _backend.Live!.Lose(); // the stream dies, and the reopen fails although the device is still listed
        Pump();
        Assert.True(_recorder.PausedForInput);
        Assert.Contains("exclusively", _recorder.InputProblem);

        _recorder.Input = InputSelection.Of(Mic); // the same input, chosen again from the prompt
        Assert.False(_recorder.IsPaused);
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void Stay_paused_keeps_the_take_paused_when_the_input_returns()
    {
        Start(InputSelection.Of(Mic));
        _backend.SetInputs(Webcam);
        Pump();
        Assert.True(_recorder.PausedForInput);

        _recorder.HoldPause();
        Assert.True(_recorder.IsPaused);
        Assert.False(_recorder.PausedForInput);
        _backend.SetInputs(Webcam, Mic);
        Pump();
        Assert.True(_recorder.IsPaused); // not resumed behind the user's back
        Assert.Null(_backend.Live);

        Assert.True(_recorder.Resume());
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void A_take_stopped_before_any_audio_keeps_no_file_and_reports_no_error()
    {
        var path = Start(InputSelection.Of(Mic));
        var report = Stop();
        Assert.Null(report.File);
        Assert.Null(report.Error);
        Assert.True(_encoders[0].Aborted);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Stop_now_says_the_state_changed()
    {
        // Windows' session end can still be cancelled; the window must then show the take as over.
        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        var changes = 0;
        _recorder.StateChanged += () => changes++;
        _recorder.StopNow();
        Assert.True(changes > 0);
        Assert.Equal(RecorderState.Idle, _recorder.State);
        Assert.False(_recorder.IsPaused);
    }

    /// <summary>
    /// When Windows ends the session (or the app exits), the take is finished as soon as it is
    /// whole: an M4A isn't rewritten then. A Stop the user asked for finishes it fully.
    /// </summary>
    [Fact]
    public void A_take_stopped_in_a_hurry_is_finished_quickly()
    {
        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(4800);
        WaitForFrames(4800);
        _recorder.StopNow();
        Assert.True(_encoders[0].FinishedQuickly);

        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(4800);
        WaitForFrames(4800);
        Stop();
        Assert.True(_encoders[1].Finished);
        Assert.False(_encoders[1].FinishedQuickly);
    }

    /// <summary>Exclusive that can't be had (the device in use, say) records shared, and says why.</summary>
    [Fact]
    public void Exclusive_refused_records_shared_and_says_why()
    {
        _backend.ExclusiveRefusal = "Microphone (USB Audio CODEC) is in use by another app";
        _recorder.CaptureMode = CaptureMode.Exclusive;
        Start(InputSelection.Of(Mic));
        Assert.Equal(CaptureMode.Standard, _recorder.EffectiveMode);
        Assert.Equal(CaptureMode.Exclusive, _recorder.RequestedMode);
        Assert.Contains("in use by another app", _recorder.ModeNote);
    }

    /// <summary>
    /// A take prepared while monitoring and then discarded (the window closed while it was
    /// starting) never had the meters: the monitoring still feeds them, so it mustn't clear them.
    /// </summary>
    [Fact]
    public void Discarding_a_take_prepared_while_monitoring_leaves_the_meters_alone()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        _backend.Live!.Push(TestAudio.Sine(9600, 1, 48000, 1000));
        Assert.True(SpinWait.SpinUntil(() => _recorder.TakeSpectrumBands().Max() > 0.3f, 5000), "the monitoring lit the meter");

        var take = _recorder.PrepareTake(Spec, _dir.File("discarded.wav"));
        take.Dispose();
        Assert.True(_recorder.TakeSpectrumBands().Max() > 0.3f, "the discarded take cleared the meter");
    }

    /// <summary>A take that can't start is discarded away from the owning thread: aborting it waits on the drive.</summary>
    [Fact]
    public void A_take_that_cannot_start_is_discarded_off_the_owning_thread()
    {
        var discards = new List<Action>();
        using var recorder = NewRecorder(discard: discards.Add);
        recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new MicrophoneAccessDeniedException();
        var path = _dir.File("denied.wav");
        File.WriteAllText(path, "");
        var take = recorder.PrepareTake(Spec, path);
        Assert.Throws<MicrophoneAccessDeniedException>(() => recorder.StartRecording(take));
        Assert.True(File.Exists(path)); // handed over, not done here
        Assert.False(_encoders[^1].Aborted);

        Assert.Single(discards)();
        Assert.True(_encoders[^1].Aborted);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_take_that_cannot_start_removes_its_reserved_file()
    {
        _backend.SetInputs(Webcam);
        Pump();
        _recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("reserved.wav");
        File.WriteAllText(path, "");
        Assert.Throws<InputUnavailableException>(() => _recorder.StartRecording(Spec, path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Monitoring_waits_for_a_device_that_went_during_the_open()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new CaptureDeviceLostException("gone");
        _recorder.StartMonitoring(48000, 1); // doesn't throw
        Assert.Equal(RecorderState.Monitoring, _recorder.State);
        Assert.Null(_recorder.CapturingFrom);
        _backend.SetInputs(Mic, Webcam);
        Pump();
        Assert.Equal(Mic.Id, _backend.Live!.DeviceId);
    }

    [Fact]
    public void Monitoring_says_why_a_device_failed_and_retries_when_restarted()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        _backend.FailNextOpen = new IOException("in use exclusively");
        _backend.Live!.Lose();
        Pump();
        Assert.Null(_recorder.CapturingFrom);
        Assert.Contains("exclusively", _recorder.InputProblem);
        _recorder.StopMonitoring();
        _recorder.StartMonitoring(48000, 1);
        Assert.NotNull(_recorder.CapturingFrom);
        Assert.Null(_recorder.InputProblem);
    }

    /// <summary>
    /// An open that fails as a lost device while the device is still listed (its endpoint being
    /// rebuilt) is tried again by itself: the device list won't change to prompt a retry.
    /// </summary>
    [Fact]
    public void Monitoring_retries_a_listed_device_lost_during_the_open()
    {
        using var recorder = QuickRetrying();
        recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured.");
        recorder.StartMonitoring(48000, 1);
        Assert.Null(recorder.CapturingFrom);
        Assert.Contains("reconfigured", recorder.InputProblem); // attached, so said as its problem
        Pump(() => recorder.CapturingFrom is not null);
        Assert.Null(recorder.InputProblem);
    }

    /// <summary>
    /// Mid-take, the same: retried a few times, then left paused with the reason, so the prompt
    /// says it stopped working rather than that it was unplugged; choosing it again retries.
    /// </summary>
    [Fact]
    public void A_listed_device_that_keeps_failing_is_retried_then_reported()
    {
        using var recorder = QuickRetrying();
        recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("failing.wav");
        File.WriteAllText(path, "");
        recorder.StartRecording(Spec, path);
        _backend.FailOpens(new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured."), 100);
        var before = _backend.OpenAttempts;
        _backend.Live!.Lose();
        Pump(() => _backend.OpenAttempts >= before + 4);
        Thread.Sleep(150);
        Pump();
        Assert.Equal(before + 4, _backend.OpenAttempts); // the reopen, then three retries, then no more
        Assert.True(recorder.PausedForInput);
        Assert.Contains("reconfigured", recorder.InputProblem);

        _backend.FailOpens(null, 0);
        recorder.Input = InputSelection.Of(Mic);
        Assert.False(recorder.IsPaused);
        recorder.StopNow();
    }

    /// <summary>
    /// Record just after the device was plugged in, its endpoint still being built: the take starts
    /// paused for it, without asking while another try is due, and goes on when the retry opens it.
    /// </summary>
    [Fact]
    public void A_take_whose_listed_device_is_lost_during_the_open_starts_paused_and_retries()
    {
        using var recorder = QuickRetrying();
        recorder.Input = InputSelection.Of(Mic);
        var pauses = new List<bool>();
        recorder.InputPauseChanged += pauses.Add;
        _backend.FailNextOpen = new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured.");
        var path = _dir.File("just-plugged.wav");
        File.WriteAllText(path, "");
        recorder.StartRecording(Spec, path); // doesn't throw
        Assert.True(recorder.IsRecording);
        Assert.True(recorder.PausedForInput);
        Assert.True(recorder.RetryingInput); // so the window says it is reconnecting rather than asking
        Pump(() => !recorder.IsPaused);
        Assert.False(recorder.RetryingInput);
        Assert.Equal([true, false], pauses);
        recorder.StopNow();
    }

    /// <summary>Once the tries run out the device is reported, and the prompt can ask.</summary>
    [Fact]
    public void Retrying_ends_when_the_tries_run_out()
    {
        using var recorder = QuickRetrying();
        recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("never-opens.wav");
        File.WriteAllText(path, "");
        _backend.FailOpens(new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured."), 100);
        recorder.StartRecording(Spec, path);
        Assert.True(recorder.RetryingInput);
        Pump(() => !recorder.RetryingInput);
        Assert.True(recorder.PausedForInput);
        Assert.Contains("reconfigured", recorder.InputProblem);
        _backend.FailOpens(null, 0);
        recorder.StopNow();
    }

    /// <summary>
    /// A retry still pending when the device opened by other means is cancelled: firing later, it
    /// would reopen a device the flaky-device limit had just given up on.
    /// </summary>
    [Fact]
    public void A_successful_open_cancels_a_pending_retry()
    {
        using var recorder = NewRecorder(TimeSpan.FromMilliseconds(150));
        recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured.");
        recorder.StartMonitoring(48000, 1);
        Assert.True(recorder.RetryingInput);
        _backend.SetInputs(Mic, Webcam); // a list change opens it first
        Pump();
        Assert.NotNull(_backend.Live);
        Assert.False(recorder.RetryingInput);
        for (var i = 0; i < 3; i++)
        {
            _backend.Live!.Lose();
            Pump();
        }
        Assert.Null(_backend.Live); // given up on
        Thread.Sleep(300);
        Pump();
        Assert.Null(_backend.Live); // and nothing reopened it behind the limit
    }

    /// <summary>A device unplugged while a retry is due is simply missing: no reconnecting, no stale problem.</summary>
    [Fact]
    public void A_device_unplugged_while_a_retry_is_due_is_simply_missing()
    {
        using var recorder = NewRecorder(TimeSpan.FromSeconds(30)); // the retry never fires here
        recorder.Input = InputSelection.Of(Mic);
        _backend.FailNextOpen = new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured.");
        var path = _dir.File("unplugged-while-retrying.wav");
        File.WriteAllText(path, "");
        recorder.StartRecording(Spec, path);
        Assert.True(recorder.RetryingInput);
        _backend.SetInputs(Webcam);
        Pump();
        Assert.False(recorder.RetryingInput);
        Assert.Null(recorder.InputProblem);
        Assert.True(recorder.PausedForInput);
        recorder.StopNow();
    }

    /// <summary>
    /// Retries that other opens used up end the retrying, even with a retry still armed: it would
    /// otherwise try once past the limit.
    /// </summary>
    [Fact]
    public void Opens_past_the_retry_limit_end_the_retrying()
    {
        using var recorder = NewRecorder(TimeSpan.FromSeconds(30)); // only list changes retry here
        recorder.Input = InputSelection.Of(Mic);
        _backend.FailOpens(new CaptureDeviceLostException("Microphone (USB Audio CODEC) was disconnected or reconfigured."), 100);
        var path = _dir.File("past-the-limit.wav");
        File.WriteAllText(path, "");
        recorder.StartRecording(Spec, path);
        for (var i = 0; i < 3; i++)
        {
            _backend.SetInputs(Mic, Webcam); // each list change tries the listed device again
            Pump();
        }
        Assert.False(recorder.RetryingInput);
        Assert.True(recorder.PausedForInput);
        _backend.FailOpens(null, 0);
        recorder.StopNow();
    }

    /// <summary>The spectrum is only a display: if it fails, the take goes on without it.</summary>
    [Fact]
    public void A_failing_spectrum_doesnt_end_the_take()
    {
        // 1 kHz is too low a rate for the analyzer's 48 bands, so its first push throws.
        var spec = Spec with { SampleRate = 1000 };
        _recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("low-rate.wav");
        File.WriteAllText(path, "");
        _recorder.StartRecording(spec, path);
        _backend.Live!.Push(500);
        _backend.Live.Push(500);
        Pump(() => _encoders.Last().Frames >= 1000 || !_recorder.IsRecording);
        Assert.True(_recorder.IsRecording, "the take ended");
        var report = Stop();
        Assert.Null(report.Error);
        Assert.Equal(path, report.File);
    }

    [Fact]
    public void A_take_that_failed_to_finalise_an_empty_file_keeps_nothing()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        _encoders[0].FailFinish = true;
        var report = Stop();
        Assert.Null(report.File);
        Assert.Contains("finalising failed", report.Error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_stop_report_carries_the_files_size()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        var report = Stop();
        Assert.Equal(new FileInfo(path).Length, report.Bytes);
        Assert.True(report.Bytes > 0);
    }

    /// <summary>
    /// A take is prepared off the owning thread (its encoder start waits on the drive) and started
    /// on it; meanwhile monitoring goes on, its meters untouched by the preparing.
    /// </summary>
    [Fact]
    public async Task A_take_prepared_elsewhere_starts_and_leaves_monitoring_alone_until_then()
    {
        _recorder.Input = InputSelection.Of(Mic);
        _recorder.StartMonitoring(48000, 1);
        var monitor = _backend.Live!;
        monitor.Push(TestAudio.Sine(4800, 1, 48000, 1000, 0.8f));
        Pump(() => _recorder.TakeSpectrumBands().Max() > 0.5f);
        var path = _dir.File("prepared.wav");
        File.WriteAllText(path, "");
        var take = await Task.Run(() => _recorder.PrepareTake(Spec, path));
        Assert.True(_recorder.TakeSpectrumBands().Max() > 0.5f, "preparing a take cleared the meters monitoring is using");
        Assert.Equal(RecorderState.Monitoring, _recorder.State);

        _recorder.StartRecording(take);
        Assert.Equal(RecorderState.Recording, _recorder.State);
        Assert.True(monitor.Disposed);
        _backend.Live!.Push(480);
        WaitForFrames(480);
        Assert.Equal(path, Stop().File);
    }

    [Fact]
    public void A_prepared_take_never_started_removes_its_reservation()
    {
        var path = _dir.File("abandoned.wav");
        File.WriteAllText(path, "");
        var take = _recorder.PrepareTake(Spec, path);
        take.Dispose();
        Assert.True(_encoders[0].Aborted);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_take_whose_input_went_while_it_was_prepared_is_discarded()
    {
        _recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("input-went.wav");
        File.WriteAllText(path, "");
        var take = _recorder.PrepareTake(Spec, path);
        _backend.SetInputs(Webcam);
        Pump();
        Assert.Throws<InputUnavailableException>(() => _recorder.StartRecording(take));
        Assert.True(_encoders[0].Aborted);
        Assert.False(File.Exists(path));
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }

    [Fact]
    public void A_take_whose_encoder_cant_start_removes_its_reservation()
    {
        using var recorder = new Recorder(_backend, (spec, path) => new FakeEncoder(spec, path) { FailStart = new IOException("the share is gone") },
            a => { lock (_posted) _posted.Enqueue(a); }, _ => long.MaxValue);
        var path = _dir.File("cant-start.wav");
        File.WriteAllText(path, "");
        var error = Assert.Throws<IOException>(() => recorder.PrepareTake(Spec, path));
        Assert.Contains("share", error.Message);
        Assert.False(File.Exists(path));
    }

    /// <summary>The app exiting while monitoring, or mid-take, disposes cleanly (and the take is kept).</summary>
    [Fact]
    public void Disposing_while_monitoring_or_recording_is_clean()
    {
        var monitoring = NewRecorder();
        monitoring.Input = InputSelection.Of(Mic);
        monitoring.StartMonitoring(48000, 1);
        monitoring.Dispose();

        var recording = NewRecorder();
        recording.Input = InputSelection.Of(Mic);
        var path = _dir.File("on-exit.wav");
        File.WriteAllText(path, "");
        recording.StartRecording(Spec, path);
        _backend.Live!.Push(480);
        Pump(() => _encoders.Last().Frames >= 480);
        recording.Dispose();
        Assert.True(_encoders.Last().Finished);
    }

    /// <summary>The fatal-error fallback stops from a foreign thread: it must not call into the window.</summary>
    [Fact]
    public void Stop_now_without_notifying_raises_nothing()
    {
        Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        var raised = 0;
        _recorder.StateChanged += () => raised++;
        Assert.NotNull(_recorder.StopNow(notify: false));
        Assert.Equal(0, raised);
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }

    [Fact]
    public void The_free_space_check_runs_off_the_owning_thread()
    {
        var owner = Environment.CurrentManagedThreadId;
        var checkedOn = new System.Collections.Concurrent.ConcurrentBag<int>();
        using var recorder = new Recorder(_backend, (spec, path) => new FakeEncoder(spec, path), a => { lock (_posted) _posted.Enqueue(a); },
            _ =>
            {
                checkedOn.Add(Environment.CurrentManagedThreadId);
                return long.MaxValue;
            });
        recorder.Input = InputSelection.Of(Mic);
        var path = _dir.File("space.wav");
        File.WriteAllText(path, "");
        recorder.StartRecording(Spec, path);
        Pump(() => !checkedOn.IsEmpty, timeoutMs: 6000);
        Assert.DoesNotContain(owner, checkedOn);
        recorder.StopNow();
    }

    [Fact]
    public void Stop_now_finishes_synchronously()
    {
        var path = Start(InputSelection.Of(Mic));
        _backend.Live!.Push(480);
        WaitForFrames(480);
        var report = _recorder.StopNow();
        Assert.Equal(path, report!.File);
        Assert.True(_encoders[0].Finished);
        Assert.Equal(RecorderState.Idle, _recorder.State);
    }
}

/// <summary>
/// The recorder is driven from the UI's STA thread, while audio is encoded on an MTA thread.
/// Media Foundation's sink writer can't be marshalled between them, so every call into an encoder
/// must happen on the engine's own thread, start and finish included.
/// </summary>
public class RecorderApartmentTests
{
    [Fact]
    public void A_take_started_from_an_sta_thread_encodes_aac()
    {
        using var dir = new TestAudio.TempDir();
        StopReport? report = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var backend = new FakeBackend();
                backend.SetInputs(new InputOption("{mic}", "Mic", InputBus.Usb, 48000, 1, IsDefault: true));
                var posted = new Queue<Action>();
                using var recorder = new Recorder(backend, Takes.Create, a => { lock (posted) posted.Enqueue(a); });
                var catalog = EncoderCatalog.Probe();
                var spec = catalog.For(AudioFormat.M4a).Resolve(new AudioFormatSpec(AudioFormat.M4a, 48000, 1, 128));
                var path = Path.Combine(dir.Path, "sta.m4a");
                recorder.StartRecording(spec, path);
                for (var i = 0; i < 50; i++) backend.Live!.Push(960, 0.2f); // 1 s
                var task = recorder.StopAsync();
                var deadline = Environment.TickCount64 + 10000;
                while (!task.IsCompleted && Environment.TickCount64 < deadline)
                {
                    Action? next = null;
                    lock (posted) if (posted.Count > 0) next = posted.Dequeue();
                    if (next is null) Thread.Sleep(5); else next();
                }
                report = task.Result;
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.NotNull(report);
        Assert.Null(report.Error);
        Assert.NotNull(report.File);
        using var reader = new NAudio.Wave.MediaFoundationReader(report.File);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.95, 1.2);
    }
}
