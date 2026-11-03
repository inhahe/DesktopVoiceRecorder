using VoiceRecorder.Devices;

namespace VoiceRecorder.Tests;

public class InputDevicesTests
{
    private static readonly InputOption Webcam = new("{webcam}", "Microphone (Logi C615 HD WebCam)", InputBus.Usb, 48000, 2, 1, true, IsDefault: true)
    {
        NativeRates = [16000, 24000, 32000, 48000],
    };

    private static readonly InputOption Interface = new("{usb-port-1}", "Microphone (USB Audio CODEC)", InputBus.Usb, 48000, 2, 2)
    {
        NativeRates = [44100, 48000, 96000],
    };

    private static readonly InputOption Unknown = new("{bt}", "Headset (Bluetooth)", InputBus.Bluetooth);

    private static readonly IReadOnlyList<InputOption> Both = [Webcam, Interface];

    // --- matching -------------------------------------------------------------------

    [Fact]
    public void Match_prefers_the_exact_endpoint()
        => Assert.Same(Interface, InputDevices.Match(Both, InputSelection.Of(Interface)));

    [Fact]
    public void Match_finds_the_same_device_on_another_port_by_name()
    {
        var moved = Interface with { Id = "{usb-port-2}" };
        Assert.Same(moved, InputDevices.Match([Webcam, moved], InputSelection.Of(Interface)));
    }

    [Fact]
    public void Match_never_substitutes_a_different_device()
        => Assert.Null(InputDevices.Match([Webcam], InputSelection.Of(Interface)));

    [Fact]
    public void Automatic_follows_the_windows_default()
    {
        Assert.Same(Webcam, InputDevices.Effective(Both, InputSelection.Automatic));
        var defaultIsInterface = new[] { Webcam with { IsDefault = false }, Interface with { IsDefault = true } };
        Assert.Equal(Interface.Id, InputDevices.Effective(defaultIsInterface, InputSelection.Automatic)!.Id);
    }

    [Fact]
    public void Automatic_takes_any_device_when_none_is_marked_default()
        => Assert.Same(Interface, InputDevices.Effective([Interface], InputSelection.Automatic));

    [Fact]
    public void A_chosen_missing_input_is_unavailable_and_automatic_only_without_any_device()
    {
        Assert.True(InputDevices.IsUnavailable([Webcam], InputSelection.Of(Interface)));
        Assert.False(InputDevices.IsUnavailable([Webcam], InputSelection.Automatic));
        Assert.True(InputDevices.IsUnavailable([], InputSelection.Automatic));
    }

    // --- the pause / resume table ---------------------------------------------------------

    [Theory]
    [InlineData(false, false, false, InputDevices.Step.Pause)]  // capturing, input gone
    [InlineData(false, true, false, InputDevices.Step.Keep)]    // paused by the user, input gone
    [InlineData(false, true, true, InputDevices.Step.Keep)]     // paused for the input, still gone
    [InlineData(true, true, true, InputDevices.Step.Resume)]    // paused for the input, back
    [InlineData(true, true, false, InputDevices.Step.Keep)]     // paused by the user: a reconnect never ends it
    [InlineData(true, false, false, InputDevices.Step.Keep)]    // capturing, still there
    public void Step_for(bool available, bool paused, bool pausedForInput, InputDevices.Step expected)
        => Assert.Equal(expected, InputDevices.StepFor(available, paused, pausedForInput));

    // --- labels -----------------------------------------------------------------------

    [Fact]
    public void Detail_uses_the_hardware_channel_count()
    {
        Assert.Equal("USB · 48 kHz · mono · Windows default", Webcam.Detail);
        Assert.Equal("Bluetooth", Unknown.Detail);
    }

    [Theory]
    [InlineData("USB", InputBus.Usb)]
    [InlineData("HDAUDIO", InputBus.BuiltIn)]
    [InlineData("BTHENUM", InputBus.Bluetooth)]
    [InlineData("SWD", InputBus.Virtual)]
    [InlineData(null, InputBus.Unknown)]
    public void Bus_from_enumerator(string? enumerator, InputBus bus) => Assert.Equal(bus, InputDevices.BusFromEnumerator(enumerator));

    // --- rate advice ------------------------------------------------------------------

