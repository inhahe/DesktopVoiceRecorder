namespace VoiceRecorder.Audio;

/// <summary>
/// What the meters read once a frame: the recorder while it captures, the player while it plays.
/// Each call takes what arrived since the previous one, so there is one reader per source.
/// </summary>
public interface IMeterSource
{
    /// <summary>The spectrum's bands (0..1), each at its peak since the previous call; see <see cref="SpectrumAnalyzer.TakeBands"/>.</summary>
    float[] TakeSpectrumBands();

    /// <summary>How many bands <see cref="TakeSpectrumBands"/> returns.</summary>
    int SpectrumBandCount { get; }

    /// <summary>Peak per channel since the previous call; see <see cref="LevelMeter.TakePeaks"/>.</summary>
    float[] TakePeaks();
}
