using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using VoiceRecorder.Audio;
using VoiceRecorder.Formats;
using VoiceRecorder.Interop;

namespace VoiceRecorder.Encoders;

/// <summary>
/// AAC in MP4 (.m4a) and Windows Media Audio in ASF (.wma), through Windows' own Media Foundation
/// encoders and a sink writer fed one captured buffer at a time.
/// </summary>
/// <remarks>
/// The encoder's output type is one of the types it enumerates itself (see
/// <see cref="MediaFoundationTypes"/>), used as it comes: a WMA type carries codec private data
/// that a hand-built type would lack. Input is 16-bit PCM at the same rate and channel count; neither
/// encoder resamples, which is why the capture engine converts to the recording's rate first.
/// An .m4a is written as fragmented MP4, a fragment about every third of a second, so one cut off
/// before <see cref="Finish"/> (the process killed) still plays up to its last fragment; Finish
/// then rewrites it as a plain MP4 (<see cref="Mp4Remux"/>), the layout every player reads.
/// </remarks>
public sealed class MediaFoundationEncoder(AudioFormatSpec spec, string path) : IPcmEncoder
{
    private const long HnsPerSecond = 10_000_000;

    private IMFSinkWriter? _writer;
    private int _stream;
    private long _frames;
    private byte[] _pcm = [];

    public string Path { get; } = path;

    public void Start()
    {
        MF.EnsureStarted();
        var (subtype, container) = MediaFoundationTypes.Profile(spec.Format);
        var output = MediaFoundationTypes.FindOutputType(subtype, spec)
            ?? throw new NotSupportedException($"Windows' {spec.Format.DisplayName()} encoder doesn't accept {spec.Summary()}.");
        IMFAttributes? attributes = null;
        IMFMediaType? input = null;
        IMFSinkWriter? writer = null;
        try
        {
            MF.MFCreateAttributes(out attributes, 1);
            var key = MediaFoundationAttributes.MF_TRANSCODE_CONTAINERTYPE;
            attributes.SetGUID(ref key, ref container);
            MF.MFCreateSinkWriterFromURL(Path, IntPtr.Zero, attributes, out writer);
            writer.AddStream(output, out _stream);
            input = MediaFoundationTypes.Pcm16(spec.SampleRate, spec.Channels);
            writer.SetInputMediaType(_stream, input, null);
            writer.BeginWriting();
            _writer = writer;
            writer = null;
        }
        finally
        {
            MF.Release(writer);
            MF.Release(input);
            MF.Release(attributes);
            MF.Release(output);
        }
    }

    public void Encode(ReadOnlySpan<float> interleaved)
    {
        var writer = _writer ?? throw new InvalidOperationException("Encoder not started.");
        var frames = interleaved.Length / spec.Channels;
        if (frames == 0) return;
        var bytes = interleaved.Length * 2;
        if (_pcm.Length < bytes) _pcm = new byte[Math.Max(bytes, _pcm.Length * 2)];
        SampleConvert.ToPcm16(interleaved, _pcm);

        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            MF.MFCreateMemoryBuffer(bytes, out buffer);
            buffer.Lock(out var ptr, out _, out _);
            try { Marshal.Copy(_pcm, 0, ptr, bytes); }
            finally { buffer.Unlock(); }
            buffer.SetCurrentLength(bytes);

            MF.MFCreateSample(out sample);
            sample.AddBuffer(buffer);
            // Times from the frame count, never accumulated durations, so rounding can't drift.
            var start = _frames * HnsPerSecond / spec.SampleRate;
            var end = (_frames + frames) * HnsPerSecond / spec.SampleRate;
            sample.SetSampleTime(start);
            sample.SetSampleDuration(end - start);
            writer.WriteSample(_stream, sample);
            _frames += frames;
        }
        finally
        {
            MF.Release(sample);
            MF.Release(buffer);
        }
    }

    public void Finish() => Finish(rewrite: true);

    /// <summary>Finalises without the rewrite as plain MP4: the fragmented file plays as it is.</summary>
    public void FinishQuickly() => Finish(rewrite: false);

    private void Finish(bool rewrite)
    {
        var writer = _writer;
        if (writer is null) return;
        _writer = null;
        try
        {
            writer.DoFinalize();
        }
        finally
        {
            MF.Release(writer);
        }
        if (!rewrite || spec.Format != AudioFormat.M4a) return;
        var recorded = TimeSpan.FromSeconds((double)_frames / spec.SampleRate);
        if (Mp4Remux.ToPlain(Path, recorded, spec.SampleRate) is { } problem)
            AppLog.Error($"Left {Path} as fragmented MP4, which plays in fewer players: {problem}");
    }

    public void Abort()
    {
        MF.Release(_writer);
        _writer = null;
        try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        MF.Release(_writer);
        _writer = null;
    }
}

