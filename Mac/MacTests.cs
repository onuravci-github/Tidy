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
        using (var f = File.Create(path)) { if (seed != 0) { var b = new byte[Math.Min(size, 1 << 20)]; new Random(seed).NextBytes(b); for (long n = 0; n < size; n += b.Length) f.Write(b, 0, (int)Math.Min(b.Length, size - n)); } else { f.SetLength(size); if (size > 0) { f.Position = size - 1; f.WriteByte(1); } } }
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
        ChangeLog.OverridePath = Path.Combine(box, "changes.json");
        long real = Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); int count = Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories).Count();
        Scanner.SmallLimit = 25 * 1024; var root = new Scanner().Scan(demo, CancellationToken.None);
        Check("scan: every file counted", root.Files == count, root.Files + "/" + count); Check("scan: size", OperatingSystem.IsMacOS() ? root.Size <= real && root.Size > 0 : root.Size == real, root.Size + "/" + real);
        var pdf = Path.Combine(home, "Documents", "rapor-son.pdf"); var n = Scanner.FindPath(root, pdf); Check("find by path and back", n?.FullPath == pdf, n?.FullPath); Check("small files grouped", root.Files > 60 && Scanner.Walk(root).Any(x => x.IsSmall && x.Files == 60));
        var ix = new SearchIndex(); ix.Build(new[] { root }); int Hits(string q) { ix.Query(SearchQuery.Parse(q), 50, out int t); return t; }
        Check("search: accents don't matter", Hits("istanbul") == 2 && Hits("dogum gunu") == 1, Hits("istanbul")); Check("search: type, size, folder path", Hits("type:video") == 3 && Hits(">30mb type:video") == 2 && Hits("documents/rapor") == 1, $"{Hits("type:video")} {Hits(">30mb type:video")} {Hits("documents/rapor")}"); Check("search: typo", Hits("piyanp") >= 0);
        double area = 0; TreemapCore.Layout(root, new Rect(0, 0, 400, 300), (_, r) => area += r.Width * r.Height); Check("map fills its area", Math.Abs(area - 120000) < 500, area);

        // clean-up: only what is allowed, only what is old
        var groups = MacCleanerEngine.Build(home, a => a == "Google Chrome"); CleanGroup G(string k) => groups.First(g => g.Key == k); foreach (var g in groups) MacCleanerEngine.Measure(g, CancellationToken.None);
        Check("cleanup: old cache only", G("caches").Files == 1 && G("caches").Bytes == 14 << 20, G("caches").Files); Check("cleanup: Apple and JetBrains caches are not offered", !G("caches").Roots.Any(r => r.root.Contains("com.apple") || r.root.Contains("JetBrains"))); Check("cleanup: open browser is left alone", G("browsers").Files == 0 && G("browsers").Open.Contains("Google Chrome")); Check("cleanup: developer and Trash are off", !G("developer").Recommended && !G("trash").Recommended && G("developer").Files == 1);
        var gone = new List<string>(); var c = await MacCleanerEngine.Clean(G("caches"), _ => false, gone, CancellationToken.None); Check("cleanup: deletes exactly that", c.files == 1 && gone.Count == 1 && gone[0].EndsWith("a.file") && File.Exists(Path.Combine(home, "Library", "Caches", "com.spotify.client", "Data", "yeni.file")) && File.Exists(Path.Combine(home, "Library", "Caches", "com.apple.Safari", "x.db")));
        var outside = Path.Combine(box, "outside"); Put(Path.Combine(outside, "keep.bin"), 1000); bool link = false; try { Directory.CreateSymbolicLink(Path.Combine(home, "Library", "Caches", "com.spotify.client", "link"), outside); link = true; } catch { }
        SafeDelete.CleanFolder(Path.Combine(home, "Library", "Caches", "com.spotify.client"), DateTime.MaxValue, false, CancellationToken.None); Check("cleanup: links are not followed" + (link ? "" : " (no link rights here)"), File.Exists(Path.Combine(outside, "keep.bin")));

        // duplicates (sandbox names: only the part below the demo folder is judged)
        var opt = new DupOptions { ScanRoots = new[] { home }, ExcludedDirs = Array.Empty<string>(), HomeDirs = new[] { home }, PreferredDirs = new[] { Path.Combine(home, "Pictures"), Path.Combine(home, "Documents") } };
        var homeNode = new Scanner().Scan(home, CancellationToken.None); var dup = await DuplicatesEngine.FindAsync(new[] { homeNode }, opt, null, CancellationToken.None); Check("duplicates: two pairs", dup.Groups.Count == 2, string.Join(" | ", dup.Groups.Select(g => g.Title)));
        DuplicatesEngine.ApplySuggestion(dup.Groups, opt); var marked = dup.Groups.SelectMany(g => g.Files).Where(f => f.Checked).ToList(); Check("duplicates: the copies in Downloads are suggested", marked.Count == 2 && marked.All(f => f.Path.Contains("Downloads")));
        if (OperatingSystem.IsMacOS())
        {
            var pkg = Path.Combine(home, "Pictures", "Kitaplık.photoslibrary", "originals"); Put(Path.Combine(pkg, "a.jpg"), 2 << 20, 77); Put(Path.Combine(home, "Pictures", "b.jpg"), 2 << 20, 77); var d2 = await DuplicatesEngine.FindAsync(new[] { new Scanner().Scan(home, CancellationToken.None) }, opt, null, CancellationToken.None); Check("duplicates: Photos library is never looked into", d2.Groups.Count == 2, d2.Groups.Count);
            var r = await DuplicatesEngine.DeleteCheckedAsync(dup.Groups, opt, p => p.Where(x => { File.Delete(x); return true; }).ToList(), null, CancellationToken.None); Check("duplicates: checked again, then removed", r.Deleted.Count == 2 && File.Exists(pdf), string.Join(" | ", r.Refused.Select(x => x.reason)));
            Mac(box);
        }
        Check("leftovers: exact id only", MacAppsEngine.Leftovers(home, "com.spotify.client", "Spotify").All(x => x.path.Contains("com.spotify.client")) && MacAppsEngine.Leftovers(home, "com.apple.Safari", "Safari").Count == 0 && MacAppsEngine.Leftovers(home, "spotify", "x").Count == 0);
        var log = ChangeLog.All; ChangeLog.EnsureModules(); Check("history readable", log != null);
    }

    static void Mac(string box)
    {
        var h = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var p in new[] { "/", "/Users", "/System", "/System/Library", "/Library", "/Applications", "/usr/bin", "/private", "/private/var", h, h + "/Library", h + "/Library/Caches", h + "/Library/Application Support" }) Check("never deleted: " + p.Replace(h, "~"), Files.Delete(p, true) != null && Directory.Exists(p));
        foreach (var p in new[] { h, h + "/Library", h + "/Library/Caches", h + "/Documents", h + "/Library/Mail", "/", "/Library/Caches" }) Check("never cleaned: " + p.Replace(h, "~"), Protected.IsCleanForbidden(p) || Protected.IsUserArea(p));
        Check("app caches may be cleaned", !Protected.IsCleanForbidden(h + "/Library/Caches/com.x.y") && !Protected.IsUserArea(h + "/Library/Caches/com.x.y"));
        var sparse = Path.Combine(box, "disk.raw"); using (var f = File.Create(sparse)) f.SetLength(1L << 30); Check("virtual disk counts what it uses", MacNative.SizeOnDisk(sparse, 1L << 30) < 1 << 20, MacNative.SizeOnDisk(sparse, 1L << 30)); File.Delete(sparse);
        var t = Path.Combine(box, "çöp testi " + Guid.NewGuid().ToString("N")[..6] + ".txt"); File.WriteAllText(t, "x"); var why = Files.Delete(t, true); Check("moves to the Trash", why == null && !File.Exists(t), why);
        using (var f = File.OpenRead(Environment.ProcessPath)) Check("file identity", MacNative.FileId(f.SafeFileHandle, out var id) && id.id != 0 && id.created.Year > 2000, id);
        var disks = MacDisks.List(); Check("start-up disk found", disks.Count > 0 && disks[0].Root == "/" && disks[0].Total > 0, string.Join(", ", disks.Select(d => d.Title + " " + d.Root + " " + d.Sub)));
        var apps = AppEntry.List(true); Check("apps found", apps.Count > 5, apps.Count); var start = MacStartupEngine.List().GetAwaiter().GetResult(); Check("background items readable", start != null, start.Count);
        var id2 = MacAppsEngine.BundleId("/System/Applications/Calculator.app").GetAwaiter().GetResult(); Check("app identifier", id2 == "com.apple.calculator", id2);
        var sw = System.Diagnostics.Stopwatch.StartNew(); var s = new Scanner(); var r = s.Scan("/", CancellationToken.None); Check("whole disk scan", r.Files > 10000 && r.Size < disks[0].Total, $"{r.Files:N0} files, {Fmt.Size(r.Size)} of {Fmt.Size(disks[0].Used)} used, {sw.Elapsed.TotalSeconds:0.0} s, {s.Denied} not readable"); Check("other volumes not entered", Scanner.FindPath(r, "/Volumes")?.Children?.Length == 0 && Scanner.FindPath(r, "/System/Volumes")?.Children?.Length == 0);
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
        w.Start(); Pump(10, () => w.Index.ready); Check("index ready", w.Index.ready); Shot("1-start");
        w.KeyPress(Key.D1, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.Digit1, "1"); Shot("2-disks");
        var root = w.DriveRoots[0]; w.ShowInMap(Scanner.Walk(root).First(n => n.Name == "Tatil 2025.mov")); Pump(1); Shot("3-tree");
        w.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(t => t.IsVisible && ToolTip.GetTip(t) as string == Loc.T("ui.map.showmap.tip")).IsChecked = true; w.ShowMapForTest(); Pump(1); Shot("4-map");
        w.SearchFor("rapor"); Pump(1); Shot("5-search"); w.SearchFor("istanbul"); Pump(1); Shot("6-search-preview");
        foreach (var (k, i) in new[] { "Cleaner", "Startup", "Uninstall", "Duplicates", "Security", "History" }.Select((k, i) => (k, i))) { w.ShowCare(k); Pump(0.8); if (k == "Duplicates") { var p = w.GetVisualDescendants().OfType<DuplicatesPage>().First(); _ = p.Find(); Pump(3); p.Suggest(); } Shot($"7{(char)('a' + i)}-{k}"); }
        w.ShowSettings(); Shot("8-settings"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Pump(0.2);
        _ = w.Ask(Loc.T("main.delete.recycle.title"), Loc.P("main.delete.recycle.text", 3, "\"Kurulum.dmg\"", "28 MB", "1"), Loc.T("main.delete.ok"), true, "/Users/deniz/Downloads/Kurulum.dmg"); Shot("9-question"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        var q = new QuickWindow(w); q.Show(); Pump(0.3); q.KeyTextInput("tatil"); Pump(0.8); Check("quick search finds a file", q.GetVisualDescendants().OfType<ListBox>().First().ItemCount > 0); Shot("10-quick", q);
        foreach (var k in Loc.Missing) Check("text exists: " + k, false);
    }
}
#endif
