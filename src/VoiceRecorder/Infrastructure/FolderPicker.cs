using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace VoiceRecorder.App.Infrastructure;

/// <summary>Windows' folder dialog, for choosing where recordings go.</summary>
internal static class FolderPicker
{
    /// <summary>
    /// Asks for a folder, starting at <paramref name="initial"/>; null when cancelled. The dialog
    /// belongs to <paramref name="owner"/>, the window it was opened from: owned by another, it would
    /// open over the wrong window and, on closing, re-enable one that a modal dialog had disabled.
    /// </summary>
    public static string? Pick(Window owner, string initial)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where recordings are saved",
            InitialDirectory = Directory.Exists(initial) ? initial : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
}
