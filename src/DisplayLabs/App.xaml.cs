using System.Windows;

namespace DisplayLabs;

/// <summary>
/// One Display Labs per session, in the notification area. Starting it again shows the running one.
///
///   DisplayLabs.exe          the window
///   DisplayLabs.exe --tray   start in the notification area (what "Start with Windows" runs)
/// </summary>
public partial class App : Application
{
    const string OneMutex = @"Local\DisplayLabs", ShowEvent = @"Local\DisplayLabs.Show";

    Mutex? mutex;
    EventWaitHandle? showSignal;
    RegisteredWaitHandle? showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        mutex = new Mutex(true, OneMutex, out bool first);
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        if (!first)
        {
            showSignal.Set();   // the running one comes to the front
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Dispatcher.BeginInvoke(window.ShowFromTray), null, Timeout.Infinite, executeOnlyOnce: false);
        if (!e.Args.Contains("--tray")) window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        showWait?.Unregister(null);
        showSignal?.Dispose();
        mutex?.Dispose();
        base.OnExit(e);
    }
}
