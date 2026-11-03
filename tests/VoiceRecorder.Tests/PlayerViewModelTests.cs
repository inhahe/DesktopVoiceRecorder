using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Playback;

namespace VoiceRecorder.Tests;

/// <summary>The player under the recordings list, over a fake output.</summary>
public class PlayerViewModelTests : IDisposable
{
    private readonly TestAudio.TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>A loaded recording. It holds the file open as the real readers do, sharing delete (so it can be renamed).</summary>
    private sealed class FakePlayback : IPlayback
    {
        private readonly FileStream? _file;

        public FakePlayback(string path)
        {
            Path = path;
            if (File.Exists(path)) _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        public string Path { get; }
        public volatile bool Disposed;
        public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan Position { get; private set; }
        public bool IsPlaying { get; private set; }
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Seek(TimeSpan position) => Position = position;
        public VoiceRecorder.Audio.IMeterSource? Meters { get; init; }
        public int SampleRate => 48000;
        public int Channels => 1;
        public event Action<Exception?>? Stopped;
        public void Stop(Exception? error) => Stopped?.Invoke(error);

        public void Dispose()
        {
            _file?.Dispose();
            Disposed = true;
        }
    }

    /// <summary>An opener that does its work (blocking, if it blocks) before handing back a finished task, as the real one reads the file.</summary>
    private static Func<string, Task<IPlayback>> Opener(Func<string, IPlayback> open) => path => Task.FromResult(open(path));


    [Fact]
    public void A_recording_is_opened_off_the_ui_thread_and_played()
    {
        TestUi.Run(async dispatcher =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            var openedOn = 0;
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path =>
            {
                openedOn = Environment.CurrentManagedThreadId;
                return fake = new FakePlayback(path);
            }));

