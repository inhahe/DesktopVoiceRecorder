using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Encoders;

namespace VoiceRecorder.Recording;

/// <summary>
/// What every captured buffer goes through, on a processing thread of its own: gain, clip counting,
/// the level meter and spectrum analyzer, and the encoder.
/// </summary>
/// <remarks>
/// <para>Capture threads only copy each buffer into a queue, so a slow disk or a slow encoder never
/// holds up WASAPI's buffer; the queue simply grows until it catches up. Gain is applied before
/// anything else sees the samples, so the file, the meters and the CLIP light describe the same
/// signal.</para>
/// <para>Every call into the encoder happens on the processing thread: starting it, encoding, and
/// finishing or discarding the take. Media Foundation's sink writer belongs to the apartment that
/// created it and can't be marshalled out of it, and the recorder itself is driven from the UI's
/// STA thread, so an encoder started there and fed here fails.</para>
/// <para>One engine lives for one recording (or one monitoring session) and outlives the capture
/// streams that feed it: pausing, switching inputs and reconnecting a device each replace the
/// stream, never the engine, so the file carries on.</para>
/// </remarks>
internal sealed class CaptureEngine : ICaptureSink, IDisposable
{
    /// <summary>Captured buffers, in order; a null buffer asks for the meters to be cleared at that point.</summary>
    private readonly BlockingCollection<(float[]? Buffer, int Length)> _queue = new();
    private readonly Thread _thread;
    private readonly IPcmEncoder? _encoder;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly LevelMeter _meter;
    private readonly Action<ICaptureStream, Exception> _onStreamEnded;
    private readonly Action<Exception> _onEncoderFailed;
    private readonly ManualResetEventSlim _started = new();
    private volatile float _gain = 1f;
    private long _frames;
    private long _clipped;
    private long _lastClipTicks;
    private Exception? _startError;
    private Exception? _failure;
    private Exception? _captureFailure;
    private Exception? _result;
    private volatile bool _discard;
    private volatile bool _quickly; // Complete was asked to finish as soon as the file is whole
    private bool _completed;
    private bool _analyzerFailed; // the processing thread's own
    private volatile bool _ownsMeters; // handed the shared meters (ResetMeters): only then does it clear them at its end