    private static readonly IReadOnlyList<int> WavRates = Formats.FormatCapabilities.Wav().SampleRates(1);

    [Fact]
    public void No_advice_at_the_devices_own_rate_or_when_its_rate_is_unknown()
    {
        Assert.Null(InputDevices.RateAdviceFor(Webcam, 48000, WavRates));
        Assert.Null(InputDevices.DownsampleFrom(Webcam, 48000));
        Assert.Null(InputDevices.RateAdviceFor(Unknown, 96000, WavRates));
        Assert.Null(InputDevices.DownsampleFrom(Unknown, 8000));
        Assert.Null(InputDevices.RateAdviceFor(null, 96000, WavRates));
    }

    [Fact]
    public void Upsampling_warns_with_the_fix()
    {
        var advice = InputDevices.RateAdviceFor(Webcam, 96000, WavRates);
        Assert.Equal(new InputDevices.RateAdvice(48000, 48000, false), advice);
    }

    [Fact]
    public void Upsampling_mentions_hardware_that_could_do_it_natively()
        => Assert.True(InputDevices.RateAdviceFor(Interface, 96000, WavRates)!.HardwareSupportsRequested);

    [Fact]
    public void Just_below_the_devices_rate_warns_rather_than_notes()
    {
        // The Android app's motivating case: the 44.1 kHz default on a 48 kHz USB mic.
        Assert.Equal(48000, InputDevices.RateAdviceFor(Webcam, 44100, WavRates)!.Suggested);
        Assert.Null(InputDevices.DownsampleFrom(Webcam, 44100));
    }

    [Fact]
    public void Well_below_the_devices_rate_is_a_quiet_note()
    {
        Assert.Null(InputDevices.RateAdviceFor(Webcam, 16000, WavRates));
        Assert.Equal(48000, InputDevices.DownsampleFrom(Webcam, 16000));
    }

    [Fact]
    public void The_fix_is_only_offered_when_the_format_can_encode_it()
    {
        var at96 = Webcam with { MixRate = 96000 };
        var opusRates = Formats.FormatCapabilities.Opus().SampleRates(1);
        var advice = InputDevices.RateAdviceFor(at96, 88200, opusRates); // just below: warn
        Assert.NotNull(advice);
        Assert.Null(advice.Suggested); // Opus can't do 96 kHz
    }

    [Fact]
    public void Warning_and_note_never_both_apply()
    {
        foreach (var device in new[] { Webcam, Interface, Webcam with { MixRate = 44100 }, Webcam with { MixRate = 96000 } })
            foreach (var rate in Formats.AudioFormatSpec.SampleRateCandidates)
            {
                var warn = InputDevices.RateAdviceFor(device, rate, WavRates) is not null;
                var note = InputDevices.DownsampleFrom(device, rate) is not null;
                Assert.False(warn && note, $"{device.MixRate} at {rate}");
                Assert.Equal(rate != device.MixRate, warn || note);
            }
    }

    [Fact]
    public void Stereo_from_a_mono_microphone_is_flagged()
    {
        Assert.True(InputDevices.StereoFromMono(Webcam, 2));
        Assert.False(InputDevices.StereoFromMono(Webcam, 1));
        Assert.False(InputDevices.StereoFromMono(Interface, 2));
        Assert.False(InputDevices.StereoFromMono(Unknown, 2));
    }
}

public class CaptureErrorTests
{
    [Theory]
    [InlineData(unchecked((int)0x88890004))] // AUDCLNT_E_DEVICE_INVALIDATED
    [InlineData(unchecked((int)0x8889000F))] // AUDCLNT_E_ENDPOINT_CREATE_FAILED: unplugged during Initialize
    [InlineData(unchecked((int)0x80070490))] // E_NOTFOUND
    public void Device_gone_errors_are_a_lost_device(int hresult)
    {
        var e = Capture.WasapiCaptureStream.Translate(new System.Runtime.InteropServices.COMException("x", hresult), "Mic");
        Assert.IsType<Capture.CaptureDeviceLostException>(e);
    }

    [Fact]
    public void Access_denied_is_the_privacy_block()
        => Assert.IsType<Capture.MicrophoneAccessDeniedException>(
            Capture.WasapiCaptureStream.Translate(new System.Runtime.InteropServices.COMException("x", unchecked((int)0x80070005)), "Mic"));
}
