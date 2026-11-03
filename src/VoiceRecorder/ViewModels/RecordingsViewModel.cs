using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.Files;
using VoiceRecorder.Playback;

namespace VoiceRecorder.App.ViewModels;

/// <summary>One file in the recordings list.</summary>
public sealed class RecordingItem : ViewModelBase
{
    private TimeSpan? _duration;
    private bool _durationKnown;
    private bool _isRecording;
    private long _size;

    public RecordingItem(FileInfo file)
    {
        Path = file.FullName;
        Name = file.Name;
        Modified = file.LastWriteTime;
        _size = file.Length;
        Type = file.Extension.TrimStart('.').ToUpperInvariant();
    }

    public string Path { get; }

    public string Name { get; }

    public string Type { get; }

    public DateTime Modified { get; private set; }

    public long Size
    {
        get => _size;
        set
        {
            if (Set(ref _size, value)) Raise(nameof(SizeText));
        }
    }

    public string SizeText => StorageInfo.FormatBytes(Size);

    public string ModifiedText => Modified.ToString("g");

    /// <summary>Set once known; null while unknown or unreadable.</summary>
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            _duration = value;
            _durationKnown = true;
            Raise(nameof(Duration), nameof(DurationText), nameof(SortDuration));
        }
    }

    /// <summary>For sorting: unknown lengths sort as zero.</summary>
    public double SortDuration => _duration?.TotalSeconds ?? 0;

    public string DurationText => IsRecording ? "Recording…" : !_durationKnown ? "…" : _duration is { } d ? StorageInfo.FormatClock(d) : "?";

    /// <summary>True for the file a take is writing right now.</summary>
    public bool IsRecording
    {
        get => _isRecording;
        set
        {
            if (Set(ref _isRecording, value)) Raise(nameof(DurationText));
        }
    }

    /// <summary>Same file, same size and time: its length need not be read again.</summary>
    public bool SameAs(FileInfo f) => f.Length == Size && f.LastWriteTime == Modified;

    private bool _isInPlayer;
    private bool _isPlayingNow;

    /// <summary>This is the recording loaded in the player (playing or paused).</summary>
    public bool IsInPlayer
    {
        get => _isInPlayer;
        private set => Set(ref _isInPlayer, value);
    }

    /// <summary>This is the recording the player is playing now.</summary>
    public bool IsPlayingNow
    {
        get => _isPlayingNow;
        private set => Set(ref _isPlayingNow, value);
    }

    /// <summary>The length <paramref name="other"/> (the same recording under its old name) has, if it has been read.</summary>
    /// <returns>Whether it had been: if not, this row is still to be measured.</returns>
    public bool TakeLengthFrom(RecordingItem other)
    {
        if (!other._durationKnown) return false;
        Duration = other.Duration;
        Unfinished = other.Unfinished;
        return true;
    }

    private bool _unfinished;

    /// <summary>
    /// Cut off mid-take, or finished in a hurry (<see cref="RecordingInfo.Inspection.Unfinished"/>):
    /// this app plays it, other players may not, and Repair makes it whole.
    /// </summary>
    public bool Unfinished
    {
        get => _unfinished;
        set => Set(ref _unfinished, value);
    }

    /// <summary>Marks the row as the player's (or not), and whether it is playing.</summary>
    public void MarkPlayer(bool loaded, bool playing)
    {
        IsInPlayer = loaded;
        IsPlayingNow = loaded && playing;
    }
}

