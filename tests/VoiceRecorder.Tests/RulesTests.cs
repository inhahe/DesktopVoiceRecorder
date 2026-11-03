using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.Tests;

public class FormatSpecTests
{
    [Theory]
    [InlineData(48000, "48 kHz")]
    [InlineData(44100, "44.1 kHz")]
    [InlineData(22050, "22.05 kHz")]
    [InlineData(11025, "11.025 kHz")]
    [InlineData(8000, "8 kHz")]
    public void Hz_labels(int hz, string label) => Assert.Equal(label, AudioFormatSpec.HzLabel(hz));

    [Fact]
    public void Snap_prefers_exact_then_nearest_and_leaves_alone_when_empty()
    {
        Assert.Equal(44100, AudioFormatSpec.Snap(44100, [16000, 44100, 48000]));
        Assert.Equal(48000, AudioFormatSpec.Snap(96000, [16000, 24000, 48000]));
        Assert.Equal(16000, AudioFormatSpec.Snap(11025, [16000, 24000]));
        Assert.Equal(12345, AudioFormatSpec.Snap(12345, []));
    }

    [Fact]
    public void Bytes_per_second()
    {
        Assert.Equal(96000, new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 0, 16).BytesPerSecond());
        Assert.Equal(288000, new AudioFormatSpec(AudioFormat.Wav, 48000, 2, 0, 24).BytesPerSecond());
        Assert.Equal(16000, new AudioFormatSpec(AudioFormat.M4a, 44100, 2, 128).BytesPerSecond());
    }

    [Fact]
    public void Format_ids_round_trip_and_unknown_is_null()
    {
        foreach (var f in AudioFormats.All) Assert.Equal(f, AudioFormats.FromId(f.Id()));
        Assert.Null(AudioFormats.FromId("flac"));
    }
}

public class CapabilitiesTests
{
    private static readonly FormatCapabilities Wma = new(AudioFormat.Wma,
    [
        new(44100, 2, 128), new(44100, 2, 96), new(44100, 1, 48), new(48000, 2, 192), new(16000, 1, 16),
    ]);

    [Fact]
    public void Opus_offers_only_its_own_rates()
    {
        var opus = FormatCapabilities.Opus();
        Assert.Equal([8000, 12000, 16000, 24000, 48000], opus.SampleRates(1));
        Assert.DoesNotContain(44100, opus.SampleRates(2));
    }

    [Fact]
    public void Wav_offers_every_candidate_rate()
    {
        Assert.Equal(AudioFormatSpec.SampleRateCandidates, FormatCapabilities.Wav().SampleRates(2));
        Assert.Equal([0], FormatCapabilities.Wav().Bitrates(96000, 2));
    }

    [Fact]
    public void Rates_and_bitrates_follow_the_combinations()
    {
        Assert.Equal([16000, 44100], Wma.SampleRates(1));
        Assert.Equal([44100, 48000], Wma.SampleRates(2));
        Assert.Equal([96, 128], Wma.Bitrates(44100, 2));
        Assert.Equal([1, 2], Wma.ChannelCounts());
    }

    [Fact]
    public void Resolve_snaps_rate_then_bitrate_within_the_channel_count()
    {
        // 96 kHz stereo at 256 kbps from WAV → nearest WMA stereo rate (48k), then its only bitrate.
        var r = Wma.Resolve(new AudioFormatSpec(AudioFormat.Wav, 96000, 2, 256, 24));
        Assert.Equal(new AudioFormatSpec(AudioFormat.Wma, 48000, 2, 192, 24), r);
        // Mono 22.05 kHz → mono rates are 16k and 44.1k; nearest is 16k, at 16 kbps.
        Assert.Equal((16000, 16), (Wma.Resolve(new AudioFormatSpec(AudioFormat.Wma, 22050, 1, 64)).SampleRate,
            Wma.Resolve(new AudioFormatSpec(AudioFormat.Wma, 22050, 1, 64)).BitrateKbps));
        Assert.True(Wma.Supports(Wma.Resolve(new AudioFormatSpec(AudioFormat.Wma, 8000, 2, 8))));
    }