/// <summary>What Windows' AAC and WMA encoders accept, read from the encoders themselves.</summary>
internal static class MediaFoundationTypes
{
    /// <summary>One output type an encoder enumerates.</summary>
    /// <param name="PayloadType">MF_MT_AAC_PAYLOAD_TYPE: 0 raw (what MP4 holds), 1 ADTS; -1 for non-AAC.</param>
    /// <param name="ProfileLevel">MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION; -1 for non-AAC.</param>
    public readonly record struct OutputType(
        int SampleRate, int Channels, int AverageBytesPerSecond, int BitsPerSample, int PayloadType, int ProfileLevel)
    {
        public int BitrateKbps => (int)Math.Round(AverageBytesPerSecond * 8 / 1000.0);
    }

    /// <summary>
    /// Whether this app offers an enumerated type. The encoders list more than a recorder should:
    /// <list type="bullet">
    /// <item>AAC: only raw-payload AAC-LC (profile levels 0x28-0x2B). The ADTS types are for .aac
    /// streams, not MP4. The HE-AAC types (0x2C and up) play back through Windows' own decoder at
    /// half their rate without the high band, and HE-AAC v2 as mono, so a file would sound wrong
    /// in Windows' own player.</item>
    /// <item>WMA: constant-bitrate types only. The encoder also lists a quality-based VBR type
    /// whose nominal 16 bytes/s says nothing about its size.</item>
    /// <item>Both: mono or stereo, 16-bit.</item>
    /// </list>
    /// </summary>
    public static bool IsOffered(AudioFormat format, OutputType t)
    {
        if (t.Channels is not (1 or 2) || t.BitsPerSample is not (16 or 0) || t.SampleRate <= 0) return false;
        return format switch
        {
            AudioFormat.M4a => t.PayloadType == 0 && t.ProfileLevel is >= 0x28 and <= 0x2B && t.BitrateKbps > 0,
            AudioFormat.Wma => t.BitrateKbps >= 4,
            _ => false,
        };
    }

    /// <summary>The encoder subtype and container for a Media Foundation format.</summary>
    public static (Guid Subtype, Guid Container) Profile(AudioFormat format) => format switch
    {
        // Fragmented while recording, so a take cut off by a crash still plays; made plain when finished.
        AudioFormat.M4a => (AudioSubtypes.MFAudioFormat_AAC, TranscodeContainerTypes.MFTranscodeContainerType_FMPEG4),
        AudioFormat.Wma => (AudioSubtypes.MFAudioFormat_WMAudioV8, TranscodeContainerTypes.MFTranscodeContainerType_ASF),
        _ => throw new ArgumentOutOfRangeException(nameof(format), "Not a Media Foundation format."),
    };

    /// <summary>
    /// The capabilities of a Media Foundation format on this machine: the mono and stereo 16-bit
    /// types its encoder enumerates. An encoder that can't be found yields an unavailable format.
    /// </summary>
    public static FormatCapabilities Capabilities(AudioFormat format)
    {
        try
        {
            MF.EnsureStarted();
            var modes = Enumerate(Profile(format).Subtype)
                .Where(t => IsOffered(format, t))
                .Select(t => new EncoderMode(t.SampleRate, t.Channels, t.BitrateKbps));
            return new FormatCapabilities(format, modes, $"Windows has no {format.DisplayName()} encoder installed.");
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new FormatCapabilities(format, [], $"Windows' {format.DisplayName()} encoder isn't available ({e.Message}).");
        }
    }

