using System.IO;

namespace Tidy.Care;

/// <summary>One kind of clutter: known folders that are recreated automatically, an age rule and the last measurement.</summary>
public sealed class CleanGroup
{
    public string Key, Glyph;
    public string Name => Loc.T("mac.clean." + Key);
    public string Explain => Loc.T("mac.clean." + Key + ".text");
    /// <summary>Ticked by default?</summary>
    public bool Recommended;
    /// <summary>Files used in the last N days stay.</summary>
    public int MinAgeDays;
    /// <summary>The Trash is emptied by Finder, not by Tidy.</summary>
    public bool IsTrash;
    /// <summary>Every place Finder empties: this user's Trash (disk = null), iCloud Drive's and the one on each connected disk.</summary>
    public Func<List<(string path, string disk)>> TrashPlaces;
    /// <summary>Other disks whose Trash is emptied too: the ones with something in it, and the ones that couldn't be read.</summary>
    public readonly List<string> Disks = new(), Unread = new();
    /// <summary>apps: programs or app identifiers that must be closed. whole: a tool's cache that is removed in one piece or not at all.</summary>
    public readonly List<(string root, string[] apps, bool whole)> Roots = new();
    public long Bytes; public int Files;
    public readonly List<string> Open = new();   // apps that are running: their folders are left alone
}

/// <summary>
/// Safe cleanup on a Mac. Works from an allow list only; every deletion goes through the shared SafeDelete, which refuses protected
/// folders and never follows links. macOS lets open files be deleted, so nothing is cleaned while its program is running.
/// </summary>
public static class MacCleanerEngine
{
    public const string Module = "Cleanup";

    // installed apps whose cache folder holds more than copies: Apple's own, R (its package library), Swift (git copies), JetBrains
    // and Android Studio (local history of edited files), Docker; Opera is in the browser group
    static readonly string[] KeepIds = { "com.apple.", "org.R-project.", "org.swift.", "com.jetbrains.", "com.google.android.studio", "com.docker.", "com.operasoftware.", "Creaps." };

    // folders of package managers: environments and libraries that nobody recreates by itself
    static readonly HashSet<string> StoreDirs = new(StringComparer.OrdinalIgnoreCase) { "site-packages", "node_modules", "renv", "virtualenvs", ".venv", "conda", ".git" };

