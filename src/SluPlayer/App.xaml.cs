using System.Windows;
using System.Windows.Threading;
using SluPlayer.Services;
using SluPlayer.Services.Settings;
using SluPlayer.UI;

namespace SluPlayer;

public partial class App : Application
{
    private int _errorDialogs;
    private bool _sessionEnding;

    internal SingleInstance? Single { get; init; }

    /// <summary>Loads settings and history (started before WPF).</summary>
    internal Task Data { get; init; } = Task.CompletedTask;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherException;
        base.OnStartup(e);
        Data.GetAwaiter().GetResult();
        var settings = SettingsService.Current;

        // --noactivate (scripts/tests): appear without stealing keyboard focus from the user's current app.
        // (A remembered maximized state is not applied then: MainWindow keeps it for the next normal start.)
        bool noActivate = e.Args.Contains("--noactivate", StringComparer.OrdinalIgnoreCase);
        try
        {
            var window = new MainWindow(settings, e.Args);
            MainWindow = window;
            // Delivers anything forwarded while the window was being built, then every later forward.
            Single?.SetHandler(args => Dispatcher.BeginInvoke(() => window.HandleExternalArgs(args)));
            window.Closed += (_, _) => Shutdown();
            if (noActivate) window.ShowActivated = false;
            window.Show();
            Warmup.End();
            AppUpdater.Start(settings.AutoUpdate, () => Dispatcher.BeginInvoke(() => window.ShowToast("업데이트됨: " + AppUpdater.CurrentVersion)));
        }
        catch (Exception ex)
        {
            // A process without a window must not keep the single-instance mutex: every later launch would be
            // forwarded to it and disappear.
            Log.Error("main window could not be shown", ex);
            AppUpdater.Start(settings.AutoUpdate, () => { }, atOnce: true); // perhaps the next version can
            if (!noActivate)
                MessageBox.Show("시작 실패\n\n" + ex.Message + "\n\n로그: " + Log.FilePath,
                    "SluPlayer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("exit");
        // Files opened from now on: this process does not play them any more.
        var late = new List<string[]>();
        Single?.SetHandler(args => { lock (late) late.Add(args); });
        void PassOn()
        {
            Single?.Dispose(); // whatever is opened after this starts by itself
            lock (late) foreach (var args in late) UI.MainWindow.RelaunchAfterExit(args);
        }
        // Ends the process when it installs something. The single-instance mutex is held until then.
        if (SettingsService.Current.AutoUpdate) AppUpdater.InstallAtExit(() => _sessionEnding, PassOn);
        Log.Flush();
        PassOn();
        base.OnExit(e);
    }

    /// <summary>
    /// Windows is logging off or shutting down: the process may be killed before the window's normal close
    /// sequence runs, so persist settings, window bounds and the playback position right away.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _sessionEnding = true;
        try { (MainWindow as MainWindow)?.SaveStateNow(); }
        catch (Exception ex) { Log.Error("session-end save failed", ex); }
        Log.Info("session ending: " + e.ReasonSessionEnding);
        Log.Flush();
        base.OnSessionEnding(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI exception", e.Exception);
        e.Handled = true;
        // Avoid stacking dialogs if something fails repeatedly (e.g. in a render loop).
        if (Interlocked.Increment(ref _errorDialogs) > 3) return;
        MessageBox.Show(
            "오류\n\n" + e.Exception.Message + "\n\n로그: " + Log.FilePath,
            "SluPlayer", MessageBoxButton.OK, MessageBoxImage.Warning);
        Interlocked.Decrement(ref _errorDialogs);
    }
}
