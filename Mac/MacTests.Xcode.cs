#if LOCAL_TESTS
using System.IO;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Tidy.Care;

namespace Tidy;

static partial class MacTests
{
    /// <summary>Stands in for Xcode's simctl: answers in its format and deletes only inside the sandbox.</summary>
    sealed class FakeSimctl
    {
        public readonly string Home; public readonly List<string> Asked = new(); public bool Refuse; public Func<string, (int, string)?> Odd;   // another answer to one question
        public readonly List<(string id, string name, string runtime, string state, bool available, string booted)> Devices = new(), Previews = new();
        public readonly List<(string id, string platform, string version, string build, long size, bool deletable, string kind, string used)> Runtimes = new();
        public FakeSimctl(string home) => Home = home;
        public static string Id(int n) => $"0A1B2C3D-0000-4000-8000-{n:D12}";
        public string Dir(string id) => Path.Combine(Home, "Library", "Developer", "CoreSimulator", "Devices", id);
        public string PreviewDir(string id) => Dev("Xcode", "UserData", "Previews", "Simulator Devices", id);
        public string Dev(params string[] p) => Path.Combine(new[] { Home, "Library", "Developer" }.Concat(p).ToArray());

        public Task<(int, string)> Answer(string[] a)
        {
            Asked.Add(string.Join(" ", a)); if (Odd?.Invoke(Asked[^1]) is { } odd) return Task.FromResult(odd); var set = Devices; if (a[0] == "--set") { set = Previews; a = a[2..]; }
            if (a is ["list", "-j", "devices"])
                return Task.FromResult((0, "== a warning {not json\n" + JsonSerializer.Serialize(new { devices = set.GroupBy(d => d.runtime).ToDictionary(g => "com.apple.CoreSimulator.SimRuntime." + g.Key, g => g.Select(d => new { lastBootedAt = d.booted, dataPath = Dir(d.id) + "/data", dataPathSize = 18337792L, udid = d.id, isAvailable = d.available, availabilityError = d.available ? null : "runtime profile not found", deviceTypeIdentifier = "com.apple.CoreSimulator.SimDeviceType.x", state = d.state, d.name })) }) + "\nand a note"));
            if (a is ["runtime", "list", "-j"])
                return Task.FromResult((0, JsonSerializer.Serialize(Runtimes.ToDictionary(r => r.id, r => new { r.build, r.deletable, identifier = r.id, r.kind, lastUsedAt = r.used, platformIdentifier = "com.apple.platform." + r.platform, runtimeIdentifier = "com.apple.CoreSimulator.SimRuntime." + (r.platform == "watchsimulator" ? "watchOS-" : "iOS-") + r.version.Replace('.', '-'), signatureState = "Verified", sizeBytes = r.size, state = "Ready", r.version }))));
            if (Refuse) return Task.FromResult((1, "An error was encountered processing the command"));
            if (a[0] == "delete") { foreach (var id in a[1..]) { set.RemoveAll(d => d.id == id); var dir = set == Devices ? Dir(id) : PreviewDir(id); if (Directory.Exists(dir)) Directory.Delete(dir, true); } return Task.FromResult((0, "")); }
            if (a is ["runtime", "delete", var r1]) { Runtimes.RemoveAll(r => r.id == r1); return Task.FromResult((0, "")); }
            return Task.FromResult((1, "Unrecognized subcommand"));
        }
    }

