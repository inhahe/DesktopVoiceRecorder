using VoiceRecorder.Formats;

namespace VoiceRecorder.Encoders;

/// <summary>
/// A sink that takes interleaved float samples and writes one file in some container and codec.
/// All calls come from one thread (the recording's processing thread).
/// </summary>
public interface IPcmEncoder : IDisposable
{
    /// <summary>The file being written.</summary>
    string Path { get; }

    /// <summary>Opens the file and the codec. Throws on failure.</summary>
    void Start();

    /// <summary>
    /// Encodes one buffer of interleaved samples in [-1, 1] (whole frames at the spec's rate and
    /// channel count).
    /// </summary>
    void Encode(ReadOnlySpan<float> interleaved);

    /// <summary>Flushes and finalises the file. A second call does nothing.</summary>
    void Finish();

    /// <summary>
    /// As <see cref="Finish"/>, leaving the file complete as soon as it can be: for when Windows or
    /// the app is ending and waits for it. A format with work it can leave undone (an M4A's rewrite
    /// as a plain MP4) skips it.
    /// </summary>
    void FinishQuickly() => Finish();

    /// <summary>Best-effort stop that deletes the output. Only for a take with nothing in it; see <see cref="Takes.End"/>.</summary>
    void Abort();
}

/// <summary>Creates the encoder for a spec.</summary>
public delegate IPcmEncoder EncoderFactory(AudioFormatSpec spec, string path);

public static class Takes
{
    /// <summary>
    /// Ends a take on <paramref name="encoder"/>. Whatever was captured is finalised even when
    /// capture broke partway, so an error costs the rest of the recording rather than all of it.
    /// A take that captured nothing is discarded, error or not: there is nothing in it to keep, and
    /// Media Foundation refuses to finalise a file with no samples, which would leave a broken one.
    /// </summary>
    /// <returns>
    /// The error to report: the capture <paramref name="failure"/> if there was one, otherwise any
    /// failure to finalise. A failure to finalise never deletes the file: a part-written file can
    /// still be repaired, and a deleted one can't.
    /// </returns>
    /// <param name="quickly">Finish with <see cref="IPcmEncoder.FinishQuickly"/>: something is waiting for it.</param>
    public static Exception? End(IPcmEncoder encoder, Exception? failure, long capturedFrames, bool quickly = false)
    {
        try
        {
            if (capturedFrames == 0) encoder.Abort();
            else if (quickly) encoder.FinishQuickly();
            else encoder.Finish();
        }
        catch (Exception e)
        {
            return failure ?? e;
        }
        return failure;
    }

    /// <summary>The encoder this app uses for each format.</summary>
    public static IPcmEncoder Create(AudioFormatSpec spec, string path) => spec.Format switch
    {
        AudioFormat.Wav => new WavEncoder(spec, path),
        AudioFormat.Opus => new OggOpusEncoder(spec, path),
        AudioFormat.M4a or AudioFormat.Wma => new MediaFoundationEncoder(spec, path),
        _ => throw new ArgumentOutOfRangeException(nameof(spec)),
    };
}
