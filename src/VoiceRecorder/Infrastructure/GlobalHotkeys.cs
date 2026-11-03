using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// System-wide shortcuts: key combinations that work whichever app is in front, through Windows'
/// RegisterHotKey on a message-only window of their own. Create and use on the UI thread; the
/// actions run there.
/// </summary>
public sealed partial class GlobalHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;

    private readonly HwndSource _window;
    private readonly Dictionary<int, Action> _actions = [];
    private int _nextId = 1;

    public GlobalHotkeys()
    {
        // A message-only window: it receives WM_HOTKEY and is never shown.
        _window = new HwndSource(new HwndSourceParameters("VoiceRecorderHotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _window.AddHook(OnMessage);
    }

    /// <summary>
    /// Replaces every registered shortcut with <paramref name="shortcuts"/>. Each runs its action
    /// when pressed anywhere; holding it down doesn't repeat it.
    /// </summary>
    /// <returns>The shortcuts Windows refused, because another app (or Windows itself) holds them.</returns>
    public IReadOnlyList<Hotkey> Register(IEnumerable<(Hotkey Hotkey, Action Action)> shortcuts)
    {
        UnregisterAll();
        var refused = new List<Hotkey>();
        foreach (var (hotkey, action) in shortcuts)
        {
            var id = _nextId++;
            var vk = (uint)KeyInterop.VirtualKeyFromKey(hotkey.Key);
            if (RegisterHotKey(_window.Handle, id, Modifiers(hotkey.Modifiers) | ModNoRepeat, vk)) _actions[id] = action;
            else refused.Add(hotkey);
        }
        return refused;
    }

    public void UnregisterAll()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(_window.Handle, id);
        _actions.Clear();
    }

    private static uint Modifiers(ModifierKeys modifiers) =>
        (modifiers.HasFlag(ModifierKeys.Alt) ? ModAlt : 0) | (modifiers.HasFlag(ModifierKeys.Control) ? ModControl : 0)
        | (modifiers.HasFlag(ModifierKeys.Shift) ? ModShift : 0) | (modifiers.HasFlag(ModifierKeys.Windows) ? ModWin : 0);

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            action();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _window.Dispose();
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hwnd, int id);
}
