using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tidy.Care;

/// <summary>The order is the order of the list, and of removing: simulators go before the systems they run on.</summary>
public enum XcodeKind { Support, Device, Runtime, Cache, Archives, Android }

/// <summary>One thing Xcode, its simulators or Android Studio left on the disk.</summary>
public sealed class XcodeItem
{
    public XcodeKind Kind;
    public string Key;                               // stays the same when the list is read again
    public string Name, Sub;                         // "iOS 17.5 (21F79)" and what else is known: device model, system
    public string Version;                           // null: unknown
    public string Platform;                          // iOS, watchOS, tvOS, visionOS
    public long Bytes;
    public DateTime? Used;                           // UTC; for system files of a device: when they were copied. Null: not recorded
    public readonly List<string> Paths = new();      // what is measured, and deleted if Kind is Support or Cache
    public readonly List<string> Ids = new();        // what simctl is given
    public string Set;                               // "previews": Xcode's own simulators for previews
    public string Runtime;                           // system a simulator needs / this is
    public bool CanRemove;
    public bool Newest;                              // the newest one of its platform
    public bool Dead;                                // rest of an interrupted deletion: ticked in advance
    public string Note;                              // why it can't be removed, or what is wrong with it
}

public sealed class XcodeList
{
    public readonly List<XcodeItem> Items = new();
    public readonly List<string> Open = new();       // programs that must be closed first
    public string Problem;                           // Xcode didn't tell about its simulators
    public long Removable => Items.Where(i => i.CanRemove).Sum(i => i.Bytes);
    public long All => Items.Sum(i => i.Bytes);
}

