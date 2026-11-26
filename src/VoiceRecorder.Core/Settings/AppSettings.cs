using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceRecorder.Audio;
using VoiceRecorder.Capture;
using VoiceRecorder.Devices;
using VoiceRecorder.Files;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Settings;

/// <summary>
/// Everything the app remembers between runs. Plain data: <see cref="SettingsStore"/> loads and
/// saves it, and the getters that matter normalise what they return, so a value from an older
/// build or a hand-edited file can't reach the recorder out of range.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Set once the first-run folder question has been answered.</summary>
    public bool FirstRunComplete { get; set; }

    /// <summary>Stored as the format's id ("m4a"); see <see cref="DefaultFormat"/>.</summary>
    public string DefaultFormatId { get; set; } = AudioFormat.M4a.Id();

    public int DefaultSampleRate { get; set; } = 44100;

    public int DefaultBitrateKbps { get; set; } = 128;

    /// <summary>1 = mono, 2 = stereo.</summary>
    public int Channels { get; set; } = 1;

    /// <summary>Bits per sample for WAV recordings: 16 or 24.</summary>
    public int WavBitDepth { get; set; } = 16;

    /// <summary>
    /// The next-recording panel's own choice, so it comes back as it was left; null while it follows
    /// the defaults (and in files from before it was kept), when it starts from whatever they are by
    /// then. Read through <see cref="NextRecordingSpec"/>.
    /// </summary>
    public StoredSpec? NextRecording { get; set; }

    /// <summary>Software input gain in dB, applied live (see <see cref="Gain"/>).</summary>
    public int GainDb { get; set; }

    /// <summary>Endpoint ID of the chosen input; empty for Automatic.</summary>
    public string InputDeviceId { get; set; } = "";

    /// <summary>Friendly name of the chosen input when it was chosen.</summary>
    public string InputDeviceName { get; set; } = "";

    /// <summary>Stored as <see cref="CaptureModes.Id"/>.</summary>
    public string CaptureModeId { get; set; } = CaptureMode.Standard.Id();

    /// <summary>Folder new recordings go into; null until first-run setup chooses one.</summary>
    public string? SaveDirectory { get; set; }

    public string FilenamePattern { get; set; } = FileNaming.DefaultPattern;

    /// <summary>
    /// When on, a new recording starts with the previous recording's name rather than a fresh
    /// timestamp, for doing several takes of the same thing (the suffix keeps each take apart).
    /// </summary>
    public bool ReuseLastFilename { get; set; } = true;

    /// <summary>Base names (no extension) used recently, newest first.</summary>
    public List<string> RecentBaseNames { get; set; } = [];

    /// <summary>Main window placement, restored on start; null on first run.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>An icon in the notification area shows whether a take is recording, with Record, Pause and Stop in its menu.</summary>
    public bool TrayIcon { get; set; } = true;

    /// <summary>Minimizing hides the window to the notification area (when its icon is shown).</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>The system-wide shortcuts below work whichever app is in front. Off until asked for: they take the keys from every app.</summary>
    public bool GlobalHotkeys { get; set; }

    /// <summary>System-wide shortcut that records, or stops the take being recorded; empty for none.</summary>
    public string RecordStopHotkey { get; set; } = "Ctrl+Alt+R";

    /// <summary>System-wide shortcut that pauses or resumes the take; empty for none.</summary>
    public string PauseResumeHotkey { get; set; } = "Ctrl+Alt+P";

    // --- normalised views -------------------------------------------------------

    [JsonIgnore]
    public AudioFormat DefaultFormat
    {
        get => AudioFormats.FromId(DefaultFormatId) ?? AudioFormat.M4a;
        set => DefaultFormatId = value.Id();
    }

    [JsonIgnore]
    public CaptureMode CaptureMode
    {
        get => CaptureModes.FromId(CaptureModeId);
        set => CaptureModeId = value.Id();
    }

    [JsonIgnore]
    public InputSelection Input
    {
        get => new(InputDeviceId ?? "", InputDeviceName ?? "");
        set
        {
            InputDeviceId = value.Id;
            InputDeviceName = value.Name;
        }
    }

    [JsonIgnore]
    public int ClampedGainDb => Gain.Clamp(GainDb);

    /// <summary>
    /// The stored defaults as a spec, made valid for this machine: an unavailable format falls back
    /// to the first available one, and the rate, channels and bitrate snap to what that format's
    /// encoder accepts. Settings from an older build, or copied from another machine, therefore
    /// can't produce a spec that fails at start.
    /// </summary>
    public AudioFormatSpec DefaultSpec(EncoderCatalog catalog)
    {
        var format = catalog.For(DefaultFormat).IsAvailable ? DefaultFormat : catalog.FirstAvailable();
        return Valid(catalog, new AudioFormatSpec(format, DefaultSampleRate, Channels, DefaultBitrateKbps, WavBitDepth));
    }

    /// <summary>
    /// What the next-recording panel starts with: <see cref="NextRecording"/> made valid for this
    /// machine, as <see cref="DefaultSpec"/> is. The defaults when none is stored, or when its format
    /// is unknown or can't be recorded here: those, rather than some other format at the stored
    /// rate, are what the panel would offer anyway.
    /// </summary>
    public AudioFormatSpec NextRecordingSpec(EncoderCatalog catalog) =>
        NextRecording is { } stored && AudioFormats.FromId(stored.FormatId) is { } format && catalog.For(format).IsAvailable
            ? Valid(catalog, new AudioFormatSpec(format, stored.SampleRate, stored.Channels, stored.BitrateKbps, stored.BitDepth))
            : DefaultSpec(catalog);

    /// <summary><paramref name="spec"/> snapped onto what its format's encoder accepts; the format must be available.</summary>
    private static AudioFormatSpec Valid(EncoderCatalog catalog, AudioFormatSpec spec)
    {
        var caps = catalog.For(spec.Format);
        // Resolve passes a spec for an unavailable format through unchecked, to fail only at start.
        Debug.Assert(caps.IsAvailable, $"{spec.Format} can't be recorded here: the caller falls back first");
        return caps.Resolve(spec with { Channels = Math.Clamp(spec.Channels, 1, 2) });
    }

    /// <summary>Stores <paramref name="spec"/> as the defaults.</summary>
    public void SetDefaults(AudioFormatSpec spec)
    {
        DefaultFormat = spec.Format;
        DefaultSampleRate = spec.SampleRate;
        Channels = spec.Channels;
        if (spec.Format.IsCompressed()) DefaultBitrateKbps = spec.BitrateKbps;
        if (spec.Format == AudioFormat.Wav) WavBitDepth = spec.BitDepth;
    }

    /// <summary>Records <paramref name="baseName"/> as the most recently used name.</summary>
    public void RememberBaseName(string baseName) =>
        RecentBaseNames = FileNaming.MergeRecent(RecentBaseNames, baseName).ToList();

    /// <summary>The folder recordings go into, or the default one when none has been chosen.</summary>
    [JsonIgnore]
    public string EffectiveSaveDirectory => string.IsNullOrWhiteSpace(SaveDirectory) ? DefaultSaveDirectory : SaveDirectory;

    /// <summary>Documents\Voice Recordings.</summary>
    public static string DefaultSaveDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Voice Recordings");
}