    /// <summary>A developer's Mac in small: old and new device files, simulators, systems, caches, archives and Android.</summary>
    static FakeSimctl XcodeDemo(string home)
    {
        var f = new FakeSimctl(home); const long M = 1 << 20;
        Put(f.Dev("Xcode", "iOS DeviceSupport", "16.6 (20G75)", "Symbols", "dyld"), 9 * M); Put(f.Dev("Xcode", "iOS DeviceSupport", "iPhone15,2 17.5 (21F79)", "Symbols", "dyld"), 12 * M); Put(f.Dev("Xcode", "iOS DeviceSupport", "iPhone15,2 26.1 (23B85)", "Symbols", "dyld"), 14 * M, 0, 6); Put(f.Dev("Xcode", "iOS DeviceSupport", "my own notes", "x.bin"), M);
        Put(f.Dev("Xcode", "watchOS DeviceSupport", "Watch6,1 10.5 (21T576)", "Symbols", "dyld"), 5 * M);
        foreach (var (n, name, system, state, there, used, size) in new[] { (1, "iPhone 12", "iOS-15-4", "Shutdown", false, "2023-02-11T09:20:11Z", 7), (2, "iPhone 15 Pro", "iOS-17-5", "Shutdown", true, "2026-03-02T18:04:55Z", 11), (3, "iPhone 17", "iOS-26-1", "Booted", true, "2026-12-20T08:00:00Z", 6), (4, "Apple Watch Series 9", "watchOS-10-5", "Shutdown", true, null, 2) })
        { f.Devices.Add((FakeSimctl.Id(n), name, system, state, there, used)); Put(Path.Combine(f.Dir(FakeSimctl.Id(n)), "data", "x.db"), size * M); }
        f.Runtimes.Add((FakeSimctl.Id(21), "iphonesimulator", "17.5", "21F79", 7_263_844_102, true, "Disk Image", "2026-03-02T18:04:55Z")); f.Runtimes.Add((FakeSimctl.Id(22), "iphonesimulator", "26.1", "23B86", 8_100_000_000, true, "Cryptex Disk Image", "2026-12-20T08:00:00Z")); f.Runtimes.Add((FakeSimctl.Id(23), "watchsimulator", "10.5", "21T575", 3_900_000_000, true, "Disk Image", null)); f.Runtimes.Add((FakeSimctl.Id(24), "iphonesimulator", "9.3", "13E230", 1_000_000_000, false, "Bundled with Xcode", null));
        f.Previews.Add((FakeSimctl.Id(31), "iPhone 15 Pro", "iOS-17-5", "Shutdown", true, null)); Put(f.Dev("Xcode", "UserData", "Previews", "Simulator Devices", FakeSimctl.Id(31), "data", "x"), 3 * M); Put(f.Dev("Xcode", "UserData", "FontAndColorThemes", "Mine.xccolortheme"), 900);
        Put(f.Dev("CoreSimulator", "Caches", "dyld", "25B78", "cache"), 8 * M); Put(f.Dev("Xcode", "DocumentationCache", "v323", "docs.db"), 2 * M);
        Put(f.Dev("Xcode", "Archives", "2025-04-02", "Piyano 02.04.2025 12.10.xcarchive", "dSYMs", "x"), 6 * M);
        Put(Path.Combine(home, ".android", "avd", "Pixel_7_API_33.avd", "userdata.img"), 5 * M); Put(Path.Combine(home, "Library", "Android", "sdk", "system-images", "android-33", "google_apis", "arm64-v8a", "system.img"), 7 * M);
        return f;
    }

