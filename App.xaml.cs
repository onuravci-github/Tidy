using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Tidy;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        AppPaths.MigrateOld();
        Loc.Init(Settings.Load().Language);
        try { SetCurrentProcessExplicitAppUserModelID(AppPaths.Id); } catch { }
        // unexpected error: don't close the app; log it and tell the user politely
        DispatcherUnhandledException += (s, ex) =>
        {
            LogError(ex.Exception);
            ex.Handled = true;
            try { Dialog.Info(MainWindow, Loc.T("app.error.title"), Loc.T("app.error.body") + "\n\n" + ex.Exception.Message); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (s, ex) => { LogError(ex.Exception); ex.SetObserved(); };
#if LOCAL_TESTS
        if (TestModes.TryRun(this, args)) return;
#endif
        // single instance: a second launch brings the existing window to the front (search shortcut → search box)
        bool testRun = args.Any(a => a.StartsWith("--shot="));
        if (args.Contains(AppPaths.ArgQuit))
        {
            // --quit: tell the running instance (if any) to exit cleanly, then exit; never opens a window
            try { using var ev = EventWaitHandle.OpenExisting(AppPaths.Id + ".Quit"); ev.Set(); } catch { }
            Shutdown();
            return;
        }
        if (!testRun)
        {
            _single = new Mutex(true, AppPaths.Id + ".Single", out bool first);
            if (!first && args.Contains(AppPaths.ArgRestart))
            {
                // restarting as administrator: wait for the old instance to exit
                try { first = _single.WaitOne(10000); } catch (AbandonedMutexException) { first = true; }
            }
            if (!first)
            {
                if (!args.Contains(AppPaths.ArgTray))
                {
                    TrayIcon.AllowSetForegroundWindow(-1); // let the running instance bring its window to the front
                    try { using var ev = EventWaitHandle.OpenExisting(args.Contains(AppPaths.ArgSearch) ? AppPaths.Id + ".Search" : AppPaths.Id + ".Open"); ev.Set(); } catch { }
                }
                Shutdown();
                return;
            }
            var evOpen = new EventWaitHandle(false, EventResetMode.AutoReset, AppPaths.Id + ".Open");
            var evSearch = new EventWaitHandle(false, EventResetMode.AutoReset, AppPaths.Id + ".Search");
            var evQuit = new EventWaitHandle(false, EventResetMode.AutoReset, AppPaths.Id + ".Quit");
            new Thread(() =>
            {
                var hs = new WaitHandle[] { evOpen, evSearch, evQuit };
                while (true)
                {
                    int i = WaitHandle.WaitAny(hs);
                    if (i == 2) { Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.Quit()); continue; }
                    Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.BringToFront(i == 1));
                }
            }) { IsBackground = true }.Start();
        }
        var w = new MainWindow(args);
        MainWindow = w;
        if (args.Contains(AppPaths.ArgTray) && !testRun) w.StartHidden(); // Windows startup: tray only
        else w.Show();
    }

    Mutex _single;

    /// <summary>Restarts the app (after the language changes).</summary>
    public static void Restart()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, AppPaths.ArgRestart) { UseShellExecute = false });
        }
        catch { }
    }

    internal static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Settings.Dir);
            File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SetCurrentProcessExplicitAppUserModelID(string id);
}
