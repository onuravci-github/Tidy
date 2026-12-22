using System.IO;
using System.Text;
using System.Text.Json;

namespace Tidy.Care;

public sealed class LaunchItem
{
    public string Path, Label, Program; public string[] Args = Array.Empty<string>(); public bool Mine, On, Missing;
    /// <summary>launchd didn't say whether it is switched off; On is then only what its file says.</summary>
    public bool Unknown;
}

/// <summary>Background items that start by themselves (launch agents and daemons). Only the user's own can be switched, and never deleted.</summary>
public static class MacStartupEngine
{
    public const string Module = "Startup"; const string UndoKind = "LaunchAgent";
    static readonly string Mine = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");

    static MacStartupEngine() => ChangeLog.RegisterUndo(UndoKind, e => (Task.Run(() => Switch(e.Data["label"], e.Data["path"], e.Data["was"] == "1")).GetAwaiter().GetResult(), ""));

    public static async Task<List<LaunchItem>> List()
    {
        // agents and daemons have separate switches: one list for the user, one for the whole Mac
        var user = await Overrides(LoginItem.Domain); var system = await Overrides("system");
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
                    var args = r.TryGetProperty("ProgramArguments", out var all) && all.ValueKind == JsonValueKind.Array ? all.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray() : Array.Empty<string>();
                    var known = dir == "/Library/LaunchDaemons" ? system : user;
                    bool off = known != null && known.TryGetValue(label, out var o) ? o : r.TryGetProperty("Disabled", out var ds) && ds.ValueKind == JsonValueKind.True;
                    l.Add(new LaunchItem { Path = f, Label = label, Program = prog, Args = args, Mine = dir == Mine, On = !off, Unknown = known == null, Missing = prog.StartsWith('/') && !File.Exists(prog) });
                }
                catch { }
            }
        }
        return l.OrderByDescending(x => x.Mine).ThenBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What launchd was told about items by name: true = switched off. It keeps this apart from the files. Null: couldn't be read.</summary>
    internal static async Task<Dictionary<string, bool>> Overrides(string domain)
    {
        var (exit, output) = await Files.Tool("/bin/launchctl", 10_000, "print-disabled", domain);
        if (exit != 0) return null;
        var d = new Dictionary<string, bool>();
        foreach (var line in output.Split('\n'))
        {
            var p = line.Split('"'); if (p.Length < 3) continue;   // "name" => disabled   (older systems: => true)
            var state = p[2].Replace("=>", "").Trim();
            if (state is "disabled" or "true") d[p[1]] = true; else if (state is "enabled" or "false") d[p[1]] = false;
        }
        return d;
    }

    static async Task<bool> Switch(string label, string path, bool on)
    {
        var dom = LoginItem.Domain;
        var (exit, _) = await Files.Tool("/bin/launchctl", 10_000, on ? "enable" : "disable", dom + "/" + label);
        if (exit != 0) return false;
        // Tidy's own item: stopping it would close this Tidy in the middle of the click, starting it would open a second one
        if (label == AppPaths.Id) return true;
        // takes effect now too; "already running / not running" answers don't matter
        if (on) await Files.Tool("/bin/launchctl", 10_000, "bootstrap", dom, path); else await Files.Tool("/bin/launchctl", 10_000, "bootout", dom + "/" + label);
        return true;
    }

    /// <summary>The user's own items that start something from inside this app, or start the app itself.</summary>
    public static async Task<List<LaunchItem>> PointingInto(string app) => (await List()).Where(i => i.Mine && i.Label != AppPaths.Id && PointsInto(i, app)).ToList();

    internal static bool PointsInto(LaunchItem i, string app) => i.Args.Append(i.Program).Any(x => x != null && x.StartsWith('/') && MacAppsEngine.Inside(x.TrimEnd('/') + "/", app));

    /// <summary>Its file went to the Trash: launchd forgets it now too, not only after the next login.</summary>
    public static Task Unload(LaunchItem i) => Files.Tool("/bin/launchctl", 10_000, "bootout", LoginItem.Domain + "/" + i.Label);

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
        // another installed copy still uses all of it (OtherCopy tells which one)
        if (InstalledCopy(id, null) != null) return l;
        string lib = System.IO.Path.Combine(home, "Library");
        void Add(string p, bool sure) { if (Files.Exists(p) && !Protected.IsSystemRoot(p) && !l.Any(x => x.Item1 == p)) l.Add((p, sure)); }
        foreach (var d in new[] { "Caches", "Application Support", "Containers", "HTTPStorages", "WebKit", "Logs", "Application Scripts" }) Add(System.IO.Path.Combine(lib, d, id), true);
        Add(System.IO.Path.Combine(lib, "Preferences", id + ".plist"), true);
        Add(System.IO.Path.Combine(lib, "Saved Application State", id + ".savedState"), true);
        Add(System.IO.Path.Combine(lib, "LaunchAgents", id + ".plist"), true);
        if (name.Length >= 3) foreach (var d in new[] { "Application Support", "Caches", "Logs" }) Add(System.IO.Path.Combine(lib, d, name), false);
        return l;
    }

    /// <summary>
    /// Another copy of the app with the same identifier: both share one set of settings and data. Null if none was found.
    /// known = false: Spotlight couldn't be asked, so there may be one all the same.
    /// </summary>
    /// <param name="removed">The copy that is being removed.</param>
    public static async Task<(string copy, bool known)> OtherCopy(string id, string removed)
    {
        if (id.Length == 0) return (null, true);
        var copy = await Task.Run(() => InstalledCopy(id, removed));
        if (copy != null || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return (copy, copy != null);
        // copies outside the Applications folders: ask Spotlight (its answer may be a little old, so the path is checked)
        var (exit, found) = await Files.Tool("/usr/bin/mdfind", 15_000, $"kMDItemCFBundleIdentifier == \"{id}\"c");
        return exit != 0 ? (null, false) : (found.Split('\n').FirstOrDefault(p => p.StartsWith('/') && p.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && !p.Contains("/.Trash") && Plain(p) != Plain(removed ?? "") && Directory.Exists(p)), true);
    }

    static string InstalledCopy(string id, string removed) => AppEntry.List(false).Select(a => a.Path).FirstOrDefault(p => p != removed && HasId(p, id));

    static bool HasId(string app, string id)
    {
        try
        {
            // both kinds of Info.plist hold the identifier as plain characters, so only the few likely ones need plutil
            if (!Encoding.Latin1.GetString(File.ReadAllBytes(System.IO.Path.Combine(app, "Contents", "Info.plist"))).Contains(id, StringComparison.OrdinalIgnoreCase)) return false;
            var its = Task.Run(() => BundleId(app)).GetAwaiter().GetResult();
            return its.Length == 0 || its.Equals(id, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// JetBrains apps keep their settings in a folder per product and version ("Rider2025.3"); the app names it itself. Null for other
    /// apps, and if the name doesn't look exactly like that. Read it before the app is removed.
    /// </summary>
    public static string JetBrainsFolder(string app)
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(app, "Contents", "Resources", "product-info.json"))); var r = d.RootElement;
            if (!r.TryGetProperty("productVendor", out var v) || v.GetString() != "JetBrains" || !r.TryGetProperty("dataDirectoryName", out var n)) return null;
            return n.GetString() is { } s && System.Text.RegularExpressions.Regex.IsMatch(s, @"\A[A-Za-z]+[0-9]{4}\.[0-9]+\z") ? s : null;
        }
        catch { return null; }
    }

    /// <summary>The folders of exactly this product and version. None if another installed app (a preview version…) uses the same ones.</summary>
    /// <param name="others">Tests only: the apps to compare with.</param>
    public static List<(string path, string kind)> JetBrainsLeftovers(string home, string folder, IEnumerable<string> others = null)
    {
        var l = new List<(string, string)>();
        if (folder == null || (others ?? AppEntry.List(false).Select(a => a.Path)).Any(a => folder.Equals(JetBrainsFolder(a), StringComparison.OrdinalIgnoreCase))) return l;
        foreach (var (dir, kind) in new[] { ("Application Support", "settings"), ("Caches", "caches"), ("Logs", "logs") })
        {
            var p = System.IO.Path.Combine(home, "Library", dir, "JetBrains", folder);
            if (Directory.Exists(p) && !Files.IsLink(p) && !Protected.IsSystemRoot(p)) l.Add((p, kind));
        }
        return l;
    }

    /// <summary>
    /// Asks everything that runs from inside the app to quit and waits; nothing is ever forced. Returns the names of what is still open
    /// (it may be asking to save something), none if all is closed. Helpers without windows end with their app; they can't be asked.
    /// </summary>
    public static Task<List<string>> Quit(string app, int seconds = 60) => Task.Run(async () =>
    {
        var real = MacDisks.Visible(MacNative.Target(app)); var start = DateTime.UtcNow; var asked = new HashSet<int>();
        for (; ; await Task.Delay(300))
        {
            if (!await IsRunning(app)) return new();
            var open = (MacNative.RunningProcesses() ?? new()).Where(p => Inside(MacDisks.Visible(p.path), app) || Inside(MacDisks.Visible(p.path), real)).ToList();
            double waited = (DateTime.UtcNow - start).TotalSeconds;
            // each one is asked once; again only while macOS says that the question wasn't delivered
            foreach (int pid in open.Select(p => p.pid).Distinct()) if (!asked.Contains(pid) && MacNative.AskToQuit(pid, waited > seconds * 0.4) == MacNative.QuitAnswer.Sent) asked.Add(pid);
            if (waited > seconds) return open.Select(p => System.IO.Path.GetFileName(p.path)).DefaultIfEmpty(System.IO.Path.GetFileNameWithoutExtension(app)).Distinct().ToList();
        }
    });

    // macOS may hand out the same name with composed or separate accents ("ü" or "u" + dots)
    static string Plain(string path) => path.Normalize(NormalizationForm.FormC);

    /// <summary>Is any program from inside the app running? If macOS doesn't say, the answer is yes, so nothing gets removed.</summary>
    public static Task<bool> IsRunning(string app) => Task.Run(() =>
    {
        var open = MacNative.RunningPrograms(); if (open == null) return true;
        // the app in the list can be a link (moved to another disk, installed by Nix); macOS names the real place
        var real = MacDisks.Visible(MacNative.Target(app));
        return open.Any(p => Inside(MacDisks.Visible(p), app) || Inside(MacDisks.Visible(p), real));
    });

    /// <summary>Does this program belong to the app? Of one started as "./X.app/…" only the app's name is known.</summary>
    internal static bool Inside(string program, string app) => program.StartsWith('/')
        ? Plain(program).StartsWith(Plain(app) + "/", StringComparison.OrdinalIgnoreCase)
        : Plain("/" + program).Contains("/" + Plain(System.IO.Path.GetFileName(app)) + "/", StringComparison.OrdinalIgnoreCase);
}