/// <summary>What simctl says about one simulator.</summary>
public sealed record SimDevice(string Id, string Name, string Runtime, string State, bool? Available, DateTime? Used, long Size, string Type)
{
    /// <summary>Only a simulator that is known to be off is ever touched; "Booting", "Creating" and missing states are not.</summary>
    public bool Off => string.Equals(State, "Shutdown", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What simctl says about one installed simulator system.</summary>
public sealed record SimRuntime(string Id, string Platform, string Version, string Build, string Runtime, string Kind, string State, bool Deletable, long Size, DateTime? Used, string Path);

/// <summary>
/// Old Xcode and simulator leftovers. Folders with system files of connected devices and rebuildable caches are deleted through
/// SafeDelete; simulators and their systems only through Xcode's own tool. Archives (the user's released apps) and Android's
/// emulators are measured and shown, never deleted.
/// </summary>
public static class MacXcodeEngine
{
    /// <summary>Answers in place of Xcode's simctl (tests and pictures; a test must never reach real simulators).</summary>
    public static Func<string[], Task<(int exit, string output)>> Answer;

    /// <summary>Counts up when something was deleted, so that open pages measure again.</summary>
    public static int Changes { get; private set; }

    // ---------- asking Xcode ----------

    static bool IsXcode(string dir) => dir.Contains(".app/Contents/Developer", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(dir, "usr", "bin", "simctl"));

    /// <summary>
    /// The developer folder of a complete Xcode, or null. macOS opens an installation window when xcrun is used without developer
    /// tools, and Apple's small command line package has no simulators; so xcrun is only called after this found a real Xcode.
    /// </summary>
    static async Task<string> Developer()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var (exit, output) = await global::Tidy.Files.Tool("/usr/bin/xcode-select", 10_000, "-p");
        var chosen = exit == 0 ? output.Split('\n')[0].Trim().TrimEnd('/') : "";
        if (IsXcode(chosen)) return chosen;
        // the command line package is chosen on many Macs that have Xcode as well
        try { return Directory.GetDirectories("/Applications", "Xcode*.app").OrderBy(d => d.Length).Select(d => d + "/Contents/Developer").FirstOrDefault(IsXcode); } catch { return null; }
    }

    static async Task<(int exit, string output)> Simctl(int timeoutMs, params string[] args)
    {
        if (Answer != null) return await Answer(args);
        if (await Developer() is not string dev) return (-1, "");
        return await global::Tidy.Files.Tool("/usr/bin/env", timeoutMs, new[] { "DEVELOPER_DIR=" + dev, "/usr/bin/xcrun", "simctl" }.Concat(args).ToArray());
    }

    static string[] In(string set, params string[] args) => set == null ? args : new[] { "--set", set }.Concat(args).ToArray();
    // null: no usable answer. An error can come with something that looks like an empty list
    static async Task<List<SimDevice>> Devices(string set) => await Simctl(120_000, In(set, "list", "-j", "devices")) is (0, var output) ? ParseDevices(output) : null;
    static async Task<List<SimRuntime>> Runtimes() => await Simctl(120_000, "runtime", "list", "-j") is (0, var output) ? ParseRuntimes(output) : null;

    /// <summary>The simulators Xcode makes for previews are a set of their own; simctl would create it, so it isn't asked without the folder.</summary>
    static string PreviewFolder(string home) => Lib(home, "Xcode", "UserData", "Previews", "Simulator Devices");
    static async Task<List<SimDevice>> Previews(string home) => Directory.Exists(PreviewFolder(home)) ? await Devices("previews") : new();
    static async Task<List<SimDevice>> AllDevices(string home) => await Devices(null) is { } own && await Previews(home) is { } previews ? own.Concat(previews).ToList() : null;

    /// <summary>One reading or removal at a time: a removal must not meet the tools another reading has started, nor a reading a half-done removal.</summary>
    static readonly SemaphoreSlim Gate = new(1);

    // ---------- reading its answers: every field can be missing or of another kind ----------

    /// <summary>The first JSON object in the text; warnings can stand before and after it. Null if there is none.</summary>
    static JsonElement? Json(string text)
    {
        for (int i = text?.IndexOf('{') ?? -1; i >= 0; i = text.IndexOf('{', i + 1))
            try { var r = new Utf8JsonReader(Encoding.UTF8.GetBytes(text[i..])); using var d = JsonDocument.ParseValue(ref r); return d.RootElement.Clone(); }
            catch (JsonException) { }
        return null;
    }

    static JsonElement? Field(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;
    static string Str(JsonElement e, string name) => Field(e, name) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } s ? s : null;
    static long Num(JsonElement e, string name) => Field(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) && n > 0 ? n : 0;
    static bool? Bool(JsonElement e, string name) => Field(e, name) switch
    {
        { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } v => v.GetString().ToUpperInvariant() switch { "YES" or "TRUE" => true, "NO" or "FALSE" => false, _ => null },   // Xcode 10 wrote "YES"
        _ => null,
    };
    static DateTime? Date(JsonElement e, string name) => DateTime.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d.Year > 2005 ? d : null;

    /// <summary>simctl list -j devices: {"devices": {"com.apple…SimRuntime.iOS-17-5": [{…}, …]}}. Null: not an answer of that kind.</summary>
    public static List<SimDevice> ParseDevices(string text)
    {
        if (Json(text) is not JsonElement root || Field(root, "devices") is not { ValueKind: JsonValueKind.Object } all) return null;
        var list = new List<SimDevice>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var system in all.EnumerateObject())
        {
            if (system.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var d in system.Value.EnumerateArray())
                if (Str(d, "udid") is string id && seen.Add(id))
                    list.Add(new(id, Str(d, "name") ?? id, system.Name, Str(d, "state"), Bool(d, "isAvailable") ?? (Str(d, "availability")?.Contains("unavailable") == true ? false : null), Date(d, "lastBootedAt"), Num(d, "dataPathSize"), Str(d, "deviceTypeIdentifier")));
        }
        return list;
    }

