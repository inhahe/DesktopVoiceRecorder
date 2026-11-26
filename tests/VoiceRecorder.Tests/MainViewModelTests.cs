using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Formats;
using VoiceRecorder.Recording;
using VoiceRecorder.Settings;

namespace VoiceRecorder.Tests;

/// <summary>The main window's view model, run on a dispatcher as the app runs it.</summary>
public class MainViewModelTests : IDisposable
{
    private static readonly EncoderCatalog Catalog = new([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);
    private readonly TestAudio.TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// What the panel is set to reaches the settings file without anything else being saved: a
    /// change and a quiet second, or a change and then quitting. The next run's panel starts there.
    /// </summary>
    [Fact]
    public void The_panels_format_is_saved_for_the_next_run()
    {
        var store = new SettingsStore(_dir.File("settings.json"));
        TestUi.Run(async dispatcher =>
        {
            var settings = new AppSettings { SaveDirectory = _dir.Path, DefaultFormat = AudioFormat.Opus };
            using var recorder = new Recorder(new FakeBackend(), (spec, path) => new FakeEncoder(spec, path), a => dispatcher.BeginInvoke(a));
            var vm = new MainViewModel(settings, store, Catalog, recorder, dispatcher);
            try
            {
                vm.Setup.Picker.Format = AudioFormat.Wav;
                await TestUi.Until(() => store.Load(out _).NextRecording?.FormatId == "wav");

                vm.Setup.Picker.SampleRate = 96000; // and quit before the second is up
            }
            finally
            {
                vm.Dispose();
            }
        });

        var next = new SetupViewModel(store.Load(out var problem), Catalog, () => [], () => Devices.InputSelection.Automatic);
        Assert.Null(problem);
        Assert.Equal(AudioFormat.Wav, next.Spec.Format);
        Assert.Equal(96000, next.Spec.SampleRate);
    }
}