    [Fact]
    public void Resolve_keeps_an_already_valid_spec()
    {
        var spec = new AudioFormatSpec(AudioFormat.Wma, 44100, 2, 96);
        Assert.Equal(spec, Wma.Resolve(spec));
    }

    [Fact]
    public void Wav_bit_depth_snaps_to_16_or_24()
    {
        Assert.Equal(24, FormatCapabilities.Wav().Resolve(new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 0, 32)).BitDepth);
        Assert.Equal(16, FormatCapabilities.Wav().Resolve(new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 0, 8)).BitDepth);
    }

    [Fact]
    public void An_empty_format_is_unavailable_with_a_reason()
    {
        var none = new FormatCapabilities(AudioFormat.Wma, [], "no encoder");
        Assert.False(none.IsAvailable);
        Assert.Equal("no encoder", none.UnavailableReason);
    }

    [Fact]
    public void Default_spec_falls_back_when_the_stored_format_is_unavailable()
    {
        var catalog = new EncoderCatalog([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);
        var settings = new AppSettings { DefaultFormat = AudioFormat.Wma, DefaultSampleRate = 44100, Channels = 7 };
        var spec = settings.DefaultSpec(catalog);
        Assert.Equal(AudioFormat.Wav, spec.Format);
        Assert.Equal(44100, spec.SampleRate);
        Assert.Equal(2, spec.Channels);

        settings.DefaultFormat = AudioFormat.Opus;
        Assert.Equal(48000, settings.DefaultSpec(catalog).SampleRate); // 44.1 isn't an Opus rate
    }
}

public class GainTests
{
    [Fact]
    public void Zero_db_is_exactly_unity() => Assert.Equal(1f, Gain.Linear(0));

    [Fact]
    public void Six_db_is_about_double() => Assert.Equal(1.995f, Gain.Linear(6), 3);

    [Fact]
    public void Labels_are_signed()
    {
        Assert.Equal("+6 dB", Gain.Label(6));
        Assert.Equal("0 dB", Gain.Label(0));
        Assert.Equal("-3 dB", Gain.Label(-3));
    }

    [Fact]
    public void Apply_scales_clamps_and_counts()
    {
        float[] s = [0.1f, 0.6f, -0.6f, 0.2f];
        Assert.Equal(2, Gain.Apply(s, 2f));
        Assert.Equal([0.2f, 1f, -1f, 0.4f], s);
    }

    [Fact]
    public void A_converter_at_its_ceiling_counts_as_clipping_even_at_unity()
    {
        float[] s = [32767f / 32768f, -1f, 0.5f];
        Assert.Equal(2, Gain.Apply(s, 1f));
    }

    [Fact]
    public void Nan_becomes_silence()
    {
        float[] s = [float.NaN];
        Gain.Apply(s, 1f);
        Assert.Equal(0f, s[0]);
    }

    [Fact]
    public void Sample_conversion_rounds_and_clamps()
    {
        Assert.Equal(32767, SampleConvert.ToInt16(1.5f));
        Assert.Equal(-32767, SampleConvert.ToInt16(-1f));
        Assert.Equal(16384, SampleConvert.ToInt16(0.5f));
        Assert.Equal(8388607, SampleConvert.ToInt24(2f));
        var bytes = new byte[3];
        SampleConvert.ToPcm24([-1f / 8388607f], bytes);
        Assert.Equal([0xFF, 0xFF, 0xFF], bytes);
    }
}

