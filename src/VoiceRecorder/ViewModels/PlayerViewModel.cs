using System.Windows.Threading;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Audio;
using VoiceRecorder.Files;
using VoiceRecorder.Playback;

namespace VoiceRecorder.App.ViewModels;

/// <summary>
/// The player under the recordings list: one recording at a time. Used on the UI thread; opening
/// and closing a recording, which wait on the drive and the output device, run off it.
/// </summary>
public sealed class PlayerViewModel : ViewModelBase, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<string, Task<IPlayback>> _open;
    private readonly DispatcherTimer _timer;
    private readonly HashSet<Task> _inFlight = []; // opens and closes not yet done: each holds the file
    private IPlayback? _playback;
    private string? _path;
    private int _generation; // bumped by every open and close: an open that finishes after either is thrown away
    private bool _isOpening;
    private bool _isPlaying;
    private bool _isScrubbing;
    private bool _ended; // played to the end: Play starts again from the beginning
    private double _position;
    private double _duration;
    private string? _error;

    /// <param name="open">Opens a recording for playback (it may block before its first await); the real player unless a test gives another.</param>
    public PlayerViewModel(Dispatcher dispatcher, Func<string, Task<IPlayback>>? open = null)
    {
        _dispatcher = dispatcher;
        _open = open ?? (async path => await AudioPlayer.OpenAsync(path));
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => ShowPosition(), dispatcher);
        _timer.Stop();
        StopCommand = new RelayCommand(Stop, () => _playback is not null);
    }

    /// <summary>The recording loaded (or being opened), or null.</summary>
    public string? Path => _path;

    public string Title => _path is null ? "" : System.IO.Path.GetFileName(_path);

    public bool HasRecording => _path is not null;

    public bool IsOpening
    {
        get => _isOpening;
        private set => Set(ref _isOpening, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set => Set(ref _isPlaying, value);
    }

    public double DurationSeconds
    {
        get => _duration;
        private set
        {
            if (Set(ref _duration, value)) Raise(nameof(DurationText), nameof(SliderMaximum));
        }
    }

    /// <summary>
    /// The position bar's end: the length, or, while it isn't known (nothing loaded, or a recording
    /// that doesn't say), as far as it has played, and at least a second: a bar whose end is its
    /// start draws its thumb at the end.
    /// </summary>
    public double SliderMaximum => _duration > 0 ? _duration : Math.Max(1, _furthest);

    /// <summary>The furthest the recording loaded has played, for <see cref="SliderMaximum"/>: a seek back mustn't shrink the bar.</summary>
    private double _furthest;

    /// <summary>Forgets the length and how far it played, for the next recording or none.</summary>
    private void ForgetLength()
    {
        _furthest = 0;
        DurationSeconds = 0;
        Raise(nameof(SliderMaximum)); // even when the length was already unknown: the bar's end was the furthest
    }

    /// <summary>Where playback is, in seconds; setting it (the position slider) seeks there.</summary>
    public double PositionSeconds
    {
        get => _position;
        set
        {
            if (Set(ref _position, Clamp(value))) Raise(nameof(PositionText));
            if (!_isScrubbing) _playback?.Seek(TimeSpan.FromSeconds(_position)); // even to where it is shown: Stop's rewind
        }
    }

    /// <summary>
    /// The position slider's thumb is being dragged: the position follows it rather than playback,
    /// and the seek happens when it is let go.
    /// </summary>
    public bool IsScrubbing
    {
        get => _isScrubbing;
        set
        {
            if (!Set(ref _isScrubbing, value) || value) return;
            _playback?.Seek(TimeSpan.FromSeconds(_position));
        }
    }

    public string PositionText => StorageInfo.FormatClock(TimeSpan.FromSeconds(_position));

    public string DurationText => StorageInfo.FormatClock(TimeSpan.FromSeconds(_duration));

    /// <summary>The meters' view of the recording loaded, or null.</summary>
    public IMeterSource? Meters => _playback?.Meters;

    /// <summary>The loaded recording's rate, for the spectrum's scale.</summary>
    public int SampleRate => _playback?.SampleRate ?? 48000;

    /// <summary>The loaded recording's channels, for the level meter.</summary>
    public int Channels => _playback?.Channels ?? 1;

    /// <summary>Why the last recording couldn't be played, or null.</summary>
    public string? Error
    {
        get => _error;
        private set => Set(ref _error, value);
    }

    /// <summary>Back to the start, paused; the recording stays loaded.</summary>
    public RelayCommand StopCommand { get; }

    /// <summary>
    /// Plays <paramref name="path"/>: from where it is if it is the one loaded, otherwise opened
    /// (off the UI thread) and played from the start, in place of whatever was loaded.
    /// </summary>
    public async Task PlayAsync(string path)
    {
        if (_playback is not null && SamePath(path, _path))
        {
            Play();
            return;
        }
        var generation = Close();
        _path = path;
        _ended = false;
        Error = null;
        IsOpening = true;
        ForgetLength();
        SetPosition(0);
        Raise(nameof(Path), nameof(Title), nameof(HasRecording));

        var opening = Task.Run(async () =>
        {
            var opened = await _open(path);
            if (Volatile.Read(ref _generation) == generation) return opened;
            opened.Dispose(); // overtaken while opening
            return (IPlayback?)null;
        });
        Track(opening);
        IPlayback? playback;
        try
        {
            playback = await opening;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Error($"Couldn't play {path}", e);
            if (generation != _generation) return;
            IsOpening = false;
            Error = $"Can't play {System.IO.Path.GetFileName(path)}: {e.Message}";
            return;
        }
        if (playback is null) return;
        if (generation != _generation)
        {
            Track(Task.Run(playback.Dispose));
            return;
        }
        IsOpening = false;
        _playback = playback;
        playback.Stopped += e => _dispatcher.BeginInvoke(() => OnStopped(playback, e));
        DurationSeconds = playback.Duration.TotalSeconds;
        Raise(nameof(Meters), nameof(SampleRate), nameof(Channels));
        RelayCommand.Refresh();
        Play();
    }

    /// <summary>Plays the loaded recording from where it is, or from the start once it has ended.</summary>
    public void Play()
    {
        if (_playback is null || IsPlaying) return;
        if (_ended) PositionSeconds = 0;
        _ended = false;
        _playback.Play();
        IsPlaying = true;
        _timer.Start();
    }

    public void Pause()
    {
        if (_playback is null || !IsPlaying) return;
        _playback.Pause();
        IsPlaying = false;
        _timer.Stop();
        ShowPosition();
    }

    /// <summary>
    /// The play button: pauses, or plays the loaded recording from where it is, or opens afresh the
    /// one still named after its output failed.
    /// </summary>
    public Task TogglePlayAsync()
    {
        if (IsPlaying)
        {
            Pause();
        }
        else if (_playback is null && _path is not null && !IsOpening)
        {
            return PlayAsync(_path);
        }
        else
        {
            Play();
        }
        return Task.CompletedTask;
    }

    public void Stop()
    {
        Pause();
        PositionSeconds = 0;
    }

    /// <summary>The recording at <paramref name="from"/> is now at <paramref name="to"/>: it plays on under its new name.</summary>
    /// <remarks>Every reader shares delete access, so the open file can be renamed under it.</remarks>
    public void Renamed(string from, string to)
    {
        if (!SamePath(from, _path)) return;
        _path = to;
        Raise(nameof(Path), nameof(Title));
    }

    /// <summary>
    /// Lets go of <paramref name="path"/> if it is loaded or being opened, and waits until the file
    /// is closed: before it is deleted, so a recording in the Recycle Bin doesn't play on.
    /// </summary>
    public async Task ReleaseAsync(string path)
    {
        if (!SamePath(path, _path)) return;
        Close();
        _path = null;
        Raise(nameof(Path), nameof(Title), nameof(HasRecording));
        IsOpening = false;
        ForgetLength();
        SetPosition(0);
        await Settled();
    }

    /// <summary>Closes what is loaded, off the UI thread; returns the new generation.</summary>
    private int Close()
    {
        var generation = Interlocked.Increment(ref _generation);
        _timer.Stop();
        IsPlaying = false;
        if (_playback is { } old)
        {
            _playback = null;
            Track(Task.Run(old.Dispose)); // waits for the output thread, which may be stuck on the drive
            Raise(nameof(Meters), nameof(SampleRate), nameof(Channels));
            RelayCommand.Refresh();
        }
        return generation;
    }

    private void OnStopped(IPlayback playback, Exception? error)
    {
        if (playback != _playback) return;
        if (error is null)
        {
            // The end: ready to play again from the start.
            IsPlaying = false;
            _ended = true;
            _timer.Stop();
            SetPosition(_duration > 0 ? _duration : _playback?.Position.TotalSeconds ?? 0);
            return;
        }
        AppLog.Error($"Playback of {_path} stopped", error);
        Error = $"Playback stopped: {error.Message}";
        var path = _path;
        Close();
        _path = path; // still named, so Play opens it again
        IsOpening = false;
    }

    private void ShowPosition()
    {
        if (_playback is null || _isScrubbing) return;
        SetPosition(_playback.Position.TotalSeconds);
    }

    /// <summary>Shows a position without seeking to it.</summary>
    private void SetPosition(double seconds)
    {
        if (Set(ref _position, Clamp(seconds), nameof(PositionSeconds))) Raise(nameof(PositionText));
        if (_position > _furthest)
        {
            _furthest = _position;
            Raise(nameof(SliderMaximum));
        }
    }

    /// <summary>Within the recording; a recording whose length isn't known (reported as 0) has no end to keep to.</summary>
    private double Clamp(double seconds) => Math.Clamp(seconds, 0, _duration > 0 ? _duration : double.MaxValue);

    private void Track(Task task)
    {
        _inFlight.Add(task);
        task.ContinueWith(t => _dispatcher.BeginInvoke(() => _inFlight.Remove(t)), TaskScheduler.Default);
    }

    /// <summary>Completes once every open and close under way has finished, whether or not it failed.</summary>
    private async Task Settled()
    {
        foreach (var task in _inFlight.ToArray())
        {
            try
            {
                await task;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Reported where it was started.
            }
        }
    }

    private static bool SamePath(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        Close();
        _timer.Stop();
    }
}