/// <summary>
/// The recordings in the save folder, kept current by watching the folder. Lengths are read in the
/// background and cached by path, size and time, so a refresh doesn't re-read every file.
/// </summary>
public sealed class RecordingsViewModel : ViewModelBase, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private readonly ConcurrentDictionary<string, (long Size, DateTime Modified, RecordingInfo.Inspection Inspection)> _durations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string, IntPtr> _recycle;
    private readonly Func<string, RecordingInfo.Inspection> _inspect;
    private FileSystemWatcher? _watcher;
    private string _folder = "";
    private string _filter = "";
    private volatile string? _recordingPath;
    private readonly BackgroundQuery _listing = new("Listing the recordings");
    private RecordingItem? _selected;
    private string? _error;

    /// <param name="openPlayback">Opens a recording for the player; the real one unless a test gives another.</param>
    /// <param name="recycle">Sends a file to the Recycle Bin (owned by the window given); a test's own, to keep out of the real one.</param>
    /// <param name="inspect">Reads a recording's length (<see cref="RecordingInfo.Inspect"/>, off the UI thread); a test's own, to hold one back.</param>
    public RecordingsViewModel(Dispatcher dispatcher, Func<string, Task<IPlayback>>? openPlayback = null, Action<string, IntPtr>? recycle = null,
        Func<string, RecordingInfo.Inspection>? inspect = null)
    {
        _dispatcher = dispatcher;
        _recycle = recycle ?? RecycleBin.Send;
        _inspect = inspect ?? (path => RecordingInfo.Inspect(path));
        Player = new PlayerViewModel(dispatcher, openPlayback);
        Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PlayerViewModel.Path) or nameof(PlayerViewModel.IsPlaying)
                or nameof(PlayerViewModel.IsOpening) or nameof(PlayerViewModel.Error)) MarkPlayer();
        };
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is RecordingItem r && (_filter.Length == 0 || r.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase));
        View.SortDescriptions.Add(new SortDescription(nameof(RecordingItem.Modified), ListSortDirection.Descending));
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) =>
        {
            _debounce!.Stop();
            Refresh();
        }, dispatcher);
        _debounce.Stop();
    }

    public ObservableCollection<RecordingItem> Items { get; } = [];

    /// <summary>The player under the list.</summary>
    public PlayerViewModel Player { get; }

    /// <summary>Plays <paramref name="item"/> in the player; not the take being recorded, nor one being deleted.</summary>
    public Task PlayAsync(RecordingItem item) =>
        item.IsRecording || _deleting.Contains(item.Path) ? Task.CompletedTask : Player.PlayAsync(item.Path);

    /// <summary>Recordings on their way to the Recycle Bin, which the player bar mustn't open again.</summary>
    private readonly HashSet<string> _deleting = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Recordings being repaired, whose rows a listing leaves as they are: the file changes under
    /// them, and the repair replaces the row itself (<see cref="ShowRepaired"/>), keeping its
    /// selection, which a row removed and listed anew would lose.
    /// </summary>
    private readonly HashSet<string> _repairing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The play button and Space: plays the selected recording, or pauses or resumes it when it is
    /// the one loaded. With nothing selected, pauses or resumes what is loaded.
    /// </summary>
    public Task PlayOrPauseSelectedAsync()
    {
        if (Selected is { IsRecording: false } item && !_deleting.Contains(item.Path)
            && !string.Equals(item.Path, Player.Path, StringComparison.OrdinalIgnoreCase))
            return PlayAsync(item);
        return Player.TogglePlayAsync();
    }

    public ICollectionView View { get; }

    public RecordingItem? Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    /// <summary>Only names containing this are shown.</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (!Set(ref _filter, value ?? "")) return;
            View.Refresh();
            Raise(nameof(SummaryText));
        }
    }

    public string Folder => _folder;

    public string FolderName => string.IsNullOrEmpty(_folder) ? "" : System.IO.Path.GetFileName(_folder.TrimEnd('\\')) is { Length: > 0 } n ? n : _folder;

    /// <summary>Why the folder can't be listed, or null.</summary>
    public string? Error
    {
        get => _error;
        private set => Set(ref _error, value);
    }

    public string SummaryText
    {
        get
        {
            var shown = Items.Where(i => View.Filter(i)).ToList();
            var bytes = shown.Sum(i => i.Size);
            var count = shown.Count == 1 ? "1 recording" : $"{shown.Count} recordings";
            return shown.Count == 0 ? (Items.Count == 0 ? "No recordings yet" : "No matches") : $"{count} · {StorageInfo.FormatBytes(bytes)}";
        }
    }

    /// <summary>Files appeared, went or changed in the folder.</summary>
    public event Action? FilesChanged;

    /// <summary>
    /// Starts listing and watching <paramref name="folder"/>. Both wait on the drive, so both run
    /// off the UI thread; a watcher set up for a folder that has been changed again meanwhile is
    /// thrown away rather than kept.
    /// </summary>
    public void SetFolder(string folder)
    {
        if (string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) && _watcher is not null) return;
        _folder = folder;
        _watcher?.Dispose();
        _watcher = null;
        Raise(nameof(Folder), nameof(FolderName));
        Refresh();
        _ = WatchAsync(folder, ++_watchRequest);
    }

    private int _watchRequest;
    private bool _disposed;

    private async Task WatchAsync(string folder, int request)
    {
        var watcher = await Task.Run(() => Watch(folder));
        if (request != _watchRequest || _disposed)
        {
            watcher?.Dispose();
            return;
        }
        _watcher = watcher;
        // The listing ran while the watcher was being set up: a file that arrived in between is
        // in neither, so list again now that changes are reported.
        if (watcher is not null) Refresh();
    }

    /// <summary>A watcher on <paramref name="folder"/>, raising events; null if it doesn't exist (yet) or can't be watched.</summary>
    private FileSystemWatcher? Watch(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null; // watched once a take creates it (SetFolder again)
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            FileSystemEventHandler changed = (_, _) => ScheduleRefresh();
            watcher.Created += changed;
            watcher.Deleted += changed;
            // The take being recorded changes every second; its size is updated directly
            // (UpdateRecordingSize) rather than by re-listing the whole folder each time.
            watcher.Changed += (_, e) =>
            {
                if (!string.Equals(e.FullPath, _recordingPath, StringComparison.OrdinalIgnoreCase)) ScheduleRefresh();
            };
            watcher.Renamed += (_, _) => ScheduleRefresh();
            watcher.Error += (_, _) => ScheduleRefresh();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Error($"Can't watch {folder}", e);
            return null;
        }
    }

    /// <summary>Marks the file a take is writing (null when none), so the list shows it as in progress.</summary>
    public void SetRecording(string? path)
    {
        _recordingPath = path;
        foreach (var item in Items) item.IsRecording = string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase);
        if (path is null) Refresh();
    }

    /// <summary>The take in progress has grown to <paramref name="bytes"/>.</summary>
    public void UpdateRecordingSize(long bytes)
    {
        foreach (var item in Items)
            if (item.IsRecording) item.Size = bytes;
        Raise(nameof(SummaryText));
    }

    private void ScheduleRefresh() => _dispatcher.BeginInvoke(() =>
    {
        _debounce.Stop();
        _debounce.Start();
    });

    /// <summary>
    /// Deletes the copies an M4A's rewrite as plain MP4 left when the app was ended mid-copy
    /// (<c>*.m4a.remux</c>, as big as the take and listed nowhere), once nothing has written to them
    /// for ten minutes: a rewrite under way, another instance's say, writes all the time.
    /// </summary>
    private static void RemoveLeftoverCopies(IEnumerable<FileInfo> files)
    {
        foreach (var file in files)
        {
            var repairCopy = file.Name.EndsWith(RepairSuffix, StringComparison.OrdinalIgnoreCase);
            if (!file.Name.EndsWith(".m4a.remux", StringComparison.OrdinalIgnoreCase) && !repairCopy) continue;
            // A repair's copy only exists before it takes the recording's place: with the recording
            // gone (deleted meanwhile), the copy may be all that is left of it, so it stays.
            if (repairCopy && !File.Exists(file.FullName[..^RepairSuffix.Length])) continue;
            if (DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromMinutes(10)) continue;
            try
            {
                file.Delete();
                AppLog.Info($"Removed {file.FullName}, left by a rewrite or a repair that never finished");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Tried again at the next listing.
            }
        }
    }

    /// <summary>
    /// Re-lists the folder in the background (see <see cref="BackgroundQuery"/>), then applies the
    /// result here, keeping items (and their selection) that are unchanged.
    /// </summary>
    public void Refresh()
    {
        var folder = _folder;
        _listing.Run(folder, () => List(folder), listed =>
        {
            Error = listed.Error;
            Apply(listed.Files);
        });
    }

    /// <summary>
    /// The folder's audio files (their sizes and times read with the listing), or why not. Paths
    /// are compared ignoring case everywhere, so of two names that differ only in case (possible
    /// in a folder with case sensitivity turned on) one is listed.
    /// </summary>
    internal static (List<FileInfo> Files, string? Error) List(string folder)
    {
        try
        {
            if (string.IsNullOrEmpty(folder)) return ([], null);
            if (!Directory.Exists(folder)) return ([], "This folder doesn't exist yet. It will be created when you record.");
            var all = new DirectoryInfo(folder).EnumerateFiles().ToList();
            RemoveLeftoverCopies(all);
            var files = all
                .Where(f => RecordingInfo.AudioExtensions.Contains(f.Extension))
                .DistinctBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return (files, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ([], $"Can't read this folder: {e.Message}");
        }
    }

    private void Apply(List<FileInfo> files)
    {
        var byPath = files.ToDictionary(f => f.FullName, StringComparer.OrdinalIgnoreCase);
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!_repairing.Contains(Items[i].Path)
                && (!byPath.TryGetValue(Items[i].Path, out var f) || !Items[i].SameAs(f) && !Items[i].IsRecording))
                Items.RemoveAt(i);
        var present = Items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        var toProbe = new List<RecordingItem>();
        foreach (var f in files)
        {
            if (present.TryGetValue(f.FullName, out var existing))
            {
                existing.Size = f.Length;
                continue;
            }
            var item = new RecordingItem(f) { IsRecording = string.Equals(f.FullName, _recordingPath, StringComparison.OrdinalIgnoreCase) };
            if (_durations.TryGetValue(f.FullName, out var cached) && cached.Size == f.Length && cached.Modified == f.LastWriteTime)
            {
                item.Duration = cached.Inspection.Duration;
                item.Unfinished = cached.Inspection.Unfinished;
            }
            else if (!item.IsRecording)
                toProbe.Add(item);
            Items.Add(item);
        }
        MarkPlayer();
        Raise(nameof(SummaryText));
        FilesChanged?.Invoke();
        if (toProbe.Count > 0) _ = ProbeAsync(toProbe);
    }

    /// <summary>Marks the player's recording in the list, as rows come and go and the player moves on.</summary>
    /// <remarks>
    /// A recording the player couldn't open or play is still named in it, so Play tries again, but
    /// isn't marked: the bar says why instead. One being opened is marked as playing, which it is
    /// about to.
    /// </remarks>
    private void MarkPlayer()
    {
        var loaded = Player.Error is null ? Player.Path : null;
        foreach (var item in Items)
            item.MarkPlayer(string.Equals(item.Path, loaded, StringComparison.OrdinalIgnoreCase), Player.IsPlaying || Player.IsOpening);
    }

    private async Task ProbeAsync(List<RecordingItem> items)
    {
        foreach (var item in items)
        {
            var path = item.Path;
            RecordingInfo.Inspection found;
            try
            {
                found = await Task.Run(() => _inspect(path));
            }
            catch (Exception e)
            {
                // One unreadable file mustn't leave the rest of the batch unmeasured.
                AppLog.Error($"Couldn't read the length of {path}", e);
                found = new RecordingInfo.Inspection(null, false);
            }
            _durations[path] = (item.Size, item.Modified, found);
            item.Duration = found.Duration;
            item.Unfinished = found.Unfinished;
        }
    }

    // --- file operations --------------------------------------------------------------------

    /// <summary>
    /// Renames a recording, keeping its extension; the file system's part off the UI thread, since
    /// it waits on the drive.
    /// </summary>
    /// <returns>Why it couldn't, or null.</returns>
    public async Task<string?> RenameAsync(RecordingItem item, string newBaseName)
    {
        if (FileNaming.Validate(newBaseName) is { } problem) return problem;
        var source = item.Path;
        var target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source)!, newBaseName.Trim() + System.IO.Path.GetExtension(source));
        if (string.Equals(target, source, StringComparison.Ordinal)) return null;
        FileInfo? renamed = null;
        var result = await Task.Run(() =>
        {
            // A change of case alone is the same file to Windows, so not a clash.
            if (File.Exists(target) && !string.Equals(target, source, StringComparison.OrdinalIgnoreCase))
                return $"There is already a file called {System.IO.Path.GetFileName(target)}.";
            try
            {
                File.Move(source, target);
                AppLog.Info($"Renamed {source} to {target}");
                renamed = new FileInfo(target);
                renamed.Refresh(); // its size and time read here, off the window's thread
                return (string?)null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return e.Message;
            }
        });
        if (result is null && renamed is not null)
        {
            // The row takes its new name at once rather than at the next listing, which a slow
            // share can keep waiting: the player's mark (and the selection) go with it.
            var index = Items.IndexOf(item);
            if (index >= 0)
            {
                var row = new RecordingItem(renamed);
                var measured = row.TakeLengthFrom(item);
                var selected = Selected == item;
                Items[index] = row;
                if (selected) Selected = row;
                // The old name's probe, if under way, lands on the old row: a listing won't probe
                // this one, which it already has.
                if (!measured) _ = ProbeAsync([row]);
            }
            Player.Renamed(source, target);
        }
        Refresh();
        return result;
    }

    /// <summary>
    /// Sends recordings to the Recycle Bin, on a thread of its own: the shell's file operation waits
    /// on the drive (the OS's timeout, on a share that has dropped) and needs an STA.
    /// </summary>
    /// <param name="owner">The window Windows' own questions belong to (a file that can't be recycled is asked about).</param>
    /// <returns>Why it couldn't, or null.</returns>
    public async Task<string?> DeleteAsync(IEnumerable<RecordingItem> items, IntPtr owner)
    {
        var paths = items.Select(i => i.Path).ToList();
        _deleting.UnionWith(paths);
        try
        {
            return await DeleteCoreAsync(paths, owner);
        }
        finally
        {
            _deleting.ExceptWith(paths);
        }
    }

    private async Task<string?> DeleteCoreAsync(List<string> paths, IntPtr owner)
    {
        foreach (var path in paths) await Player.ReleaseAsync(path); // not to play on from the Recycle Bin
        var problem = await StaThread.Run(() =>
        {
            foreach (var path in paths)
            {
                try
                {
                    _recycle(path, owner);
                    AppLog.Info($"Deleted {path} (Recycle Bin)");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return e.Message;
                }
            }
            return (string?)null;
        });
        Refresh();
        return problem;
    }

    /// <summary>What a recording's repaired copy is called until it takes the recording's place.</summary>
    private const string RepairSuffix = ".repairing";

    /// <summary>
    /// Makes an unfinished recording whole (<see cref="RecordingRepair"/>), never leaving it with
    /// fewer than one good copy: the whole copy is written and checked beside it; then it takes the
    /// recording's place in one step (<see cref="PutInPlace"/>), the original kept as
    /// <c>&lt;name&gt; (original)</c>; then that original goes to the Recycle Bin. Should the bin
    /// refuse it (a share with none, say), it stays beside the repaired one, listed, for the user to
    /// keep or delete.
    /// </summary>
    /// <param name="owner">The window that owns any question Windows asks about the Recycle Bin.</param>
    /// <returns>Why it couldn't, or what was left where, or null when all went as it should.</returns>
    public async Task<string?> RepairAsync(RecordingItem item, IntPtr owner)
    {
        var path = item.Path;
        if (item.IsRecording) return "That recording is still being made.";
        var copy = path + RepairSuffix;
        _deleting.Add(path); // not to be opened by the player while it is replaced
        _repairing.Add(path);
        try
        {
            await Player.ReleaseAsync(path);
            var problem = await Task.Run(() => RecordingRepair.WriteRepaired(path, copy));
            if (problem is not null) return problem;

            var original = "";
            FileInfo? repaired = null;
            RecordingInfo.Inspection found = default;
            problem = await Task.Run(() =>
            {
                original = OriginalName(path);
                var failed = PutInPlace(copy, path, original);
                if (failed is not null) return failed;
                repaired = new FileInfo(path);
                repaired.Refresh(); // its size and time read here, off the window's thread
                found = _inspect(path);
                return null;
            });
            if (problem is not null) return problem;
            AppLog.Info($"Repaired {path}; the original is {original}");
            ShowRepaired(item, repaired!, found); // before the bin, which may ask and wait

            var kept = await StaThread.Run(() =>
            {
                try
                {
                    _recycle(original, owner);
                    return (string?)null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return e.Message;
                }
            });
            return kept is null ? null
                : $"{item.Name} is repaired, but the original couldn't go to the Recycle Bin, so it is kept beside it as {System.IO.Path.GetFileName(original)}: {kept}";
        }
        finally
        {
            _deleting.Remove(path);
            _repairing.Remove(path);
            Refresh();
        }
    }

    /// <summary>
    /// Puts the checked copy at <paramref name="copy"/> in the place of the recording at
    /// <paramref name="path"/> in one step, the recording kept as it was at
    /// <paramref name="original"/>, and gives the result the recording's dates, so its row keeps
    /// its place in the list. Should the swap fail, the recording goes back to its name and the copy
    /// is removed; the copy is only ever removed while the recording is in place. Waits on the drive.
    /// </summary>
    /// <param name="replace">The swap: <see cref="File.Replace(string, string, string)"/>, unless a test gives one that fails.</param>
    /// <returns>Why it couldn't, or null.</returns>
    internal static string? PutInPlace(string copy, string path, string original, Action<string, string, string>? replace = null)
    {
        replace ??= File.Replace;
        DateTime created, written;
        try
        {
            created = File.GetCreationTimeUtc(path); // UTC: a local time in the hour a clock change repeats is ambiguous
            written = File.GetLastWriteTimeUtc(path);
            replace(copy, path, original);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // ReplaceFile can fail having moved the recording aside already
            // (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2): it goes back.
            if (!File.Exists(path) && File.Exists(original))
            {
                try
                {
                    File.Move(original, path);
                }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                {
                    AppLog.Error($"Couldn't put {original} back as {path}", again);
                }
            }
            if (File.Exists(path))
            {
                StorageInfo.TryDelete(copy);
                return e.Message;
            }
            return $"{e.Message} The recording couldn't be put back: it is {System.IO.Path.GetFileName(original)}, and its repaired copy {System.IO.Path.GetFileName(copy)}, in the same folder.";
        }
        try
        {
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, written);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The repair stands; only the dates are the repair's.
            AppLog.Error($"Couldn't give {path} its recorded dates back", e);
        }
        return null;
    }

    /// <summary>Where the original goes before the Recycle Bin: <c>Take (original).wma</c>, numbered if that is taken.</summary>
    private static string OriginalName(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path)!;
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        for (var n = 1; ; n++)
        {
            var candidate = System.IO.Path.Combine(dir, n == 1 ? $"{stem} (original){ext}" : $"{stem} (original {n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// The repaired recording's row, replaced at once with what is now on disk (<paramref name="info"/>,
    /// <paramref name="found"/>), its selection kept.
    /// </summary>
    private void ShowRepaired(RecordingItem item, FileInfo info, RecordingInfo.Inspection found)
    {
        _durations[item.Path] = (info.Length, info.LastWriteTime, found);
        var index = Items.IndexOf(item);
        if (index < 0) return; // another folder chosen meanwhile
        var row = new RecordingItem(info) { Duration = found.Duration, Unfinished = found.Unfinished };
        var selected = Selected == item;
        Items[index] = row;
        if (selected) Selected = row;
        MarkPlayer();
    }

    public void Dispose()
    {
        _disposed = true;
        _watcher?.Dispose();
        Player.Dispose();
    }
}
