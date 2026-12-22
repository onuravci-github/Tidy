using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tidy;

/// <summary>The few macOS system calls Tidy needs. On any other system (development preview) they answer with safe defaults.</summary>
public static unsafe partial class MacNative
{
    static readonly bool Mac = OperatingSystem.IsMacOS();

    // struct stat (64-bit inodes), the same layout on Apple Silicon and Intel
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct StatBuf
    {
        [FieldOffset(0)] public int Dev;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(8)] public ulong Ino;
        [FieldOffset(80)] public long BirthSec;
        [FieldOffset(96)] public long Size;
        [FieldOffset(104)] public long Blocks;
        [FieldOffset(116)] public uint Flags;
    }

    const uint SF_DATALESS = 0x40000000;   // iCloud & co: the content is not on this disk

    // Intel Macs export the 64-bit-inode versions under a suffixed name
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] static extern int lstatArm([MarshalAs(UnmanagedType.LPUTF8Str)] string path, StatBuf* s);
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)] static extern int lstatX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, StatBuf* s);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] static extern int fstatArm(int fd, StatBuf* s);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] static extern int fstatX64(int fd, StatBuf* s);

    static readonly bool Arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    static bool LStat(string path, out StatBuf b)
    {
        b = default;
        if (!Mac) return false;
        fixed (StatBuf* p = &b) return (Arm ? lstatArm(path, p) : lstatX64(path, p)) == 0;
    }

    /// <summary>
    /// The space a file really takes on this disk. Virtual disks (Docker.raw…) and cloud-only files claim far more than they use;
    /// never larger than the file's own size, so small rounding differences don't show.
    /// </summary>
    public static long SizeOnDisk(string path, long length) => LStat(path, out var b) ? Math.Min(length, b.Blocks * 512) : length;

    public static bool IsCloudOnly(string path) => LStat(path, out var b) && (b.Flags & SF_DATALESS) != 0;

    // ---------- volumes and real paths ----------

    /// <summary>The number of the volume an item is on (a link counts as itself). -1 if it can't be read, always 0 on other systems.</summary>
    public static long Device(string path) => !Mac ? 0 : LStat(path, out var b) ? (uint)b.Dev : -1;

    [DllImport("libc", EntryPoint = "realpath")] static extern byte* realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* resolved);

    /// <summary>The path with every link on the way resolved. The item itself is not followed: deleting a link removes only the link.</summary>
    public static string RealPath(string path)
    {
        var dir = Mac ? Path.GetDirectoryName(path) : null;
        if (string.IsNullOrEmpty(dir)) return path;
        byte* buf = stackalloc byte[1025];   // PATH_MAX is 1024
        return realpath(dir, buf) == null ? path : Path.Combine(Marshal.PtrToStringUTF8((IntPtr)buf), Path.GetFileName(path));
    }

    /// <summary>Where a path really leads: every link resolved, the last part too. The path itself if that can't be read.</summary>
    public static string Target(string path)
    {
        if (!Mac) return path;
        byte* buf = stackalloc byte[1025];
        return realpath(path, buf) == null ? path : Marshal.PtrToStringUTF8((IntPtr)buf);
    }

    /// <summary>Is another disk or a server connected exactly here? Its volume is then not the one of the folder it is in.</summary>
    public static bool IsMountPoint(string path)
    {
        if (!Mac) return false;
        var p = RealPath(path); var dir = Path.GetDirectoryName(p);
        return string.IsNullOrEmpty(dir) || Device(p) != Device(dir);
    }

    /// <summary>
    /// Walks a folder and returns the first place that is on another volume than the folder's own place, null if there is none.
    /// Links are not followed. A folder that can't be listed is passed over: what can't be listed can't be deleted either.
    /// </summary>
    public static string OtherVolumeIn(string path, CancellationToken ct = default)
    {
        if (!Mac) return null;
        if (IsMountPoint(path) || !LStat(path, out var top)) return path;
        if ((top.Mode & S_IFMT) != S_IFDIR) return null;
        var todo = new Stack<string>(); todo.Push(path);
        while (todo.TryPop(out var d))
        {
            ct.ThrowIfCancellationRequested();
            string[] subs; try { subs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var s in subs)
            {
                if (!LStat(s, out var b)) { if (Directory.Exists(s)) return s; continue; }
                if ((b.Mode & S_IFMT) != S_IFDIR) continue;
                if (b.Dev != top.Dev) return s;
                todo.Push(s);
            }
        }
        return null;
    }

    const ushort S_IFMT = 0xF000, S_IFDIR = 0x4000;
    const uint RENAME_EXCL = 4;
    public const int EPERM = 1, EACCES = 13, EEXIST = 17, EXDEV = 18, ENOTSUP = 45;
    [DllImport("libc", SetLastError = true)] static extern int renamex_np([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
    [DllImport("libc", SetLastError = true)] static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    /// <summary>Renames or moves within one volume and never replaces anything. 0 on success, otherwise the error number (EXDEV: another volume).</summary>
    public static int Rename(string from, string to)
    {
        if (renamex_np(from, to, RENAME_EXCL) == 0) return 0;
        int err = Marshal.GetLastPInvokeError();
        if (err != ENOTSUP) return err;
        // memory sticks and some servers can't promise "never replace": look first, then rename
        if (Files.Exists(to)) return EEXIST;
        return rename(from, to) == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    [DllImport("libc")] static extern uint getuid();
    /// <summary>The user's number: every disk keeps a separate Trash for each user under it.</summary>
    public static uint UserId => Mac ? getuid() : 501;

    /// <summary>Volume + file number (tells two names of one file apart from two files) and the creation time.</summary>
    public static bool FileId(SafeFileHandle h, out (uint vol, ulong id, DateTime created) info)
    {
        info = default;
        if (!Mac) return false;
        StatBuf b = default;
        int fd = (int)h.DangerousGetHandle();
        if ((Arm ? fstatArm(fd, &b) : fstatX64(fd, &b)) != 0) return false;
        info = ((uint)b.Dev, b.Ino, b.BirthSec > 0 ? DateTimeOffset.FromUnixTimeSeconds(b.BirthSec).UtcDateTime : DateTime.MinValue);
        return true;
    }

    /// <summary>Local disks have a Trash; on network volumes deleting is permanent.</summary>
    public static bool HasTrash(string path)
    {
        if (!Mac) return false;
        if (!path.StartsWith("/Volumes/", StringComparison.Ordinal)) return true;
        var name = path.Split('/', 4)[2];
        try { return new DriveInfo("/Volumes/" + name).DriveType != DriveType.Network; } catch { return false; }
    }

    // ---------- Objective-C (Trash, apps, packages) ----------

    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendStr(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendPtr(IntPtr obj, IntPtr sel, IntPtr arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool SendTrash(IntPtr obj, IntPtr sel, IntPtr url, IntPtr resultUrl, IntPtr* error);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool SendBool(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool SendValue(IntPtr obj, IntPtr sel, IntPtr* value, IntPtr key, IntPtr* error);

    static IntPtr Sel(string s) => sel_registerName(s);

    static IntPtr _foundation;
    static IntPtr Foundation()
    {
        if (_foundation == IntPtr.Zero && NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out var h)) _foundation = h;
        return _foundation;
    }

    static IntPtr Str(string s) => SendStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), s);
    static IntPtr Url(string path) => SendPtr(objc_getClass("NSURL"), Sel("fileURLWithPath:"), Str(path));

    /// <summary>One yes/no fact macOS knows about a file; false if it can't tell.</summary>
    static bool Fact(string path, string key)
    {
        if (!Mac || Foundation() == IntPtr.Zero || !NativeLibrary.TryGetExport(Foundation(), key, out var name)) return false;
        var pool = objc_autoreleasePoolPush();
        try
        {
            IntPtr value = IntPtr.Zero;
            return SendValue(Url(path), Sel("getResourceValue:forKey:error:"), &value, *(IntPtr*)name, null) && value != IntPtr.Zero && SendBool(value, Sel("boolValue"));
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    /// <summary>Is this folder shown as a single file in Finder (photo libraries, databases, projects of installed apps)?</summary>
    public static bool IsPackage(string path) => Fact(path, "NSURLIsPackageKey");

    /// <summary>Is this item kept in iCloud Drive (also Desktop and Documents, if the user keeps them there)?</summary>
    public static bool IsInCloud(string path) => Fact(path, "NSURLIsUbiquitousItemKey");

    /// <summary>An app's identifier ("com.maker.app"), null if it has none.</summary>
    public static string BundleId(string app)
    {
        if (!Mac || Foundation() == IntPtr.Zero) return null;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var bundle = SendPtr(objc_getClass("NSBundle"), Sel("bundleWithPath:"), Str(app));
            return Marshal.PtrToStringUTF8(Send(Send(bundle, Sel("bundleIdentifier")), Sel("UTF8String")));
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public static string Trash(string path) => Trash(path, out _);

    /// <summary>Moves one file or folder to the Trash the way Finder does. Null on success, otherwise the system's reason.</summary>
    /// <param name="denied">macOS refused because the item belongs to someone else (often the system account).</param>
    public static string Trash(string path, out bool denied)
    {
        denied = false;
        if (!Mac) return "macOS only";
        var pool = objc_autoreleasePoolPush();
        try
        {
            Foundation();
            var url = Url(path);
            var fm = Send(objc_getClass("NSFileManager"), Sel("defaultManager"));
            IntPtr err = IntPtr.Zero;
            if (SendTrash(fm, Sel("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, &err)) return null;
            denied = err != IntPtr.Zero && (long)Send(err, Sel("code")) is 513 or 257;   // NSFileWriteNoPermissionError, NSFileReadNoPermissionError
            var d = err == IntPtr.Zero ? IntPtr.Zero : Send(Send(err, Sel("localizedDescription")), Sel("UTF8String"));
            return Marshal.PtrToStringUTF8(d) ?? "?";
        }
        finally { objc_autoreleasePoolPop(pool); }
    }
}
