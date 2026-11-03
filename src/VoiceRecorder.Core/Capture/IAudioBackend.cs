using VoiceRecorder.Devices;

namespace VoiceRecorder.Capture;

/// <summary>
/// The platform's capture devices, as the recorder needs them. <see cref="WasapiBackend"/> is the
/// real one; tests substitute a fake to drive unplugs, replugs and stream failures on cue.
/// </summary>
public interface IAudioBackend : IDisposable
{
    /// <summary>The attached capture devices as of the last refresh. Cheap: no device is queried.</summary>
    IReadOnlyList<InputOption> Inputs { get; }

    /// <summary>
    /// Raised after <see cref="Inputs"/> has changed: a device added, removed, enabled, disabled or
    /// reconfigured, or the default changed. Raised on an arbitrary thread.
    /// </summary>
    event Action? InputsChanged;

    /// <summary>
    /// Opens a capture stream on device <paramref name="deviceId"/>, delivering audio at exactly
    /// <paramref name="sampleRate"/> and <paramref name="channels"/>: shared, with Windows converting
    /// from the device's own format, or, for <see cref="CaptureMode.Exclusive"/>, the device's alone
    /// at that rate where its hardware runs at it (shared otherwise, the stream saying why). Delivery
    /// starts at once, on a thread of the stream's own.
    /// </summary>
    /// <exception cref="MicrophoneAccessDeniedException">Windows' privacy settings block the microphone.</exception>
    /// <exception cref="CaptureDeviceLostException">The device is gone, or went while opening.</exception>
    ICaptureStream Open(string deviceId, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink);
}

/// <summary>Receives a capture stream's audio and its end. Called on the stream's thread.</summary>
public interface ICaptureSink
{
    /// <summary>One buffer of interleaved float samples, valid only for the duration of the call.</summary>
    void OnAudio(ICaptureStream stream, ReadOnlySpan<float> interleaved);

    /// <summary>
    /// The stream stopped by itself. <paramref name="error"/> is a <see cref="CaptureDeviceLostException"/>
    /// when the device went away (or was reconfigured) rather than failed.
    /// </summary>
    void OnStreamEnded(ICaptureStream stream, Exception error);
}

/// <summary>One open capture stream on one device.</summary>
public interface ICaptureStream : IDisposable
{
    string DeviceId { get; }

    string DeviceName { get; }

    /// <summary>
    /// The processing the stream actually got: Raw falls back to Standard where unsupported, and
    /// Exclusive where it can't be had (see <see cref="ModeNote"/>).
    /// </summary>
    CaptureMode EffectiveMode { get; }

    /// <summary>Why Exclusive was asked for and not had (the rate, the device in use, a policy), or null.</summary>
    string? ModeNote { get; }
}

/// <summary>Windows' microphone privacy setting denies this app access.</summary>
public sealed class MicrophoneAccessDeniedException()
    : UnauthorizedAccessException("Windows is blocking microphone access for desktop apps. Turn it on in Settings › Privacy & security › Microphone.");

/// <summary>The capture device disappeared, was disabled, or was reconfigured under the stream.</summary>
public sealed class CaptureDeviceLostException(string message, Exception? inner = null) : IOException(message, inner);
