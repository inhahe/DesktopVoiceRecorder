using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>What the app asks of the Windows shell: opening things, revealing files, flashing the taskbar.</summary>
internal static partial class Shell
{
    /// <summary>Opens a file, folder or URI with whatever Windows associates with it.</summary>
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Error($"Couldn't open {target}", e);
            MessageBox.Show($"Windows couldn't open {target}:\n\n{e.Message}", "Voice Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Opens Explorer with <paramref name="path"/> selected.</summary>
    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Error($"Couldn't reveal {path}", e);
        }
    }

    /// <summary>Opens the Recording tab of the classic Sound control panel, where a device's format is set.</summary>
    public static void OpenSoundRecordingSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("control.exe", "mmsys.cpl,,1") { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Error("Couldn't open Sound settings", e);
        }
    }

    /// <summary>Flashes the window's taskbar button until it is brought to the front.</summary>
    public static void FlashUntilActive(Window window)
    {
        if (window.IsActive) return;
        var info = new FlashWInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWInfo>(),
            Hwnd = new WindowInteropHelper(window).Handle,
            Flags = FlashwAll | FlashwTimerNoFg,
            Count = uint.MaxValue,
        };
        FlashWindowEx(ref info);
    }

    private const uint FlashwAll = 3;
    private const uint FlashwTimerNoFg = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashWInfo info);
}
