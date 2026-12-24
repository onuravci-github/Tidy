using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Tidy;

/// <summary>An app in the Start menu (desktop program or Microsoft Store app).</summary>
public sealed class AppEntry
{
    public string Name;     // "Paint", "Calculator"
    public string Id;       // parsing name in the Apps folder (AUMID or {known folder}\path.exe)
    public string ExePath;  // real .exe path if known (for file location / run as administrator); null for Store apps
    public string Folded;   // folded name used for searching
    public string Alt;      // second search name: exe name and package name ("mspaint", "windowscalculator") — for "calc", "notepad", "cmd"
    public string Names = ""; // equivalent names ("calculator", "task manager"), folded, separated by " | "
    public string Keys = "";  // hint keywords ("log", "pin", "dark mode"…), folded
    public string Kind = Loc.T("apps.kind.app"); // display type: "App", "Windows setting", "Windows tool" (display only)
    public string Target, Args;      // Windows setting/tool: the URI or file to open (null for Apps-folder entries)
    public string IconPath;          // icon source (null: the app itself)
    // open window (filled in during search; only for desktop programs with a known .exe)
    public IntPtr Window;
    public bool Running => Window != IntPtr.Zero;
    public string ShellPath => Target ?? @"shell:AppsFolder\" + Id;
    public string IconSource => IconPath ?? @"shell:AppsFolder\" + Id;
    public string Key => "app:" + Id;
}

/// <summary>
/// The apps in the Windows "Apps" folder (the full Start menu list): Paint, Notepad,
/// Calculator, Settings, Steam… Read once in the background and refreshed now and then. Uninstallers, web links
/// and documents (readme, help) are left out. Changes nothing, only reads.
/// </summary>
public static class AppIndex
{
    static volatile List<AppEntry> _apps = new();
    static DateTime _loadedAt = DateTime.MinValue;
    static int _loading;

    public static IReadOnlyList<AppEntry> All => _apps;
    public static bool Loaded => _loadedAt != DateTime.MinValue;

    /// <summary>Reads the list in the background (if <paramref name="maxAge"/> has passed since the last read). Calls <paramref name="done"/> when finished.</summary>
    public static void Refresh(TimeSpan maxAge, Action done = null)
    {
        if (DateTime.Now - _loadedAt < maxAge) return;
        if (Interlocked.Exchange(ref _loading, 1) == 1) return;
        var t = new Thread(() =>
        {
            try
            {
                var list = Load();
                if (list.Count > 0 || !Loaded) { _apps = list; _loadedAt = DateTime.Now; }
            }
            catch { }
            finally { Interlocked.Exchange(ref _loading, 0); }
            if (done != null) System.Windows.Application.Current?.Dispatcher.BeginInvoke(done);
        }) { IsBackground = true, Name = "apps" };
        t.SetApartmentState(ApartmentState.STA); // Shell COM objects require STA
        t.Start();
    }

    // Start menu entries left out: the English words below, plus the Turkish Windows words for uninstall, readme, website
    // and license (matching data in Strings.tr.txt, match.apps.junk; literal words). Built at first use.
    static Regex _junk;
    static Regex Junk => _junk ??= new(@"\b(uninstall|uninst|unins\d*|deinstall|readme|release notes|web ?site|on the web|support center|license"
        + string.Concat(Loc.Turkish("match.apps.junk").Select(w => "|" + Regex.Escape(w))) + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] DocExts = { ".url", ".txt", ".chm", ".pdf", ".htm", ".html", ".rtf", ".hlp", ".md", ".log", ".ini", ".website" };

    static List<AppEntry> Load()
    {
        var list = new List<AppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var type = Type.GetTypeFromProgID("Shell.Application");
        if (type == null) return list;
        dynamic shell = Activator.CreateInstance(type);
        try
        {
            dynamic folder = shell.NameSpace("shell:::{4234d49b-0245-4df3-b780-3893943456e1}");
            if (folder == null) return list;
            foreach (dynamic item in folder.Items())
            {
                string name, id;
                try { name = (string)item.Name; id = (string)item.Path; } catch { continue; }
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                if (!Wanted(name, id)) continue;
                if (!seen.Add(name + "|" + id)) continue;
                var exe = ResolveExe(id);
                list.Add(new AppEntry { Name = name.Trim(), Id = id, ExePath = exe, Folded = Fold.Str(name.Trim()), Alt = AltName(id, exe) });
            }
        }
        catch { }
        finally { try { Marshal.FinalReleaseComObject(shell); } catch { } }
        AddExtras(list);
        return list;
    }

