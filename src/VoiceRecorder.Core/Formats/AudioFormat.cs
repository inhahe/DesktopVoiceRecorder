namespace VoiceRecorder.Formats;

/// <summary>The container/codec a recording is written in.</summary>
public enum AudioFormat
{
    Wav,
    M4a,
    Opus,
    Wma,
}

/// <summary>Fixed facts about each <see cref="AudioFormat"/>.</summary>
public static class AudioFormats
{
    /// <summary>Every format, in the order the pickers list them.</summary>
    public static IReadOnlyList<AudioFormat> All { get; } =
        [AudioFormat.Wav, AudioFormat.M4a, AudioFormat.Opus, AudioFormat.Wma];

    /// <summary>The stable identifier stored in settings.</summary>
    public static string Id(this AudioFormat format) => format switch
    {
        AudioFormat.Wav => "wav",
        AudioFormat.M4a => "m4a",
        AudioFormat.Opus => "opus",
        AudioFormat.Wma => "wma",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static string DisplayName(this AudioFormat format) => format switch
    {
        AudioFormat.Wav => "WAV (PCM, lossless)",
        AudioFormat.M4a => "M4A (AAC)",
        AudioFormat.Opus => "Opus (Ogg)",
        AudioFormat.Wma => "WMA (Windows Media Audio)",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>File extension, without the dot.</summary>
    public static string Extension(this AudioFormat format) => format.Id();

    /// <summary>True when the codec is lossy and therefore honours a target bitrate.</summary>
    public static bool IsCompressed(this AudioFormat format) => format != AudioFormat.Wav;

    /// <summary>
    /// The format a stored <paramref name="id"/> names, or null when it names none (a value
    /// written by a later build, say). Callers pick their own fallback.
    /// </summary>
    public static AudioFormat? FromId(string? id) =>
        All.Cast<AudioFormat?>().FirstOrDefault(f => f!.Value.Id() == id);

    /// <summary>The format whose extension <paramref name="extension"/> is (with or without the dot), if any.</summary>
    public static AudioFormat? FromExtension(string extension) =>
        FromId(extension.TrimStart('.').ToLowerInvariant());
}
