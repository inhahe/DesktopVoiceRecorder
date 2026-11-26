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
    public void Turning_name_reuse_off_replaces_an_untouched_remembered_name()
    {
        var settings = Settings(reuseLast: true);
        settings.RememberBaseName("Interview");
        var setup = Make(settings);
        Assert.Equal("Interview", setup.BaseName);
        var before = settings.DefaultSpec(Catalog);
        settings.ReuseLastFilename = false;
        setup.OnSettingsChanged(before);
        Assert.Equal("Recording_20261102_090000", setup.BaseName);
    }

    [Fact]
    public void A_timestamp_picked_from_the_list_survives_a_settings_change()
    {
        var settings = Settings(reuseLast: true);
        settings.RememberBaseName("Interview");
        var setup = Make(settings);
        setup.RefreshAutoName(); // the ▾ list opening
        var fresh = setup.NameChoices[0].Value;
        setup.BaseName = fresh;
        setup.OnSettingsChanged(settings.DefaultSpec(Catalog)); // OK in Settings, nothing changed
        Assert.Equal(fresh, setup.BaseName);
    }

    /// <summary>
    /// Picking the entry the box already shows changes no text, so only the pick itself can say the
    /// name is now the user's.
    /// </summary>
    [Fact]
    public void Picking_the_name_already_shown_makes_it_the_users()
    {
        var settings = Settings();
        settings.RememberBaseName("Interview");
        var setup = Make(settings);
        setup.RefreshAutoName(); // the ▾ list opening renews the box to the list's fresh entry
        var fresh = setup.NameChoices[0].Value;
        Assert.Equal(fresh, setup.BaseName);
        setup.PickName(fresh);
        var before = settings.DefaultSpec(Catalog);
        settings.ReuseLastFilename = true;
        setup.OnSettingsChanged(before);
        Assert.Equal(fresh, setup.BaseName); // not replaced by the remembered "Interview"
    }

    [Fact]
    public void A_settings_change_keeps_a_typed_name()
    {
        var settings = Settings(reuseLast: true);
        settings.RememberBaseName("Interview");
        var setup = Make(settings);
        setup.BaseName = "Lecture";
        var before = settings.DefaultSpec(Catalog);
        settings.ReuseLastFilename = false;
        setup.OnSettingsChanged(before);
        Assert.Equal("Lecture", setup.BaseName);
    }

    [Fact]
    public void The_format_comes_back_as_it_was_left()
    {
        var settings = Settings();
        settings.DefaultFormat = AudioFormat.Opus;
        var setup = Make(settings);
        var stored = 0;
        setup.SpecStored += () => stored++;
        setup.Picker.Format = AudioFormat.Wav;
        setup.Picker.SampleRate = 96000;
        setup.Picker.BitDepth = 24;
        Assert.Equal(3, stored); // each change reaches the settings for the owner to save

        var next = Make(settings); // the next run, over the settings as saved
        Assert.Equal(new AudioFormatSpec(AudioFormat.Wav, 96000, 1, 128, 24), next.Spec);
        Assert.True(next.DiffersFromDefaults); // still the panel's own choice, the defaults untouched
        Assert.Equal(AudioFormat.Opus, settings.DefaultFormat);

        next.ResetToDefaultsCommand.Execute(null);
        Assert.Null(settings.NextRecording); // following the defaults, not holding a copy of them
        Assert.False(Make(settings).DiffersFromDefaults);
    }

    /// <summary>
    /// The panel showing the defaults during a take follows a Settings change only once the take
    /// ends; a run that ends first (a crash, a power cut) still starts the next one from the new defaults.
    /// </summary>
    [Fact]
    public void A_defaults_change_during_a_take_survives_the_run_ending_first()
    {
        var settings = Settings();
        settings.DefaultFormat = AudioFormat.Opus;
        var setup = Make(settings);
        setup.Picker.Format = AudioFormat.Wav;
        setup.ResetToDefaultsCommand.Execute(null); // back at the defaults, after having had a choice of its own
        setup.Lock("Take.opus");

        var before = settings.DefaultSpec(Catalog);
        settings.SetDefaults(new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 128, 24)); // Settings, OK
        setup.OnSettingsChanged(before);
        Assert.Equal(AudioFormat.Opus, setup.Spec.Format); // still describing the take

        var next = Make(settings); // the run ended without the take's end
        Assert.Equal(new AudioFormatSpec(AudioFormat.Wav, 48000, 1, 128, 24), next.Spec);
        Assert.False(next.DiffersFromDefaults);
    }

    /// <summary>
    /// A panel left at the defaults is stored as "the defaults", not as what they resolved to on this
    /// run: the default format unavailable then (a Windows N without the Media Feature Pack) and
    /// available next time, the panel is at the real defaults.
    /// </summary>
    [Fact]
    public void A_panel_left_at_the_defaults_follows_them_when_the_encoders_change()
    {
        var settings = Settings(); // the defaults are M4A, which Catalog can't record: WAV stands in
        var setup = Make(settings);
        setup.Picker.Format = AudioFormat.Opus;
        setup.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(AudioFormat.Wav, setup.Spec.Format);

        var withAac = new EncoderCatalog([FormatCapabilities.Wav(), FormatCapabilities.Opus(),
            new FormatCapabilities(AudioFormat.M4a, [new EncoderMode(44100, 1, 128), new EncoderMode(48000, 1, 128)])]);
        var next = new SetupViewModel(settings, withAac, () => [], () => InputSelection.Automatic, () => _now);
        Assert.Equal(AudioFormat.M4a, next.Spec.Format);
        Assert.False(next.DiffersFromDefaults);
    }

    [Fact]
    public void A_restarted_panel_keeps_its_own_choice_through_a_settings_change()
    {
        var settings = Settings();
        settings.DefaultFormat = AudioFormat.Opus;
        Make(settings).Picker.Format = AudioFormat.Wav;

        var next = Make(settings);
        var before = settings.DefaultSpec(Catalog);
        settings.DefaultBitrateKbps = 64;
        next.OnSettingsChanged(before);
        Assert.Equal(AudioFormat.Wav, next.Spec.Format);

        // One that was showing the defaults when the app closed follows them, as it would have before.
        next.ResetToDefaultsCommand.Execute(null);
        var restarted = Make(settings);
        before = settings.DefaultSpec(Catalog);
        settings.DefaultBitrateKbps = 32;
        restarted.OnSettingsChanged(before);
        Assert.Equal(32, restarted.Spec.BitrateKbps);
    }

    [Fact]
    public async Task The_preview_looks_the_suffix_up_off_the_owning_thread()
    {
        using var gate = new ManualResetEventSlim();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A file check that blocks until released, like one on a network share that has dropped.
        var setup = new SetupViewModel(Settings(), Catalog, () => [], () => InputSelection.Automatic, () => _now,
            path => gate.Wait(TimeSpan.FromSeconds(10)) && taken.Contains(Path.GetFileName(path)));
        var ext = setup.Spec.Format.Extension();
        taken.Add($"Interview.{ext}");
        setup.BaseName = "Interview";

        var shown = Task.Run(() => setup.ResolvedNameText);
        Assert.True(await Task.WhenAny(shown, Task.Delay(TimeSpan.FromSeconds(2))) == shown, "Reading the preview waited for the file check.");
        Assert.Equal($"Will save as Interview.{ext}", await shown); // the bare name until the lookup is back

        gate.Set();
        var expected = $"Will save as Interview_2.{ext}";
        for (var deadline = DateTime.UtcNow.AddSeconds(5); setup.ResolvedNameText != expected && DateTime.UtcNow < deadline;)
            await Task.Delay(10);
        Assert.Equal(expected, setup.ResolvedNameText);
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

    /// <summary>
    /// While a take starts (a dropped share can take tens of seconds), the panel holds what is
    /// being started; if it doesn't start, the panel is as it was, the typed name included.
    /// </summary>
    [Fact]
    public void While_a_take_starts_the_panel_holds_still_and_a_failed_start_gives_it_back()
    {
        var settings = Settings();
        settings.DefaultFormat = AudioFormat.Opus;
        var setup = Make(settings);
        setup.BaseName = "Interview";
        var starting = setup.Spec;
        setup.Freeze();
        Assert.False(setup.IsEditable);

        var before = settings.DefaultSpec(Catalog);
        settings.DefaultFormat = AudioFormat.Wav;
        setup.OnSettingsChanged(before);
        Assert.Equal(starting, setup.Spec); // not what the take, already being started, will be

        setup.Thaw();
        Assert.True(setup.IsEditable);
        Assert.Equal("Interview", setup.BaseName);
        Assert.Equal(AudioFormat.Wav, setup.Spec.Format); // the settings applied meanwhile, now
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
