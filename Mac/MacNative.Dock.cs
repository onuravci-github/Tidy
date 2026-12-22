using System.Runtime.InteropServices;
using System.Text;

namespace Tidy;

/// <summary>System calls for removing apps: the Dock's settings, and asking an open app to quit.</summary>
public static unsafe partial class MacNative
{
    static class Cf
    {
        const string Lib = Sys.CoreFoundation;
        // Boolean is one byte, CFIndex and CFOptionFlags are as wide as a pointer. "Copy" and "Create" results belong to the caller.
        [DllImport(Lib)] public static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
        [DllImport(Lib)] public static extern IntPtr CFPreferencesCopyValue(IntPtr key, IntPtr app, IntPtr user, IntPtr host);
        [DllImport(Lib)] public static extern void CFPreferencesSetValue(IntPtr key, IntPtr value, IntPtr app, IntPtr user, IntPtr host);
        [DllImport(Lib)] public static extern byte CFPreferencesSynchronize(IntPtr app, IntPtr user, IntPtr host);
        [DllImport(Lib)] public static extern byte CFPreferencesAppValueIsForced(IntPtr key, IntPtr app);
        [DllImport(Lib)] public static extern nuint CFGetTypeID(IntPtr obj);
        [DllImport(Lib)] public static extern nuint CFArrayGetTypeID();
        [DllImport(Lib)] public static extern nint CFArrayGetCount(IntPtr array);
        [DllImport(Lib)] public static extern IntPtr CFArrayCreateMutableCopy(IntPtr allocator, nint capacity, IntPtr array);
        [DllImport(Lib)] public static extern void CFArrayRemoveValueAtIndex(IntPtr array, nint index);
        [DllImport(Lib)] public static extern byte CFEqual(IntPtr a, IntPtr b);
        [DllImport(Lib)] public static extern IntPtr CFPropertyListCreateData(IntPtr allocator, IntPtr value, nint format, nuint options, IntPtr* error);
        [DllImport(Lib)] public static extern nint CFDataGetLength(IntPtr data);

        [DllImport(Sys.ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendPid(IntPtr obj, IntPtr sel, int pid);

        public static IntPtr Text(string s) => CFStringCreateWithCString(IntPtr.Zero, s, 0x08000100 /* UTF-8 */);
        public static void Free(IntPtr o) { if (o != IntPtr.Zero) Sys.CFRelease(o); }
    }

    /// <summary>
    /// Takes entries out of lists in the Dock's settings. All the others are handed back to the system as the very objects it gave, and
    /// no other setting is written. True: changed; false: nothing to change; null: something was unclear or refused and all is as before.
    /// </summary>
    /// <param name="plan">Gets each list as an XML property list (null: not there) and returns the places to remove; null leaves everything alone.</param>
    public static bool? EditDock(string[] keys, Func<string[], int[][]> plan)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        int n = keys.Length; var names = new IntPtr[n]; var old = new IntPtr[n]; var fresh = new IntPtr[n]; IntPtr dock = IntPtr.Zero;
        try
        {
            dock = Cf.Text("com.apple.dock"); IntPtr user = Sys.Constant(Sys.CoreFoundation, "kCFPreferencesCurrentUser"), host = Sys.Constant(Sys.CoreFoundation, "kCFPreferencesAnyHost");
            Cf.CFPreferencesSynchronize(dock, user, host);
            var xml = new string[n];
            for (int i = 0; i < n; i++)
            {
                names[i] = Cf.Text(keys[i]); old[i] = Cf.CFPreferencesCopyValue(names[i], dock, user, host);
                if (old[i] == IntPtr.Zero) continue;
                if (Cf.CFGetTypeID(old[i]) != Cf.CFArrayGetTypeID() || (xml[i] = Xml(old[i])) == null) return null;
            }
            var go = plan(xml);
            if (go == null || go.Length != n) return null;
            if (go.All(g => g.Length == 0)) return false;
            for (int i = 0; i < n; i++)
            {
                if (go[i].Length == 0) continue;
                // a list set by the organisation that manages this Mac would come back anyway
                if (old[i] == IntPtr.Zero || Cf.CFPreferencesAppValueIsForced(names[i], dock) != 0) return null;
                nint count = Cf.CFArrayGetCount(old[i]); fresh[i] = Cf.CFArrayCreateMutableCopy(IntPtr.Zero, 0, old[i]);
                if (fresh[i] == IntPtr.Zero || go[i].Any(x => x < 0 || x >= count)) return null;
                foreach (int x in go[i].Distinct().OrderDescending()) Cf.CFArrayRemoveValueAtIndex(fresh[i], x);
            }
            void Write(IntPtr[] values) { for (int i = 0; i < n; i++) if (fresh[i] != IntPtr.Zero) Cf.CFPreferencesSetValue(names[i], values[i], dock, user, host); }
            Write(fresh); bool ok = Cf.CFPreferencesSynchronize(dock, user, host) != 0;
            for (int i = 0; ok && i < n; i++)
            {
                if (fresh[i] == IntPtr.Zero) continue;
                var now = Cf.CFPreferencesCopyValue(names[i], dock, user, host); ok = now != IntPtr.Zero && Cf.CFEqual(now, fresh[i]) != 0; Cf.Free(now);
            }
            if (ok) return true;
            Write(old); Cf.CFPreferencesSynchronize(dock, user, host); return null;
        }
        catch (Exception e) { App.LogError(e); return null; }
        finally { foreach (var o in names.Concat(old).Concat(fresh).Append(dock)) Cf.Free(o); }
    }

