using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Tidy.Care;

// =====================================================================
// Safe cleanup engine.
// Only touches known places that are recreated automatically (allow list).
// It never goes "junk hunting" across the disk. Every deletion goes through SafeDelete.CleanFolder:
// protected areas / game libraries / link folders / personal extensions /
// read-only / locked files are skipped.
// =====================================================================

/// <summary>Base folders the cleanup looks at. Redirected into a sandbox in tests.</summary>
public sealed class CleanerPaths
{
    public string Temp, WinDir, LocalAppData, AppData, ProgramData, LocalLow, ReportDir;
    /// <summary>Is this the real system? If false, the Delivery Optimization command and the Recycle Bin are never run.</summary>
    public bool Live;
    /// <summary>Is a process name (without extension) running? Tests pass a fake implementation.</summary>
    public Func<string, bool> IsProcessRunning = CleanerEngine.ProcessRunning;

    public static CleanerPaths Real()
    {
        string F(Environment.SpecialFolder f) { try { return Environment.GetFolderPath(f); } catch { return null; } }
        var profile = F(Environment.SpecialFolder.UserProfile);
        return new CleanerPaths
        {
            // %TEMP% may come as a short (8.3) name (C:\Users\USERNA~1\…): protected-area comparisons use the long name
            Temp = CleanerEngine.LongPath(Path.GetTempPath()),
            WinDir = F(Environment.SpecialFolder.Windows),
            LocalAppData = F(Environment.SpecialFolder.LocalApplicationData),
            AppData = F(Environment.SpecialFolder.ApplicationData),
            ProgramData = F(Environment.SpecialFolder.CommonApplicationData),
            LocalLow = profile == null ? null : Path.Combine(profile, "AppData", "LocalLow"),
            ReportDir = Settings.Dir,
            Live = true,
        };
    }
}

public enum CleanKind { Files, DeliveryOptimization, RecycleBin }

/// <summary>A single root of a category (a folder or a single file).</summary>
public sealed class CleanTarget
{
    public string Root;
    /// <summary>The root is not a folder but a single file with a known full path (e.g. C:\Windows\MEMORY.DMP).</summary>
    public bool SingleFile;
    public bool Admin;
    /// <summary>Browser name (for the is-it-open check), otherwise null.</summary>
    public string Group;
    public string[] Processes;
    public Func<string, bool> Filter;
    /// <summary>The root must be named like a temp folder (if TEMP mistakenly points to a data folder, it is not touched).</summary>
    public bool TempLike;

    // last measurement
    public long Bytes;
    public int Files;
    public bool Denied, Blocked, Refused;
    /// <summary>The root does not exist on disk (set together with Refused; not counted as a safety refusal).</summary>
    public bool Missing;
    /// <summary>Reason for the refusal shown on screen (in the selected language); not used for decisions.</summary>
    public string RefuseReason;
}

/// <summary>Cleanup category: name, explanation, default selection, roots, age rule and last measurement.</summary>
public sealed class CleanCategory
{
    public string Key, Name, Explain, Glyph;
    public CleanKind Kind = CleanKind.Files;
    /// <summary>0 = no age rule; otherwise files changed/created in the last N days are kept.</summary>
    public int MinAgeDays;
    /// <summary>Selected by default, regardless of admin rights? (false: GPU cache, Recycle Bin)</summary>
    public bool Recommended = true;
    public readonly List<CleanTarget> Targets = new();

    /// <summary>All roots require admin rights.</summary>
    public bool AdminOnly => Kind == CleanKind.DeliveryOptimization || (Targets.Count > 0 && Targets.All(t => t.Admin));
    public bool DefaultOn(bool isAdmin) => Recommended && (isAdmin || !AdminOnly);

    // ---- last measurement (filled by Measure) ----
    public bool Measured;
    public long Bytes;            // can be cleaned now
    public long Files;
    public long AdminBytes;       // can additionally be cleaned with admin rights
    public long BlockedBytes;     // on hold because browsers are open
    public bool Unknown;          // size could not be measured (no permission)
    /// <summary>Recycle Bin: number of items the user confirmed (-1 = no confirmation → not emptied).</summary>
    public long ConfirmedItems = -1;
    public readonly List<string> Notes = new();
    public readonly List<string> BlockedGroups = new();
}

public sealed class CategoryResult
{
    public CleanCategory Category;
    public long Bytes;
    public long Files;
    public int InUse;             // could not be deleted because in use
    public int Dirs;
    public bool Ran;
    /// <summary>Cancelled: the numbers only show what was done up to that point.</summary>
    public bool Cancelled;
    public readonly List<string> Notes = new();
    public readonly List<string> Roots = new();
}

