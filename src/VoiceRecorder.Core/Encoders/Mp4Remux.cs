using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using VoiceRecorder.Files;
using VoiceRecorder.Interop;

namespace VoiceRecorder.Encoders;

/// <summary>
/// Rewrites a fragmented MP4 as a plain one, with one index for the whole file, copying the
/// encoded audio as it is. An .m4a is recorded in fragments so that a take cut off by a crash still
/// plays; once finished, it is given the layout every player reads.
/// </summary>
internal static class Mp4Remux
{
    /// <summary>How far the copy's length may differ from the samples copied before it is rejected.</summary>
    private static readonly TimeSpan LengthTolerance = TimeSpan.FromMilliseconds(50);

    /// <summary>Free space to leave on the drive beyond the copy itself.</summary>
    private const long SpareBytes = 64L << 20;

    /// <summary>
    /// Replaces the fragmented MP4 at <paramref name="path"/> with a plain one of the same audio.
    /// The copy is written beside it and replaces it only once it is finished and as long; on any
    /// failure the fragmented file stays, and it plays too (in Windows and in ffmpeg-based players).
    /// It needs room for the copy, and gives up past a time limit set by the file's size: Media
    /// Foundation can wait for ever when writing fails, and finishing a take mustn't. Waits on the
    /// drive: call it where the take is finished, not on the UI thread.
    /// </summary>
    /// <returns>Why it didn't, or null.</returns>
    public static string? ToPlain(string path)
    {
        var size = new FileInfo(path).Length;
        var free = StorageInfo.FreeBytes(Path.GetDirectoryName(path)!);
        if (free < size + SpareBytes) return $"only {StorageInfo.FormatBytes(free)} free, too little for the copy";
        // Copying runs at hundreds of MB/s; this allows for a slow share and a stalled moment.
        return ToPlain(path, Copy, TimeSpan.FromSeconds(30 + size / (1 << 20)));
    }

    /// <summary>
    /// Runs <paramref name="copy"/> on a thread of its own and waits for it up to <paramref name="limit"/>;
    /// past that, tells it it has been given up on (its second argument) and returns.
    /// </summary>
    internal static string? ToPlain(string path, Func<string, Func<bool>, string?> copy, TimeSpan limit)
    {
        var abandoned = 0;
        var work = Task.Factory.StartNew(() => copy(path, () => Volatile.Read(ref abandoned) == 1),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (work.Wait(limit)) return work.Result;
        }
        catch (AggregateException e)
        {
            return e.InnerException?.Message ?? e.Message;
        }
        Volatile.Write(ref abandoned, 1); // should it ever finish, it leaves the file as it is
        return $"it didn't finish within {limit.TotalSeconds:F0} s";
    }

    /// <summary>Writes the plain copy and puts it in place of <paramref name="path"/>, unless <paramref name="abandoned"/> by then.</summary>
    private static string? Copy(string path, Func<bool> abandoned)
    {
        var temp = path + ".remux";
        IMFSourceReader? reader = null;
        IMFMediaType? type = null;
        IMFAttributes? attributes = null;
        IMFSinkWriter? writer = null;
        var output = IntPtr.Zero;
        try
        {
            MF.EnsureStarted();
            MF.MFCreateSourceReaderFromURL(path, null, out reader);
            reader.SetStreamSelection(MF.AllStreams, false);
            reader.SetStreamSelection(MF.FirstAudioStream, true);
            reader.GetNativeMediaType(MF.FirstAudioStream, 0, out type); // the encoded type: no decoder

            // Media Foundation takes a file it can't write without a word, then waits for ever for
            // the sink (in WriteSample or Finalize): one that can't even be created fails here instead.
            using (File.Create(temp)) { }
            MF.MFCreateFile(MF.AccessWrite, MF.OpenReplacing, 0, temp, out output);
            MF.MFCreateAttributes(out attributes, 1);
            var key = MediaFoundationAttributes.MF_TRANSCODE_CONTAINERTYPE;
            var container = TranscodeContainerTypes.MFTranscodeContainerType_MPEG4;
            attributes.SetGUID(ref key, ref container);
            MF.MFCreateSinkWriterFromURL(temp, output, attributes, out writer);
            writer.AddStream(type, out var stream);
            writer.SetInputMediaType(stream, type, null); // the same type in and out: copied, not encoded
            writer.BeginWriting();

            long end = 0; // 100 ns units
            while (true)
            {
                reader.ReadSample(MF.FirstAudioStream, 0, out _, out var flags, out var time, out var sample);
                if ((flags & MF.ReadError) != 0) throw new InvalidDataException("Media Foundation couldn't read the recording back.");
                if (sample is not null)
                {
                    try
                    {
                        sample.GetSampleDuration(out var duration);
                        end = Math.Max(end, time + duration);
                        writer.WriteSample(stream, sample);
                    }
                    finally
                    {
                        MF.Release(sample);
                    }
                }
                if ((flags & MF.EndOfStream) != 0) break;
            }
            writer.DoFinalize();
            Close(ref writer, ref output); // the copy's file, closed
            MF.Release(reader); // and the fragmented one, before it is replaced
            reader = null;

            using (var copy = new NAudio.Wave.MediaFoundationReader(temp))
            {
                var expected = TimeSpan.FromTicks(end);
                if ((copy.TotalTime - expected).Duration() > LengthTolerance)
                    throw new InvalidDataException($"The copy is {copy.TotalTime.TotalSeconds:F3} s long, not {expected.TotalSeconds:F3} s.");
            }
            if (abandoned()) throw new InvalidDataException("Given up on.");
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Close(ref writer, ref output);
            try
            {
                File.Delete(temp);
            }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException)
            {
                // Left beside it; the list doesn't show it.
            }
            return e.Message;
        }
        finally
        {
            Close(ref writer, ref output);
            MF.Release(reader);
            MF.Release(type);
            MF.Release(attributes);
        }
    }

    /// <summary>Releases the copy's writer and its file, which closes it.</summary>
    private static void Close(ref IMFSinkWriter? writer, ref IntPtr output)
    {
        MF.Release(writer);
        writer = null;
        if (output != IntPtr.Zero) Marshal.Release(output);
        output = IntPtr.Zero;
    }
}
