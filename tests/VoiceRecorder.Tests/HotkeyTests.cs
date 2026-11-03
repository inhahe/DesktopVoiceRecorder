using System.Windows.Input;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Formats;
using VoiceRecorder.Settings;

namespace VoiceRecorder.Tests;

/// <summary>System-wide shortcuts: how they are written, read back and checked.</summary>
public class HotkeyTests
{
    [Theory]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.R, "Ctrl+Alt+R")]
    [InlineData(ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Shift, Key.F9, "Ctrl+Alt+Shift+F9")]
    [InlineData(ModifierKeys.Windows | ModifierKeys.Shift, Key.D5, "Shift+Win+5")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.NumPad3, "Ctrl+Alt+Num3")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, Key.OemComma, "Ctrl+Shift+,")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.OemPipe, "Ctrl+Alt+\\")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.OemSemicolon, "Ctrl+Alt+;")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, Key.PageDown, "Ctrl+Shift+PageDown")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.Enter, "Ctrl+Alt+Enter")]
    [InlineData(ModifierKeys.None, Key.F13, "F13")]
    public void Written_in_a_fixed_order_and_read_back(ModifierKeys modifiers, Key key, string text)
    {
        var hotkey = new Hotkey(modifiers, key);
        Assert.Equal(text, hotkey.ToString());
        Assert.Equal(hotkey, Hotkey.TryParse(text));
    }

    [Theory]
    [InlineData("ctrl + alt + r", "Ctrl+Alt+R")]
    [InlineData("Control+Shift+P", "Ctrl+Shift+P")]
    [InlineData("Alt+Ctrl+F12", "Ctrl+Alt+F12")]
    [InlineData("Ctrl+Alt+Return", "Ctrl+Alt+Enter")] // another name for the same key
    [InlineData("Ctrl+Alt+Next", "Ctrl+Alt+PageDown")]
    public void Read_whatever_the_case_spacing_order_or_name(string text, string written) =>
        Assert.Equal(written, Hotkey.TryParse(text)?.ToString());

    [Theory]
    [InlineData("")]
    [InlineData("R")] // no modifier: it would take the key from every app's typing
    [InlineData("Shift+R")] // nor Shift alone
    [InlineData("Ctrl+C")] // one modifier: other apps' own shortcuts
    [InlineData("Alt+F4")]
    [InlineData("Shift+F13+F14")] // two keys
    [InlineData("Ctrl+Alt")] // no key
    [InlineData("Ctrl+Alt+R+T")]
    [InlineData("Ctrl+Alt+Banana")]
    [InlineData("Ctrl+Alt+44")] // a number Enum.TryParse would take as a key (A)
    [InlineData("Ctrl+Alt+A,B")] // a list it would combine
    [InlineData("Ctrl+Alt++")]
    public void Refused_when_it_cant_be_a_system_wide_shortcut(string text) => Assert.Null(Hotkey.TryParse(text));

    [Fact]
    public void A_shortcut_needs_two_modifiers_or_the_windows_key()
    {
        Assert.Contains("two of Ctrl, Alt and Shift", new Hotkey(ModifierKeys.Shift, Key.F5).Problem());
        Assert.Contains("like Ctrl+C", new Hotkey(ModifierKeys.Control, Key.C).Problem());
        Assert.NotNull(new Hotkey(ModifierKeys.Alt, Key.F4).Problem());
        Assert.NotNull(new Hotkey(ModifierKeys.None, Key.R).Problem());
        Assert.Null(new Hotkey(ModifierKeys.Windows, Key.F5).Problem());
        Assert.Null(new Hotkey(ModifierKeys.Control | ModifierKeys.Shift, Key.F5).Problem());
        Assert.Null(new Hotkey(ModifierKeys.Alt | ModifierKeys.Shift, Key.F5).Problem());
        Assert.Null(new Hotkey(ModifierKeys.None, Key.F24).Problem()); // pedals and macro keys
    }

    [Fact]
    public void Settings_default_to_off_with_suggested_shortcuts()
    {
        var settings = new AppSettings();
        Assert.False(settings.GlobalHotkeys);
        Assert.True(settings.TrayIcon);
        Assert.False(settings.MinimizeToTray);
        Assert.NotNull(Hotkey.TryParse(settings.RecordStopHotkey));
        Assert.NotNull(Hotkey.TryParse(settings.PauseResumeHotkey));
    }

    [Fact]
    public void The_two_shortcuts_must_differ_when_they_are_on()
    {
        var settings = new AppSettings();
        var vm = new SettingsViewModel(settings, new EncoderCatalog([FormatCapabilities.Wav()]), device: null)
        {
            PauseResumeHotkey = settings.RecordStopHotkey,
        };
        Assert.Null(vm.HotkeyError); // off: nothing to clash
        vm.GlobalHotkeys = true;
        Assert.NotNull(vm.HotkeyError);
        Assert.False(vm.CanApply);
        vm.PauseResumeHotkey = "";
        Assert.Null(vm.HotkeyError);
        vm.Apply();
        Assert.True(settings.GlobalHotkeys);
        Assert.Equal("", settings.PauseResumeHotkey);
    }
}