    /// <summary>simctl runtime list -j: {"&lt;id&gt;": {"identifier", "version", "build", "sizeBytes", "deletable", …}, …}. Null: not an answer of that kind.</summary>
    public static List<SimRuntime> ParseRuntimes(string text)
    {
        if (Json(text) is not JsonElement root) return null;
        var list = new List<SimRuntime>();
        foreach (var p in root.EnumerateObject())
        {
            var r = p.Value; if (r.ValueKind != JsonValueKind.Object) continue;
            var system = Str(r, "runtimeIdentifier"); var (platform, version) = System(system);
            platform = Str(r, "platformIdentifier")?.ToLowerInvariant() switch
            {
                "com.apple.platform.iphonesimulator" => "iOS", "com.apple.platform.watchsimulator" => "watchOS", "com.apple.platform.appletvsimulator" => "tvOS", "com.apple.platform.xrsimulator" => "visionOS", _ => platform,
            };
            list.Add(new(Str(r, "identifier") ?? p.Name, platform, Str(r, "version") ?? version, Str(r, "build"), system, Str(r, "kind"), Str(r, "state"), Bool(r, "deletable") == true, Num(r, "sizeBytes"), Date(r, "lastUsedAt"), Str(r, "path")));
        }
        return list.Count == 0 && root.EnumerateObject().Any() ? null : list;   // {"error": …} is not "none installed"
    }

    /// <summary>"com.apple.CoreSimulator.SimRuntime.iOS-17-5" (or "iOS 12.1" from an old Xcode) → iOS, 17.5.</summary>
    public static (string platform, string version) System(string id)
    {
        var m = Regex.Match(id ?? "", @"(?:^|\.)([A-Za-z]+)[- ](\d+(?:[-.]\d+)*)$");
        if (!m.Success) return (null, null);
        return (m.Groups[1].Value is "xrOS" ? "visionOS" : m.Groups[1].Value, m.Groups[2].Value.Replace('-', '.'));
    }

