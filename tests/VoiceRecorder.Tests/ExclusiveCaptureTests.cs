using System.Buffers.Binary;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.Tests;

/// <summary>Exclusive capture: the device's own samples read, and what the panel says about the rate.</summary>
public class ExclusiveCaptureTests : IDisposable
{
    private static readonly EncoderCatalog Catalog = new([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);

    /// <summary>A USB mic Windows runs at 48 kHz whose hardware also runs at 16 and 32 kHz.</summary>
    private static readonly InputOption Mic = new("{mic}", "USB Mic", InputBus.Usb, 48000, 1, 1, IsDefault: true)
    {
        NativeRates = [16000, 32000, 48000],
    };

    private readonly TestAudio.TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Exclusive_is_stored_by_name()
    {
        Assert.Equal("exclusive", CaptureMode.Exclusive.Id());
        Assert.Equal(CaptureMode.Exclusive, CaptureModes.FromId("exclusive"));
    }

    [Fact]
    public void Sixteen_bit_stereo_is_averaged_down_to_mono()
    {
        var pcm = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(pcm, 16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2), -16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4), 16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(6), 16384);
        var mono = new float[2];
        SampleConvert.FromPcm(pcm, new PcmLayout(2, 16, false), 2, mono, 1);
        Assert.Equal([0f, 0.5f], mono);
    }

    [Fact]
    public void Twenty_four_bit_mono_keeps_its_sign_and_is_repeated_for_stereo()
    {
        byte[] pcm = [0x00, 0x00, 0x80, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x40]; // -8388608, -1, 4194304
        var stereo = new float[6];
        SampleConvert.FromPcm(pcm, new PcmLayout(1, 24, false), 3, stereo, 2);
        Assert.Equal([-1f, -1f, -1f / 8388608, -1f / 8388608, 0.5f, 0.5f], stereo);
    }

    [Fact]
    public void Float_and_32_bit_integers_are_read_as_they_are()
    {
        var pcm = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(pcm, 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(4), -0.75f);
        var two = new float[2];
        SampleConvert.FromPcm(pcm, new PcmLayout(2, 32, true), 1, two, 2);
        Assert.Equal([0.25f, -0.75f], two);

        BinaryPrimitives.WriteInt32LittleEndian(pcm, int.MinValue / 2);
        var one = new float[1];
        SampleConvert.FromPcm(pcm.AsSpan(0, 4), new PcmLayout(1, 32, false), 1, one, 1);
        Assert.Equal(-0.5f, one[0]);
    }

    /// <summary>
    /// 24 valid bits in a 32-bit container (most USB audio interfaces) is offered as integer PCM:
    /// NAudio's own constructor would have made any 32-bit extensible format float.
    /// </summary>
    [Fact]
    public void Thirty_two_bit_integers_are_offered_with_24_and_32_valid_bits()
    {
        var formats = WasapiBackend.Formats(48000, new PcmLayout(2, 32, false)).ToList();
        var extensible = formats.Where(f => f.Encoding == NAudio.Wave.WaveFormatEncoding.Extensible).ToList();
        Assert.Equal(2, extensible.Count);
        foreach (var (format, valid) in extensible.Zip(new[] { 32, 24 }))
        {
            using var bytes = new MemoryStream();
            format.Serialize(new BinaryWriter(bytes));
            var b = bytes.ToArray()[4..]; // NAudio writes the format's length first
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(14))); // container
            Assert.Equal(valid, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(18))); // valid bits
            Assert.Equal(new Guid("00000001-0000-0010-8000-00aa00389b71"), new Guid(b.AsSpan(24, 16))); // integer PCM
            Assert.Equal(48000 * 2 * 4, format.AverageBytesPerSecond);
        }
    }

    [Fact]
    public void A_rate_the_hardware_runs_at_is_captured_as_it_is_only_when_exclusive()
    {
        Assert.True(InputDevices.CapturedNatively(Mic, 32000, CaptureMode.Exclusive));
        Assert.False(InputDevices.CapturedNatively(Mic, 32000, CaptureMode.Standard));
        Assert.False(InputDevices.CapturedNatively(Mic, 44100, CaptureMode.Exclusive)); // not the hardware's
        Assert.False(InputDevices.CapturedNatively(Mic with { NativeRates = [] }, 32000, CaptureMode.Exclusive)); // unknown

        // Shared, 44.1 kHz on a 48 kHz device is a resample for nothing, and 32 kHz a stated resample.
        Assert.NotNull(InputDevices.RateAdviceFor(Mic, 44100, [44100, 48000]));
        Assert.Equal(48000, InputDevices.DownsampleFrom(Mic, 32000));
        // Exclusive at a native rate: nothing is converted, so nothing to say.
        Assert.Null(InputDevices.DownsampleFrom(Mic, 32000, native: true));
        Assert.Null(InputDevices.RateAdviceFor(Mic, 16000, [16000, 48000], native: true));
    }

    private SetupViewModel Panel(CaptureMode mode, int rate, Func<CaptureMode?>? takeMode = null)
    {
        var settings = new AppSettings
        {
            SaveDirectory = _dir.Path,
            DefaultFormatId = "wav",
            DefaultSampleRate = rate,
            Channels = 1,
            CaptureMode = mode,
        };
        return new SetupViewModel(settings, Catalog, () => [Mic], () => InputSelection.Automatic, takeMode: takeMode);
    }

    [Fact]
    public void The_panel_says_a_native_rate_is_captured_straight_from_the_hardware()
    {
        var exclusive = Panel(CaptureMode.Exclusive, 32000);
        Assert.Contains("straight from USB Mic's hardware at 32 kHz", exclusive.RateNote);
        Assert.Null(exclusive.RateWarning);

        var shared = Panel(CaptureMode.Standard, 32000);
        Assert.Contains("resampled down", shared.RateNote);
    }

    /// <summary>During a take the window says how it is really being captured; the panel doesn't repeat a guess.</summary>
    [Fact]
    public void During_a_take_the_panel_leaves_the_fallback_to_the_window()
    {
        var panel = Panel(CaptureMode.Exclusive, 44100);
        // Its background queries (free space, the name's suffix) raise theirs from pool threads here.
        var raised = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        panel.PropertyChanged += (_, e) => raised.Enqueue(e.PropertyName);
        panel.Lock("Take.wav");
        Assert.Contains(nameof(SetupViewModel.RateNote), raised);
        Assert.DoesNotContain("will be shared", panel.RateNote ?? "");
    }

    /// <summary>During a take, the panel describes how it is really captured: Exclusive refused means shared.</summary>
    [Fact]
    public void During_a_take_the_panel_follows_how_it_is_really_captured()
    {
        CaptureMode? capturing = CaptureMode.Standard; // Exclusive was asked for and refused (in use)
        var panel = Panel(CaptureMode.Exclusive, 32000, () => capturing);
        panel.Lock("Take.wav");
        Assert.Contains("resampled down", panel.RateNote);

        capturing = CaptureMode.Exclusive;
        Assert.Contains("straight from", panel.RateNote);
    }

    [Fact]
    public void The_panel_says_a_rate_the_hardware_lacks_will_be_shared()
    {
        var panel = Panel(CaptureMode.Exclusive, 44100);
        Assert.Contains("doesn't run at 44.1 kHz, so this recording will be shared", panel.RateNote);
        Assert.NotNull(panel.RateWarning); // and shared, 44.1 kHz from 48 kHz is still a resample for nothing
    }
}
