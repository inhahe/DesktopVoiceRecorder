using System.Buffers.Binary;
using Concentus;
using MediaFoundationReader = NAudio.Wave.MediaFoundationReader;
using WaveFileReader = NAudio.Wave.WaveFileReader;
using VoiceRecorder.Encoders;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Tests;

/// <summary>Every encoder, end to end: write a tone, read the file back, check it says what was written.</summary>
public class EncoderTests
{
    private static long Encode(IPcmEncoder encoder, AudioFormatSpec spec, double seconds, int chunkFrames = 480)
    {
        encoder.Start();
        var total = (long)(spec.SampleRate * seconds);
        long done = 0;
        while (done < total)
        {
            var n = (int)Math.Min(chunkFrames, total - done);
            encoder.Encode(TestAudio.Sine(n, spec.Channels, spec.SampleRate, 440, startFrame: done));
            done += n;
        }
        encoder.Finish();
        return total;
    }

    // --- WAV ------------------------------------------------------------------

    [Theory]
    [InlineData(48000, 1, 16)]
    [InlineData(44100, 2, 16)]
    [InlineData(96000, 2, 24)]
    [InlineData(16000, 1, 24)]
    public void Wav_header_describes_the_audio(int rate, int channels, int bits)
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Wav, rate, channels, 0, bits);
        var path = dir.File("t.wav");
        var frames = Encode(new WavEncoder(spec, path), spec, 1.3, chunkFrames: 333);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        var dataBytes = frames * channels * bits / 8;
        var chunks = TestAudio.RiffChunks(bytes);
        Assert.Equal(["JUNK", "fmt ", "data"], chunks.Select(c => c.Id).ToArray());
        var data = chunks.Single(c => c.Id == "data");
        Assert.Equal((uint)dataBytes, data.Size);
        Assert.Equal(bytes.Length - 8, (long)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal(data.Offset + dataBytes + (dataBytes & 1), bytes.Length);

        // Independent reader: NAudio's WaveFileReader understands JUNK and EXTENSIBLE.
        using var reader = new WaveFileReader(path);
        Assert.Equal(rate, reader.WaveFormat.SampleRate);
        Assert.Equal(channels, reader.WaveFormat.Channels);
        Assert.Equal(bits, reader.WaveFormat.BitsPerSample);
        Assert.Equal(frames, reader.SampleCount);
    }

    [Fact]
    public void Wav_never_finished_still_has_a_usable_header()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Wav, 8000, 1, 0, 16);
        var path = dir.File("cut.wav");
        var enc = new WavEncoder(spec, path);
        enc.Start();

        // Before the first refresh: sizes marked unknown.
        enc.Encode(TestAudio.Sine(4000, 1, 8000, 440));
        var early = ReadShared(path);
        Assert.Equal(WavHeader.UnknownSize, BinaryPrimitives.ReadUInt32LittleEndian(early.AsSpan(4)));
        Assert.Equal(WavHeader.UnknownSize, TestAudio.RiffChunks(early).Single(c => c.Id == "data").Size);

        // After 2.5 s with no Finish: the header holds the size as of the last refresh (>= 2 s).
        enc.Encode(TestAudio.Sine(16000, 1, 8000, 440));
        var later = ReadShared(path);
        var declared = TestAudio.RiffChunks(later).Single(c => c.Id == "data").Size;
        Assert.InRange(declared, 2u * 8000 * 2, 2.5 * 8000 * 2);
        Assert.Equal(WavHeader.Length(16) - 8 + declared, BinaryPrimitives.ReadUInt32LittleEndian(later.AsSpan(4)));
        enc.Dispose(); // the "crash": never finished
    }

    private static byte[] ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var b = new byte[f.Length];
        f.ReadExactly(b);
        return b;
    }

    [Fact]
    public void Wav_header_switches_to_rf64_past_4_GB()
    {
        const long data = 5L * 1024 * 1024 * 1024;
        var h = WavHeader.Build(48000, 2, 24, data);
        Assert.Equal("RF64", System.Text.Encoding.ASCII.GetString(h, 0, 4));
        Assert.Equal(WavHeader.UnknownSize, BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4)));
        Assert.Equal("ds64", System.Text.Encoding.ASCII.GetString(h, 12, 4));
        Assert.Equal((ulong)(h.Length - 8 + data), BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(20)));
        Assert.Equal((ulong)data, BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(28)));
        Assert.Equal((ulong)(data / 6), BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(36)));
        Assert.Equal(WavHeader.UnknownSize, BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(h.Length - 4)));
        // Same length as the RIFF header it replaces, so it can be rewritten in place.
        Assert.Equal(WavHeader.Build(48000, 2, 24, 1000).Length, h.Length);
    }

    [Fact]
    public void Wav_odd_data_gets_a_pad_byte()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Wav, 8000, 1, 0, 24);
        var path = dir.File("odd.wav");
        var enc = new WavEncoder(spec, path);
        enc.Start();
        enc.Encode(TestAudio.Sine(3, 1, 8000, 440)); // 9 bytes
        enc.Finish();
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(WavHeader.Length(24) + 10, bytes.Length);
        Assert.Equal(9u, TestAudio.RiffChunks(bytes).Single(c => c.Id == "data").Size);
    }

    // --- Takes ---------------------------------------------------------------

    [Fact]
    public void A_failed_take_keeps_what_it_captured()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Wav, 8000, 1, 0, 16);
        var path = dir.File("partial.wav");
        var enc = new WavEncoder(spec, path);
        enc.Start();
        enc.Encode(TestAudio.Sine(800, 1, 8000, 440));
        var failure = new IOException("read error");

        Assert.Same(failure, Takes.End(enc, failure, capturedFrames: 800));
        Assert.True(File.Exists(path));
        Assert.Equal(1600u, TestAudio.RiffChunks(File.ReadAllBytes(path)).Single(c => c.Id == "data").Size);
    }

    [Fact]
    public void A_take_that_failed_before_capturing_anything_is_discarded()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Wav, 8000, 1, 0, 16);
        var path = dir.File("empty.wav");
        var enc = new WavEncoder(spec, path);
        enc.Start();
        var failure = new IOException("no audio");
        Assert.Same(failure, Takes.End(enc, failure, capturedFrames: 0));
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// A take that captured nothing is discarded, error or not, in every format. Media Foundation
    /// refuses to finalise a file with no samples, which used to leave a broken .m4a behind.
    /// </summary>
    [Theory]
    [InlineData(AudioFormat.Wav)]
    [InlineData(AudioFormat.Opus)]
    [InlineData(AudioFormat.M4a)]
    [InlineData(AudioFormat.Wma)]
    public void A_take_with_nothing_captured_is_discarded_cleanly(AudioFormat format)
    {
        using var dir = new TestAudio.TempDir();
        var spec = EncoderCatalog.Probe().For(format).Resolve(new AudioFormatSpec(format, 48000, 1, 128));
        var path = dir.File("empty." + format.Extension());
        var enc = Takes.Create(spec, path);
        enc.Start();
        Assert.Null(Takes.End(enc, null, 0));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Finishing_twice_does_nothing_the_second_time()
    {
        using var dir = new TestAudio.TempDir();
        foreach (var format in new[] { AudioFormat.Wav, AudioFormat.Opus, AudioFormat.M4a })
        {
            var spec = format == AudioFormat.Opus
                ? new AudioFormatSpec(format, 48000, 1, 64)
                : new AudioFormatSpec(format, 48000, 1, 128);
            var path = dir.File("twice." + format.Extension());
            var enc = Takes.Create(spec, path);
            Encode(enc, spec, 0.5);
            var length = new FileInfo(path).Length;
            enc.Finish();
            Assert.Equal(length, new FileInfo(path).Length);
        }
    }

    // --- Ogg / Opus ------------------------------------------------------------

    [Fact]
    public void Ogg_crc_matches_the_reference_value()
    {
        // Ogg's CRC is CRC-32/CKSUM (poly 0x04C11DB7, init 0, unreflected) without the final XOR.
        // CKSUM's published check value for "123456789" is 0x765E7680; un-XORed, 0x89A1897F.
        Assert.Equal(0x765E7680u ^ 0xFFFFFFFFu, OggPageWriter.Crc("123456789"u8));
    }

    [Theory]
    [InlineData(48000, 2, 96)]
    [InlineData(48000, 1, 32)]
    [InlineData(16000, 1, 24)]
    [InlineData(8000, 1, 16)]
    [InlineData(24000, 2, 64)]
    public void Opus_decodes_to_exactly_what_was_captured(int rate, int channels, int kbps)
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Opus, rate, channels, kbps);
        var path = dir.File("t.opus");
        var frames = Encode(new OggOpusEncoder(spec, path), spec, 2.37, chunkFrames: 441);

        var pages = OggReader.ReadPages(File.ReadAllBytes(path));
        Assert.All(pages, p => Assert.True(p.CrcOk));
        Assert.Equal(0x02, pages[0].Flags & 0x02);
        Assert.Equal(0x04, pages[^1].Flags & 0x04);
        Assert.Equal(Enumerable.Range(0, pages.Count).Select(i => (uint)i), pages.Select(p => p.Sequence));
        Assert.Single(pages.Select(p => p.Serial).Distinct());
        // Granules never go backwards.
        for (var i = 1; i < pages.Count; i++) Assert.True(pages[i].Granule >= pages[i - 1].Granule);

        var head = pages[0].Packets.Single();
        Assert.Equal("OpusHead", System.Text.Encoding.ASCII.GetString(head, 0, 8));
        Assert.Equal(channels, head[9]);
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
        Assert.Equal((uint)rate, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12)));
        Assert.Equal("OpusTags", System.Text.Encoding.ASCII.GetString(pages[1].Packets.Single(), 0, 8));

        // The final granule trims to exactly the captured length (in 48 kHz units).
        Assert.Equal(frames * (48000 / rate), pages[^1].Granule - preSkip);

        // Decode everything at 48 kHz and check the tone survived where it should be.
        var decoder = OpusCodecFactory.CreateDecoder(48000, channels);
        var pcm = new List<float>();
        var buf = new float[5760 * channels];
        foreach (var packet in pages.Skip(2).SelectMany(p => p.Packets))
        {
            var n = decoder.Decode(packet, buf, 5760);
            pcm.AddRange(buf.AsSpan(0, n * channels).ToArray());
        }
        var decodedFrames = pcm.Count / channels;
        Assert.True(decodedFrames >= pages[^1].Granule, "packets must cover the final granule");
        var trimmed = pcm.Skip(preSkip * channels).Take((int)(frames * (48000 / rate)) * channels).ToArray();
        var rms = Math.Sqrt(trimmed.Skip(trimmed.Length / 4).Take(trimmed.Length / 2).Average(v => v * (double)v));
        Assert.InRange(rms, 0.25, 0.45); // a 0.5-amplitude sine has RMS 0.354
    }

    [Fact]
    public void Opus_never_finished_is_readable_up_to_its_last_page()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Opus, 48000, 1, 64);
        var path = dir.File("cut.opus");
        var enc = new OggOpusEncoder(spec, path);
        enc.Start();
        for (var i = 0; i < 25; i++) enc.Encode(TestAudio.Sine(4800, 1, 48000, 440, startFrame: i * 4800L)); // 2.5 s
        var pages = OggReader.ReadPages(ReadShared(path));
        Assert.All(pages, p => Assert.True(p.CrcOk));
        Assert.True(pages[^1].Granule >= 2 * 48000, "about a second per page, so at least 2 s is on disk");
        enc.Dispose();
    }

    [Fact]
    public void Opus_rejects_rates_it_cannot_encode()
    {
        using var dir = new TestAudio.TempDir();
        var enc = new OggOpusEncoder(new AudioFormatSpec(AudioFormat.Opus, 44100, 1, 64), dir.File("x.opus"));
        Assert.Throws<ArgumentException>(enc.Start);
    }

    // --- Media Foundation --------------------------------------------------------

    [Fact]
    public void Media_foundation_offers_aac_and_wma()
    {
        var catalog = EncoderCatalog.Probe();
        var aac = catalog.For(AudioFormat.M4a);
        var wma = catalog.For(AudioFormat.Wma);
        Assert.True(aac.IsAvailable, aac.UnavailableReason);
        Assert.True(wma.IsAvailable, wma.UnavailableReason);
        Assert.Contains(44100, aac.SampleRates(1));
        Assert.Contains(48000, aac.SampleRates(2));
        Assert.Contains(128, aac.Bitrates(44100, 1));
        Assert.Contains(44100, wma.SampleRates(2));
    }

    [Theory]
    [InlineData(AudioFormat.M4a, 44100, 1, 128)]
    [InlineData(AudioFormat.M4a, 48000, 2, 192)]
    [InlineData(AudioFormat.Wma, 44100, 2, 128)]
    public void Media_foundation_files_read_back_at_the_right_length(AudioFormat format, int rate, int channels, int kbps)
    {
        using var dir = new TestAudio.TempDir();
        var catalog = EncoderCatalog.Probe();
        var spec = catalog.For(format).Resolve(new AudioFormatSpec(format, rate, channels, kbps));
        var path = dir.File("t." + format.Extension());
        var frames = Encode(new MediaFoundationEncoder(spec, path), spec, 3.0);
        AssertReadsBack(path, spec, frames);
    }

    /// <summary>
    /// Every mode the pickers can offer must actually encode, at the rate it claims. Windows'
    /// encoders enumerate their own types, but the Android app learned the hard way that a codec's
    /// claims are worth checking.
    /// </summary>
    [Theory]
    [InlineData(AudioFormat.M4a)]
    [InlineData(AudioFormat.Wma)]
    public void Every_enumerated_mode_encodes(AudioFormat format)
    {
        using var dir = new TestAudio.TempDir();
        var caps = EncoderCatalog.Probe().For(format);
        Assert.NotEmpty(caps.Modes);
        var i = 0;
        foreach (var mode in caps.Modes)
        {
            var spec = new AudioFormatSpec(format, mode.SampleRate, mode.Channels, mode.BitrateKbps);
            var path = dir.File($"m{i++}.{format.Extension()}");
            var frames = Encode(new MediaFoundationEncoder(spec, path), spec, 1.0, chunkFrames: 1000);
            AssertReadsBack(path, spec, frames);
        }
    }

    private static void AssertReadsBack(string path, AudioFormatSpec spec, long frames)
    {
        using var reader = new MediaFoundationReader(path);
        Assert.Equal(spec.SampleRate, reader.WaveFormat.SampleRate);
        Assert.Equal(spec.Channels, reader.WaveFormat.Channels);
        var seconds = (double)frames / spec.SampleRate;
        Assert.InRange(reader.TotalTime.TotalSeconds, seconds - 0.1, seconds + 0.15);
    }
}

