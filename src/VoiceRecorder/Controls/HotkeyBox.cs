using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VoiceRecorder.App.Infrastructure;

namespace VoiceRecorder.App.Controls;

/// <summary>
/// Shows a key combination (<see cref="Hotkey"/> text) and takes a new one when keys are pressed in
/// it. Backspace or Delete alone clears it. A combination that can't be a system-wide shortcut is
/// refused, with the reason shown until the keys are let go.
/// </summary>
public sealed class HotkeyBox : TextBox
{
    public static readonly DependencyProperty HotkeyTextProperty = DependencyProperty.Register(
        nameof(HotkeyText), typeof(string), typeof(HotkeyBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((HotkeyBox)d).ShowValue()));

    public HotkeyBox()
    {
        // The theme styles TextBox by its exact type; a subclass would otherwise get the classic look.
        SetResourceReference(StyleProperty, typeof(TextBox));
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        IsUndoEnabled = false;
        Loaded += (_, _) => ShowValue();
    }

    /// <summary>The combination, as <see cref="Hotkey.ToString"/> writes it; empty for none.</summary>
    public string HotkeyText
    {
        get => (string)GetValue(HotkeyTextProperty);
        set => SetValue(HotkeyTextProperty, value);
    }

    private void ShowValue() => Text = string.IsNullOrEmpty(HotkeyText) ? "None" : HotkeyText;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var key = Hotkey.RealKey(e);
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift) return; // moving on
        if (key is Key.Escape or Key.Enter && modifiers == ModifierKeys.None) return; // the dialog's Cancel and OK
        e.Handled = true; // nothing else typed here reaches the window, Alt+letter access keys included
        if (modifiers == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            HotkeyText = "";
            return;
        }
        if (Hotkey.IsModifier(key))
        {
            Text = string.Join("+", new Hotkey(modifiers, Key.None).ToString().Split('+').SkipLast(1)) + "+…";
            return;
        }
        var hotkey = new Hotkey(modifiers, key);
        if ((hotkey.Problem() ?? KeyboardLayouts.Problem(hotkey)) is { } problem)
        {
            Text = problem;
            return;
        }
        HotkeyText = hotkey.ToString();
        ShowValue();
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.None) ShowValue(); // a half-pressed combination or a refusal goes
        base.OnPreviewKeyUp(e);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        ShowValue();
        base.OnLostKeyboardFocus(e);
    }
}