public class FileNamingTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 14, 30, 2);

    [Fact]
    public void Default_pattern_matches_the_android_app()
        => Assert.Equal("Recording_20261102_143002", FileNaming.FormatPattern(FileNaming.DefaultPattern, Now));

    [Fact]
    public void A_one_character_pattern_is_literal_not_a_standard_format()
        => Assert.Equal("d", FileNaming.FormatPattern("d", Now));

    [Theory]
    [InlineData("Interview", null)]
    [InlineData("  ", "Enter a file name.")]
    [InlineData("a/b", "File names can't contain")]
    [InlineData("what?", "File names can't contain")]
    [InlineData("trailing.", "File names can't end with a dot.")]
    [InlineData("CON", "reserves")]
    [InlineData("nul", "reserves")]
    [InlineData("COM1.backup", "reserves")]
    [InlineData("CONCERT", null)]
    public void Validation(string name, string? problem)
    {
        var result = FileNaming.Validate(name);
        if (problem is null) Assert.Null(result);
        else Assert.Contains(problem, result);
    }

    [Fact]
    public void A_pattern_that_makes_a_bad_name_is_refused_and_not_used()
    {
        Assert.NotNull(FileNaming.ValidatePattern("HH:mm", Now));
        Assert.Null(FileNaming.ValidatePattern("'Take'_HHmm", Now));
        Assert.Equal("Recording_20261102_143002", FileNaming.SuggestedBaseName("HH:mm", Now));
    }

    [Fact]
    public void Merge_recent_moves_to_front_dedupes_ignoring_case_and_caps()
    {
        var list = FileNaming.MergeRecent(["a", "Interview", "b"], "interview");
        Assert.Equal(["interview", "a", "b"], list);
        Assert.Equal(["x"], FileNaming.MergeRecent(["x"], "   "));
        var many = Enumerable.Range(0, 20).Select(i => $"n{i}").ToList();
        Assert.Equal(FileNaming.MaxRecentNames, FileNaming.MergeRecent(many, "new").Count);
    }

    [Fact]
    public void Starting_name_reuses_the_last_name_only_when_asked()
    {
        Assert.Equal("Interview", FileNaming.StartingBaseName(true, ["Interview"], FileNaming.DefaultPattern, Now));
        Assert.Equal("Recording_20261102_143002", FileNaming.StartingBaseName(false, ["Interview"], FileNaming.DefaultPattern, Now));
        Assert.Equal("Recording_20261102_143002", FileNaming.StartingBaseName(true, [], FileNaming.DefaultPattern, Now));
    }

    [Fact]
    public void Next_available_name_adds_suffixes()
    {
        var taken = new HashSet<string> { "Take.wav", "Take_2.wav" };
        Assert.Equal("Take_3.wav", FileNaming.NextAvailableName("Take", "wav", taken.Contains));
        Assert.Equal("Take.m4a", FileNaming.NextAvailableName("Take", "m4a", taken.Contains));
    }

    [Fact]
    public void Reserving_never_overwrites()
    {
        using var dir = new TestAudio.TempDir();
        File.WriteAllText(dir.File("Take.wav"), "keep me");
        var first = FileNaming.ReserveUniqueFile(dir.Path, "Take", "wav");
        var second = FileNaming.ReserveUniqueFile(dir.Path, "Take", "wav");
        Assert.Equal(dir.File("Take_2.wav"), first);
        Assert.Equal(dir.File("Take_3.wav"), second);
        Assert.Equal("keep me", File.ReadAllText(dir.File("Take.wav")));
    }
}

public class StorageTests
{
    [Fact]
    public void Durations_and_sizes_read_naturally()
    {
        Assert.Equal("0 min", StorageInfo.FormatDuration(0));
        Assert.Equal("37 min", StorageInfo.FormatDuration(37 * 60 + 5));
        Assert.Equal("12.4 hours", StorageInfo.FormatDuration((long)(12.4 * 3600)));
        Assert.Equal("312 hours", StorageInfo.FormatDuration(312 * 3600));
        Assert.Equal("4.2 MB", StorageInfo.FormatBytes((long)(4.2 * 1024 * 1024)));
        Assert.Equal("0:07", StorageInfo.FormatClock(TimeSpan.FromSeconds(7)));
        Assert.Equal("1:02:03", StorageInfo.FormatClock(new TimeSpan(1, 2, 3)));
        Assert.Equal("00:07", StorageInfo.FormatTimer(TimeSpan.FromSeconds(7)));
    }

