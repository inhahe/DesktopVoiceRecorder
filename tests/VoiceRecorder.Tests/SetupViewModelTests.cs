using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Devices;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.Tests;

/// <summary>The next-recording panel: its name, and how it follows the defaults.</summary>
public class SetupViewModelTests : IDisposable
{
    private static readonly EncoderCatalog Catalog = new([FormatCapabilities.Wav(), FormatCapabilities.Opus()]);
    private readonly TestAudio.TempDir _dir = new();
    private DateTime _now = new(2026, 11, 2, 9, 0, 0);

    public void Dispose() => _dir.Dispose();

    private AppSettings Settings(bool reuseLast = false) => new() { ReuseLastFilename = reuseLast, SaveDirectory = _dir.Path };

    private SetupViewModel Make(AppSettings settings) =>
        new(settings, Catalog, () => [], () => InputSelection.Automatic, () => _now);

    [Fact]
    public void An_untouched_timestamp_name_is_the_time_the_take_starts()
    {
        var setup = Make(Settings());
        Assert.Equal("Recording_20261102_090000", setup.BaseName);
        _now = _now.AddHours(6);
        Assert.Equal("Recording_20261102_150000", setup.NameForTake());
    }

    [Fact]
    public void Coming_back_to_the_window_brings_an_untouched_timestamp_up_to_date()
    {
        var setup = Make(Settings());
        _now = _now.AddMinutes(30);
        setup.RefreshAutoName();
        Assert.Equal("Recording_20261102_093000", setup.BaseName);
        Assert.Equal("Recording_20261102_093000", setup.NameChoices[0].Value);
    }

    [Fact]
    public void A_typed_name_is_kept()
    {
        var setup = Make(Settings());
        setup.BaseName = "Interview";
        _now = _now.AddHours(6);
        setup.RefreshAutoName();
        Assert.Equal("Interview", setup.NameForTake());
    }

    [Fact]
    public void A_remembered_name_is_kept()
    {
        var settings = Settings(reuseLast: true);
        settings.RememberBaseName("Interview");
        var setup = Make(settings);
        _now = _now.AddHours(6);
        Assert.Equal("Interview", setup.NameForTake());
    }

    [Fact]
    public void The_lists_fresh_timestamp_stays_fresh_once_picked()
    {
        var setup = Make(Settings());
        setup.BaseName = "Interview";
        _now = _now.AddMinutes(5);
        setup.RefreshAutoName(); // the ▾ list opening
        var fresh = setup.NameChoices[0].Value;
        setup.BaseName = fresh;
        _now = _now.AddHours(1);
        Assert.Equal("Recording_20261102_100500", setup.NameForTake());
    }

    [Fact]
    public void Settings_changed_during_a_take_wait_for_it_to_end()
    {
        var settings = Settings();
        settings.DefaultFormat = AudioFormat.Opus;
        var setup = Make(settings);
        var take = setup.Spec;
        setup.Lock("Recording_20261102_090000.opus");

        var before = settings.DefaultSpec(Catalog);
        settings.DefaultFormat = AudioFormat.Wav;
        setup.OnSettingsChanged(before);
        Assert.Equal(take, setup.Spec); // the locked panel still describes the take being written

        setup.Unlock();
        Assert.Equal(AudioFormat.Wav, setup.Spec.Format); // then follows the new defaults
    }

    [Fact]
    public void A_panel_the_user_changed_keeps_its_choices_when_the_defaults_change()
    {
        var settings = Settings();
        var setup = Make(settings);
        setup.Picker.Format = AudioFormat.Opus;
        var before = settings.DefaultSpec(Catalog);
        settings.DefaultSampleRate = 96000;
        setup.OnSettingsChanged(before);
        Assert.Equal(AudioFormat.Opus, setup.Spec.Format);
    }

    [Fact]
    public void A_format_change_lands_on_a_rate_the_new_format_accepts()
    {
        var setup = Make(Settings());
        setup.Picker.Format = AudioFormat.Wav;
        setup.Picker.SampleRate = 44100;
        setup.Picker.Format = AudioFormat.Opus;
        Assert.Equal(48000, setup.Spec.SampleRate);
        Assert.Contains(setup.Spec.SampleRate, setup.Picker.AcceptedRates);
    }
}
