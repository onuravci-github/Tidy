#if LOCAL_TESTS
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Tidy;

/// <summary>
/// Previews and icons on a real Mac. Every group runs in a copy of the program of its own with a time limit, because a system call that
/// hangs can't be ended and may spoil the next one. PASS and FAIL are what Tidy promises; WAY lines only tell which of macOS's ways
/// work on this machine (a virtual Mac may have no icon service that answers), so they never fail the test.
/// </summary>
static partial class MacTests
{
    const string Calc = "/System/Applications/Calculator.app", InDock = "/System/Applications/Calendar.app";
    static int ScanSeconds => int.TryParse(Environment.GetEnvironmentVariable("TIDY_SCAN_SECONDS"), out var s) ? s : 60;

    // ---------- a limit for every part of the other tests ----------

    static string _part; static long _partEnds; static Thread _watch;

    /// <summary>From here on the tests do this, and may take this long. A part that hangs is named, and the whole test ends. Null: finished.</summary>
    static void Part(string name, int seconds)
    {
        Volatile.Write(ref _part, name); Interlocked.Exchange(ref _partEnds, Environment.TickCount64 + seconds * 1000L);
        if (_watch != null || name == null) return;
        _watch = new Thread(() =>
        {
            for (; ; Thread.Sleep(500))
            {
                if (Volatile.Read(ref _part) is not { } part || Environment.TickCount64 < Interlocked.Read(ref _partEnds)) continue;
                Check(part + ": took too long, the test ends here", false); foreach (var l in Stacks(Environment.ProcessId, null)) Console.WriteLine("      | " + l);
                Console.WriteLine($"{_ok} passed, {_fail} failed"); Leave(1);
            }
        }) { IsBackground = true, Name = "time limit" }; _watch.Start();
    }

    /// <summary>Ends the program even if a hanging call keeps it from ending in the usual way.</summary>
    static void Leave(int code) { Console.Out.Flush(); MacNative.End(code); }

