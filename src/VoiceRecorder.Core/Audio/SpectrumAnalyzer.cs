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
/// <see cref="TakeBands"/> shows the latest analysis together with any rise since the previous
/// read, so a short sound reaches its full height however many analyses fall between two frames
/// (several at once when the processing thread catches up after a stall), while a falling bar is
/// never held back.</para>
/// </remarks>
public sealed class SpectrumAnalyzer
{
    /// <summary>Analyses per second of audio.</summary>
    public const int UpdatesPerSecond = 60;

    /// <summary>
    /// The audio each analysis looks at: 2048 frames at 48 kHz. Fixed in time rather than in frames,
    /// so a sound that stops lets go of the bars as quickly at 8 kHz as at 192 kHz; and at least two
    /// hops long (see <see cref="Geometry"/>).
    /// </summary>
    public const double WindowSeconds = 2048.0 / 48000;

    /// <summary>Dynamic range shown, in dB below full scale.</summary>
    private const float DbFloor = 70f;

    /// <summary>A band that stops rising falls to 1% in this long: fast attack, slower fall.</summary>
    private const float FallSeconds = 0.3f;

    /// <summary>Per-analysis decay that makes <see cref="FallSeconds"/> hold.</summary>
    private static readonly float Decay = MathF.Pow(0.01f, 1f / (FallSeconds * UpdatesPerSecond));

    /// <summary>How long, in analyses, a rise waits to be read before it is dropped: half a second.</summary>
    private const int RiseHold = UpdatesPerSecond / 2;

