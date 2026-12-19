using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Tidy.Care;

// =====================================================================
// Engine of the "Programs" tool.
// - Reads installed programs from the registry's Uninstall keys (64/32-bit + current user),
//   filters out update/patch/system-component entries, and de-duplicates identical name+version.
// - Takes the size from the REAL folder size in the disk map; if no folder is found, uses the
//   estimate the program reports itself ("approximate").
// - ALWAYS leaves the uninstall to the program's own uninstaller (no silent uninstall).
// - After uninstalling, it only SHOWS the folders left behind; if the user ticks them, they are moved
//   to the Recycle Bin. No folder that another program uses, that is protected, that is in a game
//   library, or that is a generic root ever becomes a candidate.
// For testing, all roots and registry keys can be supplied from outside (SelfTest points them at a sandbox).
// =====================================================================

/// <summary>An Uninstall key that programs are read from.</summary>
public sealed class UninstallSource
{
    public RegistryHive Hive;
    public RegistryView View;
    public string Path;     // e.g. SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall
    public string Label;    // "64 bit", "32 bit", "User"

    public UninstallSource(RegistryHive hive, RegistryView view, string path, string label) { Hive = hive; View = view; Path = path; Label = label; }

    public RegistryKey Open(bool write = false)
    {
        try
        {
            var root = RegistryKey.OpenBaseKey(Hive, View);
            var k = root.OpenSubKey(Path, write);
            if (k == null) root.Dispose();
            return k;
        }
        catch { return null; }
    }
}

/// <summary>An installed program (a single uninstall entry in the registry).</summary>
public sealed class ProgramEntry
{
    public UninstallSource Source;
    public string SubKey;                 // key name under Uninstall ({GUID} for MSI)
    public string Name = "";
    public string Publisher = "";
    public string Version = "";
    public string InstallLocation = "";   // environment variables expanded, no quotes
    public string DisplayIcon = "";       // path with an index suffix like ",0" stripped
    public string UninstallString = "";
    public bool HasQuietUninstall;        // informational only; NEVER used
    public bool WindowsInstaller;
    public bool NoRemove;
    public DateTime InstallDate;          // MinValue = unknown
    public long EstimatedBytes;           // as reported by the program itself (EstimatedSize KB × 1024)

    // ---- size resolution ----
    public string SizeFolder;             // folder the size was measured from (null = none)
    public long Size;                     // displayed size
    public bool SizeIsReal;               // true: folder was measured; false: estimate ("approximate")
    public bool SizePending;              // measurement in progress
    public bool FilesMissing;             // install folder and uninstaller are gone from disk (only the registry entry remains)
    public int SharedWith;                // number of other programs using the same folder
    public string FolderFrom;             // where the folder was found from: "il" (InstallLocation), "icon", "uninst"

    public string KeyText => Source == null ? SubKey : $"{(Source.Hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM")}\\{Source.Path}\\{SubKey}";

    /// <summary>File to use for the icon (DisplayIcon or the uninstaller itself).</summary>
    public string IconFile
    {
        get
        {
            if (!string.IsNullOrEmpty(DisplayIcon) && File.Exists(DisplayIcon)) return DisplayIcon;
            var cmd = UninstallEngine.BuildUninstallCommand(this);
            if (cmd != null && !cmd.IsMsi && File.Exists(cmd.File)) return cmd.File;
            return null;
        }
    }

    public override string ToString() => Name + (Version.Length > 0 ? " " + Version : "");
}

/// <summary>Uninstall command to run.</summary>
public sealed class UninstallCommand
{
    public string File = "";
    public string Args = "";
    public bool IsMsi;
    public string Display => (File.Contains(' ') ? "\"" + File + "\"" : File) + (Args.Length > 0 ? " " + Args : "");
    public override string ToString() => Display;
}

/// <summary>A Microsoft Store app.</summary>
public sealed class StoreApp
{
    public string Name = "";              // package name (Microsoft.WindowsCalculator)
    public string DisplayName = "";       // human-readable name
    public string Publisher = "";
    public string FullName = "";          // PackageFullName
    public string Version = "";
    public string InstallLocation = "";
    public string Logo;                   // icon file (if any)
    public long Size = -1;                // -1 = could not be measured
    public DateTime Date;                 // day this version was installed (creation time of the package folder)
    /// <summary>Package whose removal would harm Windows / other apps: the reason (null = removable).</summary>
    public string Locked;
    /// <summary>Removable, but with a note the user should know first (e.g. a driver's settings app).</summary>
    public string Caution;
}

/// <summary>A folder that may have been left behind after uninstalling.</summary>
public sealed class Leftover
{
    public string Path = "";
    public string Reason = "";            // "Install folder", "Settings and data"…
    public long Size;
    public int Files;
    public int PersonalCount;             // number of files / game saves inside that look personal
    public string PersonalSample;         // sample file name
    public bool NeedsAdmin;               // under Program Files / ProgramData
    public bool Checked;                  // ticked by the user? (default: no)
    public bool Outside;                  // outside the known program/settings roots (should be looked into first)
}

/// <summary>Folder roots: taken from the real system by default; from a sandbox in tests.</summary>
public sealed class UninstallEnv
{
    /// <summary>Roots that contain "one folder per program" (Program Files, AppData…).</summary>
    public List<string> ProgramRoots = new();
    /// <summary>Generic roots that are themselves never counted as "a program's folder" or as a leftover.</summary>
    public List<string> GenericRoots = new();
    /// <summary>Roots searched for an exact name match during the leftover scan.</summary>
    public List<string> LeftoverBases = new();
    /// <summary>Roots that require administrator rights (for the warning when removing leftovers).</summary>
    public List<string> AdminRoots = new();
    /// <summary>Paths containing these fragments are installer caches (not counted as program folders).</summary>
    public List<string> CacheMarkers = new() { "\\Package Cache\\", "\\Installer\\", "\\Downloaded Installations\\", "\\Temp\\" };
    public Func<string, bool> IsGameLibrary = GameLibraries.Contains;
    public Func<string, bool> MustNotDelete = Protected.MustNotDelete;
    /// <summary>Leftover candidates may only be on a local fixed disk (network / removable drives have no Recycle Bin).</summary>
    public bool RequireFixedDrive = true;

