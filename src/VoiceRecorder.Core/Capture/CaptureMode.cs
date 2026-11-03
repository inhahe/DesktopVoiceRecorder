namespace VoiceRecorder.Capture;

/// <summary>
/// How much of Windows' and the driver's signal processing the captured audio goes through.
/// </summary>
/// <remarks>
/// It is a property of the capture stream, fixed when the stream is initialised, so like the
/// Android app's audio source it is a default in Settings rather than a per-recording control, and
/// it takes effect from the next recording.
/// </remarks>
public enum CaptureMode
{
    /// <summary>The device's default processing: whatever its driver applies to ordinary capture.</summary>
    Standard,

    /// <summary>
    /// The communications category: echo cancellation, noise suppression and level control where
    /// the driver or Windows provides them (Windows 11's Voice Clarity, for one).
    /// </summary>
    Voice,

    /// <summary>
    /// A raw stream that bypasses the effects Windows and the driver add. Only honoured where the
    /// device declares raw support; elsewhere Standard is used, and the UI says so.
    /// </summary>
    Raw,

    /// <summary>
    /// The device opened for this app alone (WASAPI exclusive mode), at the recording's own rate
    /// when the hardware runs at it: no conversion from Windows' shared format and none of Windows'
    /// processing. Other apps can't use the device meanwhile. Where it can't be had (a rate the
    /// hardware doesn't run at, the device in use, exclusive use not allowed), Standard is used,
    /// and the UI says why.
    /// </summary>
    Exclusive,
}

public static class CaptureModes
{
    public static string Id(this CaptureMode mode) => mode switch
    {
        CaptureMode.Standard => "standard",
        CaptureMode.Voice => "voice",
        CaptureMode.Raw => "raw",
        CaptureMode.Exclusive => "exclusive",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static CaptureMode FromId(string? id) => id switch
    {
        "voice" => CaptureMode.Voice,
        "raw" => CaptureMode.Raw,
        "exclusive" => CaptureMode.Exclusive,
        _ => CaptureMode.Standard,
    };

    public static string DisplayName(this CaptureMode mode) => mode switch
    {
        CaptureMode.Standard => "Standard",
        CaptureMode.Voice => "Voice processing",
        CaptureMode.Raw => "Raw / unprocessed",
        CaptureMode.Exclusive => "Exclusive, at the hardware's own rate",
        _ => mode.ToString(),
    };

    public static string Description(this CaptureMode mode) => mode switch
    {
        CaptureMode.Standard => "Whatever processing your microphone's driver normally applies. Right for most microphones.",
        CaptureMode.Voice => "Echo cancellation, noise suppression and level control, where your driver or Windows provides them. Best for speech into a laptop or webcam mic.",
        CaptureMode.Raw => "Bypasses the effects Windows and the driver add. Best for a USB or line-level microphone that is already clean.",
        CaptureMode.Exclusive => "Takes the microphone for this app alone and records at the recording's rate straight from the hardware, when it runs at that rate, without Windows converting or processing anything, its microphone level included (use the gain here). Other apps can't use the microphone while you record or monitor; if one already is (a call, say), the recording is shared instead, so the call isn't cut off.",
        _ => "",
    };

    /// <summary>
    /// The mode a stream on a device asks for: Raw falls back to Standard on a device that doesn't
    /// declare raw support, rather than pretending the request was honoured. Whether Exclusive can
    /// be had is only known when the stream opens.
    /// </summary>
    public static CaptureMode Effective(CaptureMode requested, bool rawSupported) =>
        requested == CaptureMode.Raw && !rawSupported ? CaptureMode.Standard : requested;
}
