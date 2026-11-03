using System.Windows.Input;
using VoiceRecorder.App.Infrastructure;

namespace VoiceRecorder.Tests;

/// <summary>Shortcuts that would type a character on the keyboard in use (Ctrl+Alt is AltGr).</summary>
public class KeyboardLayoutsTests
{
    private static IntPtr? Loaded(int language, int layout) =>
        KeyboardLayouts.Loaded().Cast<IntPtr?>().FirstOrDefault(h =>
            (h!.Value.ToInt64() & 0xFFFF) == language && ((h.Value.ToInt64() >> 16) & 0xFFFF) == layout);

    /// <summary>
    /// German has AltGr: loaded for the test if the machine hasn't it (not activated, nor told to
    /// the shell) and unloaded straight after, so the user's input languages are as they were.
    /// </summary>
    [Fact]
    public void Ctrl_alt_types_with_altgr_on_german()
    {
        var german = Loaded(0x0407, 0x0407);
        var loadedHere = german is null;
        german ??= LoadKeyboardLayout("00000407", KlfNoTellShell);
        Assert.NotEqual(IntPtr.Zero, german);
        try
        {
            var ctrlAlt = ModifierKeys.Control | ModifierKeys.Alt;
            Assert.Equal("@", KeyboardLayouts.Typed(new Hotkey(ctrlAlt, Key.Q), german.Value));
            Assert.Equal("€", KeyboardLayouts.Typed(new Hotkey(ctrlAlt, Key.E), german.Value));
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ctrlAlt, Key.R), german.Value)); // the default shortcuts are safe there
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ctrlAlt, Key.P), german.Value));
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ctrlAlt, Key.F9), german.Value));
        }
        finally
        {
            if (loadedHere) UnloadKeyboardLayout(german.Value);
        }
    }

    /// <summary>
    /// A system-wide shortcut takes the key in every app, whatever layout each uses: one that types
    /// on any installed layout is refused, not only on the layout this app's thread happens to use.
    /// </summary>
    [Fact]
    public void A_shortcut_that_types_on_any_installed_layout_is_refused()
    {
        var german = Loaded(0x0407, 0x0407);
        var loadedHere = german is null;
        german ??= LoadKeyboardLayout("00000407", KlfNoTellShell); // not activated: this thread keeps its own
        try
        {
            var problem = KeyboardLayouts.Problem(new Hotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.Q));
            Assert.NotNull(problem);
            Assert.Contains("@", problem);
            Assert.Null(KeyboardLayouts.Problem(new Hotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.F9)));
        }
        finally
        {
            if (loadedHere) UnloadKeyboardLayout(german.Value);
        }
    }

    private const uint KlfNoTellShell = 0x80;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr LoadKeyboardLayout(string id, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnloadKeyboardLayout(IntPtr layout);

    [Fact]
    public void Ctrl_alt_types_nothing_on_plain_us()
    {
        if (Loaded(0x0409, 0x0409) is not { } us) return; // not on this machine
        Assert.Null(KeyboardLayouts.Typed(new Hotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.R), us));
        Assert.Null(KeyboardLayouts.Typed(new Hotkey(ModifierKeys.Control | ModifierKeys.Alt, Key.P), us));
    }

    [Fact]
    public void Without_ctrl_and_alt_together_nothing_is_typed_on_any_layout()
    {
        foreach (var layout in KeyboardLayouts.Loaded())
        {
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ModifierKeys.Windows | ModifierKeys.Alt, Key.Q), layout));
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ModifierKeys.Control | ModifierKeys.Shift, Key.Q), layout));
            Assert.Null(KeyboardLayouts.Typed(new Hotkey(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows, Key.Q), layout));
        }
    }
}
