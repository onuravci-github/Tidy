using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Tidy;

/// <summary>Settings and help, shown as a card over the window.</summary>
public partial class MainWindow
{
    public void ReallyClose() { _reallyExit = true; Close(); }

    Control _settingsLayer;
    static Control Section(string t) { var s = Ui.Text(Loc.Upper(t), 12, "TextFaint", FontWeight.SemiBold, new Thickness(0, 18, 0, 10)); s.Tag = "section"; return s; }

    /// <summary>A card with a title that stays, a line below it, the part that scrolls and the button.</summary>
    static Control Sheet(Control title, Control content, Button ok)
    {
        title.Margin = new Thickness(0, 0, 0, 12); ok.HorizontalAlignment = HorizontalAlignment.Right; ok.Margin = new Thickness(0, 18, 0, 0); content.Margin = new Thickness(0, 0, 16, 0);
        return Ui.Grid("*", "Auto,Auto,*,Auto", (title, 0, 0), (new Border { Height = 1, Background = Ui.Res("Line") }, 0, 1), (new ScrollViewer { Content = content }, 0, 2), (ok, 0, 3));
    }

    /// <summary>Scrolls so that this heading is the first line, or, near the end of the list, the last heading that can be.</summary>
    static void ScrollTo(Control heading)
    {
        if (heading?.Parent is not StackPanel { Parent: ScrollViewer v } p) return;
        double Top(Control c) => (c.TranslatePoint(default, p)?.Y ?? 0) - 12; double end = Math.Max(0, v.Extent.Height - v.Viewport.Height), to = Top(heading);
        if (to > end) to = p.Children.Where(c => c.Tag as string == "section").Select(Top).Where(y => y <= end).DefaultIfEmpty().Max();
        v.Offset = new Vector(0, Math.Max(0, to));
    }

