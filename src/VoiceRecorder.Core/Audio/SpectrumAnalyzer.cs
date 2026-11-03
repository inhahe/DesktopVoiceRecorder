using System.Numerics;

namespace VoiceRecorder.Audio;

/// <summary>
/// Turns the live sample stream into a small set of normalised magnitude bands for the spectrum
/// display.
/// </summary>
/// <remarks>
/// <para>The processing thread feeds it through <see cref="Push"/>. Every
/// 1/<see cref="UpdatesPerSecond"/> s of audio, the last <see cref="WindowSeconds"/> are
/// Hann-windowed and transformed, the magnitude spectrum is bucketed into logarithmically spaced
/// bands, and each band is mapped to 0..1 and peak-decayed. The display reads the result with
/// <see cref="TakeBands"/>, from any thread; everything else, <see cref="Reset"/> included, belongs
/// to the thread that pushes.</para>
/// <para>What the bars show depends neither on how the audio arrives in buffers nor on the sample
/// rate: analyses happen at fixed points in the audio, the window is a fixed length of time, and
/// <see cref="TakeBands"/> returns the peak since its previous call, so a short sound is shown at
/// its full height however many analyses fall between two frames (several at once when the
/// processing thread catches up after a stall).</para>
/// </remarks>
public sealed class SpectrumAnalyzer
{
    /// <summary>Analyses per second of audio.</summary>
    public const int UpdatesPerSecond = 60;

    /// <summary>
    /// The audio each analysis looks at: 2048 frames at 48 kHz. Fixed in time rather than in frames,
    /// so a sound that stops lets go of the bars as quickly at 8 kHz as at 192 kHz; and at least two
    /// hops long (see <see cref="Configure"/>).
    /// </summary>
    public const double WindowSeconds = 2048.0 / 48000;

    /// <summary>Dynamic range shown, in dB below full scale.</summary>
    private const float DbFloor = 70f;

    /// <summary>A band that stops rising falls to 1% in this long: fast attack, slower fall.</summary>
    private const float FallSeconds = 0.3f;

    /// <summary>Per-analysis decay that makes <see cref="FallSeconds"/> hold.</summary>
    private static readonly float Decay = MathF.Pow(0.01f, 1f / (FallSeconds * UpdatesPerSecond));

    private readonly int _bandCount;
    private readonly float[] _smoothed;

    // Sized for the rate of the audio being pushed (see Configure); empty until the first push.
    private int _sampleRate;
    private int _hop;
    private int _windowLength;
    private int _fftSize;
    private float[] _window = [];
    private float[] _ring = [];
    private float[] _re = [];
    private float[] _im = [];
    private int[] _bandEdges = [];
    private int _ringPos;
    private int _filled;
    private int _sinceLastFft;

    private readonly Lock _lock = new();

    /// <summary>The highest each band reached since the last <see cref="TakeBands"/>. Guarded by <see cref="_lock"/>.</summary>
    private readonly float[] _peaks;

    /// <summary>True when <see cref="_peaks"/> has been taken and the next analysis starts it afresh. Guarded by <see cref="_lock"/>.</summary>
    private bool _peaksTaken = true;

