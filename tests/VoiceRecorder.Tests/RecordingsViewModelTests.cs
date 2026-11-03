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
