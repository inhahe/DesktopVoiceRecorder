using System.Buffers.Binary;
using VoiceRecorder.Encoders;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;
using VoiceRecorder.Playback;
using NAudio.Wave;

namespace VoiceRecorder.Tests;

/// <summary>
/// An .m4a is recorded as fragmented MP4, so a take cut off by a crash still plays, and is
/// rewritten as a plain MP4 when it is finished.
/// </summary>
public class M4aTests
{
    internal const int Rate = 48000;

    private static readonly AudioFormatSpec Spec =
        EncoderCatalog.Probe().For(AudioFormat.M4a).Resolve(new AudioFormatSpec(AudioFormat.M4a, Rate, 1, 128));

    /// <summary>Silence with a short 1 kHz burst starting exactly at <paramref name="at"/> seconds.</summary>
    private static float[] Click(double seconds, double at)
    {
        var pcm = new float[(int)(Rate * seconds)];
        var start = (int)(Rate * at);
        for (var i = 0; i < Rate / 200; i++) pcm[start + i] = 0.8f * (float)Math.Sin(2 * Math.PI * 1000 * i / Rate);
        return pcm;
    }

    /// <summary>
    /// Encodes <paramref name="pcm"/> a tenth of a second at a time; after <paramref name="copyAfter"/>
    /// seconds, copies the file as it stands, which is what a crash at that moment would leave.
    /// </summary>
    internal static (string Path, string? Copy) Encode(TestAudio.TempDir dir, float[] pcm, double? copyAfter = null, bool finish = true)
    {
        var path = dir.File("t.m4a");
        string? copy = null;
        var enc = Takes.Create(Spec, path);
        enc.Start();
        for (var done = 0; done < pcm.Length; done += Rate / 10)
        {
            enc.Encode(pcm.AsSpan(done, Math.Min(Rate / 10, pcm.Length - done)).ToArray());
            if (copyAfter is { } t && copy is null && done + Rate / 10 >= (int)(Rate * t))
            {
                // Media Foundation writes its fragments in bursts, from a thread of its own, so how
                // far the file has got varies with the machine's load.
                WaitForFile(path, t);
                copy = dir.File("crashed.m4a");
                using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = File.Create(copy);
                src.CopyTo(dst);
            }
        }
        if (finish)
        {
            enc.Finish();
        }
        else
        {
            // Encoded far faster than real time, the writer may not have caught up at all yet: a
            // take recorded live keeps it two or three seconds behind, which is what is waited for.
            WaitForFile(path, pcm.Length / (double)Rate);
            enc.Dispose();
        }
        return (path, copy);
    }

    /// <summary>Waits (up to 10 s) until the file holds what the design promises after <paramref name="seconds"/>: all but the last 2.5 s, at 128 kbps 16 KB a second.</summary>
    private static void WaitForFile(string path, double seconds)
    {
        var promised = 3000 + (long)(16000 * (seconds - 2.5));
        var deadline = Environment.TickCount64 + 10000;
        while (TestAudio.LengthOnDisk(path) < promised && Environment.TickCount64 < deadline) Thread.Sleep(20);
    }

    /// <summary>Decodes all of <paramref name="path"/> through Media Foundation, mono.</summary>
    private static float[] Decode(string path)
    {
        using var reader = new MediaFoundationReader(path);
        var samples = reader.ToSampleProvider();
        var all = new List<float>();
        var buf = new float[8192];
        int n;
        while ((n = samples.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return [.. all];
    }

    private static List<string> TopLevelBoxes(string path)
    {
        var data = File.ReadAllBytes(path);
        var boxes = new List<string>();
        for (var o = 0; o + 8 <= data.Length;)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(o));
            boxes.Add(System.Text.Encoding.ASCII.GetString(data, o + 4, 4));
            if (size < 8) break;
            o += (int)size;
        }
        return boxes;
    }

    private static int Onset(float[] pcm) => Array.FindIndex(pcm, v => Math.Abs(v) > 0.3f);

    [Fact]
    public void A_take_cut_off_mid_recording_still_plays_and_says_how_long_it_is()
    {
        using var dir = new TestAudio.TempDir();
        var (_, crashed) = Encode(dir, TestAudio.Sine(Rate * 6, 1, Rate, 440), copyAfter: 5);

        var heard = Decode(crashed!).Length / (double)Rate;
        Assert.InRange(heard, 2.4, 5.0); // all but the last two or three seconds
        var length = RecordingInfo.Duration(crashed!);
        Assert.NotNull(length);
        Assert.InRange(length!.Value.TotalSeconds, heard - 0.05, heard + 0.05);

        using var player = PlaybackSource.Open(crashed!);
        Assert.InRange(player.TotalTime.TotalSeconds, heard - 0.05, heard + 0.05);
        player.CurrentTime = TimeSpan.FromSeconds(3);
        var buf = new byte[player.WaveFormat.AverageBytesPerSecond / 10];
        Assert.True(player.Read(buf, 0, buf.Length) > 0);
        Assert.InRange(player.CurrentTime.TotalSeconds, 3.0, 3.2);
    }