    /// <param name="bandCount">How many bars to produce.</param>
    public SpectrumAnalyzer(int bandCount = 48)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bandCount, 1);
        _bandCount = bandCount;
        _smoothed = new float[bandCount];
        _peaks = new float[bandCount];
    }

    public int BandCount => _bandCount;

    /// <summary>Analyses run since the last <see cref="Reset"/>; for the tests, which can't see them otherwise.</summary>
    internal long Analyses { get; private set; }

    /// <summary>Frames each analysis looks at, for audio at <paramref name="sampleRate"/>.</summary>
    public static int WindowLengthFor(int sampleRate) => (int)Math.Round(sampleRate * WindowSeconds);

    /// <summary>The FFT size for audio at <paramref name="sampleRate"/>: the window rounded up to a power of two, the rest zero.</summary>
    public static int FftSizeFor(int sampleRate) => (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(2, WindowLengthFor(sampleRate)));

    /// <summary>
    /// Each band's lower edge in Hz, plus the last band's upper edge, for audio at
    /// <paramref name="sampleRate"/>: how a view labels its frequency axis.
    /// </summary>
    public static double[] BandEdgesHz(int sampleRate, int bandCount)
    {
        var fftSize = FftSizeFor(sampleRate);
        return Array.ConvertAll(BandEdges(bandCount, fftSize), bin => (double)bin * sampleRate / fftSize);
    }

    /// <summary>
    /// Log-spaced band edges over bins [2, fftSize/2]. Bin 0 is DC and bin 1 sits below any voice,
    /// so they're left out. Low bands narrower than a bin would repeat one bin, so each edge is at
    /// least one bin past the previous; that spends the first few bands linearly.
    /// </summary>
    private static int[] BandEdges(int bandCount, int fftSize)
    {
        var edges = new int[bandCount + 1];
        var logMin = Math.Log(2);
        var logMax = Math.Log(fftSize / 2.0);
        for (var b = 0; b <= bandCount; b++)
        {
            var t = (double)b / bandCount;
            var edge = (int)Math.Round(Math.Exp(logMin + t * (logMax - logMin)));
            edges[b] = Math.Clamp(edge, 2, fftSize / 2);
        }
        for (var b = 1; b <= bandCount; b++)
            if (edges[b] <= edges[b - 1]) edges[b] = Math.Min(edges[b - 1] + 1, fftSize / 2);
        return edges;
    }

    /// <summary>
    /// Feeds interleaved samples at <paramref name="sampleRate"/>; channels are mixed down to mono.
    /// A change of rate starts the meter afresh.
    /// </summary>
    public void Push(ReadOnlySpan<float> interleaved, int channels, int sampleRate)
    {
        if (sampleRate != _sampleRate) Configure(sampleRate);
        for (var i = 0; i + channels <= interleaved.Length; i += channels)
        {
            var acc = 0f;
            for (var c = 0; c < channels; c++) acc += interleaved[i + c];
            _ring[_ringPos] = acc / channels;
            _ringPos = (_ringPos + 1) % _windowLength;
            if (_filled < _windowLength) _filled++;
            if (++_sinceLastFft >= _hop && _filled >= _windowLength)
            {
                _sinceLastFft = 0;
                Analyse();
            }
        }
    }

    private void Configure(int sampleRate)
    {
        var fftSize = FftSizeFor(sampleRate);
        // Distinct band edges need a bin per band between bin 2 and the top.
        if (sampleRate < UpdatesPerSecond || fftSize / 2 - 2 < _bandCount)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Too low a rate for {_bandCount} bands.");
        _sampleRate = sampleRate;
        _hop = sampleRate / UpdatesPerSecond;
        _windowLength = WindowLengthFor(sampleRate);
        // Every sample must count: Hann windows that overlap by half or more weigh each sample at
        // least 0.5 in one of them. Overlapping less, a click between two windows all but vanishes.
        if (_windowLength < 2 * _hop)
            throw new InvalidOperationException($"A {_windowLength}-frame window for a {_hop}-frame hop.");
        _fftSize = fftSize;
        _window = new float[_windowLength];
        for (var i = 0; i < _windowLength; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (_windowLength - 1)));
        _ring = new float[_windowLength];
        _re = new float[fftSize];
        _im = new float[fftSize];
        _bandEdges = BandEdges(_bandCount, fftSize);
        Reset();
    }

    private void Analyse()
    {
        // The window, oldest sample first, then zeros up to the FFT size.
        for (var k = 0; k < _windowLength; k++)
            _re[k] = _ring[(_ringPos + k) % _windowLength] * _window[k];
        Array.Clear(_re, _windowLength, _fftSize - _windowLength);
        Array.Clear(_im);
        Fft.Transform(_re, _im, _fftSize);

        // A full-scale sine through a Hann window peaks at a quarter of the window's length.
        var fullScale = _windowLength / 4f;
        for (var b = 0; b < _bandCount; b++)
        {
            var start = _bandEdges[b];
            var end = Math.Max(start + 1, _bandEdges[b + 1]);
            var peak = 0f;
            for (var bin = start; bin < end && bin <= _fftSize / 2; bin++)
            {
                var mag = MathF.Sqrt(_re[bin] * _re[bin] + _im[bin] * _im[bin]) / fullScale;
                if (mag > peak) peak = mag;
            }
            var db = 20f * MathF.Log10(peak + 1e-7f);
            var norm = Math.Clamp((db + DbFloor) / DbFloor, 0f, 1f);
            // Never below the current reading: a steady tone that reads a hair lower than last time
            // must not drop the bar by a whole decay step.
            _smoothed[b] = float.IsNaN(norm) ? _smoothed[b] * Decay : Math.Max(norm, _smoothed[b] * Decay);
        }
        Analyses++;
        lock (_lock)
        {
            for (var b = 0; b < _bandCount; b++)
                _peaks[b] = _peaksTaken ? _smoothed[b] : Math.Max(_peaks[b], _smoothed[b]);
            _peaksTaken = false;
        }
    }

    /// <summary>
    /// The bars to draw, 0..1, lowest frequency first: the highest each band reached since the
    /// previous call, or the same as then if nothing has been analysed since. Meant for one reader,
    /// which would otherwise take the other's peaks.
    /// </summary>
    public float[] TakeBands()
    {
        lock (_lock)
        {
            _peaksTaken = true;
            return (float[])_peaks.Clone();
        }
    }

    /// <summary>Clears the meter, e.g. when capture pauses or stops. From the thread that pushes, or once it has stopped.</summary>
    public void Reset()
    {
        _ringPos = 0;
        _filled = 0;
        _sinceLastFft = 0;
        Analyses = 0;
        Array.Clear(_smoothed);
        Array.Clear(_ring);
        lock (_lock)
        {
            Array.Clear(_peaks);
            _peaksTaken = true;
        }
    }
}
