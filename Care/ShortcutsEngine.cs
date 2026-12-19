using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Tidy.Care;

// =====================================================================
// Broken shortcuts: finds .lnk files whose target no longer exists.
//
// Safety principles:
//  • Only .lnk files are touched; never the target program/file.
//  • To call a shortcut "broken", the target must be on a FIXED and READY
//    drive and Windows must say "no such file/path". Access denied,
//    network path, URL, shell object, empty target (MSI) → NOT broken.
//  • Targets on drives that aren't connected are shown for information only.
//  • Right before deletion every shortcut is re-read and re-tested.
//  • The bytes of every deleted shortcut are written to the history: it can be restored from History.
// =====================================================================

/// <summary>A place where shortcuts are searched (desktop, Start menu…).</summary>
public sealed class ShortcutLocation
{
    public string Key { get; init; } = "";
    /// <summary>Display name in the UI ("Desktop").</summary>
    public string Title { get; init; } = "";
    public string Path { get; init; } = "";
    public bool Recursive { get; init; }
    /// <summary>A place shared by all users: deleting usually needs administrator rights.</summary>
    public bool Common { get; init; }
    /// <summary>Segoe MDL2 glyph.</summary>
    public string Glyph { get; init; } = "\uE71B";
}

public enum ShortcutState
{
    /// <summary>The target exists, or the target is not a file path (URL, shell object, MSI…): left alone.</summary>
    Ok,
    /// <summary>The target is on a fixed, ready drive but exists neither as a file nor as a folder.</summary>
    Broken,
    /// <summary>The target's drive is not connected / not ready (USB, DVD, locked disk): information only.</summary>
    DriveMissing,
    /// <summary>Could not decide (access denied, network path, unexpanded environment variable, unreadable shortcut): left alone.</summary>
    Unknown,
}

/// <summary>State of a drive (for target classification).</summary>
public enum ShortcutDrive
{
    FixedReady, Missing, Network,
    /// <summary>A connected and ready removable drive (USB stick, card, CD): healthy if the target exists, otherwise information only (a different USB may be plugged in).</summary>
    RemovableReady,
}

/// <summary>Result of testing whether a path exists.</summary>
public enum ShortcutProbe { Exists, Missing, Unknown }

public sealed class ShortcutItem
{
    public string LnkPath { get; init; } = "";
    public string Name { get; init; } = "";
    public ShortcutLocation Location { get; init; }
    /// <summary>Subfolder within the location, in readable form ("Games › Steam"); "" if at the root.</summary>
    public string SubFolder { get; init; } = "";
    /// <summary>The shortcut's target (with environment variables expanded).</summary>
    public string Target { get; init; } = "";
    public ShortcutState State { get; init; }
    /// <summary>Short description of the state ("Target file is missing", "Drive E: is not connected"…).</summary>
    public string Reason { get; init; } = "";
    /// <summary>The target is not where it was, but Windows finds it at its new location (the shortcut works).</summary>
    public bool Moved { get; init; }
    /// <summary>Can this user delete the shortcut (shared places may need an administrator)?</summary>
    public bool CanDelete { get; init; } = true;
    public long Size { get; init; }

    /// <summary>Location in the form "Start menu › Games".</summary>
    public string Where => SubFolder.Length == 0 ? Location?.Title ?? "" : (Location?.Title ?? "") + " › " + SubFolder;
}

public sealed class ShortcutScan
{
    public readonly List<ShortcutItem> Broken = new();
    public readonly List<ShortcutItem> DriveMissing = new();
    /// <summary>Total number of .lnk files scanned.</summary>
    public int Total;
    /// <summary>Shortcuts that couldn't be read / decided (for information).</summary>
    public int Unknown;
    /// <summary>Folders that couldn't be read (access denied).</summary>
    public readonly List<string> DeniedFolders = new();
    /// <summary>Number of shortcuts scanned per location.</summary>
    public readonly Dictionary<string, int> PerLocation = new();
    /// <summary>Shortcuts whose target moved but Windows finds it at its new location (they work): left alone, for information.</summary>
    public readonly List<ShortcutItem> Moved = new();
    public bool Cancelled;
}

public sealed class ShortcutRemoveResult
{
    public readonly List<ShortcutItem> Removed = new();
    /// <summary>Skipped items and why (no longer broken, gone, protected…).</summary>
    public readonly List<(ShortcutItem item, string reason)> Skipped = new();
    /// <summary>Items that can't be deleted without administrator rights.</summary>
    public readonly List<ShortcutItem> NeedAdmin = new();
    /// <summary>Items found in the final check to be no longer broken or no longer present (they are also in Skipped).</summary>
    public readonly List<ShortcutItem> NoLongerBroken = new();
    public ChangeEntry Entry;
}