    /// <summary>What the threads that draw icons or pictures are doing, and the main thread (macOS's own tool "sample"). The whole text goes into the file.</summary>
    static List<string> Stacks(int pid, string file)
    {
        var said = new List<string>(); if (!OperatingSystem.IsMacOS()) return said;
        var to = file ?? Path.Combine(Path.GetTempPath(), "tidy-sample-" + pid + ".txt");
        try
        {
            var (exit, text) = Files.Tool("/usr/bin/sample", 30_000, pid.ToString(), "1", "-mayDie", "-file", to).GetAwaiter().GetResult();
            // the test machine may allow it only to the administrator; sudo never asks there
            if (!File.Exists(to) && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true") (exit, text) = Files.Tool("/usr/bin/sudo", 30_000, "-n", "/usr/bin/sample", pid.ToString(), "1", "-mayDie", "-file", to).GetAwaiter().GetResult();
            if (!File.Exists(to)) { said.Add($"no stacks ({exit}): {text.Trim()}"); return said; }
            var threads = new List<List<string>>();
            foreach (var l in File.ReadLines(to).SkipWhile(l => !l.StartsWith("Call graph")).Skip(1).TakeWhile(l => !l.StartsWith("Total number"))) { if (l.Contains(" Thread_") && !l.TrimStart().StartsWith('+')) threads.Add(new()); if (threads.Count > 0) threads[^1].Add(l); }
            var words = new[] { "iconForFile", "ISIcon", "IconServices", "QuickLook", "QLThumbnail", "CGImage", "NSWorkspace", "LaunchServices" };
            foreach (var t in threads.Where(t => t[0].Contains("main-thread") || t.Any(l => words.Any(l.Contains))).Take(5)) said.AddRange(t.Take(1).Concat(t.Skip(Math.Max(1, t.Count - 34))).Select(l => l.Length > 170 ? l[..170] : l));
            if (file == null) File.Delete(to);
        }
        catch (Exception e) { said.Add("no stacks: " + e.Message); }
        return said;
    }

    // ---------- parts that need no desktop (also in the engine tests) ----------

    static bool RedAndBlue(Bitmap b) => b != null && Pixel(b, 0.1, 0.6) is { r: > 190, b: < 90 } && Pixel(b, 0.9, 0.6) is { b: > 190, r: < 90 };
    static bool Seen(Bitmap b) => b != null && new[] { 0.3, 0.5, 0.7 }.Any(x => Pixel(b, x, 0.5).a > 200);

    static async Task WorkerTests()
    {
        using var free = new ManualResetEventSlim(); int Hang() { free.Wait(20_000); return 1; }
        var w = new Worker("test", 200, spares: 2); bool ok = true; var clock = Stopwatch.StartNew();
        for (int i = 0; i < 2; i++) { ok &= await w.Ask(Hang, 7, 300) == 7 && !w.Healthy; ok &= await w.Ask(() => 2, 8, 2000) == 2 && w.Healthy; }
        Check("a call that hangs: its thread is replaced", ok && clock.ElapsedMilliseconds < 3000, clock.ElapsedMilliseconds + " ms");
        await w.Ask(Hang, 7, 300); clock.Restart(); int none = await w.Ask(() => 3, 9, 2000); Check("  but only a few times, then the answer comes at once", none == 9 && clock.ElapsedMilliseconds < 200, $"{none} {clock.ElapsedMilliseconds} ms");
        var one = new Worker("test 2", 5000); var late = new[] { one.Ask(Hang, 7, 300), one.Ask(() => 4, 7, 300) }; await Task.WhenAll(late); clock.Restart(); var many = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => one.Ask(() => 5, 6, 2000)));
        Check("  nobody else waits for the same thing", late.All(t => t.Result == 7) && many.All(m => m == 6) && clock.ElapsedMilliseconds < 300, clock.ElapsedMilliseconds + " ms");
        free.Set(); await Task.Delay(300); Check("  and when the calls come back it works again", await w.Ask(() => 3, 9, 2000) == 3 && await one.Ask(() => 5, 6, 2000) == 5 && w.Healthy && one.Healthy);
        Check("  an error is only an answer", await w.Ask<int>(() => throw new InvalidOperationException("only a test"), 6, 2000) == 6 && w.Healthy);
    }

    static byte[] Icns(params (string type, byte[] data)[] parts)
    {
        var s = new MemoryStream(); void Int(int n) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); s.Write(b); }
        s.Write("icns"u8); Int(8 + parts.Sum(p => 8 + p.data.Length)); foreach (var (type, data) in parts) { s.Write(System.Text.Encoding.ASCII.GetBytes(type)); Int(8 + data.Length); s.Write(data); }
        return s.ToArray();
    }

    /// <summary>App icons read by Tidy itself.</summary>
    static void IconFiles(string box)
    {
        var icon = Icns(("TOC ", new byte[24]), ("ic11", Photo(32, 32, 0, true)), ("ic10", Photo(1024, 1024, 0, true)), ("ic07", Photo(128, 128, 0, true)), ("ic04", new byte[300]), ("ic08", Photo(256, 256, 0, true)));
        int Width(int px, byte[] d = null) { d ??= icon; var (at, n) = AppIconFile.Png(d, px); return n == 0 ? 0 : BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(at + 16)); }
        Check("icon file: the smallest picture that is large enough", Width(100) == 128 && Width(128) == 128 && Width(200) == 256 && Width(300) == 1024 && Width(4000) == 1024, $"{Width(100)} {Width(128)} {Width(200)} {Width(300)} {Width(4000)}");
        var bad = icon.ToArray(); bad[8 + 24 + 8 + 4] = 0x7F; Check("icon file: broken or old ones are no problem", Width(128, bad) == 0 && Width(128, icon[..60]) == 0 && Width(128, new byte[3]) == 0 && Width(128, Icns(("it32", new byte[500]))) == 0);
        var app = Path.Combine(box, "Çizim.app"); var res = Path.Combine(app, "Contents", "Resources"); Directory.CreateDirectory(res); File.WriteAllBytes(Path.Combine(res, "Belge.icns"), icon);
        Check("app without an icon of its own: a document's isn't taken", AppIconFile.Read(app, 128) == null); File.WriteAllBytes(Path.Combine(res, "AppIcon.icns"), icon);
        using (var b = AppIconFile.Read(app, 128)) Check("app icon from its own file", b?.PixelSize == new PixelSize(128, 128) && RedAndBlue(b), b?.PixelSize);
        if (!OperatingSystem.IsMacOS()) return;
        app = Path.Combine(box, "Adlı.app"); res = Path.Combine(app, "Contents", "Resources"); Directory.CreateDirectory(res); foreach (var n in new[] { "Belge", "AppIcon" }) File.WriteAllBytes(Path.Combine(res, n + ".icns"), icon);   // another one: macOS remembers what it read of the first
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>CFBundleIconFile</key><string>Belge</string></dict></plist>");
        Check("app icon: the file Info.plist names", AppIconFile.Find(app)?.EndsWith("Belge.icns") == true, AppIconFile.Find(app));
        var clock = Stopwatch.StartNew(); var apps = AppEntry.List(true); var without = new List<string>(); foreach (var a in apps) { using var b = AppIconFile.Read(a.Path, 128); if (!Seen(b)) without.Add(a.Name); }
        Check("installed apps: icons from their own files", without.Count < apps.Count, $"{apps.Count - without.Count} of {apps.Count} in {clock.ElapsedMilliseconds} ms, without: {string.Join(", ", without.Take(30))}");
    }

    static byte[] Jpeg(byte[] png) { using var b = SKBitmap.Decode(png); using var d = b.Encode(SKEncodedImageFormat.Jpeg, 95); return d.ToArray(); }

    /// <summary>The same picture in the usual kinds of files. The last one was taken with the camera on its side.</summary>
    static List<string> MakePictures(string box)
    {
        Directory.CreateDirectory(box); var png = Path.Combine(box, "Kırmızı mavi.png"); var plain = Photo(900, 600, 0, plain: true); File.WriteAllBytes(png, plain); var l = new List<string> { png };
        var jpg = Jpeg(plain); void Add(string name, byte[] d) { l.Add(Path.Combine(box, name)); File.WriteAllBytes(l[^1], d); } Add("Foto.jpg", jpg);
        if (OperatingSystem.IsMacOS()) foreach (var kind in new[] { "tiff", "heic" })
        {
            var to = Path.Combine(box, "Resim." + kind); var (exit, text) = Files.Tool("/usr/bin/sips", 30_000, "-s", "format", kind, png, "--out", to).GetAwaiter().GetResult();
            if (exit == 0 && File.Exists(to) && new FileInfo(to).Length > 0) l.Add(to); else Console.WriteLine($"SKIPPED  this Mac can't make a {kind} file: {text.Trim()}");
        }
        byte[] turned = { 0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0 };
        Add("Yan.jpg", jpg[..2].Concat(turned).Concat(jpg[2..]).ToArray()); return l;
    }

    static string MakePdf(string box)
    {
        var pdf = Path.Combine(box, "Sayfa.pdf"); const string Fill = "1 0 0 rg 0 0 300 400 re f"; var text = "%PDF-1.4\n"; var starts = new List<int>();
        foreach (var o in new[] { "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>", "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 400]/Contents 4 0 R>>", $"<</Length {Fill.Length}>>\nstream\n{Fill}\nendstream" }) { starts.Add(text.Length); text += $"{starts.Count} 0 obj\n{o}\nendobj\n"; }
        File.WriteAllText(pdf, text + "xref\n0 5\n0000000000 65535 f \n" + string.Concat(starts.Select(x => $"{x:D10} 00000 n \n")) + $"trailer\n<</Size 5/Root 1 0 R>>\nstartxref\n{text.Length}\n%%EOF\n"); return pdf;
    }

    /// <summary>Picture files read inside this process, without Quick Look.</summary>
    static void PictureFiles(string box)
    {
        foreach (var f in MakePictures(box))
        {
            var clock = Stopwatch.StartNew(); using var b = MacNative.DecodeImage(f, 128); bool turned = f.EndsWith("Yan.jpg"); var name = Path.GetExtension(f) + (turned ? ", camera on its side" : "");
            Check("picture file: " + name, turned ? b is { PixelSize: { Width: >= 84 and <= 87, Height: 128 } } && Pixel(b, 0.4, 0.1) is { r: > 190, b: < 90 } && Pixel(b, 0.4, 0.9) is { b: > 190, r: < 90 } : b is { PixelSize: { Width: 128, Height: >= 84 and <= 87 } } && RedAndBlue(b) && Pixel(b, 0.5, 0.03) is { r: < 80, g: < 80, b: < 80 }, $"{b?.PixelSize} in {clock.ElapsedMilliseconds} ms");
        }
        using (var big = MacNative.DecodeImage(Path.Combine(box, "Foto.jpg"), 640)) Check("picture file: large", big?.PixelSize.Width == 640, big?.PixelSize);
        var no = Path.Combine(box, "bozuk.jpg"); File.WriteAllBytes(no, new byte[500]); Check("picture file: a broken or missing one is no problem", MacNative.DecodeImage(no, 128) == null && MacNative.DecodeImage(Path.Combine(box, "gone.png"), 128) == null);
    }

    // ---------- --picturetest ----------

    /// <summary>Name, seconds at most, with macOS's real message loop and a window, is it a promise (else only information), what to do.</summary>
    static readonly (string name, int seconds, bool loop, bool promise, Func<string, Task> run)[] PictureGroups =
    {
        ("own reading", 90, false, true, b => { if (OperatingSystem.IsMacOS()) PictureFiles(b); IconFiles(b); return Task.CompletedTask; }),
        ("this machine", 110, false, false, _ => { Machine(); return Task.CompletedTask; }),
        ("icons: no loop, main thread", 25, false, false, b => { IconWays(b, Calc); return Task.CompletedTask; }),
        ("icons: no loop, other thread", 25, false, false, b => Task.Run(() => IconWays(b, Calc))),
        ("icons: loop, main thread", 25, true, false, b => { IconWays(b, Calc); return Task.CompletedTask; }),
        ("icons: loop, other thread", 25, true, false, b => Task.Run(() => IconWays(b, Calc))),
        ("icons: loop, other thread, an app that is in the Dock", 25, true, false, b => Task.Run(() => IconWays(b, InDock))),
        ("Quick Look: no loop", 50, false, false, async b => { await Look("a picture", MakePictures(b)[0]); await Look("a PDF page", MakePdf(b)); }),
        ("Quick Look: loop, before and after a Finder icon", 70, true, false, async b => { await Look("a picture", MakePictures(b)[0]); await Look("a PDF page", MakePdf(b)); await IconFirst(); await Look("the page again", MakePdf(b)); }),
        ("Quick Look: loop, only after a Finder icon", 50, true, false, async b => { await IconFirst(); await Look("a picture", MakePictures(b)[0]); await Look("a PDF page", MakePdf(b)); }),
        ("Quick Look: loop, the icon of an app", 50, true, false, async b => { await Look("icon", Calc, icon: true); await Look("a picture after it", MakePictures(b)[0]); }),
        ("search results", 90, true, true, Results),
        ("the whole app", 180, true, true, WholeApp),
        ("never ends", 3, false, false, _ => { Console.WriteLine("      trying: a call that hangs"); Thread.Sleep(Timeout.Infinite); return Task.CompletedTask; }),   // tests the limit itself, not on a Mac
    };

    static int PictureTest(string[] args, string dir)
    {
        dir = Path.GetFullPath(dir); Directory.CreateDirectory(dir);
        if (!AppPaths.IsOverride) { Console.WriteLine("FAIL  set CREAPS_DATA_DIR: this test writes settings"); return 1; }
        if (args.FirstOrDefault(a => a.StartsWith("--group="))?[8..] is string mine) { PictureGroup(int.Parse(mine), dir, args.First(a => a.StartsWith("--work="))[7..]); return _fail == 0 ? 0 : 1; }
        bool mac = OperatingSystem.IsMacOS(); var ways = new List<string>(); var all = Stopwatch.StartNew(); var work = Path.Combine(Path.GetTempPath(), "tidy-pictures-" + Guid.NewGuid().ToString("N")[..8]);
        for (int g = 0; g < PictureGroups.Length; g++)
        {
            var (name, seconds, _, promise, _) = PictureGroups[g]; if (mac && name == "never ends" || !mac && name is not ("own reading" or "search results" or "never ends")) continue;
            Console.WriteLine($"====  {name}  ({all.Elapsed.TotalSeconds:0} s)"); var own = Path.Combine(work, g.ToString()); Directory.CreateDirectory(own);
            var exe = Environment.ProcessPath; var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            if (Path.GetFileNameWithoutExtension(exe) == "dotnet") psi.ArgumentList.Add(typeof(MacTests).Assembly.Location);
            foreach (var a in new[] { "--picturetest=" + dir, "--group=" + g, "--work=" + own }) psi.ArgumentList.Add(a);
            if (name == "the whole app") { psi.Environment["TIDY_DEMO"] = Path.Combine(own, "demo"); psi.Environment["TIDY_HOME"] = Path.Combine(own, "demo", "Users", "deniz"); }
            using var p = Process.Start(psi); string last = "nothing yet"; var gate = new object();
            var read = Task.Run(() => { while (p.StandardOutput.ReadLine() is string l) lock (gate) { last = l.Trim(); if (l.StartsWith("PASS")) _ok++; else if (l.StartsWith("FAIL")) _fail++; else if (l.StartsWith("WAY")) ways.Add(name + " | " + l[6..]); Console.WriteLine(l); } });
            if (!p.WaitForExit(seconds * 1000))
            {
                var stacks = Stacks(p.Id, Path.Combine(dir, $"stacks-{g}.txt")); p.Kill(true); read.Wait(3000);
                lock (gate) { foreach (var l in stacks) Console.WriteLine("      | " + l); var why = $"not finished after {seconds} s, the last line was: {last}"; if (promise) Check(name + ": " + why, false); else { ways.Add(name + " | " + why); Console.WriteLine("WAY   " + why); } }
                continue;
            }
            read.Wait(3000); lock (gate) if (p.ExitCode is not (0 or 1)) { if (promise) Check($"{name}: ended with code {p.ExitCode}", false); else { ways.Add($"{name} | ended with code {p.ExitCode}"); Console.WriteLine("WAY   ended with code " + p.ExitCode); } }
        }
        try { Directory.Delete(work, true); } catch { }
        if (mac)
        {
            // what the services themselves wrote meanwhile
            var (_, log) = Files.Tool("/usr/bin/log", 90_000, "show", "--last", (int)all.Elapsed.TotalMinutes + 1 + "m", "--style", "compact", "--predicate", "process CONTAINS 'iconservices' OR subsystem CONTAINS 'iconservices' OR process CONTAINS 'quicklook' OR subsystem CONTAINS 'quicklook'").GetAwaiter().GetResult();
            File.WriteAllLines(Path.Combine(dir, "services-log.txt"), log.Split('\n').TakeLast(5000));
        }
        Console.WriteLine("====  all ways"); foreach (var w in ways) Console.WriteLine("      " + w);
        File.WriteAllLines(Path.Combine(dir, "ways.txt"), ways); Console.WriteLine($"{_ok} passed, {_fail} failed in {all.Elapsed.TotalSeconds:0} s"); return _fail == 0 ? 0 : 1;
    }

    /// <summary>The copy that tests: one group, then the end.</summary>
    static void PictureGroup(int g, string dir, string work)
    {
        var (name, _, loop, _, run) = PictureGroups[g]; _shotDir = dir;
        async Task Do() { try { await run(work); } catch (Exception e) { Check(name + ": no exception", false, e); } }
        if (!loop) { StartDrawing(); SynchronizationContext.SetSynchronizationContext(null); Do().GetAwaiter().GetResult(); Leave(_fail == 0 ? 0 : 1); }
        if (!OperatingSystem.IsMacOS()) { StartDrawing(); var t = Do(); Pump(80, () => t.IsCompleted); Leave(_fail == 0 && t.IsCompleted ? 0 : 1); }
        bool whole = name == "the whole app"; if (whole) PrepareWhole();
        void Go(AppBuilder _) => DispatcherTimer.RunOnce(async () => { await Do(); Leave(_fail == 0 ? 0 : 1); }, TimeSpan.FromSeconds(whole ? 5 : 1.5));
        (whole ? Program.Build() : AppBuilder.Configure<EmptyApp>().UsePlatformDetect()).AfterSetup(Go).StartWithClassicDesktopLifetime(Array.Empty<string>());
    }

    static string _shotDir;

    /// <summary>Only macOS's application object, its message loop and a window.</summary>
    sealed class EmptyApp : Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life) { life.ShutdownMode = ShutdownMode.OnExplicitShutdown; new Window { Width = 500, Height = 300, Title = "Tidy: pictures" }.Show(); }
            base.OnFrameworkInitializationCompleted();
        }
    }

    static string Tell(Bitmap b) => b == null ? "nothing" : $"{b.PixelSize.Width}x{b.PixelSize.Height}{(Seen(b) ? "" : " but empty")}";

    /// <summary>Tries one way; the first line names it in case it never comes back.</summary>
    static T Way<T>(string what, Func<T> get, Func<T, string> tell)
    {
        Console.WriteLine("      trying: " + what); var clock = Stopwatch.StartNew(); string said; T r = default;
        try { r = get(); said = tell(r); } catch (Exception e) { said = e.GetType().Name + ": " + e.Message; }
        Console.WriteLine($"WAY   {what}: {said} in {clock.ElapsedMilliseconds} ms"); return r;
    }

    static async Task Look(string what, string path, bool icon = false)
    {
        what = "Quick Look, " + what; Console.WriteLine("      trying: " + what); var clock = Stopwatch.StartNew(); using var b = await MacNative.QuickLookPicture(path, 128, icon);
        Console.WriteLine($"WAY   {what}: {Tell(b)}{(b != null && path.EndsWith(".png") ? RedAndBlue(b) ? ", right colours" : ", WRONG colours" : "")} in {clock.ElapsedMilliseconds} ms{(clock.ElapsedMilliseconds >= 11_000 ? " (no answer)" : "")}");
    }

    /// <summary>A Finder icon on another thread, which gets six seconds and is then left behind.</summary>
    static async Task IconFirst()
    {
        Console.WriteLine("      trying: Finder icon"); var clock = Stopwatch.StartNew(); var t = Task.Run(() => Tell(MacNative.FinderIcon(Calc, null, 128)));
        Console.WriteLine($"WAY   Finder icon: {(await Task.WhenAny(t, Task.Delay(6000)) == t ? t.Result : "no answer")} in {clock.ElapsedMilliseconds} ms");
    }

    static void IconWays(string box, string app)
    {
        var file = Path.Combine(box, "düz yazı.txt"); File.WriteAllText(file, "x");
        Way("the icon object", () => MacNative.IconObject(app), r => r ? "there" : "nothing");
        Way("drawn", () => MacNative.FinderIcon(app, null, 128), Tell);
        Way("as TIFF", () => MacNative.IconAsTiff(app), Tell);
        Way("of a text file", () => MacNative.FinderIcon(file, null, 128), Tell);
        Way("of the type PDF", () => MacNative.FinderIcon(null, "pdf", 128), Tell);
        Way("of a missing file", () => MacNative.FinderIcon(Path.Combine(box, "gone.app"), null, 128), Tell);
    }

    /// <summary>Is it Tidy or the machine? Apple's own script program asks for the same icon.</summary>
    static void Machine()
    {
        static string Run(int seconds, string exe, params string[] args) { var (exit, text) = Files.Tool(exe, seconds * 1000, args).GetAwaiter().GetResult(); return exit == -1 && text == "" ? $"no end within {seconds} s" : $"{text.Trim().ReplaceLineEndings(" / ")} (code {exit})"; }
        Way("a virtual Mac?", () => Run(10, "/usr/sbin/sysctl", "kern.hv_vmm_present", "hw.model", "hw.ncpu"), s => s);
        var card = Task.Run(MacNative.GraphicsCard); Way("graphics card", () => card.Wait(8000) ? card.Result ?? "none" : "no answer", s => s);
        Way("icon programs", () => Run(10, "/bin/sh", "-c", "ps -axo pid,etime,time,command | grep -i '[i]con' | cut -c1-150"), s => s);
        foreach (var app in new[] { InDock, Calc }) Way("Apple's osascript, icon of " + Path.GetFileName(app), () => Run(25, "/usr/bin/osascript", "-l", "JavaScript", "-e", $"ObjC.import('AppKit'); $.NSWorkspace.sharedWorkspace.iconForFile('{app}').TIFFRepresentation.length"), s => s);
    }

    /// <summary>The longest time in which the screen could not react.</summary>
    sealed class Pulse
    {
        readonly Stopwatch _clock = Stopwatch.StartNew(); long _last; public long Longest;
        public Pulse() { var t = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Normal, (_, _) => Beat()); t.Start(); }
        void Beat() { long now = _clock.ElapsedMilliseconds; Longest = Math.Max(Longest, now - _last); _last = now; }
    }

    /// <summary>Tidy's own way, icons first: files that are pictures must get theirs whatever the services do, and the screen goes on.</summary>
    static async Task Results(string box)
    {
        var pictures = MakePictures(box); MakePdf(box); File.WriteAllText(Path.Combine(box, "yazı.txt"), "x"); Scanner.SmallLimit = 0; var root = new Scanner().Scan(box, CancellationToken.None);
        var pulse = new Pulse(); var clock = Stopwatch.StartNew(); var came = new Dictionary<string, string>();
        var places = new[] { Calc, InDock, "/System/Applications/Chess.app", "/System/Applications/Notes.app", box }; foreach (var a in places) Thumbs.Icon(a, p => came[Path.GetFileName(a)] = $"{Tell(p?.Image)} after {clock.ElapsedMilliseconds} ms");
        var rows = root.Children.Where(n => !n.IsSmall).Select(n => HitRow.From(n)).ToList(); long done = 0; Thumbs.Ask(rows); bool Picture(HitRow r) => pictures.Any(f => Path.GetFileName(f) == r.Name.Normalize());
        while (clock.ElapsedMilliseconds < 40_000 && !Thumbs.Idle) { if (done == 0 && rows.Where(Picture).All(r => r.Thumb != null)) done = clock.ElapsedMilliseconds; await Task.Delay(50); }
        long idle = clock.ElapsedMilliseconds; if (done == 0 && rows.Where(Picture).All(r => r.Thumb != null)) done = idle;
        Check("results: every picture file has its picture", rows.Count(Picture) == pictures.Count && done > 0 && done < 15_000, $"{rows.Count(r => Picture(r) && r.Thumb != null)} of {pictures.Count}, {done} ms");
        Check("results: right colours", rows.Where(r => Picture(r) && r.Name != "Yan.jpg").All(r => RedAndBlue(r.Thumb as Bitmap)));
        Check("results: everything is answered in time", Thumbs.Idle && idle < 40_000, idle + " ms");
        var big = await Thumbs.Large(root.Children.First(n => n.Name == "Foto.jpg")); Check("results: the large picture", big is { IsIcon: false, Image.PixelSize.Width: >= 600 }, Tell(big?.Image));
        if (OperatingSystem.IsMacOS()) Check("results: the screen never waits", pulse.Longest < 1000, pulse.Longest + " ms");
        foreach (var r in rows.Where(r => !Picture(r))) Console.WriteLine($"WAY   {r.Name}: picture {Tell(r.Thumb as Bitmap)}, icon {Tell(r.AppIcon as Bitmap)}"); foreach (var a in places) Console.WriteLine($"WAY   icon of {Path.GetFileName(a)}: {came.GetValueOrDefault(Path.GetFileName(a), "the drawn one stays")}");
    }

    static void PrepareWhole()
    {
        MakeDemo(Environment.GetEnvironmentVariable("TIDY_DEMO")); var album = Path.Combine(Environment.GetEnvironmentVariable("TIDY_HOME"), "Pictures", "Tatil"); Directory.CreateDirectory(album);
        foreach (var (n, i) in new[] { "Kaş", "Bodrum", "Ayvalık", "Assos", "Datça", "Amasra" }.Select((n, i) => (n, i))) File.WriteAllBytes(Path.Combine(album, "Tatil " + n + ".png"), Photo(900, 640, 0xFF000000 | (uint)(0x4060A0 + i * 0x170B05)));
        new Settings { Width = 1200, Height = 740, TrayHintShown = true, CheckForUpdatesAutomatically = false, QuickKey = "", Language = Loc.Lang, Version = 2 }.Save();
    }

    /// <summary>The quick search and the list of apps in the real app.</summary>
    static async Task WholeApp(string box)
    {
        static Task Wait(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds)); Task Shot(string name) => Files.Tool("/usr/sbin/screencapture", 20_000, "-x", Path.Combine(_shotDir, name + ".png"));
        async Task<long> Until(int seconds, Func<bool> ok) { var c = Stopwatch.StartNew(); while (c.Elapsed.TotalSeconds < seconds && !ok()) await Wait(0.05); return c.ElapsedMilliseconds; }
        var w = App.Main; await Until(20, () => w.Index.ready); Check("app: index ready", w.Index.ready); var pulse = new Pulse();
        App.ShowQuick(); await Wait(1); var q = (Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.OfType<QuickWindow>().FirstOrDefault(); if (q == null) { Check("app: the quick search opens", false); return; }
        var words = q.GetVisualDescendants().OfType<TextBox>().First();
        words.Text = "tatil"; int Pictures() => q.ShownForTest.Count(r => r.Thumb != null); long ms = await Until(25, () => Pictures() >= 6); Check("app: pictures in the quick search", Pictures() >= 6 && ms < 15_000, $"{Pictures()} of {q.ShownForTest.Count} after {ms} ms"); await Wait(0.5); await Shot("quick-pictures");
        words.Text = "ca"; await Wait(1); ms = await Until(25, () => q.ShownForTest.Where(r => r.App != null).All(r => r.AppIcon != null)); Console.WriteLine($"WAY   app icons in the quick search: {string.Join(", ", q.ShownForTest.Where(r => r.App != null).Select(r => r.Name + " " + Tell(r.AppIcon as Bitmap)))} after {ms} ms"); await Shot("quick-apps");
        q.Close(); w.ShowCare("Uninstall"); await Wait(1); ms = await Until(40, () => Thumbs.Idle); Check("app: the list of apps comes to an end", Thumbs.Idle, ms + " ms"); await Shot("app-list");
        Check("app: the screen never waits for pictures", pulse.Longest < 3000, pulse.Longest + " ms"); Console.WriteLine($"WAY   services at the end: Quick Look {(MacNative.QuickLookAnswers ? "answers" : "is left alone")}");
    }
}
#endif
