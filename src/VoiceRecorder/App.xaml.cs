using System.Windows;
using System.Windows.Threading;
using VoiceRecorder.App.ViewModels;
using VoiceRecorder.App.Views;
using VoiceRecorder.Capture;
using VoiceRecorder.Encoders;
using VoiceRecorder.Formats;
using VoiceRecorder.Recording;
using VoiceRecorder.Settings;

namespace VoiceRecorder.App;

public partial class App : Application
{
    private WasapiBackend? _backend;
    private Recorder? _recorder;
    private MainViewModel? _vm;
    private bool _started; // the main window has loaded: errors from here on are not startup failures

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += OnFatalException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        // VOICERECORDER_HOME keeps settings and the log somewhere else: a portable copy, or a test run
        // that mustn't touch the real settings.
        var home = Environment.GetEnvironmentVariable("VOICERECORDER_HOME");
        if (!string.IsNullOrWhiteSpace(home)) AppLog.Directory = home;
        var version = typeof(App).Assembly.GetName().Version?.ToString(3);
        AppLog.Info($"Voice Recorder {version} starting on {Environment.OSVersion}");

        var store = new SettingsStore(string.IsNullOrWhiteSpace(home) ? SettingsStore.DefaultPath : System.IO.Path.Combine(home, "settings.json"));
        var settings = store.Load(out var problem);
        if (problem is not null) AppLog.Error(problem);

        var catalog = EncoderCatalog.Probe();
        foreach (var format in AudioFormats.All)
        {
            var caps = catalog.For(format);
            AppLog.Info(caps.IsAvailable ? $"{format}: {caps.Modes.Count} modes" : $"{format}: unavailable ({caps.UnavailableReason})");
        }

        try
        {
            _backend = new WasapiBackend();
        }
        catch (Exception ex)
        {
            AppLog.Error("Windows audio isn't available", ex);
            MessageBox.Show($"Windows' audio service isn't available, so nothing can be recorded:\n\n{ex.Message}",
                "Voice Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        foreach (var input in _backend.Inputs) AppLog.Info($"Input: {input.Name} [{input.Detail}] native {string.Join(",", input.NativeRates)} raw={input.RawSupported}");

        _recorder = new Recorder(_backend, Takes.Create, action => Dispatcher.BeginInvoke(action));
        _vm = new MainViewModel(settings, store, catalog, _recorder, Dispatcher);
        var window = new MainWindow(_vm);
        MainWindow = window;
        window.Loaded += (_, _) => _started = true;
        window.Show();
        if (!settings.FirstRunComplete) window.AskForFolder(firstRun: true);
    }

    /// <summary>Windows is logging off or shutting down: finish the file now, while there is time.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        AppLog.Info($"Session ending ({e.ReasonSessionEnding})");
        _vm?.SaveNow();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _vm?.SaveNow();
        _vm?.Dispose();
        _recorder?.Dispose();
        _backend?.Dispose();
        AppLog.Info("Exited");
        base.OnExit(e);
    }

    /// <summary>
    /// An error in the UI: report it and carry on. A recording in progress is left running; its
    /// capture and encoding happen on threads of their own and were not involved. An error while
    /// starting is the exception: there is no window to carry on in, and with the error handled the
    /// process would linger with none, so it exits.
    /// </summary>
    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
        MessageBox.Show($"{(_started ? "Something went wrong" : "Voice Recorder couldn't start")}:\n\n{e.Exception.Message}\n\nDetails are in the log ({AppLog.FilePath}).",
            "Voice Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
        if (!_started) Shutdown(1);
    }

    /// <summary>
    /// The process is about to die: save what has been recorded before it does. This runs on the
    /// faulting worker thread (UI exceptions are handled above), and the recorder belongs to the UI
    /// thread, so the save is handed to it. Only if the UI thread never even starts it (it may be the
    /// thing that is stuck) is it done here instead, as the last chance to finish the file, leaving
    /// the window alone; once the UI thread has started it, it is left to finish there, never run
    /// twice at once.
    /// </summary>
    private void OnFatalException(object sender, UnhandledExceptionEventArgs e)
    {
        AppLog.Error("Fatal exception", e.ExceptionObject as Exception);
        if (_vm is not { } vm) return;
        try
        {
            var op = Dispatcher.BeginInvoke(() => vm.SaveNow(onUiThread: true), DispatcherPriority.Send);
            if (op.Wait(TimeSpan.FromSeconds(5)) == DispatcherOperationStatus.Completed) return;
            if (op.Abort()) vm.SaveNow(onUiThread: false); // never started: do it here
            else op.Wait(TimeSpan.FromSeconds(60)); // started: let the UI thread finish the file
        }
        catch (Exception ex)
        {
            AppLog.Error("Saving the recording after a fatal error failed", ex);
        }
    }
}