/// <summary>Parts of the scan that can be replaced from outside (for fake drive/path mappings in tests).</summary>
public sealed class ShortcutOptions
{
    /// <summary>Other forms of a target to try (Program Files ↔ Program Files (x86), System32 ↔ SysWOW64…).</summary>
    public Func<string, IEnumerable<string>> Variants = ShortcutsEngine.DefaultVariants;
    /// <summary>Drive root ("C:\") → state.</summary>
    public Func<string, ShortcutDrive> Drive = ShortcutsEngine.DefaultDrive;
    /// <summary>Does the path exist?</summary>
    public Func<string, ShortcutProbe> Probe = ShortcutsEngine.DefaultProbe;
    /// <summary>
    /// Reads the shortcut's target. For Windows Installer "advertised" shortcuts (WSL, Office…) GetPath returns the icon in
    /// the Installer folder instead of the real target; for those we return empty (empty target = left alone).
    /// </summary>
    public Func<string, string> ReadTarget = ShortcutsEngine.DefaultReadTarget;
    /// <summary>Can this user delete the shortcut?</summary>
    public Func<string, bool> CanDelete = ShortcutsEngine.DefaultCanDelete;
    /// <summary>
    /// For a shortcut whose target is missing, asks Windows' own resolution (moved-file tracking, volume ID,
    /// relative path, nearby search). If Windows finds the target elsewhere the shortcut works when clicked: not broken.
    /// Returns the found path or null. Does NOT modify the shortcut file (SLR_NOUPDATE). null = skip this step.
    /// </summary>
    public Func<string, string> Resolve = ShortcutsEngine.DefaultResolve;
}

public static partial class ShortcutsEngine
{
    public const string Module = "Shortcuts";   // id stored in changes.json; shown translated in History
    public const string UndoKind = "ShortcutRestore";
    /// <summary>Largest shortcut whose bytes are written to the history (real .lnk files are a few KB).</summary>
    const int MaxStoredBytes = 256 * 1024;

    static ShortcutsEngine()
    {
        ChangeLog.RegisterUndo(UndoKind, UndoEntry);
    }

    // -----------------------------------------------------------------
    // Locations
    // -----------------------------------------------------------------

