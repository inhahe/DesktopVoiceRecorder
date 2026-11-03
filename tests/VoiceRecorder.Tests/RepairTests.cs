using NAudio.Wave;
using VoiceRecorder.Encoders;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Recording;

namespace VoiceRecorder.Tests;

/// <summary>Recordings left unfinished, told apart from finished ones and made whole by Repair.</summary>
public class RepairTests
{
    private static readonly EncoderCatalog Catalog = EncoderCatalog.Probe();

    private static string Finished(TestAudio.TempDir dir, AudioFormatSpec spec, string name, bool quickly = false)
    {
        var path = dir.File(name);
        var enc = Takes.Create(spec, path);
        enc.Start();
        for (var done = 0; done < spec.SampleRate * 3; done += 4800)
            enc.Encode(TestAudio.Sine(4800, spec.Channels, spec.SampleRate, 440, startFrame: done));
        if (quickly) enc.FinishQuickly(); // left in fragments, as when Windows ends the session mid-take
        else enc.Finish();
        return path;
    }

    /// <summary>The repaired copy reads as a finished recording: whole, as long, and seekable.</summary>
    private static void AssertWhole(string output, TimeSpan length, string asExtension)
    {
        var after = RecordingInfo.Inspect(output, asExtension);
        Assert.False(after.Unfinished);
        Assert.Equal(length.TotalSeconds, after.Duration!.Value.TotalSeconds, 0.05);
        var named = output + asExtension; // Media Foundation goes by the name
        File.Copy(output, named);
        using var reader = new MediaFoundationReader(named);
        Assert.True(reader.Length > 0);
        reader.CurrentTime = TimeSpan.FromSeconds(1);
        Assert.True(reader.Read(new byte[4096], 0, 4096) > 0);
    }

    [Fact]
    public void A_cut_off_wma_is_unfinished_and_repaired_whole()
    {
        using var dir = new TestAudio.TempDir();
        var spec = Catalog.For(AudioFormat.Wma).Resolve(new AudioFormatSpec(AudioFormat.Wma, 44100, 2, 128));
        var path = TestAudio.CutOffWma(dir, spec);
        var before = RecordingInfo.Inspect(path);
        Assert.True(before.Unfinished);

        var output = dir.File("cut.wma.repairing"); // as the app names the copy
        Assert.Null(RecordingRepair.WriteRepaired(path, output));
        AssertWhole(output, before.Duration!.Value, ".wma");
        Assert.True(RecordingInfo.Inspect(path).Unfinished); // the recording itself is left as it was
    }

    [Fact]
    public void An_m4a_left_in_fragments_is_repaired_as_a_plain_mp4()
    {
        using var dir = new TestAudio.TempDir();
        var spec = Catalog.For(AudioFormat.M4a).Resolve(new AudioFormatSpec(AudioFormat.M4a, 48000, 1, 128));
        var path = Finished(dir, spec, "quick.m4a", quickly: true);
        var before = RecordingInfo.Inspect(path);
        Assert.True(before.Unfinished);

        var output = dir.File("quick.m4a.repairing");
        Assert.Null(RecordingRepair.WriteRepaired(path, output));
        Assert.False(Mp4Fragments.Read(output).Fragmented);
        AssertWhole(output, before.Duration!.Value, ".m4a");
        Assert.Empty(Directory.GetFiles(dir.Path, "*.remux")); // the rewrite left nothing behind
    }

    /// <summary>
    /// An M4A as a crash leaves it (copied mid-take: its last fragment may be part-written) made
    /// whole, as long as its whole fragments.
    /// </summary>
    [Fact]
    public void An_m4a_cut_off_mid_take_is_repaired()
    {
        using var dir = new TestAudio.TempDir();
        var (_, crashed) = M4aTests.Encode(dir, TestAudio.Sine(M4aTests.Rate * 6, 1, M4aTests.Rate, 440), copyAfter: 5);
        var before = RecordingInfo.Inspect(crashed!);
        Assert.True(before.Unfinished);

        var output = crashed + ".repairing";
        Assert.Null(RecordingRepair.WriteRepaired(crashed!, output));
        Assert.False(Mp4Fragments.Read(output).Fragmented);
        AssertWhole(output, before.Duration!.Value, ".m4a");
    }

    [Fact]
    public void A_wav_whose_sizes_were_never_written_is_repaired()
    {
        using var dir = new TestAudio.TempDir();
        var path = TestAudio.UnfinishedWav(dir.File("cut.wav"), 16000, 2.5);
        var before = RecordingInfo.Inspect(path);
        Assert.True(before.Unfinished);
        Assert.Equal(2.5, before.Duration!.Value.TotalSeconds, 3);

        var output = dir.File("cut.wav.repairing");
        Assert.Null(RecordingRepair.WriteRepaired(path, output));
        AssertWhole(output, before.Duration.Value, ".wav");
        var original = File.ReadAllBytes(path);
        var repaired = File.ReadAllBytes(output);
        Assert.Equal(44 + 80000, repaired.Length); // the odd byte cut short is gone
        Assert.Equal(original.AsSpan(44, 80000).ToArray(), repaired.AsSpan(44).ToArray()); // the samples as they were
        Assert.Equal(80000u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(repaired.AsSpan(40)));
        Assert.Equal(80036u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(repaired.AsSpan(4)));
    }

    /// <summary>A repair's copy, named .repairing, is read as the recording's own type, not as an unknown file.</summary>
    [Fact]
    public void A_copy_is_inspected_as_its_recording_s_type()
    {
        using var dir = new TestAudio.TempDir();
        var copy = dir.File("cut.wav.repairing");
        TestAudio.UnfinishedWav(copy, 16000, 1.0);
        Assert.True(RecordingInfo.Inspect(copy, ".wav").Unfinished);
        Assert.Equal(1.0, RecordingInfo.Inspect(copy, ".wav").Duration!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Finished_recordings_are_not_unfinished()
    {
        using var dir = new TestAudio.TempDir();
        Assert.False(RecordingInfo.Inspect(Finished(dir, Catalog.For(AudioFormat.Wma).Resolve(new AudioFormatSpec(AudioFormat.Wma, 44100, 2, 128)), "done.wma")).Unfinished);
        Assert.False(RecordingInfo.Inspect(Finished(dir, Catalog.For(AudioFormat.M4a).Resolve(new AudioFormatSpec(AudioFormat.M4a, 48000, 1, 128)), "done.m4a")).Unfinished);
        Assert.False(RecordingInfo.Inspect(Finished(dir, new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 0, 16), "done.wav")).Unfinished);
    }
}