    static string Xml(IntPtr value)
    {
        var data = Cf.CFPropertyListCreateData(IntPtr.Zero, value, 100 /* XML 1.0 */, 0, null);
        if (data == IntPtr.Zero) return null;
        try { return Encoding.UTF8.GetString((byte*)Sys.CFDataGetBytePtr(data), checked((int)Cf.CFDataGetLength(data))); }
        finally { Cf.Free(data); }
    }

    // ---------- open apps ----------

    /// <summary>Everything that runs now, with its number; one program can be listed twice (see RunningPrograms). Null if macOS doesn't tell.</summary>
    public static List<(int pid, string path)> RunningProcesses()
    {
        var list = new List<(int, string)>();
        if (!OperatingSystem.IsMacOS()) return list;
        int n = Sys.proc_listallpids(null, 0);
        if (n <= 0) return null;
        var pids = new int[n + 64];
        fixed (int* p = pids) n = Sys.proc_listallpids(p, pids.Length * sizeof(int));
        if (n <= 0) return null;
        const int Max = 4096; var path = stackalloc byte[Max]; var args = new byte[1 << 20];
        foreach (int pid in pids.Take(n))
        {
            if (pid <= 1) continue;
            int length = Sys.proc_pidpath(pid, path, Max); var now = length > 0 ? Encoding.UTF8.GetString(path, length) : null;
            if (now != null) list.Add((pid, now));
            // "./X.app/…" could be any app of that name, so it counts only when macOS doesn't know the real place
            if (StartedFrom(pid, args) is string started && started != now && (now == null || started.StartsWith('/'))) list.Add((pid, started));
        }
        return list;
    }

    public enum QuitAnswer { Unknown, NotReady, Refused, Sent }

    /// <summary>
    /// Asks an app to quit, as its Quit menu does (it may ask to save first). Unknown: macOS doesn't list the process as an app;
    /// NotReady: it is still starting and would miss the question; Refused: macOS didn't deliver it; Sent: now it is up to the app.
    /// </summary>
    /// <param name="ready">Ask also when macOS doesn't say that it has finished starting.</param>
    public static QuitAnswer AskToQuit(int pid, bool ready)
    {
        if (!OperatingSystem.IsMacOS() || pid <= 1 || pid == Environment.ProcessId) return QuitAnswer.Unknown;
        var pool = objc_autoreleasePoolPush();
        try
        {
            NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);
            var app = Cf.SendPid(objc_getClass("NSRunningApplication"), Sel("runningApplicationWithProcessIdentifier:"), pid);
            if (app == IntPtr.Zero) return QuitAnswer.Unknown;
            if (!ready && !SendBool(app, Sel("isFinishedLaunching"))) return QuitAnswer.NotReady;
            return SendBool(app, Sel("terminate")) ? QuitAnswer.Sent : QuitAnswer.Refused;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }
}
