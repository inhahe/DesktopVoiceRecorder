using System.Runtime.InteropServices;
using System.Windows.Input;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// What a key combination types on a keyboard layout. On layouts with AltGr, Windows takes Ctrl+Alt
/// for AltGr, so Ctrl+Alt+Q types @ on a German keyboard and Ctrl+Alt+R ® on US-International: as
/// a system-wide shortcut it would take that character from every app.
/// </summary>
internal static partial class KeyboardLayouts
{
    private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkLShift = 0xA0, VkLControl = 0xA2, VkRMenu = 0xA5;
    private const uint MapVkToVsc = 0;
    private const uint DontChangeKeyboardState = 0x4; // Windows 10 1607 and later

    /// <summary>
    /// The character (or dead key) <paramref name="hotkey"/> types on <paramref name="layout"/>,
    /// the calling thread's when zero; null when it types nothing. Only Ctrl+Alt (AltGr) can: with
    /// the Windows key, or Ctrl or Alt alone, a key types no character.
    /// </summary>
    public static string? Typed(Hotkey hotkey, IntPtr layout = default)
    {
        var m = hotkey.Modifiers;
        if (m.HasFlag(ModifierKeys.Windows) || !m.HasFlag(ModifierKeys.Control) || !m.HasFlag(ModifierKeys.Alt)) return null;
        var hkl = layout == IntPtr.Zero ? GetKeyboardLayout(0) : layout;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(hotkey.Key);
        var state = new byte[256];
        state[VkControl] = state[VkLControl] = state[VkMenu] = state[VkRMenu] = 0x80; // AltGr is left Ctrl and right Alt
        if (m.HasFlag(ModifierKeys.Shift)) state[VkShift] = state[VkLShift] = 0x80;
        var buffer = new char[8];
        var count = ToUnicodeEx(vk, MapVirtualKeyEx(vk, MapVkToVsc, hkl), state, buffer, buffer.Length, DontChangeKeyboardState, hkl);
        if (count == 0) return null;
        var text = new string(buffer, 0, Math.Abs(count)); // negative: a dead key, which types with the next
        return text.All(char.IsControl) ? null : text;
    }

    /// <summary>
    /// Why <paramref name="hotkey"/> can't be a shortcut, or null: it types a character on one of
    /// the keyboard layouts installed, and a system-wide shortcut takes the key whichever layout the
    /// app in front is using.
    /// </summary>
    public static string? Problem(Hotkey hotkey)
    {
        foreach (var layout in Loaded().Prepend(IntPtr.Zero))
        {
            if (Typed(hotkey, layout) is not { } typed) continue;
            var name = layout == IntPtr.Zero ? "this keyboard" : $"the {LayoutName(layout)} keyboard";
            return $"On {name}, {hotkey} types {typed}, so it would take that character from every app.";
        }
        return null;
    }

    /// <summary>The language a layout is for, as Windows names it ("German (Germany)").</summary>
    private static string LayoutName(IntPtr layout)
    {
        try
        {
            return System.Globalization.CultureInfo.GetCultureInfo((int)(layout.ToInt64() & 0xFFFF)).DisplayName;
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return "installed";
        }
    }

    /// <summary>The keyboard layouts loaded for this desktop session.</summary>
    public static IReadOnlyList<IntPtr> Loaded()
    {
        var count = GetKeyboardLayoutList(0, null);
        var list = new IntPtr[count];
        return list[..GetKeyboardLayoutList(count, list)];
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? list);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static partial uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState,
        [Out] char[] buffer, int bufferSize, uint flags, IntPtr layout);
}