            await player.PlayAsync(_dir.File("a.wav"));
            Assert.NotEqual(uiThread, openedOn);
            Assert.True(player.IsPlaying);
            Assert.True(fake!.IsPlaying);
            Assert.Equal(10, player.DurationSeconds);
            Assert.Equal("a.wav", player.Title);
        });
    }

    [Fact]
    public void A_later_choice_wins_over_an_open_still_under_way()
    {
        TestUi.Run(async dispatcher =>
        {
            using var gate = new ManualResetEventSlim();
            var opened = new List<FakePlayback>();
            using var player = new PlayerViewModel(dispatcher, Opener(path =>
            {
                if (path.EndsWith("slow.wav")) gate.Wait();
                var fake = new FakePlayback(path);
                lock (opened) opened.Add(fake);
                return fake;
            }));

            var slow = player.PlayAsync(_dir.File("slow.wav"));
            await player.PlayAsync(_dir.File("quick.wav"));
            gate.Set();
            await slow;

            Assert.Equal(_dir.File("quick.wav"), player.Path);
            Assert.True(player.IsPlaying);
            var late = opened.Single(f => f.Path.EndsWith("slow.wav"));
            await TestUi.Until(() => late.Disposed);
            Assert.False(late.IsPlaying);
        });
    }

    [Fact]
    public void A_recording_that_wont_open_says_why()
    {
        TestUi.Run(async dispatcher =>
        {
            using var player = new PlayerViewModel(dispatcher, Opener(_ => throw new IOException("The file is damaged.")));
            await player.PlayAsync(_dir.File("bad.m4a"));
            Assert.Contains("The file is damaged.", player.Error);
            Assert.False(player.IsOpening);
            Assert.False(player.IsPlaying);
        });
    }

    [Fact]
    public void At_the_end_it_stops_and_plays_again_from_the_start()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path)));
            await player.PlayAsync(_dir.File("a.wav"));

            fake!.Pause(); // the output stops itself at the end
            await Task.Run(() => fake.Stop(null)); // raised on the output's thread
            await TestUi.Until(() => !player.IsPlaying);
            Assert.Equal(10, player.PositionSeconds);
            Assert.Null(player.Error);

            player.Play();
            Assert.Equal(TimeSpan.Zero, fake.Position);
            Assert.True(fake.IsPlaying);
        });
    }

    [Fact]
    public void An_output_that_fails_lets_go_and_says_so()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path)));
            await player.PlayAsync(_dir.File("a.wav"));

            await Task.Run(() => fake!.Stop(new IOException("The device was removed.")));
            await TestUi.Until(() => player.Error is not null);
            Assert.Contains("The device was removed.", player.Error);
            Assert.False(player.IsPlaying);
            var failed = fake!;
            await TestUi.Until(() => failed.Disposed);
            Assert.Equal(_dir.File("a.wav"), player.Path); // still named, so the play button opens it again

            await player.TogglePlayAsync();
            Assert.NotSame(failed, fake);
            Assert.True(fake!.IsPlaying);
            Assert.Null(player.Error);
        });
    }

    /// <summary>
    /// A recording Media Foundation reports as 0 long (a cut-off WMA) still rewinds: Stop goes back
    /// to the start, Play after its end starts again, and a pause resumes where it was.
    /// </summary>
    [Fact]
    public void A_recording_of_unknown_length_still_rewinds()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path) { Duration = TimeSpan.Zero }));
            await player.PlayAsync(_dir.File("cut.wma"));

            fake!.Seek(TimeSpan.FromSeconds(5)); // played on a while
            await TestUi.Until(() => player.PositionSeconds > 4.9); // shown, with no length to keep it under
            player.Pause();
            player.Play();
            Assert.Equal(TimeSpan.FromSeconds(5), fake.Position); // resumed, not restarted

            player.Stop();
            Assert.Equal(TimeSpan.Zero, fake.Position);

            fake.Seek(TimeSpan.FromSeconds(7));
            await Task.Run(() => fake.Stop(null)); // the end
            await TestUi.Until(() => !player.IsPlaying);
            player.Play();
            Assert.Equal(TimeSpan.Zero, fake.Position);
        });
    }

    /// <summary>With no length to end at, the position bar still spans something, so its thumb starts at the left.</summary>
    [Fact]
    public void The_position_bar_has_an_end_before_anything_is_loaded()
    {
        TestUi.Run(async dispatcher =>
        {
            using var player = new PlayerViewModel(dispatcher, Opener(path => new FakePlayback(path)));
            Assert.Equal(1, player.SliderMaximum);
            await player.PlayAsync(_dir.File("a.wav"));
            Assert.Equal(10, player.SliderMaximum);
        });
    }

    [Fact]
    public void Dragging_the_position_seeks_once_it_is_let_go()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path)));
            await player.PlayAsync(_dir.File("a.wav"));

            player.IsScrubbing = true;
            player.PositionSeconds = 4;
            player.PositionSeconds = 6;
            Assert.Equal(TimeSpan.Zero, fake!.Position);
            player.IsScrubbing = false;
            Assert.Equal(TimeSpan.FromSeconds(6), fake.Position);

            player.PositionSeconds = 2; // a click on the track, or the arrow keys
            Assert.Equal(TimeSpan.FromSeconds(2), fake.Position);
        });
    }

    [Fact]
    public void Letting_go_waits_for_an_open_still_under_way()
    {
        TestUi.Run(async dispatcher =>
        {
            using var gate = new ManualResetEventSlim();
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path =>
            {
                gate.Wait();
                return fake = new FakePlayback(path);
            }));
            var path = _dir.File("a.wav");

            var playing = player.PlayAsync(path);
            var released = player.ReleaseAsync(path);
            await Task.Delay(50);
            Assert.False(released.IsCompleted, "the file is still being opened");
            gate.Set();
            await released;
            Assert.True(fake!.Disposed);
            await playing;
            Assert.Null(player.Path);
            Assert.False(player.IsPlaying);
        });
    }

    /// <summary>The list marks the recording in the player, playing or paused, and only that one, as rows are listed again.</summary>
    [Fact]
    public void The_list_marks_the_recording_in_the_player()
    {
        TestUi.Run(async dispatcher =>
        {
            File.WriteAllBytes(_dir.File("A.wav"), [1, 2, 3]);
            File.WriteAllBytes(_dir.File("B.wav"), [1, 2, 3]);
            using var list = new RecordingsViewModel(dispatcher, Opener(p => new FakePlayback(p)));
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 2);
            RecordingItem Row(string name) => list.Items.Single(i => i.Name == name);

            await list.PlayAsync(Row("A.wav"));
            Assert.True(Row("A.wav").IsInPlayer);
            Assert.True(Row("A.wav").IsPlayingNow);
            Assert.False(Row("B.wav").IsInPlayer);

            list.Player.Pause();
            Assert.True(Row("A.wav").IsInPlayer);
            Assert.False(Row("A.wav").IsPlayingNow);

            await list.PlayAsync(Row("B.wav"));
            Assert.False(Row("A.wav").IsInPlayer);
            Assert.True(Row("B.wav").IsPlayingNow);

            // A file that changed is listed as a new row, which is marked too.
            var before = Row("B.wav");
            File.WriteAllBytes(_dir.File("B.wav"), [1, 2, 3, 4]);
            list.Refresh();
            await TestUi.Until(() => Row("B.wav") != before);
            Assert.True(Row("B.wav").IsPlayingNow);
        });
    }

    /// <summary>A recording that couldn't be opened stays named in the player (Play tries again) but isn't marked as loaded in the list.</summary>
    [Fact]
    public void A_recording_that_wont_open_isnt_marked_in_the_list()
    {
        TestUi.Run(async dispatcher =>
        {
            File.WriteAllBytes(_dir.File("Bad.wma"), [1, 2, 3]);
            using var list = new RecordingsViewModel(dispatcher, Opener(_ => throw new IOException("The file is damaged.")));
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1);

            await list.PlayAsync(list.Items[0]);
            Assert.NotNull(list.Player.Error);
            Assert.False(list.Items[0].IsInPlayer);
        });
    }

    /// <summary>Renamed while it plays, the row takes its new name at once and keeps its mark, before the folder is listed again.</summary>
    [Fact]
    public void A_renamed_recording_keeps_its_mark_in_the_list()
    {
        TestUi.Run(async dispatcher =>
        {
            File.WriteAllBytes(_dir.File("Take.wav"), [1, 2, 3]);
            using var list = new RecordingsViewModel(dispatcher, Opener(p => new FakePlayback(p)));
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1);
            await list.PlayAsync(list.Items[0]);

            Assert.Null(await list.RenameAsync(list.Items[0], "Interview"));
            var row = Assert.Single(list.Items);
            Assert.Equal("Interview.wav", row.Name);
            Assert.True(row.IsPlayingNow);
        });
    }

    /// <summary>
    /// Repair writes the whole copy beside the recording, sends the original to the Recycle Bin (a
    /// folder of the test's own here), and puts the copy in its place.
    /// </summary>
    [Fact]
    public void Repairing_puts_a_whole_copy_in_place_and_the_original_in_the_bin()
    {
        TestUi.Run(async dispatcher =>
        {
            var path = TestAudio.UnfinishedWav(_dir.File("Take.wav"), 16000, 2.0);
            var bin = Directory.CreateDirectory(_dir.File("bin")).FullName;
            using var list = new RecordingsViewModel(dispatcher, Opener(p => new FakePlayback(p)),
                recycle: (p, _) => File.Move(p, System.IO.Path.Combine(bin, System.IO.Path.GetFileName(p))));
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1 && list.Items[0].Unfinished);
            await list.PlayAsync(list.Items[0]);

            var recorded = File.GetLastWriteTimeUtc(path);
            list.Selected = list.Items[0];
            Assert.Null(await list.RepairAsync(list.Items[0], IntPtr.Zero));
            Assert.Null(list.Player.Path); // let go of before the file was replaced
            Assert.True(File.Exists(System.IO.Path.Combine(bin, "Take (original).wav")));
            Assert.False(Files.RecordingInfo.Inspect(path).Unfinished);
            Assert.Equal(recorded, File.GetLastWriteTimeUtc(path)); // still listed as when it was recorded
            Assert.False(File.Exists(path + ".repairing"));
            var row = Assert.Single(list.Items);
            Assert.False(row.Unfinished);
            Assert.Same(row, list.Selected); // the repaired row, still selected
        });
    }

    /// <summary>
    /// While the Recycle Bin asks about the original (Windows' question, for a share with none), the
    /// row already shows the repaired recording, still selected; and a listing then leaves it to the
    /// repair, even with the file changed under it.
    /// </summary>
    [Fact]
    public void The_repaired_row_is_shown_and_kept_while_the_bin_asks()
    {
        TestUi.Run(async dispatcher =>
        {
            var path = TestAudio.UnfinishedWav(_dir.File("Take.wav"), 16000, 2.0);
            var bin = Directory.CreateDirectory(_dir.File("bin")).FullName;
            using var answered = new ManualResetEventSlim();
            var asking = false;
            using var list = new RecordingsViewModel(dispatcher, Opener(p => new FakePlayback(p)), recycle: (p, _) =>
            {
                Volatile.Write(ref asking, true);
                answered.Wait(TimeSpan.FromSeconds(10));
                File.Move(p, System.IO.Path.Combine(bin, System.IO.Path.GetFileName(p)));
            });
            var listed = 0;
            list.FilesChanged += () => listed++;
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1 && list.Items[0].Unfinished);
            list.Selected = list.Items[0];

            var repair = list.RepairAsync(list.Items[0], IntPtr.Zero);
            try
            {
                await TestUi.Until(() => Volatile.Read(ref asking));
                var row = list.Items.Single(i => i.Path == path);
                Assert.False(row.Unfinished);
                Assert.Same(row, list.Selected);

                using (var f = new FileStream(path, FileMode.Append)) f.WriteByte(0); // changed under its row
                var before = listed;
                list.Refresh();
                await TestUi.Until(() => listed > before);
                Assert.Same(row, list.Items.Single(i => i.Path == path));
            }
            finally
            {
                answered.Set();
            }
            Assert.Null(await repair);
        });
    }

    /// <summary>A Recycle Bin that refuses the original (a share with none, say): it stays beside the repaired recording, listed.</summary>
    [Fact]
    public void An_original_the_bin_refuses_is_kept_beside_the_repaired_one()
    {
        TestUi.Run(async dispatcher =>
        {
            var path = TestAudio.UnfinishedWav(_dir.File("Take.wav"), 16000, 2.0);
            using var list = new RecordingsViewModel(dispatcher, Opener(p => new FakePlayback(p)),
                recycle: (p, _) => throw new IOException("There is no Recycle Bin here."));
            list.SetFolder(_dir.Path);
            await TestUi.Until(() => list.Items.Count == 1 && list.Items[0].Unfinished);

            var problem = await list.RepairAsync(list.Items[0], IntPtr.Zero);
            Assert.Contains("Take (original).wav", problem);
            Assert.False(Files.RecordingInfo.Inspect(path).Unfinished);
            Assert.True(Files.RecordingInfo.Inspect(_dir.File("Take (original).wav")).Unfinished); // the original, as it was
            await TestUi.Until(() => list.Items.Count == 2);
        });
    }

    /// <summary>The bar's end, the furthest played while the length is unknown, is forgotten with the recording, and the bar told.</summary>
    [Fact]
    public void The_position_bar_forgets_how_far_the_last_recording_played()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path) { Duration = TimeSpan.Zero }));
            var raised = new List<string?>();
            player.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            await player.PlayAsync(_dir.File("cut.wma"));
            fake!.Seek(TimeSpan.FromSeconds(40));
            await TestUi.Until(() => player.SliderMaximum > 39.9);
            raised.Clear();
            await player.PlayAsync(_dir.File("other.wma"));
            Assert.Equal(1, player.SliderMaximum);
            Assert.Contains(nameof(PlayerViewModel.SliderMaximum), raised);

            fake!.Seek(TimeSpan.FromSeconds(40));
            await TestUi.Until(() => player.SliderMaximum > 39.9);
            raised.Clear();
            await player.ReleaseAsync(_dir.File("other.wma"));
            Assert.Equal(1, player.SliderMaximum);
            Assert.Contains(nameof(PlayerViewModel.SliderMaximum), raised);
        });
    }

    /// <summary>With no length known, seeking back mustn't shrink the bar under what has been heard.</summary>
    [Fact]
    public void The_position_bar_keeps_its_end_when_seeking_back()
    {
        TestUi.Run(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path) { Duration = TimeSpan.Zero }));
            await player.PlayAsync(_dir.File("cut.wma"));
            fake!.Seek(TimeSpan.FromSeconds(40)); // played on to 40 s
            await TestUi.Until(() => player.PositionSeconds > 39.9);
            player.PositionSeconds = 10; // a click a quarter of the way along
            Assert.Equal(40, player.SliderMaximum);
        });
    }

    /// <summary>A recording that is playing can be renamed, and plays on under its new name.</summary>
    [Fact]
    public void Renaming_the_recording_that_is_playing_keeps_it_playing()
    {
        TestUi.Run(async dispatcher =>
        {
            var path = _dir.File("Take.wav");
            File.WriteAllBytes(path, [1, 2, 3]);
            FakePlayback? fake = null;
            using var list = new RecordingsViewModel(dispatcher, Opener(p => fake = new FakePlayback(p)));
            list.SetFolder(_dir.Path);
            var item = new RecordingItem(new FileInfo(path));
            await list.PlayAsync(item);
            Assert.True(list.Player.IsPlaying);

            Assert.Null(await list.RenameAsync(item, "Interview"));
            Assert.True(File.Exists(_dir.File("Interview.wav")));
            Assert.False(fake!.Disposed);
            Assert.True(list.Player.IsPlaying);
            Assert.Equal(_dir.File("Interview.wav"), list.Player.Path);
            Assert.Equal("Interview.wav", list.Player.Title);
        });
    }
}