    public static List<OutputType> Enumerate(Guid subtype)
    {
        var result = new List<OutputType>();
        ForEachType(subtype, type =>
        {
            result.Add(Describe(type));
            return false;
        });
        return result;
    }

    /// <summary>
    /// The encoder's own type for <paramref name="spec"/>: the exact rate and channel count, at the
    /// bitrate closest to the one asked for. The caller owns (and releases) the returned object.
    /// </summary>
    public static IMFMediaType? FindOutputType(Guid subtype, AudioFormatSpec spec)
    {
        IMFMediaType? best = null;
        var bestDistance = int.MaxValue;
        ForEachType(subtype, type =>
        {
            var t = Describe(type);
            if (!IsOffered(spec.Format, t) || t.SampleRate != spec.SampleRate || t.Channels != spec.Channels) return false;
            var distance = Math.Abs(t.BitrateKbps - spec.BitrateKbps);
            if (distance >= bestDistance) return false;
            MF.Release(best);
            best = type;
            bestDistance = distance;
            return true; // kept: don't release it
        });
        return best;
    }

    /// <summary>
    /// Calls <paramref name="visit"/> for each enumerated output type, releasing each one unless the
    /// visitor returns true to keep it.
    /// </summary>
    private static void ForEachType(Guid subtype, Func<IMFMediaType, bool> visit)
    {
        MF.EnsureStarted();
        MF.MFTranscodeGetAudioOutputAvailableTypes(ref subtype, MF.EncoderEnumFlags, null, out var collection);
        try
        {
            collection.GetElementCount(out var count);
            for (var i = 0; i < count; i++)
            {
                collection.GetElement(i, out var element);
                if (element is not IMFMediaType type)
                {
                    MF.Release(element);
                    continue;
                }
                if (!visit(type)) MF.Release(type);
            }
        }
        finally
        {
            MF.Release(collection);
        }
    }

    private static OutputType Describe(IMFMediaType type) => new(
        Get(type, MediaFoundationAttributes.MF_MT_AUDIO_SAMPLES_PER_SECOND, 0),
        Get(type, MediaFoundationAttributes.MF_MT_AUDIO_NUM_CHANNELS, 0),
        Get(type, MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 0),
        Get(type, MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, 0),
        Get(type, MediaFoundationAttributes.MF_MT_AAC_PAYLOAD_TYPE, -1),
        Get(type, MediaFoundationAttributes.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, -1));

    private static int Get(IMFMediaType type, Guid key, int missing)
    {
        try
        {
            type.GetUINT32(ref key, out var value);
            return value;
        }
        catch (COMException)
        {
            return missing; // MF_E_ATTRIBUTENOTFOUND
        }
    }

    /// <summary>A 16-bit interleaved PCM type: what both encoders take as input.</summary>
    public static IMFMediaType Pcm16(int sampleRate, int channels)
    {
        MF.MFCreateMediaType(out var t);
        Set(t, MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Audio);
        Set(t, MediaFoundationAttributes.MF_MT_SUBTYPE, AudioSubtypes.MFAudioFormat_PCM);
        Set(t, MediaFoundationAttributes.MF_MT_AUDIO_NUM_CHANNELS, channels);
        Set(t, MediaFoundationAttributes.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
        Set(t, MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        Set(t, MediaFoundationAttributes.MF_MT_AUDIO_BLOCK_ALIGNMENT, channels * 2);
        Set(t, MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * channels * 2);
        Set(t, MediaFoundationAttributes.MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
        return t;
    }

    private static void Set(IMFMediaType t, Guid key, int value) => t.SetUINT32(ref key, value);

    private static void Set(IMFMediaType t, Guid key, Guid value) => t.SetGUID(ref key, ref value);
}
