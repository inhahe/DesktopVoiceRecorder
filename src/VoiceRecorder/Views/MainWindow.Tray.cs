using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.App.ViewModels;

namespace VoiceRecorder.App.Views;

/// <summary>The notification-area icon and the system-wide shortcuts.</summary>
public partial class MainWindow
{
    private TrayIcon? _tray;
    private GlobalHotkeys? _hotkeys;
    private TaskbarState? _trayState;
    private WindowState _restoreState = WindowState.Normal;

    /// <summary>
    /// Applies the notification-area and shortcut settings: once the window has a handle, and again
    /// after Settings. Shortcuts another app already holds are said in the status line.
    /// </summary>
    internal void ApplyShellSettings()
    {
        try
        {
            ApplyShellSettingsCore();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Both are conveniences: the app records without them.
            AppLog.Error("Setting up the notification-area icon or the shortcuts failed", e);
            _vm.SetStatus($"The notification-area icon or the system-wide shortcuts couldn't be set up: {e.Message}", error: true);
        }
    }

    private void ApplyShellSettingsCore()
    {
        var settings = _vm.Settings;
        if (settings.TrayIcon)
        {
            if (_tray is null)
            {
                _tray = new TrayIcon();
                _tray.Activated += ShowFromTray;
                _tray.NotificationClicked += ShowFromTray;
                _tray.MenuRequested += ShowTrayMenu;
            }
            _trayState = null;
            UpdateTray();
        }
        else
        {
            _tray?.Dispose();
            _tray = null;
            if (!IsVisible) ShowFromTray(); // nothing else would bring it back
        }

        if (!settings.GlobalHotkeys)
        {
            _hotkeys?.UnregisterAll();
            return;
        }
        _hotkeys ??= new GlobalHotkeys();
        var shortcuts = new List<(Hotkey, Action)>();
        if (Hotkey.TryParse(settings.RecordStopHotkey) is { } recordStop) shortcuts.Add((recordStop, _vm.RecordOrStop));
        if (Hotkey.TryParse(settings.PauseResumeHotkey) is { } pauseResume) shortcuts.Add((pauseResume, _vm.PauseOrResumeIfRecording));
        // One that types a character on the keyboard in use (AltGr) would take it from every app.
        var typing = shortcuts.Where(s => KeyboardLayouts.Problem(s.Item1) is not null).ToList();
        shortcuts.RemoveAll(typing.Contains);
        var refused = _hotkeys.Register(shortcuts);
        AppLog.Info($"Shortcuts: {string.Join(", ", shortcuts.Select(s => s.Item1))}"
            + (refused.Count > 0 ? $"; refused (taken): {string.Join(", ", refused)}" : "")
            + (typing.Count > 0 ? $"; not registered (they type on this keyboard): {string.Join(", ", typing.Select(s => s.Item1))}" : ""));
        if (typing.Count > 0)
        {
            _vm.SetStatus($"{KeyboardLayouts.Problem(typing[0].Item1)} It isn't a shortcut here: choose another in Settings.", error: true);
        }
        else if (refused.Count > 0)
        {
            var names = string.Join(" and ", refused);
            _vm.SetStatus(refused.Count == 1
                ? $"{names} is already used by another app, so it isn't a shortcut here. Choose another in Settings."
                : $"{names} are already used by other apps, so they aren't shortcuts here. Choose others in Settings.", error: true);
        }
    }

    /// <summary>The icon follows the state the taskbar badge shows; its tooltip, the window's title.</summary>
    private void UpdateTray()
    {
        if (_tray is null) return;
        var state = _vm.TaskbarState;
        if (state != _trayState)
        {
            _tray.Update(TrayImage(state), _vm.WindowTitle);
            _trayState = state;
        }
        else
        {
            _tray.SetTip(_vm.WindowTitle);
        }
    }

    /// <summary>The app's icon, with the taskbar's badge for <paramref name="state"/> in its corner.</summary>
    internal static ImageSource TrayImage(TaskbarState state)
    {
        var badge = state switch
        {
            TaskbarState.Recording => Glyphs.RecordingBadge,
            TaskbarState.Paused => Glyphs.PausedBadge,
            TaskbarState.NeedsAttention => Glyphs.WarningBadge,
            _ => null,
        };
        var group = new DrawingGroup();
        group.Children.Add(new ImageDrawing(TrayIcon.AppIcon(TrayIcon.IconSize()), new Rect(0, 0, 32, 32)));
        if (badge is not null) group.Children.Add(new ImageDrawing(badge, new Rect(13, 13, 19, 19)));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>Brings the window back from the notification area (or from being minimized) and to the front.</summary>
    internal void ShowFromTray()
    {
        if (_closed) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        Activate();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            // Off the taskbar, the icon bringing it back: only with an icon the shell shows, and not
            // while a dialog is up, which would go with it.
            if (_tray is { IsShown: true } && _vm.Settings.MinimizeToTray && IsWindowEnabled(new WindowInteropHelper(this).Handle)) Hide();
        }
        else
        {
            _restoreState = WindowState;
        }
        base.OnStateChanged(e);
    }

    /// <summary>The icon's menu, at <paramref name="screenPoint"/> (pixels): show, record, pause, stop, exit.</summary>
    private void ShowTrayMenu(Point screenPoint)
    {
        // While a dialog (Settings, a question) has the window, only showing it is offered: the
        // dialog's answer is still to come, and a take or an exit under it would act behind it.
        var dialogOpen = !IsWindowEnabled(new WindowInteropHelper(this).Handle);
        var menu = new ContextMenu();
        var show = new MenuItem { Header = "Show Voice Recorder", FontWeight = FontWeights.SemiBold };
        show.Click += (_, _) => ShowFromTray();
        menu.Items.Add(show);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Record", Command = _vm.RecordCommand, IsEnabled = !dialogOpen });
        menu.Items.Add(new MenuItem { Header = _vm.PauseText, Command = _vm.PauseCommand, IsEnabled = !dialogOpen });
        menu.Items.Add(new MenuItem { Header = "Stop and save", Command = _vm.StopCommand, IsEnabled = !dialogOpen });
        menu.Items.Add(new Separator());
        var exit = new MenuItem { Header = "Exit", IsEnabled = !dialogOpen };
        exit.Click += (_, _) =>
        {
            ShowFromTray(); // closing may ask about a recording in progress, over the window
            Close();
        };
        menu.Items.Add(exit);

        // The shell lets the process it notified take the foreground; without it the menu wouldn't
        // close when clicked away from.
        SetForegroundWindow(_tray!.Handle);
        var scale = VisualTreeHelper.GetDpi(this);
        menu.Placement = PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = screenPoint.X / scale.DpiScaleX;
        menu.VerticalOffset = screenPoint.Y / scale.DpiScaleY;
        menu.IsOpen = true;
        menu.Focus();
    }

    private void DisposeShell()
    {
        _tray?.Dispose();
        _tray = null;
        _hotkeys?.Dispose();
        _hotkeys = null;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);

    /// <summary>False while a modal dialog (a message box, Settings) has the window disabled.</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(IntPtr hwnd);
}
