using System.Numerics;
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

    [Fact]
    public void The_next_recording_starts_from_the_defaults_until_the_panel_stores_one()
    {
        var catalog = new EncoderCatalog([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);
        var settings = new AppSettings { DefaultFormat = AudioFormat.Opus, DefaultSampleRate = 24000, DefaultBitrateKbps = 64 };
        Assert.Equal(settings.DefaultSpec(catalog), settings.NextRecordingSpec(catalog));

        settings.NextRecording = new StoredSpec("wav", 96000, 2, 64, 24);
        Assert.Equal(new AudioFormatSpec(AudioFormat.Wav, 96000, 2, 64, 24), settings.NextRecordingSpec(catalog));
    }

    [Fact]
    public void A_stored_next_recording_is_made_valid_like_the_defaults()
    {
        var catalog = new EncoderCatalog([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);
        var settings = new AppSettings { DefaultFormat = AudioFormat.Wav, DefaultSampleRate = 22050 };

        settings.NextRecording = new StoredSpec("opus", 44100, 7, 100, 16); // a hand-edited file
        var spec = settings.NextRecordingSpec(catalog);
        Assert.Equal(AudioFormat.Opus, spec.Format);
        Assert.Equal(48000, spec.SampleRate);
        Assert.Equal(2, spec.Channels);
        Assert.Equal(96, spec.BitrateKbps);

        // A format this machine can't record, or a newer build's, gives the defaults, not that format's rate in another.
        settings.NextRecording = new StoredSpec("wma", 16000, 1, 32, 16);
        Assert.Equal(settings.DefaultSpec(catalog), settings.NextRecordingSpec(catalog));
        settings.NextRecording = new StoredSpec("flac", 16000, 1, 32, 16);
        Assert.Equal(settings.DefaultSpec(catalog), settings.NextRecordingSpec(catalog));
        settings.NextRecording = new StoredSpec(null!, 16000, 1, 32, 16); // the property missing from the file
        Assert.Equal(settings.DefaultSpec(catalog), settings.NextRecordingSpec(catalog));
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
    public void A_files_length_is_null_when_it_cant_be_read()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("three.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Equal(3, StorageInfo.FileLength(path));
        Assert.Null(StorageInfo.FileLength(dir.File("missing.bin")));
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
        s.NextRecording = new StoredSpec("wav", 48000, 1, 192, 24);
        store.Save(s);

        var back = store.Load(out var problem);
        Assert.Null(problem);
        Assert.Equal(AudioFormat.Opus, back.DefaultFormat);
        Assert.Equal(new StoredSpec("wav", 48000, 1, 192, 24), back.NextRecording);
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
    /// <summary>Pushes <paramref name="samples"/> in pieces of <paramref name="chunkFrames"/>, calling <paramref name="after"/> after each.</summary>
    private static void PushInChunks(SpectrumAnalyzer a, float[] samples, int rate, int chunkFrames, int channels = 1, Action? after = null)
    {
        for (var i = 0; i < samples.Length; i += chunkFrames * channels)
        {
            a.Push(samples.AsSpan(i, Math.Min(chunkFrames * channels, samples.Length - i)), channels, rate);
            after?.Invoke();
        }
    }

    private static float[] Run(SpectrumAnalyzer a, float[] samples, int channels = 1)
    {
        PushInChunks(a, samples, 48000, 480, channels);
        return a.TakeBands();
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

    /// <summary>
    /// A steady tone reads steadily: one that reads a hair lower than last time must not drop the
    /// bar by a whole decay step. The tone advances a fraction of a cycle per hop, so successive
    /// analyses see it at different phases, and the pieces are shorter than a hop, so each reading
    /// comes from one analysis.
    /// </summary>
    [Fact]
    public void A_steady_tone_holds_its_level()
    {
        var a = new SpectrumAnalyzer();
        var readings = new List<float>();
        var band = -1;
        long seen = 0;
        PushInChunks(a, TestAudio.Sine(48000, 1, 48000, 1010, 0.8f), 48000, 256, after: () =>
        {
            var bands = a.TakeBands();
            if (a.Analyses == seen) return;
            seen = a.Analyses;
            // Skip the first analyses, whose window (silence until then) holds only part of the tone.
            if (seen <= SpectrumAnalyzer.WindowLengthFor(48000) / (48000 / SpectrumAnalyzer.UpdatesPerSecond) + 1) return;
            if (band < 0) band = Array.IndexOf(bands, bands.Max());
            readings.Add(bands[band]);
        });
        Assert.True(readings.Count > 30 && readings.Max() > 0.5f, $"{readings.Count} readings, max {readings.DefaultIfEmpty().Max()}");
        // A decay step is over 20%; the tone's own wobble is far below 1%.
        Assert.True(readings.Min() > readings.Max() * 0.99f, $"a steady tone's bar dipped from {readings.Max()} to {readings.Min()}");
    }

    /// <summary>
    /// The bar of a tone that stops, after <paramref name="silentSeconds"/> of silence and then one
    /// more analysis, read on its own.
    /// </summary>
    private static float AfterSilence(int sampleRate, int chunkFrames, double silentSeconds)
    {
        var a = new SpectrumAnalyzer();
        PushInChunks(a, TestAudio.Sine(sampleRate / 2, 1, sampleRate, 1000, 0.8f), sampleRate, chunkFrames);
        PushInChunks(a, new float[(int)(sampleRate * silentSeconds)], sampleRate, chunkFrames);
        a.TakeBands();
        var before = a.Analyses;
        var hop = sampleRate / SpectrumAnalyzer.UpdatesPerSecond;
        a.Push(new float[hop], 1, sampleRate);
        Assert.Equal(before + 1, a.Analyses);
        return a.TakeBands().Max();
    }

    /// <summary>How fast the bars fall doesn't depend on how the audio is cut into buffers.</summary>
    [Theory]
    [InlineData(48000)]
    [InlineData(16000)]
    public void Bars_fall_at_the_same_speed_whatever_the_buffer_size(int rate)
    {
        var reference = AfterSilence(rate, rate / 100, 0.1);
        Assert.InRange(reference, 0.01f, 0.6f); // falling, not gone
        Assert.Equal(reference, AfterSilence(rate, rate / 10, 0.1), 3);
        Assert.Equal(reference, AfterSilence(rate, 7, 0.1), 3);
    }

    /// <summary>
    /// A short sound reaches its full height on screen however many analyses fall between two
    /// reads: the reader takes the peak since its last read, not the latest analysis, which after a
    /// burst of them has already decayed.
    /// </summary>
    [Fact]
    public void A_short_sound_shows_at_full_height_however_many_analyses_a_read_spans()
    {
        // Half a second of silence with 5 ms of tone early in its second 100 ms.
        var pcm = new float[24000];
        TestAudio.Sine(240, 1, 48000, 2000, 0.8f).CopyTo(pcm, 4800 + 500);
        float Shown(int chunkFrames)
        {
            var a = new SpectrumAnalyzer();
            var highest = 0f;
            PushInChunks(a, pcm, 48000, chunkFrames, after: () => highest = Math.Max(highest, a.TakeBands().Max()));
            return highest;
        }
        var reference = Shown(64);
        Assert.True(reference > 0.5f, $"the sound should light the meter: {reference}");
        Assert.Equal(reference, Shown(800), 3);
        Assert.Equal(reference, Shown(4800), 3);
    }

    /// <summary>
    /// A falling bar shows the latest analysis, however many were made since the last read:
    /// holding the highest of them would hold it at the oldest, late after every catch-up.
    /// </summary>
    [Fact]
    public void A_falling_bar_shows_the_latest_analysis_however_many_a_read_spans()
    {
        // Two long stretches of tone, then two of silence; read after each piece.
        var pcm = new float[4 * 4800];
        TestAudio.Sine(2 * 4800, 1, 48000, 1000, 0.8f).CopyTo(pcm, 0);
        float LastRead(int chunkFrames)
        {
            var a = new SpectrumAnalyzer();
            var last = 0f;
            PushInChunks(a, pcm, 48000, chunkFrames, after: () => last = a.TakeBands().Max());
            return last;
        }
        var reference = LastRead(48);
        Assert.InRange(reference, 0.01f, 0.8f); // falling, not gone or still full
        Assert.Equal(reference, LastRead(4800), 3);
    }

    /// <summary>Between analyses the bars stay where they are: a read with nothing new isn't empty.</summary>
    [Fact]
    public void Between_analyses_the_bars_hold()
    {
        var a = new SpectrumAnalyzer();
        a.Push(TestAudio.Sine(24000, 1, 48000, 1000, 0.8f), 1, 48000);
        a.TakeBands(); // takes the rises (the tone's onset among them)
        var latest = a.TakeBands();
        var before = a.Analyses;
        a.Push(new float[100], 1, 48000); // far less than a hop
        Assert.Equal(before, a.Analyses);
        Assert.True(latest.Max() > 0.5f, $"the tone should show: {latest.Max()}");
        Assert.Equal(latest, a.TakeBands());
    }

    /// <summary>
    /// A rise nobody read for a while (the window was minimised) isn't shown when reading starts
    /// again: the first read after it would flash a sound long past.
    /// </summary>
    [Fact]
    public void A_rise_nobody_read_is_dropped_once_it_is_old()
    {
        var a = new SpectrumAnalyzer();
        a.Push(TestAudio.Sine(4800, 1, 48000, 1000, 0.8f), 1, 48000);
        a.Push(new float[48000], 1, 48000); // a second, unread
        var shown = a.TakeBands().Max();
        Assert.True(shown < 0.3f, $"a second-old sound still showed at {shown}");
    }

    /// <summary>
    /// A lower rise that came after a higher one still shows if the higher one has aged out by the
    /// time of the read: what counts is the highest rise of the last half second.
    /// </summary>
    [Fact]
    public void A_later_lower_rise_outlives_an_older_higher_one()
    {
        var a = new SpectrumAnalyzer();
        const int hop = 48000 / SpectrumAnalyzer.UpdatesPerSecond;
        a.Push(TestAudio.Sine(4 * hop, 1, 48000, 1000, 0.8f), 1, 48000);  // loud
        a.Push(new float[12 * hop], 1, 48000);                             // falls below what the quieter sound reads
        a.Push(TestAudio.Sine(4 * hop, 1, 48000, 1000, 0.1f), 1, 48000);  // a quieter sound (-18 dB) lifts it again
        var afterQuiet = a.Analyses;
        a.Push(new float[20 * hop], 1, 48000);                             // nobody reads: the loud rise ages out first
        var shown = a.TakeBands().Max();
        var latest = a.TakeBands().Max(); // rises taken: just the latest now
        Assert.True(a.Analyses - afterQuiet < 30, "the read came within half a second of the quieter rise");
        Assert.True(a.Analyses >= 4 + 30, "the read came over half a second after the loud rise");
        Assert.True(shown > latest + 0.1f, $"the quieter sound's rise was lost: shown {shown}, latest {latest}");
    }

    /// <summary>
    /// Sound just after a reset (capture started or resumed) counts as much as sound later: the
    /// window starts as silence, so the first analyses come on the usual grid instead of waiting
    /// for a full window that would see the start only near its edge.
    /// </summary>
    [Fact]
    public void A_sound_right_after_a_reset_counts_like_one_later()
    {
        float Shown(int at)
        {
            var pcm = new float[24000];
            TestAudio.Sine(240, 1, 48000, 2000, 0.8f).CopyTo(pcm, at);
            var a = new SpectrumAnalyzer();
            var highest = 0f;
            PushInChunks(a, pcm, 48000, 48, after: () => highest = Math.Max(highest, a.TakeBands().Max()));
            return highest;
        }
        var later = Shown(10_000);
        var early = Shown(100);
        Assert.True(early > later - 0.1f, $"5 ms of tone 2 ms after the start showed at {early}, a later one at {later}");
    }

    /// <summary>Nor on the sample rate: the analyses come at a fixed rate per second of audio.</summary>
    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(48000)]
    [InlineData(96000)]
    [InlineData(192000)]
    public void Analyses_come_at_a_fixed_rate_per_second_of_audio(int rate)
    {
        var a = new SpectrumAnalyzer();
        PushInChunks(a, TestAudio.Sine(rate * 2, 1, rate, 440), rate, 333);
        // From the first hop on: the window starts as silence rather than waiting to fill.
        var expected = 2.0 * SpectrumAnalyzer.UpdatesPerSecond;
        Assert.InRange(a.Analyses, expected - 2, expected + 2);
    }

    /// <summary>
    /// Or how long the bars stay up once a sound stops: the window is a fixed length of time, so a
    /// tone that ends lets go of them as quickly at 8 kHz as at 192 kHz.
    /// </summary>
    [Fact]
    public void Bars_let_go_as_quickly_at_every_rate()
    {
        static int MsToHalf(int rate)
        {
            var a = new SpectrumAnalyzer();
            PushInChunks(a, TestAudio.Sine(rate * 2, 1, rate, 1000, 0.8f), rate, rate / 100);
            var steady = a.TakeBands().Max();
            var ms = new float[rate / 1000];
            for (var elapsed = 1; elapsed <= 2000; elapsed++)
            {
                a.Push(ms, 1, rate);
                if (a.TakeBands().Max() < steady / 2) return elapsed;
            }
            return -1;
        }
        var reference = MsToHalf(48000);
        // A few dozen ms or more; an answer of 1 or 2 would mean the bars read empty between analyses.
        Assert.True(reference > 40, $"the bars should fall, not vanish: {reference} ms");
        // Within one analysis: where the tone ends against the analyses differs with the rate.
        var tolerance = 1000 / SpectrumAnalyzer.UpdatesPerSecond + 3;
        foreach (var rate in new[] { 8000, 16000, 44100, 96000, 192000 })
        {
            var took = MsToHalf(rate);
            Assert.True(Math.Abs(took - reference) <= tolerance, $"{rate} Hz took {took} ms to fall to half, 48 kHz {reference} ms");
        }
    }

    /// <summary>At every rate offered, consecutive windows overlap by half or more, so no sound slips between them.</summary>
    [Fact]
    public void Windows_overlap_at_every_rate()
    {
        foreach (var rate in AudioFormatSpec.SampleRateCandidates)
        {
            var window = SpectrumAnalyzer.WindowLengthFor(rate);
            var hop = rate / SpectrumAnalyzer.UpdatesPerSecond;
            Assert.True(window >= 2 * hop, $"{rate} Hz: a {window}-frame window for a {hop}-frame hop");
            var fft = SpectrumAnalyzer.FftSizeFor(rate);
            Assert.True(fft >= window && BitOperations.IsPow2(fft), $"{rate} Hz: FFT of {fft} for a {window}-frame window");
            new SpectrumAnalyzer().Push(new float[1], 1, rate); // and the analyzer takes the rate (it checks the same)
        }
    }

    [Fact]
    public void Band_edges_increase_and_end_at_the_top()
    {
        foreach (var rate in new[] { 8000, 48000, 192000 })
        {
            var edges = SpectrumAnalyzer.BandEdgesHz(rate, 48);
            for (var i = 1; i < edges.Length; i++) Assert.True(edges[i] > edges[i - 1], $"{rate} Hz, edge {i}");
            Assert.Equal(rate / 2.0, edges[^1]);
        }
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
        Assert.Empty(m.TakePeaks()); // no channels until audio says how many
        m.Add([0.1f, -0.7f, 0.2f, 0.3f], 2);
        m.Add([0.5f, 0f], 2);
        Assert.Equal([0.5f, 0.7f], m.TakePeaks());
        Assert.Equal([0f, 0f], m.TakePeaks());
        Assert.Equal(-6.02f, LevelMeter.ToDbfs(0.5f), 2);
        Assert.Equal(-60f, LevelMeter.ToDbfs(0f));
    }
}
