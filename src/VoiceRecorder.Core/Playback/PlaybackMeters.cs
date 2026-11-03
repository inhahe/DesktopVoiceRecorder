using System.Buffers;
using System.Diagnostics;
using VoiceRecorder.Audio;

namespace VoiceRecorder.Playback;

/// <summary>
/// The meters' view of what is playing. The output thread hands over each block it gives the
/// device (<see cref="Add"/>); the device plays it a buffer's length later (<see cref="Latency"/>),
/// so blocks wait in a queue until then and are analysed when the window reads the meters, on its
/// thread, which keeps the bars with what is heard rather than ahead of it.
/// </summary>
/// <remarks>
/// What has been handed to the device is heard whatever the feed does next: a seek changes only
/// what is read after it, so the queue is kept, and a pause stops the device with its buffer
/// still full, so the queue waits with it (<see cref="Hold"/>, <see cref="Resume"/>).
/// </remarks>
public sealed class PlaybackMeters : IMeterSource
{
    /// <summary>Blocks kept at most: a window that stops reading (minimised) mustn't let the queue grow.</summary>
    private const int MaxQueued = 256;

    /// <summary>
    /// A block heard longer ago than this when the meters are read is dropped unanalysed: the meters
    /// were showing something else (the microphone) or nothing, and old sound would flash up.
    /// </summary>
    internal static readonly TimeSpan Stale = TimeSpan.FromSeconds(0.25);

    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly LevelMeter _meter = new();
    private readonly Queue<Block> _queue = new();

    /// <summary>Guards <see cref="_queue"/> and <see cref="_heldAt"/>; the output thread adds while the window reads.</summary>
    private readonly Lock _lock = new();

    private readonly Func<long> _now;
    private long _delayTicks;
    private long _heldAt = -1; // when the device was paused, while it is; -1 when it plays
    private bool _spectrumFailed;

    private record struct Block(long Due, float[] Samples, int Length, int SampleRate, int Channels);

    /// <param name="now">The clock, in <see cref="Stopwatch"/> ticks; a test's own, to step time by hand.</param>
    public PlaybackMeters(Func<long>? now = null) => _now = now ?? Stopwatch.GetTimestamp;

    /// <summary>How long after a block is handed over it is heard: the output's buffer, as negotiated when it opened.</summary>
    internal void SetLatency(TimeSpan latency) => Interlocked.Exchange(ref _delayTicks, Ticks(latency));

    private static long Ticks(TimeSpan t) => (long)(t.TotalSeconds * Stopwatch.Frequency);

    /// <summary>A block the output thread has just handed the device. Copied: the caller's buffer is reused.</summary>
    internal void Add(ReadOnlySpan<float> interleaved, int sampleRate, int channels)
    {
        if (interleaved.IsEmpty) return;
        var copy = ArrayPool<float>.Shared.Rent(interleaved.Length);
        interleaved.CopyTo(copy);
        var due = _now() + Interlocked.Read(ref _delayTicks);
        lock (_lock)
        {
            _queue.Enqueue(new Block(due, copy, interleaved.Length, sampleRate, channels));
            while (_queue.Count > MaxQueued) ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
        }
    }

    /// <summary>The device is paused: what it holds (the queue) is heard only once it plays again.</summary>
    internal void Hold()
    {
        lock (_lock)
        {
            if (_heldAt < 0) _heldAt = _now();
        }
    }

    /// <summary>The device plays again: what was queued is heard as long after now as it was due after the pause.</summary>
    internal void Resume()
    {
        lock (_lock)
        {
            if (_heldAt < 0) return;
            var paused = _now() - _heldAt;
            _heldAt = -1;
            for (var i = _queue.Count; i > 0; i--)
            {
                var block = _queue.Dequeue();
                _queue.Enqueue(block with { Due = block.Due + paused });
            }
        }
    }

    /// <summary>
    /// Analyses the blocks that are being heard by now, dropping those heard too long ago. A drop
    /// means the meters weren't read for a while (the recording ended, or they showed the
    /// microphone), so they start afresh: the analyzer's bands only decay as it analyses, and would
    /// otherwise come back as they were when the reading stopped. The window's thread.
    /// </summary>
    private void Release()
    {
        var now = _now();
        var stale = now - Ticks(Stale);
        while (true)
        {
            Block block;
            lock (_lock)
            {
                if (_heldAt >= 0 || _queue.Count == 0 || _queue.Peek().Due > now) return;
                block = _queue.Dequeue();
            }
            try
            {
                if (block.Due < stale)
                {
                    _analyzer.Reset();
                    _meter.Reset();
                    continue;
                }
                var samples = block.Samples.AsSpan(0, block.Length);
                _meter.Add(samples, block.Channels);
                Analyse(samples, block);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(block.Samples);
            }
        }
    }

    /// <summary>
    /// Feeds the spectrum, which is only a display: a file it can't analyse (a rate too low for its
    /// bands) leaves the bars empty and is logged once, rather than throwing on every frame.
    /// </summary>
    private void Analyse(ReadOnlySpan<float> samples, Block block)
    {
        if (_spectrumFailed) return;
        try
        {
            _analyzer.Push(samples, block.Channels, block.SampleRate);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _spectrumFailed = true;
            AppLog.Error($"The spectrum can't show this recording ({block.SampleRate} Hz, {block.Channels} ch); the level meter carries on", e);
        }
    }

    public float[] TakeSpectrumBands()
    {
        Release();
        return _analyzer.TakeBands();
    }

    public int SpectrumBandCount => _analyzer.BandCount;

    public float[] TakePeaks()
    {
        Release();
        return _meter.TakePeaks();
    }
}
