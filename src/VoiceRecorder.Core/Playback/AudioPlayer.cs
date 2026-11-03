using NAudio.Wave;
using VoiceRecorder.Audio;

namespace VoiceRecorder.Playback;

/// <summary>One recording loaded for playback, as the window drives it.</summary>
public interface IPlayback : IDisposable
{
    /// <summary>How long the recording is.</summary>
    TimeSpan Duration { get; }

    /// <summary>Where playback is: the last seek asked for until it is done, then what has been played.</summary>
    TimeSpan Position { get; }

    void Play();

    void Pause();

    /// <summary>Moves to <paramref name="position"/>; playing or paused stays as it was. Returns at once.</summary>
    void Seek(TimeSpan position);

    /// <summary>The meters' view of what is playing; null where there is none (a test's fake).</summary>
    IMeterSource? Meters { get; }

    /// <summary>The rate of what is played, for the spectrum's scale.</summary>
    int SampleRate { get; }

    /// <summary>The channels of what is played, for the level meter.</summary>
    int Channels { get; }

    /// <summary>
    /// Playback stopped by itself: at the end of the recording (null), or because the output
    /// failed (the device was removed, say). Raised on the output's own thread.
    /// </summary>
    event Action<Exception?>? Stopped;
}

/// <summary>
/// Plays a recording to Windows' default output (following it if it changes), through WASAPI in
/// shared mode. Opening reads the file, which can block, so <see cref="OpenAsync"/> belongs off the
/// UI thread; the rest returns at once from any thread, except <see cref="Dispose"/>, which waits
/// for the output thread (and so for a read stuck on a stalled drive).
/// </summary>
public sealed class AudioPlayer : IPlayback
{
    private readonly WaveStream _stream;
    private readonly PlaybackFeed _feed;
    private readonly PlaybackMeters _meters = new();
    private readonly WasapiPlayer _output;
    private volatile bool _disposing;

    private AudioPlayer(WaveStream stream, WasapiPlayer output)
    {
        _stream = stream;
        _feed = new PlaybackFeed(stream, _meters);
        _output = output;
        _output.PlaybackStopped += OnPlaybackStopped;
        _output.Init(_feed.ToWaveProvider());
        // What the engine negotiated rather than what was asked for: NAudio's figure for scheduling.
        _meters.SetLatency(_output.AverageLatency);
    }

    /// <summary>
    /// Opens <paramref name="path"/> and the default output, paused at the start. Reading the file
    /// blocks before the first await. Following the default device, the output is activated
    /// asynchronously (Windows' ActivateAudioInterfaceAsync), hence a task.
    /// </summary>
    public static async Task<AudioPlayer> OpenAsync(string path)
    {
        var stream = PlaybackSource.Open(path);
        WasapiPlayer? output = null;
        try
        {
            output = await new WasapiPlayerBuilder().WithSharedMode().WithEventSync().WithLatency(100)
                .WithDefaultDeviceStreamRouting().BuildAsync();
            return new AudioPlayer(stream, output);
        }
        catch
        {
            output?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    public TimeSpan Duration => _stream.TotalTime;

    public TimeSpan Position => _feed.Position;

    public IMeterSource? Meters => _meters;

    public int SampleRate => _feed.WaveFormat.SampleRate;

    public int Channels => _feed.WaveFormat.Channels;

    public event Action<Exception?>? Stopped;

    public void Play()
    {
        // Before the device starts: a block it asks for once started is due from then, not later.
        _meters.Resume();
        _output.Play();
    }

    public void Pause()
    {
        _output.Pause();
        _meters.Hold(); // the device keeps its buffer, and plays it on resuming
    }

    public void Seek(TimeSpan position) => _feed.Seek(position);

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!_disposing) Stopped?.Invoke(e.Exception);
    }

    public void Dispose()
    {
        _disposing = true;
        _output.Dispose();
        _stream.Dispose();
    }
}

