using System.Globalization;
using System.Runtime.InteropServices;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Files;

/// <summary>
/// Free space and "how much audio fits" estimates for the save folder, and the file-system calls
/// on it that report a refusal rather than throw.
/// </summary>
public static partial class StorageInfo
{
    /// <summary>
    /// Bytes available to this user on the volume holding <paramref name="directory"/> (quotas
    /// included), or 0 when it can't be read. Works for a folder that doesn't exist yet (its nearest
    /// existing ancestor is asked), for UNC paths and for folders that are volume mount points,
    /// which a drive-letter lookup would get wrong.
    /// </summary>
    public static long FreeBytes(string directory)
    {
        var probe = FirstExistingAncestor(directory);
        if (probe is null) return 0;
        if (!probe.EndsWith('\\')) probe += "\\";
        return GetDiskFreeSpaceEx(probe, out var available, out _, out _) ? (long)available : 0;
    }

    /// <summary>Free space to leave on a drive beyond a copy written to it: a take may be recording there.</summary>
    public const long SpareBytes = 64L << 20;

    /// <summary>
    /// Why a copy of <paramref name="size"/> bytes doesn't fit in <paramref name="directory"/> with
    /// <see cref="SpareBytes"/> to spare, or null when it does.
    /// </summary>
    public static string? RoomFor(string directory, long size)
    {
        var free = FreeBytes(directory);
        return free < size + SpareBytes ? $"only {FormatBytes(free)} free, too little for the copy" : null;
    }

    /// <summary>
    /// Deletes <paramref name="path"/> if the drive lets it: a copy that failed, say, where a refusal
    /// is no reason to fail anything else. One left behind is a leftover the recordings list sweeps.
    /// </summary>
    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left as it is.
        }
    }

    /// <summary>
    /// The file's size in bytes, or null when it can't be read: gone, or on a drive that can't be
    /// reached. Never throws for either. Blocks like any file-system call: keep it off the UI thread.
    /// </summary>
    public static long? FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // FileNotFoundException included
        }
    }

    /// <summary>Seconds of audio in <paramref name="spec"/> that fit in <paramref name="freeBytes"/>.</summary>
    public static long AvailableSeconds(long freeBytes, AudioFormatSpec spec) =>
        freeBytes / Math.Max(1, spec.BytesPerSecond());

    /// <summary>"12.4 hours", "37 min", "0 min".</summary>
    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds <= 0) return "0 min";
        var hours = totalSeconds / 3600.0;
        return hours >= 1.0
            ? hours.ToString(hours >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture) + " hours"
            : $"{totalSeconds / 60} min";
    }

    /// <summary>"512 B", "37 KB", "4.2 MB", "1.25 GB".</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return kb.ToString("0", CultureInfo.InvariantCulture) + " KB";
        var mb = kb / 1024.0;
        if (mb < 1024) return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }

    /// <summary>"0:07", "12:31", "1:02:03": a recording's length.</summary>
    public static string FormatClock(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    /// <summary>"00:07", "12:31", "1:02:03": the big recording timer, which keeps two minute digits.</summary>
    public static string FormatTimer(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private static string? FirstExistingAncestor(string directory)
    {
        try
        {
            var d = new DirectoryInfo(Path.GetFullPath(directory));
            while (d is not null && !d.Exists) d = d.Parent;
            return d?.FullName;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
}