/// <summary>
/// A spec as the settings file holds it: the format by its id ("wav"), as the defaults keep theirs.
/// The bitrate and the bit depth are both kept whichever the format is, as the picker keeps them, so
/// a choice of the panel's switched to a compressed format after a restart still gets the bitrate
/// last chosen, and one switched to WAV the bit depth. <see cref="FormatId"/> is null when a
/// hand-edited file leaves it out.
/// </summary>
public sealed record StoredSpec(string? FormatId, int SampleRate, int Channels, int BitrateKbps, int BitDepth)
{
    public static StoredSpec From(AudioFormatSpec spec) =>
        new(spec.Format.Id(), spec.SampleRate, spec.Channels, spec.BitrateKbps, spec.BitDepth);
}

/// <summary>Where the main window was, in device-independent pixels.</summary>
public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON. Saving writes a temporary file and moves it
/// over the old one, so a crash mid-save leaves the previous settings intact rather than half a file.
/// </summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>%APPDATA%\VoiceRecorder\settings.json.</summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VoiceRecorder", "settings.json");

    public string Path { get; } = path;

    /// <summary>The stored settings; defaults when there are none or the file can't be read.</summary>
    /// <param name="problem">Set when a file existed but couldn't be used, for the log.</param>
    public AppSettings Load(out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(Path)) return new AppSettings();
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), Options) ?? new AppSettings();
            loaded.RecentBaseNames ??= [];
            loaded.RecentBaseNames = loaded.RecentBaseNames.Where(n => !string.IsNullOrWhiteSpace(n))
                .Take(FileNaming.MaxRecentNames).ToList();
            return loaded;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            problem = $"Couldn't read {Path}: {e.Message}";
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
        File.Move(temp, Path, overwrite: true);
    }
}
