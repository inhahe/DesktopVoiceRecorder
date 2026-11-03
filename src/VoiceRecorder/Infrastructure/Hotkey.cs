using System.Windows.Input;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// A key combination for a system-wide shortcut, such as Ctrl+Alt+R. Stored in the settings as its
/// text (<see cref="ToString"/>, read back by <see cref="TryParse"/>).
/// </summary>
/// <param name="Modifiers">Ctrl, Alt, Shift and Windows, in any combination.</param>
/// <param name="Key">The key itself; never a modifier key.</param>
public sealed record Hotkey(ModifierKeys Modifiers, Key Key)
{
    private static readonly (ModifierKeys Flag, string Name)[] ModifierNames =
        [(ModifierKeys.Control, "Ctrl"), (ModifierKeys.Alt, "Alt"), (ModifierKeys.Shift, "Shift"), (ModifierKeys.Windows, "Win")];

    /// <summary>"Ctrl+Alt+R": modifiers in a fixed order, then the key as a keyboard shows it.</summary>
    public override string ToString()
    {
        var parts = ModifierNames.Where(m => Modifiers.HasFlag(m.Flag)).Select(m => m.Name).ToList();
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    /// <summary>Reads what <see cref="ToString"/> wrote (any case, spaces allowed); null when it isn't a usable combination.</summary>
    public static Hotkey? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var modifiers = ModifierKeys.None;
        Key? key = null;
        foreach (var raw in text.Split('+'))
        {
            var part = raw.Trim();
            if (part.Length == 0) return null;
            var modifier = ModifierNames.FirstOrDefault(m => m.Name.Equals(part, StringComparison.OrdinalIgnoreCase)
                || (m.Flag == ModifierKeys.Control && part.Equals("Control", StringComparison.OrdinalIgnoreCase)));
            if (modifier.Name is not null)
            {
                modifiers |= modifier.Flag;
                continue;
            }
            if (key is not null || ParseKey(part) is not { } k) return null;
            key = k;
        }
        return key is { } found && new Hotkey(modifiers, found).Problem() is null ? new Hotkey(modifiers, found) : null;
    }

    /// <summary>
    /// Why this can't be a system-wide shortcut, or null. A system-wide shortcut takes its keys from
    /// every other app, so it needs the Windows key or two of Ctrl, Alt and Shift (one of them Ctrl
    /// or Alt): with one modifier it could be Ctrl+C or Alt+F4, and with none, typing. F13 to F24 are
    /// the exception, being on no ordinary keyboard: foot pedals and macro keys send them.
    /// </summary>
    public string? Problem()
    {
        if (IsModifier(Key) || Key == Key.None) return "Press a key along with the modifiers.";
        if (Key is >= Key.F13 and <= Key.F24 || Modifiers.HasFlag(ModifierKeys.Windows)) return null;
        var count = (Modifiers.HasFlag(ModifierKeys.Control) ? 1 : 0) + (Modifiers.HasFlag(ModifierKeys.Alt) ? 1 : 0)
            + (Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 0);
        if (count >= 2 && (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return null;
        return "Use two of Ctrl, Alt and Shift, or the Windows key: with fewer, the shortcut would take keys other apps need, like Ctrl+C.";
    }

    /// <summary>
    /// The key a key event is really about: Alt combinations report Key.System and the key in
    /// SystemKey, and on layouts where the combination is a dead key (AltGr+2 on Czech, say),
    /// DeadCharProcessed and the key in DeadCharProcessedKey.
    /// </summary>
    public static Key RealKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        _ => e.Key,
    };

    public static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>
    /// Keys whose enum name isn't what a keyboard shows: punctuation (as a US keyboard labels it)
    /// and keys whose value has two names, of which ToString may pick the older one ("Next").
    /// </summary>
    private static readonly (Key Key, string Name)[] KeyNames =
    [
        (Key.OemComma, ","), (Key.OemPeriod, "."), (Key.OemMinus, "-"), (Key.OemPlus, "="),
        (Key.OemSemicolon, ";"), (Key.OemQuestion, "/"), (Key.OemTilde, "`"), (Key.OemOpenBrackets, "["),
        (Key.OemCloseBrackets, "]"), (Key.OemPipe, "\\"), (Key.OemQuotes, "'"),
        (Key.Enter, "Enter"), (Key.PageUp, "PageUp"), (Key.PageDown, "PageDown"), (Key.Back, "Backspace"),
        (Key.CapsLock, "CapsLock"), (Key.PrintScreen, "PrintScreen"),
    ];

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (key - Key.NumPad0),
        _ => KeyNames.FirstOrDefault(k => k.Key == key).Name ?? key.ToString(),
    };

    private static Key? ParseKey(string name)
    {
        if (name.Length == 1 && char.IsAsciiDigit(name[0])) return Key.D0 + (name[0] - '0');
        if (name.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && name.Length == 4 && char.IsAsciiDigit(name[3]))
            return Key.NumPad0 + (name[3] - '0');
        if (KeyNames.FirstOrDefault(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } named)
            return named.Key;
        // Names only: Enum.TryParse would also take a number ("44" is A) or a list ("A,B").
        if (!char.IsAsciiLetter(name[0]) || !name.All(char.IsAsciiLetterOrDigit)) return null;
        return Enum.TryParse<Key>(name, ignoreCase: true, out var key) && !IsModifier(key) && key != Key.None ? key : null;
    }
}
