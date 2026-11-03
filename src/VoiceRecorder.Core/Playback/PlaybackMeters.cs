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

    /// <summary>Guards <see cref="_queue"/>; held only to move a block in or out.</summary>
    private readonly Lock _queueLock = new();

    /// <summary>
    /// Held while blocks are analysed and while the meters are cleared, so a block taken off the
    /// queue before a seek can't be analysed after the seek's clear.
    /// </summary>
    private readonly Lock _analyseLock = new();

    private readonly Func<long> _now;
    private long _delayTicks;

    private readonly record struct Block(long Due, float[] Samples, int Length, int SampleRate, int Channels);

    /// <param name="now">The clock, in <see cref="Stopwatch"/> ticks; a test's own, to step time by hand.</param>
    public PlaybackMeters(Func<long>? now = null) => _now = now ?? Stopwatch.GetTimestamp;

    /// <summary>How long after a block is handed over it is heard: the output's buffer.</summary>
    public TimeSpan Latency
    {
        get => TimeSpan.FromSeconds((double)Interlocked.Read(ref _delayTicks) / Stopwatch.Frequency);
        set => Interlocked.Exchange(ref _delayTicks, Ticks(value));
    }

    private static long Ticks(TimeSpan t) => (long)(t.TotalSeconds * Stopwatch.Frequency);

    /// <summary>A block the output thread has just handed the device. Copied: the caller's buffer is reused.</summary>
    internal void Add(ReadOnlySpan<float> interleaved, int sampleRate, int channels)
    {
        if (interleaved.IsEmpty) return;
        var copy = ArrayPool<float>.Shared.Rent(interleaved.Length);
        interleaved.CopyTo(copy);
        var due = _now() + Interlocked.Read(ref _delayTicks);
        lock (_queueLock)
        {
            _queue.Enqueue(new Block(due, copy, interleaved.Length, sampleRate, channels));
            while (_queue.Count > MaxQueued) ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
        }
    }

    /// <summary>A seek or a pause: what is queued won't be heard (or not now), and the bars start afresh. Any thread.</summary>
    internal void Clear()
    {
        lock (_analyseLock)
        {
            lock (_queueLock)
            {
                while (_queue.Count > 0) ArrayPool<float>.Shared.Return(_queue.Dequeue().Samples);
            }
            _analyzer.Reset();
            _meter.Reset();
        }
    }

    /// <summary>Analyses the blocks that are being heard by now, dropping those heard too long ago.</summary>
    private void Release()
    {
        var now = _now();
        var stale = now - Ticks(Stale);
        lock (_analyseLock)
        {
            while (true)
            {
                Block block;
                lock (_queueLock)
                {
                    if (_queue.Count == 0 || _queue.Peek().Due > now) return;
                    block = _queue.Dequeue();
                }
                if (block.Due >= stale)
                {
                    var samples = block.Samples.AsSpan(0, block.Length);
                    _analyzer.Push(samples, block.Channels, block.SampleRate);
                    _meter.Add(samples, block.Channels);
                }
                ArrayPool<float>.Shared.Return(block.Samples);
            }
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
