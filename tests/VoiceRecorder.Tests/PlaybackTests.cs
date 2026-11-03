using System.Buffers.Binary;
using NAudio.Wave;
using VoiceRecorder.Encoders;
using VoiceRecorder.Formats;
using VoiceRecorder.Playback;
using VoiceRecorder.Recording;

namespace VoiceRecorder.Tests;

/// <summary>Reading recordings back for the player: what it hears, where, and for how long.</summary>
public class PlaybackTests
{
    private const int Rate = 48000;

    /// <summary>Silence with a short 1 kHz burst starting exactly at <paramref name="at"/> seconds.</summary>
    private static float[] Click(double seconds, double at)
    {
        var pcm = new float[(int)(Rate * seconds)];
        var start = (int)(Rate * at);
        for (var i = 0; i < Rate / 200; i++) pcm[start + i] = 0.8f * (float)Math.Sin(2 * Math.PI * 1000 * i / Rate);
        return pcm;
    }

    private static string EncodeOpus(TestAudio.TempDir dir, float[] pcm, int rate = Rate, int channels = 1, int kbps = 64, string name = "t.opus")
    {
        var path = dir.File(name);
        using var enc = new OggOpusEncoder(new AudioFormatSpec(AudioFormat.Opus, rate, channels, kbps), path);
        enc.Start();
        for (var done = 0; done < pcm.Length; done += 4800 * channels)
            enc.Encode(pcm.AsSpan(done, Math.Min(4800 * channels, pcm.Length - done)).ToArray());
        enc.Finish();
        return path;
    }

