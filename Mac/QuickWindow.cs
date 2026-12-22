using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Tidy;

/// <summary>The small search window that opens over any app.</summary>
public sealed class QuickWindow : Window
{
    readonly MainWindow _main;
    readonly TextBox _box = new() { PlaceholderText = Loc.T("mac.quick.hint"), FontSize = 19, Classes = { "plain" }, VerticalAlignment = VerticalAlignment.Center };
    readonly ListBox _list;
    readonly TextBlock _foot = Ui.Text(Loc.T("mac.quick.foot"), 11.5, "TextFaint", margin: new Thickness(18, 8));
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    int _seq; bool _closing, _giveBack = true;
    string _shownFor = ""; (string text, bool reveal)? _openWhenFound;   // the words the shown rows belong to; Return pressed before they arrived
    const double Bare = 94, RowHeight = 46;

    public QuickWindow(MainWindow main)
    {
        _main = main;
        MacNative.RememberFrontApp();   // before this window makes Tidy the active app
        Title = "Tidy"; Width = 680; Height = Bare; CanResize = false; ShowInTaskbar = false; Topmost = true;
        WindowDecorations = WindowDecorations.None; Background = Brushes.Transparent; TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        WindowStartupLocation = WindowStartupLocation.Manual;
        _list = new ListBox { MaxHeight = 420, IsVisible = false, ItemTemplate = new FuncDataTemplate<HitRow>((_, _) => Row(), true) };
        var top = Ui.Grid("52,*", "58", (Ui.Icon("\uE721", 20, "AccentHover"), 0, 0), (_box, 1, 0));
        Content = new Border
        {
            Background = Ui.Res("Bg1"), BorderBrush = Ui.Res("Bg4"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), ClipToBounds = true,
            Child = Ui.Col(0, top, _list, new Border { BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Child = _foot }),
        };
        _box.TextChanged += (_, _) => { _timer.Stop(); _timer.Start(); };
        _timer.Tick += (_, _) => { _timer.Stop(); Run(); };
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        _list.DoubleTapped += (_, _) => Go(false);
        Place();   // before it is shown, so it doesn't jump
        Opened += (_, _) =>
        {
            Place();
            _box.Focus();
        };
        Deactivated += (_, _) => { if (!_closing) { _giveBack = false; Close(); } };   // the user is already somewhere else
        Closing += (_, _) => _closing = true;
        // closed with Esc or the shortcut: macOS would leave Tidy active without a window and typing would go nowhere
        Closed += (_, _) => { _timer.Stop(); if (_giveBack) MacNative.ReturnToFrontApp(); };
    }

    void Place()
    {
        // positions on a Mac are in points, whatever the sharpness of the screen: DesktopScaling, not RenderScaling
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea is PixelRect r)
            Position = new PixelPoint(r.X + (r.Width - (int)(Width * DesktopScaling)) / 2, r.Y + r.Height / 5);
    }

    static Control Row()
    {
        static T B<T>(T c, AvaloniaProperty p, string path) where T : AvaloniaObject { c.Bind(p, new Avalonia.Data.ReflectionBinding(path)); return c; }
        var icon = B(B(Ui.Icon("", 17), GlyphIcon.GlyphProperty, "Icon"), GlyphIcon.BrushProperty, "IconBrush");
        var box = B(new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(8), Child = icon, HorizontalAlignment = HorizontalAlignment.Left }, Border.BackgroundProperty, "IconBg");
        var mid = Ui.Col(1, B(Ui.Text("", 14), TextBlock.TextProperty, "Name"), B(Ui.Text("", 11.5, "TextFaint"), TextBlock.TextProperty, "Folder")); mid.VerticalAlignment = VerticalAlignment.Center;
        var size = B(Ui.Text("", 12, "TextDim"), TextBlock.TextProperty, "SizeText");
        var g = Ui.Grid("44,*,Auto", "46", (box, 0, 0), (mid, 1, 0), (size, 2, 0)); g.Margin = new Thickness(8, 0); return g;
    }

    async void Run()
    {
        var text = _box.Text ?? ""; int seq = ++_seq;
        if (text.Trim().Length == 0) { _list.ItemsSource = null; _shownFor = text; _openWhenFound = null; _list.IsVisible = false; Height = Bare; return; }
        var rows = _main.MatchApps(text, 3).Select(a => HitRow.FromApp(a)).ToList();
        var (index, ready) = _main.Index;
        if (ready)
        {
            var hits = await Task.Run(() => index.Query(SearchQuery.Parse(text), 30, out _));
            if (seq != _seq || _closing) return;
            var apps = rows.Select(r => r.App.Path).ToHashSet();
            rows.AddRange(hits.Where(h => !apps.Contains(h.Node.FullPath)).Select(h => HitRow.From(h.Node, h.Score, h.MatchPos, h.MatchLen)));
        }
        _list.ItemsSource = rows; _shownFor = text; _list.IsVisible = rows.Count > 0; if (rows.Count > 0) _list.SelectedIndex = 0;
        Height = Bare + (rows.Count == 0 ? 0 : Math.Min(420, rows.Count * RowHeight + 8));
        _foot.Text = !ready ? Loc.T("main.search.notready.title") : rows.Count == 0 ? Loc.T("main.search.none") : Loc.T("mac.quick.foot");
        if (_openWhenFound is { } w) { _openWhenFound = null; if (w.text == text && _box.Text == text) Go(w.reveal); }
    }

    /// <summary>Return. If the rows still belong to the words typed before, search first and open the right one.</summary>
    void Enter(bool reveal)
    {
        var text = _box.Text ?? "";
        if (text == _shownFor) { Go(reveal); return; }
        _openWhenFound = (text, reveal); _timer.Stop(); Run();
    }

    void Keys(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Down) Step(1);
        else if (e.Key == Key.Up) Step(-1);
        else if (e.Key == Key.Enter) Enter(Ui.Cmd(e.KeyModifiers));
        else if (e.Key == Key.Tab) { var t = _box.Text; _giveBack = false; Close(); _main.SearchFor(t); }
        else return;
        e.Handled = true;
    }

    void Step(int d) { if (_list.ItemCount == 0) return; _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + d, 0, _list.ItemCount - 1); _list.ScrollIntoView(_list.SelectedIndex); }

    void Go(bool reveal)
    {
        if (_list.SelectedItem is not HitRow r) return;
        var path = r.App?.Path ?? r.Node.FullPath;
        if (r.Node != null) _main.Remember(r.Node);
        _giveBack = false; Close();
        if (reveal) Files.Reveal(path); else Files.Open(path);
    }
}