public static partial class CleanerEngine
{
    /// <summary>Tool id stored in the change history (shown translated in History).</summary>
    public const string Module = "Cleanup";

    // ---------------------------------------------------------------
    // Category definitions
    // ---------------------------------------------------------------

    static readonly (string name, string[] procs, bool roaming, string rel)[] Chromium =
    {
        ("Chrome",   new[] { "chrome" },  false, @"Google\Chrome\User Data"),
        ("Edge",     new[] { "msedge" },  false, @"Microsoft\Edge\User Data"),
        ("Brave",    new[] { "brave" },   false, @"BraveSoftware\Brave-Browser\User Data"),
        ("Vivaldi",  new[] { "vivaldi" }, false, @"Vivaldi\User Data"),
        ("Opera",    new[] { "opera" },   true,  @"Opera Software\Opera Stable"),
        ("Opera",    new[] { "opera" },   false, @"Opera Software\Opera Stable"),
        ("Opera GX", new[] { "opera" },   true,  @"Opera Software\Opera GX Stable"),
        ("Opera GX", new[] { "opera" },   false, @"Opera Software\Opera GX Stable"),
    };

    /// <summary>Caches under a Chromium profile folder (NEVER cookies, history, passwords, Local Storage, IndexedDB, sessions, extensions).</summary>
    static readonly string[] ChromiumProfileCaches = { @"Cache\Cache_Data", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache" };
    /// <summary>Shared shader caches in the "User Data" root.</summary>
    static readonly string[] ChromiumRootCaches = { "ShaderCache", "GrShaderCache", "GraphiteDawnCache", "GPUPersistentCache" };

    static bool IsDmp(string p) => p.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase);

    static string C(params string[] parts)
    {
        if (parts.Any(string.IsNullOrEmpty)) return null;
        return Path.Combine(parts);
    }

