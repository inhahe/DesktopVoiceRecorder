using System.Windows;
using System.Windows.Controls;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Capture;

namespace VoiceRecorder.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;
    private readonly Func<string, string?> _pickFolder;

    /// <param name="recording">A take is in progress: its folder can't change under it.</param>
    /// <param name="pickFolder">Shows the folder picker; null when cancelled.</param>
    public SettingsWindow(SettingsViewModel vm, bool recording, Func<string, string?> pickFolder)
    {
        _vm = vm;
        _pickFolder = pickFolder;
        DataContext = vm;
        InitializeComponent();
        if (recording)
        {
            ChangeFolderButton.IsEnabled = false;
            FolderBox.IsReadOnly = true;
            FolderLockedNote.Visibility = Visibility.Visible;
        }
    }

    private void OnModeLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: CaptureMode mode } button) button.IsChecked = mode == _vm.Mode;
    }

    private void OnModeChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: CaptureMode mode }) _vm.Mode = mode;
    }

    private void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        if (_pickFolder(_vm.Folder) is { } folder) _vm.Folder = folder;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanApply) return;
        DialogResult = true;
    }
}
