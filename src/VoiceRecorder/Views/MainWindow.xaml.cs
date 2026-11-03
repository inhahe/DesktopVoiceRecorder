using System.ComponentModel;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shell;
using VoiceRecorder.App.Infrastructure;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.Devices;
using VoiceRecorder.Settings;

namespace VoiceRecorder.App.Views;

public partial class MainWindow : Window, IMainView
{
    private readonly MainViewModel _vm;
    private bool _closingAfterStop;
    private bool _closeWhenSaved;
    private Point _dragStart;

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        vm.Attach(this);
        vm.PropertyChanged += OnViewModelChanged;
        RestorePlacement();
        UpdateTaskbar();

        // Shortcuts that act on the window rather than through a command.
        AddShortcut(Key.M, ModifierKeys.Control, () => _vm.IsMonitoring = !_vm.IsMonitoring);
        AddShortcut(Key.OemComma, ModifierKeys.Control, OpenSettings);
        AddShortcut(Key.F5, ModifierKeys.None, () => _vm.Recordings.Refresh());
        AddShortcut(Key.F, ModifierKeys.Control, () => FilterBox.Focus());
        AddShortcut(Key.N, ModifierKeys.Control, ((IMainView)this).FocusName);
        Activated += (_, _) =>
        {
            _vm.CheckPrivacy();
            _vm.Setup.RefreshAutoName();
        };
        NameBox.DropDownOpening += (_, _) => _vm.Setup.RefreshAutoName();
        NameBox.Picked += (_, name) => _vm.Setup.PickName(name);
        _vm.Recorder.Stopped += _ =>
        {
            // A close asked for while the take was being finalised happens once it is saved.
            if (!_closeWhenSaved) return;
            _closingAfterStop = true;
            Dispatcher.BeginInvoke(Close);
        };
        Loaded += (_, _) => ApplyShellSettings();
        Closed += (_, _) => DisposeShell();
    }

    private void AddShortcut(Key key, ModifierKeys modifiers, Action action) =>
        InputBindings.Add(new KeyBinding(new RelayCommand(action), key, modifiers));

    // --- IMainView ---------------------------------------------------------------------

    public void ShowError(string title, string message)
    {
        if (!IsVisible)
        {
            // Hidden in the notification area: said from there rather than lost.
            _tray?.Notify(title, message, warning: true);
            return;
        }
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public string? PickFolder(string initial) => FolderPicker.Pick(this, initial);

    public void Attention(string message)
    {
        if (!IsVisible && _tray is not null)
        {
            _tray.Notify("Voice Recorder", message, warning: true); // no taskbar button to flash
            return;
        }
        if (IsActive) return;
        Shell.FlashUntilActive(this);
        SystemSounds.Exclamation.Play();
    }

    void IMainView.FocusName() => NameBox.Focus();

    // --- first run ---------------------------------------------------------------------

    /// <summary>Asks where recordings go; on first run, offers the default folder as well.</summary>
    public async void AskForFolder(bool firstRun)
    {
        var dialog = new FirstRunWindow(AppSettings.DefaultSaveDirectory) { Owner = this };
        dialog.ShowDialog();
        var folder = dialog.Choice switch
        {
            FirstRunWindow.Answer.Default => AppSettings.DefaultSaveDirectory,
            FirstRunWindow.Answer.Choose => PickFolder(AppSettings.DefaultSaveDirectory),
            _ => null,
        };
        if (folder is not null && await _vm.SetFolderAsync(folder)) return;
        if (firstRun && await _vm.SetFolderAsync(AppSettings.DefaultSaveDirectory))
            _vm.SetStatus($"Recordings will be saved in {AppSettings.DefaultSaveDirectory}. Change it under Next recording › Change….");
    }

    // --- taskbar ---------------------------------------------------------------------------

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.TaskbarState) or nameof(MainViewModel.IsPaused)) UpdateTaskbar();
        if (e.PropertyName is nameof(MainViewModel.TaskbarState) or nameof(MainViewModel.WindowTitle)) UpdateTray();
    }

    private void UpdateTaskbar()
    {
        Taskbar.Overlay = _vm.TaskbarState switch
        {
            TaskbarState.Recording => Glyphs.RecordingBadge,
            TaskbarState.Paused => Glyphs.PausedBadge,
            TaskbarState.NeedsAttention => Glyphs.WarningBadge,
            _ => null,
        };
        Taskbar.ProgressState = _vm.TaskbarState == TaskbarState.NeedsAttention ? TaskbarItemProgressState.Paused : TaskbarItemProgressState.None;
        if (Taskbar.ProgressState == TaskbarItemProgressState.Paused) Taskbar.ProgressValue = 1;
        ThumbRecord.ImageSource = Glyphs.RecordButton;
        ThumbPause.ImageSource = _vm.IsPaused ? Glyphs.ResumeButton : Glyphs.PauseButton;
        ThumbPause.Description = _vm.IsPaused ? "Resume (Ctrl+P)" : "Pause (Ctrl+P)";
        ThumbStop.ImageSource = Glyphs.StopButton;
    }

    // --- closing ------------------------------------------------------------------------------

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm.IsStarting)
        {
            // A take still starting is discarded rather than started, once it settles (which can
            // take a dropped share's timeout); then close. Out of sight meanwhile: the user is done.
            e.Cancel = true;
            _vm.CancelStart();
            SavePlacement();
            Hide();
            _ = CloseWhenStartSettled();
            return;
        }
        if (_closingAfterStop || !(_vm.IsRecording || _vm.Recorder.State == Recording.RecorderState.Saving))
        {
            SavePlacement();
            base.OnClosing(e);
            return;
        }
        e.Cancel = true;
        if (_vm.Recorder.State == Recording.RecorderState.Saving)
        {
            _closeWhenSaved = true; // the Stopped handler closes the window once the file is finished
            return;
        }
        var answer = MessageBox.Show(this, "A recording is in progress. Stop it, save it, and quit?", "Voice Recorder",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        _ = StopThenClose();
    }

    private async Task CloseWhenStartSettled()
    {
        await _vm.WhenStartSettled;
        Close();
    }

    private async Task StopThenClose()
    {
        await _vm.StopForExitAsync();
        _closingAfterStop = true;
        Close();
    }

    private void RestorePlacement()
    {
        if (_vm.Settings.Window is not { } p) return;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var rect = new Rect(p.Left, p.Top, Math.Max(MinWidth, p.Width), Math.Max(MinHeight, p.Height));
        if (!screen.IntersectsWith(rect)) return; // the monitor it was on is gone
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (rect.Left, rect.Top, rect.Width, rect.Height);
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    private void SavePlacement()
    {
        var r = RestoreBounds.IsEmpty ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _vm.Settings.Window = new WindowPlacement(r.Left, r.Top, r.Width, r.Height, WindowState == WindowState.Maximized);
        _vm.Save();
    }

    // --- menu ---------------------------------------------------------------------------------

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings();

    private async void OpenSettings()
    {
        var device = InputDevices.Effective(_vm.Recorder.Inputs, _vm.Recorder.Input);
        var settingsVm = new SettingsViewModel(_vm.Settings, _vm.Catalog, device);
        var window = new SettingsWindow(settingsVm, _vm.IsRecording || _vm.IsStarting) { Owner = this };
        // Off while Settings is open: a shortcut pressed there goes into its box, not to the recorder.
        _hotkeys?.UnregisterAll();
        if (window.ShowDialog() != true)
        {
            ApplyShellSettings();
            return;
        }
        var oldFolder = _vm.Settings.EffectiveSaveDirectory;
        var folder = settingsVm.Folder;
        if (!string.Equals(folder, oldFolder, StringComparison.OrdinalIgnoreCase))
        {
            // The rest of the settings apply now; the folder once the check (off the UI thread) passes.
            settingsVm.Folder = oldFolder;
            _vm.OnSettingsApplied(settingsVm.Apply(), oldFolder);
            ApplyShellSettings();
            await _vm.SetFolderAsync(folder);
            return;
        }
        _vm.OnSettingsApplied(settingsVm.Apply(), oldFolder);
        ApplyShellSettings();
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLog(object sender, RoutedEventArgs e) => Shell.Open(AppLog.Directory);

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnShortcuts(object sender, RoutedEventArgs e)
    {
        var settings = _vm.Settings;
        var anywhere = !settings.GlobalHotkeys ? "\n\nSystem-wide shortcuts can be turned on in Settings."
            : "\n\nAnywhere (set in Settings):\n"
              + (settings.RecordStopHotkey.Length > 0 ? $"{settings.RecordStopHotkey}\tRecord, or stop and save\n" : "")
              + (settings.PauseResumeHotkey.Length > 0 ? $"{settings.PauseResumeHotkey}\tPause / resume\n" : "");
        MessageBox.Show(this,
            "Ctrl+R\tRecord\n" +
            "Ctrl+P\tPause / resume\n" +
            "Ctrl+S\tStop and save\n" +
            "Ctrl+M\tMonitor input levels\n" +
            "Ctrl+N\tEdit the next file name\n" +
            "Alt+Down, F4\tIn the file name: list the remembered names\n" +
            "Ctrl+F\tFilter the recordings\n" +
            "Ctrl+,\tSettings\n" +
            "F5\tRefresh the recordings\n\n" +
            "In the recordings list:\n" +
            "Enter\tPlay\n" +
            "Space\tPlay / pause\n" +
            "F2\tRename\n" +
            "Del\tMove to the Recycle Bin\n" +
            "Drag a recording onto another app or folder to copy it there." +
            anywhere.TrimEnd('\n'),
            "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.None);
    }

    private void OnGainDoubleClick(object sender, MouseButtonEventArgs e) => _vm.GainDb = 0;

    // --- recordings list ---------------------------------------------------------------------------

    private List<RecordingItem> SelectedRecordings => RecordingsGrid.SelectedItems.OfType<RecordingItem>().ToList();

    private RecordingItem? CurrentRecording => RecordingsGrid.SelectedItem as RecordingItem;

    private void OnRefreshRecordings(object sender, RoutedEventArgs e) => _vm.Recordings.Refresh();

    private void OnRecordingDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(RecordingsGrid, d) is DataGridRow) PlayRecording();
    }

    private void OnPlayRecording(object sender, RoutedEventArgs e) => PlayRecording();

    private void PlayRecording()
    {
        if (CurrentRecording is { } r) _ = _vm.Recordings.PlayAsync(r);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => _ = _vm.Recordings.PlayOrPauseSelectedAsync();

    private void OnScrubStarted(object sender, DragStartedEventArgs e) => _vm.Recordings.Player.IsScrubbing = true;

    private void OnScrubCompleted(object sender, DragCompletedEventArgs e) => _vm.Recordings.Player.IsScrubbing = false;

    private void OnOpenRecording(object sender, RoutedEventArgs e) => OpenRecording();

    /// <summary>Opens the recording in the player Windows associates with it; off the UI thread, since Windows looks at the file first.</summary>
    private async void OpenRecording()
    {
        if (CurrentRecording is not { IsRecording: false } r) return;
        if (await Task.Run(() => Shell.TryOpen(r.Path)) is { } problem)
            ShowError("Can't open the recording", $"Windows couldn't open {r.Name}:\n\n{problem}");
    }

    private void OnRevealRecording(object sender, RoutedEventArgs e)
    {
        if (CurrentRecording is { } r) Shell.Reveal(r.Path);
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        var paths = SelectedRecordings.Select(r => r.Path).ToList();
        if (paths.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, paths));
    }

    private void OnRenameRecording(object sender, RoutedEventArgs e) => RenameRecording();

    private async void RenameRecording()
    {
        if (CurrentRecording is not { } r) return;
        if (r.IsRecording)
        {
            ShowError("Rename", "That recording is still being made. Rename it once it is saved.");
            return;
        }
        var prompt = new TextPromptWindow("Rename recording", $"New name for {r.Name}:",
            System.IO.Path.GetFileNameWithoutExtension(r.Name), name => Files.FileNaming.Validate(name))
        {
            Owner = this,
        };
        if (prompt.ShowDialog() != true) return;
        if (await _vm.Recordings.RenameAsync(r, prompt.Value) is { } problem) ShowError("Couldn't rename", problem);
    }

    private void OnDeleteRecording(object sender, RoutedEventArgs e) => DeleteRecordings();

    private async void DeleteRecordings()
    {
        var items = SelectedRecordings.Where(r => !r.IsRecording).ToList();
        if (items.Count == 0) return;
        var what = items.Count == 1 ? items[0].Name : $"these {items.Count} recordings";
        if (MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete", MessageBoxButton.OKCancel,
                MessageBoxImage.Question, MessageBoxResult.OK) != MessageBoxResult.OK) return;
        // The window's content waits while Windows works, and may ask, off the UI thread: nothing
        // here should act on files being deleted.
        RecordingsGrid.IsEnabled = false;
        string? problem;
        try
        {
            problem = await _vm.Recordings.DeleteAsync(items, new System.Windows.Interop.WindowInteropHelper(this).Handle);
        }
        finally
        {
            RecordingsGrid.IsEnabled = true;
        }
        if (problem is not null) ShowError("Couldn't delete", problem);
    }

    private void OnRecordingsKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                PlayRecording();
                e.Handled = true;
                break;
            case Key.Space:
                _ = _vm.Recordings.PlayOrPauseSelectedAsync();
                e.Handled = true;
                break;
            case Key.F2:
                RenameRecording();
                e.Handled = true;
                break;
            case Key.Delete:
                DeleteRecordings();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Dragging recordings out of the list copies them wherever they are dropped (Explorer, an email, an editor).</summary>
    private void OnGridMouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(null);

    private void OnGridMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (e.OriginalSource is not DependencyObject d || ItemsControl.ContainerFromElement(RecordingsGrid, d) is not DataGridRow) return;
        var paths = SelectedRecordings.Where(r => !r.IsRecording).Select(r => r.Path).ToArray();
        if (paths.Length == 0) return;
        DragDrop.DoDragDrop(RecordingsGrid, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy);
    }
}
