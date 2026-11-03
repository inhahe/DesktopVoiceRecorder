using System.Globalization;

namespace VoiceRecorder.Files;

/// <summary>
/// Recording file names: the timestamp pattern, validation, the <c>_2</c>/<c>_3</c> suffixes that
/// keep takes apart, and the remembered-name list. Everything here except
/// <see cref="ReserveUniqueFile"/> is pure.
/// </summary>
/// <remarks>
/// Three concepts are kept apart. The <em>pattern</em> makes a fresh timestamped name. The
/// <em>base name</em> is what the user typed or picked, and is what the history remembers. The
/// <em>on-disk name</em> is the base name plus whatever suffix makes it unique. A file is never
/// overwritten.
/// </remarks>
public static class FileNaming
{
    /// <summary>
    /// .NET custom date/time format: quoted text is literal. Produces e.g. "Recording_20261102_143002".
    /// </summary>
    public const string DefaultPattern = "'Recording_'yyyyMMdd_HHmmss";

    /// <summary>How many previously used names are remembered for the dropdown.</summary>
    public const int MaxRecentNames = 12;

    /// <summary>Longest base name accepted, leaving room for a suffix and extension under MAX_PATH.</summary>
    public const int MaxBaseNameLength = 150;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Why <paramref name="baseName"/> can't be used as a file name, or null when it can. The name
    /// is judged as the user will see it trimmed; Windows would otherwise silently drop a trailing
    /// dot or space, or refuse a device name such as "CON".
    /// </summary>
    public static string? Validate(string? baseName)
    {
        var name = (baseName ?? "").Trim();
        if (name.Length == 0) return "Enter a file name.";
        if (name.IndexOfAny(InvalidChars) >= 0) return "File names can't contain \\ / : * ? \" < > | or control characters.";
        if (name.EndsWith('.')) return "File names can't end with a dot.";
        if (ReservedNames.Contains(name) || ReservedNames.Contains(name.Split('.')[0].TrimEnd()))
            return $"“{name}” is a name Windows reserves.";
        if (name.Length > MaxBaseNameLength) return $"File names can be at most {MaxBaseNameLength} characters.";
        return null;
    }

    /// <summary>
    /// The pattern applied to <paramref name="now"/>. Throws <see cref="FormatException"/> for a
    /// pattern .NET can't format; <see cref="SuggestedBaseName"/> is the forgiving wrapper.
    /// </summary>
    public static string FormatPattern(string pattern, DateTime now)
    {
        // A one-character pattern is a *standard* format ("d" = 11/2/2026, with slashes), which
        // nobody writing a file-name pattern means. Escaping it makes it the literal character.
        var effective = pattern.Length == 1 ? "\\" + pattern : pattern;
        return now.ToString(effective, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Why <paramref name="pattern"/> can't be the file-name pattern, or null when it can: it must
    /// format, and what it produces must be a valid name.
    /// </summary>
    public static string? ValidatePattern(string? pattern, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return "Enter a pattern.";
        try
        {
            return Validate(FormatPattern(pattern, now)) is { } problem ? "That pattern makes an unusable name: " + problem : null;
        }
        catch (FormatException)
        {
            return "That isn't a valid date and time pattern.";
        }
    }

    /// <summary>
    /// A fresh timestamped name from <paramref name="pattern"/>, falling back to the default
    /// pattern when the stored one can't produce a valid name.
    /// </summary>
    public static string SuggestedBaseName(string pattern, DateTime now) =>
        ValidatePattern(pattern, now) is null ? FormatPattern(pattern, now).Trim() : FormatPattern(DefaultPattern, now);

    /// <summary>
    /// The name a new recording starts with: the most recent remembered name when
    /// <paramref name="reuseLast"/> is on and there is one, otherwise a fresh timestamp.
    /// </summary>
    public static string StartingBaseName(bool reuseLast, IReadOnlyList<string> recent, string pattern, DateTime now) =>
        reuseLast && recent.Count > 0 ? recent[0] : SuggestedBaseName(pattern, now);

    /// <summary>
    /// Puts <paramref name="name"/> at the front of <paramref name="existing"/>, dropping any
    /// earlier copy (compared ignoring case, as Windows file names are) and capping the list.
    /// Blank names are ignored.
    /// </summary>
    public static IReadOnlyList<string> MergeRecent(IReadOnlyList<string> existing, string name, int max = MaxRecentNames)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return existing;
        return new[] { trimmed }
            .Concat(existing.Where(e => !string.IsNullOrWhiteSpace(e) && !string.Equals(e, trimmed, StringComparison.OrdinalIgnoreCase)))
            .Take(max)
            .ToList();
    }

    /// <summary>
    /// The first of <c>base.ext</c>, <c>base_2.ext</c>, <c>base_3.ext</c>, … that
    /// <paramref name="exists"/> says is free.
    /// </summary>
    public static string NextAvailableName(string baseName, string extension, Func<string, bool> exists)
    {
        var candidate = $"{baseName}.{extension}";
        for (var i = 2; exists(candidate); i++) candidate = $"{baseName}_{i}.{extension}";
        return candidate;
    }

    /// <summary>
    /// Creates an empty file for the first free name in <paramref name="directory"/> and returns its
    /// path. Creating it (rather than only checking) is what makes "never overwrites" hold: if
    /// another file of that name appears between the check and the open, the create fails and the
    /// next suffix is tried.
    /// </summary>
    public static string ReserveUniqueFile(string directory, string baseName, string extension)
    {
        Directory.CreateDirectory(directory);
        for (var attempt = 0; ; attempt++)
        {
            var name = NextAvailableName(baseName, extension, n => File.Exists(Path.Combine(directory, n)));
            var path = Path.Combine(directory, name);
            try
            {
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                return path;
            }
            catch (IOException) when (File.Exists(path) && attempt < 100)
            {
                // Taken a moment ago by someone else; the next pass sees it and moves on.
            }
        }
    }
}
