using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace Tidy.Care;

// =====================================================================
// Shared infrastructure of the care tools. Every tool goes through the safety
// rules defined here: protected folders, game libraries, deleting only under an
// allowed root, and an undoable record of every change.
// =====================================================================

/// <summary>What the care views need from the main window.</summary>
public interface ICareHost
{
    Window Owner { get; }
    bool IsAdmin { get; }
    /// <summary>Asks the user, then restarts the app as administrator.</summary>
    void RequestAdmin(string reason);
    void SetStatus(string text);
    /// <summary>Scanned drive roots (the disk map tree). May be empty if the scan has not finished.</summary>
    IReadOnlyList<Node> DriveRoots { get; }
    /// <summary>Instant search index (all files; small files are kept aggregated, see Node.IsSmall).</summary>
    SearchIndex Index { get; }
    /// <summary>The disk was changed: refresh the map/search (live watching catches it anyway; this makes it faster).</summary>
    void NotifyChanged(IEnumerable<string> paths);
    /// <summary>Shows a path in the disk map.</summary>
    void ShowInMap(string path);
    /// <summary>Are the drives still being scanned (tree/index not complete yet)?</summary>
    bool DrivesScanning { get; }
}

/// <summary>Self-test entry point of a care tool (--caretest).</summary>
public interface ICareSelfTest
{
}

// ---------------------------------------------------------------------
// Protected paths
// ---------------------------------------------------------------------

public static class Protected
{
    static readonly object _lock = new();
    static List<string> _roots;   // folders that are never touched (the folder itself and everything below it)
    static List<string> _exact;   // folders that cannot be deleted themselves, but allowed operations may happen below them

    static string Norm(string p)
    {
        try { p = Path.GetFullPath(p); } catch { }
        p = LongPath(p);
        return p.TrimEnd('\\');
    }

    /// <summary>Expands 8.3 short names (C:\\PROGRA~1, USERNA~1) to long names so protected-folder comparisons don't miss anything.</summary>
    public static string LongPath(string p)
    {
        if (string.IsNullOrEmpty(p) || p.IndexOf('~') < 0) return p;
        try
        {
            var sb = new StringBuilder(1024);
            uint n = GetLongPathNameW(p, sb, (uint)sb.Capacity);
            if (n > 0 && n < sb.Capacity) return sb.ToString();
            // if the full path doesn't exist: expand the longest existing parent and append the rest
            var parent = Path.GetDirectoryName(p);
            if (parent != null && parent != p) return Path.Combine(LongPath(parent), Path.GetFileName(p));
        }
        catch { }
        return p;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint size);

    static void Build()
    {
        var roots = new List<string>();
        var exact = new List<string>();
        void R(string p) { if (!string.IsNullOrWhiteSpace(p)) roots.Add(Norm(p)); }
        void E(string p) { if (!string.IsNullOrWhiteSpace(p)) exact.Add(Norm(p)); }
        string F(Environment.SpecialFolder f) { try { return Environment.GetFolderPath(f); } catch { return null; } }

        // the user's own files
        R(F(Environment.SpecialFolder.DesktopDirectory));
        R(F(Environment.SpecialFolder.CommonDesktopDirectory));
        R(F(Environment.SpecialFolder.MyDocuments));
        R(F(Environment.SpecialFolder.MyPictures));
        R(F(Environment.SpecialFolder.MyVideos));
        R(F(Environment.SpecialFolder.MyMusic));
        R(F(Environment.SpecialFolder.CommonDocuments));
        R(F(Environment.SpecialFolder.CommonPictures));
        R(F(Environment.SpecialFolder.CommonVideos));
        R(F(Environment.SpecialFolder.CommonMusic));
        var profile = F(Environment.SpecialFolder.UserProfile);
        if (profile != null)
        {
            R(Path.Combine(profile, "Downloads"));
            R(Path.Combine(profile, "OneDrive"));
            R(Path.Combine(profile, "Saved Games"));
            R(Path.Combine(profile, "Favorites"));
            R(Path.Combine(profile, "Contacts"));
            R(Path.Combine(profile, "Links"));
            R(Path.Combine(profile, "3D Objects"));
            R(Path.Combine(profile, "source"));
            E(profile);
        }
        foreach (var od in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }) R(Environment.GetEnvironmentVariable(od));
        // game libraries
        foreach (var g in GameLibraries.Detect()) R(g);
        // this app itself
        R(AppContext.BaseDirectory);

