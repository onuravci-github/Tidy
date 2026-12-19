using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Tidy;

/// <summary>
/// Memory trimming: when the window is minimized or sent to the tray, collects the temporary memory built up
/// while browsing (preview cache, old search indexes, leftovers from the tools) and returns it to Windows.
/// The file list (for instant search) stays in memory.
/// </summary>
public partial class MainWindow
{
    readonly DispatcherTimer _trimTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    void SetupMemory()
    {
        _trimTimer.Tick += (s, e) =>
        {
            _trimTimer.Stop();
            if (!IsVisible || WindowState == WindowState.Minimized) TrimMemory();
        };
        StateChanged += (s, e) => { if (WindowState == WindowState.Minimized) _trimTimer.Start(); };
        IsVisibleChanged += (s, e) => { if (!IsVisible) _trimTimer.Start(); };
    }

    /// <summary>Collects unused memory and returns it to the operating system.</summary>
    void TrimMemory()
    {
        Thumbs.ClearCache();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        try { using var p = Process.GetCurrentProcess(); SetProcessWorkingSetSize(p.Handle, (IntPtr)(-1), (IntPtr)(-1)); } catch { }
    }

    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    /// <summary>For tests: a snapshot of memory usage (private bytes, working set, managed heap).</summary>
    string MemLine()
    {
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return $"private {p.PrivateMemorySize64 >> 20} MB · working set {p.WorkingSet64 >> 20} MB · managed {GC.GetTotalMemory(false) >> 20} MB";
    }
}