    [Fact]
    public void Free_space_of_a_folder_that_does_not_exist_yet_is_its_drives()
    {
        var missing = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid(), "deeper");
        Assert.True(StorageInfo.FreeBytes(missing) > 0);
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void Round_trips_and_survives_a_corrupt_file()
    {
        using var dir = new TestAudio.TempDir();
        var store = new SettingsStore(dir.File("s.json"));
        var s = new AppSettings { DefaultFormat = AudioFormat.Opus, GainDb = 6, Input = new InputSelection("{id}", "Mic"), CaptureMode = CaptureMode.Raw };
        s.RememberBaseName("Interview");
        store.Save(s);

        var back = store.Load(out var problem);
        Assert.Null(problem);
        Assert.Equal(AudioFormat.Opus, back.DefaultFormat);
        Assert.Equal(6, back.GainDb);
        Assert.Equal(new InputSelection("{id}", "Mic"), back.Input);
        Assert.Equal(CaptureMode.Raw, back.CaptureMode);
        Assert.Equal(["Interview"], back.RecentBaseNames);

        // Derived values aren't stored: editing one in the file would do nothing.
        Assert.DoesNotContain("effectiveSaveDirectory", File.ReadAllText(dir.File("s.json")));

        File.WriteAllText(dir.File("s.json"), "{ not json");
        var fallback = store.Load(out problem);
        Assert.NotNull(problem);
        Assert.Equal(AudioFormat.M4a, fallback.DefaultFormat);
    }
}

public class CaptureModeTests
{
    [Fact]
    public void Raw_falls_back_to_standard_without_driver_support()
    {
        Assert.Equal(CaptureMode.Standard, CaptureModes.Effective(CaptureMode.Raw, rawSupported: false));
        Assert.Equal(CaptureMode.Raw, CaptureModes.Effective(CaptureMode.Raw, rawSupported: true));
        Assert.Equal(CaptureMode.Voice, CaptureModes.Effective(CaptureMode.Voice, rawSupported: false));
    }

    [Fact]
    public void Ids_round_trip_and_unknown_is_standard()
    {
        foreach (var m in Enum.GetValues<CaptureMode>()) Assert.Equal(m, CaptureModes.FromId(m.Id()));
        Assert.Equal(CaptureMode.Standard, CaptureModes.FromId("processed"));
    }
}

public class SpectrumAnalyzerTests
{
    private static float[] Run(SpectrumAnalyzer a, float[] samples, int channels = 1)
    {
        for (var i = 0; i < samples.Length; i += 480 * channels)
            a.Push(samples.AsSpan(i, Math.Min(480 * channels, samples.Length - i)), channels);
        return a.Bands;
    }

    [Fact]
    public void Silence_stays_flat() => Assert.All(Run(new SpectrumAnalyzer(), new float[48000]), b => Assert.Equal(0f, b));

    [Fact]
    public void A_tone_lights_one_region_and_the_peak_rises_with_frequency()
    {
        int Peak(double hz)
        {
            var bands = Run(new SpectrumAnalyzer(), TestAudio.Sine(48000, 1, 48000, hz, 0.8f));
            return Array.IndexOf(bands, bands.Max());
        }
        var low = Peak(200);
        var mid = Peak(2000);
        var high = Peak(12000);
        Assert.True(low < mid && mid < high, $"{low} {mid} {high}");
    }

    [Fact]
    public void A_full_scale_tone_reads_near_the_top()
    {
        var bands = Run(new SpectrumAnalyzer(), TestAudio.Sine(48000, 2, 48000, 1000, 1f), channels: 2);
        Assert.InRange(bands.Max(), 0.9f, 1f);
    }

