using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;

namespace Tidy;

public static class FileOps
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    const uint FO_MOVE = 1, FO_DELETE = 3;
    const ushort FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_WANTNUKEWARNING = 0x4000;

    static string Multi(IEnumerable<string> paths) => string.Join("\0", paths) + "\0\0";

    /// <summary>Deletes (to the Recycle Bin or permanently). Windows' own progress window is shown.</summary>
    public static bool Delete(Window owner, IEnumerable<string> paths, bool recycle, out bool aborted)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = new WindowInteropHelper(owner).Handle,
            wFunc = FO_DELETE,
            pFrom = Multi(paths),
            fFlags = (ushort)(FOF_NOCONFIRMATION | (recycle ? FOF_ALLOWUNDO | FOF_WANTNUKEWARNING : 0)),
        };
        int r = SHFileOperation(ref op);
        aborted = op.fAnyOperationsAborted;
        return r == 0;
    }

    const ushort FOF_SILENT = 0x4, FOF_NOERRORUI = 0x400;

    /// <summary>
    /// Deletes one file or folder without any Windows progress or error UI; safe to call from a background thread.
    /// Returns 0 on success, otherwise the SHFileOperation error code. <paramref name="owner"/> only parents the
    /// "too big for the Recycle Bin, delete permanently?" question that Windows may still ask when recycling.
    /// </summary>
    public static int DeleteQuiet(string path, bool recycle, IntPtr owner, out bool aborted)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = Multi(new[] { path }),
            fFlags = (ushort)(FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | (recycle ? FOF_ALLOWUNDO | FOF_WANTNUKEWARNING : 0)),
        };
        int r = SHFileOperation(ref op);
        aborted = op.fAnyOperationsAborted;
        return r;
    }

    public static bool Move(Window owner, IEnumerable<string> paths, string destDir, out bool aborted)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = new WindowInteropHelper(owner).Handle,
            wFunc = FO_MOVE,
            pFrom = Multi(paths),
            pTo = destDir + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR,
        };
        int r = SHFileOperation(ref op);
        aborted = op.fAnyOperationsAborted;
        return r == 0;
    }

    public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Dialog.Info(Application.Current.MainWindow, Loc.T("app.open.failed"), ex.Message); }
    }

    public static void ShowInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path) && path.Length <= 3) Process.Start("explorer.exe", "\"" + path + "\"");
            else Process.Start("explorer.exe", "/select,\"" + path + "\"");
        }
        catch { }
    }

    public static void OpenFolder(string path)
    {
        try { Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
    }

    public static void Properties(string path)
    {
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            lpVerb = "properties",
            lpFile = path,
            nShow = 5,
            fMask = 0x0000000C, // SEE_MASK_INVOKEIDLIST
        };
        ShellExecuteEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
        public int nShow; public IntPtr hInstApp; public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
        public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    public static bool IsAdmin
    {
        get { try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; } }
    }

    public static bool RestartAsAdmin(string extraArgs = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = (AppPaths.ArgRestart + " " + extraArgs).Trim() });
            return true;
        }
        catch { return false; }
    }
}