    /// <summary>
    /// The folder names below "iOS DeviceSupport": "16.6 (20G75)", "15.2 (19C56) arm64e", and since Xcode 15 with the device in front:
    /// "iPhone15,2 17.5 (21F79)". Null for any other name.
    /// </summary>
    public static (string device, string version, string build)? SupportName(string name)
    {
        var m = Regex.Match(name, @"^(?:([A-Za-z]+\d+,\d+) )?(\d+(?:\.\d+)+) \(([0-9A-Za-z]+)\)(?: arm64\w*)?$");
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value) : null;
    }

    public static int Compare(string a, string b)
    {
        static int[] Parts(string v) => (v ?? "").Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        int[] x = Parts(a), y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++) { int c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0); if (c != 0) return c; }
        return 0;
    }

    /// <summary>Marks the newest version of each platform; the same version can be there for two devices or as two builds.</summary>
    static void MarkNewest(IEnumerable<XcodeItem> items)
    {
        foreach (var g in items.Where(i => i.Version != null && i.Platform != null).GroupBy(i => i.Platform))
        {
            var top = g.Select(i => i.Version).Aggregate((a, b) => Compare(a, b) >= 0 ? a : b);
            foreach (var i in g) i.Newest = Compare(i.Version, top) == 0;
        }
    }

    // ---------- the list ----------

    // simctl also takes words like "all" and "unavailable" in this place, so nothing but a real identifier is ever passed on
    static bool IsId(string id) => Guid.TryParseExact(id, "D", out _);
    static string Lib(string home, params string[] p) => Path.Combine(new[] { home, "Library", "Developer" }.Concat(p).ToArray());
    static bool IsLink(string p) { try { return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0; } catch { return true; } }
    static string[] Subs(string dir) { try { return Directory.Exists(dir) && !IsLink(dir) ? Directory.GetDirectories(dir).Where(d => !IsLink(d)).ToArray() : Array.Empty<string>(); } catch { return Array.Empty<string>(); } }
    static long Size(string dir, CancellationToken ct) => Directory.Exists(dir) && !IsLink(dir) ? new Scanner().Scan(dir, ct).Size : 0;
    static bool Leftover(string dir) => Path.GetFileName(dir).StartsWith(SafeDelete.Doomed, StringComparison.Ordinal);

    static readonly (string folder, string platform)[] SupportFolders = { ("iOS DeviceSupport", "iOS"), ("watchOS DeviceSupport", "watchOS"), ("tvOS DeviceSupport", "tvOS"), ("visionOS DeviceSupport", "visionOS"), ("xrOS DeviceSupport", "visionOS") };
    static IEnumerable<(string name, string[] parents)> Caches(string home) => new[]
    {
        ("simulators", new[] { Lib(home, "CoreSimulator", "Caches") }),
        ("docs", new[] { Lib(home, "Xcode", "DocumentationCache"), Lib(home, "Xcode", "DocumentationIndex") }),
    };

    const string SimCache = "cache.simulators";

    /// <summary>The only places where a folder is deleted: directly below one of these.</summary>
    static bool Allowed(string path, string home)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        return SupportFolders.Select(s => Lib(home, "Xcode", s.folder)).Concat(Caches(home).SelectMany(c => c.parents)).Any(p => string.Equals(Path.GetFullPath(p), parent, StringComparison.Ordinal));
    }

    static readonly (string name, string[] who)[] Programs = { ("Xcode", new[] { "Xcode", "com.apple.dt.Xcode" }), ("Simulator", new[] { "Simulator", "com.apple.iphonesimulator" }), ("xcodebuild", new[] { "xcodebuild" }), ("Instruments", new[] { "Instruments", "com.apple.dt.Instruments" }) };
    static List<string> OpenNow(Func<string, bool> running) => Programs.Where(p => p.who.Any(running)).Select(p => p.name).ToList();

    /// <param name="home">The user folder (tests pass a sandbox).</param>
    public static async Task<XcodeList> Read(string home, Func<string, bool> running, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct); try { return await ReadNow(home, running, ct); } finally { Gate.Release(); }
    }

    static async Task<XcodeList> ReadNow(string home, Func<string, bool> running, CancellationToken ct)
    {
        var l = new XcodeList(); bool xcode = Answer != null || await Developer() != null;
        await Task.Run(() => { l.Open.AddRange(OpenNow(running)); ReadFolders(l, home, ct); });
        bool? on = xcode ? await ReadSimulators(l, home, ct) : false;
        if (!xcode && Directory.Exists(Lib(home, "CoreSimulator", "Devices"))) await Task.Run(() => SimulatorFolder(l, home, Loc.T("mac.xcode.noxcode"), ct));
        // a simulator that runs works with its cache
        foreach (var c in l.Items.Where(i => i.Key == SimCache)) if (on != false) { c.CanRemove = false; c.Note = Loc.T(on == true ? "mac.xcode.booted.some" : "mac.xcode.unknown"); }
        var sorted = l.Items.OrderBy(i => i.Kind).ToList(); l.Items.Clear(); l.Items.AddRange(sorted);
        return l;
    }

    static void ReadFolders(XcodeList l, string home, CancellationToken ct)
    {
        var support = new List<XcodeItem>();
        foreach (var (folder, platform) in SupportFolders)
            foreach (var d in Subs(Lib(home, "Xcode", folder)))
            {
                var name = Path.GetFileName(d); var i = new XcodeItem { Kind = XcodeKind.Support, Key = d, Bytes = Size(d, ct), CanRemove = true, Platform = platform };
                i.Paths.Add(d); try { var info = new DirectoryInfo(d); i.Used = info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc; } catch { }
                if (Leftover(d)) { i.Dead = true; i.Name = Loc.T("mac.xcode.half"); }
                else if (SupportName(name) is var (device, version, build)) { i.Version = version; i.Name = $"{platform} {version} ({build})"; i.Sub = device; }
                else { i.Name = $"{platform} · {name}"; i.CanRemove = false; i.Note = Loc.T("mac.xcode.odd"); }   // not one of Xcode's names: whose it is, is unknown
                support.Add(i);
            }
        MarkNewest(support); l.Items.AddRange(support.OrderBy(i => i.Platform).ThenByDescending(i => i.Version, Comparer<string>.Create(Compare)));

        foreach (var (name, parents) in Caches(home))
        {
            var i = new XcodeItem { Kind = XcodeKind.Cache, Key = "cache." + name, Name = Loc.T("mac.xcode.cache." + name), Sub = Loc.T($"mac.xcode.cache.{name}.text"), CanRemove = true };
            foreach (var d in parents.SelectMany(Subs)) { i.Paths.Add(d); i.Bytes += Size(d, ct); }
            if (i.Bytes > 0) l.Items.Add(i);
        }

        var archives = Lib(home, "Xcode", "Archives");
        if (Size(archives, ct) is > 0 and var size)
        {
            int n = Subs(archives).Sum(d => d.EndsWith(".xcarchive", StringComparison.OrdinalIgnoreCase) ? 1 : Subs(d).Count(a => a.EndsWith(".xcarchive", StringComparison.OrdinalIgnoreCase)));
            var i = new XcodeItem { Kind = XcodeKind.Archives, Key = "archives", Name = Loc.T("mac.xcode.archives.name"), Sub = n > 0 ? Loc.P("mac.xcode.archives.count", n, Fmt.Count(n)) : null, Bytes = size }; i.Paths.Add(archives); l.Items.Add(i);
        }

        // Android Studio's: only shown
        var android = new List<XcodeItem>();
        void Android(string dir, string name, string sub) { var i = new XcodeItem { Kind = XcodeKind.Android, Key = dir, Name = name, Sub = sub, Bytes = Size(dir, ct) }; i.Paths.Add(dir); if (i.Bytes > 0) android.Add(i); }
        foreach (var d in Subs(Path.Combine(home, ".android", "avd"))) if (d.EndsWith(".avd", StringComparison.OrdinalIgnoreCase)) Android(d, AvdName(d), Loc.T("mac.xcode.android.device"));
        var images = Path.Combine(home, "Library", "Android", "sdk", "system-images");
        foreach (var d in Subs(images).SelectMany(Subs).SelectMany(Subs)) Android(d, Path.GetRelativePath(images, d).Replace(Path.DirectorySeparatorChar.ToString(), " · "), Loc.T("mac.xcode.android.image"));
        l.Items.AddRange(android.OrderByDescending(i => i.Bytes));
    }

    static string AvdName(string dir)
    {
        try { foreach (var line in File.ReadLines(Path.Combine(dir, "config.ini")).Take(400)) if (line.Split('=', 2) is [var k, var v] && k.Trim() == "avd.ini.displayname" && v.Trim().Length > 0) return v.Trim(); } catch { }
        return Path.GetFileNameWithoutExtension(dir).Replace('_', ' ');
    }

    /// <summary>The simulators as one line without a tick box: when Xcode can't be asked, nobody knows which of them are what.</summary>
    static void SimulatorFolder(XcodeList l, string home, string why, CancellationToken ct)
    {
        var dir = Lib(home, "CoreSimulator", "Devices"); var i = new XcodeItem { Kind = XcodeKind.Device, Key = "devices", Name = Loc.T("mac.xcode.device.all"), Bytes = Size(dir, ct), Note = why };
        i.Paths.Add(dir); if (i.Bytes > 0) l.Items.Add(i);
    }

    static bool Leaving(SimRuntime r) => r.State?.StartsWith("Delet", StringComparison.OrdinalIgnoreCase) == true;
    /// <summary>Does this simulator run on this system now? Yes if the system has no name to compare.</summary>
    static bool Uses(SimDevice d, SimRuntime r) => !d.Off && (r.Runtime == null || d.Runtime == r.Runtime);

    /// <returns>Is any simulator on? Null: Xcode didn't say.</returns>
    static async Task<bool?> ReadSimulators(XcodeList l, string home, CancellationToken ct)
    {
        var (exit, output) = await Simctl(120_000, "list", "-j", "devices"); var devices = exit == 0 ? ParseDevices(output) : null;
        if (devices == null) { l.Problem = Loc.T("mac.xcode.failed") + (Short(output) is string s ? "\n" + s : ""); await Task.Run(() => SimulatorFolder(l, home, Loc.T("mac.xcode.unknown"), ct)); return null; }
        var known = await Runtimes(); var runtimes = known ?? new();   // Xcode 13 and older don't know this command
        var previews = await Previews(home);
        // "not available" can also mean that only this Xcode can't use it (another Xcode is newer or older); then nothing is said about its system
        bool NoSystem(SimDevice d) => known != null && known.All(r => r.Runtime != null && (r.Runtime != d.Runtime || Leaving(r)));

        var sims = await Task.Run(() => devices.Select(d =>
        {
            var (platform, version) = System(d.Runtime); var dir = Lib(home, "CoreSimulator", "Devices", d.Id);
            var i = new XcodeItem { Kind = XcodeKind.Device, Key = d.Id, Name = d.Name, Sub = platform == null ? d.Runtime : $"{platform} {version}", Platform = platform, Version = version, Runtime = d.Runtime, Used = d.Used, CanRemove = d.Off && IsId(d.Id) };
            i.Ids.Add(d.Id); if (IsId(d.Id) && Directory.Exists(dir)) i.Paths.Add(dir);
            i.Bytes = i.Paths.Count > 0 ? Size(dir, ct) : d.Size;
            i.Note = !d.Off ? Loc.T("mac.xcode.booted") : d.Available == false ? Loc.T(NoSystem(d) ? "mac.xcode.dead" : "mac.xcode.notthis") : null;
            return (d, i);
        }).ToList(), ct);
        l.Items.AddRange(sims.OrderBy(x => x.d.Available != false).ThenByDescending(x => x.i.Bytes).Select(x => x.i));

        var systems = runtimes.Where(r => !Leaving(r)).Select(r =>
        {
            bool part = r.Kind?.Contains("Bundled", StringComparison.OrdinalIgnoreCase) == true, used = devices.Concat(previews ?? new()).Any(d => Uses(d, r));
            var i = new XcodeItem { Kind = XcodeKind.Runtime, Key = r.Id, Platform = r.Platform, Version = r.Version, Runtime = r.Runtime, Bytes = r.Size, Used = r.Used, CanRemove = r.Deletable && !part && !used && previews != null && IsId(r.Id) };
            i.Name = (r.Platform ?? Loc.T("mac.xcode.runtime.name")) + (r.Version != null ? " " + r.Version : "") + (r.Build != null ? $" ({r.Build})" : "");
            int n = devices.Count(d => d.Runtime == r.Runtime && r.Runtime != null); if (n > 0) i.Sub = Loc.P("mac.xcode.runtime.sims", n, Fmt.Count(n));
            i.Note = part ? Loc.T("mac.xcode.runtime.part") : used ? Loc.T("mac.xcode.booted.uses") : !i.CanRemove ? Loc.T(r.Deletable && previews == null ? "mac.xcode.unknown" : "mac.xcode.runtime.locked") : string.Equals(r.State, "Unusable", StringComparison.OrdinalIgnoreCase) ? Loc.T("mac.xcode.runtime.broken") : null;
            i.Ids.Add(r.Id); if (r.Path?.StartsWith("/Library/Developer/") == true) i.Paths.Add(r.Path); return i;
        }).ToList();
        MarkNewest(systems); l.Items.AddRange(systems.OrderBy(i => i.Platform).ThenByDescending(i => i.Version, Comparer<string>.Create(Compare)));

        bool on = devices.Any(d => !d.Off); bool? previewsOn = previews?.Any(d => !d.Off); var folder = PreviewFolder(home);
        if (Subs(folder).Any(d => IsId(Path.GetFileName(d))))
        {
            var i = new XcodeItem { Kind = XcodeKind.Cache, Key = "previews", Set = "previews", Name = Loc.T("mac.xcode.cache.previews"), Sub = Loc.T("mac.xcode.cache.previews.text"), Bytes = await Task.Run(() => Size(folder, ct)) };
            i.Paths.Add(folder); if (previews != null) i.Ids.AddRange(previews.Select(d => d.Id));
            i.CanRemove = previewsOn == false && i.Ids.Count > 0 && i.Ids.All(IsId); i.Note = previewsOn == true ? Loc.T("mac.xcode.booted.some") : i.CanRemove ? null : Loc.T("mac.xcode.unknown");
            if (previews == null || i.Ids.Count > 0) l.Items.Add(i);
        }
        return on || previewsOn == true ? true : previewsOn == null ? null : false;
    }

    // ---------- removing ----------

    static string Short(string output)
    {
        var l = (output ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(3).Select(x => x.Length > 200 ? x[..200] + "…" : x).ToList();
        return l.Count == 0 ? null : string.Join("\n", l);
    }

    /// <summary>
    /// Deletes exactly the given items, for good. Everything is asked again right before: whether Xcode or a simulator was started
    /// since the list was read, and whether the item is still the same. Returns what is really gone and why something stayed.
    /// </summary>
    public static async Task<(long bytes, List<XcodeItem> gone, List<string> stayed)> Remove(IEnumerable<XcodeItem> items, string home, Func<string, bool> running, Action<XcodeItem> now = null, CancellationToken ct = default)
    {
        await Gate.WaitAsync(); try { return await RemoveNow(items, home, running, now, ct); } finally { Gate.Release(); }
    }

    static async Task<(long bytes, List<XcodeItem> gone, List<string> stayed)> RemoveNow(IEnumerable<XcodeItem> items, string home, Func<string, bool> running, Action<XcodeItem> now, CancellationToken ct)
    {
        long bytes = 0; var gone = new List<XcodeItem>(); var stayed = new List<string>();
        foreach (var i in items.Where(i => i.CanRemove && i.Kind is XcodeKind.Support or XcodeKind.Device or XcodeKind.Runtime or XcodeKind.Cache).OrderBy(i => i.Kind).ToList())
        {
            if (ct.IsCancellationRequested) break;
            if (await Task.Run(() => OpenNow(running)) is { Count: > 0 } open) { stayed.Add(Loc.P("mac.xcode.open", open.Count, string.Join(", ", open))); break; }
            now?.Invoke(i); string why; long part = 0;
            try
            {
                if (i.Kind == XcodeKind.Runtime) why = await RemoveRuntime(i, home);
                else if (i.Ids.Count > 0) why = await RemoveDevices(i);
                else (why, part) = await RemoveFolders(i, home, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { App.LogError(e); why = string.IsNullOrWhiteSpace(e.Message) ? e.GetType().Name : e.Message; }
            Changes++;
            if (why == null) { bytes += i.Bytes; gone.Add(i); } else { bytes += Math.Min(part, i.Bytes); stayed.Add(i.Name + "\n   " + why); }
        }
        return (bytes, gone, stayed);
    }

    static async Task<string> RemoveDevices(XcodeItem i)
    {
        if (i.Ids.Count == 0 || !i.Ids.All(IsId)) return Loc.T("mac.xcode.unknown");
        if (await Devices(i.Set) is not { } before) return Loc.T("mac.xcode.failed");
        var there = before.Where(d => i.Ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (there.Any(d => !d.Off)) return Loc.T("mac.xcode.booted");
        // done only when their folders are gone too, whatever simctl says
        var folders = i.Set == null ? i.Paths : i.Ids.Select(id => Path.Combine(i.Paths[0], id)).ToList();
        async Task<string> Result(string said) { for (int n = 0; n < 20 && folders.Any(Directory.Exists); n++) await Task.Delay(Answer != null ? 1 : 500); return folders.Any(Directory.Exists) ? Short(said) ?? Loc.T("mac.xcode.stayed") : null; }
        if (there.Count == 0) return await Result(null);
        // no time limit: a simulator can hold hundreds of thousands of files
        var (_, output) = await Simctl(Timeout.Infinite, In(i.Set, new[] { "delete" }.Concat(there.Select(d => d.Id)).ToArray()));
        if (await Devices(i.Set) is not { } after) return Loc.T("mac.xcode.failed");
        return after.Any(d => there.Any(t => t.Id == d.Id)) ? Short(output) ?? Loc.T("mac.xcode.stayed") : await Result(output);
    }

    static async Task<string> RemoveRuntime(XcodeItem i, string home)
    {
        if (i.Ids.Count != 1 || !IsId(i.Ids[0])) return Loc.T("mac.xcode.unknown");
        async Task<(bool known, SimRuntime r)> Look() { var l = await Runtimes(); return (l != null, l?.FirstOrDefault(r => string.Equals(r.Id, i.Ids[0], StringComparison.OrdinalIgnoreCase))); }
        var (known, r) = await Look(); var devices = await AllDevices(home);
        if (!known || devices == null) return Loc.T("mac.xcode.failed");
        if (r == null) return null;
        if (!r.Deletable) return Loc.T("mac.xcode.runtime.locked");
        if (devices.Any(d => Uses(d, r))) return Loc.T("mac.xcode.booted.uses");
        var (exit, output) = await Simctl(Timeout.Infinite, "runtime", "delete", i.Ids[0]);
        // macOS unmounts and removes it in the background, which takes a few seconds or longer; "Deleting" is a promise, not an error
        for (int n = 0; n < 60; n++)
        {
            (known, r) = await Look();
            if (known && r == null) return null;
            if (exit != 0 && known) return Short(output) ?? Loc.T("mac.xcode.stayed");
            await Task.Delay(Answer != null ? 1 : 1000);
        }
        return r != null && Leaving(r) ? null : Short(output) ?? Loc.T("mac.xcode.stayed");
    }

    static async Task<(string why, long bytes)> RemoveFolders(XcodeItem i, string home, CancellationToken ct)
    {
        if (i.Key == SimCache && (Answer != null || await Developer() != null))
        {
            // the cache belongs to every simulator, also to the ones for previews
            if (await AllDevices(home) is not { } l) return (Loc.T("mac.xcode.failed"), 0);
            if (l.Any(d => !d.Off)) return (Loc.T("mac.xcode.booted.some"), 0);
        }
        return await Task.Run(() =>
        {
            string why = null; long bytes = 0;
            foreach (var p in i.Paths)
            {
                if (!Allowed(p, home)) { why ??= Loc.F("care.common.err.protected", p); continue; }
                var r = SafeDelete.RemoveWhole(p, DateTime.MaxValue, dryRun: false, ct); bytes += r.Bytes;
                if (r.Errors.Count > 0 || Directory.Exists(p)) why ??= r.Errors.FirstOrDefault() ?? Loc.T("mac.xcode.stayed");
            }
            return (why, bytes);
        });
    }

    public static void Record(long bytes, List<XcodeItem> gone)
    {
        if (gone.Count == 0 && bytes == 0) return;
        ChangeLog.Record(new ChangeEntry { Module = MacCleanerEngine.Module, Title = Loc.F("mac.xcode.record", Fmt.Size(bytes)), Detail = string.Join("\n", gone.Select(Line)) });
    }

    /// <summary>One line for questions and the history.</summary>
    public static string Line(XcodeItem i) => $"{i.Name}{(string.IsNullOrEmpty(i.Sub) || i.Kind == XcodeKind.Cache ? "" : " · " + i.Sub)} · {Fmt.Size(i.Bytes)}";
}