    /// <summary>Everything that depends on the sample rate, built once per rate and replaced whole.</summary>
    private sealed class Geometry
    {
        public Geometry(int sampleRate, int bandCount)
        {
            SampleRate = sampleRate;
            Hop = sampleRate / UpdatesPerSecond;
            WindowLength = WindowLengthFor(sampleRate);
            FftSize = FftSizeFor(sampleRate);
            // Distinct band edges need a bin per band between bin 2 and the top.
            if (sampleRate < UpdatesPerSecond || FftSize / 2 - 2 < bandCount)
                throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Too low a rate for {bandCount} bands.");
            // Every sample must count: Hann windows that overlap by half or more weigh each sample at
            // least 0.5 in one of them. Overlapping less, a click between two windows all but vanishes.
            if (WindowLength < 2 * Hop)
                throw new InvalidOperationException($"A {WindowLength}-frame window for a {Hop}-frame hop.");
            Window = new float[WindowLength];
            for (var i = 0; i < WindowLength; i++)
                Window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowLength - 1)));
            BandEdges = SpectrumAnalyzer.BandEdges(bandCount, FftSize);
            Ring = new float[WindowLength];
            Re = new float[FftSize];
            Im = new float[FftSize];
        }

        public int SampleRate { get; }

        /// <summary>Frames between analyses.</summary>
        public int Hop { get; }

        /// <summary>Frames each analysis looks at.</summary>
        public int WindowLength { get; }

        /// <summary>The window rounded up to a power of two; the FFT input past the window is zero.</summary>
        public int FftSize { get; }

        public float[] Window { get; }

        public int[] BandEdges { get; }

        public float[] Ring { get; }

        public float[] Re { get; }

        public float[] Im { get; }
    }

    /// <summary>
    /// One band's rises since the last read, kept only while each could still be the highest of the
    /// last <see cref="RiseHold"/> analyses: oldest first, values falling. A sliding-window maximum,
    /// so a lower rise behind a higher one isn't lost when the higher one ages out before the read.
    /// </summary>
    private sealed class Rises
    {
        private readonly float[] _value = new float[RiseHold + 1];
        private readonly long[] _at = new long[RiseHold + 1];
        private int _first;
        private int _count;

        /// <summary>The band rose to <paramref name="value"/> in analysis <paramref name="analysis"/>.</summary>
        public void Add(float value, long analysis)
        {
            Expire(analysis);
            while (_count > 0 && _value[Slot(_count - 1)] <= value) _count--;
            // Room: what is left is younger than RiseHold analyses, one rise per analysis at most.
            var s = Slot(_count);
            _value[s] = value;
            _at[s] = analysis;
            _count++;
        }

        /// <summary>The highest rise of the last <see cref="RiseHold"/> analyses as of analysis <paramref name="now"/>, or 0; then none are left.</summary>
        public float Take(long now)
        {
            Expire(now);
            var highest = _count > 0 ? _value[_first] : 0f;
            _count = 0;
            return highest;
        }

        public void Clear() => _count = 0;

        private void Expire(long now)
        {
            while (_count > 0 && now - _at[_first] >= RiseHold)
            {
                _first = (_first + 1) % _value.Length;
                _count--;
            }
        }

        private int Slot(int k) => (_first + k) % _value.Length;
    }

    private readonly int _bandCount;
    private Geometry? _geometry;
    private int _ringPos;
    private int _sinceLastFft;

    /// <summary>The latest analysis's readings, before smoothing; the analysing thread's own.</summary>
    private readonly float[] _readings;

    private readonly Lock _lock = new();

    /// <summary>The bars as of the latest analysis. Guarded by <see cref="_lock"/>.</summary>
    private readonly float[] _smoothed;

    /// <summary>Each band's rises since the last <see cref="TakeBands"/>. Guarded by <see cref="_lock"/>.</summary>
    private readonly Rises[] _rises;

    /// <param name="bandCount">How many bars to produce.</param>
    public SpectrumAnalyzer(int bandCount = 48)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bandCount, 1);
        _bandCount = bandCount;
        _readings = new float[bandCount];
        _smoothed = new float[bandCount];
        _rises = new Rises[bandCount];
        for (var b = 0; b < bandCount; b++) _rises[b] = new Rises();
    }

    public int BandCount => _bandCount;

    /// <summary>Analyses run since the last <see cref="Reset"/>. Guarded by <see cref="_lock"/> (the tests read it on the one thread).</summary>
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
        if (_geometry is not { } g || g.SampleRate != sampleRate)
        {
            g = _geometry = new Geometry(sampleRate, _bandCount);
            Reset();
        }
        for (var i = 0; i + channels <= interleaved.Length; i += channels)
        {
            var acc = 0f;
            for (var c = 0; c < channels; c++) acc += interleaved[i + c];
            g.Ring[_ringPos] = acc / channels;
            _ringPos = (_ringPos + 1) % g.WindowLength;
            if (++_sinceLastFft >= g.Hop)
            {
                _sinceLastFft = 0;
                Analyse(g);
            }
        }
    }

    private void Analyse(Geometry g)
    {
        // The window, oldest sample first (from the write position to the end of the ring, then
        // from its start), then zeros up to the FFT size.
        var older = g.WindowLength - _ringPos;
        for (var k = 0; k < older; k++) g.Re[k] = g.Ring[_ringPos + k] * g.Window[k];
        for (var k = older; k < g.WindowLength; k++) g.Re[k] = g.Ring[k - older] * g.Window[k];
        Array.Clear(g.Re, g.WindowLength, g.FftSize - g.WindowLength);
        Array.Clear(g.Im);
        Fft.Transform(g.Re, g.Im, g.FftSize);

        // A full-scale sine through a Hann window peaks at a quarter of the window's length.
        var fullScale = g.WindowLength / 4f;
        for (var b = 0; b < _bandCount; b++)
        {
            var start = g.BandEdges[b];
            var end = Math.Max(start + 1, g.BandEdges[b + 1]);
            var peakPower = 0f; // the loudest bin, compared by power: one square root per band
            for (var bin = start; bin < end && bin <= g.FftSize / 2; bin++)
            {
                var power = g.Re[bin] * g.Re[bin] + g.Im[bin] * g.Im[bin];
                if (power > peakPower) peakPower = power;
            }
            var db = 20f * MathF.Log10(MathF.Sqrt(peakPower) / fullScale + 1e-7f);
            _readings[b] = Math.Clamp((db + DbFloor) / DbFloor, 0f, 1f);
        }
        // A few dozen multiplications: cheap enough to hold the reader off for.
        lock (_lock)
        {
            Analyses++;
            for (var b = 0; b < _bandCount; b++)
            {
                // Never below the current reading: a steady tone that reads a hair lower than last
                // time must not drop the bar by a whole decay step.
                var before = _smoothed[b];
                var reading = _readings[b];
                _smoothed[b] = float.IsNaN(reading) ? before * Decay : Math.Max(reading, before * Decay);
                if (_smoothed[b] > before) _rises[b].Add(_smoothed[b], Analyses);
            }
        }
    }

    /// <summary>
    /// The bars to draw, 0..1, lowest frequency first: the latest analysis, but no lower than the
    /// highest each band rose to since the previous call. A rise is what a reader that missed
    /// analyses would miss (a click among several analysed at once has decayed by the last); a fall
    /// it can't miss, so a falling bar shows where it is now. Only rises of the last half second
    /// count: one older was made while nobody was reading (the window was minimised), and showing
    /// it now would flash a sound long past. Meant for one reader, which would otherwise take the
    /// other's rises.
    /// </summary>
    public float[] TakeBands()
    {
        lock (_lock)
        {
            var bands = new float[_bandCount];
            for (var b = 0; b < _bandCount; b++)
                bands[b] = Math.Max(_smoothed[b], _rises[b].Take(Analyses));
            return bands;
        }
    }

    /// <summary>Clears the meter, e.g. when capture pauses or stops. From the thread that pushes, or once it has stopped.</summary>
    public void Reset()
    {
        // The window starts as silence rather than empty, so the first analysis comes a hop in, on
        // the same grid as the rest: waiting for a full window instead, sound in its first part
        // would only ever be seen near that one window's edge.
        if (_geometry is { } g) Array.Clear(g.Ring);
        _ringPos = 0;
        _sinceLastFft = 0;
        lock (_lock)
        {
            Analyses = 0;
            Array.Clear(_smoothed);
            foreach (var rises in _rises) rises.Clear();
        }
    }
}
