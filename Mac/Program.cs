using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;

namespace Tidy;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Loc.Init(Settings.Load().Language);
#if LOCAL_TESTS
        if (MacTests.TryRun(args, out int code)) return code;
#endif
        if (!OneInstance.First(quiet: args.Contains(AppPaths.ArgTray))) return 0;
        return Build().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder Build() => AppBuilder.Configure<App>().UsePlatformDetect().WithTidyFont();

    /// <summary>Inter everywhere, also in the pictures of the self-tests, so they show what a Mac shows. Without it Avalonia takes Helvetica.</summary>
    public static AppBuilder WithTidyFont(this AppBuilder b) => b.WithInterFont().With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" });
}

/// <summary>
/// One Tidy per user. Finder already brings a running app forward by itself; launchd, "open -n" and a second copy of the app don't.
/// The first Tidy holds a lock file (macOS lets go of it however Tidy ends); a later one leaves a file for the first and quits.
/// </summary>
static class OneInstance
{
    const int Locked = 35;   // EWOULDBLOCK on macOS; .NET hands it over as HResult
    static readonly string Signal = Path.Combine(Settings.Dir, "open.signal");
    static FileStream _lock; static FileSystemWatcher _watch;

    /// <param name="quiet">Started at login: never opens the window of a Tidy that already runs.</param>
    public static bool First(bool quiet)
    {
        if (!OperatingSystem.IsMacOS()) return true;
        try { Directory.CreateDirectory(Settings.Dir); } catch { return true; }
        if (Lock()) { Take(); return true; }
        if (quiet) return false;
        try { File.WriteAllText(Signal, ""); } catch { return false; }
        // normally the first Tidy takes the file at once; if it was just closing, this one takes its place
        for (int i = 0; i < 50; i++)
        {
            Thread.Sleep(100);
            if (!File.Exists(Signal)) return false;
            if (Lock()) { Take(); return true; }
        }
        return false;
    }

    static bool Lock()
    {
        try { _lock = new FileStream(Path.Combine(Settings.Dir, "tidy.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException e) when (e.HResult == Locked) { return false; }
        catch { return true; }   // a full disk must never keep a disk cleaner from starting
    }

    static bool Take() { try { if (!File.Exists(Signal)) return false; File.Delete(Signal); return true; } catch { return false; } }

    /// <summary>Calls back (on the UI thread) when Tidy was started a second time.</summary>
    public static void Watch(Action open)
    {
        if (_lock == null) return;
        void Look() { if (Take()) Dispatcher.UIThread.Post(open); }
        try
        {
            _watch = new FileSystemWatcher(Settings.Dir, Path.GetFileName(Signal));
            _watch.Created += (_, _) => Look(); _watch.Changed += (_, _) => Look();
            _watch.EnableRaisingEvents = true;
            Look();   // one that came while this Tidy was still starting
        }
        catch (Exception e) { App.LogError(e); }
    }
}
