#if LOCAL_TESTS
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Tidy.Care;

namespace Tidy;

/// <summary>Self-tests for removing apps: the Dock's lists, login items, JetBrains folders. The real Dock and a real app only on a test machine (CI).</summary>
static class DockTests
{
    const string Home = "/Users/deniz", Spacer = "<dict><key>tile-data</key><dict/><key>tile-type</key><string>spacer-tile</string></dict>";
    static string Tile(string label, string url, string id, string kind = "15", string type = "file-tile", string extra = "") =>
        $"<dict><key>GUID</key><integer>{Math.Abs((label + url).Length * 7919)}</integer><key>tile-data</key><dict><key>book</key><data>Ym9vaw==</data><key>bundle-identifier</key><string>{id}</string><key>dock-extra</key><false/><key>file-data</key><dict><key>_CFURLString</key><string>{url}</string><key>_CFURLStringType</key><integer>{kind}</integer></dict><key>file-label</key><string>{label}</string>{extra}</dict><key>tile-type</key><string>{type}</string></dict>";
    static string Export(params string[][] lists) => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict><key>autohide</key><true/><key>magnification</key><real>0.30000001192092896</real><key>mod-count</key><integer>812</integer>"
        + string.Concat(lists.Select((l, i) => $"<key>{MacDock.Keys[i]}</key><array>{string.Concat(l)}</array>")) + "<key>tilesize</key><integer>48</integer></dict></plist>";

