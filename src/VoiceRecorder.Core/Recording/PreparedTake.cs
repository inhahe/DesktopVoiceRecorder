using VoiceRecorder.Formats;

namespace VoiceRecorder.Recording;

/// <summary>
/// A take made ready off the owning thread (see <see cref="Recorder.PrepareTake"/>): its engine
/// built and its encoder started, waiting for <see cref="Recorder.StartRecording(PreparedTake)"/>.
/// </summary>
/// <remarks>
/// Started, it belongs to the recorder. One that is never started must be disposed: that aborts
/// its encoder and removes the file reserved for it, which touches the drive, so do it off the UI
/// thread where that matters.
/// </remarks>
public sealed class PreparedTake : IDisposable
{
    private CaptureEngine? _engine;

    internal PreparedTake(AudioFormatSpec spec, string path, CaptureEngine engine)
    {
        Spec = spec;
        Path = path;
        _engine = engine;
    }

    public AudioFormatSpec Spec { get; }

    /// <summary>The take's file, reserved and opened by its encoder.</summary>
    public string Path { get; }

    /// <summary>Hands the engine over to the recorder starting the take; once only.</summary>
    internal CaptureEngine Claim()
    {
        var engine = _engine ?? throw new InvalidOperationException("This take was already started or discarded.");
        _engine = null;
        return engine;
    }

    /// <summary>Discards the take if it was never started: the encoder aborted, the reserved file removed.</summary>
    public void Dispose()
    {
        if (_engine is not { } engine) return;
        _engine = null;
        engine.Dispose();
        Recorder.DeleteIfEmpty(Path);
    }
}
