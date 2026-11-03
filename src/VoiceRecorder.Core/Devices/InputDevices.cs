using VoiceRecorder.Capture;

namespace VoiceRecorder.Devices;

/// <summary>How a capture device is attached, for labelling and for the device list's detail line.</summary>
public enum InputBus
{
    Unknown,
    BuiltIn,
    Usb,
    Bluetooth,
    Virtual,
}

/// <summary>One attached capture device, as the rest of the app sees it.</summary>
/// <param name="Id">The Windows endpoint ID: stable while the device stays on the same port.</param>
/// <param name="Name">The endpoint's friendly name, e.g. "Microphone (USB Audio CODEC)".</param>
/// <param name="Bus">How it's attached.</param>
/// <param name="MixRate">
/// The rate Windows runs the device at in shared mode (its "Default Format" in Sound settings), or 0
/// when unknown. Every shared-mode recording is captured at this rate and converted from it.
/// </param>
/// <param name="MixChannels">
/// The channel count Windows runs the device at, or 0 when unknown. Windows often upmixes: a mono
/// webcam mic can run as stereo here, so <see cref="NativeChannels"/> is the one to believe.
/// </param>
/// <param name="NativeChannels">
/// The most channels the hardware itself delivers (probed in exclusive mode), or 0 when unknown.
/// </param>
/// <param name="RawSupported">Whether the driver offers a raw (unprocessed) capture mode.</param>
/// <param name="IsDefault">Whether this is Windows' default recording device.</param>
public sealed record InputOption(
    string Id,
    string Name,
    InputBus Bus = InputBus.Unknown,
    int MixRate = 0,
    int MixChannels = 0,
    int NativeChannels = 0,
    bool RawSupported = false,
    bool IsDefault = false)
{
    /// <summary>
    /// Rates the hardware itself accepts (probed in exclusive mode, never opened). Empty means
    /// unknown, not "none": the probe can be refused by policy or by the driver.
    /// </summary>
    public IReadOnlyList<int> NativeRates { get; init; } = [];

    /// <summary>"USB · 48 kHz · 2 ch": the secondary line in device lists.</summary>
    public string Detail
    {
        get
        {
            var parts = new List<string>();
            var bus = InputDevices.BusLabel(Bus);
            if (bus.Length > 0) parts.Add(bus);
            if (MixRate > 0) parts.Add(Formats.AudioFormatSpec.HzLabel(MixRate));
            var channels = NativeChannels > 0 ? NativeChannels : MixChannels;
            if (channels > 0) parts.Add(channels == 1 ? "mono" : channels == 2 ? "stereo" : $"{channels} ch");
            if (IsDefault) parts.Add("Windows default");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Which input the user chose: a specific device, or <see cref="Automatic"/> (Windows' default
/// recording device, whichever that is at the time).
/// </summary>
/// <param name="Id">Endpoint ID of the chosen device; empty for Automatic.</param>
/// <param name="Name">
/// Its friendly name when chosen, kept so a device that isn't attached can still be named, and so a
/// device that comes back on another USB port (and so with another ID) is still recognised.
/// </param>
public readonly record struct InputSelection(string Id, string Name)
{
    public static InputSelection Automatic => new("", "");

    public bool IsAutomatic => string.IsNullOrEmpty(Id);

    public static InputSelection Of(InputOption option) => new(option.Id, option.Name);
}

/// <summary>
/// The rules for choosing, matching and losing a capture device. All of it is pure, so it is covered
/// by unit tests; <c>WasapiBackend</c> supplies the live device list.
/// </summary>
/// <remarks>
/// Unlike Android, Windows never re-routes a stream opened on a specific device: when that device
/// goes, the stream simply dies. So a missing input can't silently become another mic, but the
/// recorder still has to decide what happens next, and the answer is the same as on the phone:
/// a chosen input that isn't there pauses the recording and asks; it never falls back to another
/// mic by itself. Automatic is the exception by definition: it follows the default device.
/// </remarks>
public static class InputDevices
{
    public const string AutomaticLabel = "Automatic (Windows default)";
    public const string DisconnectedSuffix = " (not connected)";

    /// <summary>
    /// The attached device a selection refers to: the exact endpoint, else one with the same name
    /// (the same device plugged into another USB port gets a new endpoint ID). Never a different
    /// device: when nothing matches, the answer is null and nothing stands in for it.
    /// </summary>
    public static InputOption? Match(IReadOnlyList<InputOption> options, InputSelection selection)
    {
        if (selection.IsAutomatic) return null;
        return options.FirstOrDefault(o => o.Id == selection.Id)
            ?? options.FirstOrDefault(o => string.Equals(o.Name, selection.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The device a recording with this selection captures from right now: the matched device, or
    /// for Automatic the Windows default (any attached device if none is marked default). Null when
    /// there is nothing to record from.
    /// </summary>
    public static InputOption? Effective(IReadOnlyList<InputOption> options, InputSelection selection) =>
        selection.IsAutomatic
            ? options.FirstOrDefault(o => o.IsDefault) ?? options.FirstOrDefault()
            : Match(options, selection);

    /// <summary>
    /// True when nothing may record: a chosen device that isn't attached, or no capture device at
    /// all. Recording then waits for the user (or the device) rather than picking another mic.
    /// </summary>
    public static bool IsUnavailable(IReadOnlyList<InputOption> options, InputSelection selection) =>
        Effective(options, selection) is null;

    /// <summary>What a recording does when its input is checked again; see <see cref="StepFor"/>.</summary>
    public enum Step
    {
        Keep,
        Pause,
        Resume,
    }

    /// <summary>
    /// What a recording does after the attached devices or the selection change.
    /// <list type="bullet">
    /// <item>Input gone while capturing: <see cref="Step.Pause"/>. A gap in the file beats a stretch from a mic nobody chose.</item>
    /// <item>Input gone while already paused: <see cref="Step.Keep"/>. Nothing is being captured.</item>
    /// <item>Input present, and the pause was for its absence: <see cref="Step.Resume"/>.</item>
    /// <item>Input present otherwise: <see cref="Step.Keep"/>. A pause the user made is theirs to end.</item>
    /// </list>
    /// </summary>
    public static Step StepFor(bool available, bool paused, bool pausedForInput) =>
        !available ? (paused ? Step.Keep : Step.Pause)
        : pausedForInput ? Step.Resume
        : Step.Keep;

    /// <summary>The name to show for a selection whether or not it is attached.</summary>
    public static string DisplayName(InputSelection selection) =>
        selection.IsAutomatic ? AutomaticLabel
        : string.IsNullOrWhiteSpace(selection.Name) ? "The chosen microphone"
        : selection.Name;

    public static string BusLabel(InputBus bus) => bus switch
    {
        InputBus.BuiltIn => "Built-in",
        InputBus.Usb => "USB",
        InputBus.Bluetooth => "Bluetooth",
        InputBus.Virtual => "Virtual",
        _ => "",
    };

    /// <summary>
    /// Maps the device's PnP enumerator (PKEY_Device_EnumeratorName: "USB", "HDAUDIO", "BTHENUM",
    /// "SWD", …) to a bus.
    /// </summary>
    public static InputBus BusFromEnumerator(string? enumerator) => (enumerator ?? "").ToUpperInvariant() switch
    {
        "USB" => InputBus.Usb,
        "HDAUDIO" or "INTELAUDIO" or "ACPI" or "PCI" => InputBus.BuiltIn,
        "BTHENUM" or "BTHHFENUM" or "BTHLEDEVICE" or "BTHLE" => InputBus.Bluetooth,
        "SWD" or "ROOT" => InputBus.Virtual,
        _ => InputBus.Unknown,
    };

    // --- sample-rate advice ---------------------------------------------------

    /// <summary>
    /// A recording rate is "close below" the device's own when it is at least this fraction of it:
    /// 44.1 kHz on a 48 kHz device (0.92), 88.2 on 96. Such a rate costs a resample for little
    /// saving, so it is warned about rather than noted. Below this (16 kHz on 48), a lower rate is
    /// the ordinary deliberate size trade.
    /// </summary>
    public const double CloseBelowFraction = 0.75;

    /// <summary>
    /// Why the requested rate deserves a warning, and the fix: record at <see cref="Suggested"/>
    /// instead (null when the format can't encode the device's rate, leaving only the warning).
    /// <see cref="HardwareSupportsRequested"/> is true when the device's own hardware could run at
    /// the requested rate if Windows were set to it, which the warning then mentions.
    /// </summary>
    public sealed record RateAdvice(int DeviceRate, int? Suggested, bool HardwareSupportsRequested);

    /// <summary>
    /// The red, fixable warning: the requested rate is above the rate Windows runs the device at
    /// (upsampling: a bigger file with no more in it), or just below it (a resample for almost no
    /// saving, typically the 44.1 kHz default on a 48 kHz USB mic). Null when the rate is the
    /// device's own, when the device's rate is unknown, or when <see cref="DownsampleFrom"/> applies.
    /// </summary>
    /// <param name="option">The device the recording will use (see <see cref="Effective"/>).</param>
    /// <param name="requested">The rate the recording asks for.</param>
    /// <param name="offered">Rates the chosen format can encode, so the fix is always selectable.</param>
    /// <param name="native">The rate will be captured from the hardware as it is (<see cref="CapturedNatively"/>): nothing is converted, so nothing is warned about.</param>
    public static RateAdvice? RateAdviceFor(InputOption? option, int requested, IReadOnlyList<int> offered, bool native = false)
    {
        if (native || option is null || option.MixRate <= 0 || requested == option.MixRate) return null;
        if (requested < option.MixRate && requested < option.MixRate * CloseBelowFraction) return null;
        int? suggested = offered.Contains(option.MixRate) ? option.MixRate : null;
        var hardware = requested > option.MixRate && option.NativeRates.Contains(requested);
        return new RateAdvice(option.MixRate, suggested, hardware);
    }

    /// <summary>
    /// Whether a recording at <paramref name="requested"/> Hz in <paramref name="mode"/> will be
    /// captured from the hardware at that rate, with no conversion: Exclusive on a device whose
    /// hardware runs at the rate (as probed; an unprobed device's rates are unknown, so false).
    /// </summary>
    public static bool CapturedNatively(InputOption? option, int requested, CaptureMode mode) =>
        mode == CaptureMode.Exclusive && option is not null && option.NativeRates.Contains(requested);

    /// <summary>
    /// True when a stereo recording is asked of a microphone whose hardware is mono: the file
    /// would hold the same signal twice, at twice the size. False when either side is unknown.
    /// </summary>
    public static bool StereoFromMono(InputOption? option, int requestedChannels) =>
        requestedChannels >= 2 && option is { NativeChannels: 1 };

    /// <summary>
    /// The quiet note: the rate the recording will be resampled down from, when the requested rate
    /// is well below the device's own (a deliberate size/quality trade, so stated, not warned
    /// about). Null otherwise. Mutually exclusive with <see cref="RateAdviceFor"/> by construction:
    /// this answers exactly the "well below" case that one returns null for.
    /// </summary>
    public static int? DownsampleFrom(InputOption? option, int requested, bool native = false)
    {
        if (native || option is null || option.MixRate <= 0) return null;
        return requested < option.MixRate * CloseBelowFraction ? option.MixRate : null;
    }
}

/// <summary>
/// A recording was asked to start, or resume, while its chosen input isn't attached. Thrown rather
/// than recording from another device in its place.
/// </summary>
public sealed class InputUnavailableException(InputSelection selection)
    : InvalidOperationException($"{InputDevices.DisplayName(selection)} isn't connected.")
{
    public InputSelection Selection { get; } = selection;
}
