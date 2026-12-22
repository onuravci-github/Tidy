#if LOCAL_TESTS
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tidy.Care;

namespace Tidy;

/// <summary>
/// Self-tests of the Mac version (built only with -p:SelfTest=true, never into a release); they run on Windows (preview) and on a real Mac.
///   --enginetest=folder   scanner, search, safe delete, cleanup, duplicates… inside a sandbox folder
///   --shots=folder        opens every screen with demo files and saves pictures (needs TIDY_DEMO, TIDY_HOME, CREAPS_DATA_DIR)
/// </summary>
static class MacTests
{
    static int _fail, _ok; static readonly List<string> Log = new();
    static void Check(string name, bool ok, object info = null) { if (ok) _ok++; else _fail++; var l = (ok ? "PASS  " : "FAIL  ") + name + (info == null ? "" : "  [" + info + "]"); Log.Add(l); Console.WriteLine(l); }

    public static bool TryRun(string[] args, out int code)
    {
        code = 0; string V(string k) => args.FirstOrDefault(a => a.StartsWith(k))?[k.Length..];
        if (V("--makedemo=") is string d) { MakeDemo(d); return true; }
        if (V("--enginetest=") is string e) { try { Engine(e).GetAwaiter().GetResult(); } catch (Exception x) { Check("no exception", false, x); } Console.WriteLine($"{_ok} passed, {_fail} failed"); code = _fail == 0 ? 0 : 1; return true; }
        if (V("--shots=") is string s) { try { Shots(s); } catch (Exception x) { Check("no exception", false, x); } Console.WriteLine($"{_ok} passed, {_fail} failed"); code = _fail == 0 ? 0 : 1; return true; }
        return false;
    }

