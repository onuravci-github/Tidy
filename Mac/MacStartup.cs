using System.IO;
using System.Text.Json;

namespace Tidy.Care;

public sealed class LaunchItem
{
    public string Path, Label, Program; public bool Mine, On, Missing;
}

/// <summary>Background items that start by themselves (launch agents and daemons). Only the user's own can be switched, and never deleted.</summary>
public static class MacStartupEngine
{
    public const string Module = "Startup"; const string UndoKind = "LaunchAgent";
    static readonly string Mine = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");

    static MacStartupEngine() => ChangeLog.RegisterUndo(UndoKind, e => (Task.Run(() => Switch(e.Data["label"], e.Data["path"], e.Data["was"] == "1")).GetAwaiter().GetResult(), ""));

    public static async Task<List<LaunchItem>> List()
    {
        var off = new HashSet<string>();
        var (_, disabled) = await Files.Tool("/bin/launchctl", 10_000, "print-disabled", await Domain());
        foreach (var line in disabled.Split('\n')) if (line.Contains("=> disabled") || line.Contains("=> true")) { var p = line.Split('"'); if (p.Length > 1) off.Add(p[1]); }
        var l = new List<LaunchItem>();
        foreach (var dir in new[] { Mine, "/Library/LaunchAgents", "/Library/LaunchDaemons" })
        {
            string[] files; try { files = Directory.GetFiles(dir, "*.plist"); } catch { continue; }
            foreach (var f in files)
            {
                var (exit, json) = await Files.Tool("/usr/bin/plutil", 10_000, "-convert", "json", "-o", "-", f);
                if (exit != 0) continue;
                try
                {
                    using var d = JsonDocument.Parse(json); var r = d.RootElement;
                    var label = r.TryGetProperty("Label", out var lb) ? lb.GetString() : System.IO.Path.GetFileNameWithoutExtension(f);
                    var prog = r.TryGetProperty("Program", out var pr) ? pr.GetString() : r.TryGetProperty("ProgramArguments", out var pa) && pa.GetArrayLength() > 0 ? pa[0].GetString() : "";
                    l.Add(new LaunchItem { Path = f, Label = label, Program = prog, Mine = dir == Mine, On = !off.Contains(label), Missing = prog.StartsWith('/') && !File.Exists(prog) });
                }
                catch { }
            }
        }
        return l.OrderByDescending(x => x.Mine).ThenBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static async Task<string> Domain() => "gui/" + (await Files.Tool("/usr/bin/id", 5000, "-u")).output.Trim();

    static async Task<bool> Switch(string label, string path, bool on)
    {
        var dom = await Domain();
        var (exit, _) = await Files.Tool("/bin/launchctl", 10_000, on ? "enable" : "disable", dom + "/" + label);
        if (exit != 0) return false;
        // takes effect now too; "already running / not running" answers don't matter
        if (on) await Files.Tool("/bin/launchctl", 10_000, "bootstrap", dom, path); else await Files.Tool("/bin/launchctl", 10_000, "bootout", dom + "/" + label);
        return true;
    }

    public static async Task<bool> Set(LaunchItem i, bool on)
    {
        if (!i.Mine || !await Switch(i.Label, i.Path, on)) return false;
        ChangeLog.Record(new ChangeEntry { Module = Module, Title = Loc.F(on ? "mac.start.turnedon" : "mac.start.turnedoff", i.Label), Detail = i.Program, UndoKind = UndoKind, Data = new() { ["label"] = i.Label, ["path"] = i.Path, ["was"] = i.On ? "1" : "0" } });
        i.On = on; return true;
    }
}

/// <summary>Removing an app: the app itself and the folders it left in the Library go to the Trash, after the user has seen the list.</summary>
public static class MacAppsEngine
{
    public const string Module = "Programs";

    public static async Task<string> BundleId(string app)
    {
        var (exit, o) = await Files.Tool("/usr/bin/plutil", 10_000, "-extract", "CFBundleIdentifier", "raw", "-o", "-", System.IO.Path.Combine(app, "Contents", "Info.plist"));
        return exit == 0 ? o.Trim() : "";
    }

    /// <summary>Folders named exactly after the app's identifier. sure = false: found by the app's name only, so it is not ticked by default.</summary>
    public static List<(string path, bool sure)> Leftovers(string home, string id, string name)
    {
        var l = new List<(string, bool)>();
        // an identifier needs at least "com.maker.app"; Apple's own apps are never offered
        if (id.Split('.').Length < 3 || id.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase) || id.IndexOfAny(new[] { '/', '\\', '*', '?' }) >= 0) return l;
        string lib = System.IO.Path.Combine(home, "Library");
        void Add(string p, bool sure) { if (Files.Exists(p) && !Protected.IsSystemRoot(p) && !l.Any(x => x.Item1 == p)) l.Add((p, sure)); }
        foreach (var d in new[] { "Caches", "Application Support", "Containers", "HTTPStorages", "WebKit", "Logs", "Application Scripts" }) Add(System.IO.Path.Combine(lib, d, id), true);
        Add(System.IO.Path.Combine(lib, "Preferences", id + ".plist"), true);
        Add(System.IO.Path.Combine(lib, "Saved Application State", id + ".savedState"), true);
        Add(System.IO.Path.Combine(lib, "LaunchAgents", id + ".plist"), true);
        if (name.Length >= 3) foreach (var d in new[] { "Application Support", "Caches", "Logs" }) Add(System.IO.Path.Combine(lib, d, name), false);
        return l;
    }

    public static async Task<bool> IsRunning(string app) => (await Files.Tool("/usr/bin/pgrep", 5000, "-f", app + "/Contents/MacOS/")).exit == 0;
}