    /// <summary>Adds the equivalent names to the apps; adds the Windows settings pages and admin tools to the list.</summary>
    static void AddExtras(List<AppEntry> list)
    {
        var byName = new Dictionary<string, List<AppEntry>>();
        foreach (var a in list) { if (!byName.TryGetValue(a.Folded, out var l)) byName[a.Folded] = l = new(); l.Add(a); }
        foreach (var grp in AppExtras.Synonyms)
        {
            var folded = grp.Select(Fold.Str).ToArray();
            foreach (var f in folded)
                if (byName.TryGetValue(f, out var apps))
                    foreach (var a in apps) a.Names = string.Join(" | ", new[] { a.Names }.Concat(folded.Where(x => x != a.Folded)).Where(x => x.Length > 0));
        }
        // the display name is in the selected language; the name in the other language is searched too (Windows' language may differ from the app's)
        var other = Loc.All(Loc.IsTr ? "en" : "tr");
        string Alt(string key) => other.TryGetValue(key, out var v) ? v : null;
        string kindSetting = Loc.T("apps.kind.setting"), kindTool = Loc.T("apps.kind.tool");
        foreach (var (nameKey, uri, keys) in AppExtras.SettingsPages)
            AddBuiltin(list, byName, Loc.T(nameKey), Alt(nameKey), uri, null, AppExtras.Keys(nameKey, keys), kindSetting, AppExtras.SettingsIcon, null);
        string sys = Environment.SystemDirectory, win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var (nameKey, file, args, keys) in AppExtras.Tools)
        {
            string path = new[] { Path.Combine(sys, file), Path.Combine(win, file) }.FirstOrDefault(File.Exists);
            if (path == null) continue; // not on this Windows edition (e.g. gpedit.msc on Home)
            // environment variables open via rundll32; take the icon from System Properties
            string icon = file.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) ? Path.Combine(sys, "SystemPropertiesAdvanced.exe") : path;
            string exe = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && args == null ? path : null;
            AddBuiltin(list, byName, Loc.T(nameKey), Alt(nameKey), path, args, AppExtras.Keys(nameKey, keys), kindTool, icon, exe);
        }
    }

    static void AddBuiltin(List<AppEntry> list, Dictionary<string, List<AppEntry>> byName, string name, string altName, string target, string args, string keys, string kind, string icon, string exe)
    {
        var folded = Fold.Str(name);
        // name in the other language (empty if missing or identical): searched as an equivalent name
        var alt = string.IsNullOrWhiteSpace(altName) ? "" : Fold.Str(altName);
        if (alt == folded) alt = "";
        var k = Fold.Str(keys ?? "");
        // if it already exists in the Start menu with the same name (in either language) or the same file, don't add a new one; give its keywords to the existing entry
        List<AppEntry> same = byName.TryGetValue(folded, out var byN) ? byN : alt.Length > 0 && byName.TryGetValue(alt, out var byA) ? byA : null;
        if (same == null && args == null && File.Exists(target))
        {
            var file = Path.GetFileName(target);
            same = list.Where(a => a.Target == null && ((a.ExePath != null && string.Equals(a.ExePath, target, StringComparison.OrdinalIgnoreCase))
                                                     || a.Id.EndsWith("\\" + file, StringComparison.OrdinalIgnoreCase))).ToList();
            if (same.Count == 0) same = null;
        }
        if (same != null)
        {
            foreach (var a in same)
            {
                foreach (var f in new[] { folded, alt })
                    if (f.Length > 0 && a.Folded != f) a.Names = string.Join(" | ", new[] { a.Names, f }.Where(x => x.Length > 0));
                a.Keys = (a.Keys + " " + k).Trim();
            }
            return;
        }
        var e = new AppEntry
        {
            Name = name, Id = "builtin:" + target + (args == null ? "" : " " + args), Target = target, Args = args, Kind = kind,
            IconPath = icon, ExePath = exe, Folded = folded, Names = alt, Keys = k, Alt = exe != null ? Fold.Str(Path.GetFileNameWithoutExtension(exe)) : "",
        };
        list.Add(e);
        byName[folded] = new() { e };
        if (alt.Length > 0) byName.TryAdd(alt, new() { e });
    }

    /// <summary>Leaves out uninstaller, web link and document entries.</summary>
    internal static bool Wanted(string name, string id)
    {
        if (id.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || id.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return false;
        var ext = SafeExt(id);
        if (DocExts.Contains(ext)) return false;
        if (Junk.IsMatch(name)) return false;
        var file = SafeFileName(id);
        if (file.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || file.StartsWith("uninst", StringComparison.OrdinalIgnoreCase)) return false;
        if (id.StartsWith("Microsoft.AutoGenerated.", StringComparison.OrdinalIgnoreCase) && Junk.IsMatch(name)) return false;
        return true;
    }

    /// <summary>"C:\...\mspaint.exe" → "mspaint"; "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" → "windowscalculator".</summary>
    static string AltName(string id, string exe)
    {
        try
        {
            if (exe != null) return Fold.Str(Path.GetFileNameWithoutExtension(exe));
            if (id.Contains("://")) return ""; // links like steam://rungameid/…: found by name
            // path id (.msc, .cpl…): file name ("services", "compmgmt")
            if (KnownFolder.IsMatch(id) || Path.IsPathFullyQualified(id)) return Fold.Str(Path.GetFileNameWithoutExtension(id));
            if (id.StartsWith("Microsoft.AutoGenerated.", StringComparison.OrdinalIgnoreCase) || id.Contains('{')) return "";
            // Store package name: "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" → "windowscalculator"
            if (id.Contains('!') || id.Contains('_'))
            {
                var pkg = id.Split('!')[0].Split('_')[0];
                int dot = pkg.LastIndexOf('.');
                return Fold.Str(dot >= 0 ? pkg[(dot + 1)..] : pkg);
            }
            return id.Contains('.') ? "" : Fold.Str(id); // short ids like "Chrome", "MSEdge"
        }
        catch { return ""; }
    }

    static string SafeExt(string p) { try { return Path.GetExtension(p).ToLowerInvariant(); } catch { return ""; } }
    static string SafeFileName(string p) { try { return Path.GetFileName(p); } catch { return ""; } }

    static readonly Regex KnownFolder = new(@"^\{([0-9A-Fa-f\-]{36})\}\\(.+)$");

    /// <summary>"{known folder GUID}\path\x.exe" or a full path → real .exe path; null for a Store app.</summary>
    static string ResolveExe(string id)
    {
        try
        {
            string path = null;
            var m = KnownFolder.Match(id);
            if (m.Success)
            {
                var g = Guid.Parse(m.Groups[1].Value);
                if (SHGetKnownFolderPath(g, 0, IntPtr.Zero, out var p) == 0 && p != IntPtr.Zero)
                {
                    try { path = Path.Combine(Marshal.PtrToStringUni(p), m.Groups[2].Value); }
                    finally { Marshal.FreeCoTaskMem(p); }
                }
            }
            else if (Path.IsPathFullyQualified(id)) path = id;
            if (path != null && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
        }
        catch { }
        return null;
    }

    public static AppEntry ByKey(string key)
    {
        if (key == null || !key.StartsWith("app:", StringComparison.Ordinal)) return null;
        var id = key[4..];
        return _apps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Searches by name. Every word must occur in the name; matches at a word start rank higher, a word shorter than 3 letters
    /// only matches at a word start. No apps are shown for filtered searches (type:, size:, folder path…).
    /// </summary>
    public static List<(AppEntry app, int pos, int len, bool strong)> Search(string text, int max, ICollection<string> favored = null)
    {
        var res = new List<(AppEntry, int, int, bool, int score)>();
        if (string.IsNullOrWhiteSpace(text) || text.Contains(':') || text.Contains('\\') || text.Contains('*') || text.Contains('"')) return new();
        // "-word": exclude, as in file search
        var raw = text.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        var excl = raw.Where(t => t.Length > 1 && t[0] == '-').Select(t => Fold.Str(t[1..]).Trim()).Where(t => t.Length > 0).ToList();
        var q = Fold.Str(string.Join(' ', raw.Where(t => t[0] != '-'))).Trim();
        // "chrome.exe": the app that is this file. Not just any app with that word in its name: "setup.exe" is not "Inno Setup"
        bool file = q.Length > 4 && q.EndsWith(".exe", StringComparison.Ordinal);
        if (file) q = q[..^4];
        var toks = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (toks.Length == 0) return new();
        var apps = _apps; // if refreshed in the background, both loops still see the same list
        var running = RunningWindows();
        foreach (var a in apps) a.Window = FindWindow(a, running);
        foreach (var a in apps)
        {
            if (excl.Any(x => a.Folded.Contains(x, StringComparison.Ordinal))) continue;
            if (file && a.Folded != q && a.Alt != q && (a.ExePath == null || Fold.Str(Path.GetFileNameWithoutExtension(a.ExePath)) != q)) continue;
            int score = 0, firstPos = -1, firstLen = 0;
            bool ok = true, strong = true;
            for (int i = 0; i < toks.Length; i++)
            {
                var t = toks[i];
                int pos = WordStart(a.Folded, t);
                bool atStart = pos >= 0;
                if (!atStart)
                {
                    if (t.Length < 3) { ok = false; break; }
                    pos = a.Folded.IndexOf(t, StringComparison.Ordinal);
                    if (pos < 0) { ok = false; break; }
                }
                score += atStart ? 100 : 30;
                if (!atStart) strong = false; // occurring mid-word ("log" inside "catalog") is weak
                if (i == 0) { firstPos = pos; firstLen = t.Length; if (pos == 0) score += 200; }
            }
            if (!ok)
            {
                // not in the name: equivalent names / extra keywords ("calculator", "developer settings" in either language, "task manager"),
                // then the exe / package name ("calc" → Calculator, "cmd" → Command Prompt); no highlight
                firstPos = -1; firstLen = 0;
                // name typed without spaces ("wifi" → "Wi-Fi", "onedrive" → "One Drive")
                if (q.Length >= 3 && a.Folded.Replace(" ", "") == q) { score = 900; strong = true; goto matched; }
                // equivalent name ("calculator", "task manager", partial "calcula"): strong
                int ns = KeyScore(a.Names, q, toks);
                if (ns > 0) { score = ns + 40; strong = q.Length >= 3 && IsWholeKey(a.Names, q); }
                else
                {
                    // hint keyword: a two-word phrase ("dark mode", "device manager") or a long word ("environment") is strong;
                    // a short single word ("log", "pin", "update") is weak and doesn't outrank files
                    score = KeyScore(a.Keys, q, toks);
                    strong = score >= 180 && (toks.Length >= 2 || q.Length >= 7);
                }
                if (score == 0)
                {
                    if (string.IsNullOrEmpty(a.Alt) || q.Length < 3 || toks.Length > 1) continue;
                    if (a.Alt == q) { score = 250; strong = true; }
                    else if (a.Alt.StartsWith(q, StringComparison.Ordinal) || (q.Length >= 4 && a.Alt.Contains(q, StringComparison.Ordinal))) { score = 60; strong = false; }
                    else continue;
                }
            }
            matched:
            if (a.Running) score += 120; // running program first
            if (a.Folded == q) score += 1000;
            score -= Math.Min(a.Folded.Length, 60); // short name (exact hit) first
            if (favored != null && favored.Contains(a.Key)) score += 150;
            res.Add((a, firstPos, firstLen, strong, score));
        }
        return res.OrderByDescending(r => r.score).ThenBy(r => r.Item1.Name, StringComparer.CurrentCultureIgnoreCase)
                  .Take(max).Select(r => (r.Item1, r.Item2, r.Item3, r.Item4)).ToList();
    }

    /// <summary>Searches the extra keywords: every word must occur at a word start (the last word may be partially typed).</summary>
    static int KeyScore(string keys, string q, string[] toks)
    {
        if (string.IsNullOrEmpty(keys) || q.Length < 2) return 0;
        foreach (var t in toks) if (WordStart(keys, t) < 0) return 0;
        // stronger if the whole phrase occurs ("task manager")
        return WordStart(keys, q) >= 0 ? 180 : 120;
    }

    /// <summary>Whether the query matches one of the equivalent names as a whole (or as its start, at a word boundary).</summary>
    static bool IsWholeKey(string keys, string q)
    {
        if (q.Length >= 5) return WordStart(keys, q) >= 0; // a partial spelling like "calcula" → "calculator" counts too
        // short query: must be a whole equivalent name ("calc", "cmd"); being the start of "calculator" is not enough
        foreach (var part in keys.Split('|'))
        {
            var p = part.Trim();
            if (p == q) return true;
        }
        return false;
    }

    static int WordStart(string s, string t)
    {
        int i = 0;
        while ((i = s.IndexOf(t, i, StringComparison.Ordinal)) >= 0)
        {
            if (i == 0 || !char.IsLetterOrDigit(s[i - 1])) return i;
            i++;
        }
        return -1;
    }

    /// <summary>Switches to its window if it is open, otherwise launches it.</summary>
    public static bool Open(AppEntry a) => (a.Running && SwitchTo(a)) || Launch(a);

    /// <summary>Launches the app as if opened from the Start menu (with a new window).</summary>
    public static bool Launch(AppEntry a, bool admin = false)
    {
        try
        {
            if (admin && a.ExePath != null)
                Process.Start(new ProcessStartInfo(a.ExePath) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(a.ExePath) });
            else if (a.Target != null)
                Process.Start(new ProcessStartInfo(a.Target) { UseShellExecute = true, Arguments = a.Args ?? "",
                    // pinned game exes etc. expect to start in their own folder
                    WorkingDirectory = a.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(a.Target) : "" });
            else if (a.Id.Contains("://"))
                Process.Start(new ProcessStartInfo(a.Id) { UseShellExecute = true }); // game shortcuts like steam://rungameid/…
            else
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + a.ShellPath + "\"") { UseShellExecute = true });
            return true;
        }
        catch { return false; } // admin prompt declined, etc.
    }

    /// <summary>Brings the app's open window to the front (restores it if minimized).</summary>
    public static bool SwitchTo(AppEntry a)
    {
        var h = a.Window;
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        if (IsIconic(h)) ShowWindow(h, 9 /* SW_RESTORE */);
        return SetForegroundWindow(h);
    }

    // ---------- open windows ----------

    // processes that are always running or host other apps: not matched by name
    static readonly HashSet<string> HostProcs = new(StringComparer.OrdinalIgnoreCase)
    { "explorer", "applicationframehost", "systemsettings", "shellexperiencehost", "searchui", "searchapp", "startmenuexperiencehost", "textinputhost", "dllhost", "rundll32", "mmc", "cmd", "conhost", "windowsterminal", "powershell", "pwsh", "java", "javaw", "python", "pythonw", "node" };

    /// <summary>
    /// The app's open window: by path if the .exe path is known; otherwise (Store/shortcut ids) if the process name equals the
    /// app's full name or its last word ("Google Chrome" ↔ chrome.exe, "Claude" ↔ claude.exe).
    /// </summary>
    static IntPtr FindWindow(AppEntry a, Dictionary<string, IntPtr> running)
    {
        if (a.Target != null) return IntPtr.Zero; // Windows setting / tool
        if (a.ExePath != null) return running.TryGetValue(a.ExePath, out var w) ? w : IntPtr.Zero;
        var f = a.Folded.Trim();
        if (running.TryGetValue("name:" + f.Replace(" ", ""), out var w1) && TitleHas(w1, f)) return w1;
        int sp = f.LastIndexOf(' ');
        if (sp > 0)
        {
            // "Google Chrome" ↔ chrome.exe: the window title must also contain the app name (so we don't switch to the wrong program)
            var last = f[(sp + 1)..];
            if (last.Length >= 4 && running.TryGetValue("name:" + last, out var w2) && TitleHas(w2, last)) return w2;
        }
        // known process name ("Task Manager" ↔ taskmgr.exe)
        if (f.Length == 0) return IntPtr.Zero;
        if (AppExtras.Procs.TryGetValue(f, out var proc) && running.TryGetValue("name:" + proc, out var w3)) return w3;
        return IntPtr.Zero;
    }

    static bool TitleHas(IntPtr h, string folded)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return false;
        var sb = new System.Text.StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        var t = Fold.Str(sb.ToString());
        return t.Contains(folded, StringComparison.Ordinal) || t.Contains(folded.Split(' ')[0], StringComparison.Ordinal);
    }

    static Dictionary<string, IntPtr> _running = new(StringComparer.OrdinalIgnoreCase);
    static DateTime _runningAt;

    /// <summary>Windows shown on the taskbar: exe path → window (cached for 2 seconds).</summary>
    static Dictionary<string, IntPtr> RunningWindows()
    {
        if ((DateTime.Now - _runningAt).TotalSeconds < 2) return _running;
        var map = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<uint, string>();
        uint self = (uint)Environment.ProcessId;
        try
        {
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
                if ((GetWindowLong(h, -20 /* GWL_EXSTYLE */) & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
                if (GetWindowTextLength(h) == 0) return true;
                if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == self) return true;
                if (!names.TryGetValue(pid, out var path)) names[pid] = path = ImagePath(pid);
                if (path != null && !map.ContainsKey(path))
                {
                    map[path] = h;
                    var nm = Path.GetFileNameWithoutExtension(path);
                    if (!HostProcs.Contains(nm)) map.TryAdd("name:" + Fold.Str(nm).Replace(" ", ""), h);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        _running = map; _runningAt = DateTime.Now;
        return map;
    }

    static string ImagePath(uint pid)
    {
        var hp = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int len = sb.Capacity;
            return QueryFullProcessImageName(hp, 0, sb, ref len) ? sb.ToString(0, len) : null;
        }
        finally { CloseHandle(hp); }
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr hp, int flags, System.Text.StringBuilder sb, ref int size);

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);
}
