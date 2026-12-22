using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tidy;

/// <summary>Settings and help, shown as a card over the window.</summary>
public partial class MainWindow
{
    public void ReallyClose() { _reallyExit = true; Close(); }

    Control _settingsLayer;
    static Control Section(string t) => Ui.Text(Loc.Upper(t), 11.5, "TextFaint", FontWeight.SemiBold, new Thickness(0, 18, 0, 10));

    static Control Toggle(string title, string desc, bool value, Func<bool, bool> set)
    {
        var sw = new ToggleSwitch { IsChecked = value, OnContent = Loc.T("settings.toggle.on"), OffContent = Loc.T("settings.toggle.off"), VerticalAlignment = VerticalAlignment.Center };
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

    public void ShowSettings()
    {
        if (_settingsLayer != null) return;
        void Close_() { Root.Children.Remove(_settingsLayer); _settingsLayer = null; }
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

        b.Children.Add(Section(Loc.T("settings.hotkey.section")));
        var note = Ui.Text("", 12, "TextDim", wrap: true);
        void Note()
        {
            bool off = string.IsNullOrEmpty(_settings.QuickKey);
            note.Text = off ? Loc.T("settings.hotkey.off") : App.QuickLabel != null ? Loc.F("settings.hotkey.active", App.QuickLabel) : Loc.T("settings.hotkey.taken");
            note.Foreground = Ui.Res(!off && App.QuickLabel == null ? "Io" : "TextDim");
        }
        b.Children.Add(Choices(App.QuickKeys.Select(k => (k.key, k.key == "" ? Loc.T("quick.key.off") : k.label)).ToArray(), _settings.QuickKey ?? "", k => { _settings.QuickKey = k; _settings.Save(); App.RegisterQuick(); UpdateLaunch(); Note(); }));
        Note(); b.Children.Add(note);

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

        var quit = Ui.Button("\uE7E8", Loc.T("settings.quit"), App.Quit, "ghost", glyphColor: "Danger"); quit.HorizontalAlignment = HorizontalAlignment.Left;
        var ok = Ui.Button(null, Loc.T("settings.ok"), Close_, "accent"); ok.MinWidth = 110; ok.HorizontalAlignment = HorizontalAlignment.Right;
        var foot = new Panel { Children = { quit, ok }, Margin = new Thickness(0, 18, 0, 0) };
        b.Margin = new Thickness(0, 0, 16, 0);
        _settingsLayer = Overlay(Ui.Grid("*", "Auto,*,Auto", (Ui.Text(Loc.T("settings.title"), 19, weight: FontWeight.SemiBold), 0, 0), (new ScrollViewer { Content = b }, 0, 1), (foot, 0, 2)), 660, Close_);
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
        var b = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        foreach (var k in new[] { "map", "search", "care", "tray" }) { b.Children.Add(Section(Loc.T($"ui.help.{k}.title"))); b.Children.Add(Ui.Text(Loc.T($"ui.help.{k}.body"), 13, "TextDim", wrap: true)); }
        void Table((string a, string t)[] rows, int first)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions($"{first},*") };
            foreach (var (a, t) in rows)
            {
                int r = g.RowDefinitions.Count; g.RowDefinitions.Add(new RowDefinition(26, GridUnitType.Pixel));
                var x = Ui.Text(a, 12.5, weight: FontWeight.SemiBold); var y = Ui.Text(t, 12.5, "TextDim"); Grid.SetRow(x, r); Grid.SetRow(y, r); Grid.SetColumn(y, 1); g.Children.Add(x); g.Children.Add(y);
            }
            b.Children.Add(g);
        }
        b.Children.Add(new Border { Height = 12 });
        Table(Enumerable.Range(1, 7).Select(i => (Loc.T($"main.help.syntax{i}.q"), Loc.T($"main.help.syntax{i}.d"))).ToArray(), 240);
        b.Children.Add(Section(Loc.T("ui.help.keys.title")));
        Table(new[]
        {
            ("⌘F", Loc.T("main.help.key.find")), ("Return", Loc.T("main.help.key.open")), ("⌘Return / ⌘E", Loc.T("main.help.key.explorer")), ("Space", Loc.T("mac.menu.quicklook")), ("⌘C", Loc.T("main.help.key.copy")),
            ("⌘⌫", Loc.T("main.help.key.recycle")), ("⌥⌘⌫", Loc.T("main.help.key.deleteperm")), ("⇧⌘M", Loc.T("main.help.key.move")), ("⌘R", Loc.T("main.help.key.refresh")), ("⌘↑", Loc.T("main.help.key.up")),
            ("⌘1 / 2 / 3", Loc.T("main.help.key.tabs")), (App.QuickLabel ?? "⌃⌥S", Loc.T("main.help.key.quick")), ("⌘,", Loc.T("settings.title")),
        }, 160);
        var ok = Ui.Button(null, Loc.T("ui.help.ok"), Close_, "accent"); ok.MinWidth = 120; ok.HorizontalAlignment = HorizontalAlignment.Right; ok.Margin = new Thickness(0, 18, 0, 0);
        layer = Overlay(Ui.Grid("*", "Auto,*,Auto", (Ui.Col(4, Ui.Text(Loc.T("ui.help.title"), 18, weight: FontWeight.SemiBold), Ui.Text(Loc.T("ui.help.sub"), 13, "TextDim")), 0, 0), (new ScrollViewer { Content = b }, 0, 1), (ok, 0, 2)), 780, Close_, Close_);
    }
}
