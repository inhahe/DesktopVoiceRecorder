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

    public PlaybackMetersTests() => _meters = new PlaybackMeters(() => _now) { Latency = TimeSpan.FromMilliseconds(100) };

    private void At(double seconds) => _now = (long)(seconds * Stopwatch.Frequency);

    private static float[] Loud(int frames) => TestAudio.Sine(frames, 1, Rate, 1000, 0.5f);

    /// <summary>A block handed to the device is shown once the device plays it, a buffer's length later.</summary>
    [Fact]
    public void A_block_is_shown_once_it_is_heard()
    {
        _meters.Add(Loud(4800), Rate, 1);

        At(0.05);
        Assert.Equal(0, _meters.TakePeaks()[0]);
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));

        At(0.1);
        Assert.InRange(_meters.TakePeaks()[0], 0.45f, 0.5f);
        Assert.Contains(_meters.TakeSpectrumBands(), b => b > 0.5f);
    }

    /// <summary>The meters were showing something else for a while: what played meanwhile doesn't flash up when they come back.</summary>
    [Fact]
    public void What_was_heard_long_ago_is_not_shown()
    {
        _meters.Add(Loud(4800), Rate, 1);
        At(1);
        Assert.Equal(0, _meters.TakePeaks()[0]);
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));
    }

    /// <summary>What the output read before a seek is never heard, so the meters drop it.</summary>
    [Fact]
    public void A_seek_drops_what_was_read_before_it()
    {
        var pcm = new float[Rate * 3];
        Loud(Rate).CopyTo(pcm, 0); // a second of tone, then silence
        var bytes = new byte[pcm.Length * 4];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        using var stream = new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        var feed = new PlaybackFeed(stream, _meters);

        var buffer = new float[4800];
        Assert.Equal(4800, feed.Read(buffer)); // the tone, queued
        feed.Seek(TimeSpan.FromSeconds(2));
        Assert.Equal(4800, feed.Read(buffer)); // silence

        At(0.1);
        Assert.Equal(0, _meters.TakePeaks()[0]);
        Assert.All(_meters.TakeSpectrumBands(), b => Assert.Equal(0, b));
    }
}