    /// <summary>
    /// Starts the processing thread and, on it, the encoder. Throws what the encoder's start threw.
    /// Any thread may build one: the shared meters are left alone until <see cref="ResetMeters"/>,
    /// which the recorder queues once this engine is the one feeding them (another may still be,
    /// while a take is prepared during monitoring).
    /// </summary>
    /// <param name="sampleRate">Frames per second of the audio that will arrive.</param>
    /// <param name="channels">Channels per frame of every buffer that will arrive.</param>
    /// <param name="encoder">Encoder for the processed audio, not yet started; null for monitoring.</param>
    /// <param name="onStreamEnded">A capture stream feeding this engine stopped by itself (any thread).</param>
    /// <param name="onEncoderFailed">The encoder threw; nothing more will be written (processing thread).</param>
    public CaptureEngine(int sampleRate, int channels, IPcmEncoder? encoder, SpectrumAnalyzer analyzer, LevelMeter meter,
        Action<ICaptureStream, Exception> onStreamEnded, Action<Exception> onEncoderFailed)
    {
        SampleRate = sampleRate;
        Channels = channels;
        _encoder = encoder;
        _analyzer = analyzer;
        _meter = meter;
        _onStreamEnded = onStreamEnded;
        _onEncoderFailed = onEncoderFailed;
        _thread = new Thread(Run) { Name = "capture-processing", IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _started.Wait();
        if (_startError is { } error)
        {
            _thread.Join();
            _completed = true;
            ExceptionDispatchInfo.Throw(error);
        }
    }

    /// <summary>The rate the capture stream delivers, and the encoder writes, in frames per second.</summary>
    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>Linear gain applied from the next buffer on.</summary>
    public float Gain
    {
        get => _gain;
        set => _gain = value;
    }

    /// <summary>Frames that have reached the encoder (or, when monitoring, been processed).</summary>
    public long Frames => Interlocked.Read(ref _frames);

    /// <summary>Samples that were at or beyond full scale so far.</summary>
    public long ClippedSamples => Interlocked.Read(ref _clipped);

    /// <summary><see cref="Environment.TickCount64"/> of the latest clipped buffer, or 0 if none.</summary>
    public long LastClipTicks => Interlocked.Read(ref _lastClipTicks);

    public void OnAudio(ICaptureStream stream, ReadOnlySpan<float> interleaved)
    {
        if (interleaved.IsEmpty || _queue.IsAddingCompleted) return;
        var copy = ArrayPool<float>.Shared.Rent(interleaved.Length);
        interleaved.CopyTo(copy);
        try
        {
            _queue.Add((copy, interleaved.Length));
        }
        catch (InvalidOperationException)
        {
            ArrayPool<float>.Shared.Return(copy); // completed between the check and the add
        }
    }

    public void OnStreamEnded(ICaptureStream stream, Exception error) => _onStreamEnded(stream, error);

    private void Run()
    {
        try
        {
            _encoder?.Start();
        }
        catch (Exception e)
        {
            _startError = e;
            try { _encoder?.Abort(); } catch (Exception) { }
            try { _encoder?.Dispose(); } catch (Exception) { }
            _started.Set();
            return;
        }
        _started.Set();

        foreach (var (buffer, length) in _queue.GetConsumingEnumerable())
        {
            if (buffer is null)
            {
                ClearMeters();
                continue;
            }
            try
            {
                if (_failure is not null || _discard) continue;
                var samples = buffer.AsSpan(0, length);
                var clipped = Audio.Gain.Apply(samples, _gain);
                if (clipped > 0)
                {
                    Interlocked.Add(ref _clipped, clipped);
                    Interlocked.Exchange(ref _lastClipTicks, Environment.TickCount64);
                }
                _meter.Add(samples, Channels);
                PushToAnalyzer(samples);
                _encoder?.Encode(samples);
                Interlocked.Add(ref _frames, length / Channels);
            }
            catch (Exception e)
            {
                _failure = e;
                _onEncoderFailed(e);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(buffer);
            }
        }

        // The end of the take, here for the same reason as the start.
        var failure = _captureFailure ?? _failure;
        if (_encoder is null)
        {
            _result = failure;
            return;
        }
        if (_discard)
        {
            try { _encoder.Abort(); } catch (Exception) { }
        }
        else
        {
            _result = Takes.End(_encoder, failure, Frames, _quickly);
        }
        try { _encoder.Dispose(); } catch (Exception) { }
    }

    /// <summary>
    /// Clears the meters, as when capture pauses: a meter frozen at its last level would read as
    /// sound arriving. Queued behind the audio already captured and done on the processing thread,
    /// which owns the analyzer: cleared from here, audio still in the queue would light it again.
    /// </summary>
    public void ResetMeters()
    {
        _ownsMeters = true;
        try
        {
            _queue.Add((null, 0));
        }
        catch (InvalidOperationException)
        {
            // Completing: the meters are cleared once the queue has drained.
        }
    }

    private void ClearMeters()
    {
        _analyzer.Reset();
        _meter.Reset();
    }

    /// <summary>
    /// Feeds the spectrum, which is only a display: if it fails, the take goes on without it rather
    /// than ending as though the file couldn't be written.
    /// </summary>
    private void PushToAnalyzer(ReadOnlySpan<float> samples)
    {
        if (_analyzerFailed) return;
        try
        {
            _analyzer.Push(samples, Channels, SampleRate);
        }
        catch (Exception e)
        {
            _analyzerFailed = true;
            AppLog.Error("The spectrum analyzer failed; capture carries on without it", e);
        }
    }

    /// <summary>
    /// Processes everything still queued, then ends the take (see <see cref="Takes.End"/>): the
    /// file is finalised even after an error, unless nothing was captured at all. Call once, after
    /// the last capture stream has been disposed. Blocks for as long as finalising takes.
    /// </summary>
    /// <param name="captureFailure">Why capture ended, if it ended in an error.</param>
    /// <param name="quickly">Something is waiting (Windows ending the session, the app exiting): see <see cref="IPcmEncoder.FinishQuickly"/>.</param>
    /// <returns>The error to report, or null for a clean finish.</returns>
    public Exception? Complete(Exception? captureFailure, bool quickly = false)
    {
        if (_completed) throw new InvalidOperationException("Already completed.");
        _completed = true;
        _captureFailure = captureFailure;
        _quickly = quickly;
        _queue.CompleteAdding();
        _thread.Join();
        if (_ownsMeters) ClearMeters();
        return _result;
    }

    /// <summary>Discards the take: stops processing and deletes the output.</summary>
    public void Abort()
    {
        if (_completed) return;
        _completed = true;
        _discard = true;
        _queue.CompleteAdding();
        _thread.Join();
        // A take prepared while monitoring and then discarded never had the meters: the
        // monitoring engine is still feeding them.
        if (_ownsMeters) ClearMeters();
    }

    public void Dispose()
    {
        Abort();
        _queue.Dispose();
        _started.Dispose();
    }
}
