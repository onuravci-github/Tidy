using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Tidy.Care;

namespace Tidy;

/// <summary>One line in the Safe cleanup page that opens the list; there only if Xcode, its simulators or Android left something.</summary>
sealed class XcodeLine : ContentControl
{
    readonly MainWindow _w; int _seen, _run;
    /// <summary>The list as it was read last, for the page that opens next.</summary>
    public static (XcodeList list, long time) Last;

    public XcodeLine(MainWindow w) { _w = w; IsVisible = false; _seen = MacXcodeEngine.Changes; AttachedToVisualTree += (_, _) => { if (_seen != MacXcodeEngine.Changes) Look(); }; Look(); }

    public async void Look()
    {
        int run = ++_run; _seen = MacXcodeEngine.Changes; XcodeList l;
        try { l = await MacXcodeEngine.Read(CareView.Home, MacPrograms.IsRunning); } catch (Exception e) { App.LogError(e); return; }
        if (run != _run) return;
        Last = (l, Environment.TickCount64); IsVisible = l.Items.Count > 0; if (!IsVisible) return;
        var mid = Ui.Col(3, Ui.Text(Loc.T("mac.xcode.title"), 14, weight: FontWeight.SemiBold), Ui.Text(Loc.T("mac.xcode.text"), 12, "TextDim", wrap: true)); mid.Margin = new Thickness(12, 0);
        bool pick = l.Removable > 0; var size = Ui.Col(2, Ui.Text(Fmt.Size(pick ? l.Removable : l.All), 14, weight: FontWeight.SemiBold), Ui.Text(Loc.T(pick ? "mac.xcode.pick" : "mac.xcode.only"), 12, "TextFaint")); size.VerticalAlignment = VerticalAlignment.Center; size.Margin = new Thickness(14, 0, 0, 0); foreach (var t in size.Children) t.HorizontalAlignment = HorizontalAlignment.Right;
        var row = Ui.Grid("28,Auto,*,Auto,Auto", "Auto", (Ui.Icon("\uE90F", 20, "AccentHover"), 1, 0), (mid, 2, 0), (Ui.Button("\uE8FD", Loc.T("mac.xcode.look"), () => _w.ShowCare("Xcode")), 3, 0), (size, 4, 0)); row.Margin = new Thickness(12, 12); Content = row;
    }
}

/// <summary>Everything Xcode and its simulators left behind, each with its own tick box. Archives and Android's files are only shown.</summary>
sealed class XcodePage : UserControl
{
    readonly MainWindow _w; readonly StackPanel _list = new(); readonly Button _again, _delete; readonly TextBlock _sum = Ui.Text("", 13, "TextDim"); readonly HashSet<string> _picked = new();
    XcodeList _data; bool _busy; long _time;

    public XcodePage(MainWindow w)
    {
        _w = w; _again = Ui.Button("\uE72C", Loc.T("mac.clean.again"), Load); _delete = Ui.Button("\uE74D", Loc.T("mac.xcode.delete"), Delete, "danger");
        var foot = Ui.Grid("*,Auto", "Auto", (_sum, 0, 0), (_delete, 1, 0)); foot.Margin = new Thickness(2, 12, 0, 0);
        var back = Ui.Button("\uE76B", Loc.T("care.view.cleaner.title"), () => w.ShowCare("Cleaner"), "nav", Loc.T("mac.xcode.back.tip")); back.HorizontalAlignment = HorizontalAlignment.Left; back.Margin = new Thickness(2, 4, 0, 6);
        Content = Ui.Grid("*", "Auto,Auto,*,Auto", (back, 0, 0), (CareView.Head(Loc.T("mac.xcode.title"), Loc.T("mac.xcode.intro"), _again), 0, 1), (Ui.Card(new ScrollViewer { Content = _list }, new Thickness(6)), 0, 2), (foot, 0, 3));
        AttachedToVisualTree += (_, _) =>
        {
            _w.SetStatus("");   // the usual line promises an undo, and there is none here
            if (_busy) return;
            if (XcodeLine.Last.list != null && Environment.TickCount64 - XcodeLine.Last.time < 60_000) { if (_time != XcodeLine.Last.time) { (_data, _time) = XcodeLine.Last; Fill(); } }
            else Load();
        };
        Buttons();
    }

    async void Load() { if (_busy) return; await Read(); }

    async Task Read()
    {
        _busy = true; Buttons(); _sum.Text = Loc.T("mac.clean.measuring");
        if (_data == null) { _list.Children.Clear(); var e = Ui.Empty("\uE90F", Loc.T("mac.clean.measuring"), Loc.T("mac.xcode.reading")); e.Margin = new Thickness(0, 80); _list.Children.Add(e); }
        try { _data = await MacXcodeEngine.Read(CareView.Home, MacPrograms.IsRunning); XcodeLine.Last = (_data, _time = Environment.TickCount64); }
        catch (Exception e) { App.LogError(e); _data ??= new XcodeList { Problem = e.Message }; }
        _busy = false; Fill();
    }

    List<XcodeItem> Picked => _data == null ? new() : _data.Items.Where(i => i.CanRemove && _picked.Contains(i.Key)).ToList();
    void Buttons() { _again.IsEnabled = !_busy; _delete.IsEnabled = !_busy && _data is { Open.Count: 0 } && Picked.Count > 0; }
    void Sum() { _sum.Text = Loc.F("mac.clean.sum", Fmt.Size(Picked.Sum(i => i.Bytes))); Buttons(); }