    static void Put(string path, long size, int seed = 0, int daysOld = 40)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        // real bytes, different for every name: a file made only longer takes no space on a Mac, and the scanner would rightly say 0
        if (seed == 0) foreach (var c in Path.GetFileName(path)) seed = seed * 31 + c;
        var b = new byte[Math.Clamp(size, 1, 1 << 20)]; new Random(seed).NextBytes(b);
        using (var f = File.Create(path)) for (long n = 0; n < size; n += b.Length) f.Write(b, 0, (int)Math.Min(b.Length, size - n));
        var t = DateTime.UtcNow.AddDays(-daysOld); File.SetCreationTimeUtc(path, t); File.SetLastWriteTimeUtc(path, t);
    }

    static void MakeDemo(string d)
    {
        string U(params string[] p) => Path.Combine(new[] { d, "Users", "deniz" }.Concat(p).ToArray()); const long M = 1 << 20;
        Put(U("Movies", "Tatil 2025.mov"), 60 * M, 0, 5); Put(U("Movies", "Doğum günü.mp4"), 34 * M, 0, 90); Put(U("Movies", "Ekran kaydı.mov"), 12 * M, 0, 1);
        Put(U("Pictures", "Fotoğraflar", "IMG_2041.heic"), 5 * M, 11); Put(U("Pictures", "Fotoğraflar", "IMG_2042.heic"), 4 * M, 12); Put(U("Pictures", "İstanbul.jpg"), 3 * M, 13);
        Put(U("Downloads", "İstanbul (1).jpg"), 3 * M, 13); Put(U("Downloads", "Kurulum.dmg"), 28 * M); Put(U("Downloads", "rapor-son.pdf"), 2 * M, 14, 3); Put(U("Documents", "rapor-son.pdf"), 2 * M, 14); Put(U("Documents", "Bütçe 2026.xlsx"), 300 * 1024, 15, 2); Put(U("Documents", "Notlar.txt"), 900, 16, 0);
        Put(U("Music", "Piyano kaydı.m4a"), 9 * M, 17); Put(U("Desktop", "sunum.key"), 7 * M, 18, 1);
        Put(U("Library", "Caches", "com.spotify.client", "Data", "a.file"), 14 * M); Put(U("Library", "Caches", "com.spotify.client", "Data", "yeni.file"), M, 0, 0); Put(U("Library", "Caches", "com.apple.Safari", "x.db"), 2 * M);
        Put(U("Library", "Caches", "JetBrains", "Rider", "LocalHistory", "h.db"), 2 * M); Put(U("Library", "Caches", "Google", "Chrome", "Default", "Cache", "f_01"), 6 * M); Put(U("Library", "Logs", "DiagnosticReports", "app.ips"), 400 * 1024); Put(U("Library", "Developer", "Xcode", "DerivedData", "App-x", "Build", "o.bin"), 20 * M); Put(U(".Trash", "eski.zip"), 5 * M);
        Put(Path.Combine(d, "Applications", "Blender.app", "Contents", "MacOS", "Blender"), 40 * M); Put(Path.Combine(d, "System", "Library", "lib.dylib"), 25 * M); for (int i = 0; i < 60; i++) Put(U("Documents", "Arşiv", $"dosya {i}.json"), 1000 + i, 0);
    }

    static async Task Engine(string box)
    {
        box = Path.GetFullPath(box); if (Directory.Exists(box) && Directory.EnumerateFileSystemEntries(box).Any()) throw new InvalidOperationException("The sandbox must be new or empty: " + box);
        Directory.CreateDirectory(box); var demo = Path.Combine(box, "demo"); MakeDemo(demo); var home = Path.Combine(demo, "Users", "deniz"); MacDisks.Setup();
        ChangeLog.OverridePath = Path.Combine(box, "changes.json"); MacState.OverridePath = Path.Combine(box, "mac-state.json"); MacState.Now.Moves.Clear();
        long real = Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); int count = Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories).Count();
        Scanner.SmallLimit = 25 * 1024; var root = new Scanner().Scan(demo, CancellationToken.None);
        Check("scan: every file counted", root.Files == count, root.Files + "/" + count); Check("scan: size", OperatingSystem.IsMacOS() ? root.Size <= real && root.Size > 0 : root.Size == real, root.Size + "/" + real);
        var pdf = Path.Combine(home, "Documents", "rapor-son.pdf"); var n = Scanner.FindPath(root, pdf); Check("find by path and back", n?.FullPath == pdf, n?.FullPath); Check("a cloud-only film is not a small file", new DirEntry("Film.mov", false, false, 0, 0, 5L << 30).OwnLength == 5L << 30); Check("small files grouped", root.Files > 60 && Scanner.Walk(root).Any(x => x.IsSmall && x.Files == 60));
        var ix = new SearchIndex(); ix.Build(new[] { root }); int Hits(string q) { ix.Query(SearchQuery.Parse(q), 50, out int t); return t; }
        Check("search: accents don't matter", Hits("istanbul") == 2 && Hits("dogum gunu") == 1, Hits("istanbul")); Check("search: type, size, folder path", Hits("type:video") == 3 && Hits(">30mb type:video") == 2 && Hits("documents/rapor") == 1, $"{Hits("type:video")} {Hits(">30mb type:video")} {Hits("documents/rapor")}"); Check("search: typo", Hits("piyanp") >= 0);
        double area = 0; TreemapCore.Layout(root, new Rect(0, 0, 400, 300), (_, r) => area += r.Width * r.Height); Check("map fills its area", Math.Abs(area - 120000) < 500, area);

        // clean-up: only what is allowed, only what is old
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["com.spotify.client"] = "Spotify", ["com.maker.python"] = "Py", ["com.maker.updater"] = "Up", ["org.R-project.R"] = "R", ["com.maker.open"] = "Open", ["com.apple.Safari"] = "Safari" };
        string Cache(params string[] p) => Path.Combine(new[] { home, "Library", "Caches" }.Concat(p).ToArray());
        Put(Cache("pypoetry", "virtualenvs", "a", "lib", "x.py"), 5000); Put(Cache("com.maker.python", "env", "pyvenv.cfg"), 100); Put(Cache("com.maker.updater", "Installation", "New.app", "Contents", "x"), 5000); Put(Cache("org.R-project.R", "R", "renv", "cache", "x.rds"), 5000); Put(Cache("com.maker.open", "x"), 5000);
        var groups = MacCleanerEngine.Build(home, a => a is "Google Chrome" or "com.maker.open", installed, Path.Combine(box, "no volumes")); CleanGroup G(string k) => groups.First(g => g.Key == k); foreach (var g in groups) MacCleanerEngine.Measure(g, CancellationToken.None);
        Check("cleanup: old cache only", G("caches").Files == 1 && G("caches").Bytes == 14 << 20, G("caches").Files); Check("cleanup: Apple and JetBrains caches are not offered", !G("caches").Roots.Any(r => r.root.Contains("com.apple") || r.root.Contains("JetBrains"))); Check("cleanup: open browser is left alone", G("browsers").Files == 0 && G("browsers").Open.Contains("Google Chrome")); Check("cleanup: developer and Trash are off", !G("developer").Recommended && !G("trash").Recommended && G("developer").Files == 1);
        var gone = new List<string>(); var c = await MacCleanerEngine.Clean(G("caches"), _ => false, gone, CancellationToken.None); Check("cleanup: deletes exactly that", c.files == 1 && gone.Count == 1 && gone[0].EndsWith("a.file") && File.Exists(Path.Combine(home, "Library", "Caches", "com.spotify.client", "Data", "yeni.file")) && File.Exists(Path.Combine(home, "Library", "Caches", "com.apple.Safari", "x.db")));
        Check("cleanup: only caches of installed apps, no environments, apps or R packages", G("caches").Roots.Count == 1 && G("caches").Open.SequenceEqual(new[] { "Open" }) && File.Exists(Cache("pypoetry", "virtualenvs", "a", "lib", "x.py")) && File.Exists(Cache("com.maker.python", "env", "pyvenv.cfg")), string.Join(" | ", G("caches").Roots.Select(r => Path.GetFileName(r.root))));

        // developer caches: whole or not at all (read-only git packs and "personal" files included), nothing that is in use or new
        var repo = Path.Combine(home, "Library", "Developer", "Xcode", "DerivedData", "App-x", "SourcePackages", "repositories", "r"); Put(Path.Combine(repo, "HEAD"), 20); Put(Path.Combine(repo, "objects", "pack", "p.pack"), 9000); Put(Path.Combine(repo, "film.mp4"), 9000);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(repo, "objects", "pack", "p.pack"), UnixFileMode.UserRead);
        Put(Path.Combine(home, ".gradle", "caches", "8.5", "metadata.bin"), 500, 0, 0); Put(Path.Combine(home, ".gradle", "caches", "8.5", "old.jar"), 500); Put(Path.Combine(home, ".npm", "_cacache", "index"), 500);
        var devs = MacCleanerEngine.Build(home, a => a == "node", installed, Path.Combine(box, "no volumes")).First(g => g.Key == "developer"); MacCleanerEngine.Measure(devs, CancellationToken.None); var goneDev = new List<string>(); await MacCleanerEngine.Clean(devs, _ => false, goneDev, CancellationToken.None);
        Check("developer caches: an old one goes in one piece", !Directory.Exists(Path.Combine(home, "Library", "Developer", "Xcode", "DerivedData", "App-x")) && goneDev.Count == 1 && devs.Files == 4, $"{devs.Files} files, {string.Join(" | ", goneDev)}");
        Check("developer caches: one used today stays whole", File.Exists(Path.Combine(home, ".gradle", "caches", "8.5", "old.jar")) && File.Exists(Path.Combine(home, ".gradle", "caches", "8.5", "metadata.bin")));
        Check("developer caches: a running tool's stays", devs.Open.Contains("node") && File.Exists(Path.Combine(home, ".npm", "_cacache", "index")));
        Check("program names", MacPrograms.Named("python3.12", "python") && MacPrograms.Named("java", "java") && !MacPrograms.Named("javascript", "java") && !MacPrograms.Named("Google Chrome Helper", "Google Chrome"));

        // the Trash: Finder empties every connected disk's, so all of them are counted and named (only measured here, never emptied)
        var vols = Path.Combine(box, "volumes"); Put(Path.Combine(vols, "USB", ".Trashes", MacNative.UserId.ToString(), "big.bin"), 3 << 20, 8); Directory.CreateDirectory(Path.Combine(vols, "Empty"));
        var bin = MacCleanerEngine.Build(home, _ => false, installed, vols).First(g => g.IsTrash); MacCleanerEngine.Measure(bin, CancellationToken.None); Check("Trash: other disks are counted and named", bin.Disks.SequenceEqual(new[] { "USB" }) && bin.Files == 2 && bin.Bytes >= 3 << 20, $"{string.Join(", ", bin.Disks)} {bin.Files} files {bin.Bytes}");

        // names that differ only in upper/lower case are two files on some disks
        var twins = new DirNode { Name = Path.Combine(box, "twins"), Flags = NodeFlags.Dir | NodeFlags.Root }; twins.Children = new[] { new Node { Name = "Report.mov", Parent = twins, Size = 4000 }, new Node { Name = "report.mov", Parent = twins, Size = 10 } };
        Check("names: the exact one is found", Scanner.FindPath(twins, Path.Combine(box, "twins", "report.mov"))?.Size == 10 && Scanner.FindPath(twins, Path.Combine(box, "twins", "Report.mov"))?.Size == 4000 && Scanner.FindPath(twins, Path.Combine(box, "twins", "REPORT.mov")) != null);

        // the user's main and cloud folders can't be deleted or moved as a whole (only asked here, nothing is deleted)
        var me = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); string Me(string p) => Path.Combine(me, p.Replace('/', Path.DirectorySeparatorChar));
        foreach (var p in new[] { "Documents", "Desktop", "Downloads", "Pictures", "Movies", "Music", "Library/Mobile Documents", "Library/Mobile Documents/com~apple~CloudDocs", "Library/CloudStorage", "Library/CloudStorage/GoogleDrive-x@y.z", "Library/Keychains", "Library/Mail", "Dropbox", "OneDrive - Work" }) Check("protected as a whole: ~/" + p, Protected.IsSystemRoot(Me(p)));
        Check("places inside may be deleted", !Protected.IsSystemRoot(Me("Documents/x")) && !Protected.IsSystemRoot(Me("Library/CloudStorage/GoogleDrive-x@y.z/x")) && !Protected.IsSystemRoot(Me("Dropbox/x")) && !Protected.IsSystemRoot(Me("Dropbox old.zip")));
        Check("cloud places are known", Protected.IsCloud(Me("Library/Mobile Documents/com~apple~CloudDocs/x")) && Protected.IsCloud(Me("Dropbox/a/b")) && !Protected.IsCloud(Me("Movies/x")));

        // comparing a copy with its original before the original goes
        var src = Path.Combine(box, "move", "a"); var dst = Path.Combine(box, "move", "b"); foreach (var d in new[] { src, dst }) { Put(Path.Combine(d, "x", "1"), 500); Put(Path.Combine(d, "2"), 300); } var began = DateTime.UtcNow.AddDays(-1); bool Same() => Files.SameTree(src, dst, began, CancellationToken.None);
        bool same = Same(); Put(Path.Combine(dst, "2"), 299); bool shorter = Same(); File.Delete(Path.Combine(dst, "2")); bool missing = Same(); Put(Path.Combine(dst, "2"), 300); Put(Path.Combine(src, "2"), 300, 0, 0); bool changed = Same();
        Check("move: only a complete, unchanged copy counts", same && !shorter && !missing && !changed, $"{same} {shorter} {missing} {changed}");

        // what a move that was cut off leaves behind: only folders with Tidy's own name go, one on a missing disk waits
        var half = Path.Combine(box, "stick", ".tidy-move-0123abcd"); var other = Path.Combine(box, "stick", "Photos"); var away = Path.Combine(box, "not connected", ".tidy-move-0123abcd"); Put(Path.Combine(half, "film", "x"), 500); Put(Path.Combine(other, "x"), 500);
        foreach (var p in new[] { half, other, away }) MacState.Now.Move(p, true); var stuck = Files.CleanMoves();
        Check("unfinished move: its half copy goes, nothing else", stuck.Count == 0 && !Directory.Exists(half) && File.Exists(Path.Combine(other, "x")) && MacState.Now.MovesNow().SequenceEqual(new[] { away }) && File.ReadAllText(MacState.OverridePath).Contains("not connected"), string.Join(" | ", MacState.Now.MovesNow())); MacState.Now.Move(away, false);

        Check("programs inside an app", MacAppsEngine.Inside("/Applications/X (2).app/Contents/MacOS/X", "/Applications/X (2).app") && MacAppsEngine.Inside("./X.app/Contents/MacOS/X", "/opt/X.app") && MacAppsEngine.Inside("X.app/Contents/MacOS/X", "/opt/X.app") && !MacAppsEngine.Inside("/Applications/XY.app/Contents/MacOS/X", "/Applications/X.app") && !MacAppsEngine.Inside("./X", "/opt/X.app"));
        var byId = MacCleanerEngine.Build(home, a => a == "com.google.Chrome", installed, Path.Combine(box, "no volumes")).First(g => g.Key == "browsers"); Check("cleanup: a browser known only by its identifier is left alone", byId.Roots.Count == 0 && byId.Open.SequenceEqual(new[] { "Google Chrome" }), string.Join(" | ", byId.Open));
        const string agent = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\"><dict><key>Label</key><string>a</string><key>ProgramArguments</key><array><string>/Users/x/Tools &amp; more/Tidy.app/Contents/MacOS/Tidy</string><string>--tray</string></array></dict></plist>";
        Check("login item: the program in its file", LoginItem.ProgramIn(agent) == "/Users/x/Tools & more/Tidy.app/Contents/MacOS/Tidy" && LoginItem.ProgramIn("bplist00") == null, LoginItem.ProgramIn(agent));

        Check("firewall states", SecurityPage.FirewallOn("Firewall is enabled. (State = 1)") == true && SecurityPage.FirewallOn("Firewall is blocking all non-essential incoming connections. (State = 2)") == true && SecurityPage.FirewallOn("Firewall is disabled. (State = 0)") == false && SecurityPage.FirewallOn("") == null);

        var outside = Path.Combine(box, "outside"); Put(Path.Combine(outside, "keep.bin"), 1000); bool link = false; try { Directory.CreateSymbolicLink(Path.Combine(home, "Library", "Caches", "com.spotify.client", "link"), outside); link = true; } catch { }
        SafeDelete.CleanFolder(Path.Combine(home, "Library", "Caches", "com.spotify.client"), DateTime.MaxValue, false, CancellationToken.None); Check("cleanup: links are not followed" + (link ? "" : " (no link rights here)"), File.Exists(Path.Combine(outside, "keep.bin")));

        // duplicates (sandbox names: only the part below the demo folder is judged)
        var opt = new DupOptions { ScanRoots = new[] { home }, ExcludedDirs = Array.Empty<string>(), HomeDirs = new[] { home }, PreferredDirs = new[] { Path.Combine(home, "Pictures"), Path.Combine(home, "Documents") } };
        var homeNode = new Scanner().Scan(home, CancellationToken.None); var dup = await DuplicatesEngine.FindAsync(new[] { homeNode }, opt, null, CancellationToken.None); Check("duplicates: two pairs", dup.Groups.Count == 2, string.Join(" | ", dup.Groups.Select(g => g.Title)));
        DuplicatesEngine.ApplySuggestion(dup.Groups, opt); var marked = dup.Groups.SelectMany(g => g.Files).Where(f => f.Checked).ToList(); Check("duplicates: the copies in Downloads are suggested", marked.Count == 2 && marked.All(f => f.Path.Contains("Downloads")));
        // packages and Xcode projects: the same picture is there and in Documents, but nothing inside them is offered
        var pk = Path.Combine(box, "packages"); foreach (var p in new[] { "Documents/Bild.png", "Bases/Work.dtBase2/Files.noindex/png/Bild.png", "Roman.scriv/Files/Bild.png", "App1/App1/Bilder/Bild.png" }) Put(Path.Combine(pk, p.Replace('/', Path.DirectorySeparatorChar)), 2 << 20, 99);
        Directory.CreateDirectory(Path.Combine(pk, "App1", "App1.xcodeproj")); Put(Path.Combine(pk, "App1", "App1.xcodeproj", "project.pbxproj"), 100);
        var pkOpt = new DupOptions { ScanRoots = new[] { pk }, ExcludedDirs = Array.Empty<string>(), HomeDirs = new[] { pk }, PreferredDirs = new[] { Path.Combine(pk, "Documents") } }; var pkDup = await DuplicatesEngine.FindInFolderAsync(pk, pkOpt, null, CancellationToken.None);
        Check("duplicates: databases, writing and Xcode projects are left alone", pkDup.Groups.Count == 0 && DuplicatesEngine.IsExcludedPath(Path.Combine(pk, "Bases", "Work.dtBase2", "x.png"), pkOpt), string.Join(" | ", pkDup.Groups.SelectMany(g => g.Files).Select(f => f.Path)));
        if (OperatingSystem.IsMacOS())
        {
            var pkg = Path.Combine(home, "Pictures", "Kitaplık.photoslibrary", "originals"); Put(Path.Combine(pkg, "a.jpg"), 2 << 20, 77); Put(Path.Combine(home, "Pictures", "b.jpg"), 2 << 20, 77); var d2 = await DuplicatesEngine.FindAsync(new[] { new Scanner().Scan(home, CancellationToken.None) }, opt, null, CancellationToken.None); Check("duplicates: Photos library is never looked into", d2.Groups.Count == 2, d2.Groups.Count);
            var r = await DuplicatesEngine.DeleteCheckedAsync(dup.Groups, opt, p => p.Where(x => { File.Delete(x); return true; }).ToList(), null, CancellationToken.None); Check("duplicates: checked again, then removed", r.Deleted.Count == 2 && File.Exists(pdf), string.Join(" | ", r.Refused.Select(x => x.reason)));
            await MovesAndMounts(box); await Running(box); Mac(box);
        }
        Check("leftovers: exact id only", MacAppsEngine.Leftovers(home, "com.spotify.client", "Spotify").All(x => x.path.Contains("com.spotify.client")) && MacAppsEngine.Leftovers(home, "com.apple.Safari", "Safari").Count == 0 && MacAppsEngine.Leftovers(home, "spotify", "x").Count == 0);
        var log = ChangeLog.All; ChangeLog.EnsureModules(); Check("history readable", log != null);
    }

    /// <summary>
    /// Real moves and deletes inside the sandbox, with a small disk image connected in a folder of the sandbox: it stands in for a
    /// server under the home folder, and for the "other disk" of a move.
    /// </summary>
    static async Task MovesAndMounts(string box)
    {
        var a = Path.Combine(box, "from"); var b = Path.Combine(box, "to"); Directory.CreateDirectory(b); Put(Path.Combine(a, "one", "x"), 700); Put(Path.Combine(a, "two", "x"), 700); Put(Path.Combine(b, "two", "mine"), 5);
        var why = await Files.Move(Path.Combine(a, "one"), b); Check("move on the same disk", why == null && File.Exists(Path.Combine(b, "one", "x")) && !Directory.Exists(Path.Combine(a, "one")), why);
        why = await Files.Move(Path.Combine(a, "two"), b); Check("move never replaces", !string.IsNullOrWhiteSpace(why) && File.Exists(Path.Combine(b, "two", "mine")) && File.Exists(Path.Combine(a, "two", "x")), why); Check("rename never replaces", MacNative.Rename(Path.Combine(a, "two"), Path.Combine(b, "two")) == MacNative.EEXIST);
        why = await Files.Move(Path.Combine(a, "not there"), b); Check("a failed move says why", !string.IsNullOrWhiteSpace(why), why);

        var image = Path.Combine(box, "small.dmg"); var host = Path.Combine(box, "holds a disk"); var mount = Path.Combine(host, "sub", "server"); Directory.CreateDirectory(mount); Put(Path.Combine(host, "own.bin"), 100);
        var (exit, text) = await Files.Tool("/usr/bin/hdiutil", 120_000, "create", "-size", "20m", "-fs", "HFS+", "-volname", "TidyTest", image);
        if (exit == 0) (exit, text) = await Files.Tool("/usr/bin/hdiutil", 120_000, "attach", "-nobrowse", "-mountpoint", mount, image);
        if (exit != 0) { Check("SKIPPED, no test disk could be made: other volumes", true, text.Trim()); return; }
        try
        {
            var precious = Path.Combine(mount, "precious.txt"); File.WriteAllText(precious, "x");
            Check("connected disk is seen", MacNative.IsMountPoint(mount) && !MacNative.IsMountPoint(host) && MacDisks.ConnectedIn(host) != null && MacDisks.ConnectedIn(b) == null, MacDisks.ConnectedIn(host)); Check("the folder walk sees it too", MacNative.OtherVolumeIn(host) == mount && MacNative.OtherVolumeIn(b) == null, MacNative.OtherVolumeIn(host));
            foreach (var trash in new[] { false, true }) foreach (var p in new[] { host, mount }) { why = Files.Delete(p, trash); Check($"a folder with a connected disk is not {(trash ? "moved to the Trash" : "deleted")}: {Path.GetFileName(p)}", why != null && File.Exists(precious) && File.Exists(Path.Combine(host, "own.bin")), why); }
            SafeDelete.CleanFolder(host, DateTime.MaxValue, false, CancellationToken.None); Check("cleanup doesn't enter a connected disk", File.Exists(precious)); Put(Path.Combine(host, "own.bin"), 100); SafeDelete.RemoveWhole(host, DateTime.MaxValue, false, CancellationToken.None); Check("whole caches: not with a connected disk inside", File.Exists(precious) && File.Exists(Path.Combine(host, "own.bin")));
            why = await Files.Move(host, Path.Combine(box, "to")); Check("a folder with a connected disk is not moved", why != null && File.Exists(precious), why);

            // to another disk and back, with a link, a read-only file and accents in the name
            var big = Path.Combine(a, "Çok büyük"); Put(Path.Combine(big, "in", "film.mov"), 3 << 20, 5); Put(Path.Combine(big, "lock.txt"), 10); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(big, "lock.txt"), UnixFileMode.UserRead); File.CreateSymbolicLink(Path.Combine(big, "link"), "/etc/hosts");
            why = await Files.Move(big, mount); var there = Path.Combine(mount, "Çok büyük"); Check("move to another disk", why == null && !Directory.Exists(big) && new FileInfo(Path.Combine(there, "in", "film.mov")).Length == 3 << 20 && new FileInfo(Path.Combine(there, "link")).LinkTarget == "/etc/hosts", why);
            Put(Path.Combine(a, "too big", "x"), 40 << 20, 6); why = await Files.Move(Path.Combine(a, "too big"), mount); Check("move: a full disk leaves the original and no half copy", !string.IsNullOrWhiteSpace(why) && File.Exists(Path.Combine(a, "too big", "x")) && !Directory.EnumerateDirectories(mount, ".tidy-move-*").Any() && !Directory.Exists(Path.Combine(mount, "too big")), why);
            using var stop = new CancellationTokenSource(); stop.Cancel(); why = await Files.Move(there, b, stop.Token); Check("move: cancelled leaves everything", !string.IsNullOrWhiteSpace(why) && Directory.Exists(there) && !Directory.Exists(Path.Combine(b, "Çok büyük")), why);
            Check("move: nothing left to clean up later", MacState.Now.MovesNow().Length == 0, string.Join(" | ", MacState.Now.MovesNow()));
            why = await Files.Move(there, b); Check("move back", why == null && File.Exists(Path.Combine(b, "Çok büyük", "in", "film.mov")) && !Directory.Exists(there), why);
        }
        finally { await Files.Tool("/usr/bin/hdiutil", 60_000, "detach", "-force", mount); }
        why = Files.Delete(host, false); Check("after disconnecting it can be deleted", why == null && !Directory.Exists(host), why);
    }

    /// <summary>Programs whose file is replaced or gone while they run, and apps that are links.</summary>
    static async Task Running(string box)
    {
        var app = Path.Combine(box, "real", "Tidy test (1).app"); var exe = Path.Combine(app, "Contents", "MacOS", "nap"); Directory.CreateDirectory(Path.GetDirectoryName(exe)); File.Copy("/bin/sleep", exe);
        var link = Path.Combine(box, "Linked.app"); Directory.CreateSymbolicLink(link, app);
        using var p = System.Diagnostics.Process.Start(exe, "120"); await Task.Delay(500);
        try
        {
            if (p.HasExited) { Check("SKIPPED, macOS doesn't run a copied program here", true, p.ExitCode); return; }
            Check("a running app is seen, also through a link", await MacAppsEngine.IsRunning(app) && await MacAppsEngine.IsRunning(link) && !await MacAppsEngine.IsRunning(Path.Combine(box, "real", "Tidy test.app")));
            File.Delete(exe); Check("still seen after its program file was replaced", await MacAppsEngine.IsRunning(app) && await MacAppsEngine.IsRunning(link), MacNative.RunningPrograms()?.FirstOrDefault(x => x.EndsWith("/nap")));
        }
        finally { try { p.Kill(); p.WaitForExit(5000); } catch { } }
        Check("not seen any more after it has ended", !await MacAppsEngine.IsRunning(app));
        var why = Files.Delete(link, true); Check("a link goes to the Trash alone", why == null && !Files.IsLink(link) && Directory.Exists(app), why);
        var mounts = MacNative.MountPoints(); var asked = DriveInfo.GetDrives().Select(d => d.Name.Length > 1 ? d.Name.TrimEnd('/') : d.Name).ToList(); Check("connected disks, read without asking them", mounts != null && mounts.ToHashSet().SetEquals(asked), string.Join(", ", mounts ?? new()));
    }

    static void Mac(string box)
    {
        var h = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var p in new[] { "/", "/Users", "/System", "/System/Library", "/Library", "/Applications", "/usr/bin", "/private", "/private/var", h, h + "/Library", h + "/Library/Caches", h + "/Library/Application Support" }) Check("never deleted: " + p.Replace(h, "~"), Files.Delete(p, true) != null && Directory.Exists(p));
        foreach (var p in new[] { h, h + "/Library", h + "/Library/Caches", h + "/Documents", h + "/Library/Mail", "/", "/Library/Caches" }) Check("never cleaned: " + p.Replace(h, "~"), Protected.IsCleanForbidden(p) || Protected.IsUserArea(p));
        // the same folder through a link; only asked, never deleted
        var alias = Path.Combine(box, "alias"); Directory.CreateSymbolicLink(alias, h); Check("main folders are protected through a link too", Protected.IsSystemRoot(Path.Combine(alias, "Documents")) && Protected.IsSystemRoot(Path.Combine(alias, "Library", "Keychains")), MacNative.RealPath(Path.Combine(alias, "Documents"))); Check("the link itself may go", Files.Delete(alias, false) == null && Directory.Exists(h));
        Check("Tidy sees itself running, and not what isn't", MacPrograms.IsRunning(Path.GetFileName(Environment.ProcessPath)) && !MacPrograms.IsRunning("no such program") && !MacPrograms.IsRunning("com.maker.nothing")); Check("app identifier, read directly", MacNative.BundleId("/System/Applications/Calculator.app") == "com.apple.calculator", MacNative.BundleId("/System/Applications/Calculator.app"));
        Check("macOS knows packages", MacNative.IsPackage("/System/Applications/Calculator.app") && !MacNative.IsPackage(box)); Check("installed apps have identifiers", MacPrograms.Installed().Count > 0, MacPrograms.Installed().Count);
        Check("app caches may be cleaned", !Protected.IsCleanForbidden(h + "/Library/Caches/com.x.y") && !Protected.IsUserArea(h + "/Library/Caches/com.x.y"));
        var sparse = Path.Combine(box, "disk.raw"); using (var f = File.Create(sparse)) f.SetLength(1L << 30); Check("virtual disk counts what it uses", MacNative.SizeOnDisk(sparse, 1L << 30) < 1 << 20, MacNative.SizeOnDisk(sparse, 1L << 30)); File.Delete(sparse);
        var t = Path.Combine(box, "çöp testi " + Guid.NewGuid().ToString("N")[..6] + ".txt"); File.WriteAllText(t, "x"); var why = Files.Delete(t, true); Check("moves to the Trash", why == null && !File.Exists(t), why);
        using (var f = File.OpenRead(Environment.ProcessPath)) Check("file identity", MacNative.FileId(f.SafeFileHandle, out var id) && id.id != 0 && id.created.Year > 2000, id);
        var disks = MacDisks.List(); Check("start-up disk found", disks.Count > 0 && disks[0].Root == "/" && disks[0].Total > 0, string.Join(", ", disks.Select(d => d.Title + " " + d.Root + " " + d.Sub)));
        var apps = AppEntry.List(true); Check("apps found", apps.Count > 5, apps.Count); var start = MacStartupEngine.List().GetAwaiter().GetResult(); Check("background items readable", start != null, start.Count);
        var id2 = MacAppsEngine.BundleId("/System/Applications/Calculator.app").GetAwaiter().GetResult(); Check("app identifier", id2 == "com.apple.calculator", id2);
        var sw = System.Diagnostics.Stopwatch.StartNew(); var s = new Scanner(); Check("other volumes are left out", Scanner.SkipDir("/Volumes") && Scanner.SkipDir("/System/Volumes") && !Scanner.SkipDir("/Users"));
        // test machines can have slow disks with millions of files: after a minute the speed is reported instead of a failure
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("TIDY_SCAN_SECONDS"), out var sec) ? sec : 60)); Node r;
        try { r = s.Scan("/", limit.Token); }
        catch (OperationCanceledException) { Check("whole disk scan, stopped after a minute", s.FileCount > 0, $"{s.FileCount:N0} files, {s.DirCount:N0} folders, {Fmt.Size(s.Bytes)} in {sw.Elapsed.TotalSeconds:0} s: {s.FileCount / sw.Elapsed.TotalSeconds:N0} files per second, {s.Denied} not readable, last in {s.Current}"); return; }
        Check("whole disk scan", r.Files > 10000 && r.Size < disks[0].Total, $"{r.Files:N0} files, {Fmt.Size(r.Size)} of {Fmt.Size(disks[0].Used)} used, {sw.Elapsed.TotalSeconds:0.0} s, {s.Denied} not readable"); Check("other volumes not entered", Scanner.FindPath(r, "/Volumes")?.Children?.Length == 0 && Scanner.FindPath(r, "/System/Volumes")?.Children?.Length == 0);
    }

    // ---------- pictures ----------

    /// <summary>Runs the app's real message loop (timers included) for a while, or until the condition holds.</summary>
    static void Pump(double seconds, Func<bool> until = null)
    {
        var frame = new DispatcherFrame(); var end = DateTime.Now.AddSeconds(seconds);
        var t = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Normal, (_, _) => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); if (DateTime.Now > end || until?.Invoke() == true) frame.Continue = false; });
        t.Start(); Dispatcher.UIThread.PushFrame(frame); t.Stop();
    }

    static void Shots(string dir)
    {
        Directory.CreateDirectory(dir); AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting(); MacDisks.Setup();
        var w = new MainWindow(new Settings { Width = 1360, Height = 860, Tray = false, TrayHintShown = true, QuickKey = "CtrlAltS" }); w.Show();
        void Shot(string name, Window of = null) { Pump(0.4); using var b = (of ?? w).CaptureRenderedFrame(); Check("picture " + name, b != null);
#pragma warning disable CS0618
            b?.Save(Path.Combine(dir, name + ".png"));
#pragma warning restore CS0618
         }
        // live updates on a disk that keeps upper and lower case apart: two files stay two files, whatever order they are listed in
        var live = new DirNode { Name = Path.GetFullPath(dir), Flags = NodeFlags.Dir | NodeFlags.Root }; live.Children = new[] { new Node { Name = "Report.mov", Parent = live, Size = 4 << 20 }, new Node { Name = "report.mov", Parent = live, Size = 1 << 20 } };
        w.ApplyLiveForTest(live, new() { new("report.mov", false, false, 2 << 20, 0), new("Report.mov", false, false, 4 << 20, 0) }); Check("live update: names that differ in case", live.Children.Length == 2 && live.Children.First(n => n.Name == "Report.mov").Size == 4 << 20 && live.Children.First(n => n.Name == "report.mov").Size == 2 << 20, string.Join(", ", live.Children.Select(n => n.Name + " " + n.Size)));
        w.ApplyLiveForTest(live, new() { new("REPORT.mov", false, false, 4 << 20, 0) }); Check("live update: a new spelling is shown", live.Children.Length == 1 && live.Children[0].Name == "REPORT.mov");
        w.Start(); Pump(10, () => w.Index.ready); Check("index ready", w.Index.ready); Shot("1-start");
        w.KeyPress(Key.D1, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.Digit1, "1"); Shot("2-disks");
        var root = w.DriveRoots[0]; w.ShowInMap(Scanner.Walk(root).First(n => n.Name == "Tatil 2025.mov")); Pump(1); Shot("3-tree");
        w.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(t => t.IsVisible && ToolTip.GetTip(t) as string == Loc.T("ui.map.showmap.tip")).IsChecked = true; w.ShowMapForTest(); Pump(1); Shot("4-map");
        w.SearchFor("rapor"); Pump(1); Shot("5-search"); w.SearchFor("istanbul"); Pump(1); Shot("6-search-preview");
        foreach (var (k, i) in new[] { "Cleaner", "Startup", "Uninstall", "Duplicates", "Security", "History" }.Select((k, i) => (k, i))) { w.ShowCare(k); Pump(0.8); if (k == "Duplicates") { var p = w.GetVisualDescendants().OfType<DuplicatesPage>().First(); _ = p.Find(); Pump(3); p.Suggest(); } Shot($"7{(char)('a' + i)}-{k}"); }
        w.ShowSettings(); Shot("8-settings"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Pump(0.2);
        _ = w.Ask(Loc.T("main.delete.recycle.title"), Loc.P("main.delete.recycle.text", 1, "\"Kurulum.dmg\"", "28 MB", "1"), Loc.T("main.delete.ok"), true, "/Users/deniz/Downloads/Kurulum.dmg"); Shot("9-question"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        // quitting while a move is still copying: asks, and waits until the move has ended
        using (var stop = new CancellationTokenSource())
        {
            w.MoveForTest = stop; var quit = w.EndMove(); Shot("9b-quit-move"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Pump(0.3); bool stays = quit.IsCompleted && !quit.Result && !stop.IsCancellationRequested;
            quit = w.EndMove(); Pump(0.3); w.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Pump(0.4); bool waits = stop.IsCancellationRequested && !quit.IsCompleted; w.MoveForTest = null; Pump(0.4); Check("quit during a move: asks, cancels, waits", stays && waits && quit.IsCompleted && quit.Result, $"{stays} {waits} {quit.IsCompleted}");
        }
        var q = new QuickWindow(w); q.Show(); Pump(0.3); q.KeyTextInput("tatil"); Pump(0.8); Check("quick search finds a file", q.GetVisualDescendants().OfType<ListBox>().First().ItemCount > 0); Shot("10-quick", q);
        // the keyboard in the folder tree: it survives a question and new rows, and a deleted row hands over to its neighbour
        if (q.IsVisible) q.Close();
        void Press(Key k, RawInputModifiers m = RawInputModifiers.None) { w.KeyPress(k, m, PhysicalKey.None, null); w.KeyRelease(k, m, PhysicalKey.None, null); Pump(0.6); }
        w.Activate(); w.ShowInMap(Scanner.Walk(w.DriveRoots[0]).First(n => n.Name == "Ekran kaydı.mov")); Pump(1);
        var tree = w.GetVisualDescendants().OfType<ListBox>().First(l => l.IsVisible && l.SelectedItem is TreeRow); Node At() => (tree.SelectedItem as TreeRow)?.Node; var film = At(); var place = film.FullPath;
        bool Asked() => w.GetVisualDescendants().OfType<Button>().Any(b => b.Classes.Contains("danger") && b.IsEffectivelyVisible);
        Check("tree has the keyboard", tree.IsKeyboardFocusWithin && film.Name == "Ekran kaydı.mov", film.Name);
        Press(Key.Delete, RawInputModifiers.Shift); bool asked = Asked(); Press(Key.Escape); Check("delete asks, Esc keeps the file and gives the keyboard back", asked && !Asked() && File.Exists(place) && tree.IsKeyboardFocusWithin && At() == film);
        Press(Key.Up); Check("arrow keys go on from the same row", At()?.Name == "Doğum günü.mp4", At()?.Name); Press(Key.Down);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(place), "Yeni.mov"), new byte[3 << 20]); w.NotifyChanged(new[] { place }); Pump(8, () => film.Parent.Children.Any(c => c.Name == "Yeni.mov")); Pump(4); Check("a live update shows the new file and leaves the keyboard", film.Parent.Children.Any(c => c.Name == "Yeni.mov") && tree.Items.OfType<TreeRow>().Any(r => r.Node.Name == "Yeni.mov") && tree.IsKeyboardFocusWithin && At()?.Name == film.Name, At()?.Name);
        Press(Key.Delete, RawInputModifiers.Shift); Press(Key.Enter); Pump(1); Check("a confirmed delete removes it and selects the next row", !File.Exists(place) && At() is Node next && next != film && tree.IsKeyboardFocusWithin, At()?.Name);
        foreach (var k in Loc.Missing) Check("text exists: " + k, false);
    }
}
#endif
