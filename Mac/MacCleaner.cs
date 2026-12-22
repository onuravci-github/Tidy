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
    public readonly List<(string root, string app)> Roots = new();
    public long Bytes; public int Files;
    public readonly List<string> Open = new();   // apps that are running: their folders are left alone
}

/// <summary>
/// Safe cleanup on a Mac. Works from an allow list only; every deletion goes through the shared SafeDelete.CleanFolder, which
/// refuses protected folders, never follows links and skips personal files.
/// </summary>
public static class MacCleanerEngine
{
    public const string Module = "Cleanup";

    // caches that hold more than copies: Apple's own, and JetBrains (local history of edited files)
    static readonly string[] KeepCaches = { "com.apple.", "CloudKit", "FamilyCircle", "GeoServices", "PassKit", "JetBrains", "Google", "Firefox", "Mozilla", "BraveSoftware", "Microsoft Edge", "Vivaldi", "com.operasoftware", "Homebrew", "pip", "Yarn", "CocoaPods", "Creaps.", "ms-playwright" };

    /// <param name="home">The user folder (tests pass a sandbox).</param>
    /// <param name="running">Is an app with this process name open?</param>
    public static List<CleanGroup> Build(string home, Func<string, bool> running)
    {
        string L(params string[] p) => Path.Combine(new[] { home, "Library" }.Concat(p).ToArray());
        var list = new List<CleanGroup>();
        CleanGroup New(string key, string glyph, bool on, int days) { var g = new CleanGroup { Key = key, Glyph = glyph, Recommended = on, MinAgeDays = days }; list.Add(g); return g; }
        void Add(CleanGroup g, string root, string app = null)
        {
            if (!Directory.Exists(root) || IsLink(root)) return;
            if (app != null && running(app)) { if (!g.Open.Contains(app)) g.Open.Add(app); return; }
            g.Roots.Add((root, app));
        }

        var apps = New("caches", "\uE71D", true, 3);
        try { foreach (var d in Directory.GetDirectories(L("Caches"))) if (!KeepCaches.Any(k => Path.GetFileName(d).StartsWith(k, StringComparison.OrdinalIgnoreCase))) Add(apps, d); } catch { }

        var web = New("browsers", "\uE774", true, 0);
        foreach (var (app, rel) in new[] { ("Google Chrome", "Google/Chrome"), ("Brave Browser", "BraveSoftware/Brave-Browser"), ("Microsoft Edge", "Microsoft Edge"), ("Vivaldi", "Vivaldi"), ("Opera", "com.operasoftware.Opera") })
            Add(web, L(new[] { "Caches" }.Concat(rel.Split('/')).ToArray()), app);
        try { foreach (var p in Directory.GetDirectories(L("Caches", "Firefox", "Profiles"))) Add(web, Path.Combine(p, "cache2"), "firefox"); } catch { }

        var logs = New("logs", "\uE783", true, 7);
        try { foreach (var d in Directory.GetDirectories(L("Logs"))) Add(logs, d); } catch { }

        var dev = New("developer", "\uE943", false, 0);
        Add(dev, L("Developer", "Xcode", "DerivedData"), "Xcode");
        Add(dev, L("Caches", "Homebrew")); Add(dev, L("Caches", "pip")); Add(dev, L("Caches", "Yarn")); Add(dev, L("Caches", "CocoaPods"));
        Add(dev, Path.Combine(home, ".npm", "_cacache")); Add(dev, Path.Combine(home, ".gradle", "caches"));

        var trash = New("trash", "\uE74D", false, 0); trash.IsTrash = true;
        Add(trash, Path.Combine(home, ".Trash"));
        return list;
    }

    static bool IsLink(string p) { try { return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0; } catch { return true; } }
    static DateTime Cutoff(CleanGroup g) => g.MinAgeDays > 0 ? DateTime.UtcNow.AddDays(-g.MinAgeDays) : DateTime.MaxValue;

    /// <summary>Counts what would go. Deletes nothing.</summary>
    public static void Measure(CleanGroup g, CancellationToken ct)
    {
        g.Bytes = 0; g.Files = 0;
        foreach (var (root, _) in g.Roots)
        {
            if (g.IsTrash)
            {
                try { var n = new Scanner().Scan(root, ct); g.Bytes += n.Size; g.Files += n.Files; } catch (OperationCanceledException) { throw; } catch { }
                continue;
            }
            var r = SafeDelete.CleanFolder(root, Cutoff(g), dryRun: true, ct);
            g.Bytes += r.Bytes; g.Files += r.Files;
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
            foreach (var (root, app) in g.Roots)
            {
                if (ct.IsCancellationRequested) break;
                if (app != null && running(app)) continue;   // opened since the measurement
                try { var r = SafeDelete.CleanFolder(root, Cutoff(g), dryRun: false, ct, onDeleted: deleted.Add); b += r.Bytes; f += r.Files; } catch (OperationCanceledException) { break; }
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
