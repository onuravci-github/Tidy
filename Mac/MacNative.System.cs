using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;

namespace Tidy;

/// <summary>System calls around the app itself: helper programs, running programs, the app in front and the keyboard layout.</summary>
public static unsafe partial class MacNative
{
    static class Sys
    {
        public const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon", CoreServices = "/System/Library/Frameworks/CoreServices.framework/CoreServices",
            CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", ObjC = "/usr/lib/libobjc.A.dylib";

        [DllImport("libc")] public static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
        [DllImport("libc")] public static extern IntPtr* _NSGetEnviron();
        // posix_spawnattr_t is one pointer on macOS (spawn.h); these return the error number instead of setting errno
        [DllImport("libc")] public static extern int posix_spawnattr_init(IntPtr* attr);
        [DllImport("libc")] public static extern int posix_spawnattr_setflags(IntPtr* attr, short flags);
        [DllImport("libc")] public static extern int posix_spawnattr_destroy(IntPtr* attr);
        [DllImport("libc")] public static extern int posix_spawn(int* pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr fileActions, IntPtr* attr, IntPtr* argv, IntPtr envp);
        [DllImport("/usr/lib/libproc.dylib")] public static extern int proc_listallpids(int* buffer, int bytes);
        [DllImport("/usr/lib/libproc.dylib")] public static extern int proc_pidpath(int pid, byte* buffer, uint bytes);
        [DllImport("/usr/lib/libproc.dylib")] public static extern int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int bytes);
        [DllImport("libc")] public static extern int sysctl(int* name, uint names, void* old, nuint* oldBytes, void* fresh, nuint freshBytes);
        // Intel Macs export the version with 64-bit file numbers under a suffixed name
        [DllImport("libc", EntryPoint = "getfsstat")] public static extern int getfsstatArm(byte* buffer, int bytes, int mode);
        [DllImport("libc", EntryPoint = "getfsstat$INODE64")] public static extern int getfsstatX64(byte* buffer, int bytes, int mode);