        // system roots that cannot be deleted themselves
        foreach (var d in DriveInfo.GetDrives()) E(d.Name);
        E(F(Environment.SpecialFolder.Windows));
        E(F(Environment.SpecialFolder.System));
        E(F(Environment.SpecialFolder.ProgramFiles));
        E(F(Environment.SpecialFolder.ProgramFilesX86));
        E(F(Environment.SpecialFolder.CommonApplicationData));
        E(F(Environment.SpecialFolder.ApplicationData));
        E(F(Environment.SpecialFolder.LocalApplicationData));
        if (profile != null) E(Path.Combine(profile, "AppData"));
        E(Path.GetTempPath());
        _roots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _exact = exact.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static List<string> Roots { get { lock (_lock) { if (_roots == null) Build(); return _roots; } } }
    static List<string> Exact { get { lock (_lock) { if (_exact == null) Build(); return _exact; } } }

    /// <summary>User file / game area: this path and everything below it is never deleted or moved by any care tool.</summary>
    public static bool IsUserArea(string path)
    {
        var p = Norm(path);
        foreach (var r in Roots)
            if (p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A system root (drive root, Windows, Program Files, AppData…): never deleted itself.</summary>
    public static bool IsSystemRoot(string path)
    {
        var p = Norm(path);
        foreach (var r in Exact) if (p.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        return p.Length <= 3;
    }

    /// <summary>Does this folder contain a protected area (would deleting it take that area with it)?</summary>
    public static bool ContainsUserArea(string dir)
    {
        var p = Norm(dir) + "\\";
        foreach (var r in Roots) if ((r + "\\").StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Large system roots whose contents must never be wiped wholesale: drive root, Windows, System32, Program Files, ProgramData,
    /// Users, the user profile, AppData, AppData\Local, AppData\Roaming. A cleanup root cannot be one of these, nor a folder
    /// that CONTAINS one of them (e.g. C:\Windows\Temp is allowed, C:\Windows is not).
    /// </summary>
    public static bool IsCleanForbidden(string root)
    {
        var p = Norm(root);
        if (p.Length <= 3) return true;
        string F(Environment.SpecialFolder f) { try { return Norm(Environment.GetFolderPath(f)); } catch { return null; } }
        var big = new[]
        {
            F(Environment.SpecialFolder.Windows), F(Environment.SpecialFolder.System), F(Environment.SpecialFolder.SystemX86),
            F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86), F(Environment.SpecialFolder.CommonApplicationData),
            F(Environment.SpecialFolder.UserProfile), F(Environment.SpecialFolder.ApplicationData), F(Environment.SpecialFolder.LocalApplicationData),
            Norm(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData")),
            Norm(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "C:\\Users"),
        };
        foreach (var b in big)
        {
            if (string.IsNullOrEmpty(b)) continue;
            if (p.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;                       // the root itself
            if (b.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)) return true;            // a parent folder containing the root
        }
        return false;
    }

    /// <summary>Must this path never be deleted under any circumstances? (user area, system root, or a folder containing a protected one)</summary>
    public static bool MustNotDelete(string path) => IsUserArea(path) || IsSystemRoot(path) || ContainsUserArea(path);

    /// <summary>Personal content extensions: never deleted by cleanup (not even inside a cache folder).</summary>
    public static readonly HashSet<string> PersonalExts = new(StringComparer.OrdinalIgnoreCase)
    {
        // images
        "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "webp", "heic", "heif", "raw", "cr2", "cr3", "nef", "arw", "dng", "psd", "psb", "ai", "svg", "xcf", "kra", "clip", "ico",
        // video / audio
        "mp4", "mkv", "mov", "avi", "wmv", "webm", "m4v", "mts", "m2ts", "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "opus",
        // documents
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "pdf", "txt", "md", "rtf", "odt", "ods", "odp", "csv", "epub",
        // projects / sources / game saves
        "blend", "fbx", "obj", "max", "ma", "mb", "c4d", "spp", "sbs", "unity", "unitypackage", "prefab", "uasset", "umap", "sav", "save",
        // archives / keys
        "zip", "rar", "7z", "kdbx", "pfx", "pem", "key",
    };

    public static bool IsPersonalFile(string path)
    {
        var e = Path.GetExtension(path);
        return e.Length > 1 && PersonalExts.Contains(e[1..]);
    }

    /// <summary>For tests: rebuild the protected list from scratch.</summary>
    public static void Reset() { lock (_lock) { _roots = null; _exact = null; } }
}

// ---------------------------------------------------------------------
// Game libraries
// ---------------------------------------------------------------------

public static class GameLibraries
{
    static List<string> _cache;

    /// <summary>Installed game folders of Steam, Epic, GOG, Xbox, EA, Ubisoft, Battle.net, Riot…</summary>
    public static IReadOnlyList<string> Detect()
    {
        if (_cache != null) return _cache;
        var list = new List<string>();
        void Add(string p) { try { if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) list.Add(Path.GetFullPath(p).TrimEnd('\\')); } catch { } }

        // Steam: main folder + every library listed in libraryfolders.vdf
        try
        {
            string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            if (steam != null)
            {
                steam = steam.Replace('/', '\\');
                Add(steam);
                var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (var line in File.ReadAllLines(vdf))
                    {
                        var t = line.Trim();
                        if (!t.StartsWith("\"path\"", StringComparison.OrdinalIgnoreCase)) continue;
                        int a = t.IndexOf('"', 6), b = t.LastIndexOf('"');
                        if (a > 0 && b > a) Add(t.Substring(a + 1, b - a - 1).Replace("\\\\", "\\"));
                    }
            }
        }
        catch { }

        // Epic: install locations from the manifest files
        try
        {
            var man = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (Directory.Exists(man))
                foreach (var f in Directory.EnumerateFiles(man, "*.item"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(f));
                        if (doc.RootElement.TryGetProperty("InstallLocation", out var il)) Add(il.GetString());
                    }
                    catch { }
                }
        }
        catch { }

        // GOG, EA, Ubisoft, Battle.net, Riot registry entries
        foreach (var (key, val) in new[]
        {
            (@"SOFTWARE\WOW6432Node\GOG.com\Games", "path"),
            (@"SOFTWARE\GOG.com\Games", "path"),
            (@"SOFTWARE\WOW6432Node\Electronic Arts", "Install Dir"),
            (@"SOFTWARE\WOW6432Node\EA Games", "Install Dir"),
            (@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs", "InstallDir"),
        })
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(key);
                if (k == null) continue;
                foreach (var sub in k.GetSubKeyNames())
                {
                    using var s = k.OpenSubKey(sub);
                    Add(s?.GetValue(val) as string);
                }
            }
            catch { }
        }
        try { Add(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher", "InstallDir", null) as string); } catch { }

        // well-known folder names (at every drive root and under Program Files).
        // The Turkish name for "Games" comes right after it (matching data in Strings.tr.txt, match.care.gamefolders).
        string[] names = new[] { "SteamLibrary", "Steam", "Epic Games", "GOG Games", "GOG Galaxy", "XboxGames", "Riot Games", "EA Games", "Origin Games", "Ubisoft", "Ubisoft Game Launcher", "Battle.net", "Games" }
            .Concat(Loc.Turkish("match.care.gamefolders"))
            .Concat(new[] { "Rockstar Games", "Bethesda.net Launcher", "Amazon Games", "itch" }).ToArray();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                foreach (var n in names) Add(Path.Combine(d.Name, n));
                foreach (var pf in new[] { "Program Files", "Program Files (x86)" })
                    foreach (var n in names) Add(Path.Combine(d.Name, pf, n));
                // game root of the Xbox app
                if (File.Exists(Path.Combine(d.Name, ".GamingRoot"))) Add(Path.Combine(d.Name, "XboxGames"));
            }
            catch { }
        }
        _cache = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return _cache;
    }

    /// <summary>Is the path inside a game library?</summary>
    public static bool Contains(string path)
    {
        string p;
        try { p = Path.GetFullPath(path).TrimEnd('\\'); } catch { return false; }
        foreach (var g in Detect())
            if (p.Equals(g, StringComparison.OrdinalIgnoreCase) || p.StartsWith(g + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

// ---------------------------------------------------------------------
// Safe delete: only under an allowed root, without following links
// ---------------------------------------------------------------------

public sealed class CleanResult
{
    public long Bytes;
    public int Files;
    public int Skipped;          // locked, read-only, personal extension or protected
    public int Dirs;             // deleted empty folders
    public readonly List<string> Errors = new();
}

public static class SafeDelete
{
    /// <summary>
    /// PERMANENTLY deletes the files under <paramref name="root"/> that are older than <paramref name="olderThanUtc"/>.
    /// Rules: the root cannot be a protected area; link (junction/symlink) folders are not entered; every file's
    /// real path must be inside the root; personal extensions, read-only, system and locked files are skipped.
    /// With <paramref name="dryRun"/> nothing is deleted; files are only counted.
    /// </summary>
    public static CleanResult CleanFolder(string root, DateTime olderThanUtc, bool dryRun, CancellationToken ct, Func<string, bool> fileFilter = null, bool removeEmptyDirs = true, Action<string> onDeleted = null)
    {
        var res = new CleanResult();
        string r;
        try { r = Path.GetFullPath(root).TrimEnd('\\'); } catch { res.Errors.Add(Loc.F("care.common.err.invalid_path", root)); return res; }
        if (!Directory.Exists(r)) return res;
        if (r.Length <= 3 || Protected.IsUserArea(r) || Protected.ContainsUserArea(r) || Protected.IsCleanForbidden(r))
        { res.Errors.Add(Loc.F("care.common.err.protected", r)); return res; }
        try { if ((File.GetAttributes(r) & FileAttributes.ReparsePoint) != 0) { res.Errors.Add(Loc.F("care.common.err.link", r)); return res; } }
        catch { return res; }

        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(r);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = stack.Pop();
            if (d != r) dirs.Add(d);
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(d).ToList(); }
            catch { res.Skipped++; continue; }
            foreach (var e in entries)
            {
                FileAttributes a;
                try { a = File.GetAttributes(e); } catch { res.Skipped++; continue; }
                if ((a & FileAttributes.Directory) != 0)
                {
                    if ((a & FileAttributes.ReparsePoint) != 0) { res.Skipped++; continue; } // don't follow links
                    if (Protected.IsUserArea(e)) { res.Skipped++; continue; }
                    stack.Push(e);
                    continue;
                }
                if ((a & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) { res.Skipped++; continue; }
                if (!IsInside(e, r) || Protected.IsUserArea(e) || Protected.IsPersonalFile(e)) { res.Skipped++; continue; }
                if (fileFilter != null && !fileFilter(e)) { res.Skipped++; continue; }
                long len; DateTime lw;
                try { var fi = new FileInfo(e); len = fi.Length; lw = fi.LastWriteTimeUtc; if (fi.CreationTimeUtc > lw) lw = fi.CreationTimeUtc; }
                catch { res.Skipped++; continue; }
                if (lw > olderThanUtc) { res.Skipped++; continue; }
                if (dryRun) { res.Files++; res.Bytes += len; continue; }
                try { File.Delete(e); res.Files++; res.Bytes += len; onDeleted?.Invoke(e); }
                catch { res.Skipped++; } // in use: skip
            }
        }
        if (!dryRun && removeEmptyDirs)
        {
            // remove subfolders left empty, deepest first (the root itself stays)
            foreach (var d in dirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (!IsInside(d, r) || Protected.MustNotDelete(d)) continue;
                    if (!Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d, false); res.Dirs++; }
                }
                catch { }
            }
        }
        return res;
    }

    /// <summary>Is the path really inside the root (no escaping via ..)?</summary>
    public static bool IsInside(string path, string root)
    {
        try
        {
            var p = Path.GetFullPath(path).TrimEnd('\\');
            var r = Path.GetFullPath(root).TrimEnd('\\');
            return p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Moves files/folders to the Recycle Bin (refuses protected ones). Returns the ones moved successfully.</summary>
    public static List<string> Recycle(Window owner, IEnumerable<string> paths, bool allowUserArea = false)
    {
        var ok = paths.Where(p => !Protected.IsSystemRoot(p) && !Protected.ContainsUserArea(p) && (allowUserArea || !Protected.IsUserArea(p)) && FileOps.Exists(p)).ToList();
        if (ok.Count == 0) return ok;
        FileOps.Delete(owner, ok, recycle: true, out _);
        return ok.Where(p => !FileOps.Exists(p)).ToList();
    }
}

// ---------------------------------------------------------------------
// Change history (undo)
// ---------------------------------------------------------------------

public sealed class ChangeEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Time { get; set; } = DateTime.Now;
    public string Module { get; set; } = "";        // tool id: "Startup", "Cleanup"…
    public string Title { get; set; } = "";         // shown text, in the language active when it was recorded
    public string Detail { get; set; } = "";
    /// <summary>Undo kind ("" = cannot be undone, informational only).</summary>
    public string UndoKind { get; set; } = "";
    public Dictionary<string, string> Data { get; set; } = new();
    public bool Undone { get; set; }
}

public static class ChangeLog
{
    static readonly object _lock = new();
    static List<ChangeEntry> _items;
    static readonly Dictionary<string, Func<ChangeEntry, (bool ok, string msg)>> _undo = new();
    static string FilePath => Path.Combine(Settings.Dir, "changes.json");
    /// <summary>Legacy (Turkish) history file name used before 0.0.1; read when changes.json does not exist yet. Keep as is.</summary>
    static string LegacyFilePath => Path.Combine(Settings.Dir, LegacyNames.ChangesFile);

    /// <summary>Can be redirected to another file so tests don't write to the real history.</summary>
    public static string OverridePath;

    public static event Action Changed;

    static string PathNow => OverridePath ?? FilePath;

    static List<ChangeEntry> Items
    {
        get
        {
            if (_items != null) return _items;
            try
            {
                var path = File.Exists(PathNow) ? PathNow : OverridePath == null && File.Exists(LegacyFilePath) ? LegacyFilePath : null;
                _items = path != null ? JsonSerializer.Deserialize<List<ChangeEntry>>(File.ReadAllText(path)) ?? new() : new();
                foreach (var e in _items) if (e.Module != null && LegacyNames.Modules.TryGetValue(e.Module, out var m)) e.Module = m;
            }
            catch { _items = new(); }
            return _items;
        }
    }

    public static IReadOnlyList<ChangeEntry> All { get { lock (_lock) return Items.OrderByDescending(x => x.Time).ToList(); } }

    public static void Record(ChangeEntry e)
    {
        lock (_lock)
        {
            Items.Add(e);
            if (Items.Count > 2000) Items.RemoveRange(0, Items.Count - 2000);
            Save();
        }
        Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathNow)!);
            File.WriteAllText(PathNow, JsonSerializer.Serialize(Items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>Registers an undo kind (each tool registers its own kinds at startup).</summary>
    public static void RegisterUndo(string kind, Func<ChangeEntry, (bool ok, string msg)> handler) { lock (_lock) _undo[kind] = handler; }

    public static bool CanUndo(ChangeEntry e) { EnsureModules(); lock (_lock) return !e.Undone && e.UndoKind.Length > 0 && _undo.ContainsKey(e.UndoKind); }

    public static (bool ok, string msg) Undo(ChangeEntry e)
    {
        EnsureModules();
        Func<ChangeEntry, (bool, string)> h;
        lock (_lock) { if (e.Undone) return (false, Loc.T("care.common.undo.already")); if (!_undo.TryGetValue(e.UndoKind, out h)) return (false, Loc.T("care.common.undo.cannot")); }
        (bool ok, string msg) r;
        try { r = h(e); } catch (Exception ex) { r = (false, ex.Message); }
        if (r.ok) lock (_lock) { e.Undone = true; Save(); }
        Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
        return r;
    }

    static ChangeLog()
    {
        RegisterUndo(RegBackup.Kind, RegBackup.UndoEntry);
    }

    static bool _modulesReady;
    /// <summary>
    /// Runs the static constructors of all tools (Tidy.Care.*Engine), so each tool registers its own undo
    /// kind via ChangeLog.RegisterUndo. The history view and undo call this first.
    /// A tool that registers an undo kind must do so in the STATIC CONSTRUCTOR of its Engine class.
    /// </summary>
    public static void EnsureModules()
    {
        if (_modulesReady) return;
        _modulesReady = true;
        foreach (var t in typeof(ChangeLog).Assembly.GetTypes())
            if (t.Namespace == "Tidy.Care" && t.Name.EndsWith("Engine") && t.IsClass)
                try { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(t.TypeHandle); } catch { }
    }
}

// ---------------------------------------------------------------------
// Registry value backup (for undoable changes)
// ---------------------------------------------------------------------

public static class RegBackup
{
    public const string Kind = "RegistryValue";

    static RegistryKey Hive(string name) => name switch
    {
        "HKCU" => Registry.CurrentUser,
        "HKLM" => Registry.LocalMachine,
        _ => throw new ArgumentException(Loc.F("care.common.reg.unknown_hive", name)),
    };

    /// <summary>Backs up the current state of a value (or records that it does not exist); stored in ChangeEntry.Data.</summary>
    public static Dictionary<string, string> Capture(string hive, string key, string name, RegistryView view = RegistryView.Default)
    {
        var d = new Dictionary<string, string> { ["hive"] = hive, ["key"] = key, ["name"] = name, ["view"] = view.ToString() };
        using var root = RegistryKey.OpenBaseKey(hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, view);
        using var k = root.OpenSubKey(key);
        if (k == null || k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not object v) { d["exists"] = "0"; return d; }
        var kind = k.GetValueKind(name);
        d["exists"] = "1";
        d["kind"] = kind.ToString();
        d["data"] = kind switch
        {
            RegistryValueKind.Binary => Convert.ToBase64String((byte[])v),
            RegistryValueKind.MultiString => JsonSerializer.Serialize((string[])v),
            RegistryValueKind.DWord => ((int)v).ToString(),
            RegistryValueKind.QWord => ((long)v).ToString(),
            _ => v.ToString(),
        };
        return d;
    }

    /// <summary>Restores the backed-up state (deletes the value if it did not exist).</summary>
    public static void Restore(Dictionary<string, string> d)
    {
        var view = Enum.TryParse<RegistryView>(d.GetValueOrDefault("view"), out var v) ? v : RegistryView.Default;
        using var root = RegistryKey.OpenBaseKey(d["hive"] == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, view);
        if (d.GetValueOrDefault("exists") != "1")
        {
            using var k0 = root.OpenSubKey(d["key"], true);
            k0?.DeleteValue(d["name"], false);
            return;
        }
        using var k = root.CreateSubKey(d["key"], true);
        var kind = Enum.Parse<RegistryValueKind>(d["kind"]);
        var data = d["data"];
        object val = kind switch
        {
            RegistryValueKind.Binary => Convert.FromBase64String(data),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(data),
            RegistryValueKind.DWord => int.Parse(data),
            RegistryValueKind.QWord => long.Parse(data),
            _ => data,
        };
        k.SetValue(d["name"], val, kind);
    }

    internal static (bool, string) UndoEntry(ChangeEntry e)
    {
        Restore(e.Data);
        return (true, Loc.T("care.common.reg.restored"));
    }
}

// ---------------------------------------------------------------------
// Running processes (PowerShell, tools)
// ---------------------------------------------------------------------

public static class Proc
{
    /// <summary>Runs a program hidden and collects its output. Kills the process on timeout.</summary>
    public static async Task<(int exit, string output, string error)> RunAsync(string exe, string args, int timeoutMs = 60000, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = new Process { StartInfo = psi };
        var so = new StringBuilder(); var se = new StringBuilder();
        p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (se) se.AppendLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, so.ToString(), Loc.T("care.common.timeout")); }
        return (p.ExitCode, so.ToString(), se.ToString());
    }

    /// <summary>Runs a PowerShell command (no profile, UTF-8 output).</summary>
    public static Task<(int exit, string output, string error)> PowerShellAsync(string command, int timeoutMs = 60000, CancellationToken ct = default)
    {
        var full = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; " + command;
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        return RunAsync("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + enc, timeoutMs, ct);
    }
}

// ---------------------------------------------------------------------
// Command line and file info
// ---------------------------------------------------------------------

public static class CmdLine
{
    /// <summary>Extracts the path of the executable from a command line (quoted or unquoted; environment variables are expanded).</summary>
    public static string ExtractExe(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            int e = cmd.IndexOf('"', 1);
            return e > 1 ? cmd.Substring(1, e - 1) : cmd.Trim('"');
        }
        // unquoted: try paths that contain spaces ("C:\Program Files\X\a.exe -x")
        var parts = cmd.Split(' ');
        for (int i = parts.Length; i >= 1; i--)
        {
            var cand = string.Join(' ', parts, 0, i);
            if (File.Exists(cand)) return cand;
            // a folder name may contain a dot ("App 2.0\\prog"): if the extension isn't .exe, also try appending .exe
            if (!cand.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(cand + ".exe")) return cand + ".exe";
        }
        var first = parts[0];
        int comma = first.IndexOf(',');
        if (comma > 0) first = first[..comma];
        // name only (rundll32.exe): look in System32
        if (!first.Contains('\\'))
        {
            var sys = Path.Combine(Environment.SystemDirectory, first);
            if (File.Exists(sys)) return sys;
            if (File.Exists(sys + ".exe")) return sys + ".exe";
        }
        return first;
    }
}

public static class FileMeta
{
    /// <summary>The file's publisher (company name from its version info); "" if none.</summary>
    public static string Publisher(string path)
    {
        try { if (path != null && File.Exists(path)) return FileVersionInfo.GetVersionInfo(path).CompanyName?.Trim() ?? ""; }
        catch { }
        return "";
    }

    public static string Description(string path)
    {
        try { if (path != null && File.Exists(path)) return FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; }
        catch { }
        return "";
    }

    public static bool IsMicrosoft(string publisher) => publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
}

// ---------------------------------------------------------------------
// Resolving .lnk shortcuts (IShellLinkW)
// ---------------------------------------------------------------------

public static class ShellLink
{
    /// <summary>Reads the shortcut's target, arguments and working folder. For MSI "advertised" shortcuts the target comes back empty.</summary>
    public static (string target, string args, string workDir) Read(string lnkPath)
    {
        object o = null;
        try
        {
            o = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!);
            ((IPersistFile)o).Load(lnkPath, 0);
            var link = (IShellLinkW)o;
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0x4 /* SLGP_RAWPATH */);
            string target = Environment.ExpandEnvironmentVariables(sb.ToString());
            sb.Clear(); link.GetArguments(sb, sb.Capacity);
            string args = sb.ToString();
            sb.Clear(); link.GetWorkingDirectory(sb, sb.Capacity);
            return (target, args, sb.ToString());
        }
        catch { return (null, null, null); }
        finally { if (o != null) Marshal.ReleaseComObject(o); }
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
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
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
