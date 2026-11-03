namespace VoiceRecorder.Audio;

/// <summary>
/// Turns the live sample stream into a small set of normalised magnitude bands for the spectrum
/// display.
/// </summary>
/// <remarks>
/// Buffers are pushed from the processing thread through <see cref="Push"/>; each push slides
/// samples into a fixed window, runs a Hann-windowed FFT, buckets the magnitude spectrum into
/// logarithmically spaced bands and publishes the (peak-decayed, 0..1) result as <see cref="Bands"/>.
/// The UI thread reads <see cref="Bands"/> without locking: the array is replaced, never mutated.
/// </remarks>
public sealed class SpectrumAnalyzer
{
    public const int FftSize = 2048;

    /// <summary>Dynamic range shown, in dB below full scale.</summary>
    private const float DbFloor = 70f;

    /// <summary>
    /// Spectra computed per second of audio, whatever the sample rate and however the audio is cut
    /// into buffers, so the bars move at the same speed everywhere.
    /// </summary>
    public const int UpdatesPerSecond = 60;

    /// <summary>A band that stops rising falls to 1% in this long: fast attack, slower fall.</summary>
    private const float FallSeconds = 0.3f;

    /// <summary>Per-update decay that makes <see cref="FallSeconds"/> hold.</summary>
    private static readonly float Decay = MathF.Pow(0.01f, 1f / (FallSeconds * UpdatesPerSecond));

    private readonly int _bandCount;
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _ring = new float[FftSize];
    private readonly float[] _re = new float[FftSize];
    private readonly float[] _im = new float[FftSize];
    private readonly float[] _smoothed;
    private readonly int[] _bandEdges;
    private int _ringPos;
    private int _filled;
    private int _sinceLastFft;
    private int _hop = 48000 / UpdatesPerSecond;
    private volatile float[] _bands;

    /// <param name="bandCount">How many bars to produce.</param>
    public SpectrumAnalyzer(int bandCount = 48)
    {
        if (bandCount < 1 || bandCount > FftSize / 4)
            throw new ArgumentOutOfRangeException(nameof(bandCount));
        _bandCount = bandCount;
        _smoothed = new float[bandCount];
        _bands = new float[bandCount];
        for (var i = 0; i < FftSize; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)));
        _bandEdges = BandEdges(bandCount);
    }

    /// <summary>Latest 0..1 band magnitudes, lowest frequency first.</summary>
    public float[] Bands => _bands;

    public int BandCount => _bandCount;

    /// <summary>
    /// FFT bin index of each band's lower edge, plus the last band's upper edge. Bin <c>b</c> is
    /// <c>b * sampleRate / FftSize</c> Hz, which is how a view labels its frequency axis.
    /// </summary>
    public IReadOnlyList<int> BandEdgeBins => _bandEdges;

    /// <summary>
    /// Log-spaced band edges over bins [2, FftSize/2]. Bin 0 is DC and bin 1 sits below any voice,
    /// so they're left out. Low bands narrower than a bin would repeat one bin, so each edge is at
    /// least one bin past the previous; that spends the first few bands linearly.
    /// </summary>
    private static int[] BandEdges(int bandCount)
    {
        var edges = new int[bandCount + 1];
        var logMin = Math.Log(2);
        var logMax = Math.Log(FftSize / 2.0);
        for (var b = 0; b <= bandCount; b++)
        {
            var t = (double)b / bandCount;
            var edge = (int)Math.Round(Math.Exp(logMin + t * (logMax - logMin)));
            edges[b] = Math.Clamp(edge, 2, FftSize / 2);
        }
        for (var b = 1; b <= bandCount; b++)
            if (edges[b] <= edges[b - 1]) edges[b] = Math.Min(edges[b - 1] + 1, FftSize / 2);
        return edges;
    }

    /// <summary>
    /// Feeds interleaved samples. Channels are mixed down to mono. A spectrum is computed every
    /// 1/<see cref="UpdatesPerSecond"/> s of audio, inside the buffer when it is longer than that,
    /// so neither the buffer size nor the sample rate changes how fast the bars rise and fall.
    /// </summary>
    public void Push(ReadOnlySpan<float> interleaved, int channels)
    {
        for (var i = 0; i + channels <= interleaved.Length; i += channels)
        {
            var acc = 0f;
            for (var c = 0; c < channels; c++) acc += interleaved[i + c];
            _ring[_ringPos] = acc / channels;
            _ringPos = (_ringPos + 1) % FftSize;
            if (_filled < FftSize) _filled++;
            if (++_sinceLastFft >= _hop && _filled >= FftSize)
            {
                _sinceLastFft = 0;
                ComputeBands();
            }
        }
    }

    private void ComputeBands()
    {
        for (var k = 0; k < FftSize; k++)
        {
            _re[k] = _ring[(_ringPos + k) % FftSize] * _window[k];
            _im[k] = 0f;
        }
        Fft.Transform(_re, _im, FftSize);

        var output = new float[_bandCount];
        // A full-scale sine through a Hann window peaks at FftSize/4 in its bin.
        const float fullScale = FftSize / 4f;
        for (var b = 0; b < _bandCount; b++)
        {
            var start = _bandEdges[b];
            var end = Math.Max(start + 1, _bandEdges[b + 1]);
            var peak = 0f;
            for (var bin = start; bin < end && bin <= FftSize / 2; bin++)
            {
                var mag = MathF.Sqrt(_re[bin] * _re[bin] + _im[bin] * _im[bin]) / fullScale;
                if (mag > peak) peak = mag;
            }
            var db = 20f * MathF.Log10(peak + 1e-7f);
            var norm = Math.Clamp((db + DbFloor) / DbFloor, 0f, 1f);
            // Never below the current reading: a steady tone that reads a hair lower than last time
            // (the FFT's phase wobble) must not drop the bar by a whole decay step.
            _smoothed[b] = float.IsNaN(norm) ? _smoothed[b] * Decay : Math.Max(norm, _smoothed[b] * Decay);
            output[b] = _smoothed[b];
        }
        _bands = output;
    }

    /// <summary>Clears the meter, e.g. when capture pauses or stops.</summary>
    /// <param name="sampleRate">The rate of the audio that will be pushed from now on, when it changes.</param>
    public void Reset(int? sampleRate = null)
    {
        if (sampleRate is > 0) _hop = Math.Max(1, sampleRate.Value / UpdatesPerSecond);
        _ringPos = 0;
        _filled = 0;
        _sinceLastFft = 0;
        Array.Clear(_smoothed);
        Array.Clear(_ring);
        _bands = new float[_bandCount];
    }
}