    /// <summary>Shortcut locations on the real system (duplicates removed).</summary>
    public static IReadOnlyList<ShortcutLocation> DefaultLocations()
    {
        string F(Environment.SpecialFolder f) { try { return Environment.GetFolderPath(f); } catch { return ""; } }
        var appData = F(Environment.SpecialFolder.ApplicationData);
        var progData = F(Environment.SpecialFolder.CommonApplicationData);
        var list = new List<ShortcutLocation>
        {
            new() { Key = "desktop", Title = Loc.T("short.eng.loc.desktop"), Path = F(Environment.SpecialFolder.DesktopDirectory), Recursive = false, Glyph = "\uE7F4" },
            new() { Key = "publicdesktop", Title = Loc.T("short.eng.loc.publicdesktop"), Path = F(Environment.SpecialFolder.CommonDesktopDirectory), Recursive = false, Common = true, Glyph = "\uE7F4" },
            new() { Key = "startmenu", Title = Loc.T("short.eng.loc.startmenu"), Path = appData.Length > 0 ? Path.Combine(appData, "Microsoft", "Windows", "Start Menu") : "", Recursive = true, Glyph = "\uE71D" },
            new() { Key = "commonstartmenu", Title = Loc.T("short.eng.loc.commonstartmenu"), Path = progData.Length > 0 ? Path.Combine(progData, "Microsoft", "Windows", "Start Menu") : "", Recursive = true, Common = true, Glyph = "\uE71D" },
            new() { Key = "quicklaunch", Title = Loc.T("short.eng.loc.quicklaunch"), Path = appData.Length > 0 ? Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch") : "", Recursive = true, Glyph = "\uE718" },
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return list.Where(l => !string.IsNullOrWhiteSpace(l.Path) && seen.Add(Norm(l.Path))).ToList();
    }

    static string Norm(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p?.TrimEnd('\\') ?? ""; }
    }

    // -----------------------------------------------------------------
    // Target classification
    // -----------------------------------------------------------------

    static readonly Regex LocalPath = new(@"^[A-Za-z]:\\", RegexOptions.Compiled);

    /// <summary>
    /// Classifies a shortcut target. Only local paths of the form "X:\..." are evaluated;
    /// everything else (empty, ::{…}, URL, \\network path, unexpanded %variable%) returns <see cref="ShortcutState.Ok"/> or
    /// <see cref="ShortcutState.Unknown"/> and is never deleted.
    /// </summary>
    public static ShortcutState Classify(string target, ShortcutOptions opt, out string reason, Dictionary<string, ShortcutDrive> driveCache = null)
    {
        opt ??= new ShortcutOptions();
        reason = "";
        if (target == null) { reason = Loc.T("short.eng.why.unreadable"); return ShortcutState.Unknown; }
        var t = target.Trim().Trim('"');
        if (t.Length == 0) { reason = Loc.T("short.eng.why.notfile"); return ShortcutState.Ok; }
        if (t.Contains('%'))
        {
            try { t = Environment.ExpandEnvironmentVariables(t); } catch { }
            if (t.Contains('%')) { reason = Loc.T("short.eng.why.envvar"); return ShortcutState.Unknown; }
        }
        if (t.StartsWith("::{", StringComparison.Ordinal) || t.Contains("\\::{", StringComparison.Ordinal)) { reason = Loc.T("short.eng.why.shell"); return ShortcutState.Ok; }
        if (t.Contains("://", StringComparison.Ordinal) || Regex.IsMatch(t, @"^[A-Za-z][A-Za-z0-9+.\-]{1,}:(?!\\)")) { reason = Loc.T("short.eng.why.url"); return ShortcutState.Ok; }
        if (t.StartsWith(@"\\?\", StringComparison.Ordinal) && t.Length > 6 && LocalPath.IsMatch(t[4..])) t = t[4..];
        if (t.StartsWith(@"\\", StringComparison.Ordinal)) { reason = Loc.T("short.eng.why.netpath"); return ShortcutState.Unknown; }
        if (!LocalPath.IsMatch(t)) { reason = Loc.T("short.eng.why.notlocal"); return ShortcutState.Unknown; }
        if (t.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || t.IndexOf('*') >= 0 || t.IndexOf('?') >= 0) { reason = Loc.T("short.eng.why.invalid"); return ShortcutState.Unknown; }
        // Windows Installer folder: the icons of advertised shortcuts live here; the program is launched through the Installer
        if (IsInstallerPath(t)) { reason = Loc.T("short.eng.why.installer"); return ShortcutState.Ok; }

        var root = char.ToUpperInvariant(t[0]) + ":\\";
        ShortcutDrive dk;
        if (driveCache == null || !driveCache.TryGetValue(root, out dk))
        {
            try { dk = opt.Drive(root); } catch { dk = ShortcutDrive.Missing; }
            if (driveCache != null) driveCache[root] = dk;
        }
        if (dk == ShortcutDrive.Network) { reason = Loc.T("short.eng.why.netdrive"); return ShortcutState.Unknown; }
        if (dk == ShortcutDrive.Missing) { reason = Loc.F("short.eng.why.nodrive", root.TrimEnd('\\')); return ShortcutState.DriveMissing; }
        if (dk == ShortcutDrive.RemovableReady)
        {
            // removable drive connected: if the target is there the shortcut works; if not, a different USB may be on the same letter → never call it broken
            ShortcutProbe rp;
            try { rp = opt.Probe(t); } catch { rp = ShortcutProbe.Unknown; }
            if (rp == ShortcutProbe.Exists) { reason = Loc.T("short.eng.why.okremovable"); return ShortcutState.Ok; }
            reason = Loc.F("short.eng.why.notonusb", root.TrimEnd('\\'));
            return ShortcutState.DriveMissing;
        }

        // fixed, ready drive: does the target or one of its variants exist?
        bool unknown = false;
        foreach (var cand in new[] { t }.Concat(SafeVariants(opt, t)))
        {
            ShortcutProbe p;
            try { p = opt.Probe(cand); } catch { p = ShortcutProbe.Unknown; }
            if (p == ShortcutProbe.Exists) { reason = cand.Equals(t, StringComparison.OrdinalIgnoreCase) ? Loc.T("short.eng.why.ok") : Loc.F("short.eng.why.variant", cand); return ShortcutState.Ok; }
            if (p == ShortcutProbe.Unknown) unknown = true;
        }
        if (unknown) { reason = Loc.T("short.eng.why.noaccess"); return ShortcutState.Unknown; }
        reason = LooksLikeFile(t) ? Loc.T("short.eng.why.filegone") : Loc.T("short.eng.why.gone");
        return ShortcutState.Broken;
    }

    static bool IsInstallerPath(string t)
    {
        try
        {
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            return win.Length > 0 && t.StartsWith(win + "\\Installer\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Is the shortcut a Windows Installer "advertised" shortcut? The HasDarwinID (0x1000) bit in the LinkFlags field of the
    /// .lnk header: the target is resolved by MSI and there is no file path.
    /// </summary>
    public static bool IsAdvertised(string lnkPath)
    {
        try
        {
            using var fs = new FileStream(lnkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[0x18];
            if (fs.Read(head, 0, head.Length) < head.Length) return false;
            if (BitConverter.ToUInt32(head, 0) != 0x4C) return false;            // HeaderSize
            return (BitConverter.ToUInt32(head, 0x14) & 0x1000) != 0;             // LinkFlags.HasDarwinID
        }
        catch { return false; }
    }

    /// <summary>Default target reader: "" for advertised shortcuts (left alone), ShellLink.Read for the others.</summary>
    public static string DefaultReadTarget(string lnkPath)
    {
        if (IsAdvertised(lnkPath)) return "";
        return ShellLink.Read(lnkPath).target;
    }

    static IEnumerable<string> SafeVariants(ShortcutOptions opt, string t)
    {
        try { return (opt.Variants?.Invoke(t) ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).ToList(); }
        catch { return Enumerable.Empty<string>(); }
    }

    static bool LooksLikeFile(string p)
    {
        var e = Path.GetExtension(p);
        return e.Length > 1 && e.Length <= 6;
    }

    /// <summary>Program Files ↔ Program Files (x86) and System32 ↔ SysWOW64/Sysnative counterparts (on every drive).</summary>
    public static IEnumerable<string> DefaultVariants(string p)
    {
        var res = new List<string>();
        if (string.IsNullOrEmpty(p) || p.Length < 4) return res;
        string drive = p[..3], rest = p[3..];
        void Swap(string a, string b)
        {
            if (rest.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase) || rest.Equals(a, StringComparison.OrdinalIgnoreCase))
                res.Add(drive + b + rest[a.Length..]);
        }
        Swap("Program Files (x86)", "Program Files");
        if (!rest.StartsWith("Program Files (x86)", StringComparison.OrdinalIgnoreCase)) Swap("Program Files", "Program Files (x86)");
        // if %ProgramW6432% and %ProgramFiles(x86)% are on another drive, try those too
        try
        {
            var pf = Environment.GetEnvironmentVariable("ProgramW6432");
            var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            foreach (var (a, b) in new[] { (pf86, pf), (pf, pf86) })
            {
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) continue;
                foreach (var tail in new[] { "\\Program Files (x86)", "\\Program Files" })
                {
                    int i = p.IndexOf(tail + "\\", StringComparison.OrdinalIgnoreCase);
                    if (i == 2) res.Add(b.TrimEnd('\\') + p[(i + tail.Length)..]);
                }
            }
        }
        catch { }
        // Windows folder
        try
        {
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            if (win.Length > 0 && p.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
            {
                var r = p[(win.Length + 1)..];
                void W(string a, params string[] bs)
                {
                    if (!r.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase)) return;
                    foreach (var b in bs) res.Add(win + "\\" + b + r[a.Length..]);
                }
                W("System32", "SysWOW64", "Sysnative");
                W("SysWOW64", "System32");
                W("Sysnative", "System32");
            }
        }
        catch { }
        return res.Distinct(StringComparer.OrdinalIgnoreCase).Where(x => !x.Equals(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Drive state: only fixed and ready drives can be "evaluated".</summary>
    public static ShortcutDrive DefaultDrive(string root)
    {
        try
        {
            var di = new DriveInfo(root);
            switch (di.DriveType)
            {
                case DriveType.Network: return ShortcutDrive.Network;
                case DriveType.Removable:
                case DriveType.CDRom:
                    return di.IsReady ? ShortcutDrive.RemovableReady : ShortcutDrive.Missing;
                case DriveType.Fixed:
                case DriveType.Ram:
                    return di.IsReady ? ShortcutDrive.FixedReady : ShortcutDrive.Missing;
                default: return ShortcutDrive.Missing;   // not connected, unknown
            }
        }
        catch { return ShortcutDrive.Missing; }
    }

    /// <summary>
    /// Asks Windows whether the path exists. Every error other than "file not found" / "path not found" (access denied, network…)
    /// returns <see cref="ShortcutProbe.Unknown"/>: we don't call something "broken" unless we are sure.
    /// </summary>
    public static ShortcutProbe DefaultProbe(string path)
    {
        try
        {
            var p = path;
            // long paths (close to MAX_PATH): ask Windows with the \\?\ prefix, otherwise a "path too long" error could be mistaken for "missing"
            if (p.Length >= 240 && LocalPath.IsMatch(p)) p = @"\\?\" + Path.GetFullPath(p);
            if (GetFileAttributesW(p) != INVALID_FILE_ATTRIBUTES) return ShortcutProbe.Exists;
            int err = Marshal.GetLastWin32Error();
            // only "file not found" (2) and "path not found" (3) mean definitely missing; invalid name, path too long, access denied… → not sure
            return err is 2 or 3 ? ShortcutProbe.Missing : ShortcutProbe.Unknown;
        }
        catch { return ShortcutProbe.Unknown; }
    }

    /// <summary>
    /// Windows' shortcut resolution (IShellLink.Resolve): tries to find a moved target via file tracking, volume ID, relative
    /// path and nearby search. SLR_NO_UI (no window, at most 1.5 s) + SLR_NOUPDATE (does NOT write to the shortcut file).
    /// Returns the found path or null.
    /// </summary>
    public static string DefaultResolve(string lnkPath)
    {
        object o = null;
        try
        {
            o = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!);
            ((ShortcutsResolveCom.IPersistFile)o).Load(lnkPath, 0 /* STGM_READ */);
            var link = (ShortcutsResolveCom.IShellLinkW)o;
            const uint SLR_NO_UI = 0x1, SLR_NOUPDATE = 0x8;
            int hr = link.Resolve(IntPtr.Zero, SLR_NO_UI | SLR_NOUPDATE | (1500u << 16));
            if (hr != 0) return null;
            var sb = new StringBuilder(1024);
            if (link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0) != 0) return null;
            var s = sb.ToString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        catch { return null; }
        finally { if (o != null) Marshal.ReleaseComObject(o); }
    }

    /// <summary>Tries to open the file with delete access (changes nothing). Access denied → false.</summary>
    public static bool DefaultCanDelete(string path)
    {
        try
        {
            using var h = CreateFileW(path, DELETE, 7 /* share read|write|delete */, IntPtr.Zero, 3 /* OPEN_EXISTING */, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (!h.IsInvalid) return true;
            return Marshal.GetLastWin32Error() != 5;
        }
        catch { return true; }
    }

    // -----------------------------------------------------------------
    // Scanning
    // -----------------------------------------------------------------

    /// <summary>Finds the .lnk files in the locations (without entering link folders).</summary>
    static List<(ShortcutLocation loc, string path)> Enumerate(IEnumerable<ShortcutLocation> locations, ShortcutScan scan, CancellationToken ct)
    {
        var res = new List<(ShortcutLocation, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var loc in locations)
        {
            var root = Norm(loc.Path);
            scan.PerLocation[loc.Key] = 0;
            if (root.Length < 3 || !Directory.Exists(root)) continue;
            try { if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 && root.Length > 3) { /* may be a redirected desktop: accept the root */ } }
            catch { }
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                List<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir).ToList(); }
                catch (UnauthorizedAccessException) { scan.DeniedFolders.Add(dir); continue; }
                catch { continue; }
                foreach (var e in entries)
                {
                    FileAttributes a;
                    try { a = File.GetAttributes(e); } catch { continue; }
                    if ((a & FileAttributes.Directory) != 0)
                    {
                        // subfolders are entered only in recursive locations and only if they are not links (junction/symlink)
                        if (loc.Recursive && (a & FileAttributes.ReparsePoint) == 0) stack.Push(e);
                        continue;
                    }
                    if ((a & FileAttributes.ReparsePoint) != 0) continue;
                    if (!e.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(e)) continue;
                    res.Add((loc, e));
                    scan.PerLocation[loc.Key]++;
                }
            }
        }
        return res;
    }

    /// <summary>
    /// Scans and classifies the shortcuts. Read-only: changes nothing.
    /// <paramref name="progress"/> reports (done, total).
    /// </summary>
    public static ShortcutScan Scan(IEnumerable<ShortcutLocation> locations, ShortcutOptions opt = null, CancellationToken ct = default, Action<int, int> progress = null)
    {
        opt ??= new ShortcutOptions();
        var scan = new ShortcutScan();
        List<(ShortcutLocation loc, string path)> files;
        try { files = Enumerate(locations, scan, ct); }
        catch (OperationCanceledException) { scan.Cancelled = true; return scan; }
        scan.Total = files.Count;
        progress?.Invoke(0, files.Count);
        var drives = new Dictionary<string, ShortcutDrive>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            if (ct.IsCancellationRequested) { scan.Cancelled = true; break; }
            var (loc, path) = files[i];
            var item = Inspect(loc, path, opt, drives);
            if (item.State == ShortcutState.Broken) scan.Broken.Add(item);
            else if (item.State == ShortcutState.DriveMissing) scan.DriveMissing.Add(item);
            else if (item.State == ShortcutState.Unknown) scan.Unknown++;
            else if (item.Moved) scan.Moved.Add(item);
            if ((i & 7) == 7 || i == files.Count - 1) progress?.Invoke(i + 1, files.Count);
        }
        int Order(ShortcutLocation l) { int k = 0; foreach (var x in locations) { if (ReferenceEquals(x, l)) return k; k++; } return k; }
        scan.Broken.Sort((a, b) => Order(a.Location) != Order(b.Location) ? Order(a.Location).CompareTo(Order(b.Location)) : string.Compare(a.Where + "\0" + a.Name, b.Where + "\0" + b.Name, StringComparison.CurrentCultureIgnoreCase));
        scan.DriveMissing.Sort((a, b) => string.Compare(a.Target, b.Target, StringComparison.OrdinalIgnoreCase));
        return scan;
    }

    /// <summary>
    /// Evaluates a .lnk file: reads the target and classifies it; if it comes out "broken", also asks Windows' own
    /// resolution (if it can find the moved target, the shortcut works when clicked → not broken). The scan and the
    /// final check before deletion use the SAME rule.
    /// </summary>
    static ShortcutState Evaluate(string lnkPath, ShortcutOptions opt, Dictionary<string, ShortcutDrive> drives, out string target, out string reason, out bool moved)
    {
        moved = false;
        try { target = opt.ReadTarget(lnkPath); } catch { target = null; }
        var state = Classify(target, opt, out reason, drives);
        if (state != ShortcutState.Broken || opt.Resolve == null) return state;
        string found = null;
        try { found = opt.Resolve(lnkPath); } catch { }
        if (string.IsNullOrWhiteSpace(found)) return state;
        var f = ExpandSafe(found);
        if (f.Equals(ExpandSafe(target), StringComparison.OrdinalIgnoreCase)) return state;
        if (!LocalPath.IsMatch(f))
        {
            // Windows looks for the target on the network or in some other form: we're not sure, so we leave it alone
            reason = Loc.F("short.eng.why.elsewhere", f);
            return ShortcutState.Unknown;
        }
        ShortcutProbe p;
        try { p = opt.Probe(f); } catch { p = ShortcutProbe.Unknown; }
        if (p == ShortcutProbe.Exists) { reason = Loc.F("short.eng.why.moved", f); moved = true; return ShortcutState.Ok; }
        if (p == ShortcutProbe.Unknown) { reason = Loc.T("short.eng.why.noaccess"); return ShortcutState.Unknown; }
        return state;
    }

    static ShortcutItem Inspect(ShortcutLocation loc, string path, ShortcutOptions opt, Dictionary<string, ShortcutDrive> drives)
    {
        var state = Evaluate(path, opt, drives, out var target, out var reason, out var moved);
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }
        bool canDelete = true;
        if (state == ShortcutState.Broken) { try { canDelete = opt.CanDelete(path); } catch { } }
        return new ShortcutItem
        {
            LnkPath = path,
            Name = Path.GetFileNameWithoutExtension(path),
            Location = loc,
            SubFolder = SubFolderOf(loc, path),
            Target = ExpandSafe(target),
            State = state,
            Reason = reason,
            Moved = moved,
            CanDelete = canDelete,
            Size = size,
        };
    }

    static string ExpandSafe(string t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        try { return Environment.ExpandEnvironmentVariables(t.Trim().Trim('"')); } catch { return t; }
    }

    /// <summary>Makes the subfolder within the location readable ("Programs" is skipped, the taskbar gets a name).</summary>
    static string SubFolderOf(ShortcutLocation loc, string path)
    {
        try
        {
            var root = Norm(loc.Path);
            var dir = Path.GetDirectoryName(path)?.TrimEnd('\\') ?? "";
            if (dir.Length <= root.Length) return "";
            var rel = dir[(root.Length + 1)..];
            var parts = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count > 0 && parts[0].Equals("Programs", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
            if (parts.Count >= 2 && parts[0].Equals("User Pinned", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[1].Equals("TaskBar", StringComparison.OrdinalIgnoreCase)) { parts.RemoveRange(0, 2); parts.Insert(0, Loc.T("short.eng.sub.pinned")); }
                else if (parts[1].Equals("ImplicitAppShortcuts", StringComparison.OrdinalIgnoreCase)) { parts.RemoveRange(0, 2); parts.Insert(0, Loc.T("short.eng.sub.jumplist")); }
                else if (parts[1].Equals("StartMenu", StringComparison.OrdinalIgnoreCase)) { parts.RemoveRange(0, 2); parts.Insert(0, Loc.T("short.eng.sub.pinnedstart")); }
            }
            if (parts.Count > 0 && parts[0].Equals("Startup", StringComparison.OrdinalIgnoreCase)) parts[0] = Loc.T("short.eng.sub.startup");
            if (parts.Count > 0 && parts[0].Equals("Administrative Tools", StringComparison.OrdinalIgnoreCase)) parts[0] = Loc.T("short.eng.sub.admintools");
            // Windows' internal ID folders ("273b94552e7b76fd") mean nothing to the user
            parts.RemoveAll(s => Regex.IsMatch(s, "^[0-9a-fA-F]{12,}$") || Regex.IsMatch(s, @"^\{[0-9a-fA-F\-]{36}\}$"));
            return string.Join(" › ", parts);
        }
        catch { return ""; }
    }

    // -----------------------------------------------------------------
    // Removal
    // -----------------------------------------------------------------

    /// <summary>
    /// Removes the selected shortcuts. Each one is re-tested right before deletion: is it still a .lnk, still in place,
    /// inside its location, not in a protected area/game library, and still broken with the SAME target?
    /// <paramref name="delete"/> receives the verified paths and returns the ones actually removed (Recycle Bin in the app,
    /// permanent deletion in tests). The bytes of the removed shortcuts are written to the history so they can be restored.
    /// </summary>
    public static ShortcutRemoveResult Remove(IReadOnlyList<ShortcutItem> items, Func<IReadOnlyList<string>, IReadOnlyList<string>> delete, ShortcutOptions opt = null, bool toRecycleBin = true)
    {
        opt ??= new ShortcutOptions();
        var res = new ShortcutRemoveResult();
        var ready = new List<(ShortcutItem item, byte[] bytes)>();
        var drives = new Dictionary<string, ShortcutDrive>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            var why = Verify(it, opt, drives, out bool resolved);
            if (why != null) { res.Skipped.Add((it, why)); if (resolved) res.NoLongerBroken.Add(it); continue; }
            bool can = true;
            try { can = opt.CanDelete(it.LnkPath); } catch { }
            if (!can) { res.NeedAdmin.Add(it); continue; }
            byte[] bytes = null;
            try { var fi = new FileInfo(it.LnkPath); if (fi.Length <= MaxStoredBytes) bytes = File.ReadAllBytes(it.LnkPath); } catch { }
            ready.Add((it, bytes));
        }
        if (ready.Count == 0) return res;

        IReadOnlyList<string> done;
        try { done = delete(ready.Select(r => r.item.LnkPath).ToList()) ?? Array.Empty<string>(); }
        catch (Exception ex)
        {
            foreach (var r in ready) res.Skipped.Add((r.item, Loc.F("short.eng.why.failedex", ex.Message)));
            return res;
        }
        var doneSet = new HashSet<string>(done, StringComparer.OrdinalIgnoreCase);
        var entry = new ChangeEntry { Module = Module };
        int k = 0;
        var detail = new StringBuilder();
        foreach (var (item, bytes) in ready)
        {
            if (!doneSet.Contains(item.LnkPath) || File.Exists(item.LnkPath))
            {
                bool denied = false;
                try { denied = File.Exists(item.LnkPath) && !opt.CanDelete(item.LnkPath); } catch { }
                if (denied) res.NeedAdmin.Add(item); else res.Skipped.Add((item, Loc.T("short.eng.why.failed")));
                continue;
            }
            res.Removed.Add(item);
            detail.AppendLine(item.LnkPath + "  →  " + item.Target);
            entry.Data["path" + k] = item.LnkPath;
            if (bytes != null) entry.Data["lnk" + k] = Convert.ToBase64String(bytes);
            k++;
        }
        if (res.Removed.Count == 0) return res;
        entry.Data["n"] = k.ToString();
        entry.Title = res.Removed.Count == 1
            ? Loc.F(toRecycleBin ? "short.eng.log.recycled.single" : "short.eng.log.deleted.single", res.Removed[0].Name)
            : Loc.F(toRecycleBin ? "short.eng.log.recycled" : "short.eng.log.deleted", res.Removed.Count);
        entry.Detail = detail.ToString().TrimEnd();
        // the shortcut files themselves were saved: one click in History writes them back to the same places
        if (ready.Any(r => r.bytes != null && res.Removed.Contains(r.item))) entry.UndoKind = UndoKind;
        ChangeLog.Record(entry);
        res.Entry = entry;
        return res;
    }

    /// <summary>
    /// Final verification before deletion. null if everything is fine, otherwise the reason to show the user.
    /// <paramref name="resolved"/>: the shortcut is no longer broken or no longer exists (can be removed from the list).
    /// </summary>
    static string Verify(ShortcutItem it, ShortcutOptions opt, Dictionary<string, ShortcutDrive> drives, out bool resolved)
    {
        resolved = false;
        var p = it?.LnkPath;
        if (string.IsNullOrWhiteSpace(p)) return Loc.T("short.eng.why.invalid");
        if (!string.Equals(Path.GetExtension(p), ".lnk", StringComparison.OrdinalIgnoreCase)) return Loc.T("short.eng.why.notlnk");
        if (it.Location == null || !SafeDelete.IsInside(p, it.Location.Path)) return Loc.T("short.eng.why.outside");
        FileAttributes a;
        try { a = File.GetAttributes(p); } catch { resolved = true; return Loc.T("short.eng.why.lnkgone"); }
        if ((a & FileAttributes.Directory) != 0) return Loc.T("short.eng.why.notlnk");
        if ((a & FileAttributes.ReparsePoint) != 0) return Loc.T("short.eng.why.linkfile");
        // there must be no link folder on the path (below the location root)
        try
        {
            var root = Norm(it.Location.Path);
            for (var d = Path.GetDirectoryName(p); d != null && d.Length > root.Length; d = Path.GetDirectoryName(d))
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) return Loc.T("short.eng.why.linkdir");
        }
        catch { return Loc.T("short.eng.why.dirunreadable"); }
        if (Protected.IsSystemRoot(p) || Protected.ContainsUserArea(p)) return Loc.T("short.eng.why.protected");
        if (GameLibraries.Contains(p)) return Loc.T("short.eng.why.gamelib");
        var state = Evaluate(p, opt, drives, out var target, out var reason, out _);
        if (state != ShortcutState.Broken) { resolved = true; return Loc.F("short.eng.why.notbroken", reason); }
        if (!string.Equals(ExpandSafe(target), it.Target, StringComparison.OrdinalIgnoreCase)) return Loc.T("short.eng.why.changed");
        return null;
    }

    /// <summary>Undo from History: writes the saved .lnk bytes back to the same places (does not overwrite existing files).</summary>
    static (bool ok, string msg) UndoEntry(ChangeEntry e)
    {
        if (!int.TryParse(e.Data.GetValueOrDefault("n"), out int n) || n <= 0) return (false, Loc.T("short.eng.undo.nodata"));
        int restored = 0, present = 0, missingData = 0;
        var denied = new List<string>();
        var errors = new List<string>();
        for (int i = 0; i < n; i++)
        {
            var p = e.Data.GetValueOrDefault("path" + i);
            var b64 = e.Data.GetValueOrDefault("lnk" + i);
            if (string.IsNullOrEmpty(p) || !string.Equals(Path.GetExtension(p), ".lnk", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(p)) { present++; continue; }
            if (string.IsNullOrEmpty(b64)) { missingData++; continue; }
            try
            {
                var dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using (var fs = new FileStream(p, FileMode.CreateNew, FileAccess.Write)) { var bytes = Convert.FromBase64String(b64); fs.Write(bytes, 0, bytes.Length); }
                restored++;
            }
            catch (UnauthorizedAccessException) { denied.Add(p); }
            catch (Exception ex) { errors.Add(Path.GetFileName(p) + ": " + ex.Message); }
        }
        if (denied.Count > 0) return (false, Loc.P("short.eng.undo.denied", denied.Count, denied.Count));
        if (errors.Count > 0) return (false, Loc.F("short.eng.undo.errors", string.Join("; ", errors.Take(3))));
        if (missingData > 0 && restored == 0 && present == 0) return (false, Loc.T("short.eng.undo.recyclebin"));
        return (true, restored > 0 ? Loc.P("short.eng.undo.restored", restored, restored) : Loc.T("short.eng.undo.present"));
    }


    // -----------------------------------------------------------------
    // Win32
    // -----------------------------------------------------------------

    const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    const uint DELETE = 0x00010000;
    const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
}

/// <summary>COM interfaces for shortcut resolution (Resolve/GetPath return an HRESULT and don't throw).</summary>
static class ShortcutsResolveCom
{
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

