using System.Diagnostics;
using NAudio.Wave;
using VoiceRecorder.Playback;

namespace VoiceRecorder.Tests;

/// <summary>The meters during playback: they show what is heard, when it is heard.</summary>
public class PlaybackMetersTests
{
    private const int Rate = 48000;

    private long _now;
    private readonly PlaybackMeters _meters;

    public PlaybackMetersTests()
    {
        _meters = new PlaybackMeters(() => _now);
        _meters.SetLatency(TimeSpan.FromMilliseconds(100));
    }

    private void At(double seconds) => _now = (long)(seconds * Stopwatch.Frequency);

    private static float[] Loud(int frames, int rate = Rate) => TestAudio.Sine(frames, 1, rate, rate / 10.0, 0.5f);

    /// <summary>The loudest channel since the last read; 0 before any audio (the meter has no channels yet).</summary>
    private float Peak() => _meters.TakePeaks().DefaultIfEmpty(0).Max();

    /// <summary>A block handed to the device is shown once the device plays it, a buffer's length later.</summary>
    [Fact]
    public void A_block_is_shown_once_it_is_heard()
    {
        _meters.Add(Loud(4800), Rate, 1);

        At(0.05);
        Assert.Equal(0, Peak());
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));

        At(0.1);
        Assert.InRange(Peak(), 0.45f, 0.5f);
        Assert.Contains(_meters.TakeSpectrumBands(), b => b > 0.5f);
    }

    /// <summary>The meters were showing something else for a while: what played meanwhile doesn't flash up when they come back.</summary>
    [Fact]
    public void What_was_heard_long_ago_is_not_shown()
    {
        _meters.Add(Loud(4800), Rate, 1);
        At(1);
        Assert.Equal(0, Peak());
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));
    }

    /// <summary>
    /// A recording played to its end and played again later: the end's blocks, never read, are
    /// stale, and the bars start from nothing rather than from the end's spectrum.
    /// </summary>
    [Fact]
    public void The_meters_start_afresh_after_a_gap()
    {
        _meters.Add(Loud(4800), Rate, 1);
        At(0.1);
        Assert.Contains(_meters.TakeSpectrumBands(), b => b > 0.5f); // heard, and shown
        _meters.Add(Loud(4800), Rate, 1); // the end: due at 0.2 s, never read
        At(60);
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));
        Assert.Equal(0, Peak());
    }

    /// <summary>What the output had before a seek is in the device's buffer and is heard after it, so it is shown too.</summary>
    [Fact]
    public void A_seek_keeps_what_the_device_already_has()
    {
        var pcm = new float[Rate * 3];
        Loud(Rate).CopyTo(pcm, 0); // a second of tone, then silence
        var bytes = new byte[pcm.Length * 4];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        using var stream = new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        var feed = new PlaybackFeed(stream, _meters);

        var buffer = new float[4800];
        Assert.Equal(4800, feed.Read(buffer)); // the tone, handed to the device
        feed.Seek(TimeSpan.FromSeconds(2));
        Assert.Equal(4800, feed.Read(buffer)); // silence, after it

        At(0.1);
        Assert.InRange(Peak(), 0.45f, 0.5f);
    }

    /// <summary>A pause keeps the device's buffer, which plays on resuming: the meters show it then, not at its old time.</summary>
    [Fact]
    public void A_pause_holds_what_is_queued_until_play()
    {
        _meters.Add(Loud(4800), Rate, 1); // due at 0.1 s
        At(0.05);
        _meters.Hold();
        At(1);
        Assert.Equal(0, Peak()); // paused: nothing heard
        _meters.Resume(); // due 0.05 s from now, as it was at the pause
        At(1.04);
        Assert.Equal(0, Peak());
        At(1.06);
        Assert.InRange(Peak(), 0.45f, 0.5f);
    }

    /// <summary>A rate too low for the spectrum's bands leaves the bars empty instead of throwing every frame; the level meter carries on.</summary>
    [Fact]
    public void A_recording_the_spectrum_cant_analyse_still_shows_its_level()
    {
        _meters.Add(Loud(1000, rate: 1000), 1000, 1);
        At(0.1);
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));
        Assert.InRange(Peak(), 0.45f, 0.5f);
    }
}