    /// <summary>
    /// A take cut off inside its first fragment's audio has no whole fragment to measure: its length
    /// is unknown ("?" in the list), not the 0 Media Foundation reports for it. Nor is it marked
    /// for repair: it holds nothing a repair could keep.
    /// </summary>
    [Fact]
    public void A_take_cut_off_inside_its_first_fragment_has_no_known_length()
    {
        using var dir = new TestAudio.TempDir();
        var (_, crashed) = Encode(dir, TestAudio.Sine(Rate * 6, 1, Rate, 440), copyAfter: 5);
        var data = File.ReadAllBytes(crashed!);
        var end = 0;
        foreach (var box in TopLevelBoxes(crashed!))
        {
            end += (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(end));
            if (box == "moof") break;
        }
        var cut = dir.File("cut-in-first-fragment.m4a");
        File.WriteAllBytes(cut, data[..(end + 8 + 100)]); // the first mdat's header and 100 bytes of it

        using (var reader = new MediaFoundationReader(cut)) Assert.Equal(0, reader.Length);
        Assert.Null(RecordingInfo.Duration(cut));
        Assert.True(Mp4Fragments.Read(cut).Fragmented);
        Assert.False(RecordingInfo.Inspect(cut).Unfinished);
    }

    /// <summary>A take whose encoder never finished (the app's unhandled-error path): a fragmented file that plays.</summary>
    [Fact]
    public void A_take_never_finished_is_left_playable()
    {
        using var dir = new TestAudio.TempDir();
        var (path, _) = Encode(dir, TestAudio.Sine(Rate * 6, 1, Rate, 440), finish: false);
        Assert.Contains("moof", TopLevelBoxes(path));
        var heard = Decode(path).Length / (double)Rate;
        Assert.InRange(heard, 3.5, 6.0); // all but the last two or three seconds
        Assert.InRange(RecordingInfo.Duration(path)!.Value.TotalSeconds, heard - 0.05, heard + 0.05);
    }

    [Fact]
    public void A_finished_take_is_a_plain_mp4_with_its_timing_intact()
    {
        using var dir = new TestAudio.TempDir();
        var (path, crashed) = Encode(dir, Click(6, at: 1.0), copyAfter: 4.5); // fragments reach the disk a second or two late

        var boxes = TopLevelBoxes(path);
        Assert.DoesNotContain("moof", boxes);
        Assert.Contains("moov", boxes);
        Assert.False(File.Exists(path + ".remux"));
        using (var reader = new MediaFoundationReader(path))
            Assert.InRange(reader.TotalTime.TotalSeconds, 5.99, 6.03);

        var finished = Onset(Decode(path));
        Assert.InRange(finished, Rate - 240, Rate + 240); // within 5 ms of when it was recorded
        Assert.Equal(Onset(Decode(crashed!)), finished); // the rewrite moved nothing
    }

    /// <summary>
    /// Media Foundation can wait for ever when it can't write: a rewrite that doesn't finish is
    /// given up on, so the take still finishes, and if it ever does finish it leaves the file alone.
    /// </summary>
    [Fact]
    public void A_rewrite_that_hangs_is_given_up_on()
    {
        using var gate = new ManualResetEventSlim();
        using var seen = new ManualResetEventSlim();
        var toldAbandoned = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = Mp4Remux.ToPlain("t.m4a", (_, abandoned) =>
        {
            gate.Wait();
            toldAbandoned = abandoned();
            seen.Set();
            return null;
        }, TimeSpan.FromMilliseconds(200));

        Assert.Contains("didn't finish", result);
        Assert.InRange(clock.ElapsedMilliseconds, 150, 5000);
        gate.Set();
        Assert.True(seen.Wait(5000));
        Assert.True(toldAbandoned);
    }

    /// <summary>Finished in a hurry (Windows ending the session), a take is left fragmented, which plays.</summary>
    [Fact]
    public void A_take_finished_quickly_is_left_fragmented_and_plays()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("t.m4a");
        var enc = Takes.Create(Spec, path);
        enc.Start();
        enc.Encode(TestAudio.Sine(Rate * 3, 1, Rate, 440));
        enc.FinishQuickly();
        Assert.Contains("moof", TopLevelBoxes(path));
        using var reader = new MediaFoundationReader(path);
        Assert.InRange(reader.TotalTime.TotalSeconds, 2.99, 3.03);
    }

    /// <summary>
    /// The copy has to be as long as what was recorded, not merely as what could be read: a read of
    /// the fragments that stopped short mustn't replace the take with a shorter one.
    /// </summary>
    [Fact]
    public void A_copy_shorter_than_the_recording_does_not_replace_it()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("t.m4a");
        var enc = Takes.Create(Spec, path);
        enc.Start();
        enc.Encode(TestAudio.Sine(Rate * 3, 1, Rate, 440));
        enc.FinishQuickly(); // fragmented, as recorded
        var before = File.ReadAllBytes(path);

        var problem = Mp4Remux.ToPlain(path, TimeSpan.FromSeconds(4), Rate); // claims a second more was recorded
        Assert.Contains("recorded", problem);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".remux"));

        Assert.Null(Mp4Remux.ToPlain(path, TimeSpan.FromSeconds(3), Rate));
        Assert.DoesNotContain("moof", TopLevelBoxes(path));
    }

    /// <summary>If the plain copy can't be made, the fragmented file stays, which plays as well.</summary>
    [Fact]
    public void A_take_that_cant_be_rewritten_stays_fragmented_and_plays()
    {
        using var dir = new TestAudio.TempDir();
        Directory.CreateDirectory(dir.File("t.m4a.remux")); // where the copy would go
        var (path, _) = Encode(dir, TestAudio.Sine(Rate * 3, 1, Rate, 440));

        Assert.Contains("moof", TopLevelBoxes(path));
        using (var reader = new MediaFoundationReader(path))
            Assert.InRange(reader.TotalTime.TotalSeconds, 2.99, 3.03);
        Assert.InRange(Decode(path).Length / (double)Rate, 2.95, 3.03);
    }
}
