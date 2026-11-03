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

    /// <summary>Runs <paramref name="body"/> on an STA thread with a running dispatcher, as the app's UI thread is.</summary>
    private static void OnUiThread(Func<Dispatcher, Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await body(dispatcher);
                }
                catch (Exception e)
                {
                    failure = e;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "the test's UI thread didn't finish");
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>Lets the dispatcher run what was posted to it (the player's events arrive that way) until <paramref name="done"/>.</summary>
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out");
    }

    [Fact]
    public void A_recording_is_opened_off_the_ui_thread_and_played()
    {
        OnUiThread(async dispatcher =>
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
        OnUiThread(async dispatcher =>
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
            await Until(() => late.Disposed);
            Assert.False(late.IsPlaying);
        });
    }

    [Fact]
    public void A_recording_that_wont_open_says_why()
    {
        OnUiThread(async dispatcher =>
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
        OnUiThread(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path)));
            await player.PlayAsync(_dir.File("a.wav"));

            fake!.Pause(); // the output stops itself at the end
            await Task.Run(() => fake.Stop(null)); // raised on the output's thread
            await Until(() => !player.IsPlaying);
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
        OnUiThread(async dispatcher =>
        {
            FakePlayback? fake = null;
            using var player = new PlayerViewModel(dispatcher, Opener(path => fake = new FakePlayback(path)));
            await player.PlayAsync(_dir.File("a.wav"));

            await Task.Run(() => fake!.Stop(new IOException("The device was removed.")));
            await Until(() => player.Error is not null);
            Assert.Contains("The device was removed.", player.Error);
            Assert.False(player.IsPlaying);
            var failed = fake!;
            await Until(() => failed.Disposed);
            Assert.Equal(_dir.File("a.wav"), player.Path); // still named, so the play button opens it again

            await player.TogglePlayAsync();
            Assert.NotSame(failed, fake);
            Assert.True(fake!.IsPlaying);
            Assert.Null(player.Error);
        });
    }

    [Fact]
    public void Dragging_the_position_seeks_once_it_is_let_go()
    {
        OnUiThread(async dispatcher =>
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
        OnUiThread(async dispatcher =>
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

    /// <summary>A recording that is playing can be renamed, and plays on under its new name.</summary>
    [Fact]
    public void Renaming_the_recording_that_is_playing_keeps_it_playing()
    {
        OnUiThread(async dispatcher =>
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