    static XDocument Doc(string xml) { using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore }); return XDocument.Load(r); }
    static XElement List(XDocument d, string key) => d.Root.Element("dict").Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().First();
    static string[] Lists(XDocument d) => MacDock.Keys.Select(k => List(d, k) is { } a ? "<plist version=\"1.0\">" + a + "</plist>" : null).ToArray();

    /// <summary>The whole export with the planned entries taken out, or null if the plan says "leave it alone".</summary>
    static string After(string export, Func<DockIcon, bool?> goes)
    {
        return Without(Doc(export), goes) is { } d ? Canon(d.Root) : null;
    }

    static XDocument Without(XDocument from, Func<DockIcon, bool?> goes)
    {
        var d = new XDocument(from); var plan = MacDock.Plan(Lists(d), goes); if (plan == null) return null;
        for (int i = 0; i < plan.Length; i++) if (List(d, MacDock.Keys[i]) is { } a) { var all = a.Elements().ToList(); foreach (int x in plan[i]) all[x].Remove(); }
        return d;
    }

    /// <summary>The same text for the same content: the order of names in a dictionary has no meaning, everything else has.</summary>
    static string Canon(XElement e) => e.Name.LocalName switch
    {
        "dict" => "{" + string.Join(",", e.Elements("key").Select(k => k.Value + "=" + Canon(k.ElementsAfterSelf().First())).Order(StringComparer.Ordinal)) + "}",
        "array" or "plist" => "[" + string.Join(",", e.Elements().Select(Canon)) + "]",
        "data" => "data:" + string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c))),
        _ => e.Name.LocalName + ":" + e.Value,
    };

    public static async Task Run(Action<string, bool, object> check, string box)
    {
        // ---------- addresses ----------
        string P(string url, string kind = "15") => MacDock.PathOf(url, kind);
        var nfd = "/Applications/Çizim Şöleni İ.app".Normalize(NormalizationForm.FormD); var nfc = nfd.Normalize(NormalizationForm.FormC);
        string Url(string path) => "file://" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString)) + "/";
        check("Dock address: Turkish letters and spaces, both kinds of accents", nfd != nfc && P(Url(nfd)) == nfc && P(Url(nfc)) == nfc && P("file:///Applications/%c3%87izim.app/") == "/Applications/Çizim.app", P(Url(nfd)));
        check("Dock address: other valid forms", P("file://localhost/Applications/A%20B+C%25.app") == "/Applications/A B+C%.app" && P("/Applications/A%20B.app", "0") == "/Applications/A%20B.app" && P("file:///System/Volumes/Data/Applications/A.app/") == "/Applications/A.app", null);
        check("Dock address: unclear ones are not guessed", new[] { "", "file://server/Applications/A.app/", "file:///.file/id=6571367.123/", "file:///Applications/A%2.app/", "file:///Applications/%FF.app/", "file:///Applications/../A.app/", "file:///Applications//A.app/", "file:///Applications/A.app/?x", "https://creaps.net/A.app", "Applications/A.app" }.All(u => P(u) == null) && P("file:///Applications/A.app/", "7") == null && P("/Applications/A.app", null) == null, null);

        // ---------- which entries go ----------
        const string Odd = "<string>odd</string>", Web = "<dict><key>tile-data</key><dict><key>label</key><string>Rider</string><key>url</key><dict><key>_CFURLString</key><string>file:///Applications/Rider.app/</string><key>_CFURLStringType</key><integer>15</integer></dict></dict><key>tile-type</key><string>url-tile</string></dict>";
        string rider = Tile("Rider", "file:///Applications/Rider.app/", "com.jetbrains.rider"), riderOld = Tile("Rider 2024", "file:///Applications/Rider%202024.app/", "com.jetbrains.rider"), mail = Tile("Mail", "file:///System/Applications/Mail.app/", "com.apple.mail"), chrome = Tile("Google Chrome &amp; Co", "file:///Applications/Google%20Chrome.app/", "com.google.Chrome", extra: "<key>file-mod-date</key><integer>262342345345</integer><key>is-beta</key><false/><key>x</key><real>1.5</real><key>when</key><date>2026-01-02T03:04:05Z</date>");
        string folder = Tile("Downloads", "file:///Users/deniz/Downloads/", "", type: "directory-tile"), fake = Tile("Rider", "file:///Applications/Rider.app/", "", type: "directory-tile"), riderInTrash = Tile("Rider", "file:///Users/deniz/.Trash/Rider.app/", "com.jetbrains.rider");
        Func<DockIcon, bool?> Of(string app, string id) => i => MacDock.BelongsTo(i, app, id, Home);
        var full = Export(new[] { mail, Spacer, rider, Odd, riderOld, chrome, Web, rider }, new[] { folder, fake, rider }, new[] { chrome, riderInTrash });
        var want = Canon(Doc(Export(new[] { mail, Spacer, Odd, riderOld, chrome, Web }, new[] { folder, fake }, new[] { chrome })).Root); var got = After(full, Of("/Applications/Rider.app", "com.jetbrains.rider"));
        check("Dock: only the icons of the removed app go, everything else stays the same", got == want && got != Canon(Doc(full).Root), got == want ? null : got);
        var none = Export(new[] { mail, riderOld, chrome }, new[] { folder }); check("Dock: nothing to remove, nothing changes", After(none, Of("/Applications/Rider.app", "com.jetbrains.rider")) == Canon(Doc(none).Root) && After(Export(), Of("/Applications/Rider.app", "x.y.z")) != null, null);
        var turkish = Export(new[] { mail, Tile("Çizim Şöleni İ", Url(nfd), "com.maker.cizim") }); check("Dock: an app with Turkish letters is found", After(turkish, Of(nfc, "com.maker.cizim")) == Canon(Doc(Export(new[] { mail })).Root) && After(turkish, Of(nfd + "/", "")) == Canon(Doc(Export(new[] { mail })).Root), null);
        // the name was taken in the Trash, so macOS added the time
        string Trashed(string name, string id = "com.jetbrains.rider") => Tile("Rider", "file:///Users/deniz/.Trash/" + Uri.EscapeDataString(name) + "/", id);
        check("Dock: an icon that leads to the renamed app in the Trash goes", After(Export(new[] { mail, Trashed("Rider 14.22.01.app"), Trashed("Rider 2.22.01 PM.app") }), Of("/Applications/Rider.app", "com.jetbrains.rider")) == Canon(Doc(Export(new[] { mail })).Root), null);
        var others = Export(new[] { Trashed("Rider 14.22.01.app", "com.other.app"), Trashed("Riderx.app"), Trashed("Rider notes.txt"), Tile("Rider", "file:///Applications/Rider%2014.22.01.app/", "com.jetbrains.rider") }); check("Dock: other things in the Trash and other copies stay", After(others, Of("/Applications/Rider.app", "com.jetbrains.rider")) == Canon(Doc(others).Root), null);
        check("Dock: names that only look alike stay", After(Export(new[] { Tile("rider", "file:///Applications/rider.app/", "a.b.c"), Tile("Rider", "file:///Applications/Rider.app/Contents/Helper.app/", "a.b.d") }), Of("/Applications/Rider.app", "com.jetbrains.rider")).Contains("Helper"), null);
        check("Dock: an unclear entry of the same app means hands off", After(Export(new[] { rider, Tile("Rider", "file:///Applications/%FF.app/", "com.jetbrains.rider") }), Of("/Applications/Rider.app", "com.jetbrains.rider")) == null, null);
        check("Dock: broken text means hands off", MacDock.Plan(new[] { "<plist><array><dict>" }, _ => true) == null && MacDock.Plan(new[] { "<plist><dict/></plist>" }, _ => true) == null && MacDock.Plan(new[] { "" }, _ => true) == null, null);

        // ---------- icons whose app is gone ----------
        var disk = new Dictionary<string, string[]> { ["/Applications"] = new[] { "Safari.app", "Tools", "Empty" }, ["/Applications/Tools"] = new[] { "a.app" }, ["/Applications/Empty"] = Array.Empty<string>(), [Home] = new[] { "Applications", "Library", "Server" }, [Home + "/Applications"] = Array.Empty<string>() };
        bool Gone(string path, string id = "com.maker.x") => MacDock.IsGone(new DockIcon(0, 0, "x", path, id), Home, d => disk.GetValueOrDefault(d));
        check("gone apps: provably missing ones", Gone("/Applications/Rider.app") && Gone("/Applications/Tools/Rider.app") && Gone("/Applications/Old/Rider.app") && Gone(Home + "/Applications/Rider.app") && Gone(Home + "/.Trash/Rider.app"), null);
        check("gone apps: never judged without proof", !Gone("/Applications/safari.app") && !Gone("/Applications/Tools/a.app") && !Gone("/Volumes/USB/Rider.app") && !Gone("/Applications/Empty/Rider.app") && !Gone(Home + "/Server/Rider.app") && !Gone("/opt/Rider.app") && !Gone("/Users/other/Applications/Rider.app") && !Gone(Home + "/Library/CloudStorage/X/Rider.app") && !Gone("/Applications/Launchpad.app", "com.apple.launchpad") && !Gone("/Applications/notes.txt") && !Gone(null), null);

        // ---------- login items and JetBrains folders ----------
        LaunchItem Item(string program, params string[] args) => new() { Label = "x", Program = program, Args = args };
        const string App = "/Applications/Rider.app"; check("login items: only those that point into the app", MacStartupEngine.PointsInto(Item(App + "/Contents/MacOS/rider"), App) && MacStartupEngine.PointsInto(Item("/usr/bin/open", "/usr/bin/open", "-a", App + "/"), App) && !MacStartupEngine.PointsInto(Item("/Applications/Rider.app2/x"), App) && !MacStartupEngine.PointsInto(Item("/usr/bin/open", "open", "Rider.app"), App) && !MacStartupEngine.PointsInto(Item(null), App), null);
        string jb = Path.Combine(box, "jetbrains"), lib = Path.Combine(jb, "Library"); string Info(string app, string json) { var a = Path.Combine(jb, app); Directory.CreateDirectory(Path.Combine(a, "Contents", "Resources")); File.WriteAllText(Path.Combine(a, "Contents", "Resources", "product-info.json"), json); return a; }
        string Json(string dir, string vendor = "JetBrains") => $"{{\"name\":\"JetBrains Rider\",\"version\":\"2025.3\",\"productCode\":\"RD\",\"dataDirectoryName\":\"{dir}\",\"productVendor\":\"{vendor}\"}}";
        var r1 = Info("Rider.app", Json("Rider2025.3")); check("JetBrains: the folder name comes from the app and must look right", MacAppsEngine.JetBrainsFolder(r1) == "Rider2025.3" && new[] { "..", "", "Rider", "Rider2025.3/../x", "Toolbox", "Rider2025.3\\n" }.All(x => MacAppsEngine.JetBrainsFolder(Info("Bad.app", Json(x))) == null) && MacAppsEngine.JetBrainsFolder(Info("Studio.app", Json("AndroidStudio2024.1", "Google"))) == null && MacAppsEngine.JetBrainsFolder(jb) == null, MacAppsEngine.JetBrainsFolder(r1));
        foreach (var d in new[] { "Application Support", "Caches", "Logs" }) foreach (var v in new[] { "Rider2025.3", "Rider2025.2", "PyCharm2025.3", "consentOptions" }) Directory.CreateDirectory(Path.Combine(lib, d, "JetBrains", v));
        var left = MacAppsEngine.JetBrainsLeftovers(jb, "Rider2025.3", Array.Empty<string>()); check("JetBrains: exactly this product and version", left.Count == 3 && left.All(x => Path.GetFileName(x.path) == "Rider2025.3") && left.Select(x => x.kind).SequenceEqual(new[] { "settings", "caches", "logs" }), string.Join(" | ", left));
        check("JetBrains: nothing if another app uses the same folders", MacAppsEngine.JetBrainsLeftovers(jb, "Rider2025.3", new[] { r1 }).Count == 0 && MacAppsEngine.JetBrainsLeftovers(jb, null, Array.Empty<string>()).Count == 0, null);

        if (!OperatingSystem.IsMacOS()) return;
        Console.WriteLine("the Dock's settings, only read"); bool seen = false; check("Dock: its settings can be read and nothing is changed", MacNative.EditDock(MacDock.Keys, l => { seen = true; return MacDock.Plan(l, _ => false); }) == false && seen, null);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))) { check("SKIPPED, only on a test machine: the real Dock and quitting an app", true, null); return; }
        await RealDock(check, box); await RealQuit(check);
    }

    static async Task<XDocument> Exported() => Doc((await Files.Tool("/usr/bin/defaults", 30_000, "export", "com.apple.dock", "-")).output);

    /// <summary>Adds an icon to the real Dock of a test machine and removes it with Tidy's own code. Everything else has to be the same before and after.</summary>
    static async Task RealDock(Action<string, bool, object> check, string box)
    {
        var app = Path.Combine(box, "Çizim Şöleni (1).app"); const string Id = "com.creaps.tidytest"; Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS")); File.Copy("/bin/sleep", Path.Combine(app, "Contents", "MacOS", "nap"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\"><dict><key>CFBundleIdentifier</key><string>{Id}</string><key>CFBundleName</key><string>Tidy test</string><key>CFBundleExecutable</key><string>nap</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>");
        string kept = Tile("Calculator", "file:///System/Applications/Calculator.app/", "com.apple.calculator"), mine = Tile("Tidy test", "file://" + string.Join("/", app.Normalize(NormalizationForm.FormD).Split('/').Select(Uri.EscapeDataString)) + "/", Id);
        Task<(int exit, string output)> Add(string list, string tile) => Files.Tool("/usr/bin/defaults", 30_000, "write", "com.apple.dock", list, "-array-add", tile);
        foreach (var (list, tile) in new[] { ("persistent-apps", mine), ("persistent-apps", Spacer), ("persistent-apps", kept), ("persistent-others", mine) }) { var (exit, text) = await Add(list, tile); if (exit != 0) { check("Dock: the test icon could be added", false, text); return; } }
        await Files.Tool("/usr/bin/killall", 10_000, "Dock"); await Task.Delay(6000);

        int Mine(XDocument d) => MacDock.Plan(Lists(d), i => MacDock.BelongsTo(i, app, Id, Home)) is { } p ? p.Sum(x => x.Length) : -1;
        XDocument Others(XDocument d) => Without(d, i => MacDock.BelongsTo(i, app, Id, Home));
        var before = await Exported(); int icons = Mine(before); check("Dock: the test icon is in the real Dock", icons >= 1, icons); if (icons < 1) return;
        check("Dock: an app that is still there keeps its icon", await MacDock.Remove(app, Id) == DockResult.NoIcon && Mine(await Exported()) == icons, null);
        Directory.Delete(app, true);
        // first only the settings, so nothing the Dock writes at its start is mistaken for Tidy's work
        before = await Exported(); var expected = Canon(Others(before).Root);
        var changed = MacNative.EditDock(MacDock.Keys, l => MacDock.Plan(l, i => MacDock.BelongsTo(i, app, Id, Home))); var after = await Exported();
        check("Dock: the real settings lose this icon and nothing else", changed == true && Mine(after) == 0 && Canon(after.Root) == expected, changed + (Canon(after.Root) == expected ? "" : "\nexpected " + expected + "\nis       " + Canon(after.Root)));
        // and the whole way, with the restart
        await Add("persistent-apps", mine); var result = await MacDock.Remove(app, Id); await Task.Delay(5000); after = await Exported();
        string Icons(XDocument d) => string.Join("|", Lists(d).Take(2).SelectMany((x, i) => x == null ? new() : MacDock.Read(i, x)).Select(i => i.Path)); var (up, _) = await Files.Tool("/usr/bin/pgrep", 10_000, "-x", "Dock");
        check("Dock: removed for good, the Dock is back with all other icons", result == DockResult.Removed && Mine(after) == 0 && up == 0 && Icons(after).Contains("Calculator.app") && Icons(after) == Icons(Others(before)), $"{result}, Dock {up}, {Icons(after)}");
        check("Dock: nothing left to do the second time", await MacDock.Remove(app, Id) == DockResult.NoIcon, null);
    }

    /// <summary>Opens the Calculator and asks it to quit the way "Quit and remove" does. It is not removed.</summary>
    static async Task RealQuit(Action<string, bool, object> check)
    {
        const string App = "/System/Applications/Calculator.app"; if (await MacAppsEngine.IsRunning(App)) { check("SKIPPED, the Calculator is open already", true, null); return; }
        await Files.Tool("/usr/bin/open", 30_000, "-g", App); for (int i = 0; i < 60 && !await MacAppsEngine.IsRunning(App); i++) await Task.Delay(500);
        if (!await MacAppsEngine.IsRunning(App)) { check("SKIPPED, the Calculator doesn't open here", true, null); return; }
        await Task.Delay(2000); var sw = System.Diagnostics.Stopwatch.StartNew(); var still = await MacAppsEngine.Quit(App, 30); check("an open app quits when asked", still.Count == 0 && !await MacAppsEngine.IsRunning(App), $"{sw.Elapsed.TotalSeconds:0.0} s {string.Join(", ", still)}");
    }
}
#endif
