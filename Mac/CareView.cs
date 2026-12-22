using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Tidy.Care;

namespace Tidy;

public partial class MainWindow
{
    CareView _care;
    public void ShowCare(string section)
    {
        ShowPage(CareHost, "care");
        Status.Text = Loc.T("main.status.care");
        CareHost.Content = _care ??= new CareView(this);
        _care.Show(section ?? _care.Current ?? "Cleaner");
    }
    public void SetStatus(string t) => Status.Text = t;
    public List<Node> DriveRoots => _drives.Where(d => d.Node != null).Select(d => d.Node).ToList();
    public long SizeOf(string path) => FindAnywhere(path)?.Size ?? 0;
}

/// <summary>The Care page: tools on the left, the chosen one on the right.</summary>
public sealed class CareView : UserControl
{
    readonly MainWindow _w; readonly ContentControl _page = new(); readonly Dictionary<string, Control> _views = new(); readonly List<ToggleButton> _nav = new();
    public string Current { get; private set; }

    public CareView(MainWindow w)
    {
        _w = w;
        var nav = new StackPanel { Margin = new Thickness(6) };
        foreach (var (key, name, glyph) in new[] { ("Cleaner", "cleaner", "\uE74D"), ("Startup", "startup", "\uE7E8"), ("Uninstall", "uninstall", "\uE71D"), ("Duplicates", "duplicates", "\uE8C8"), ("Security", "security", "\uEA18"), ("History", "history", "\uE81C") })
        {
            var icon = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Classes = { "mark" }, Child = Ui.Icon(glyph, 17, "AccentHover") };
            var text = Ui.Col(1, Ui.Text(Loc.T($"care.view.{name}.title"), 13.5, weight: FontWeight.SemiBold), Ui.Text(Loc.T($"care.view.{name}.sub"), 12, "TextFaint")); text.VerticalAlignment = VerticalAlignment.Center;
            var b = new ToggleButton { Tag = key, Classes = { "tab", "side" }, Height = 52, Padding = new Thickness(10, 0), HorizontalContentAlignment = HorizontalAlignment.Left, Content = Ui.Row(10, icon, text) };
            b.Click += (_, _) => Show(key); _nav.Add(b); nav.Children.Add(b);
        }
        var g = Ui.Grid("284,12,*", "*", (Ui.Card(nav), 0, 0), (_page, 2, 0)); g.Margin = new Thickness(16, 8, 16, 12); Content = g;
    }

    public void Show(string key)
    {
        Current = key; _w.HomeKey(key != "Xcode"); foreach (var b in _nav) b.IsChecked = (string)b.Tag == (key == "Xcode" ? "Cleaner" : key);
        if (!_views.TryGetValue(key, out var v)) _views[key] = v = key switch { "Startup" => new StartupPage(_w), "Uninstall" => new AppsPage(_w), "Duplicates" => new DuplicatesPage(_w), "Security" => new SecurityPage(), "History" => new HistoryPage(_w), "Xcode" => new XcodePage(_w), _ => new CleanerPage(_w) };
        _page.Content = v;
    }

    internal static Control Head(string title, string intro, Control right = null)
    {
        var g = Ui.Grid("*,Auto", "Auto", (Ui.Col(4, Ui.Text(title, 18, weight: FontWeight.SemiBold), Ui.Text(intro, 13, "TextDim", wrap: true)), 0, 0)); g.Margin = new Thickness(2, 4, 0, 14);
        if (right != null) { right.VerticalAlignment = VerticalAlignment.Center; right.Margin = new Thickness(16, 0, 0, 0); Grid.SetColumn(right, 1); g.Children.Add(right); }
        return g;
    }
    internal static Control Line() => new Border { Height = 1, Background = Ui.Res("Line"), Margin = new Thickness(12, 0) };
    internal static readonly string Home = Environment.GetEnvironmentVariable("TIDY_HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}

sealed class CleanerPage : UserControl
{
    readonly MainWindow _w; readonly StackPanel _list = new(); readonly Button _clean, _again; readonly TextBlock _sum = Ui.Text("", 13, "TextDim");
    readonly List<(CleanGroup g, CheckBox c)> _rows = new(); readonly XcodeLine _xcode; bool _busy;

    public CleanerPage(MainWindow w)
    {
        _w = w;
        _xcode = new XcodeLine(w); _again = Ui.Button("\uE72C", Loc.T("mac.clean.again"), () => { Measure(); _xcode.Look(); }); _clean = Ui.Button("\uE74D", Loc.T("mac.clean.go"), Clean, "accent");
        var foot = Ui.Grid("*,Auto", "Auto", (_sum, 0, 0), (_clean, 1, 0)); foot.Margin = new Thickness(2, 12, 0, 0);
        Content = Ui.Grid("*", "Auto,*,Auto", (CareView.Head(Loc.T("care.view.cleaner.title"), Loc.T("mac.clean.intro"), _again), 0, 0), (Ui.Card(new ScrollViewer { Content = Ui.Col(0, _list, _xcode) }, new Thickness(6)), 0, 1), (foot, 0, 2));
        Measure();
    }

    async void Measure()
    {
        if (_busy) return; _busy = true; Buttons(); _sum.Text = Loc.T("mac.clean.measuring");
        if (_rows.Count == 0)
        {
            var wait = Ui.Empty("\uE74D", Loc.T("mac.clean.measuring"), ""); wait.Margin = new Thickness(0, 80);
            wait.Children.Add(new ProgressBar { Width = 160, IsIndeterminate = true }); _list.Children.Clear(); _list.Children.Add(wait);
        }
        var keep = _rows.ToDictionary(r => r.g.Key, r => r.c.IsChecked == true);
        var groups = await Task.Run(() => { var l = MacCleanerEngine.Build(CareView.Home, MacPrograms.IsRunning, MacPrograms.Installed()); foreach (var g in l) MacCleanerEngine.Measure(g, CancellationToken.None); return l; });
        _rows.Clear(); _list.Children.Clear();
        foreach (var g in groups)
        {
            var c = new CheckBox { IsChecked = g.Files > 0 && (keep.TryGetValue(g.Key, out var k) ? k : g.Recommended), IsEnabled = g.Files > 0, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
            c.IsCheckedChanged += (_, _) => Sum(); _rows.Add((g, c));
            var mid = Ui.Col(3, Ui.Text(g.Name, 14, weight: FontWeight.SemiBold), Ui.Text(g.Explain, 12, "TextDim", wrap: true)); mid.Margin = new Thickness(12, 0);
            if (g.Open.Count > 0) mid.Children.Add(Ui.Text(Loc.P("cleaner.eng.note.blocked", g.Open.Count, string.Join(", ", g.Open)), 12, "Io", wrap: true));
            if (TrashNote(g) is string note) mid.Children.Add(Ui.Text(note, 12, "Io", wrap: true));
            var size = Ui.Col(2, Ui.Text(g.Files > 0 ? Fmt.Size(g.Bytes) : "—", 14, weight: FontWeight.SemiBold), Ui.Text(g.Files > 0 ? Loc.P("cleaner.eng.files", g.Files, Fmt.Count(g.Files)) : Loc.T("mac.clean.nothing"), 12, "TextFaint")); size.VerticalAlignment = VerticalAlignment.Center; foreach (var t in size.Children) t.HorizontalAlignment = HorizontalAlignment.Right;
            var row = Ui.Grid("Auto,Auto,*,Auto", "Auto", (c, 0, 0), (Ui.Icon(g.Glyph, 20, "AccentHover"), 1, 0), (mid, 2, 0), (size, 3, 0)); row.Margin = new Thickness(12, 12); _list.Children.Add(row); _list.Children.Add(CareView.Line());
        }
        _busy = false; Sum();
    }

    /// <summary>Finder empties the Trash of every connected disk at once, so they are named before that happens.</summary>
    static string TrashNote(CleanGroup g)
    {
        var l = new List<string>();
        if (g.Disks.Count > 0) l.Add(Loc.F("mac.clean.trash.disks", string.Join(", ", g.Disks)));
        if (g.Unread.Count > 0) l.Add(Loc.F("mac.clean.trash.unread", string.Join(", ", g.Unread)));
        return l.Count == 0 ? null : string.Join("\n", l);
    }

    void Buttons() { _again.IsEnabled = !_busy; _clean.IsEnabled = !_busy && _rows.Any(r => r.c.IsChecked == true); }
    void Sum() { _sum.Text = Loc.F("mac.clean.sum", Fmt.Size(_rows.Where(r => r.c.IsChecked == true).Sum(r => r.g.Bytes))); Buttons(); }

    async void Clean()
    {
        var pick = _rows.Where(r => r.c.IsChecked == true).Select(r => r.g).ToList(); if (_busy || pick.Count == 0) return;
        string note = null;
        if (pick.FirstOrDefault(g => g.IsTrash) is CleanGroup trash)
        {
            // counted again: a disk may have been connected since, and its Trash goes too
            _busy = true; Buttons();
            try { await Task.Run(() => MacCleanerEngine.Measure(trash, CancellationToken.None)); } finally { _busy = false; Buttons(); }
            if (TrashNote(trash) is string t) note = "\n\n" + t;
        }
        if (!await _w.Ask(Loc.T("mac.clean.confirm.title"), Loc.F("mac.clean.confirm.text", Fmt.Size(pick.Sum(g => g.Bytes))) + note, Loc.T("mac.clean.go"), true, string.Join("\n", pick.Select(g => $"{g.Name} · {Fmt.Size(g.Bytes)}")), noReturn: true)) return;
        _busy = true; Buttons(); _sum.Text = Loc.T("mac.clean.busy");
        long bytes = 0; int files = 0; var deleted = new List<string>(); bool trashFailed = false;
        foreach (var g in pick) { var (b, f, ok) = await MacCleanerEngine.Clean(g, MacPrograms.IsRunning, deleted, CancellationToken.None); bytes += b; files += f; trashFailed |= !ok; }
        if (files > 0) MacCleanerEngine.Record(bytes, files, pick.Select(g => g.Name), deleted);
        _w.NotifyChanged(pick.SelectMany(g => g.Roots).Select(r => r.root));
        _w.SetStatus(Loc.F("cleaner.eng.record.title", Fmt.Size(bytes)));
        _busy = false; Measure();
        if (trashFailed) await _w.Tell(Loc.T("mac.clean.trash"), Loc.T("mac.clean.trash.failed"));
    }
}

sealed class StartupPage : UserControl
{
    readonly MainWindow _w; readonly StackPanel _list = new();
    public StartupPage(MainWindow w)
    {
        _w = w;
        var open = Ui.Button("\uE8E5", Loc.T("mac.start.open"), () => Files.OpenUrl("x-apple.systempreferences:com.apple.LoginItems-Settings.extension"));
        Content = Ui.Grid("*", "Auto,*", (CareView.Head(Loc.T("care.view.startup.title"), Loc.T("mac.start.intro"), open), 0, 0), (Ui.Card(new ScrollViewer { Content = _list }, new Thickness(6)), 0, 1));
        Fill();
    }
    async void Fill()
    {
        if (_list.Children.Count == 0) { var wait = Ui.Empty("\uE7E8", Loc.T("mac.start.reading"), ""); wait.Margin = new Thickness(0, 80); _list.Children.Add(wait); }
        var items = await MacStartupEngine.List(); _list.Children.Clear();
        if (items.Count == 0) { var e = Ui.Empty("\uE7E8", Loc.T("mac.start.none"), Loc.T("mac.start.none.text")); e.Margin = new Thickness(0, 80); _list.Children.Add(e); return; }
        foreach (var i in items)
        {
            var sw = new ToggleSwitch { IsChecked = i.On, OnContent = "", OffContent = "", IsEnabled = i.Mine, MinWidth = 0, Margin = new Thickness(12, 0, -12, 0) }; bool busy = false;
            sw.IsCheckedChanged += async (_, _) => { if (busy) return; busy = true; bool on = sw.IsChecked == true; if (!await MacStartupEngine.Set(i, on)) { sw.IsChecked = !on; _w.SetStatus(Loc.T("mac.start.failed")); } busy = false; };
            var text = Ui.Col(2, Ui.Text(i.Label, 13.5, weight: FontWeight.SemiBold), Ui.Text(i.Program, 12, "TextFaint"));
            if (i.Missing) text.Children.Add(Ui.Text(Loc.T("mac.start.missing"), 12, "Io")); if (i.Unknown) text.Children.Add(Ui.Text(Loc.T("mac.start.unknown"), 12, "TextDim")); if (!i.Mine) text.Children.Add(Ui.Text(Loc.T("mac.start.all"), 12, "TextDim"));
            var row = Ui.Grid("*,Auto", "Auto", (text, 0, 0), (sw, 1, 0)); row.Margin = new Thickness(12, 8); _list.Children.Add(row); _list.Children.Add(CareView.Line());
        }
    }
}

sealed class AppsPage : UserControl
{
    readonly MainWindow _w; readonly StackPanel _list = new(); readonly TextBox _find = new() { PlaceholderText = Loc.T("mac.apps.find"), Classes = { "plain" }, VerticalAlignment = VerticalAlignment.Center }; readonly Border _dock = Ui.Card(null, new Thickness(16, 10));
    List<(AppEntry a, long size)> _apps = new(); bool _removing; int _fill;
    public AppsPage(MainWindow w)
    {
        _w = w; _find.TextChanged += (_, _) => Fill(); _dock.IsVisible = false; _dock.Margin = new Thickness(0, 0, 0, 12);
        var find = Ui.Field(_find, 32, 14); find.Width = 240;
        Content = Ui.Grid("*", "Auto,Auto,*", (CareView.Head(Loc.T("care.view.uninstall.title"), Loc.T("mac.apps.intro"), find), 0, 0), (_dock, 0, 1), (Ui.Card(new ScrollViewer { Content = _list }, new Thickness(6)), 0, 2));
        AttachedToVisualTree += (_, _) => { Load(); ShowDock(); };
    }
    async void Load()
    {
        var l = await Task.Run(() => AppEntry.List(false));
        _apps = l.Where(a => !a.Path.StartsWith(AppContext.BaseDirectory.Split(".app")[0])).Select(a => (a, _w.SizeOf(a.Path))).OrderByDescending(x => x.Item2).ToList(); Fill();
    }
    void Fill()
    {
        _list.Children.Clear(); var q = Fold.Str(_find.Text ?? ""); var icons = new List<(AppEntry a, Image image, GlyphIcon glyph)>();
        foreach (var (a, size) in _apps.Where(x => Fold.Str(x.a.Name).Contains(q)))
        {
            var icon = new Image { Width = 32, Height = 32 }; RenderOptions.SetBitmapInterpolationMode(icon, BitmapInterpolationMode.HighQuality);
            var glyph = Ui.Icon("\uE71D", 20, "AccentHover"); icons.Add((a, icon, glyph));
            var row = Ui.Grid("44,*,100,Auto", "Auto", (new Panel { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Left, Children = { glyph, icon } }, 0, 0), (Ui.Col(1, Ui.Text(a.Name, 13.5, weight: FontWeight.SemiBold), Ui.PathText(a.Path)), 1, 0), (Ui.Text(size > 0 ? Fmt.Size(size) : "", 13), 2, 0), (Ui.Button("\uE74D", Loc.T("mac.apps.remove"), () => Remove(a, size)), 3, 0)); row.Margin = new Thickness(12, 7); _list.Children.Add(row); _list.Children.Add(CareView.Line());
        }
        if (_list.Children.Count == 0) { var e = Ui.Empty("\uE71D", Loc.T("mac.apps.none"), ""); e.Margin = new Thickness(0, 80); _list.Children.Add(e); }
        Icons(icons);
    }
    /// <summary>
    /// The apps' own icons, the top of the list first. The next one is asked for when one has been answered: the queue behind them
    /// is short and shared with the search, and what doesn't fit is thrown out of it.
    /// </summary>
    void Icons(List<(AppEntry a, Image image, GlyphIcon glyph)> rows)
    {
        int fill = ++_fill; var left = new Queue<(AppEntry a, Image image, GlyphIcon glyph)>(rows);
        async void Some()
        {
            while (fill == _fill && left.TryDequeue(out var r))
            {
                var (icon, dropped) = await Thumbs.IconOf(r.a.Path);
                while (dropped && fill == _fill) { await Task.Delay(300); (icon, dropped) = await Thumbs.IconOf(r.a.Path); }   // pushed out by newer pictures: once more
                if (icon != null) { r.image.Source = icon.Image; r.glyph.IsVisible = false; }
            }
        }
        for (int i = 0; i < Thumbs.AtOnce; i++) Some();
    }
    async void Remove(AppEntry a, long size)
    {
        if (_removing) return; _removing = true;   // an app may be asking to save, Finder waiting for a password
        try { await Removing(a); }
        catch (Exception e) { App.LogError(e); await _w.Tell(Loc.F("mac.apps.failed", a.Name), e.Message); }
        finally { _removing = false; }
    }

    async Task Removing(AppEntry a)
    {
        var id = await MacAppsEngine.BundleId(a.Path);
        if (id.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)) { await _w.Tell(a.Name, Loc.T("mac.apps.apple")); return; }
        bool link = Files.IsLink(a.Path);   // the app itself is somewhere else and stays there, and so must its settings and data
        var text = link ? Loc.F("mac.apps.link.text", MacDisks.Visible(MacNative.Target(a.Path))) : Loc.T("mac.apps.confirm.text");
        for (; ; )
        {
            bool open = await MacAppsEngine.IsRunning(a.Path);
            if (!await _w.Ask(Loc.F(open ? "mac.apps.running.title" : "mac.apps.confirm.title", a.Name), open ? Loc.T("mac.apps.running.text") + "\n\n" + text : text, Loc.T(open ? "mac.apps.quit" : "mac.apps.remove"), true, a.Path)) return;
            if (!open && await MacAppsEngine.IsRunning(a.Path)) continue;   // opened while the question was there: ask again
            if (!open) break;
            _w.SetStatus(Loc.F("mac.apps.quit.wait", a.Name));
            var still = await MacAppsEngine.Quit(a.Path); _w.SetStatus("");
            if (still.Count == 0) break;
            await _w.Tell(Loc.F("mac.apps.quit.open.title", a.Name), Loc.T("mac.apps.quit.open.text") + "\n" + string.Join(", ", still.Take(6))); return;
        }
        var version = link ? null : MacAppsEngine.JetBrainsFolder(a.Path);
        if (await Files.TrashApp(a.Path) is string why) { await _w.Tell(Loc.F("mac.apps.failed", a.Name), why); return; }
        var dock = await MacDock.Remove(a.Path, id); var hand = dock == DockResult.ByHand ? "\n\n" + Loc.T("mac.apps.dock.hand") : "";
        var removed = Loc.F(link ? "mac.apps.link.removed" : "mac.apps.removed", a.Name);
        ChangeLog.Record(new ChangeEntry { Module = MacAppsEngine.Module, Title = removed, Detail = Loc.T("dup.eng.undo") + "\n" + a.Path + (dock == DockResult.Removed ? "\n" + Loc.T("mac.apps.dock.done") : "") });
        _w.NotifyChanged(new[] { a.Path }); _w.SetStatus(removed); Load();
        if (link) { if (hand != "") await _w.Tell(removed, hand.Trim()); return; }
        // another copy of the app (an older version, one in ~/Applications) uses the same settings and data, so those aren't offered then
        var (copy, known) = await MacAppsEngine.OtherCopy(id, a.Path); bool shared = copy != null || !known;
        var kept = copy != null ? Loc.F("mac.apps.left.shared", copy) : !known ? Loc.T("mac.apps.left.unknown") : "";
        // leftovers: a second, separate question with the exact list
        var agents = await MacStartupEngine.PointingInto(a.Path); var found = shared ? new() : MacAppsEngine.Leftovers(CareView.Home, id, a.Name); var maybe = found.Where(x => !x.sure).Select(x => x.path).ToList();
        var items = agents.Select(i => new PickItem(i.Path, i.Program?.StartsWith('/') == true && MacAppsEngine.Inside(i.Program, a.Path))).Select(i => i with { Note = Loc.T(i.On ? "mac.apps.left.agent" : "mac.apps.left.agent.own") }).ToList();
        items.AddRange(found.Where(x => x.sure && !agents.Any(i => i.Path == x.path)).Select(x => new PickItem(x.path, true)));
        if (!shared) items.AddRange((await Task.Run(() => MacAppsEngine.JetBrainsLeftovers(CareView.Home, version))).Select(x => new PickItem(x.path, false, Loc.T("mac.apps.left." + x.kind))));
        if (items.Count == 0) { if (kept + hand != "") await _w.Tell(removed, (kept + hand).Trim()); return; }
        var pick = await _w.AskPick(Loc.T("mac.apps.left.title"), (shared ? kept : Loc.F("mac.apps.left.text", a.Name)) + "\n\n" + Loc.T("mac.apps.left.pick") + (maybe.Count > 0 ? "\n\n" + Loc.T("mac.apps.left.maybe") + "\n" + string.Join("\n", maybe) : "") + hand, Loc.T("main.delete.ok"), Loc.T("mac.apps.left.keep"), items);
        if (pick.Count == 0) return;
        var gone = await Task.Run(() => pick.Where(p => Files.Delete(p, true) == null).ToList());
        foreach (var i in agents.Where(i => gone.Contains(i.Path))) await MacStartupEngine.Unload(i);
        if (gone.Count > 0) { ChangeLog.Record(new ChangeEntry { Module = MacAppsEngine.Module, Title = Loc.F("mac.apps.leftremoved", a.Name), Detail = Loc.T("dup.eng.undo") + "\n" + string.Join("\n", gone) }); _w.NotifyChanged(gone); }
    }

    /// <summary>Icons of apps that were removed earlier, in one line above the list.</summary>
    async void ShowDock()
    {
        List<DockIcon> gone; try { gone = await MacDock.Gone(); } catch (Exception e) { App.LogError(e); return; }
        if (!(_dock.IsVisible = gone.Count > 0)) return;
        var names = string.Join(", ", gone.Select(i => i.Name).Distinct()); Button go = null;
        go = Ui.Button(null, Loc.T("mac.apps.dock.go"), async () =>
        {
            go.IsEnabled = false; var r = await MacDock.RemoveGone(gone);
            if (r == DockResult.Removed) { ChangeLog.Record(new ChangeEntry { Module = MacAppsEngine.Module, Title = Loc.F("mac.apps.dock.cleaned", names), Detail = string.Join("\n", gone.Select(i => i.Path)) }); _w.SetStatus(Loc.F("mac.apps.dock.cleaned", names)); }
            else if (r == DockResult.ByHand) await _w.Tell(Loc.T("mac.apps.dock.go"), Loc.T("mac.apps.dock.failed"));
            go.IsEnabled = true; ShowDock();
        }, tip: Loc.T("mac.apps.dock.go.tip"));
        var text = Ui.Text(Loc.F("mac.apps.dock.gone", names), 13, wrap: true); text.Margin = new Thickness(0, 0, 16, 0);
        _dock.Child = Ui.Grid("*,Auto", "Auto", (text, 0, 0), (go, 1, 0));
    }
}

sealed class SecurityPage : UserControl
{
    readonly StackPanel _list = new();
    public SecurityPage()
    {
        Content = Ui.Grid("*", "Auto,*", (CareView.Head(Loc.T("care.view.security.title"), Loc.T("mac.sec.intro"), Ui.Button("\uE72C", Loc.T("mac.clean.again"), Fill)), 0, 0), (Ui.Card(new ScrollViewer { Content = _list }, new Thickness(6)), 0, 1)); Fill();
    }
    /// <summary>
    /// "State = 1" is on, and so is 2 (every incoming connection is blocked), whose text doesn't say "enabled". The words only count
    /// if there is no number. Null: can't tell.
    /// </summary>
    internal static bool? FirewallOn(string output)
    {
        var m = System.Text.RegularExpressions.Regex.Match(output, @"State\s*=\s*(\d+)");
        if (m.Success) return m.Groups[1].Value switch { "1" or "2" => true, "0" => false, _ => null };
        return output.Contains("enabled", StringComparison.OrdinalIgnoreCase) ? true : output.Contains("disabled", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null;
    }

    async void Fill()
    {
        const string S = "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension";
        var checks = new (string key, string exe, string[] args, string good, string settings)[]
        {
            ("filevault", "/usr/bin/fdesetup", new[] { "status" }, "FileVault is On", S + "?FileVault"),
            ("firewall", "/usr/libexec/ApplicationFirewall/socketfilterfw", new[] { "--getglobalstate" }, "enabled", "x-apple.systempreferences:com.apple.Network-Settings.extension?Firewall"),
            ("gatekeeper", "/usr/sbin/spctl", new[] { "--status" }, "assessments enabled", S),
            ("sip", "/usr/bin/csrutil", new[] { "status" }, "status: enabled", null),
        };
        var res = await Task.WhenAll(checks.Select(c => Files.Tool(c.exe, 10_000, c.args))); _list.Children.Clear();
        for (int i = 0; i < checks.Length; i++)
        {
            var c = checks[i]; var text = res[i].output;
            bool? on = c.key == "firewall" ? FirewallOn(text) : text.Trim().Length == 0 ? (bool?)null : text.Contains(c.good, StringComparison.OrdinalIgnoreCase);
            bool known = on != null, ok = on == true; string color = !known ? "TextDim" : ok ? "Music" : "Io";
            var row = Ui.Grid("44,*,Auto,Auto", "Auto", (Ui.Icon(!known ? "\uE897" : ok ? "\uEA18" : "\uE7BA", 24, color), 0, 0), (Ui.Col(3, Ui.Text(Loc.T($"mac.sec.{c.key}"), 14, weight: FontWeight.SemiBold), Ui.Text(Loc.T($"mac.sec.{c.key}.text"), 12, "TextDim", wrap: true)), 1, 0), (Ui.Text(Loc.T(!known ? "mac.sec.unknown" : ok ? "mac.sec.on" : "mac.sec.off"), 13, color, FontWeight.SemiBold, new Thickness(12, 0)), 2, 0));
            if (c.settings != null && !ok) { var b = Ui.Button(null, Loc.T("mac.sec.open"), () => Files.OpenUrl(c.settings)); Grid.SetColumn(b, 3); row.Children.Add(b); }
            row.Margin = new Thickness(12, 12); _list.Children.Add(row); _list.Children.Add(CareView.Line());
        }
    }
}

sealed class HistoryPage : UserControl
{
    readonly MainWindow _w; readonly StackPanel _list = new();
    public HistoryPage(MainWindow w)
    {
        _w = w; Content = Ui.Grid("*", "Auto,*", (CareView.Head(Loc.T("care.history.title"), Loc.T("care.history.intro")), 0, 0), (Ui.Card(new ScrollViewer { Content = _list }, new Thickness(6)), 0, 1)); ChangeLog.Changed += Fill; Fill();
    }
    void Fill()
    {
        _list.Children.Clear(); var all = ChangeLog.All;
        if (all.Count == 0) { var e = Ui.Empty("\uE81C", Loc.T("care.history.empty"), ""); e.Margin = new Thickness(0, 80); _list.Children.Add(e); }
        foreach (var e in all.Take(300))
        {
            string mod = e.Module switch { "Duplicates" => Loc.T("dup.eng.module"), "Cleanup" or "Startup" or "Programs" => Loc.T("care.history.module." + e.Module.ToLowerInvariant()), _ => e.Module };
            var what = Ui.Col(2, Ui.Text(e.Undone ? Loc.F("care.history.undone", e.Title) : e.Title, 13, e.Undone ? "TextFaint" : "Text", wrap: true));
            if (!string.IsNullOrEmpty(e.Detail)) { var d = Ui.Text(e.Detail, 12, "TextFaint", wrap: true); d.MaxLines = 3; what.Children.Add(d); }
            var row = Ui.Grid("130,*,Auto", "Auto", (Ui.Col(2, Ui.Text(e.Time.ToString(Loc.T("fmt.datetime"), Fmt.Culture), 12, "TextDim"), Ui.Text(mod, 12, "TextFaint")), 0, 0), (what, 1, 0));
            if (ChangeLog.CanUndo(e)) { var b = Ui.Button(null, Loc.T("care.history.undo"), async () => { var (ok, msg) = await Task.Run(() => ChangeLog.Undo(e)); _w.SetStatus(ok ? Loc.F("care.history.status.undone", e.Title) : Loc.F("care.history.status.failed", msg)); }); Grid.SetColumn(b, 2); row.Children.Add(b); }
            row.Margin = new Thickness(12, 8); _list.Children.Add(row); _list.Children.Add(CareView.Line());
        }
    }
}

sealed class DuplicatesPage : UserControl
{
    readonly MainWindow _w; readonly DupOptions _opt = new(); DupResult _res; List<DupGroup> _shown = new(); CancellationTokenSource _cts; DupProgress _prog; bool _busy;
    readonly ListBox _list; readonly ContentControl _state = new(); readonly Button _find, _suggest, _clear, _delete, _cancel; readonly TextBlock _sum = Ui.Text("", 14, weight: FontWeight.SemiBold), _sel = Ui.Text("", 13, "TextDim");
    readonly ProgressBar _bar = new() { Maximum = 1, Width = 220, IsVisible = false, VerticalAlignment = VerticalAlignment.Center }; readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) }; readonly Control _head;

    public DuplicatesPage(MainWindow w)
    {
        _w = w;
        if (Environment.GetEnvironmentVariable("TIDY_DEMO") is { Length: > 0 } demo) { _opt.ScanRoots = new[] { demo }; _opt.ExcludedDirs = Array.Empty<string>(); _opt.HomeDirs = new[] { CareView.Home }; }   // the demo folder lies in a temp folder
        _find = Ui.Button("\uE721", Loc.T("dup.find"), () => _ = Find(), "accent"); _suggest = Ui.Button("\uE73E", Loc.T("dup.suggest"), Suggest, tip: Loc.T("dup.suggest.tip")); _clear = Ui.Button(null, Loc.T("dup.clear"), () => { DuplicatesEngine.ClearSelection(_shown); Rows(); }, "ghost");
        _delete = Ui.Button("\uE74D", Loc.T("dup.delete"), Delete, "danger"); _cancel = Ui.Button(null, Loc.T("dup.cancel"), () => _cts?.Cancel()); _cancel.IsVisible = false;
        static TextBlock Label(string key) => Ui.Text(Loc.T(key), 12, "TextFaint", margin: new Thickness(0, 0, 10, 0));
        var sizes = new[] { ("100 KB", 100L << 10), ("1 MB", 1L << 20), ("10 MB", 10L << 20), ("100 MB", 100L << 20) }.Select(x => Ui.Chip(null, x.Item1, x.Item2)).ToArray(); Func<object> size = null; size = Ui.OneOf(sizes, _opt.MinSize, () => { _opt.MinSize = (long)size(); Filter(); });
        var kinds = Ui.Row(0, Label("dup.kinds"));
        foreach (var k in DuplicatesEngine.MainKinds) { var c = Ui.Chip(Kinds.Glyph(k), Loc.T("dup.kinds." + k.ToString().ToLowerInvariant())); c.IsChecked = true; c.Click += (_, _) => { if (c.IsChecked == true) _opt.Kinds.Add(k); else _opt.Kinds.Remove(k); Filter(); }; kinds.Children.Add(c); }
        var bar = Ui.Groups(_find, Ui.Row(0, sizes.Prepend<Control>(Label("dup.minsize")).ToArray()), kinds); bar.Margin = new Thickness(0, 0, 0, 12);
        _list = new ListBox { IsVisible = false, ItemTemplate = new FuncDataTemplate<object>((o, _) => o is DupGroup g ? GroupRow(g) : o is DupFile f ? FileRow(f) : new Panel()) };
        _head = Ui.Grid("*,Auto", "52", (_sum, 0, 0), (Ui.Row(8, _suggest, _clear), 1, 0)); _head.Margin = new Thickness(18, 0, 12, 0); _head.IsVisible = false;
        var foot = Ui.Grid("*,Auto", "Auto", (Ui.Row(12, _bar, _cancel, _sel), 0, 0), (_delete, 1, 0)); foot.Margin = new Thickness(2, 12, 0, 0);
        Content = Ui.Grid("*", "Auto,Auto,*,Auto", (CareView.Head(Loc.T("dup.title"), Loc.T("dup.intro")), 0, 0), (bar, 0, 1), (Ui.Card(Ui.Grid("*", "Auto,*", (_head, 0, 0), (_list, 0, 1), (_state, 0, 1))), 0, 2), (foot, 0, 3));
        _timer.Tick += (_, _) => { if (_prog == null) return; _bar.Value = _prog.Fraction; _sel.Text = Loc.T(_prog.Stage switch { DupProgress.Collect => "dup.stage.collect", DupProgress.Quick => "dup.stage.quick", DupProgress.Full => "dup.stage.full", DupProgress.Verify => "dup.verify.start", _ => "dup.stage.done" }); };
        State("dup.ready.title", Loc.T("dup.ready.text")); Buttons();
    }

    void State(string title, string text) { _state.Content = Ui.Empty("\uE8C8", Loc.T(title), text); _state.IsVisible = true; _list.IsVisible = false; _head.IsVisible = false; }
    void Busy(bool on) { _busy = on; _bar.IsVisible = _cancel.IsVisible = on; if (on) _timer.Start(); else _timer.Stop(); Buttons(); }
    void Buttons()
    {
        var c = _shown.SelectMany(g => g.Files).Where(f => f.Checked).ToList(); _find.IsEnabled = !_busy; _delete.IsEnabled = !_busy && c.Count > 0; _suggest.IsEnabled = _clear.IsEnabled = !_busy;
        if (!_busy) _sel.Text = _res == null ? Loc.T("dup.sel.before") : c.Count == 0 ? Loc.T("dup.sel.none") : Loc.P("dup.sel.some", c.Count, Fmt.Count(c.Count), Fmt.Size(c.Sum(f => f.Size)));
    }

    public async Task Find()
    {
        if (_busy) return; var roots = _w.DriveRoots; if (roots.Count == 0) { State("dup.notready.title", Loc.T("dup.notready.text")); return; }
        _cts = new(); _prog = new(); State("dup.searching", ""); Busy(true); _shown = new();
        try { _res = await DuplicatesEngine.FindAsync(roots, _opt.Clone(), _prog, _cts.Token); Busy(false); Filter(); }
        catch (OperationCanceledException) { _res = null; Busy(false); State("dup.stopped.title", Loc.T("dup.stopped.text")); }
        catch (Exception e) { App.LogError(e); _res = null; Busy(false); State("dup.failed.title", Loc.F("dup.failed.text", e.Message)); }
    }

    void Filter()
    {
        if (_res == null) return;
        if (!_res.Options.Covers(_opt)) _w.SetStatus(Loc.T("dup.widened"));
        _shown = _res.Groups.Where(g => g.Files.Count > 1 && g.Size >= _opt.MinSize && _opt.Accepts(g.Kind)).ToList(); foreach (var g in _res.Groups.Except(_shown)) foreach (var f in g.Files) f.Checked = false; Rows();
    }

    void Rows()
    {
        Buttons();
        if (_shown.Count == 0) { State("dup.empty.none.title", Loc.F("dup.empty.none.text", Fmt.Size(_opt.MinSize))); return; }
        _state.IsVisible = false; _list.IsVisible = _head.IsVisible = true; _sum.Text = Loc.P("dup.sum.main", _shown.Count, Fmt.Count(_shown.Count), Fmt.Size(_shown.Sum(g => g.Wasted)));
        var off = _list.Scroll?.Offset ?? default; _list.ItemsSource = _shown.Take(400).SelectMany(g => new object[] { g }.Concat(g.Files)).ToList(); Dispatcher.UIThread.Post(() => { if (_list.Scroll != null) _list.Scroll.Offset = off; }, DispatcherPriority.Loaded);
    }

    static Control GroupRow(DupGroup g)
    {
        var name = Ui.Row(10, Ui.Icon(Kinds.Glyph(g.Kind), 16, "AccentHover"), Ui.Text(g.Title, 13.5, weight: FontWeight.SemiBold));
        if (g.Special) name.Children.Add(Ui.Tip(new Border { Background = Ui.Res("Bg3"), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2), Child = Ui.Text(Loc.T(g.Sequence ? "dup.seq" : "dup.placed"), 11, "TextDim") }, Loc.T(g.Sequence ? "dup.seq.tip" : "dup.placed.tip")));
        var r = Ui.Grid("*,Auto", "Auto", (name, 0, 0), (Ui.Text(Loc.P("dup.group.sub", g.Files.Count, g.Files.Count, Fmt.Size(g.Size), Loc.T("dup.group.wasted") + " " + Fmt.Size(g.Wasted)), 12, "TextDim"), 1, 0)); r.Margin = new Thickness(10, 14, 10, 4); return r;
    }

    Control FileRow(DupFile f)
    {
        var c = new CheckBox { IsChecked = f.Checked, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center }; Ui.Tip(c, Loc.T("dup.file.check.tip")); var tag = Ui.Text("", 12, "TextFaint", margin: new Thickness(10, 0));
        void Paint() { tag.Text = Loc.T(f.Checked ? "dup.file.tag.delete" : "dup.file.tag.keep"); tag.Foreground = Ui.Res(f.Checked ? "Danger" : "Music"); } Paint(); bool busy = false;
        c.IsCheckedChanged += (_, _) => { if (busy) return; var why = DuplicatesEngine.SetChecked(f, c.IsChecked == true); if (why != null) { busy = true; c.IsChecked = false; busy = false; _w.SetStatus(why); } Paint(); Buttons(); };
        var show = Ui.Button("\uEC50", null, () => Files.Reveal(f.Path), "icon", Loc.T("dup.file.show.tip")); show.Height = show.Width = 28;
        var r = Ui.Grid("Auto,*,Auto,Auto", "34", (c, 0, 0), (Ui.PathText(f.Path, 13, "TextDim"), 1, 0), (tag, 2, 0), (show, 3, 0)); r.Margin = new Thickness(34, 0, 10, 0); return r;
    }

    public void Suggest() { int n = DuplicatesEngine.ApplySuggestion(_shown, _opt); Rows(); _w.SetStatus(Loc.P("dup.suggest.status", n, Fmt.Count(n)) + " " + Loc.T("dup.suggest.status.review")); }

    async void Delete()
    {
        var c = _shown.SelectMany(g => g.Files).Where(f => f.Checked).ToList(); if (_busy || c.Count == 0) return;
        bool cloud = await Task.Run(() => c.Any(f => Protected.IsCloud(f.Path)));
        if (!await _w.Ask(Loc.T("dup.confirm.title"), Loc.P("dup.confirm.text", c.Count, Fmt.Count(c.Count), Fmt.Size(c.Sum(f => f.Size))) + (cloud ? "\n\n" + Loc.T("mac.delete.cloud") : ""), Loc.T("dup.confirm.button"), true, string.Join("\n", c.Take(60).Select(f => f.Path)) + (c.Count > 60 ? "\n…" : ""))) return;
        _cts = new(); _prog = new(); Busy(true);
        try
        {
            // every file and the copy that stays are read and compared again right before the move (shared engine)
            var r = await DuplicatesEngine.DeleteCheckedAsync(_shown, _opt, paths => paths.Where(p => Files.Delete(p, true) == null).ToList(), _prog, _cts.Token);
            Busy(false); _w.NotifyChanged(r.Deleted); Filter(); _w.SetStatus(r.Deleted.Count == 0 ? Loc.T("dup.result.none") : Loc.P("dup.result.moved", r.Deleted.Count, Fmt.Count(r.Deleted.Count), Fmt.Size(r.Bytes)));
            var left = r.Refused.Select(x => x.path + "\n   " + x.reason).Concat(r.Failed.Select(x => x + "\n   " + Loc.T("dup.result.failedreason"))).ToList(); if (left.Count > 0) await _w.Ask(Loc.T("dup.result.partial.title"), Loc.P("dup.result.untouched", left.Count, left.Count), Loc.T("dialog.ok"), detail: string.Join("\n", left.Take(40)), cancel: null);
        }
        catch (OperationCanceledException) { Busy(false); _w.SetStatus(Loc.T("dup.status.cancelled")); }
        catch (Exception e) { App.LogError(e); Busy(false); await _w.Tell(Loc.T("dup.error.title"), Loc.F("dup.error.text", e.Message)); }
    }
}