    /// <summary>Builds all categories for the given base folders (order = on-screen order).</summary>
    public static List<CleanCategory> Build(CleanerPaths p)
    {
        var list = new List<CleanCategory>();
        void T(CleanCategory c, string root, bool admin = false, Func<string, bool> filter = null, bool single = false, string group = null, string[] procs = null, bool tempLike = false)
        {
            if (string.IsNullOrEmpty(root)) return;
            c.Targets.Add(new CleanTarget { Root = LongPath(root), Admin = admin, Filter = filter, SingleFile = single, Group = group, Processes = procs, TempLike = tempLike });
        }

        // 1 — user temporary files
        var temp = new CleanCategory { Key = "UserTemp", Name = Loc.T("cleaner.eng.usertemp.name"), Glyph = "\uE7C3", MinAgeDays = 2,
            Explain = Loc.T("cleaner.eng.usertemp.explain") };
        // if TEMP points to Windows\Temp, that folder is handled under "Windows temporary files" (with admin rights)
        var winTemp = C(p.WinDir, "Temp");
        if (!(p.Temp != null && winTemp != null && string.Equals(Norm(p.Temp), Norm(winTemp), StringComparison.OrdinalIgnoreCase)))
            T(temp, p.Temp, tempLike: true);
        list.Add(temp);

        // 2 — Windows temporary files
        var wtemp = new CleanCategory { Key = "WinTemp", Name = Loc.T("cleaner.eng.wintemp.name"), Glyph = "\uE770", MinAgeDays = 2,
            Explain = Loc.T("cleaner.eng.wintemp.explain") };
        T(wtemp, C(p.WinDir, "Temp"), admin: true);
        list.Add(wtemp);

        // 3 — browser caches
        var br = new CleanCategory { Key = "Browsers", Name = Loc.T("cleaner.eng.browsers.name"), Glyph = "\uE774",
            Explain = Loc.T("cleaner.eng.browsers.explain") };
        foreach (var (name, procs, roaming, rel) in Chromium)
        {
            var baseDir = C(roaming ? p.AppData : p.LocalAppData, rel);
            if (baseDir == null || !Directory.Exists(baseDir) || IsReparse(baseDir)) continue;
            // profile folders: the root itself (Opera) + real profiles (Default, Profile 1, Guest Profile…;
            // marker: contains a "Preferences" file). Shared folders like ShaderCache are not profiles.
            var profiles = new List<string> { baseDir };
            try { profiles.AddRange(Directory.EnumerateDirectories(baseDir).Where(d => !IsReparse(d) && IsChromiumProfile(d))); } catch { }
            foreach (var prof in profiles)
                foreach (var sub in ChromiumProfileCaches)
                {
                    var d = Path.Combine(prof, sub);
                    if (Directory.Exists(d)) T(br, d, group: name, procs: procs);
                }
            foreach (var sub in ChromiumRootCaches)
            {
                var d = Path.Combine(baseDir, sub);
                if (Directory.Exists(d)) T(br, d, group: name, procs: procs);
            }
        }
        var ffProfiles = C(p.LocalAppData, @"Mozilla\Firefox\Profiles");
        if (ffProfiles != null && Directory.Exists(ffProfiles) && !IsReparse(ffProfiles))
        {
            try
            {
                foreach (var prof in Directory.EnumerateDirectories(ffProfiles))
                {
                    var d = Path.Combine(prof, "cache2");
                    if (!IsReparse(prof) && Directory.Exists(d)) T(br, d, group: "Firefox", procs: new[] { "firefox" });
                }
            }
            catch { }
        }
        // don't add the same root twice
        Dedupe(br);
        list.Add(br);

        // 4 — Windows Update download leftovers
        var wu = new CleanCategory { Key = "WinUpdate", Name = Loc.T("cleaner.eng.winupdate.name"), Glyph = "\uE895", MinAgeDays = 10,
            Explain = Loc.T("cleaner.eng.winupdate.explain") };
        T(wu, C(p.WinDir, @"SoftwareDistribution\Download"), admin: true);
        list.Add(wu);

        // 5 — error reports
        var wer = new CleanCategory { Key = "ErrorReports", Name = Loc.T("cleaner.eng.errorreports.name"), Glyph = "\uE783",
            Explain = Loc.T("cleaner.eng.errorreports.explain") };
        T(wer, C(p.LocalAppData, @"Microsoft\Windows\WER"));
        T(wer, C(p.ProgramData, @"Microsoft\Windows\WER\ReportArchive"), admin: true);
        T(wer, C(p.ProgramData, @"Microsoft\Windows\WER\ReportQueue"), admin: true);
        list.Add(wer);

        // 6 — crash dumps (.dmp only)
        var dmp = new CleanCategory { Key = "CrashDumps", Name = Loc.T("cleaner.eng.crashdumps.name"), Glyph = "\uE7BA",
            Explain = Loc.T("cleaner.eng.crashdumps.explain") };
        T(dmp, C(p.LocalAppData, "CrashDumps"), filter: IsDmp);
        T(dmp, C(p.WinDir, "Minidump"), admin: true, filter: IsDmp);
        T(dmp, C(p.WinDir, "MEMORY.DMP"), admin: true, single: true);   // single file: %WINDIR% is never cleaned wholesale
        list.Add(dmp);

        // 7 — Delivery Optimization cache (only via Windows' own command)
        var dov = new CleanCategory { Key = "DeliveryOpt", Name = Loc.T("cleaner.eng.deliveryopt.name"), Glyph = "\uE896", Kind = CleanKind.DeliveryOptimization,
            Explain = Loc.T("cleaner.eng.deliveryopt.explain") };
        T(dov, C(p.WinDir, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"), admin: true);
        list.Add(dov);

        // 8 — graphics card shader caches (off by default)
        var gpu = new CleanCategory { Key = "ShaderCache", Name = Loc.T("cleaner.eng.shadercache.name"), Glyph = "\uE7FC", Recommended = false,
            Explain = Loc.T("cleaner.eng.shadercache.explain") };
        T(gpu, C(p.LocalAppData, "D3DSCache"));
        T(gpu, C(p.LocalAppData, @"NVIDIA\DXCache"));
        T(gpu, C(p.LocalAppData, @"NVIDIA\GLCache"));
        T(gpu, C(p.LocalLow, @"NVIDIA\PerDriverVersion\DXCache"));
        T(gpu, C(p.LocalLow, @"NVIDIA\PerDriverVersion\GLCache"));
        T(gpu, C(p.LocalAppData, @"AMD\DxCache"));
        T(gpu, C(p.LocalAppData, @"AMD\DxcCache"));
        T(gpu, C(p.LocalAppData, @"AMD\VkCache"));
        list.Add(gpu);

        // 9 — Recycle Bin (off by default, separate confirmation)
        var rb = new CleanCategory { Key = "RecycleBin", Name = Loc.T("cleaner.eng.recyclebin.name"), Glyph = "\uE74D", Kind = CleanKind.RecycleBin, Recommended = false,
            Explain = Loc.T("cleaner.eng.recyclebin.explain") };
        list.Add(rb);

        return list;
    }

    static bool IsChromiumProfile(string dir)
    {
        var n = Path.GetFileName(dir);
        if (n.Equals("Default", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)) return true;
        try { return File.Exists(Path.Combine(dir, "Preferences")); } catch { return false; }
    }

    /// <summary>No root twice and no root inside another root (avoids double counting).</summary>
    static void Dedupe(CleanCategory c)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        c.Targets.RemoveAll(t => !seen.Add(Norm(t.Root)));
        var roots = c.Targets.Select(t => Norm(t.Root)).ToList();
        c.Targets.RemoveAll(t => roots.Any(r => SafeDelete.IsInside(t.Root, r)));
    }

    static string Norm(string p) { try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p; } }