    /// <summary>The bar of a tone that stops, after <paramref name="silentSeconds"/> of silence.</summary>
    private static float AfterSilence(int sampleRate, int chunkFrames, double silentSeconds)
    {
        var a = new SpectrumAnalyzer();
        a.Reset(sampleRate);
        var tone = TestAudio.Sine(sampleRate / 2, 1, sampleRate, 1000, 0.8f);
        var silence = new float[(int)(sampleRate * silentSeconds)];
        foreach (var signal in new[] { tone, silence })
            for (var i = 0; i < signal.Length; i += chunkFrames)
                a.Push(signal.AsSpan(i, Math.Min(chunkFrames, signal.Length - i)), 1);
        return a.Bands.Max();
    }

    /// <summary>
    /// How fast the bars fall doesn't depend on how the audio is cut into buffers: one analysis per
    /// buffer made big buffers fall several times slower than small ones.
    /// </summary>
    [Theory]
    [InlineData(48000)]
    [InlineData(16000)]
    public void Bars_fall_at_the_same_speed_whatever_the_buffer_size(int rate)
    {
        var reference = AfterSilence(rate, rate / 100, 0.2);
        Assert.InRange(reference, 0.01f, 0.6f); // falling, not gone
        Assert.Equal(reference, AfterSilence(rate, rate / 10, 0.2), 3);
        Assert.Equal(reference, AfterSilence(rate, 7, 0.2), 3);
    }

    /// <summary>Nor on the sample rate: the analyses come at a fixed rate per second of audio.</summary>
    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void Analyses_come_at_a_fixed_rate_per_second_of_audio(int rate)
    {
        var a = new SpectrumAnalyzer();
        a.Reset(rate);
        var signal = TestAudio.Sine(rate * 2, 1, rate, 440);
        var updates = 0;
        var last = a.Bands;
        for (var i = 0; i < signal.Length; i += 32)
        {
            a.Push(signal.AsSpan(i, Math.Min(32, signal.Length - i)), 1);
            if (!ReferenceEquals(a.Bands, last)) updates++;
            last = a.Bands;
        }
        // Two seconds, less the time the window takes to fill.
        var expected = (2.0 - (double)SpectrumAnalyzer.FftSize / rate) * SpectrumAnalyzer.UpdatesPerSecond;
        Assert.InRange(updates, expected - 2, expected + 2);
    }

    [Fact]
    public void Band_edges_increase_and_stay_in_range()
    {
        var edges = new SpectrumAnalyzer(48).BandEdgeBins;
        for (var i = 1; i < edges.Count; i++) Assert.True(edges[i] > edges[i - 1]);
        Assert.Equal(SpectrumAnalyzer.FftSize / 2, edges[^1]);
    }

    [Fact]
    public void Fft_matches_a_naive_dft()
    {
        const int n = 64;
        var rnd = new Random(1);
        var re = Enumerable.Range(0, n).Select(_ => (float)rnd.NextDouble() - 0.5f).ToArray();
        var im = new float[n];
        var input = (float[])re.Clone();
        Fft.Transform(re, im, n);
        for (var k = 0; k < n; k++)
        {
            double sr = 0, si = 0;
            for (var t = 0; t < n; t++)
            {
                sr += input[t] * Math.Cos(-2 * Math.PI * k * t / n);
                si += input[t] * Math.Sin(-2 * Math.PI * k * t / n);
            }
            Assert.Equal(sr, re[k], 3);
            Assert.Equal(si, im[k], 3);
        }
    }

    [Fact]
    public void Level_meter_reports_the_loudest_sample_since_last_taken()
    {
        var m = new LevelMeter();
        m.Add([0.1f, -0.7f, 0.2f, 0.3f], 2);
        m.Add([0.5f, 0f], 2);
        Assert.Equal([0.5f, 0.7f], m.TakePeaks());
        Assert.Equal([0f, 0f], m.TakePeaks());
        Assert.Equal(-6.02f, LevelMeter.ToDbfs(0.5f), 2);
        Assert.Equal(-60f, LevelMeter.ToDbfs(0f));
    }
}