    private static float[] ReadAll(WaveStream stream)
    {
        var samples = stream.ToSampleProvider();
        var all = new List<float>();
        var buf = new float[4096];
        int n;
        while ((n = samples.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
        return [.. all];
    }

    private static float[] Read(WaveStream stream, double seconds)
    {
        var samples = stream.ToSampleProvider();
        var buf = new float[(int)(stream.WaveFormat.SampleRate * seconds) * stream.WaveFormat.Channels];
        var got = 0;
        int n;
        while (got < buf.Length && (n = samples.Read(buf.AsSpan(got))) > 0) got += n;
        return buf[..got];
    }

    /// <summary>The first sample loud enough to be the burst, or -1.</summary>
    private static int Onset(float[] pcm) => Array.FindIndex(pcm, v => Math.Abs(v) > 0.3f);

    [Theory]
    [InlineData(48000, 1, 64)]
    [InlineData(16000, 1, 24)]
    [InlineData(48000, 2, 96)]
    public void Opus_plays_exactly_the_recorded_length(int rate, int channels, int kbps)
    {
        using var dir = new TestAudio.TempDir();
        var frames = (int)(rate * 2.37);
        var path = EncodeOpus(dir, TestAudio.Sine(frames, channels, rate, 440), rate, channels, kbps);

        using var reader = OggOpusReader.TryOpen(path)!;
        Assert.Equal(Rate, reader.WaveFormat.SampleRate);
        Assert.Equal(channels, reader.WaveFormat.Channels);
        var outFrames = frames * (Rate / rate);
        Assert.Equal((long)outFrames * channels * sizeof(float), reader.Length);

        var pcm = ReadAll(reader);
        Assert.Equal(outFrames * channels, pcm.Length);
        var middle = pcm.Skip(pcm.Length / 4).Take(pcm.Length / 2);
        Assert.InRange(Math.Sqrt(middle.Average(v => v * (double)v)), 0.25, 0.45); // a 0.5 sine: 0.354
    }

    /// <summary>The encoder's pre-skip is left out, so a sound plays when it was recorded.</summary>
    [Fact]
    public void Opus_output_lines_up_with_what_was_recorded()
    {
        using var dir = new TestAudio.TempDir();
        using var reader = OggOpusReader.TryOpen(EncodeOpus(dir, Click(2, at: 1.0)))!;
        Assert.InRange(Onset(ReadAll(reader)), Rate - 96, Rate + 96); // within 2 ms
    }

    [Fact]
    public void Opus_seeks_to_the_sample()
    {
        using var dir = new TestAudio.TempDir();
        using var reader = OggOpusReader.TryOpen(EncodeOpus(dir, Click(3, at: 2.0)))!;

        reader.CurrentTime = TimeSpan.FromSeconds(1.9);
        Assert.Equal(TimeSpan.FromSeconds(1.9), reader.CurrentTime);
        Assert.InRange(Onset(Read(reader, 0.2)), 4800 - 96, 4800 + 96); // 0.1 s in

        // Back to near the start (before any page boundary far enough back), and past the end.
        reader.CurrentTime = TimeSpan.FromSeconds(0.01);
        Assert.InRange(Onset(ReadAll(reader)), 2 * Rate - 480 - 96, 2 * Rate - 480 + 96);
        reader.Position = reader.Length + 4000;
        Assert.Equal(reader.Length, reader.Position);
        Assert.Empty(ReadAll(reader));
    }

    /// <summary>
    /// Another app's file may split packets across pages (this app's writer never does): the
    /// pieces are joined, and a seek starts on a page that begins a packet.
    /// </summary>
    [Fact]
    public void Opus_with_packets_split_across_pages_plays_the_same()
    {
        using var dir = new TestAudio.TempDir();
        var whole = EncodeOpus(dir, Click(3, at: 2.0), kbps: 256); // 640-byte packets: three lacing pieces each
        var split = dir.File("split.opus");
        File.WriteAllBytes(split, Repaginate(File.ReadAllBytes(whole), maxBody: 300));
        Assert.Contains(OggReader.ReadRawPages(File.ReadAllBytes(split)), p => (p.Flags & 1) != 0);

        using var a = OggOpusReader.TryOpen(whole)!;
        using var b = OggOpusReader.TryOpen(split)!;
        Assert.Equal(a.Length, b.Length);
        Assert.Equal(ReadAll(a), ReadAll(b));

        b.CurrentTime = TimeSpan.FromSeconds(1.9);
        Assert.InRange(Onset(Read(b, 0.2)), 4800 - 96, 4800 + 96);
    }

    [Fact]
    public void Opus_cut_off_mid_page_plays_up_to_its_last_whole_page()
    {
        using var dir = new TestAudio.TempDir();
        var bytes = File.ReadAllBytes(EncodeOpus(dir, TestAudio.Sine(Rate * 3, 1, Rate, 440)));
        var pages = OggReader.ReadRawPages(bytes);
        var cut = dir.File("cut.opus");
        File.WriteAllBytes(cut, bytes[..(int)(pages[^1].Offset + 40)]); // into the last page
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)pages[0].Offset + 27 + 1 + 10));

