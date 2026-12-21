using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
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

/// <summary>Small persistent settings (%APPDATA%\Creaps\Tidy\settings.json; the legacy ayarlar.json is migrated).</summary>
public sealed class Settings
{
    public List<string> Recent { get; set; } = new();
    public List<string> Favored { get; set; } = new();
    public bool Cushion { get; set; } = false;
    public double Width { get; set; } = 1400;
    public double Height { get; set; } = 880;
    public bool Maximized { get; set; }
    public bool Tray { get; set; } = true;
    public bool TrayHintShown { get; set; }
    /// <summary>Files below this many KB are not kept one by one (0 = keep them all).</summary>
    public int SmallFileKB { get; set; } = 25;
    /// <summary>Settings file version (used to upgrade old defaults).</summary>
    public int Version { get; set; }   // 0 if missing from the file → Load upgrades old defaults; Save always writes 2
    /// <summary>Hotkey for the small quick-search window: "AltS", "CtrlShiftSpace", "AltQ" or "" (off).</summary>
    public string QuickKey { get; set; } = "AltS";
    /// <summary>Whether to show the colored box map (treemap) in disk analysis (off by default).</summary>
    public bool ShowMap { get; set; }
    /// <summary>Apps pinned beside the quick-search box, in order: "app:&lt;id&gt;" keys or file paths. Null until first use (then the defaults).</summary>
    public List<string> QuickPins { get; set; }
    public static List<string> DefaultQuickPins() => new()
    {
        "app:windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel",   // Settings
        "app:Microsoft.Windows.Explorer",                                                            // File Explorer
        "app:Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",                                         // Calculator
    };

    /// <summary>UI language: "" (follow Windows), "en" or "tr".</summary>
    public string Language { get; set; } = "";
    /// <summary>Show Tidy's own notification cards (deletions finished, rescans finished…).</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>Check GitHub for a new version once a day (installed copies only).</summary>
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    public DateTime LastUpdateCheckUtc { get; set; }
    /// <summary>"Skip this version": no automatic notification for this version.</summary>
    public string SkippedVersion { get; set; } = "";
    /// <summary>True when no settings file existed yet (the very first run); not saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsNew { get; private set; }

    public static string Dir => AppPaths.Data;
    static string FilePath => Path.Combine(Dir, "settings.json");
    /// <summary>Legacy settings file name (Turkish for 'settings') used by Toparla and Tidy before 0.0.1; read once and migrated. Must stay as is.</summary>
    static string LegacyFilePath => Path.Combine(Dir, LegacyNames.SettingsFile);

    public static Settings Load()
    {
        try
        {
            var path = File.Exists(FilePath) ? FilePath : File.Exists(LegacyFilePath) ? LegacyFilePath : null;
            if (path != null)
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new();
                // old version (no Version = 0): the default was 10 KB → new default is 25 KB
                if (s.Version < 2) { if (s.SmallFileKB == 10) s.SmallFileKB = 25; s.Version = 2; }
                return s;
            }
            // no settings file yet: the very first run (a file that couldn't be read is not a first run)
            return new() { IsNew = true };
        }
        catch { }
        return new();
    }

    public void Save()
    {
        Version = 2;
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    public void AddRecent(string q)
    {
        q = q.Trim(); if (q.Length < 2) return;
        Recent.RemoveAll(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, q);
        if (Recent.Count > 10) Recent.RemoveRange(10, Recent.Count - 10);
    }

    public void AddFavored(string path)
    {
        Favored.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        Favored.Insert(0, path);
        if (Favored.Count > 400) Favored.RemoveRange(400, Favored.Count - 400);
    }
}