        [DllImport(ObjC)] public static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjC)] public static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjC)] public static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(ObjC)] public static extern void objc_autoreleasePoolPop(IntPtr pool);
        [DllImport(ObjC)] public static extern IntPtr objc_retain(IntPtr obj);
        [DllImport(ObjC)] public static extern void objc_release(IntPtr obj);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Get(IntPtr obj, IntPtr sel);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern int GetInt(IntPtr obj, IntPtr sel);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void Give(IntPtr obj, IntPtr sel, IntPtr arg);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern byte Is(IntPtr obj, IntPtr sel, IntPtr arg);

        [DllImport(Carbon)] public static extern IntPtr TISCopyCurrentKeyboardLayoutInputSource();
        [DllImport(Carbon)] public static extern IntPtr TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
        [DllImport(Carbon)] public static extern IntPtr TISGetInputSourceProperty(IntPtr source, IntPtr key);
        [DllImport(Carbon)] public static extern byte LMGetKbdType();
        [DllImport(CoreServices)] public static extern int UCKeyTranslate(IntPtr layout, ushort code, ushort action, uint modifiers, uint keyboard, uint options, uint* deadKeys, nuint max, nuint* length, char* text);
        [DllImport(CoreFoundation)] public static extern IntPtr CFDataGetBytePtr(IntPtr data);
        [DllImport(CoreFoundation)] public static extern void CFRelease(IntPtr obj);
        [DllImport(CoreFoundation)] public static extern IntPtr CFNotificationCenterGetDistributedCenter();
        [DllImport(CoreFoundation)] public static extern void CFNotificationCenterAddObserver(IntPtr center, IntPtr observer, delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> callback, IntPtr name, IntPtr obj, nint suspension);

        /// <summary>The value of an exported CFStringRef constant.</summary>
        public static IntPtr Constant(string library, string name) => *(IntPtr*)NativeLibrary.GetExport(NativeLibrary.Load(library), name);
    }

    // ---------- programs ----------

    public static bool CanWrite(string path) => OperatingSystem.IsMacOS() && Sys.access(path, 2 /* W_OK */) == 0;

    /// <summary>
    /// Starts a program in a session of its own. launchd ends everything left in Tidy's process group when Tidy quits, and
    /// Process.Start can't leave that group; here the new session exists before the first line of the program runs.
    /// </summary>
    public static void SpawnDetached(string exe, params string[] args)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        const short SetSid = 0x0400;   // POSIX_SPAWN_SETSID
        var texts = args.Prepend(exe).Select(Marshal.StringToCoTaskMemUTF8).ToArray();
        try
        {
            var argv = stackalloc IntPtr[texts.Length + 1];
            for (int i = 0; i < texts.Length; i++) argv[i] = texts[i];
            argv[texts.Length] = IntPtr.Zero;
            IntPtr attr; int pid, error = Sys.posix_spawnattr_init(&attr);
            if (error == 0)
            {
                error = Sys.posix_spawnattr_setflags(&attr, SetSid);
                if (error == 0) error = Sys.posix_spawn(&pid, exe, IntPtr.Zero, &attr, argv, *Sys._NSGetEnviron());
                Sys.posix_spawnattr_destroy(&attr);
            }
            if (error != 0) throw new IOException($"{exe} could not be started (error {error})");
        }
        finally { foreach (var t in texts) Marshal.FreeCoTaskMem(t); }
    }

    /// <summary>
    /// The program files of everything that runs now, or null if macOS doesn't tell, not even for one program of this user.
    /// A program that was replaced or moved while it runs (updates do that) is listed with the place it was started from too.
    /// That one can be a relative path ("./tool").
    /// </summary>
    public static List<string> RunningPrograms()
    {
        var list = new List<string>();
        if (!OperatingSystem.IsMacOS()) return list;
        const int Max = 4096;   // PROC_PIDPATHINFO_MAXSIZE; a larger buffer is refused
        int n = Sys.proc_listallpids(null, 0);
        if (n <= 0) return null;
        var pids = new int[n + 64];
        fixed (int* p = pids) n = Sys.proc_listallpids(p, pids.Length * sizeof(int));
        if (n <= 0) return null;
        var path = stackalloc byte[Max]; var args = new byte[1 << 20];   // ARG_MAX; a larger buffer is refused, a smaller one can lose the beginning
        var unclear = new List<int>();
        foreach (int pid in pids.Take(n))
        {
            if (pid == 0) continue;   // the kernel
            // 0: the program file was deleted or replaced while the program runs
            int length = Sys.proc_pidpath(pid, path, Max); var now = length > 0 ? Encoding.UTF8.GetString(path, length) : null;
            var started = StartedFrom(pid, args);
            if (now != null) list.Add(now);
            if (started != null && started != now && (now == null || started.StartsWith('/'))) list.Add(started);
            if (now == null && started == null && IsMine(pid)) unclear.Add(pid);
        }
        // one that is just starting or ending has no path for a moment; one that stays without could be any program
        if (unclear.Count > 0)
        {
            Thread.Sleep(200);
            foreach (int pid in unclear)
                if (Sys.proc_pidpath(pid, path, Max) is > 0 and var length) list.Add(Encoding.UTF8.GetString(path, length));
                else if (StartedFrom(pid, args) is string started) list.Add(started);
                else if (IsMine(pid)) return null;
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>The program path a process was started with. Null for other users' processes and for ones that are gone.</summary>
    static string StartedFrom(int pid, byte[] buffer)
    {
        var name = stackalloc int[] { 1 /* CTL_KERN */, 49 /* KERN_PROCARGS2 */, pid }; nuint size = (nuint)buffer.Length;
        fixed (byte* b = buffer)
        {
            // the number of arguments (4 bytes), the path, a zero, the arguments…
            if (Sys.sysctl(name, 3, b, &size, null, 0) != 0 || size <= 4) return null;
            int length = buffer.AsSpan(4, Math.Min((int)size, buffer.Length) - 4).IndexOf((byte)0);
            return length > 0 ? Encoding.UTF8.GetString(b + 4, length) : null;
        }
    }

    /// <summary>Does this process belong to the user? Not if it has ended (also when its parent hasn't noticed yet).</summary>
    static bool IsMine(int pid)
    {
        var info = stackalloc uint[16];   // struct proc_bsdshortinfo, 64 bytes; the user is at byte 36
        return Sys.proc_pidinfo(pid, 13 /* PROC_PIDT_SHORTBSDINFO */, 0, info, 64) == 64 && info[9] == UserId;
    }

    /// <summary>
    /// Every folder where a disk or server is connected, as the kernel remembers it: no disk or server is asked, so one that
    /// doesn't answer can't hold Tidy up (DriveInfo.GetDrives does ask them all). Null if macOS doesn't tell.
    /// </summary>
    public static List<string> MountPoints()
    {
        if (!Mac) return null;
        const int Size = 2168, Name = 88, NameMax = 1024, NoWait = 2;   // struct statfs with 64-bit file numbers, f_mntonname, MNT_NOWAIT
        try
        {
            for (int room = 64; room <= 4096; room *= 4)
            {
                var buffer = new byte[room * Size]; int n;
                fixed (byte* b = buffer) n = Arm ? Sys.getfsstatArm(b, buffer.Length, NoWait) : Sys.getfsstatX64(b, buffer.Length, NoWait);
                if (n <= 0) return null;
                if (n >= room) continue;   // there may be more
                var list = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    var name = buffer.AsSpan(i * Size + Name, NameMax); int end = name.IndexOf((byte)0);
                    list.Add(Encoding.UTF8.GetString(end < 0 ? name : name[..end]));
                }
                return list.Contains("/") ? list : null;   // the start-up disk is always there: without it the answer was misread
            }
        }
        catch (Exception e) { App.LogError(e); }
        return null;
    }

    // ---------- the app in front ----------

    static IntPtr _front;

    /// <summary>Remembers the app the user is working in. Call it before a Tidy window opens over it.</summary>
    public static void RememberFrontApp()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var pool = Sys.objc_autoreleasePoolPush();
        try
        {
            var app = Sys.Get(Sys.Get(Sys.objc_getClass("NSWorkspace"), Sys.sel_registerName("sharedWorkspace")), Sys.sel_registerName("frontmostApplication"));
            // Tidy itself in front: there is nothing to go back to
            if (app != IntPtr.Zero && Sys.GetInt(app, Sys.sel_registerName("processIdentifier")) == Environment.ProcessId) app = IntPtr.Zero;
            if (app != IntPtr.Zero) Sys.objc_retain(app);
            if (_front != IntPtr.Zero) Sys.objc_release(_front);
            _front = app;
        }
        catch (Exception e) { App.LogError(e); }
        finally { Sys.objc_autoreleasePoolPop(pool); }
    }

    /// <summary>Gives the keyboard back to the remembered app (once). Does nothing if Tidy was in front itself.</summary>
    public static void ReturnToFrontApp()
    {
        if (!OperatingSystem.IsMacOS() || _front == IntPtr.Zero) return;
        var app = _front; _front = IntPtr.Zero;
        var pool = Sys.objc_autoreleasePoolPush();
        try
        {
            // since macOS 14 the app in front has to agree before another one may come forward
            var self = Sys.Get(Sys.objc_getClass("NSApplication"), Sys.sel_registerName("sharedApplication"));
            var yield = Sys.sel_registerName("yieldActivationToApplication:");
            if (Sys.Is(self, Sys.sel_registerName("respondsToSelector:"), yield) != 0) Sys.Give(self, yield, app);
            Sys.Is(app, Sys.sel_registerName("activateWithOptions:"), 2 /* ignoring other apps: macOS 13 needs it, later ones ignore it */);
        }
        catch (Exception e) { App.LogError(e); }
        finally { Sys.objc_release(app); Sys.objc_autoreleasePoolPop(pool); }
    }

    // ---------- keyboard layout (main thread only, says TextInputSources.h) ----------

    /// <summary>
    /// The key that types this letter. Shortcuts are registered by key position, and S sits elsewhere on Turkish F or Dvorak.
    /// With a layout that has no such letter (Russian…) the user's last Latin layout decides.
    /// </summary>
    public static uint KeyCode(char letter, uint usual)
    {
        if (!OperatingSystem.IsMacOS()) return usual;
        try
        {
            var key = Sys.Constant(Sys.Carbon, "kTISPropertyUnicodeKeyLayoutData"); uint keyboard = Sys.LMGetKbdType();
            var text = stackalloc char[4];
            for (int pass = 0; pass < 2; pass++)
            {
                var source = pass == 0 ? Sys.TISCopyCurrentKeyboardLayoutInputSource() : Sys.TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
                if (source == IntPtr.Zero) continue;
                try
                {
                    var data = Sys.TISGetInputSourceProperty(source, key);   // owned by the source; missing for a few old layouts
                    if (data == IntPtr.Zero) continue;
                    var layout = Sys.CFDataGetBytePtr(data);
                    for (ushort code = 0; code < 128; code++)
                    {
                        uint dead = 0; nuint length = 0;
                        if (Sys.UCKeyTranslate(layout, code, 0 /* key down */, 0, keyboard, 1 /* no dead keys */, &dead, 4, &length, text) == 0 && length == 1 && text[0] == letter) return code;
                    }
                }
                finally { Sys.CFRelease(source); }
            }
        }
        catch (Exception e) { App.LogError(e); }
        return usual;
    }

    static Action _layoutChanged;
    [UnmanagedCallersOnly] static void OnLayout(IntPtr center, IntPtr observer, IntPtr name, IntPtr obj, IntPtr info) => Dispatcher.UIThread.Post(() => _layoutChanged?.Invoke());

    /// <summary>Calls back whenever the user switches to another keyboard layout.</summary>
    public static void WatchKeyboardLayout(Action changed)
    {
        if (!OperatingSystem.IsMacOS()) return;
        bool first = _layoutChanged == null; _layoutChanged = changed;
        if (!first) return;
        try { Sys.CFNotificationCenterAddObserver(Sys.CFNotificationCenterGetDistributedCenter(), IntPtr.Zero, &OnLayout, Sys.Constant(Sys.Carbon, "kTISNotifySelectedKeyboardInputSourceChanged"), IntPtr.Zero, 4 /* deliver immediately */); }
        catch (Exception e) { App.LogError(e); }
    }
}