/// <summary>Chooses the reader for a recording by its type.</summary>
public static class PlaybackSource
{
    /// <summary>
    /// Opens <paramref name="path"/> for reading as audio: Ogg Opus and WAV by this app's own
    /// readers (Windows may have no Opus decoder at all), everything else through Media Foundation.
    /// Blocks on the drive.
    /// </summary>
    public static WaveStream Open(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".opus" or ".ogg" && OggOpusReader.TryOpen(path) is { } opus) return opus;
        if (ext == ".wav" && WavReader.TryOpen(path) is { } wav) return wav;
        var reader = new MediaFoundationReader(path);
        if (reader.Length > 0) return reader;
        // Cut off mid-recording: it plays, but Media Foundation can't say how long it is, nor seek
        // in a WMA, whose header still says it is a live broadcast. That one it reads through a
        // corrected header; an .m4a seeks as it is and only needs its length. Either way, what
        // Media Foundation plays as it is stays the floor: if the data can't be read, it plays so.
        if (ext == ".wma")
        {
            if (OpenRepaired(path) is not { } whole) return reader;
            reader.Dispose();
            return whole;
        }
        TimeSpan? length = null;
        try
        {
            length = Files.RecordingInfo.FromData(path);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Error($"Couldn't measure {path}; playing it without its length", e);
        }
        return length is { } known ? new Amended(reader, known) : reader;
    }

    /// <summary>
    /// A cut-off WMA read through its corrected header (<see cref="Files.AsfPackets.OpenRepaired"/>),
    /// or null when its packets don't say enough or Media Foundation won't read the view.
    /// </summary>
    private static WaveStream? OpenRepaired(string path)
    {
        Stream? view = null;
        try
        {
            view = Files.AsfPackets.OpenRepaired(path);
            if (view is null) return null;
            // NAudio's stream reader doesn't close the stream it reads: the wrapper does.
            return new Amended(new StreamMediaFoundationReader(view, originName: path), owned: view);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            view?.Dispose();
            AppLog.Error($"Couldn't read {path} through a corrected header; playing it as it is, without length or seeking", e);
            return null;
        }
    }

    /// <summary>
    /// A reader with what it can't do itself; the rest is the reader's. <paramref name="length"/> is
    /// the one it couldn't find (null: its own), and <paramref name="owned"/> the stream under a
    /// reader that doesn't close it, closed with it.
    /// </summary>
    private sealed class Amended(WaveStream inner, TimeSpan? length = null, IDisposable? owned = null) : WaveStream
    {
        private readonly long _length = length is { } known
            ? (long)(known.TotalSeconds * inner.WaveFormat.AverageBytesPerSecond) / inner.WaveFormat.BlockAlign * inner.WaveFormat.BlockAlign
            : inner.Length;

        public override WaveFormat WaveFormat => inner.WaveFormat;

        public override long Length => _length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owned?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// A stream's samples for the output thread, with seeks handed over rather than done in place: a
/// seek is applied at the output thread's next read. So the stream is only ever used by that one
/// thread, and the UI never waits on a read stuck on a stalled drive.
/// </summary>
internal sealed class PlaybackFeed : ISampleProvider
{
    private readonly WaveStream _stream;
    private readonly ISampleProvider _samples;
    private readonly PlaybackMeters? _meters;
    private readonly int _rate;
    private readonly int _channels;
    private long _pendingSeek = -1; // frames; -1 when none
    private long _frame; // frames handed to the output so far

    /// <param name="meters">Given every block handed to the output, for the meters; none in a test that reads the feed directly.</param>
    public PlaybackFeed(WaveStream stream, PlaybackMeters? meters = null)
    {
        _stream = stream;
        _samples = stream.ToSampleProvider();
        _meters = meters;
        _rate = stream.WaveFormat.SampleRate;
        _channels = stream.WaveFormat.Channels;
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;

    public TimeSpan Position
    {
        get
        {
            var pending = Interlocked.Read(ref _pendingSeek);
            return TimeSpan.FromSeconds((double)(pending >= 0 ? pending : Interlocked.Read(ref _frame)) / _rate);
        }
    }

    public void Seek(TimeSpan position) =>
        Interlocked.Exchange(ref _pendingSeek, Math.Max(0, (long)(position.TotalSeconds * _rate)));

    public int Read(Span<float> buffer)
    {
        var seek = Interlocked.Exchange(ref _pendingSeek, -1);
        if (seek >= 0)
        {
            var block = _stream.WaveFormat.BlockAlign;
            _stream.Position = Math.Min(seek * block, _stream.Length / block * block);
            Interlocked.Exchange(ref _frame, _stream.Position / block);
            // The meters' queue stays: what was handed to the device before the seek is still heard.
        }
        var read = _samples.Read(buffer);
        Interlocked.Add(ref _frame, read / _channels);
        _meters?.Add(buffer[..read], _samples.WaveFormat.SampleRate, _samples.WaveFormat.Channels);
        return read;
    }
}