/// <summary>The recordings list reads lengths straight from the files.</summary>
public class RecordingInfoTests
{
    private static string Write(TestAudio.TempDir dir, AudioFormatSpec spec, double seconds, bool finish = true)
    {
        var path = dir.File("len." + spec.Format.Extension());
        var enc = Takes.Create(spec, path);
        enc.Start();
        var frames = (int)(spec.SampleRate * seconds);
        for (var done = 0; done < frames; done += 4800)
            enc.Encode(TestAudio.Sine(Math.Min(4800, frames - done), spec.Channels, spec.SampleRate, 440, startFrame: done));
        if (finish) enc.Finish();
        else enc.Dispose();
        return path;
    }

    [Fact]
    public void Wav_length()
    {
        using var dir = new TestAudio.TempDir();
        var path = Write(dir, new AudioFormatSpec(AudioFormat.Wav, 48000, 2, 0, 24), 2.5);
        Assert.Equal(2.5, Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Wav_never_finished_is_measured_from_the_file()
    {
        using var dir = new TestAudio.TempDir();
        // 0.5 s: before the first header refresh, so the sizes still read "unknown".
        var path = Write(dir, new AudioFormatSpec(AudioFormat.Wav, 16000, 1, 0, 16), 0.5, finish: false);
        Assert.Equal(0.5, Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 2);
    }

    [Fact]
    public void Opus_length_excludes_the_pre_skip()
    {
        using var dir = new TestAudio.TempDir();
        var path = Write(dir, new AudioFormatSpec(AudioFormat.Opus, 16000, 1, 32), 3.2);
        Assert.Equal(3.2, Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Media_foundation_formats_are_measured_too()
    {
        using var dir = new TestAudio.TempDir();
        var spec = EncoderCatalog.Probe().For(AudioFormat.Wma).Resolve(new AudioFormatSpec(AudioFormat.Wma, 44100, 2, 128));
        var path = Write(dir, spec, 2.0);
        Assert.InRange(Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 1.95, 2.15);
    }

    /// <summary>How long a file plays, found by decoding all of it.</summary>
    private static double Decoded(NAudio.Wave.WaveStream reader)
    {
        var buffer = new byte[65536];
        long bytes = 0;
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0) bytes += n;
        return (double)bytes / reader.WaveFormat.AverageBytesPerSecond;
    }

    /// <summary>
    /// A 6 s WMA take cut off mid-way: encoded, then released unfinished once its writer has put a
    /// second's worth on disk. The writer works from a thread of its own, behind the encoding, and
    /// under load a release straight after encoding finds nothing written yet (a file Media
    /// Foundation can't open at all), which no recording would leave.
    /// </summary>
    private static string CutOffWma(TestAudio.TempDir dir, AudioFormatSpec spec)
    {
        var path = dir.File("cut.wma");
        var enc = Takes.Create(spec, path);
        enc.Start();
        var frames = spec.SampleRate * 6;
        for (var done = 0; done < frames; done += 4800)
            enc.Encode(TestAudio.Sine(Math.Min(4800, frames - done), spec.Channels, spec.SampleRate, 440, startFrame: done));
        var promised = 2048 + spec.BitrateKbps * 1000 / 8; // the header, and a second of audio
        var deadline = Environment.TickCount64 + 10000;
        while (TestAudio.LengthOnDisk(path) < promised && Environment.TickCount64 < deadline) Thread.Sleep(20);
        enc.Dispose();
        return path;
    }

    /// <summary>
    /// A WMA whose take was cut off keeps the header written at the start, which gives no length,
    /// and Media Foundation calls it 0 long; its packets say how long it plays.
    /// </summary>
    [Theory]
    [InlineData(44100, 2, 128)]
    [InlineData(16000, 1, 16)]
    public void A_wma_cut_off_mid_take_is_measured_from_its_packets(int rate, int channels, int kbps)
    {
        using var dir = new TestAudio.TempDir();
        var spec = EncoderCatalog.Probe().For(AudioFormat.Wma).Resolve(new AudioFormatSpec(AudioFormat.Wma, rate, channels, kbps));
        var path = CutOffWma(dir, spec);
        double plays;
        using (var reader = new NAudio.Wave.MediaFoundationReader(path))
        {
            Assert.Equal(TimeSpan.Zero, reader.TotalTime); // what the list showed: 0:00
            plays = Decoded(reader);
        }
        Assert.InRange(plays, 1, 5.9); // cut off: the writer still held the rest

        Assert.Equal(plays, Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 0.01);

        // The player knows the length too, and seeks in it; closing it lets go of the file.
        using (var source = Playback.PlaybackSource.Open(path))
        {
            Assert.Equal(plays, source.TotalTime.TotalSeconds, 0.01);
            source.CurrentTime = TimeSpan.FromSeconds(1);
            Assert.Equal(plays - 1, Decoded(source), 0.05);
        }
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using var check = new MediaFoundationReader(path);
        Assert.Equal(0, check.Length); // the file itself is as it was
    }

    /// <summary>
    /// One ASF packet as a writer that splits objects across packets lays it out: one payload, at
    /// offset 0 of an object <paramref name="objectSize"/> long, presented at 5 s (5000 ms, preroll
    /// included) and lasting 300 ms.
    /// </summary>
    private static byte[] AsfPacket(uint objectSize, int payload = 20)
    {
        var p = new List<byte> { 0x82, 0, 0, 0x00, 0x5D }; // error correction (2 bytes); no length fields; field sizes
        p.AddRange(BitConverter.GetBytes(4700u)); // send time
        p.AddRange(BitConverter.GetBytes((ushort)300)); // duration
        p.Add(0x81); // stream 1, a key frame
        p.Add(7); // object number
        p.AddRange(BitConverter.GetBytes(0u)); // offset into the object
        p.Add(8); // replicated data: the object's size and time
        p.AddRange(BitConverter.GetBytes(objectSize));
        p.AddRange(BitConverter.GetBytes(5000u));
        p.AddRange(new byte[payload]);
        return p.ToArray();
    }

    /// <summary>
    /// An object whose rest was never written (a cut in a file that splits objects) doesn't decode:
    /// the audio ends where it would have begun, not after it.
    /// </summary>
    [Fact]
    public void An_asf_object_cut_off_ends_the_audio_where_it_begins()
    {
        Assert.Equal((5300L, 5000L), Files.AsfPackets.EndOf(AsfPacket(objectSize: 20)));
        Assert.Equal((5000L, 5000L), Files.AsfPackets.EndOf(AsfPacket(objectSize: 64)));
    }

    /// <summary>A crash can leave zeros where the last packets should be: the length comes from the last packet that reads.</summary>
    [Fact]
    public void A_wma_ending_in_zeros_is_measured_to_its_last_real_packet()
    {
        using var dir = new TestAudio.TempDir();
        var spec = EncoderCatalog.Probe().For(AudioFormat.Wma).Resolve(new AudioFormatSpec(AudioFormat.Wma, 16000, 1, 16));
        var path = CutOffWma(dir, spec);
        var length = Files.RecordingInfo.Duration(path)!.Value;
        using (var f = new FileStream(path, FileMode.Append)) f.Write(new byte[4096]);
        Assert.Equal(length, Files.RecordingInfo.Duration(path));
    }

    [Fact]
    public void Garbage_is_unknown_rather_than_an_error()
    {
        using var dir = new TestAudio.TempDir();
        var path = dir.File("junk.wav");
        File.WriteAllText(path, "not audio at all");
        Assert.Null(Files.RecordingInfo.Duration(path));
        Assert.Null(Files.RecordingInfo.Duration(dir.File("missing.opus")));
    }
}

public class RecordingInfoRobustnessTests
{
    /// <summary>
    /// The bytes "OggS" can turn up after the last real page (damage, or a cut-off write). The
    /// length must come from the last page whose CRC checks out, and a bogus granule must never
    /// throw: one such file used to stop the recordings list measuring every file after it.
    /// </summary>
    [Fact]
    public void A_fake_page_after_the_last_real_one_is_ignored()
    {
        using var dir = new TestAudio.TempDir();
        var spec = new AudioFormatSpec(AudioFormat.Opus, 48000, 1, 64);
        var path = dir.File("damaged.opus");
        var enc = new OggOpusEncoder(spec, path);
        enc.Start();
        for (var i = 0; i < 20; i++) enc.Encode(TestAudio.Sine(4800, 1, 48000, 440, startFrame: i * 4800L)); // 2 s
        enc.Finish();

        var junk = new byte[64];
        "OggS"u8.CopyTo(junk);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(junk.AsSpan(6), long.MaxValue / 2); // absurd granule
        using (var f = new FileStream(path, FileMode.Append)) f.Write(junk);

        Assert.Equal(2.0, Files.RecordingInfo.Duration(path)!.Value.TotalSeconds, 2);
    }
}