    static async Task Xcode(string box)
    {
        // the names and formats of different Xcode versions
        Check("Xcode: folder names of device files", MacXcodeEngine.SupportName("16.6 (20G75)") == ("", "16.6", "20G75") && MacXcodeEngine.SupportName("iPhone15,2 17.0.1 (21A340)") == ("iPhone15,2", "17.0.1", "21A340") && MacXcodeEngine.SupportName("15.2 (19C56) arm64e") == ("", "15.2", "19C56") && MacXcodeEngine.SupportName("my own notes") == null && MacXcodeEngine.SupportName("17 photos") == null);
        Check("Xcode: system names", MacXcodeEngine.System("com.apple.CoreSimulator.SimRuntime.iOS-17-0-1") == ("iOS", "17.0.1") && MacXcodeEngine.System("com.apple.CoreSimulator.SimRuntime.xrOS-2-0") == ("visionOS", "2.0") && MacXcodeEngine.System("iOS 12.1") == ("iOS", "12.1") && MacXcodeEngine.System(null) == (null, null) && MacXcodeEngine.System("nonsense") == (null, null));
        Check("Xcode: versions are numbers", MacXcodeEngine.Compare("9.3", "17.0") < 0 && MacXcodeEngine.Compare("17.0", "17") == 0 && MacXcodeEngine.Compare("17.10", "17.9") > 0 && MacXcodeEngine.Compare(null, "1") < 0);
        var old = MacXcodeEngine.ParseDevices("""{"devices":{"iOS 12.1":[{"availability":"(unavailable, runtime profile not found)","state":"Shutdown","isAvailable":"NO","name":"iPhone X","udid":"A"},{"udid":"B","isAvailable":"YES","state":5,"new":{"x":[1]}},{"name":"no id"},7],"x":null},"more":1}""");
        Check("Xcode: old, missing and unknown fields", old is { Count: 2 } && old[0].Available == false && old[0].Off && old[0].Used == null && old[1].Available == true && !old[1].Off && old[1].Name == "B", old == null ? "null" : string.Join(" | ", old));
        Check("Xcode: no answer is not an empty list", MacXcodeEngine.ParseDevices("") == null && MacXcodeEngine.ParseDevices(null) == null && MacXcodeEngine.ParseDevices("You have not agreed to the Xcode license agreements.") == null && MacXcodeEngine.ParseDevices("""{"devices":[]}""") == null && MacXcodeEngine.ParseDevices("""{"devices":{""") == null && MacXcodeEngine.ParseRuntimes("xcrun: error") == null && MacXcodeEngine.ParseDevices("""{"devices":{}}""") is { Count: 0 });
        var bare = MacXcodeEngine.ParseRuntimes("""{"X1":{"build":"G","kind":"Legacy Download","deletable":true,"identifier":"X1","state":"Unusable","version":"18.2"},"X2":{},"X3":3,"X4":{"sizeBytes":"big","lastUsedAt":"soon","deletable":1}}""");
        Check("Xcode: incomplete systems", bare is { Count: 3 } && bare[0].Deletable && bare[0].Platform == null && bare[1].Id == "X2" && !bare[1].Deletable && bare[2].Size == 0 && bare[2].Used == null && !bare[2].Deletable, bare == null ? "null" : string.Join(" | ", bare));

        Check("Xcode: an error message is not \"no systems\"", MacXcodeEngine.ParseRuntimes("""{"error":"service unavailable"}""") == null && MacXcodeEngine.ParseRuntimes("{}") is { Count: 0 });
        const string X = "/Applications/Xcode.app", Tools = X + "/Contents/Developer/usr/bin/"; Check("Xcode: Tidy's own question doesn't make it open, everything else in it does", MacPrograms.Apps(new[] { Tools + "simctl", "/usr/bin/xcrun", "/usr/sbin/x" }).Count == 0 && new[] { X + "/Contents/MacOS/Xcode", Tools + "xcodebuild", X + "/Contents/Developer/Applications/Simulator.app/Contents/MacOS/Simulator" }.All(p => MacPrograms.Apps(new[] { Tools + "simctl", p }).SetEquals(new[] { X })));
        await OddAnswers(Path.Combine(box, "odd"));

        // the list
        var home = Path.Combine(box, "home"); var f = XcodeDemo(home); MacXcodeEngine.Answer = f.Answer;
        try
        {
            var l = await MacXcodeEngine.Read(home, _ => false); XcodeItem I(string name, XcodeKind k) => l.Items.First(i => i.Kind == k && i.Name.StartsWith(name)); string all = string.Join(" | ", l.Items.Select(i => $"{i.Kind} {i.Name} {i.Bytes} {(i.CanRemove ? "+" : "-")}{(i.Newest ? "N" : "")}"));
            Check("Xcode: everything is listed", l.Problem == null && l.Items.GroupBy(i => i.Kind).Select(g => g.Count()).SequenceEqual(new[] { 5, 4, 4, 3, 1, 2 }), all);
            Check("Xcode: the newest of each platform is marked", l.Items.Where(i => i.Newest).Select(i => i.Name).SequenceEqual(new[] { "iOS 26.1 (23B85)", "watchOS 10.5 (21T576)", "iOS 26.1 (23B86)", "watchOS 10.5 (21T575)" }), string.Join(" | ", l.Items.Where(i => i.Newest).Select(i => i.Name)));
            Check("Xcode: nothing is ticked in advance", !l.Items.Any(i => i.Dead)); Check("Xcode: a running simulator and its system are not offered", !I("iPhone 17", XcodeKind.Device).CanRemove && !I("iOS 26.1", XcodeKind.Runtime).CanRemove && I("iPhone 15", XcodeKind.Device).CanRemove && I("iOS 17.5", XcodeKind.Runtime).CanRemove);
            Check("Xcode: one without its system is marked", I("iPhone 12", XcodeKind.Device).Note == Loc.T("mac.xcode.dead") && I("iPhone 12", XcodeKind.Device).CanRemove && I("iPhone 15", XcodeKind.Device).Note == null);
            Check("Xcode: archives, Android, Xcode's own system and strange folders are only shown", !l.Items.Any(i => i.CanRemove && i.Kind is XcodeKind.Archives or XcodeKind.Android && i.CanRemove) && !I("iOS 9.3", XcodeKind.Runtime).CanRemove && !l.Items.First(i => i.Name.Contains("my own notes")).CanRemove);
            Check("Xcode: only the simulator cache waits for the running simulator", l.Items.Where(i => i.Kind == XcodeKind.Cache).All(i => i.CanRemove == (i.Name != Loc.T("mac.xcode.cache.simulators"))), all); Check("Xcode: sizes and last use", I("iPhone 15", XcodeKind.Device).Bytes >= 11 << 20 && I("iPhone 15", XcodeKind.Device).Used?.Year == 2026 && I("iOS 17.5", XcodeKind.Runtime).Bytes == 7_263_844_102 && I("Apple Watch", XcodeKind.Device).Used == null);

            // removing: nothing while Xcode is open, then exactly what was chosen
            var pick = l.Items.Where(i => i.Name is "iPhone 12" or "iOS 16.6 (20G75)" or "iOS 17.5 (21F79)" || i.Set == "previews").ToList(); int asked = f.Asked.Count;
            var r = await MacXcodeEngine.Remove(pick, home, a => a == "Xcode"); Check("Xcode: nothing happens while it is open", r.gone.Count == 0 && r.bytes == 0 && r.stayed.Count == 1 && f.Asked.Count == asked && Directory.Exists(pick[0].Paths[0]), string.Join(" | ", r.stayed));
            Check("Xcode: an open one is named", (await MacXcodeEngine.Read(home, a => a == "com.apple.iphonesimulator")).Open.SequenceEqual(new[] { "Simulator" }));
            r = await MacXcodeEngine.Remove(pick, home, _ => false); MacXcodeEngine.Record(r.bytes, r.gone); var deletes = f.Asked.Where(x => x.Contains("delete")).ToList();
            Check("Xcode: exactly the chosen ones go", r.stayed.Count == 0 && r.gone.Count == 5 && !Directory.Exists(f.Dev("Xcode", "iOS DeviceSupport", "16.6 (20G75)")) && Directory.Exists(f.Dev("Xcode", "iOS DeviceSupport", "iPhone15,2 26.1 (23B85)")) && Directory.Exists(f.Dev("Xcode", "iOS DeviceSupport", "my own notes")) && f.Devices.Count == 3 && f.Runtimes.Count == 3 && f.Previews.Count == 0, string.Join(" | ", r.stayed));
            Check("Xcode: only with real identifiers", deletes.SequenceEqual(new[] { "delete " + FakeSimctl.Id(1), "runtime delete " + FakeSimctl.Id(21), "--set previews delete " + FakeSimctl.Id(31) }), string.Join(" | ", deletes));
            Check("Xcode: written to the history", ChangeLog.All.Any(e => e.Module == MacCleanerEngine.Module && e.Detail.Contains("iPhone 12") && e.Detail.Contains("16.6"))); Check("Xcode: archives and settings are still there", File.Exists(f.Dev("Xcode", "UserData", "FontAndColorThemes", "Mine.xccolortheme")) && Directory.EnumerateFiles(f.Dev("Xcode", "Archives"), "*", SearchOption.AllDirectories).Any());

            // started, refused or changed since the list was read
            l = await MacXcodeEngine.Read(home, _ => false); var pro = I("iPhone 15", XcodeKind.Device); int at = f.Devices.FindIndex(d => d.id == pro.Key); var was = f.Devices[at]; f.Devices[at] = was with { state = "Booting" };
            r = await MacXcodeEngine.Remove(new[] { pro }, home, _ => false); Check("Xcode: one started meanwhile stays", r.gone.Count == 0 && r.stayed.Count == 1 && Directory.Exists(f.Dir(pro.Key)) && !f.Asked[^1].Contains("delete"), string.Join(" | ", r.stayed)); f.Devices[at] = was;
            f.Refuse = true; r = await MacXcodeEngine.Remove(new[] { pro, I("watchOS", XcodeKind.Runtime) }, home, _ => false); Check("Xcode: a refusal is reported in its words", r.gone.Count == 0 && r.stayed.Count == 2 && r.stayed.All(s => s.Contains("An error was encountered")), string.Join(" | ", r.stayed)); f.Refuse = false;
            var trick = new XcodeItem { Kind = XcodeKind.Device, Name = "all", CanRemove = true }; trick.Ids.Add("all"); var archive = new XcodeItem { Kind = XcodeKind.Support, Name = "archive", CanRemove = true }; archive.Paths.Add(f.Dev("Xcode", "Archives", "2025-04-02")); asked = f.Asked.Count;
            r = await MacXcodeEngine.Remove(new[] { trick, archive }, home, _ => false); Check("Xcode: \"all\" is never passed on, other folders are refused", r.gone.Count == 0 && r.stayed.Count == 2 && f.Asked.Count == asked && Directory.Exists(archive.Paths[0]), string.Join(" | ", r.stayed));

            // the caches once no simulator runs, and the rest of an interrupted deletion
            f.Devices.RemoveAll(d => d.state == "Booted"); Put(f.Dev("Xcode", "iOS DeviceSupport", SafeDelete.Doomed + "0123abcd", "x"), 5000); l = await MacXcodeEngine.Read(home, _ => false); var rest = l.Items.Where(i => i.Dead || i.Kind == XcodeKind.Cache).ToList();
            r = await MacXcodeEngine.Remove(rest, home, _ => false); Check("Xcode: caches and leftovers go", rest.Count == 3 && rest.Count(i => i.Dead) == 1 && r.gone.Count == 3 && !Directory.Exists(f.Dev("CoreSimulator", "Caches", "dyld")) && Directory.Exists(f.Dev("CoreSimulator", "Caches")), string.Join(" | ", rest.Select(i => i.Name).Concat(r.stayed)));

            // Xcode doesn't answer: shown as one line, nothing that needs its answer is offered
            MacXcodeEngine.Answer = _ => Task.FromResult((69, "You have not agreed to the Xcode license agreements.")); l = await MacXcodeEngine.Read(home, _ => false);
            Check("Xcode: without its answer simulators are left alone", l.Problem?.Contains("license") == true && !l.Items.Any(i => i.CanRemove && i.Kind != XcodeKind.Support && i.Name != Loc.T("mac.xcode.cache.docs")) && l.Items.Count(i => i.Kind == XcodeKind.Device) == 1, l.Problem);
            var none = await MacXcodeEngine.Read(Path.Combine(box, "nobody"), _ => false); Check("Xcode: nothing there, nothing shown", none.Items.Count == 0);
        }
        finally { MacXcodeEngine.Answer = null; }
        var me = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); string Me(string p) => Path.Combine(me, p.Replace('/', Path.DirectorySeparatorChar));
        foreach (var p in new[] { "Library/Developer/Xcode/Archives", "Library/Developer/Xcode/Archives/2025-01-01/x.xcarchive", "Library/Developer/Xcode/UserData", "Library/Developer/CoreSimulator/Devices/x", "Library/Developer/Xcode", ".android/avd/x.avd" }) Check("never cleaned: ~/" + p, Protected.MustNotDelete(Me(p)));
        Check("device files and caches may be cleaned", !Protected.MustNotDelete(Me("Library/Developer/Xcode/iOS DeviceSupport/16.6 (20G75)")) && !Protected.MustNotDelete(Me("Library/Developer/CoreSimulator/Caches/dyld")) && !Protected.MustNotDelete(Me("Library/Developer/Xcode/DerivedData/x")));
        if (OperatingSystem.IsMacOS()) await RealXcode();
    }

    /// <summary>Two versions of Xcode, a running preview simulator, errors that look like empty lists, and two readings at once.</summary>
    static async Task OddAnswers(string home)
    {
        var f = XcodeDemo(home); MacXcodeEngine.Answer = f.Answer; string Id(int n) => FakeSimctl.Id(n); XcodeList l = null; async Task<XcodeItem> Get(int n) => (l = await MacXcodeEngine.Read(home, _ => false)).Items.First(i => i.Key == Id(n));
        try
        {
            // the watch system is installed, only this Xcode can't use the watch; the system of the iPhone 12 really isn't there
            f.Devices[3] = f.Devices[3] with { available = false }; string dead = Loc.T("mac.xcode.dead"), other = Loc.T("mac.xcode.notthis");
            Check("Xcode: \"no longer installed\" only if that is so", (await Get(4)).Note == other && (await Get(1)).Note == dead && dead != other, (await Get(4)).Note);
            f.Odd = q => q == "runtime list -j" ? (1, "{}") : null; Check("Xcode: without a list of systems nothing is said about them", (await Get(1)).Note == other && !l.Items.Any(i => i.Kind == XcodeKind.Runtime)); f.Odd = null;

            // a running preview simulator holds its system, in the list and right before deleting
            var system = await Get(21); f.Previews[0] = f.Previews[0] with { state = "Booted" }; f.Asked.Clear(); var r = await MacXcodeEngine.Remove(new[] { system }, home, _ => false);
            Check("Xcode: a system used by a running preview stays", system.CanRemove && r.gone.Count == 0 && r.stayed.Count == 1 && !f.Asked.Any(a => a.Contains("delete")), string.Join(" | ", r.stayed)); var held = await Get(21); Check("Xcode: and isn't offered", !held.CanRemove && held.Note == Loc.T("mac.xcode.booted.uses"), held.Note);
            f.Previews[0] = f.Previews[0] with { state = "Shutdown" }; f.Odd = q => q.StartsWith("--set") ? (1, "error") : null; held = await Get(21); r = await MacXcodeEngine.Remove(new[] { system }, home, _ => false); Check("Xcode: no word about the previews, no system deleted", !held.CanRemove && held.Note == Loc.T("mac.xcode.unknown") && r.gone.Count == 0 && f.Runtimes.Count == 4, held.Note); f.Odd = null;

            // an error is never "already gone"
            var pick = new[] { await Get(1), await Get(23), l.Items.First(i => i.Set == "previews") };
            foreach (var (name, exit) in new[] { ("an error", 1), ("an error without a code", 0) })
            {
                f.Asked.Clear(); f.Odd = q => q == "runtime list -j" ? (exit, "{\"error\":\"service unavailable\"}") : q.EndsWith("list -j devices") ? (exit, "{\"devices\":{}}") : null; r = await MacXcodeEngine.Remove(pick, home, _ => false); f.Odd = null;
                Check($"Xcode: {name} is not \"deleted\"", r.gone.Count == 0 && r.bytes == 0 && r.stayed.Count == 3 && Directory.Exists(f.Dir(Id(1))) && !f.Asked.Any(a => a.Contains("delete")), $"{r.bytes} {string.Join(" | ", r.stayed)}");
            }
            f.Devices.RemoveAll(d => d.id == Id(1)); Directory.Delete(f.Dir(Id(1)), true); r = await MacXcodeEngine.Remove(pick[..1], home, _ => false); Check("Xcode: one deleted elsewhere meanwhile is gone", r.gone.Count == 1 && r.stayed.Count == 0, string.Join(" | ", r.stayed));

            // reading waits for a removal and the other way round
            int busy = 0, most = 0; MacXcodeEngine.Answer = async a => { most = Math.Max(most, Interlocked.Increment(ref busy)); await Task.Delay(15); var x = await f.Answer(a); Interlocked.Decrement(ref busy); return x; };
            var removal = MacXcodeEngine.Remove(pick[1..], home, _ => Volatile.Read(ref busy) > 0); await Task.WhenAll(MacXcodeEngine.Read(home, _ => false), MacXcodeEngine.Read(home, _ => false), removal); r = await removal;
            Check("Xcode: readings meanwhile don't stop a removal", most == 1 && r.gone.Count == 2 && r.stayed.Count == 0 && !Directory.Exists(f.PreviewDir(Id(31))), $"{most} {string.Join(" | ", r.stayed)}");
        }
        finally { MacXcodeEngine.Answer = null; }
    }

    /// <summary>The real Xcode of the test machine: its answers are only read, except for one simulator that is made here and deleted again.</summary>
    static async Task RealXcode()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); var time = System.Diagnostics.Stopwatch.StartNew(); var l = await MacXcodeEngine.Read(home, _ => false);
        Check("real Xcode: list read", l != null, $"{l.Items.Count} items, {Fmt.Size(l.All)}, {time.Elapsed.TotalSeconds:0} s {l.Problem}");
        foreach (var g in l.Items.GroupBy(i => i.Kind)) Check($"real Xcode: {g.Key}", true, string.Join(" | ", g.Take(6).Select(i => $"{MacXcodeEngine.Line(i)} {(i.CanRemove ? "+" : "-")}{(i.Newest ? "N" : "")} {i.Used:yyyy-MM-dd} {i.Note}")));
        var (exit, dir) = await Files.Tool("/usr/bin/xcode-select", 10_000, "-p"); dir = dir.Trim();
        if (exit != 0 || !dir.Contains(".app/") || l.Problem != null) { Check("SKIPPED, no Xcode that answers here: simulators", true, dir); return; }
        // what runs while simctl answers: none of it may look like an open Xcode
        static bool Open(List<string> now) => now != null && (MacPrograms.Apps(now).Any(a => MacNative.BundleId(a) == "com.apple.dt.Xcode") || now.Any(p => p.EndsWith("/xcodebuild")));
        if (Open(MacNative.RunningPrograms())) Check("SKIPPED, Xcode is open here: Tidy's own question", true);
        else
        {
            var ask = Files.Tool("/usr/bin/env", 120_000, "DEVELOPER_DIR=" + dir, "/usr/bin/xcrun", "simctl", "list", "-j"); int seen = 0; string bad = null;
            while (!ask.IsCompleted) { var now = MacNative.RunningPrograms(); if (now?.Any(p => p.EndsWith("/simctl")) == true) seen++; if (Open(now)) bad ??= string.Join(" | ", now.Where(p => p.Contains(".app/Contents/Developer"))); await Task.Delay(10); }
            Check("real Xcode: Tidy's own question doesn't make it open", bad == null, bad ?? $"simctl seen {seen} times");
        }
        var (_, text) = await Files.Tool("/usr/bin/xcrun", 120_000, "simctl", "list", "-j", "devices"); var some = MacXcodeEngine.ParseDevices(text)?.FirstOrDefault(d => d.Available == true && d.Type != null);
        if (some == null) { Check("SKIPPED, no usable simulator here", true); return; }
        Check("real Xcode: states, dates and folders are understood", some.State != null && MacXcodeEngine.System(some.Runtime).version != null, some);
        var (made, id) = await Files.Tool("/usr/bin/xcrun", 120_000, "simctl", "create", "Tidy test", some.Type, some.Runtime);
        if (made != 0) { Check("SKIPPED, no simulator could be made", true, id.Trim()); return; }
        id = System.Text.RegularExpressions.Regex.Match(id, "[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}").Value; l = await MacXcodeEngine.Read(home, _ => false); var mine = l.Items.FirstOrDefault(i => i.Key == id); int count = l.Items.Count(i => i.Kind == XcodeKind.Device);
        Check("real Xcode: the new simulator is offered", mine is { CanRemove: true, Name: "Tidy test" } && mine.Paths.Count == 1, mine?.Bytes); if (mine == null) return;
        var r = await MacXcodeEngine.Remove(new[] { mine }, home, _ => false); l = await MacXcodeEngine.Read(home, _ => false);
        Check("real Xcode: only that simulator is deleted", r.gone.Count == 1 && !Directory.Exists(mine.Paths[0]) && l.Items.All(i => i.Key != id) && l.Items.Count(i => i.Kind == XcodeKind.Device) == count - 1, string.Join(" | ", r.stayed));
    }

    /// <summary>The line in the cleanup page, the list, the question, and the list after deleting.</summary>
    static void XcodeShots(MainWindow w, Action<string> shot)
    {
        var f = XcodeDemo(CareView.Home); f.Devices[3] = f.Devices[3] with { available = false }; MacXcodeEngine.Answer = f.Answer; w.ShowCare("Cleaner"); T Find<T>() where T : Control => w.GetVisualDescendants().OfType<T>().First();
        Pump(8, () => Find<XcodeLine>().IsVisible); Check("Xcode line in the cleanup page", Find<XcodeLine>().IsVisible); Find<XcodeLine>().BringIntoView(); shot("7a2-Cleaner-Xcode");
        w.ShowCare("Xcode"); Pump(0.5); shot("7g-Xcode"); var page = Find<XcodePage>(); var ticks = page.GetVisualDescendants().OfType<CheckBox>().ToList(); Check("Xcode list: nothing is ticked", ticks.Count > 5 && ticks.All(c => c.IsChecked == false), ticks.Count);
        ticks[2].IsChecked = true; ticks[4].IsChecked = true; Pump(0.2); page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd(); shot("7h-Xcode-end");
        var delete = page.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("danger")); Check("Xcode list: can delete what is ticked", delete.IsEnabled); delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); shot("7i-Xcode-question");
        int before = f.Devices.Count; w.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Pump(1); Check("Xcode list: Return doesn't delete for good", f.Devices.Count == before && w.OverlayOpen); Click(w, w.GetVisualDescendants().OfType<Button>().Last(b => b.Classes.Contains("danger") && b.IsEffectivelyVisible)); Pump(8, () => f.Devices.Count < before && page.GetVisualDescendants().OfType<CheckBox>().Count() < ticks.Count); shot("7j-Xcode-after");
        Check("Xcode list: gone after the question, measured again", f.Devices.Count == before - 1 && page.GetVisualDescendants().OfType<CheckBox>().Count() == ticks.Count - 2, $"{before} {f.Devices.Count}"); w.ShowCare("Cleaner"); Pump(1);
    }
}
#endif