    static string N(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return null; }
    }

    public static UninstallEnv Default()
    {
        var e = new UninstallEnv();
        string F(Environment.SpecialFolder f) { try { return N(Environment.GetFolderPath(f)); } catch { return null; } }
        string V(string name) => N(Environment.GetEnvironmentVariable(name));
        var pf = F(Environment.SpecialFolder.ProgramFiles);
        var pf86 = F(Environment.SpecialFolder.ProgramFilesX86);
        var pfw = V("ProgramW6432");
        var pd = F(Environment.SpecialFolder.CommonApplicationData);
        var roam = F(Environment.SpecialFolder.ApplicationData);
        var local = F(Environment.SpecialFolder.LocalApplicationData);
        var profile = F(Environment.SpecialFolder.UserProfile);
        var localPrograms = local == null ? null : N(Path.Combine(local, "Programs"));
        var localLow = profile == null ? null : N(Path.Combine(profile, "AppData", "LocalLow"));
        var win = F(Environment.SpecialFolder.Windows);

        foreach (var r in new[] { pf, pf86, pfw, pd, roam, local, localPrograms, localLow }) Add(e.ProgramRoots, r);
        foreach (var r in new[] { pf, pf86, pfw, pd, roam, local, localPrograms }) Add(e.LeftoverBases, r);
        foreach (var r in new[] { pf, pf86, pfw, pd }) Add(e.AdminRoots, r);

        // Program Files folders on other drives (like D:\Program Files)
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                foreach (var n in new[] { "Program Files", "Program Files (x86)" })
                {
                    var p = N(Path.Combine(d.Name, n));
                    if (p == null || !Directory.Exists(p)) continue;
                    Add(e.ProgramRoots, p); Add(e.LeftoverBases, p); Add(e.AdminRoots, p); Add(e.GenericRoots, p);
                    Add(e.GenericRoots, N(Path.Combine(p, "Common Files")));
                }
            }
        }
        catch { }

        // generic roots: never counted as belonging to a program themselves
        foreach (var r in new[]
        {
            pf, pf86, pfw, pd, roam, local, localPrograms, localLow, win, profile,
            F(Environment.SpecialFolder.System), F(Environment.SpecialFolder.SystemX86),
            F(Environment.SpecialFolder.CommonProgramFiles), F(Environment.SpecialFolder.CommonProgramFilesX86), V("CommonProgramW6432"),
            profile == null ? null : N(Path.Combine(profile, "AppData")),
            profile == null ? null : N(Path.GetDirectoryName(profile)),
            pd == null ? null : N(Path.Combine(pd, "Microsoft")),
            pd == null ? null : N(Path.Combine(pd, "Package Cache")),
            roam == null ? null : N(Path.Combine(roam, "Microsoft")),
            local == null ? null : N(Path.Combine(local, "Microsoft")),
            local == null ? null : N(Path.Combine(local, "Packages")),
            local == null ? null : N(Path.Combine(local, "Temp")),
            pf == null ? null : N(Path.Combine(pf, "WindowsApps")),
            pf == null ? null : N(Path.Combine(pf, "Microsoft")),
            pf86 == null ? null : N(Path.Combine(pf86, "Microsoft")),
            pf == null ? null : N(Path.Combine(pf, "Windows Kits")),
            pf86 == null ? null : N(Path.Combine(pf86, "Windows Kits")),
            pf == null ? null : N(Path.Combine(pf, "dotnet")),
            pf86 == null ? null : N(Path.Combine(pf86, "dotnet")),
            N(Path.GetTempPath()),
        }) Add(e.GenericRoots, r);
        return e;
    }

    static void Add(List<string> list, string p)
    {
        if (p != null && !list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p);
    }

    public static bool Same(string a, string b) => string.Equals(a?.TrimEnd('\\'), b?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Is the path <paramref name="dir"/> itself or inside it?</summary>
    public static bool InOrSame(string path, string dir) =>
        path != null && dir != null && (Same(path, dir) || path.TrimEnd('\\').StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Is it generic: a drive root, one of the generic roots, or a parent folder that CONTAINS a generic root.</summary>
    public bool IsGeneric(string path)
    {
        var p = N(path);
        if (p == null || p.Length <= 3) return true;
        foreach (var g in GenericRoots)
            if (Same(p, g) || InOrSame(g, p)) return true;
        return false;
    }

    /// <summary>Is it inside (but not equal to) one of the program roots?</summary>
    public bool UnderProgramRoot(string path)
    {
        var p = N(path);
        if (p == null) return false;
        foreach (var r in ProgramRoots) if (SafeDelete.IsInside(p, r)) return true;
        return false;
    }

    public bool NeedsAdmin(string path) => AdminRoots.Any(r => InOrSame(path, r));
}

public static partial class UninstallEngine
{
    public const string Module = "Programs";

    static UninstallEngine()
    {
        // This tool has no undo type: uninstalling is the program's own job, and leftovers are restored from the Recycle Bin.
    }

    public const string StdPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public static List<UninstallSource> DefaultSources() => new()
    {
        new(RegistryHive.LocalMachine, RegistryView.Registry64, StdPath, "64 bit"),
        new(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "32 bit"),
        new(RegistryHive.CurrentUser, RegistryView.Default, StdPath, Loc.T("uninst.eng.src.user")),
    };

    // -----------------------------------------------------------------
    // Reading from the registry
    // -----------------------------------------------------------------

    static readonly Regex KbRx = new(@"\bKB\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex UpdateNameRx = new(@"^\s*((Security\s+)?Update|Hotfix|Service\s+Pack\s+\d+)\s+for\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Should this entry be hidden from the list? Returns the reason if so, otherwise null.</summary>
    public static string SkipReason(string name, int systemComponent, string parentKeyName, string releaseType)
    {
        if (string.IsNullOrWhiteSpace(name)) return "no name";
        if (systemComponent == 1) return "system component";
        if (!string.IsNullOrWhiteSpace(parentKeyName)) return "part of another program";
        var rt = releaseType?.Trim() ?? "";
        if (rt.Equals("Update", StringComparison.OrdinalIgnoreCase) || rt.Equals("Hotfix", StringComparison.OrdinalIgnoreCase) || rt.Equals("Security Update", StringComparison.OrdinalIgnoreCase))
            return "update";
        if (UpdateNameRx.IsMatch(name) || KbRx.IsMatch(name)) return "update name";
        return null;
    }

    static string Str(RegistryKey k, string name)
    {
        try { return (k.GetValue(name) as string ?? k.GetValue(name)?.ToString() ?? "").Trim(); } catch { return ""; }
    }

    static int Int(RegistryKey k, string name)
    {
        try
        {
            var v = k.GetValue(name);
            return v switch { int i => i, long l => (int)l, string s when int.TryParse(s, out var x) => x, _ => 0 };
        }
        catch { return 0; }
    }

    /// <summary>Cleans a path value: quotes, environment variables, ",0" icon index, trailing backslash.</summary>
    public static string CleanPath(string v, bool stripIconIndex)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        v = v.Trim();
        if (stripIconIndex)
        {
            // "C:\x\app.exe",0  or  C:\x\app.exe,-101
            var m = Regex.Match(v, @"^(.*?)\s*,\s*-?\d+\s*$");
            if (m.Success) v = m.Groups[1].Value.Trim();
        }
        v = v.Trim().Trim('"').Trim();
        try { v = Environment.ExpandEnvironmentVariables(v); } catch { }
        if (v.Length > 3) v = v.TrimEnd('\\', '/');
        return v.Replace('/', '\\');
    }

    static DateTime ParseDate(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return DateTime.MinValue;
        s = s.Trim();
        if (DateTime.TryParseExact(s, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) return d;
        if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d) && d.Year > 1990 && d <= DateTime.Now.AddDays(2)) return d;
        return DateTime.MinValue;
    }

    /// <summary>Reads, filters and de-duplicates the programs in the given sources. <paramref name="skipped"/> collects the filtered ones (name, reason).</summary>
    public static List<ProgramEntry> ReadPrograms(IEnumerable<UninstallSource> sources, List<(string name, string reason)> skipped = null)
    {
        var list = new List<ProgramEntry>();
        foreach (var src in sources)
        {
            using var root = src.Open();
            if (root == null) continue;
            string[] subs;
            try { subs = root.GetSubKeyNames(); } catch { continue; }
            foreach (var sub in subs)
            {
                try
                {
                    using var k = root.OpenSubKey(sub);
                    if (k == null) continue;
                    var name = Str(k, "DisplayName");
                    var why = SkipReason(name, Int(k, "SystemComponent"), Str(k, "ParentKeyName"), Str(k, "ReleaseType"));
                    if (why != null) { skipped?.Add((name.Length > 0 ? name : sub, why)); continue; }
                    var e = new ProgramEntry
                    {
                        Source = src,
                        SubKey = sub,
                        Name = name,
                        Publisher = Str(k, "Publisher"),
                        Version = Str(k, "DisplayVersion"),
                        InstallLocation = CleanPath(Str(k, "InstallLocation"), false),
                        DisplayIcon = CleanPath(Str(k, "DisplayIcon"), true),
                        UninstallString = Str(k, "UninstallString"),
                        HasQuietUninstall = Str(k, "QuietUninstallString").Length > 0,
                        WindowsInstaller = Int(k, "WindowsInstaller") == 1,
                        NoRemove = Int(k, "NoRemove") == 1,
                        InstallDate = ParseDate(Str(k, "InstallDate")),
                    };
                    long kb = Int(k, "EstimatedSize");
                    if (kb < 0) kb = (uint)kb;
                    e.EstimatedBytes = kb * 1024L;
                    if (e.InstallDate == DateTime.MinValue) e.InstallDate = KeyTime(k);
                    list.Add(e);
                }
                catch { }
            }
        }
        return Dedup(list, skipped);
    }

    /// <summary>Keeps a single entry when the same name + version is registered more than once in different views (64/32-bit, user).</summary>
    public static List<ProgramEntry> Dedup(List<ProgramEntry> list, List<(string name, string reason)> skipped = null)
    {
        var map = new Dictionary<string, ProgramEntry>(StringComparer.OrdinalIgnoreCase);
        var order = new List<ProgramEntry>();
        foreach (var e in list)
        {
            var key = e.Name.Trim() + "\u0001" + e.Version.Trim();
            if (map.TryGetValue(key, out var first))
            {
                // fill in missing details; the first entry is kept
                if (first.InstallLocation.Length == 0 && e.InstallLocation.Length > 0) first.InstallLocation = e.InstallLocation;
                if (first.DisplayIcon.Length == 0 && e.DisplayIcon.Length > 0) first.DisplayIcon = e.DisplayIcon;
                if (first.Publisher.Length == 0) first.Publisher = e.Publisher;
                if (first.EstimatedBytes == 0) first.EstimatedBytes = e.EstimatedBytes;
                if (first.UninstallString.Length == 0 && e.UninstallString.Length > 0) { first.UninstallString = e.UninstallString; first.Source = e.Source; first.SubKey = e.SubKey; }
                skipped?.Add((e.Name, "duplicate"));
                continue;
            }
            map[key] = e;
            order.Add(e);
        }
        return order;
    }

    /// <summary>
    /// ALL entries in the sources, for the "is another program using it?" check: including the ones not shown in the list
    /// (system components, parts of another program, updates, nameless entries) — their folders are protected too.
    /// No de-duplication is done.
    /// </summary>
    public static List<ProgramEntry> ReadReferenceEntries(IEnumerable<UninstallSource> sources)
    {
        var list = new List<ProgramEntry>();
        foreach (var src in sources)
        {
            using var root = src.Open();
            if (root == null) continue;
            string[] subs;
            try { subs = root.GetSubKeyNames(); } catch { continue; }
            foreach (var sub in subs)
            {
                try
                {
                    using var k = root.OpenSubKey(sub);
                    if (k == null) continue;
                    var name = Str(k, "DisplayName");
                    list.Add(new ProgramEntry
                    {
                        Source = src,
                        SubKey = sub,
                        Name = name.Length > 0 ? name : sub,
                        Publisher = Str(k, "Publisher"),
                        Version = Str(k, "DisplayVersion"),
                        InstallLocation = CleanPath(Str(k, "InstallLocation"), false),
                        DisplayIcon = CleanPath(Str(k, "DisplayIcon"), true),
                        UninstallString = Str(k, "UninstallString"),
                        WindowsInstaller = Int(k, "WindowsInstaller") == 1,
                        NoRemove = Int(k, "NoRemove") == 1,
                    });
                }
                catch { }
            }
        }
        return list;
    }

    /// <summary>Current "still installed" list for the leftover check: all entries (hidden ones included), with folders resolved.</summary>
    public static List<ProgramEntry> ReadStillInstalled(IEnumerable<UninstallSource> sources, UninstallEnv env)
    {
        var list = ReadReferenceEntries(sources);
        foreach (var p in list)
        {
            try { p.SizeFolder = ResolveFolder(p, env); } catch { p.SizeFolder = null; }
        }
        return list;
    }

    /// <summary>Does the entry still exist (has the uninstaller finished)?</summary>
    public static bool EntryExists(ProgramEntry e)
    {
        using var root = e.Source?.Open();
        if (root == null) return false;
        try
        {
            using var k = root.OpenSubKey(e.SubKey);
            return k != null && Str(k, "DisplayName").Length > 0;
        }
        catch { return false; }
    }

    // ---- the key's last write time (approximate date when there is no install date) ----
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegQueryInfoKey(SafeRegistryHandle hKey, IntPtr cls, IntPtr clsLen, IntPtr reserved, IntPtr subKeys, IntPtr maxSubKeyLen,
        IntPtr maxClassLen, IntPtr values, IntPtr maxValueNameLen, IntPtr maxValueLen, IntPtr securityDescriptor, out long lastWriteTime);

    static DateTime KeyTime(RegistryKey k)
    {
        try
        {
            if (RegQueryInfoKey(k.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long ft) == 0 && ft > 0)
                return DateTime.FromFileTime(ft).Date;
        }
        catch { }
        return DateTime.MinValue;
    }

    // -----------------------------------------------------------------
    // Uninstall command
    // -----------------------------------------------------------------

    static readonly Regex GuidRx = new(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");

    /// <summary>Splits a command line into (file, arguments). Environment variables are expanded.</summary>
    public static (string file, string args) SplitCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return (null, null);
        try { cmd = Environment.ExpandEnvironmentVariables(cmd.Trim()); } catch { cmd = cmd.Trim(); }
        if (cmd.StartsWith('"'))
        {
            int e = cmd.IndexOf('"', 1);
            if (e < 0) return (cmd.Trim('"'), "");
            return (cmd.Substring(1, e - 1), cmd[(e + 1)..].Trim());
        }
        // unquoted: try paths with spaces from longest to shortest
        var parts = cmd.Split(' ');
        for (int i = parts.Length; i >= 1; i--)
        {
            var cand = string.Join(' ', parts, 0, i);
            if (File.Exists(cand)) return (cand, string.Join(' ', parts, i, parts.Length - i).Trim());
        }
        // file does not exist: split after ".exe"
        var m = Regex.Match(cmd, @"^(.+?\.exe)(\s|$)", RegexOptions.IgnoreCase);
        if (m.Success) return (m.Groups[1].Value, cmd[m.Groups[1].Length..].Trim());
        return (parts[0], string.Join(' ', parts, 1, parts.Length - 1).Trim());
    }

    /// <summary>
    /// Command that runs the program's OWN uninstaller (QuietUninstallString is never used).
    /// MsiExec /I{GUID} (repair/modify) → /X{GUID} (uninstall). Null if there is no uninstaller.
    /// </summary>
    public static UninstallCommand BuildUninstallCommand(ProgramEntry e)
    {
        if (e == null || e.NoRemove) return null;
        var us = e.UninstallString ?? "";
        if (us.Length > 0)
        {
            var (file, args) = SplitCommand(us);
            if (string.IsNullOrEmpty(file)) return null;
            var fn = Path.GetFileName(file.Trim());
            if (fn.Equals("msiexec", StringComparison.OrdinalIgnoreCase) || fn.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            {
                var g = GuidRx.Match(args ?? "");
                if (!g.Success) g = GuidRx.Match(e.SubKey ?? "");
                if (!g.Success) return null;
                return new UninstallCommand { File = "msiexec.exe", Args = "/X" + g.Value.ToUpperInvariant(), IsMsi = true };
            }
            return new UninstallCommand { File = file, Args = args ?? "" };
        }
        // no UninstallString but an MSI entry: the key name is the product code
        if (e.WindowsInstaller && GuidRx.IsMatch(e.SubKey ?? "") && GuidRx.Match(e.SubKey).Value.Length == e.SubKey.Length)
            return new UninstallCommand { File = "msiexec.exe", Args = "/X" + e.SubKey.ToUpperInvariant(), IsMsi = true };
        return null;
    }

    /// <summary>Is the command a URL (like steam://uninstall/…)? Such commands are handed to a launcher; no process to track is returned.</summary>
    public static bool IsUrlCommand(UninstallCommand c) =>
        c != null && !c.IsMsi && Regex.IsMatch(c.File ?? "", @"^[A-Za-z][A-Za-z0-9+.\-]{1,}://");

    /// <summary>
    /// Starts the uninstaller through Windows (Windows handles UAC). True if it started; <paramref name="proc"/> is the process to track
    /// (may be null for URL-style commands — steam://… — in which case only the registry entry is watched). If it did not start, the reason is in <paramref name="error"/>.
    /// </summary>
    public static bool StartUninstaller(UninstallCommand cmd, out Process proc, out string error)
    {
        error = null; proc = null;
        try
        {
            var psi = new ProcessStartInfo(cmd.File, cmd.Args) { UseShellExecute = true };
            if (!IsUrlCommand(cmd))
                try { var d = Path.GetDirectoryName(cmd.File); if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) psi.WorkingDirectory = d; } catch { }
            proc = Process.Start(psi);
            if (proc != null || IsUrlCommand(cmd)) return true;   // URL: the launcher (Steam…) opens its own window
            error = Loc.T("uninst.eng.err.notstarted");
            return false;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = Loc.T("uninst.eng.err.denied");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3)
        {
            error = Loc.T("uninst.eng.err.notfound");
        }
        catch (Exception ex) { error = ex.Message; }
        proc = null;
        return false;
    }

    public enum WaitResult { Gone, StillThere, Cancelled }

    /// <summary>
    /// Waits for the uninstaller to exit, then checks whether the registry entry was removed. Some uninstallers (e.g. NSIS) relaunch
    /// themselves from a temporary copy and exit immediately, so the entry is watched for a while longer after exit (<paramref name="graceMs"/>);
    /// during that time the user can finish the steps in the uninstaller's window. Never throws.
    /// </summary>
    public static async Task<WaitResult> WaitForUninstallAsync(Process p, ProgramEntry e, CancellationToken ct, int graceMs = 600000, Action<string> progress = null)
    {
        try
        {
            if (p != null)
            {
                while (true)
                {
                    bool exited;
                    try { exited = p.HasExited; }
                    catch (Exception) { break; }   // process handle cannot be read: watch only the registry entry
                    if (exited) break;
                    await Task.Delay(1000, ct);
                }
                progress?.Invoke(Loc.T("uninst.eng.wait.closed"));
            }
            else progress?.Invoke(Loc.T("uninst.eng.wait.url"));
            var until = DateTime.UtcNow.AddMilliseconds(graceMs);
            while (true)
            {
                if (!EntryExists(e)) return WaitResult.Gone;
                if (DateTime.UtcNow > until) return WaitResult.StillThere;
                await Task.Delay(1500, ct);
            }
        }
        catch (OperationCanceledException) { return WaitResult.Cancelled; }
        catch (Exception) { return EntryExists(e) ? WaitResult.StillThere : WaitResult.Gone; }
    }

    // -----------------------------------------------------------------
    // Size
    // -----------------------------------------------------------------

    // if the exe's folder is one of these, the parent folder is the program's real folder
    static readonly HashSet<string> InnerDirNames = new(StringComparer.OrdinalIgnoreCase)
    { "bin", "bin32", "bin64", "x64", "x86", "win64", "win32", "uninstall", "uninst", "_uninst", "uninstaller", "application", "app", "program", "current", "resources" };
    static readonly Regex VersionDirRx = new(@"^(app-)?\d+(\.\d+)+$", RegexOptions.IgnoreCase);

    /// <summary>
    /// The program's folder: InstallLocation (unless it is a generic root); otherwise the folder of the DisplayIcon / uninstaller exe —
    /// only if it is a program-specific folder under Program Files / AppData / ProgramData. Null if not found.
    /// </summary>
    public static string ResolveFolder(ProgramEntry e, UninstallEnv env)
    {
        if (e.InstallLocation.Length > 0)
        {
            var il = Full(e.InstallLocation);
            if (il != null && !env.IsGeneric(il) && !IsInstallerCache(il, env) && Directory.Exists(il)) { e.FolderFrom = "il"; return il; }
        }
        // DisplayIcon is a folder hint only if it is a program file (.exe); an .ico/.dll may live elsewhere (e.g. in a launcher's icon cache)
        var icon = e.DisplayIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e.DisplayIcon : null;
        // if the uninstaller is invoked with a URL (steam://uninstall/…), the exe is a launcher, not the program's folder
        var cmd = BuildUninstallCommand(e);
        var un = cmd == null || cmd.IsMsi || cmd.Args.Contains("://") ? null : cmd.File;
        var di = FolderFromExe(icon, env);
        var du = FolderFromExe(un, env);
        if (di != null && du != null && UninstallEnv.InOrSame(di, du) && !UninstallEnv.Same(di, du)) { e.FolderFrom = "uninst"; return du; }  // nested: take the outer one
        if (di != null) { e.FolderFrom = "icon"; return di; }
        if (du != null) { e.FolderFrom = "uninst"; return du; }
        e.FolderFrom = null;
        return null;
    }

    /// <summary>Can the uninstaller be run? (MSI and URL-style commands always; for a file path the file must exist.)</summary>
    public static bool UninstallerAvailable(UninstallCommand c)
    {
        if (c == null) return false;
        if (c.IsMsi) return true;
        try { if (!Path.IsPathFullyQualified(c.File)) return true; } catch { return true; }   // like steam://…, rundll32
        return File.Exists(c.File);
    }

    /// <summary>Were the program files deleted, leaving only the registry entry? (no install folder, no icon file and no uninstaller file)</summary>
    public static bool LooksMissing(ProgramEntry e, UninstallEnv env)
    {
        if (e.InstallLocation.Length == 0) return false;
        var il = Full(e.InstallLocation);
        if (il == null || env.IsGeneric(il) || Directory.Exists(il)) return false;
        if (e.DisplayIcon.Length > 0 && File.Exists(e.DisplayIcon)) return false;
        var c = BuildUninstallCommand(e);
        if (c != null && !c.IsMsi && UninstallerAvailable(c)) return false;
        return true;
    }

    /// <summary>
    /// Quickly resolves the size of a single program: folder + disk map tree. If it is not in the tree and <paramref name="willMeasure"/> is set,
    /// SizePending is set (measured later with MeasureFolder); otherwise the estimate is used.
    /// </summary>
    public static void ResolveQuick(ProgramEntry e, IReadOnlyList<Node> roots, UninstallEnv env, bool willMeasure)
    {
        e.SizePending = false;
        e.FilesMissing = LooksMissing(e, env);
        e.SizeFolder = e.FilesMissing ? null : ResolveFolder(e, env);
        if (e.FilesMissing) { e.Size = 0; e.SizeIsReal = false; return; }
        var n = e.SizeFolder == null ? null : FindInTree(roots, e.SizeFolder);
        if (n != null) { e.Size = n.Size; e.SizeIsReal = true; }
        else if (e.SizeFolder != null && willMeasure) { e.Size = e.EstimatedBytes; e.SizeIsReal = false; e.SizePending = true; }
        else { e.Size = e.EstimatedBytes; e.SizeIsReal = false; }
    }

    /// <summary>Marks programs that share the same folder (e.g. Word, Excel, PowerPoint → Microsoft Office).</summary>
    public static void MarkShared(IEnumerable<ProgramEntry> list)
    {
        var all = list.ToList();
        // A program whose folder was found only from its uninstaller exe does not claim that folder if it is another program's OWN folder
        // (e.g. if a game's uninstaller is "Steam\steam.exe", the folder belongs to Steam, not to the game).
        foreach (var g in all.Where(e => e.SizeFolder != null).GroupBy(e => e.SizeFolder, StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (g.Count() < 2 || !g.Any(e => e.FolderFrom != "uninst")) continue;
            foreach (var e in g.Where(e => e.FolderFrom == "uninst").ToList())
            {
                e.SizeFolder = null; e.FolderFrom = null; e.SizePending = false;
                e.Size = e.EstimatedBytes; e.SizeIsReal = false;
            }
        }
        foreach (var e in all) e.SharedWith = 0;
        foreach (var g in all.Where(e => e.SizeFolder != null).GroupBy(e => e.SizeFolder, StringComparer.OrdinalIgnoreCase))
        {
            int n = g.Count();
            foreach (var e in g) e.SharedWith = n - 1;
        }
    }

    static bool IsInstallerCache(string p, UninstallEnv env) => env.CacheMarkers.Any(m => p.Contains(m, StringComparison.OrdinalIgnoreCase));

    static string FolderFromExe(string exe, UninstallEnv env)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var f = Full(exe);
        if (f == null || IsInstallerCache(f, env)) return null;
        string d;
        try { d = Path.GetDirectoryName(f); } catch { return null; }
        if (d == null) return null;
        for (int i = 0; i < 2; i++)
        {
            var name = Path.GetFileName(d);
            if (!(InnerDirNames.Contains(name) || VersionDirRx.IsMatch(name))) break;
            var up = Path.GetDirectoryName(d);
            if (up == null || env.IsGeneric(up)) break;
            d = up;
        }
        if (env.IsGeneric(d) || !env.UnderProgramRoot(d) || !Directory.Exists(d)) return null;
        return d.TrimEnd('\\');
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetLongPathName(string shortPath, StringBuilder longPath, int bufferLength);

    /// <summary>Full path; 8.3 short names (PROGRA~1) are expanded to their long names, and the trailing backslash is removed.</summary>
    static string Full(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        string f;
        try { f = Path.GetFullPath(p.Trim().Trim('"')); } catch { return null; }
        if (f.Contains('~'))
        {
            try
            {
                var sb = new StringBuilder(1024);
                int n = GetLongPathName(f, sb, sb.Capacity);
                if (n > 0 && n < sb.Capacity) f = sb.ToString();
                else
                {
                    // if the file no longer exists: expand the deepest existing parent folder and append the rest
                    var dir = Path.GetDirectoryName(f); var rest = Path.GetFileName(f);
                    while (dir != null && !Directory.Exists(dir)) { rest = Path.Combine(Path.GetFileName(dir), rest); dir = Path.GetDirectoryName(dir); }
                    if (dir != null && GetLongPathName(dir, sb.Clear(), sb.Capacity) is int m && m > 0 && m < sb.Capacity) f = Path.Combine(sb.ToString(), rest);
                }
            }
            catch { }
        }
        return f.Length > 3 ? f.TrimEnd('\\') : f;
    }

    /// <summary>Is any folder between the path and the drive root (the path itself included) a link (junction/symlink)?</summary>
    static bool HasReparseOnPath(string p)
    {
        try
        {
            var d = p;
            while (!string.IsNullOrEmpty(d) && d.Length > 3)
            {
                if (Directory.Exists(d) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) return true;
                d = Path.GetDirectoryName(d);
            }
            return false;
        }
        catch { return true; }   // if it cannot be read, err on the safe side: treat it as a link
    }

    /// <summary>Is it on a local fixed disk? (network path / removable disk: no Recycle Bin, deletion is permanent)</summary>
    static bool OnFixedDrive(string p)
    {
        try
        {
            if (p.StartsWith(@"\\")) return false;
            var root = Path.GetPathRoot(p);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch { return false; }
    }

    /// <summary>Finds the folder in the disk map tree (null if not found).</summary>
    public static Node FindInTree(IReadOnlyList<Node> roots, string path)
    {
        if (roots == null || path == null) return null;
        foreach (var r in roots)
        {
            try
            {
                var rp = r.FullPath;
                if (!UninstallEnv.InOrSame(path, rp)) continue;
                var n = Scanner.FindPath(r, path);
                if (n != null && n.IsDir && (n.Flags & NodeFlags.Reparse) == 0) return n;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Measures the folder directly (does not follow link folders). Inaccessible subfolders are skipped.</summary>
    public static (long bytes, int files) MeasureFolder(string dir, CancellationToken ct = default)
    {
        long bytes = 0; int files = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var st = new Stack<string>();
        st.Push(dir);
        while (st.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = st.Pop();
            try
            {
                foreach (var fi in new DirectoryInfo(d).EnumerateFileSystemInfos("*", opts))
                {
                    if ((fi.Attributes & FileAttributes.Directory) != 0)
                    {
                        if ((fi.Attributes & FileAttributes.ReparsePoint) == 0) st.Push(fi.FullName);
                    }
                    else if (fi is FileInfo f) { bytes += f.Length; files++; }
                }
            }
            catch { }
        }
        return (bytes, files);
    }

    /// <summary>
    /// Resolves sizes: first the disk map tree; if not in the tree and <paramref name="measureMissing"/> is set, the folder is measured directly;
    /// if there is no folder, the estimate reported by the program ("approximate").
    /// </summary>
    public static void ResolveSizes(IEnumerable<ProgramEntry> list, IReadOnlyList<Node> roots, UninstallEnv env, bool measureMissing, CancellationToken ct = default, Action<ProgramEntry> changed = null)
    {
        var all = list.ToList();
        var toMeasure = new List<ProgramEntry>();
        foreach (var e in all)
        {
            ct.ThrowIfCancellationRequested();
            ResolveQuick(e, roots, env, measureMissing);
        }
        MarkShared(all);
        foreach (var e in all) { if (e.SizePending) toMeasure.Add(e); changed?.Invoke(e); }
        foreach (var e in toMeasure)
        {
            ct.ThrowIfCancellationRequested();
            var (b, _) = MeasureFolder(e.SizeFolder, ct);
            e.Size = b; e.SizeIsReal = true; e.SizePending = false;
            changed?.Invoke(e);
        }
    }

    /// <summary>Total (nested folders are not counted twice).</summary>
    public static long Total(IEnumerable<ProgramEntry> list)
    {
        var real = list.Where(e => e.SizeIsReal && e.SizeFolder != null).GroupBy(e => e.SizeFolder, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        long sum = 0;
        foreach (var e in real)
            if (!real.Any(o => o != e && SafeDelete.IsInside(e.SizeFolder, o.SizeFolder))) sum += e.Size;
        sum += list.Where(e => !e.SizeIsReal).Sum(e => e.Size);
        return sum;
    }

    // -----------------------------------------------------------------
    // Leftovers
    // -----------------------------------------------------------------

    // "may be personal" files that trigger a warning when found in a leftover folder (excluding png/ico/pdf, which are program resources)
    static readonly HashSet<string> PersonalWarnExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "heic", "heif", "raw", "cr2", "cr3", "nef", "arw", "dng", "mp4", "mov", "mkv", "avi", "m4v",
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "psd", "psb", "blend", "kra", "clip", "kdbx", "sav", "save",
    };
    // folder names users create for saves / screenshots / backups: English below, plus the Turkish ones
    // (matching data in Strings.tr.txt, match.care.uninstall.savedirs). Built at first use.
    static HashSet<string> _saveDirNames;
    static HashSet<string> SaveDirNames => _saveDirNames ??= new(new[] { "saves", "save", "savegames", "savedgames", "saved games", "screenshots", "backups", ".git", ".svn" }
        .Concat(Loc.Turkish("match.care.uninstall.savedirs")), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a folder is used by another (still installed) program: is that program's InstallLocation,
    /// DisplayIcon or uninstaller inside this folder, or is this folder inside that program's install folder?
    /// </summary>
    public static ProgramEntry ReferencedBy(string folder, IEnumerable<ProgramEntry> others, UninstallEnv env = null)
    {
        foreach (var o in others)
        {
            // the uninstaller path counts for NoRemove entries too (BuildUninstallCommand returns null for them)
            string unexe = null;
            try { var (f, _) = SplitCommand(o.UninstallString); if (f != null && Path.IsPathFullyQualified(f)) unexe = f; } catch { }
            foreach (var p in new[] { o.InstallLocation, o.DisplayIcon, unexe, o.SizeFolder })
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                var fp = Full(p);
                if (fp != null && UninstallEnv.InOrSame(fp, folder)) return o;
            }
            if (!string.IsNullOrWhiteSpace(o.InstallLocation))
            {
                var il = Full(o.InstallLocation);
                // (if a generic root is recorded as the "install folder", ignore this direction: all of Program Files does not belong to that program)
                if (il != null && il.Length > 3 && !(env?.IsGeneric(il) ?? false) && SafeDelete.IsInside(folder, il)) return o;
            }
        }
        return null;
    }

    /// <summary>Whether a leftover candidate can still safely be offered right now. An explanation if there is a problem, otherwise null.</summary>
    public static string CheckCandidate(string path, ProgramEntry removed, IEnumerable<ProgramEntry> others, UninstallEnv env) =>
        CheckCandidate(path, removed, others, env, out _);

    /// <summary>CheckCandidate; <paramref name="gone"/>: the folder no longer exists (to tell this case apart without looking at the text).</summary>
    static string CheckCandidate(string path, ProgramEntry removed, IEnumerable<ProgramEntry> others, UninstallEnv env, out bool gone)
    {
        gone = false;
        var p = Full(path);
        if (p == null) return Loc.T("uninst.eng.cand.badpath");
        if (p.StartsWith(@"\\")) return Loc.T("uninst.eng.cand.network");
        if (!Directory.Exists(p)) { gone = true; return Loc.T("uninst.eng.cand.gone"); }
        FileAttributes a;
        try { a = File.GetAttributes(p); } catch { return Loc.T("uninst.eng.cand.noaccess"); }
        if ((a & FileAttributes.Directory) == 0) return Loc.T("uninst.eng.cand.notdir");
        if ((a & FileAttributes.ReparsePoint) != 0) return Loc.T("uninst.eng.cand.link");
        // if one of the parent folders is a link, the real location is elsewhere (e.g. a junction to Documents): don't touch it
        if (HasReparseOnPath(p)) return Loc.T("uninst.eng.cand.vialink");
        if (env.RequireFixedDrive && !OnFixedDrive(p)) return Loc.T("uninst.eng.cand.notfixed");
        if (env.IsGeneric(p)) return Loc.T("uninst.eng.cand.generic");
        if (env.MustNotDelete(p)) return Loc.T("uninst.eng.cand.protected");
        if (env.IsGameLibrary(p)) return Loc.T("uninst.eng.cand.game");
        var r = ReferencedBy(p, others.Where(o => o != removed), env);
        if (r != null) return Loc.F("uninst.eng.cand.usedby", r.Name);
        return null;
    }

    static bool ValidName(string n) =>
        !string.IsNullOrWhiteSpace(n) && n.Trim() == n && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n != "." && n != ".." && !n.EndsWith('.');

    /// <summary>
    /// Finds the folders an uninstalled program left behind (does not delete them). Candidates: the install folder if it still exists, and
    /// folders in the known roots whose name EXACTLY matches the program's name (or Publisher\Name).
    /// </summary>
    public static List<Leftover> FindLeftovers(ProgramEntry removed, IEnumerable<ProgramEntry> stillInstalled, UninstallEnv env, CancellationToken ct = default, List<(string path, string why)> rejected = null)
    {
        var others = stillInstalled.Where(o => o != removed).ToList();
        var found = new List<Leftover>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Try(string path, string reason)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = Full(path);
            if (p == null || !seen.Add(p)) return;
            var why = CheckCandidate(p, removed, others, env, out bool gone);
            if (why != null) { if (!gone) rejected?.Add((p, why)); return; }
            // don't show it separately if it is inside a folder already in the list
            if (found.Any(f => SafeDelete.IsInside(p, f.Path))) return;
            found.RemoveAll(f => SafeDelete.IsInside(f.Path, p));
            found.Add(new Leftover { Path = p, Reason = reason, NeedsAdmin = env.NeedsAdmin(p), Outside = !env.LeftoverBases.Any(b => SafeDelete.IsInside(p, b)) });
        }

        if (removed.InstallLocation.Length > 0)
        {
            var il = Full(removed.InstallLocation);
            bool known = il != null && env.LeftoverBases.Any(b => SafeDelete.IsInside(il, b));
            Try(removed.InstallLocation, known ? Loc.T("uninst.eng.left.install") : Loc.T("uninst.eng.left.install.outside"));
        }
        var names = new List<string>();
        if (ValidName(removed.Name)) names.Add(removed.Name);
        foreach (var b in env.LeftoverBases)
        {
            ct.ThrowIfCancellationRequested();
            var reason = env.NeedsAdmin(b) ? Loc.T("uninst.eng.left.program") : Loc.T("uninst.eng.left.data");
            if (ValidName(removed.Name))
            {
                Try(Path.Combine(b, removed.Name), reason);
                if (ValidName(removed.Publisher)) Try(Path.Combine(b, removed.Publisher, removed.Name), reason);
            }
        }

        foreach (var f in found)
        {
            ct.ThrowIfCancellationRequested();
            Inspect(f, ct);
        }
        return found.OrderByDescending(f => f.Size).ToList();
    }

    /// <summary>Re-validates and re-measures previously found leftovers (e.g. after reopening as administrator).</summary>
    public static List<Leftover> Recheck(IEnumerable<string> paths, ProgramEntry removed, IEnumerable<ProgramEntry> stillInstalled, UninstallEnv env, CancellationToken ct = default)
    {
        var others = stillInstalled.Where(o => o != removed).ToList();
        var list = new List<Leftover>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (CheckCandidate(path, removed, others, env) != null) continue;
            var p = Full(path);
            bool outside = !env.LeftoverBases.Any(b => SafeDelete.IsInside(p, b));
            var l = new Leftover
            {
                Path = p, NeedsAdmin = env.NeedsAdmin(p), Outside = outside,
                Reason = UninstallEnv.Same(p, Full(removed.InstallLocation ?? "")) ? (outside ? Loc.T("uninst.eng.left.install.outside") : Loc.T("uninst.eng.left.install"))
                       : env.NeedsAdmin(p) ? Loc.T("uninst.eng.left.program") : Loc.T("uninst.eng.left.data"),
            };
            Inspect(l, ct);
            list.Add(l);
        }
        return list.OrderByDescending(l => l.Size).ToList();
    }

    /// <summary>Measures a leftover folder and checks whether it contains files / game saves that look personal.</summary>
    static void Inspect(Leftover f, CancellationToken ct)
    {
        long bytes = 0; int files = 0, personal = 0; string sample = null;
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var st = new Stack<string>();
        st.Push(f.Path);
        while (st.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = st.Pop();
            try
            {
                foreach (var fi in new DirectoryInfo(d).EnumerateFileSystemInfos("*", opts))
                {
                    if ((fi.Attributes & FileAttributes.Directory) != 0)
                    {
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (SaveDirNames.Contains(fi.Name)) { personal++; sample ??= fi.Name + "\\"; }
                        st.Push(fi.FullName);
                    }
                    else if (fi is FileInfo fl)
                    {
                        bytes += fl.Length; files++;
                        var ext = fl.Extension.TrimStart('.');
                        // for a folder outside the known roots, use the broad list (png, pdf, txt, zip… also count as personal)
                        if (ext.Length > 0 && (PersonalWarnExts.Contains(ext) || (f.Outside && Protected.PersonalExts.Contains(ext)))) { personal++; sample ??= fl.Name; }
                    }
                }
            }
            catch { }
        }
        f.Size = bytes; f.Files = files; f.PersonalCount = personal; f.PersonalSample = sample;
    }

    /// <summary>
    /// Validates the selected leftovers one last time and moves them to the Recycle Bin (<paramref name="recycler"/>: takes the paths, returns the ones moved).
    /// Every successful move is written to the history. Returns: (moved, skipped with reasons).
    /// </summary>
    public static (List<string> moved, List<(string path, string why)> skipped) RemoveLeftovers(
        ProgramEntry removed, IEnumerable<Leftover> items, IEnumerable<ProgramEntry> stillInstalled, UninstallEnv env, Func<List<string>, List<string>> recycler)
    {
        var others = stillInstalled.Where(o => o != removed).ToList();
        var ok = new List<string>();
        var skipped = new List<(string, string)>();
        foreach (var l in items)
        {
            var why = CheckCandidate(l.Path, removed, others, env);
            if (why != null) skipped.Add((l.Path, why)); else ok.Add(l.Path);
        }
        var moved = ok.Count == 0 ? new List<string>() : (recycler(ok) ?? new List<string>());
        foreach (var p in ok.Where(p => !moved.Contains(p, StringComparer.OrdinalIgnoreCase))) skipped.Add((p, Loc.T("uninst.eng.skip.notmoved")));
        if (moved.Count > 0)
        {
            long total = items.Where(i => moved.Contains(i.Path, StringComparer.OrdinalIgnoreCase)).Sum(i => i.Size);
            ChangeLog.Record(new ChangeEntry
            {
                Module = Module,
                Title = Loc.P("uninst.eng.log.recycled", moved.Count, removed.Name, moved.Count, Fmt.Size(total)),
                Detail = string.Join("\n", moved) + "\n" + Loc.T("uninst.eng.log.recycled.undo"),
            });
        }
        return (moved, skipped);
    }

    // runtimes / drivers by program name: English below, plus the Turkish words of localized program names such as "driver"
    // (matching data in Strings.tr.txt, match.care.uninstall.runtime; literal words). Built at first use.
    static Regex _runtimeRx;
    static Regex RuntimeRx => _runtimeRx ??= new(@"Visual C\+\+|Redistributable|Runtime|\.NET\b|DirectX|WebView2|\bJava\b|PhysX|Vulkan|OpenAL|\bXNA\b|Driver|Chipset|Microsoft Update Health|Windows SDK|Software Development Kit"
        + string.Concat(Loc.Turkish("match.care.uninstall.runtime").Select(w => "|" + Regex.Escape(w))), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Is it a runtime / driver that other programs (games included) may need? If so, the warning text.</summary>
    public static string RuntimeCaution(ProgramEntry e) =>
        e != null && RuntimeRx.IsMatch(e.Name ?? "")
            ? Loc.T("uninst.eng.runtime")
            : null;

    public static void RecordUninstalled(ProgramEntry e, UninstallCommand cmd)
    {
        ChangeLog.Record(new ChangeEntry
        {
            Module = Module,
            Title = Loc.F("uninst.eng.log.removed", e.Name),
            Detail = Loc.F("uninst.eng.log.removed.detail", cmd?.Display),
        });
    }

    // ---- pending leftovers (resume where we left off after reopening as administrator) ----

    public static string PendingPathOverride;
    static string PendingPath => PendingPathOverride ?? (File.Exists(Path.Combine(Settings.Dir, "uninstall-leftovers.json")) || !File.Exists(Path.Combine(Settings.Dir, LegacyNames.PendingLeftoversFile)) ? Path.Combine(Settings.Dir, "uninstall-leftovers.json") : Path.Combine(Settings.Dir, LegacyNames.PendingLeftoversFile));

    public sealed class PendingLeftovers
    {
        public string Name { get; set; } = "";
        public string Publisher { get; set; } = "";
        public string InstallLocation { get; set; } = "";
        public List<string> Paths { get; set; } = new();
        public DateTime Time { get; set; } = DateTime.Now;
    }

    public static void SavePending(PendingLeftovers p)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(PendingPath)!); File.WriteAllText(PendingPath, JsonSerializer.Serialize(p)); } catch { }
    }

    public static PendingLeftovers LoadPending()
    {
        try
        {
            if (!File.Exists(PendingPath)) return null;
            var p = JsonSerializer.Deserialize<PendingLeftovers>(File.ReadAllText(PendingPath));
            if (p == null || (DateTime.Now - p.Time).TotalDays > 2) { ClearPending(); return null; }
            return p;
        }
        catch { return null; }
    }

    public static void ClearPending() { try { File.Delete(PendingPath); } catch { } }

    // -----------------------------------------------------------------
    // Store apps
    // -----------------------------------------------------------------

    const string StoreQuery =
        "Get-AppxPackage -PackageTypeFilter Main | Where-Object { -not $_.IsFramework -and -not $_.NonRemovable -and $_.SignatureKind -eq 'Store' } | " +
        "Select-Object Name,PackageFullName,Version,InstallLocation,@{n='Pub';e={$_.Publisher}} | ConvertTo-Json -Compress";

    static readonly Regex FullNameRx = new(@"^[A-Za-z0-9._~\-]+$");

    /// <summary>Reads Store apps (read-only). Returns (list, error) if something fails.</summary>
    public static async Task<(List<StoreApp> apps, string error)> ReadStoreAppsAsync(CancellationToken ct)
    {
        var (exit, output, err) = await Proc.PowerShellAsync(StoreQuery, 90000, ct);
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => ParseStoreApps(exit, output, err), ct);
    }

    static (List<StoreApp> apps, string error) ParseStoreApps(int exit, string output, string err)
    {
        var list = new List<StoreApp>();
        if (exit != 0 && string.IsNullOrWhiteSpace(output)) return (list, string.IsNullOrWhiteSpace(err) ? Loc.T("uninst.eng.store.readfail") : err.Trim());
        try
        {
            var txt = output.Trim();
            if (txt.Length == 0) return (list, null);
            using var doc = JsonDocument.Parse(txt);
            IEnumerable<JsonElement> items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement };
            foreach (var it in items)
            {
                string S(string n) => it.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var a = new StoreApp { Name = S("Name"), FullName = S("PackageFullName"), Version = S("Version"), InstallLocation = S("InstallLocation") };
                if (a.FullName.Length == 0) continue;
                a.Locked = StoreLockReason(a.Name);
                a.Caution = StoreCaution(a.Name);
                ReadManifest(a);
                try { if (a.InstallLocation.Length > 0) a.Date = Directory.GetCreationTime(a.InstallLocation).Date; } catch { }
                if (a.DisplayName.Length == 0) a.DisplayName = PrettyName(a.Name);
                list.Add(a);
            }
        }
        catch (Exception ex) { return (list, Loc.F("uninst.eng.store.parsefail", ex.Message)); }
        return (list.OrderBy(a => a.DisplayName, StringComparer.Create(Fmt.Culture, true)).ToList(), null);
    }

    /// <summary>Display name, publisher and logo from AppxManifest.xml (if readable).</summary>
    static void ReadManifest(StoreApp a)
    {
        try
        {
            if (a.InstallLocation.Length == 0) return;
            var man = Path.Combine(a.InstallLocation, "AppxManifest.xml");
            if (!File.Exists(man)) return;
            var x = System.Xml.Linq.XDocument.Load(man);
            var props = x.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
            string P(string n) => props?.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value?.Trim() ?? "";
            // The (localized) Start menu name: the app's visual element name first, otherwise the package's name
            var ve = x.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
            var dn = Localize(a, ve?.Attribute("DisplayName")?.Value?.Trim() ?? "");
            if (dn.Length == 0) dn = Localize(a, P("DisplayName"));
            if (dn.Length > 0) a.DisplayName = dn;
            var pub = Localize(a, P("PublisherDisplayName"));
            if (pub.Length > 0) a.Publisher = pub;
            var logo = P("Logo");
            if (logo.Length > 0)
            {
                var full = Path.Combine(a.InstallLocation, logo);
                if (File.Exists(full)) a.Logo = full;
                else
                {
                    // scale variants: StoreLogo.scale-100.png …
                    var dir = Path.GetDirectoryName(full); var bn = Path.GetFileNameWithoutExtension(full); var ext = Path.GetExtension(full);
                    if (dir != null && Directory.Exists(dir))
                        a.Logo = Directory.EnumerateFiles(dir, bn + ".*" + ext).OrderBy(f => f.Contains("scale-100") ? 0 : f.Contains("scale-200") ? 1 : 2).FirstOrDefault();
                }
            }
        }
        catch { }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int cch, IntPtr reserved);

    /// <summary>Resolves "ms-resource:…" names to text in the Windows display language ("" if unreadable).</summary>
    static string Localize(StoreApp a, string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        if (!v.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return v;
        var res = v["ms-resource:".Length..];
        var uri = res.StartsWith("//") ? "ms-resource:" + res
                : res.StartsWith("/") ? "ms-resource://" + a.Name + res
                : res.Contains('/') ? "ms-resource://" + a.Name + "/" + res
                : "ms-resource://" + a.Name + "/Resources/" + res;
        foreach (var u in new[] { uri, v })
        {
            try
            {
                var sb = new StringBuilder(512);
                if (SHLoadIndirectString("@{" + a.FullName + "? " + u + "}", sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 && !sb.ToString().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    return sb.ToString().Trim();
            }
            catch { }
        }
        return "";
    }

    /// <summary>"SpotifyAB.SpotifyMusic" → "Spotify Music".</summary>
    public static string PrettyName(string pkg)
    {
        if (string.IsNullOrEmpty(pkg)) return "";
        var n = pkg.Contains('.') ? pkg[(pkg.IndexOf('.') + 1)..] : pkg;
        n = n.Replace('.', ' ');
        n = Regex.Replace(n, @"(?<=[a-z])(?=[A-Z])", " ");
        return n.Trim();
    }

    /// <summary>
    /// Store packages whose removal would break Windows or other apps: the Store itself (if removed, nothing can be
    /// reinstalled), the app installer, the Xbox sign-in for games, photo/video codecs, language packs, shared runtimes.
    /// The reason if it cannot be removed, otherwise null.
    /// </summary>
    public static string StoreLockReason(string pkg)
    {
        if (string.IsNullOrEmpty(pkg)) return null;
        bool Is(params string[] names) => names.Any(n => pkg.Equals(n, StringComparison.OrdinalIgnoreCase));
        bool Starts(params string[] names) => names.Any(n => pkg.StartsWith(n, StringComparison.OrdinalIgnoreCase));
        if (Is("Microsoft.WindowsStore", "Microsoft.StorePurchaseApp"))
            return Loc.T("uninst.eng.lock.store");
        if (Is("Microsoft.DesktopAppInstaller", "Microsoft.Winget.Source"))
            return Loc.T("uninst.eng.lock.installer");
        if (Is("Microsoft.XboxIdentityProvider", "Microsoft.Xbox.TCUI", "Microsoft.GamingServices"))
            return Loc.T("uninst.eng.lock.xbox");
        if (Starts("Microsoft.LanguageExperiencePack"))
            return Loc.T("uninst.eng.lock.lang");
        if (Starts("MicrosoftCorporationII.WinAppRuntime", "Microsoft.WindowsAppRuntime", "Microsoft.VCLibs", "Microsoft.UI.Xaml", "Microsoft.NET.Native", "Microsoft.Services.Store"))
            return Loc.T("uninst.eng.lock.shared");
        if (Is("Microsoft.SecHealthUI", "Microsoft.Windows.SecHealthUI"))
            return Loc.T("uninst.eng.lock.security");
        if (Regex.IsMatch(pkg, @"^Microsoft\.[A-Za-z0-9]*(Image|Video|Media)Extensions?$", RegexOptions.IgnoreCase))
            return Loc.T("uninst.eng.lock.codec");
        return null;
    }

    /// <summary>Packages that are removable but come with something to know first (like drivers' settings apps).</summary>
    public static string StoreCaution(string pkg)
    {
        if (string.IsNullOrEmpty(pkg)) return null;
        if (Regex.IsMatch(pkg, @"NVIDIA|Realtek|AppUp\.Intel|(^|\.)Intel|AdvancedMicroDevices|(^|\.)AMD|MSICenter|Dolby|(^|\.)DTS|Synaptics|(^|\.)ELAN|Logitech|Razer", RegexOptions.IgnoreCase))
            return Loc.T("uninst.eng.caution.driver");
        return null;
    }

    /// <summary>Removes a Store app (for the current user only).</summary>
    public static async Task<(bool ok, string msg)> RemoveStoreAppAsync(StoreApp a, CancellationToken ct)
    {
        if (StoreLockReason(a.Name) is string lockWhy) return (false, Loc.F("uninst.eng.store.locked", lockWhy));
        if (!FullNameRx.IsMatch(a.FullName ?? "")) return (false, Loc.T("uninst.eng.store.badchars"));
        // the package name must be at the start of the full name (so we never hit the wrong package)
        if (a.Name.Length == 0 || !a.FullName.StartsWith(a.Name + "_", StringComparison.OrdinalIgnoreCase)) return (false, Loc.T("uninst.eng.store.mismatch"));
        var (exit, _, err) = await Proc.PowerShellAsync($"Remove-AppxPackage -Package '{a.FullName}' -ErrorAction Stop", 300000, ct);
        if (exit != 0) return (false, string.IsNullOrWhiteSpace(err) ? Loc.T("uninst.eng.store.failed") : FirstLine(err));
        ChangeLog.Record(new ChangeEntry
        {
            Module = Module,
            Title = Loc.F("uninst.eng.store.log.title", a.DisplayName),
            Detail = Loc.F("uninst.eng.store.log.detail", a.FullName),
        });
        return (true, Loc.F("uninst.eng.store.removed", a.DisplayName));
    }

    static string FirstLine(string s) => s.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? s;

    // =================================================================
    // Self-test (sandbox + HKCU\Software\TidyTest\Uninstall only)
    // =================================================================

    const string TestKey = @"Software\TidyTest\Uninstall";

    static ProgramEntry Twin(ProgramEntry like) => new() { Name = like.Name + " twin", SizeFolder = like.SizeFolder };

}