        using var reader = OggOpusReader.TryOpen(cut)!;
        var expected = pages[^2].Granule - preSkip;
        Assert.Equal(expected * sizeof(float), reader.Length);
        Assert.Equal(expected, ReadAll(reader).Length);
    }

    [Fact]
    public void Opus_page_that_fails_its_crc_is_skipped()
    {
        using var dir = new TestAudio.TempDir();
        var bytes = File.ReadAllBytes(EncodeOpus(dir, TestAudio.Sine(Rate * 3, 1, Rate, 440)));
        var page = OggReader.ReadRawPages(bytes)[3]; // the second second of audio
        bytes[page.Offset + page.Length - 5] ^= 0x5A;
        var damaged = dir.File("damaged.opus");
        File.WriteAllBytes(damaged, bytes);

        using var reader = OggOpusReader.TryOpen(damaged)!;
        var pcm = ReadAll(reader);
        Assert.InRange(pcm.Length, Rate, Rate * 3 - Rate / 2); // about a second short, and no exception
    }

    /// <summary>A damaged page header doesn't end the recording there: the pages after it are found again.</summary>
    [Fact]
    public void Opus_plays_on_past_a_damaged_page_header()
    {
        using var dir = new TestAudio.TempDir();
        var bytes = File.ReadAllBytes(EncodeOpus(dir, TestAudio.Sine(Rate * 4, 1, Rate, 440)));
        var page = OggReader.ReadRawPages(bytes)[3]; // the second second's page
        bytes[page.Offset] = (byte)'X'; // its capture pattern gone
        var damaged = dir.File("header.opus");
        File.WriteAllBytes(damaged, bytes);

        using var reader = OggOpusReader.TryOpen(damaged)!;
        Assert.InRange(ReadAll(reader).Length, Rate * 5 / 2, Rate * 4); // all but about that one page
    }

    /// <summary>A WAV holding compressed audio (mu-law, ADPCM) goes to Media Foundation, which decodes it.</summary>
    [Fact]
    public void Wav_with_compressed_audio_is_left_to_media_foundation()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("mulaw.wav");
        using (var f = new BinaryWriter(File.Create(path)))
        {
            f.Write("RIFF"u8); f.Write(36 + 8000); f.Write("WAVE"u8);
            f.Write("fmt "u8); f.Write(16); f.Write((short)7); f.Write((short)1); f.Write(8000); f.Write(8000); f.Write((short)1); f.Write((short)8);
            f.Write("data"u8); f.Write(8000); f.Write(new byte[8000]);
        }
        Assert.Null(WavReader.TryOpen(path));
    }

    [Fact]
    public void Ogg_vorbis_is_not_taken_for_opus()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("v.ogg");
        using (var f = File.Create(path))
        {
            var ogg = new OggPageWriter(f, 1);
            ogg.AddPacket("\u0001vorbis\0\0\0\0\u0001D¬\0\0"u8.ToArray(), 0);
            ogg.FlushPage();
        }
        Assert.Null(OggOpusReader.TryOpen(path));
    }

    /// <summary>A take cut off before its header was first updated plays what reached the disk.</summary>
    [Fact]
    public void Wav_plays_what_is_on_disk_when_its_sizes_were_never_written()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("cut.wav");
        var spec = new AudioFormatSpec(AudioFormat.Wav, Rate, 1, 0, BitDepth: 16);
        var enc = Takes.Create(spec, path);
        enc.Start();
        var sine = TestAudio.Sine(Rate / 2, 1, Rate, 440);
        enc.Encode(sine);
        enc.Dispose(); // never finished: within a second, the sizes are still the placeholder

        using var reader = PlaybackSource.Open(path);
        Assert.IsType<WavReader>(reader);
        Assert.Equal(TimeSpan.FromSeconds(0.5), reader.TotalTime);
        var pcm = ReadAll(reader);
        Assert.Equal(sine.Length, pcm.Length);
        Assert.All(Enumerable.Range(0, sine.Length), i => Assert.InRange(pcm[i] - sine[i], -1e-4f, 1e-4f));
    }

    /// <summary>A copy cut short keeps its header's sizes: it plays what is there, and says so.</summary>
    [Fact]
    public void Wav_whose_header_claims_more_than_is_on_disk_plays_what_is_there()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("t.wav");
        var enc = Takes.Create(new AudioFormatSpec(AudioFormat.Wav, Rate, 1, 0, BitDepth: 16), path);
        enc.Start();
        enc.Encode(TestAudio.Sine(Rate * 2, 1, Rate, 440));
        enc.Finish();
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length - Rate * 2)]); // a second short

        using var reader = PlaybackSource.Open(path);
        Assert.Equal(TimeSpan.FromSeconds(1), reader.TotalTime);
        Assert.Equal(Rate, ReadAll(reader).Length);
    }

    [Fact]
    public void Wav_24_bit_seeks_and_reads_back()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("t.wav");
        var spec = new AudioFormatSpec(AudioFormat.Wav, 44100, 2, 0, BitDepth: 24);
        var enc = Takes.Create(spec, path);
        enc.Start();
        var sine = TestAudio.Sine(44100 * 2, 2, 44100, 440);
        enc.Encode(sine);
        enc.Finish();

        using var reader = PlaybackSource.Open(path);
        Assert.Equal(TimeSpan.FromSeconds(2), reader.TotalTime);
        reader.CurrentTime = TimeSpan.FromSeconds(1.5);
        var pcm = Read(reader, 0.01);
        Assert.InRange(pcm[0] - sine[44100 * 3 / 2 * 2], -1e-5f, 1e-5f);
    }

    [Fact]
    public void Other_formats_play_through_media_foundation()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("t.m4a");
        var spec = EncoderCatalog.Probe().For(AudioFormat.M4a).Resolve(new AudioFormatSpec(AudioFormat.M4a, 48000, 1, 128));
        var enc = Takes.Create(spec, path);
        enc.Start();
        enc.Encode(TestAudio.Sine(48000 * 2, 1, 48000, 440));
        enc.Finish();

        using var reader = PlaybackSource.Open(path);
        Assert.IsType<MediaFoundationReader>(reader);
        Assert.InRange(reader.TotalTime.TotalSeconds, 1.95, 2.1);
    }

    /// <summary>A seek is only asked for until the output thread's next read does it.</summary>
    [Fact]
    public void A_seek_is_reported_at_once_and_done_by_the_next_read()
    {
        using var dir = new TestAudio.TempDir();
        using var reader = OggOpusReader.TryOpen(EncodeOpus(dir, TestAudio.Sine(Rate * 3, 1, Rate, 440)))!;
        var feed = new PlaybackFeed(reader);

        feed.Seek(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), feed.Position);
        Assert.Equal(0, reader.Position); // not touched from this thread

        var buf = new float[4800];
        Assert.Equal(4800, feed.Read(buf));
        Assert.Equal(TimeSpan.FromSeconds(2.1), feed.Position);
        Assert.Equal(TimeSpan.FromSeconds(2.1), reader.CurrentTime);
    }

    /// <summary>
    /// Rewrites an Ogg Opus file with audio pages of at most <paramref name="maxBody"/> bytes, so
    /// packets run across pages, as some other writers do. Granules follow the rules: the end of
    /// the last packet a page completes, or -1 if it completes none.
    /// </summary>
    private static byte[] Repaginate(byte[] file, int maxBody)
    {
        var pages = OggReader.ReadPages(file);
        using var output = new MemoryStream();
        output.Write(file, 0, (int)OggReader.ReadRawPages(file)[2].Offset); // the two header pages as they were
        var packets = pages.Skip(2).SelectMany(p => p.Packets).ToList();
        var finalGranule = pages[^1].Granule;
        uint sequence = 2;
        var lacing = new List<byte>();
        var body = new List<byte>();
        long granule = -1;
        var continued = false;

        void Flush(bool last)
        {
            var header = new byte[27 + lacing.Count];
            "OggS"u8.CopyTo(header);
            header[5] = (byte)((continued ? 1 : 0) | (last ? 4 : 0));
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), granule);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(14)));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), sequence++);
            header[26] = (byte)lacing.Count;
            lacing.CopyTo(header, 27);
            var page = header.Concat(body).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggPageWriter.Crc(page));
            output.Write(page);
            lacing.Clear();
            body.Clear();
            granule = -1;
        }

        for (var p = 0; p < packets.Count; p++)
        {
            var packet = packets[p];
            var offset = 0;
            while (true)
            {
                // Lacing: 255-byte pieces, then one shorter piece (possibly empty) that ends it.
                var piece = Math.Min(255, packet.Length - offset);
                if (lacing.Count > 0 && (body.Count + piece > maxBody || lacing.Count == 255))
                {
                    Flush(last: false);
                    continued = offset > 0;
                }
                lacing.Add((byte)piece);
                body.AddRange(packet.AsSpan(offset, piece).ToArray());
                offset += piece;
                if (piece < 255) break;
            }
            granule = p == packets.Count - 1 ? finalGranule : 960L * (p + 1);
        }
        Flush(last: true);
        return output.ToArray();
    }
}