    // ---------------------------------------------------------------
    // Safety checks
    // ---------------------------------------------------------------

    static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetLongPathNameW")]
    static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint len);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetShortPathNameW")]
    static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint len);

    /// <summary>Expands 8.3 short names (USERNA~1) to long names; protected-area comparisons work on long names.</summary>
    public static string LongPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOf('~') < 0) return path;
        try
        {
            var sb = new StringBuilder(1024);
            uint n = GetLongPathName(path, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }
        catch { return path; }
    }

    static readonly System.Text.RegularExpressions.Regex TempName =
        new(@"^(temp|tmp|temporary)([^a-z].*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Is the path's folder name a temp folder name (Temp, TMP, Temp\2 …), rather than a data folder like "D:\Projects"?</summary>
    public static bool LooksLikeTemp(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var segs = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 2) return false;                       // drive root
        if (TempName.IsMatch(segs[^1])) return true;             // …\Temp, D:\TMP
        // remote desktop session: …\Temp\2
        return segs.Length >= 3 && segs[^1].All(char.IsDigit) && TempName.IsMatch(segs[^2]);
    }

    /// <summary>Can the target root be cleaned right now? (root check + temp folder name rule)</summary>
    static bool TargetOk(CleanTarget t, out string why)
    {
        if (t.TempLike && !LooksLikeTemp(t.Root)) { why = Loc.T("cleaner.eng.reason.temp_unusual"); return false; }
        return CheckRoot(t.Root, out why);
    }

    /// <summary>
    /// Can the root be cleaned? Protected areas, game libraries, large system roots and roots with a link (junction/symlink)
    /// in their path are refused — with a link, the real target may be somewhere else.
    /// </summary>
    public static bool CheckRoot(string root, out string why)
    {
        why = null;
        string r;
        try { r = LongPath(Path.GetFullPath(root)).TrimEnd('\\'); } catch { why = Loc.T("cleaner.eng.reason.invalid_path"); return false; }
        if (r.Length <= 3) { why = Loc.T("cleaner.eng.reason.drive_root"); return false; }
        if (Protected.IsUserArea(r) || Protected.ContainsUserArea(r)) { why = Loc.T("cleaner.eng.reason.protected"); return false; }
        if (Protected.IsCleanForbidden(r)) { why = Loc.T("cleaner.eng.reason.system_root"); return false; }
        if (GameLibraries.Contains(r)) { why = Loc.T("cleaner.eng.reason.game_library"); return false; }
        // neither the root nor its parent folders may be links
        try
        {
            var d = new DirectoryInfo(r);
            while (d != null && d.Parent != null)
            {
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) { why = Loc.T("cleaner.eng.reason.link_folder"); return false; }
                d = d.Parent;
            }
        }
        catch { why = Loc.T("cleaner.eng.reason.unreadable"); return false; }
        return true;
    }

    /// <summary>Real process check (read-only).</summary>
    public static bool ProcessRunning(string name)
    {
        try
        {
            var ps = Process.GetProcessesByName(name);
            bool any = ps.Length > 0;
            foreach (var x in ps) x.Dispose();
            return any;
        }
        catch { return false; }
    }

    static bool Blocked(CleanTarget t, CleanerPaths p) => t.Processes != null && t.Processes.Any(p.IsProcessRunning);

    static DateTime Cutoff(CleanCategory c) => c.MinAgeDays > 0 ? DateTime.UtcNow.AddDays(-c.MinAgeDays) : DateTime.MaxValue;

    /// <summary>Can the folder be listed (false if access is denied)?</summary>
    static bool CanList(string dir)
    {
        try { using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator(); e.MoveNext(); return true; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    // ---------------------------------------------------------------
    // Measuring (nothing is deleted)
    // ---------------------------------------------------------------

    /// <summary>Measures the category with a dry run. Writes or deletes nothing.</summary>
    public static void Measure(CleanCategory c, CleanerPaths p, bool isAdmin, CancellationToken ct)
    {
        c.Bytes = c.Files = c.AdminBytes = c.BlockedBytes = 0;
        c.Unknown = false;
        c.Notes.Clear();
        c.BlockedGroups.Clear();

        if (c.Kind == CleanKind.RecycleBin)
        {
            var (size, items, ok) = RecycleBinInfo();
            c.Bytes = size; c.Files = items; c.Unknown = !ok;
            c.Measured = true;
            return;
        }

        int denied = 0;
        foreach (var t in c.Targets)
        {
            ct.ThrowIfCancellationRequested();
            t.Bytes = 0; t.Files = 0; t.Denied = t.Blocked = t.Refused = t.Missing = false; t.RefuseReason = null;
            MeasureTarget(c, t, ct);
            if (t.Refused) continue;
            if (t.Denied) { denied++; continue; }
            if (t.Admin && !isAdmin) { c.AdminBytes += t.Bytes; continue; }
            if (Blocked(t, p))
            {
                t.Blocked = true;
                c.BlockedBytes += t.Bytes;
                if (t.Group != null && !c.BlockedGroups.Contains(t.Group)) c.BlockedGroups.Add(t.Group);
                continue;
            }
            c.Bytes += t.Bytes; c.Files += t.Files;
        }

        if (c.Kind == CleanKind.DeliveryOptimization)
        {
            // cleaned by a command: the measurement is informational only; if unreadable, the size is unknown
            if (!isAdmin) { c.AdminBytes = c.Bytes + c.AdminBytes; c.Bytes = 0; }
            if (denied > 0 || c.Targets.All(t => t.Denied || t.Refused)) c.Unknown = true;
        }
        else if (denied > 0 && !isAdmin && c.Targets.Where(t => t.Denied).All(t => t.Admin))
        {
            // unreadable only because of permissions: measured with admin rights
            if (c.AdminOnly) c.Unknown = true;
        }
        else if (denied > 0)
            c.Notes.Add(Loc.T("cleaner.eng.note.some_unreadable"));

        if (c.BlockedGroups.Count > 0)
            c.Notes.Add(c.BlockedBytes > 0
                ? Loc.P("cleaner.eng.note.blocked_size", c.BlockedGroups.Count, JoinList(c.BlockedGroups), Fmt.Size(c.BlockedBytes))
                : Loc.P("cleaner.eng.note.blocked", c.BlockedGroups.Count, JoinList(c.BlockedGroups)));
        if (c.Targets.Any(t => t.Refused && !t.Missing))
            c.Notes.Add(Loc.F("cleaner.eng.note.refused", string.Join(", ", c.Targets.Where(t => t.Refused && !t.Missing).Select(t => t.RefuseReason).Distinct())));
        c.Measured = true;
    }

    static void MeasureTarget(CleanCategory c, CleanTarget t, CancellationToken ct)
    {
        if (t.SingleFile)
        {
            try
            {
                var fi = new FileInfo(t.Root);
                if (!fi.Exists) return;
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) { t.Refused = true; t.RefuseReason = Loc.T("cleaner.eng.reason.link"); return; }
                t.Bytes = fi.Length; t.Files = 1;
            }
            catch (UnauthorizedAccessException) { t.Denied = true; }
            catch { }
            return;
        }
        if (!Directory.Exists(t.Root)) { t.Refused = true; t.Missing = true; t.RefuseReason = Loc.T("cleaner.eng.reason.missing"); return; }
        if (!TargetOk(t, out var why)) { t.Refused = true; t.RefuseReason = why; return; }
        if (!CanList(t.Root)) { t.Denied = true; return; }
        var r = SafeDelete.CleanFolder(t.Root, Cutoff(c), dryRun: true, ct, t.Filter);
        if (r.Errors.Count > 0) { t.Refused = true; t.RefuseReason = Loc.T("cleaner.eng.reason.protected"); return; }
        t.Bytes = r.Bytes; t.Files = r.Files;
    }

    // ---------------------------------------------------------------
    // Cleaning
    // ---------------------------------------------------------------

    /// <summary>
    /// Cleans the category. Each root is re-checked right before the operation (protection, links, is a browser open).
    /// Roots that need admin rights are skipped without them. <paramref name="onDeleted"/> receives the path of every deleted file.
    /// </summary>
    public static async Task<CategoryResult> CleanAsync(CleanCategory c, CleanerPaths p, bool isAdmin, Action<string> onDeleted, CancellationToken ct)
    {
        var res = new CategoryResult { Category = c };
        switch (c.Kind)
        {
            case CleanKind.RecycleBin:
            {
                // only the content the user just confirmed is emptied: if there is no confirmation, or new items were added
                // to the bin in the meantime (another deletion, Explorer…), nothing is done
                long confirmed = c.ConfirmedItems;
                c.ConfirmedItems = -1;   // a confirmation can be used only once
                if (confirmed < 0) { res.Notes.Add(Loc.T("cleaner.eng.rb.not_confirmed")); return res; }
                if (!p.Live) { res.Notes.Add(Loc.T("cleaner.eng.rb.test_mode")); return res; }
                if (ct.IsCancellationRequested) { res.Cancelled = true; return res; }
                await Task.Run(() =>
                {
                    var (size, items, ok) = RecycleBinInfo();
                    if (!ok) { res.Notes.Add(Loc.T("cleaner.eng.rb.unreadable")); return; }
                    if (items == 0) { res.Ran = true; return; }
                    if (items > confirmed)
                    {
                        res.Notes.Add(Loc.T("cleaner.eng.rb.new_items"));
                        return;
                    }
                    int hr = RunSta(() => SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND));
                    var (after, afterItems, _) = RecycleBinInfo();
                    res.Ran = true;
                    res.Bytes = Math.Max(0, size - after);
                    res.Files = Math.Max(0, items - afterItems);
                    if (hr != 0 && afterItems > 0) res.Notes.Add(Loc.T("cleaner.eng.rb.partial"));
                });
                return res;
            }

            case CleanKind.DeliveryOptimization:
                if (!p.Live) { res.Notes.Add(Loc.T("cleaner.eng.do.test_mode")); return res; }
                if (!isAdmin) { res.Notes.Add(Loc.T("cleaner.eng.do.need_admin")); return res; }
                try
                {
                    long before = await Task.Run(() => DoSize(c, ct), ct);
                    var (exit, _, err) = await Proc.PowerShellAsync("Delete-DeliveryOptimizationCache -Force", 180000, ct);
                    if (ct.IsCancellationRequested) { res.Cancelled = true; res.Notes.Add(Loc.T("cleaner.eng.do.stopped")); return res; }
                    long after = await Task.Run(() => DoSize(c, CancellationToken.None));
                    res.Ran = exit == 0;
                    res.Bytes = Math.Max(0, before - after);
                    if (exit != 0)
                    {
                        // Proc returns exit = -1 on timeout; show our own timeout text in the selected language instead of its error text
                        var why = exit == -1 ? Loc.T("cleaner.eng.do.timeout") : FirstLine(err ?? "");
                        res.Notes.Add(string.IsNullOrWhiteSpace(why) ? Loc.T("cleaner.eng.do.failed") : Loc.F("cleaner.eng.do.failed_why", why));
                    }
                    foreach (var t in c.Targets) res.Roots.Add(t.Root);
                }
                catch (OperationCanceledException) { res.Cancelled = true; }
                return res;
        }

        // No exception on cancellation: whatever was deleted up to then stays in the result (Cancelled = true)
        await Task.Run(() =>
        {
            var cutoff = Cutoff(c);
            foreach (var t in c.Targets)
            {
                if (ct.IsCancellationRequested) { res.Cancelled = true; break; }
                if (t.Admin && !isAdmin) continue;
                // a root refused/unreadable during measuring was not in the confirmation list: don't touch it now either
                if (t.Refused || t.Denied) continue;
                // a browser open during measuring was not in the confirmation list: skip it this time, even if it was closed meanwhile
                if (t.Blocked || Blocked(t, p))
                {
                    var note = Loc.F("cleaner.eng.skipped_open", t.Group ?? Loc.T("cleaner.eng.a_program"));
                    if (!res.Notes.Contains(note)) res.Notes.Add(note);
                    continue;
                }

                if (t.SingleFile) { CleanSingleFile(t, p, res, onDeleted); continue; }

                if (!Directory.Exists(t.Root)) continue;
                if (!TargetOk(t, out _)) continue;              // re-check right before the operation
                int deletedHere = 0;
                void Track(string path) { deletedHere++; onDeleted?.Invoke(path); }
                try
                {
                    // folder times are captured BEFORE deleting (deleting a file updates the folder's timestamp);
                    // the age rule also applies to empty folders: an empty folder an installer just created is not deleted
                    var dirs = SnapshotDirs(t.Root, ct);
                    // dry run: counts what would be skipped anyway (new, personal, read-only); the difference = files in use
                    var dry = SafeDelete.CleanFolder(t.Root, cutoff, dryRun: true, ct, t.Filter);
                    if (dry.Errors.Count > 0) continue;
                    var real = SafeDelete.CleanFolder(t.Root, cutoff, dryRun: false, ct, t.Filter, removeEmptyDirs: false, onDeleted: Track);
                    res.Ran = true;
                    res.Bytes += real.Bytes;
                    res.Files += real.Files;
                    res.Dirs += RemoveEmptyDirs(t.Root, dirs, cutoff);
                    res.InUse += Math.Max(0, real.Skipped - dry.Skipped);
                    res.Roots.Add(t.Root);
                }
                catch (OperationCanceledException)
                {
                    if (deletedHere > 0)
                    {
                        res.Ran = true;
                        res.Files += deletedHere;
                        res.Roots.Add(t.Root);
                        res.Notes.Add(Loc.T("cleaner.eng.stopped_partial"));
                    }
                    res.Cancelled = true;
                    break;
                }
            }
        });
        return res;
    }

    /// <summary>Lists the folders under the root (without entering links) with their newest timestamps. Changes nothing.</summary>
    static List<(string dir, DateTime time)> SnapshotDirs(string root, CancellationToken ct)
    {
        var list = new List<(string, DateTime)>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = stack.Pop();
            List<string> subs;
            try { subs = Directory.EnumerateDirectories(d).ToList(); } catch { continue; }
            foreach (var s in subs)
            {
                try
                {
                    var di = new DirectoryInfo(s);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // don't enter or delete links
                    if (Protected.IsUserArea(s)) continue;
                    var tm = di.CreationTimeUtc > di.LastWriteTimeUtc ? di.CreationTimeUtc : di.LastWriteTimeUtc;
                    list.Add((s, tm));
                    stack.Push(s);
                }
                catch { }
            }
        }
        return list;
    }

    /// <summary>
    /// After cleaning, removes subfolders left empty, deepest first. The root itself, links, protected
    /// places and (in categories with an age rule) folders created/changed in recent days are kept.
    /// </summary>
    static int RemoveEmptyDirs(string root, List<(string dir, DateTime time)> dirs, DateTime cutoff)
    {
        int n = 0;
        foreach (var (d, tm) in dirs.OrderByDescending(x => x.dir.Length))
        {
            if (tm > cutoff) continue;
            try
            {
                if (!SafeDelete.IsInside(d, root) || Protected.MustNotDelete(d)) continue;
                var a = File.GetAttributes(d);
                if ((a & FileAttributes.Directory) == 0 || (a & FileAttributes.ReparsePoint) != 0) continue;
                if (Directory.EnumerateFileSystemEntries(d).Any()) continue;
                Directory.Delete(d, false);   // non-recursive: deleted only if really empty
                n++;
            }
            catch { }
        }
        return n;
    }

    /// <summary>Runs a shell (shell32) call on a separate STA thread.</summary>
    static T RunSta<T>(Func<T> f)
    {
        T result = default;
        Exception error = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception ex) { error = ex; } }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join();
        if (error != null) throw error;
        return result;
    }

    /// <summary>Deletes a single file with a known full path (MEMORY.DMP). The folder itself is never scanned/cleaned.</summary>
    static void CleanSingleFile(CleanTarget t, CleanerPaths p, CategoryResult res, Action<string> onDeleted)
    {
        try
        {
            var full = Path.GetFullPath(t.Root);
            // only a MEMORY.DMP DIRECTLY inside the Windows folder
            if (!string.Equals(Path.GetFileName(full), "MEMORY.DMP", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(Norm(Path.GetDirectoryName(full)), Norm(p.WinDir), StringComparison.OrdinalIgnoreCase)) return;
            var fi = new FileInfo(full);
            if (!fi.Exists) return;
            if ((fi.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return;
            long len = fi.Length;
            if ((fi.Attributes & FileAttributes.ReadOnly) != 0) { res.InUse++; return; }
            File.Delete(full);
            res.Ran = true;
            res.Bytes += len; res.Files++;
            res.Roots.Add(full);
            onDeleted?.Invoke(full);
        }
        catch { res.InUse++; }
    }

    static long DoSize(CleanCategory c, CancellationToken ct)
    {
        long s = 0;
        foreach (var t in c.Targets)
            if (Directory.Exists(t.Root) && TargetOk(t, out _) && CanList(t.Root))
                s += SafeDelete.CleanFolder(t.Root, DateTime.MaxValue, dryRun: true, ct).Bytes;
        return s;
    }

    static string FirstLine(string s) => s.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? "";

    /// <summary>"A", "A and B", "A, B and C" (in the selected language)</summary>
    public static string JoinList(IList<string> items) =>
        items.Count == 0 ? "" : items.Count == 1 ? items[0] : Loc.F("cleaner.eng.join_last", string.Join(", ", items.Take(items.Count - 1)), items[^1]);

    // ---------------------------------------------------------------
    // Report and history
    // ---------------------------------------------------------------

    /// <summary>Writes the list of deleted files to a dated report file in <paramref name="dir"/> (e.g. cleanup-20260101-120000.txt); returns its path.</summary>
    public static string WriteReport(string dir, IReadOnlyList<CategoryResult> results, IReadOnlyList<string> deleted)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Loc.F("cleaner.eng.report.file", DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)));
            var sb = new StringBuilder();
            sb.AppendLine(Loc.T("cleaner.eng.report.header"));
            sb.AppendLine(DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss", Fmt.Culture));
            sb.AppendLine();
            foreach (var r in results)
            {
                sb.Append("• ").Append(r.Category.Name).Append(": ").Append(Fmt.Size(r.Bytes));
                if (r.Files > 0) sb.Append(", ").Append(Loc.P("cleaner.eng.files", r.Files, Fmt.Count(r.Files)));
                if (r.InUse > 0) sb.Append(", ").Append(Loc.P("cleaner.eng.report.in_use", r.InUse, Fmt.Count(r.InUse)));
                sb.AppendLine();
                foreach (var n in r.Notes) sb.Append("    ").AppendLine(n);
            }
            sb.AppendLine();
            sb.AppendLine(Loc.F("cleaner.eng.report.deleted", Fmt.Count(deleted.Count)));
            foreach (var d in deleted) sb.AppendLine(d);
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return path;
        }
        catch { return null; }
    }

    /// <summary>Records the cleanup in History (informational only; deleted cache cannot be restored).</summary>
    public static void Record(IReadOnlyList<CategoryResult> results, string reportPath)
    {
        long bytes = results.Sum(r => r.Bytes);
        var detail = new StringBuilder();
        foreach (var r in results.Where(r => r.Ran || r.Bytes > 0))
            detail.Append(r.Category.Name).Append(": ").Append(Fmt.Size(r.Bytes)).Append(r.Files > 0 ? " (" + Loc.P("cleaner.eng.files", r.Files, Fmt.Count(r.Files)) + ")" : "").AppendLine();
        if (reportPath != null) detail.Append(Loc.F("cleaner.eng.record.list", reportPath));
        ChangeLog.Record(new ChangeEntry
        {
            Module = Module,
            Title = Loc.F("cleaner.eng.record.title", Fmt.Size(bytes)),
            Detail = detail.ToString().Trim(),
        });
    }

    // ---------------------------------------------------------------
    // Recycle Bin (shell32)
    // ---------------------------------------------------------------

    const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    struct SHQUERYRBINFO64 { public int cbSize; public long i64Size; public long i64NumItems; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct SHQUERYRBINFO32 { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    static extern int SHQueryRecycleBin64(string pszRootPath, ref SHQUERYRBINFO64 info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    static extern int SHQueryRecycleBin32(string pszRootPath, ref SHQUERYRBINFO32 info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
    static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

    /// <summary>Size and item count of the Recycle Bin on all drives (read-only).</summary>
    public static (long size, long items, bool ok) RecycleBinInfo()
    {
        try
        {
            if (Environment.Is64BitProcess)
            {
                var i = new SHQUERYRBINFO64 { cbSize = Marshal.SizeOf<SHQUERYRBINFO64>() };
                int hr = SHQueryRecycleBin64(null, ref i);
                return hr == 0 ? (i.i64Size, i.i64NumItems, true) : (0, 0, false);
            }
            else
            {
                var i = new SHQUERYRBINFO32 { cbSize = Marshal.SizeOf<SHQUERYRBINFO32>() };
                int hr = SHQueryRecycleBin32(null, ref i);
                return hr == 0 ? (i.i64Size, i.i64NumItems, true) : (0, 0, false);
            }
        }
        catch { return (0, 0, false); }
    }

}
