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

    [Fact]
    public async Task Rename_refuses_a_name_windows_wont_take()
    {
        var item = Item("Take.wav");
        Assert.NotNull(await _list.RenameAsync(item, "a/b"));
        Assert.True(File.Exists(_dir.File("Take.wav")));
    }
}
