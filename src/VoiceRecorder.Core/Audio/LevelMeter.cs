namespace VoiceRecorder.Audio;

/// <summary>
/// Peak level per channel, accumulated on the processing thread and collected by the UI.
/// </summary>
/// <remarks>
/// The processing thread folds every buffer's peaks in with <see cref="Add"/>; the UI calls
/// <see cref="TakePeaks"/> once per frame and gets the loudest sample of each channel since its
/// previous call, so no peak between two frames is missed however the buffers fall.
/// </remarks>
public sealed class LevelMeter
{
    private readonly object _lock = new();
    // No channels until the first buffer says how many: until then a view shows the count it was
    // given, rather than two bars that become one when a mono stream starts.
    private float[] _peaks = [];

    /// <summary>Folds in the peaks of one buffer of interleaved samples.</summary>
    public void Add(ReadOnlySpan<float> interleaved, int channels)
    {
        Span<float> local = stackalloc float[channels];
        for (var i = 0; i + channels <= interleaved.Length; i += channels)
            for (var c = 0; c < channels; c++)
            {
                var a = Math.Abs(interleaved[i + c]);
                if (a > local[c]) local[c] = a;
            }
        lock (_lock)
        {
            if (_peaks.Length != channels) _peaks = new float[channels];
            for (var c = 0; c < channels; c++)
                if (local[c] > _peaks[c]) _peaks[c] = local[c];
        }
    }

    /// <summary>The highest absolute sample per channel since the last call (0..1), then resets.</summary>
    public float[] TakePeaks()
    {
        lock (_lock)
        {
            var result = _peaks;
            _peaks = new float[result.Length];
            return result;
        }
    }

    public void Reset()
    {
        lock (_lock) Array.Clear(_peaks);
    }

    /// <summary>Linear amplitude to dBFS, floored at <paramref name="floorDb"/>.</summary>
    public static float ToDbfs(float amplitude, float floorDb = -60f) =>
        amplitude <= 0f ? floorDb : Math.Max(floorDb, 20f * MathF.Log10(amplitude));
}
