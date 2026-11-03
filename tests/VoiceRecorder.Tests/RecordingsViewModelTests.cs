using System.Windows.Threading;
using VoiceRecorder.App.ViewModels;

namespace VoiceRecorder.Tests;

/// <summary>The recordings list's file operations.</summary>
public class RecordingsViewModelTests : IDisposable
{
    private readonly TestAudio.TempDir _dir = new();
    private readonly RecordingsViewModel _list = new(Dispatcher.CurrentDispatcher);

    public RecordingsViewModelTests() => _list.SetFolder(_dir.Path);

    public void Dispose()
    {
        _list.Dispose();
        _dir.Dispose();
    }

    private RecordingItem Item(string name)
    {
        var path = _dir.File(name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return new RecordingItem(new FileInfo(path));
    }

    [Fact]
    public async Task Rename_keeps_the_extension()
    {
        var item = Item("Take.wav");
        Assert.Null(await _list.RenameAsync(item, "Interview"));
        Assert.True(File.Exists(_dir.File("Interview.wav")));
        Assert.False(File.Exists(_dir.File("Take.wav")));
    }

    [Fact]
    public async Task Rename_never_overwrites()
    {
        var item = Item("Take.wav");
        Item("Interview.wav");
        Assert.Contains("already a file", await _list.RenameAsync(item, "Interview"));
        Assert.True(File.Exists(_dir.File("Take.wav")));
    }

    [Fact]
    public async Task A_change_of_case_alone_is_a_rename_not_a_clash()
    {
        var item = Item("take.wav");
        Assert.Null(await _list.RenameAsync(item, "Take"));
        Assert.Equal("Take.wav", Path.GetFileName(Directory.GetFiles(_dir.Path, "*.wav").Single()));
    }

    /// <summary>The list follows a rename, as the window shows it: run on a UI thread with its dispatcher going.</summary>
    [Fact]
    public void The_list_shows_a_renamed_recording_under_its_new_name()
    {
        TestUi.Run(async dispatcher =>
        {
            File.WriteAllBytes(_dir.File("Take.wav"), [1, 2, 3]);
            using var list = new RecordingsViewModel(dispatcher);
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1);

            Assert.Null(await list.RenameAsync(list.Items[0], "Interview"));
            await TestUi.Until(() => list.Items.Count == 1 && list.Items[0].Name == "Interview.wav");
        });
    }

    /// <summary>A recording renamed while its length is still being read is measured under its new name.</summary>
    [Fact]
    public void A_recording_renamed_before_its_length_is_read_is_measured()
    {
        TestUi.Run(async dispatcher =>
        {
            using var held = new ManualResetEventSlim();
            TestAudio.UnfinishedWav(_dir.File("Take.wav"), 16000, 1.0);
            using var list = new RecordingsViewModel(dispatcher, inspect: p =>
            {
                if (Path.GetFileName(p) == "Take.wav") held.Wait(TimeSpan.FromSeconds(10)); // a slow share
                return Files.RecordingInfo.Inspect(p);
            });
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1);
            Assert.Equal("…", list.Items[0].DurationText);

            Assert.Null(await list.RenameAsync(list.Items[0], "Interview"));
            held.Set();
            await TestUi.Until(() => list.Items.Count == 1 && list.Items[0].DurationText != "…");
            Assert.Equal("Interview.wav", list.Items[0].Name);
            Assert.True(list.Items[0].Unfinished);
        });
    }

    /// <summary>A swap that fails having moved the recording aside (ReplaceFile can) puts it back, then removes the copy.</summary>
    [Fact]
    public void A_swap_failing_halfway_puts_the_recording_back()
    {
        var path = _dir.File("Take.wav");
        var copy = path + ".repairing";
        var original = _dir.File("Take (original).wav");
        File.WriteAllBytes(path, [1, 2, 3]);
        File.WriteAllBytes(copy, [4, 5, 6]);

        var problem = RecordingsViewModel.PutInPlace(copy, path, original, (c, p, o) =>
        {
            File.Move(p, o);
            throw new IOException("Unable to move the replacement file to the file to be replaced.");
        });
        Assert.NotNull(problem);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(copy));
    }

    /// <summary>One whose recording can't be put back either keeps the copy, and says where both are.</summary>
    [Fact]
    public void A_swap_that_cant_be_undone_keeps_the_copy()
    {
        var path = _dir.File("Take.wav");
        var copy = path + ".repairing";
        var original = _dir.File("Take (original).wav");
        File.WriteAllBytes(path, [1, 2, 3]);
        File.WriteAllBytes(copy, [4, 5, 6]);
        FileStream? holding = null;
        try
        {
            var problem = RecordingsViewModel.PutInPlace(copy, path, original, (c, p, o) =>
            {
                File.Move(p, o);
                holding = new FileStream(o, FileMode.Open, FileAccess.Read, FileShare.None); // nothing can move it now
                throw new IOException("Unable to move the replacement file to the file to be replaced.");
            });
            Assert.Contains("Take (original).wav", problem);
            Assert.Contains("Take.wav.repairing", problem);
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(copy));
        }
        finally
        {
            holding?.Dispose();
        }
    }

    /// <summary>
    /// A copy an M4A's rewrite left when the app was ended mid-copy goes at the next listing, once
    /// nothing has written to it for ten minutes; one being written (another instance's) stays.
    /// </summary>
    [Fact]
    public void A_rewrite_copy_left_behind_is_removed_once_it_is_stale()
    {
        var stale = _dir.File("Take.m4a.remux");
        var fresh = _dir.File("Other.m4a.remux");
        File.WriteAllBytes(stale, [1, 2, 3]);
        File.WriteAllBytes(fresh, [1, 2, 3]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));

        var (files, error) = RecordingsViewModel.List(_dir.Path);
        Assert.Null(error);
        Assert.Empty(files); // neither is a recording
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    /// <summary>
    /// A repair's copy left behind goes too, but only beside its recording: with the recording gone,
    /// the copy may be all there is of it.
    /// </summary>
    [Fact]
    public void A_repair_copy_left_behind_goes_only_while_its_recording_is_there()
    {
        File.WriteAllBytes(_dir.File("Take.wav"), [1, 2, 3]);
        var beside = _dir.File("Take.wav.repairing");
        var alone = _dir.File("Gone.wav.repairing");
        File.WriteAllBytes(beside, [1, 2, 3]);
        File.WriteAllBytes(alone, [1, 2, 3]);
        File.SetLastWriteTimeUtc(beside, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(alone, DateTime.UtcNow.AddHours(-1));

        RecordingsViewModel.List(_dir.Path);
        Assert.False(File.Exists(beside));
        Assert.True(File.Exists(alone));
    }

    [Fact]
    public async Task Rename_refuses_a_name_windows_wont_take()
    {
        var item = Item("Take.wav");
        Assert.NotNull(await _list.RenameAsync(item, "a/b"));
        Assert.True(File.Exists(_dir.File("Take.wav")));
    }
}