    /// <summary>Does this "cache" hold things that don't come back by themselves (Python environments, apps, R packages, git copies)?</summary>
    public static bool HoldsMore(string root)
    {
        try
        {
            var todo = new Stack<string>(); todo.Push(root);
            while (todo.TryPop(out var d))
            {
                bool head = false, objects = false, refs = false;
                foreach (var e in new DirectoryInfo(d).EnumerateFileSystemInfos())
                {
                    if (e is not DirectoryInfo || (e.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (e.Name is "pyvenv.cfg" or "DESCRIPTION") return true;
                        head |= e.Name == "HEAD"; continue;
                    }
                    if (StoreDirs.Contains(e.Name) || e.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return true;
                    objects |= e.Name == "objects"; refs |= e.Name == "refs"; todo.Push(e.FullName);
                }
                if (head && objects && refs) return true;
            }
            return false;
        }
        catch { return true; }   // what can't be checked is left alone
    }

    /// <param name="home">The user folder (tests pass a sandbox).</param>
    /// <param name="running">Is a program with this name, or an app with this identifier, open?</param>
    /// <param name="installed">Identifier → name of the installed apps. Only their caches are offered.</param>
    public static List<CleanGroup> Build(string home, Func<string, bool> running, IReadOnlyDictionary<string, string> installed, string volumes = "/Volumes")
    {
        string L(params string[] p) => Path.Combine(new[] { home, "Library" }.Concat(p).ToArray());
        var list = new List<CleanGroup>();
        CleanGroup New(string key, string glyph, bool on, int days) { var g = new CleanGroup { Key = key, Glyph = glyph, Recommended = on, MinAgeDays = days }; list.Add(g); return g; }
        void Put(CleanGroup g, string root, bool whole, params string[] apps)
        {
            if (!Directory.Exists(root) || IsLink(root)) return;
            if (apps.FirstOrDefault(running) is string app) { app = installed.TryGetValue(app, out var n) ? n : app.Contains('.') ? apps[0] : app; if (!g.Open.Contains(app)) g.Open.Add(app); return; }
            g.Roots.Add((root, apps, whole));
        }
        void Add(CleanGroup g, string root, params string[] apps) => Put(g, root, false, apps);
        void Whole(CleanGroup g, string root, params string[] apps) => Put(g, root, true, apps);
        string[] Subs(string dir) { try { return Directory.Exists(dir) && !IsLink(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>(); } catch { return Array.Empty<string>(); } }

        // only folders named exactly after an installed app; everything else there may belong to some tool that keeps real data in it
        var apps = New("caches", "\uE71D", true, 3);
        foreach (var d in Subs(L("Caches")))
        {
            var id = Path.GetFileName(d);
            if (id.Contains('.') && installed.ContainsKey(id) && !KeepIds.Any(k => id.StartsWith(k, StringComparison.OrdinalIgnoreCase)) && !IsLink(d) && !HoldsMore(d)) Add(apps, d, id);
        }

        var web = New("browsers", "\uE774", true, 0);
        // name and identifier: after an update in place, often only the helpers inside the app can still be recognised
        foreach (var (app, id, rel) in new[] { ("Google Chrome", "com.google.Chrome", "Google/Chrome"), ("Brave Browser", "com.brave.Browser", "BraveSoftware/Brave-Browser"), ("Microsoft Edge", "com.microsoft.edgemac", "Microsoft Edge"), ("Vivaldi", "com.vivaldi.Vivaldi", "Vivaldi"), ("Opera", "com.operasoftware.Opera", "com.operasoftware.Opera") })
            Add(web, L(new[] { "Caches" }.Concat(rel.Split('/')).ToArray()), app, id);
        try { foreach (var p in Directory.GetDirectories(L("Caches", "Firefox", "Profiles"))) Add(web, Path.Combine(p, "cache2"), "firefox", "org.mozilla.firefox"); } catch { }

        var logs = New("logs", "\uE783", true, 7);
        try { foreach (var d in Directory.GetDirectories(L("Logs"))) Add(logs, d); } catch { }

        // each folder goes in one piece, and only if nothing in it was written in the last day and its tool isn't running
        var dev = New("developer", "\uE943", false, 1);
        foreach (var d in Subs(L("Developer", "Xcode", "DerivedData"))) Whole(dev, d, "Xcode", "xcodebuild", "swift-build");
        Whole(dev, L("Caches", "Homebrew"), "brew", "ruby"); Whole(dev, L("Caches", "pip"), "python", "pip"); Whole(dev, L("Caches", "Yarn"), "node", "yarn"); Whole(dev, L("Caches", "CocoaPods"), "pod", "ruby");
        Whole(dev, Path.Combine(home, ".npm", "_cacache"), "node", "npm");
        foreach (var d in Subs(Path.Combine(home, ".gradle", "caches"))) Whole(dev, d, "java", "gradle");
        // what an interrupted cleanup left behind
        foreach (var d in Subs(L("Caches")).Concat(Subs(Path.Combine(home, ".npm")))) if (Path.GetFileName(d).StartsWith(SafeDelete.Doomed, StringComparison.Ordinal)) Whole(dev, d);

        var trash = New("trash", "\uE74D", false, 0); trash.IsTrash = true;
        trash.TrashPlaces = () =>
        {
            var l = new List<(string, string)> { (Path.Combine(home, ".Trash"), null), (L("Mobile Documents", "com~apple~CloudDocs", ".Trash"), "iCloud Drive") };
            foreach (var v in Subs(volumes)) if (!IsLink(v) && !Path.GetFileName(v).StartsWith('.')) l.Add((Path.Combine(v, ".Trashes", MacNative.UserId.ToString()), Path.GetFileName(v)));
            return l;
        };
        return list;
    }

    static bool IsLink(string p) { try { return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0; } catch { return true; } }
    static DateTime Cutoff(CleanGroup g) => g.MinAgeDays > 0 ? DateTime.UtcNow.AddDays(-g.MinAgeDays) : DateTime.MaxValue;

    /// <summary>Counts what would go. Deletes nothing.</summary>
    public static void Measure(CleanGroup g, CancellationToken ct)
    {
        g.Bytes = 0; g.Files = 0;
        if (g.IsTrash) { MeasureTrash(g, ct); return; }
        foreach (var (root, _, whole) in g.Roots)
        {
            var r = whole ? SafeDelete.RemoveWhole(root, Cutoff(g), dryRun: true, ct) : SafeDelete.CleanFolder(root, Cutoff(g), dryRun: true, ct);
            g.Bytes += r.Bytes; g.Files += r.Files;
        }
    }

    /// <summary>Finder has one Trash made of several folders and always empties all of them, so all of them are counted and named.</summary>
    static void MeasureTrash(CleanGroup g, CancellationToken ct)
    {
        g.Roots.Clear(); g.Disks.Clear(); g.Unread.Clear();
        foreach (var (path, disk) in g.TrashPlaces())
        {
            if (!Directory.Exists(path) || IsLink(path)) continue;
            try
            {
                var n = new Scanner().Scan(path, ct);
                if ((n.Flags & NodeFlags.Denied) != 0) { g.Unread.Add(disk ?? "Macintosh HD"); continue; }
                g.Bytes += n.Size; g.Files += n.Files; g.Roots.Add((path, Array.Empty<string>(), false));
                if (disk != null && n.Files + n.Dirs > 0) g.Disks.Add(disk);
            }
            catch (OperationCanceledException) { throw; }
            catch { g.Unread.Add(disk ?? "Macintosh HD"); }
        }
    }

    public static async Task<(long bytes, int files, bool ok)> Clean(CleanGroup g, Func<string, bool> running, List<string> deleted, CancellationToken ct)
    {
        if (g.IsTrash)
        {
            var (exit, _) = await global::Tidy.Files.Tool("/usr/bin/osascript", 300_000, "-e", "tell application \"Finder\" to empty trash");
            return exit == 0 ? (g.Bytes, g.Files, true) : (0, 0, false);
        }
        return await Task.Run(() =>
        {
            long b = 0; int f = 0;
            foreach (var (root, apps, whole) in g.Roots)
            {
                if (ct.IsCancellationRequested) break;
                if (apps.Any(running)) continue;   // opened since the measurement
                if (g.Key == "caches" && HoldsMore(root)) continue;
                try { var r = whole ? SafeDelete.RemoveWhole(root, Cutoff(g), dryRun: false, ct, deleted.Add) : SafeDelete.CleanFolder(root, Cutoff(g), dryRun: false, ct, onDeleted: deleted.Add); b += r.Bytes; f += r.Files; } catch (OperationCanceledException) { break; }
            }
            return (b, f, true);
        });
    }

    public static void Record(long bytes, int files, IEnumerable<string> names, List<string> deleted)
    {
        string report = null;
        try
        {
            report = Path.Combine(Settings.Dir, $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            Directory.CreateDirectory(Settings.Dir); File.WriteAllLines(report, deleted);
        }
        catch { }
        ChangeLog.Record(new ChangeEntry { Module = Module, Title = Loc.F("cleaner.eng.record.title", Fmt.Size(bytes)), Detail = string.Join(", ", names) + " · " + Loc.P("cleaner.eng.files", files, Fmt.Count(files)) + (report != null ? "\n" + Loc.F("cleaner.eng.record.list", report) : "") });
    }
}

/// <summary>Which apps are installed and which programs are open.</summary>
public static class MacPrograms
{
    /// <summary>Identifier → name of the apps the user installed. Reads every app, so not on the UI thread.</summary>
    public static Dictionary<string, string> Installed()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.GetEnvironmentVariable("TIDY_DEMO") is { Length: > 0 }) { d["com.spotify.client"] = "Spotify"; return d; }   // the pictures are made with demo files
        foreach (var a in AppEntry.List(false)) if (MacNative.BundleId(a.Path) is { Length: > 0 } id) d.TryAdd(id, a.Name);
        return d;
    }

    static readonly object Lock = new(); static long _read = -60_000; static HashSet<string> _names, _ids;

    /// <summary>
    /// Is a program with this name ("java", "Google Chrome"; "python" also means python3.12) or an app with this identifier open?
    /// If macOS doesn't tell, the answer is yes: the careful direction.
    /// </summary>
    public static bool IsRunning(string who)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        lock (Lock)
        {
            if (Environment.TickCount64 - _read > 2000) { Read(); _read = Environment.TickCount64; }
            return _names == null || _ids.Contains(who) || _names.Any(n => Named(n, who));
        }
    }

    public static bool Named(string program, string who) => program.StartsWith(who, StringComparison.OrdinalIgnoreCase)
        && (program.Length == who.Length || char.IsDigit(program[who.Length]) || program[who.Length] is '.' or '-');

    /// <summary>
    /// The apps these programs belong to; helpers inside count as their app. Not simctl: Tidy itself asks it about simulators, and
    /// Xcode isn't open because of that.
    /// </summary>
    internal static HashSet<string> Apps(IEnumerable<string> programs)
    {
        var apps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in programs.Where(p => !p.EndsWith("/Contents/Developer/usr/bin/simctl", StringComparison.Ordinal)))
            if (path.IndexOf(".app/", StringComparison.OrdinalIgnoreCase) is > 0 and var i) apps.Add(path[..(i + 4)]);
        return apps;
    }

    static void Read()
    {
        _names = null;
        try
        {
            var open = MacNative.RunningPrograms() ?? new(); var names = open.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(Path.GetFileName(Environment.ProcessPath))) return;   // Tidy doesn't even see itself: the list is no good
            _ids = new(Apps(open).Select(MacNative.BundleId).Where(x => x != null), StringComparer.OrdinalIgnoreCase); _names = names;
        }
        catch (Exception e) { App.LogError(e); }
    }
}