    static Control Toggle(string title, string desc, bool value, Func<bool, bool> set)
    {
        var sw = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "", MinWidth = 0, Margin = new Thickness(0, 0, -12, 0), VerticalAlignment = VerticalAlignment.Center };   // the theme keeps 12 free for the words
        bool busy = false;
        sw.IsCheckedChanged += (_, _) => { if (busy) return; busy = true; bool on = sw.IsChecked == true; if (!set(on)) sw.IsChecked = !on; busy = false; };
        var g = Ui.Grid("*,Auto", "Auto", (Ui.Col(3, Ui.Text(title, 13.5), Ui.Text(desc, 12, "TextDim", wrap: true)), 0, 0), (sw, 1, 0)); g.ColumnSpacing = 16; g.Margin = new Thickness(0, 0, 0, 12); return g;
    }

    static Control Choices((string key, string label)[] items, string current, Action<string> pick)
    {
        var chips = items.Select(i => { var c = Ui.Chip(null, i.label, i.key); c.Margin = new Thickness(0, 0, 8, 8); return c; }).ToArray();
        Func<object> cur = null; cur = Ui.OneOf(chips, current, () => pick((string)cur()));
        var w = new WrapPanel(); w.Children.AddRange(chips); return w;
    }

    public void ShowSettings() => ShowSettings(false);

    /// <param name="atShortcut">Scrolls to the quick search shortcut.</param>
    public void ShowSettings(bool atShortcut)
    {
        void ToShortcut() => Dispatcher.UIThread.Post(() => ScrollTo(_quickKeySection), DispatcherPriority.Loaded);
        if (_settingsLayer != null) { if (atShortcut) ToShortcut(); return; }
        void Close_() { StopRecording(); _showQuickKey = null; _quickKeySection = null; Root.Children.Remove(_settingsLayer); _settingsLayer = null; }
        var b = new StackPanel();
        string Native(string l) => Loc.All(l).TryGetValue("settings.language.native", out var n) ? n : l;
        b.Children.Add(Section(Loc.T("settings.language.section")));
        b.Children.Add(Choices(new[] { ("en", Native("en")), ("tr", Native("tr")) }, Loc.Lang, async l =>
        {
            _settings.Language = l; _settings.Save();
            if (l != Loc.Lang) { Close_(); await Tell(Loc.T("settings.language.restart.title"), Loc.T("mac.language.restart")); }
        }));
        b.Children.Add(Section(Loc.T("settings.startup.section")));
        b.Children.Add(Toggle(Loc.T("settings.startup.title"), Loc.T("settings.startup.desc"), LoginItem.On, on =>
        {
            if (LoginItem.Set(on)) return true;
            _ = Tell(Loc.T("settings.startup.title"), Loc.T(on && !LoginItem.Installed ? "mac.start.moveapp" : "mac.start.failed"));
            return false;
        }));
        b.Children.Add(Toggle(Loc.T("settings.tray.title"), Loc.T("settings.tray.desc"), _settings.Tray, on => { _settings.Tray = on; _settings.Save(); return true; }));

        b.Children.Add(Section(Loc.T("mac.access.section")));
        bool full = MacDisks.FullAccess;
        b.Children.Add(Ui.Grid("*,Auto", "Auto", (Ui.Text(Loc.T(full ? "mac.access.on" : "mac.access.off"), 12, full ? "Music" : "Io", wrap: true), 0, 0), (Ui.Button("\uE8E5", Loc.T("mac.access.open"), () => Files.OpenUrl(MacDisks.FullAccessSettings)), 1, 0)));

        b.Children.Add(Section(Loc.T("settings.updates.section")));
        b.Children.Add(Toggle(Loc.T("settings.updates.auto.title"), Loc.T("settings.updates.auto.desc"), _settings.CheckForUpdatesAutomatically, on => { _settings.CheckForUpdatesAutomatically = on; _settings.Save(); return true; }));
        var ver = Ui.Text(Loc.F("settings.updates.version", AppPaths.Name, MacUpdate.Version) + (MacUpdate.CanUpdate ? "" : "  ·  " + Loc.T("mac.update.notinstalled")), 12, "TextDim");
        var check = Ui.Button(null, Loc.T("settings.updates.check"), () => _ = MacUpdate.Check(_settings, true, t => ver.Text = t)); check.IsVisible = MacUpdate.CanUpdate;
        b.Children.Add(Ui.Grid("*,Auto", "Auto", (ver, 0, 0), (check, 1, 0)));

        b.Children.Add(_quickKeySection = Section(Loc.T("settings.hotkey.section")));
        b.Children.Add(QuickKeySettings());

        b.Children.Add(Section(Loc.T("settings.memory.section")));
        b.Children.Add(Ui.Text(Loc.T("settings.memory.desc"), 12, "TextDim", margin: new Thickness(0, 0, 0, 8), wrap: true));
        b.Children.Add(Choices(new[] { ("0", Loc.T("settings.toggle.off")), ("10", "10 KB"), ("25", "25 KB"), ("50", "50 KB") }, _settings.SmallFileKB.ToString(), async v =>
        {
            _settings.SmallFileKB = int.Parse(v); _settings.Save(); Scanner.SmallLimit = _settings.SmallFileKB * 1024; Status.Text = Loc.T("tray.memory.rescan");
            foreach (var d in _drives.Where(d => d.Node != null).ToList()) await ScanDrive(d);
        }));

        b.Children.Add(Section(Loc.T("settings.creaps.section")));
        b.Children.Add(Ui.Text(Loc.T("settings.creaps.desc"), 12, "TextDim", margin: new Thickness(0, 0, 0, 10), wrap: true));
        b.Children.Add(Ui.Row(8, Ui.Button("\uE715", Loc.T("creaps.feedback"), SendFeedback, tip: Loc.F("creaps.feedback.tip", FeedbackAddress))));

        var foot = Ui.Button(null, Loc.T("settings.ok"), Close_, "accent"); foot.MinWidth = 110;
        _settingsLayer = Overlay(Sheet(Ui.Text(Loc.T("settings.title"), 19, weight: FontWeight.SemiBold), b, foot), 660, Close_);
        if (atShortcut) ToShortcut();
    }

    const string FeedbackAddress = "creapsgame@gmail.com";
    void SendFeedback()
    {
        var subject = Loc.F("mac.feedback.subject", MacUpdate.Version);
        var body = Loc.F("mac.feedback.body", MacUpdate.Version, Environment.OSVersion.Version, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
        Files.OpenUrl("mailto:" + FeedbackAddress + "?subject=" + Uri.EscapeDataString(subject) + "&body=" + Uri.EscapeDataString(body));
    }

    void ShowHelp()
    {
        Control layer = null; void Close_() => Root.Children.Remove(layer);
        var b = new StackPanel();
        void Table(params (string a, string t)[] rows)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("240,*") };
            foreach (var (a, t) in rows)
            {
                int r = g.RowDefinitions.Count; g.RowDefinitions.Add(new RowDefinition(26, GridUnitType.Pixel));
                var x = Ui.Text(a, weight: FontWeight.SemiBold); var y = Ui.Text(t, color: "TextDim"); Grid.SetRow(x, r); Grid.SetRow(y, r); Grid.SetColumn(y, 1); g.Children.Add(x); g.Children.Add(y);
            }
            b.Children.Add(g);
        }
        foreach (var k in new[] { "map", "search", "care", "tray" })
        {
            b.Children.Add(Section(Loc.T($"ui.help.{k}.title"))); b.Children.Add(Ui.Text(Loc.T($"ui.help.{k}.body"), 13, "TextDim", wrap: true));
            if (k != "search") continue;   // its text speaks of the examples below it
            b.Children.Add(new Border { Height = 8 }); Table(Enumerable.Range(1, 7).Select(i => (Loc.T($"main.help.syntax{i}.q"), Loc.T($"main.help.syntax{i}.d"))).ToArray());
        }
        b.Children.Add(Section(Loc.T("ui.help.keys.title")));
        Table(
            ("⌘F", Loc.T("main.help.key.find")), ("Return", Loc.T("main.help.key.open")), ("⌘Return / ⌘E", Loc.T("main.help.key.explorer")), ("Space", Loc.T("mac.menu.quicklook")), ("⌘C", Loc.T("main.help.key.copy")),
            ("⌘⌫", Loc.T("main.help.key.recycle")), ("⌥⌘⌫", Loc.T("main.help.key.deleteperm")), ("⇧⌘M", Loc.T("main.help.key.move")), ("⌘R", Loc.T("main.help.key.refresh")), ("⌘↑", Loc.T("main.help.key.up")), ("⌘←", Loc.T("mac.help.key.back")),
            ("⌘1 / 2 / 3", Loc.T("main.help.key.tabs")), (App.QuickLabel ?? Loc.T("quick.key.off"), Loc.T("main.help.key.quick")), ("⌘,", Loc.T("settings.title")));
        var ok = Ui.Button(null, Loc.T("ui.help.ok"), Close_, "accent"); ok.MinWidth = 120;
        layer = Overlay(Sheet(Ui.Col(4, Ui.Text(Loc.T("ui.help.title"), 18, weight: FontWeight.SemiBold), Ui.Text(Loc.T("ui.help.sub"), 13, "TextDim")), b, ok), 780, Close_, Close_);
    }
}
