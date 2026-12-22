using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tidy;

/// <summary>The few macOS system calls Tidy needs. On any other system (development preview) they answer with safe defaults.</summary>
public static unsafe class MacNative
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

    // ---------- Objective-C (Trash) ----------

    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendStr(IntPtr obj, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendPtr(IntPtr obj, IntPtr sel, IntPtr arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] static extern bool SendTrash(IntPtr obj, IntPtr sel, IntPtr url, IntPtr resultUrl, IntPtr* error);

    static IntPtr Sel(string s) => sel_registerName(s);

    /// <summary>Moves one file or folder to the Trash the way Finder does. Null on success, otherwise the system's reason.</summary>
    public static string Trash(string path)
    {
        if (!Mac) return "macOS only";
        var pool = objc_autoreleasePoolPush();
        try
        {
            NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
            var str = SendStr(objc_getClass("NSString"), Sel("stringWithUTF8String:"), path);
            var url = SendPtr(objc_getClass("NSURL"), Sel("fileURLWithPath:"), str);
            var fm = Send(objc_getClass("NSFileManager"), Sel("defaultManager"));
            IntPtr err = IntPtr.Zero;
            if (SendTrash(fm, Sel("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, &err)) return null;
            var d = err == IntPtr.Zero ? IntPtr.Zero : Send(Send(err, Sel("localizedDescription")), Sel("UTF8String"));
            return Marshal.PtrToStringUTF8(d) ?? "?";
        }
        finally { objc_autoreleasePoolPop(pool); }
    }
}
