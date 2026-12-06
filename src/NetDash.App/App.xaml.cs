using System.Windows;

namespace NetDash.App;

public partial class App : Application
{
    private const string InstanceName = "HomeNetDashboard.SingleInstance";
    private const string ShowSignalName = "HomeNetDashboard.Show";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool screenshot = e.Args.Contains("--screenshot");

        // One copy at a time (one tray icon). A second launch just brings the first one forward.
        // Screenshot test runs skip this so they work while the real app is open.
        if (!screenshot)
        {
            _instanceMutex = new Mutex(true, InstanceName, out bool first);
            if (!first)
            {
                try { EventWaitHandle.OpenExisting(ShowSignalName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
                Shutdown();
                return;
            }
        }

        var window = new MainWindow(e.Args);
        MainWindow = window;
        if (!e.Args.Contains("--minimized")) window.Show();

        if (!screenshot)
        {
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
            new Thread(() =>
            {
                while (_showSignal.WaitOne()) Dispatcher.Invoke(window.ShowFromTray);
            }) { IsBackground = true }.Start();
        }
    }

    // Windows is shutting down or signing out: exit for real instead of hiding to the tray.
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as MainWindow)?.ExitApp();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