    void Fill()
    {
        _list.Children.Clear(); foreach (var i in _data.Items) if (i.Dead) _picked.Add(i.Key);
        void Warn(string text) { var g = Ui.Grid("30,*", "Auto", (Ui.Icon("\uE7BA", 18, "Io"), 0, 0), (Ui.Text(text, color: "Io", wrap: true), 1, 0)); g.Margin = new Thickness(12, 10); _list.Children.Add(g); }
        if (_data.Open.Count > 0) Warn(Loc.P("mac.xcode.open", _data.Open.Count, string.Join(", ", _data.Open)));
        if (_data.Problem != null) Warn(_data.Problem);
        if (_data.Items.Count == 0) { var e = Ui.Empty("\uE73E", Loc.T("mac.xcode.none"), ""); e.Margin = new Thickness(0, 80); _list.Children.Add(e); }
        foreach (var g in _data.Items.GroupBy(i => i.Kind))
        {
            var key = "mac.xcode." + g.Key.ToString().ToLowerInvariant();
            var head = Ui.Grid("*,Auto", "Auto", (Ui.Col(3, Ui.Text(Loc.T(key), 14, weight: FontWeight.SemiBold), Ui.Text(Loc.T(key + ".text"), 12, "TextDim", wrap: true)), 0, 0), (Ui.Text(Fmt.Size(g.Sum(i => i.Bytes)), 13, "TextDim", margin: new Thickness(16, 0, 0, 0)), 1, 0)); head.Margin = new Thickness(12, 16, 12, 8);
            _list.Children.Add(head); foreach (var i in g) { _list.Children.Add(CareView.Line()); _list.Children.Add(Row(i)); }
        }
        Sum();
    }

    Control Row(XcodeItem i)
    {
        Control pick = new Panel();   // nothing to tick where nothing can be deleted
        if (i.CanRemove)
        {
            var c = new CheckBox { IsChecked = _picked.Contains(i.Key), IsEnabled = _data.Open.Count == 0, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 }; pick = c;
            c.IsCheckedChanged += (_, _) => { if (c.IsChecked == true) _picked.Add(i.Key); else _picked.Remove(i.Key); Sum(); };
        }
        var name = Ui.Row(8, Ui.Text(i.Name, 13.5, weight: FontWeight.SemiBold));
        if (i.Newest) name.Children.Add(new Border { Background = Ui.Res("Bg3"), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 1), Child = Ui.Text(Loc.T("mac.xcode.newest"), 11, "Music") });
        var known = new List<string>(); if (!string.IsNullOrEmpty(i.Sub)) known.Add(i.Sub);
        if (i.Kind == XcodeKind.Support && i.Used is DateTime copied) known.Add(Loc.F("mac.xcode.copied", Fmt.Day(copied.ToLocalTime())));
        if (i.Kind is XcodeKind.Device or XcodeKind.Runtime && i.Ids.Count > 0) known.Add(i.Used is DateTime used ? Loc.F("mac.xcode.used", Fmt.Day(used.ToLocalTime())) : Loc.T("mac.xcode.unused"));
        var text = Ui.Col(1, name); text.Margin = new Thickness(6, 0, 12, 0); if (known.Count > 0) text.Children.Add(Ui.Text(string.Join("  ·  ", known), 12, "TextDim", wrap: true));
        if (i.Kind is XcodeKind.Archives or XcodeKind.Android) text.Children.Add(Ui.Text(i.Paths[0], 12, "TextFaint"));
        if (i.Note != null) text.Children.Add(Ui.Text(i.Note, 12, "Io", wrap: true));
        var row = Ui.Grid("32,*,Auto,40", "Auto", (pick, 0, 0), (text, 1, 0), (Ui.Text(i.Bytes > 0 ? Fmt.Size(i.Bytes) : "—", 13.5, weight: FontWeight.SemiBold), 2, 0)); row.Margin = new Thickness(12, 7);
        if (i.Paths.Count > 0) { var show = Ui.Button("\uEC50", null, () => Files.Reveal(i.Paths[0]), "icon", Loc.T("dup.file.show.tip")); show.Height = show.Width = 28; show.HorizontalAlignment = HorizontalAlignment.Right; Grid.SetColumn(show, 3); row.Children.Add(show); }
        return row;
    }

    async void Delete()
    {
        var pick = Picked; if (_busy || pick.Count == 0) return; bool Any(XcodeKind k) => pick.Any(i => i.Kind == k);
        var text = Loc.F("mac.xcode.confirm.text", Fmt.Size(pick.Sum(i => i.Bytes)));
        if (Any(XcodeKind.Device)) text += "\n\n" + Loc.T("mac.xcode.confirm.device");
        if (Any(XcodeKind.Runtime)) text += "\n\n" + Loc.T("mac.xcode.confirm.runtime");
        if (Any(XcodeKind.Support)) text += "\n\n" + Loc.T("mac.xcode.confirm.support");
        if (!await _w.Ask(Loc.P("mac.xcode.confirm.title", pick.Count, Fmt.Count(pick.Count)), text, Loc.T("mac.xcode.delete"), true, string.Join("\n", pick.Select(MacXcodeEngine.Line)), noReturn: true)) return;
        if (_busy) return; _busy = true; Buttons();
        var (bytes, gone, stayed) = await MacXcodeEngine.Remove(pick, CareView.Home, MacPrograms.IsRunning, i => _sum.Text = Loc.F("mac.xcode.busy", i.Name));
        MacXcodeEngine.Record(bytes, gone); foreach (var i in gone) _picked.Remove(i.Key);
        _w.NotifyChanged(pick.SelectMany(i => i.Paths)); _w.SetStatus(Loc.F("mac.xcode.record", Fmt.Size(bytes)));
        await Read();
        if (stayed.Count > 0) await _w.Ask(Loc.T("mac.xcode.stayed.title"), Loc.T("mac.xcode.stayed.text"), Loc.T("dialog.ok"), detail: string.Join("\n", stayed), cancel: null);
    }
}
