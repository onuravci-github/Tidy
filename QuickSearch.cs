using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Tidy;

/// <summary>
/// Small quick-search window similar to Windows search: opened by a global hotkey (e.g. Alt+S) at the bottom of the screen,
/// just above the taskbar. The box is at the bottom; above it the "Best matches" cards, and above those the list of
/// other results. Single click / Enter opens · Ctrl+Enter shows in folder · Tab shows all results · Esc / losing focus closes.
/// Right-click: Open, Show in Explorer, Copy path, Properties, Show in disk map, Scan for viruses.
/// </summary>
public sealed class QuickSearchWindow : Window
{
    public Func<SearchIndex> Index;            // current index
    public Func<bool> Ready;                   // is the index ready
    public Action<Node, string> Open;          // open (node, query)
    public Action<Node, string> Reveal;        // show in folder
    public Action<string> OpenFull;            // all results in the main window
    public Func<IEnumerable<string>> Recent;   // recently opened (paths)
    public Action<Node> ShowInMap;             // show in the disk map
    public Action<Node> VirusScan;             // scan with Defender
    public Func<IEnumerable<string>> RecentQueries; // recent searches (typed text)
    public Action<string> RememberQuery;       // remember the typed search
    public Action ClearHistory;                // clear recent searches and recently opened items
    public Action<AppEntry, string, int> LaunchApp;  // (app, query, mode) 0: open or switch to the open window · 1: new window · 2: as administrator

    const int TileCount = 4, RowCount = 6, AppMax = 5;
    readonly TextBox _box;
    readonly TextBlock _hint;
    readonly UniformGrid _tiles = new() { Rows = 1, Columns = TileCount };
    readonly StackPanel _rows = new();
    readonly TextBlock _tilesTitle, _rowsTitle, _info;
    readonly Border _results;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    // kind: 0 list row · 1 file card · 2 app/setting chip
    readonly List<(FrameworkElement el, HitRow row, int kind)> _items = new();
    readonly WrapPanel _apps = new() { Margin = new Thickness(10, 0, 4, 4) };
    readonly TextBlock _appsTitle;
    int _sel = -1, _seq;
    bool _menuOpen;
    string _draft = "";                        // unfinished search left when the window was closed
    readonly WrapPanel _recentChips = new() { Margin = new Thickness(12, 0, 12, 4) };
    FrameworkElement _recentTitle;

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static readonly Brush HlFg = Freeze(new SolidColorBrush(Color.FromRgb(0xB8, 0xAE, 0xFF)));
    static readonly Brush HlBg = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x25, 0x52)));
    static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public QuickSearchWindow()
    {
        Title = Loc.T("qs.title");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 720;
        SizeToContent = SizeToContent.Height;
        ShowActivated = true;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        Foreground = B("Text");

        // --- results: the others on top (list), the best matches below (cards), right above the box ---
        _rowsTitle = Caption(Loc.T("qs.other"));
        _tilesTitle = Caption(Loc.T("qs.best"));
        _appsTitle = Caption(Loc.T("qs.apps"));
        _info = new TextBlock { Foreground = B("TextFaint"), FontSize = 11.5, Margin = new Thickness(16, 4, 16, 10), TextTrimming = TextTrimming.CharacterEllipsis };
        _tiles.Margin = new Thickness(10, 0, 4, 4);
        var resPanel = new StackPanel();
        // "Recent searches" header + "Clear history" at the top right
        var head = new Grid();
        head.Children.Add(Caption(Loc.T("qs.recent.searches")));
        var clear = new TextBlock { Text = Loc.T("qs.clear"), Foreground = B("TextDim"), FontSize = 11.5, Margin = new Thickness(16, 8, 16, 6), HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand, ToolTip = Loc.T("qs.clear.tip") };
        clear.MouseEnter += (s, e) => { clear.Foreground = B("Danger"); clear.TextDecorations = TextDecorations.Underline; };
        clear.MouseLeave += (s, e) => { clear.Foreground = B("TextDim"); clear.TextDecorations = null; };
        clear.MouseLeftButtonUp += (s, e) => { _draft = ""; ClearHistory?.Invoke(); RunQuery(); _box.Focus(); };
        head.Children.Add(clear);
        _recentTitle = head;
        resPanel.Children.Add(_recentTitle);
        resPanel.Children.Add(_recentChips);
        resPanel.Children.Add(_rowsTitle);
        resPanel.Children.Add(_rows);
        resPanel.Children.Add(_tilesTitle);
        resPanel.Children.Add(_tiles);
        resPanel.Children.Add(_appsTitle);
        resPanel.Children.Add(_apps);
        resPanel.Children.Add(_info);
        _results = new Border
        {
            Background = B("Bg1"), CornerRadius = new CornerRadius(12), BorderBrush = B("Bg4"), BorderThickness = new Thickness(1),
            Child = resPanel, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed, Padding = new Thickness(0, 4, 0, 0),
        };

        // --- search box (at the bottom) ---
        _box = new TextBox { Style = (Style)Application.Current.FindResource("PlainTextBox"), FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _hint = new TextBlock { Text = Loc.T("qs.hint"), Foreground = B("TextFaint"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        var icon = new TextBlock { Text = "\uE721", FontFamily = (FontFamily)Application.Current.FindResource("Icons"), FontSize = 16, Foreground = B("AccentHover"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) };
        var keys = new TextBlock { Text = Loc.T("qs.keys"), Foreground = B("TextFaint"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var boxGrid = new Grid { Height = 54 };
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        boxGrid.Children.Add(icon);
        Grid.SetColumn(_hint, 1); boxGrid.Children.Add(_hint);
        Grid.SetColumn(_box, 1); boxGrid.Children.Add(_box);
        Grid.SetColumn(keys, 2); boxGrid.Children.Add(keys);
        var boxBorder = new Border { Background = B("Bg2"), CornerRadius = new CornerRadius(12), BorderBrush = B("Accent"), BorderThickness = new Thickness(1.5), Child = boxGrid };

        var stack = new StackPanel { Margin = new Thickness(14) };
        stack.Children.Add(_results);
        stack.Children.Add(boxBorder);
        stack.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55, Color = Colors.Black };
        Content = stack;

        _box.TextChanged += (s, e) => { _hint.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; _timer.Stop(); _timer.Start(); };
        _timer.Tick += (s, e) => { _timer.Stop(); RunQuery(); };
        PreviewKeyDown += OnKey;
        Deactivated += (s, e) => { if (!_menuOpen) HideNow(); };
        SizeChanged += (s, e) => Place();
    }

    TextBlock Caption(string t) => new() { Text = t, Foreground = B("TextFaint"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 8, 16, 6) };

    // ---------- item views ----------

    /// <summary>Icon box: thumbnail, program icon or type glyph.</summary>
    FrameworkElement IconBox(HitRow r, double size, double glyphSize)
    {
        var g = new Grid { Width = size, Height = size };
        var bg = new Border { CornerRadius = new CornerRadius(8), Background = r.IconBg };
        var glyph = new TextBlock { Text = r.Icon, FontFamily = (FontFamily)FindResource("Icons"), FontSize = glyphSize, Foreground = r.IconBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        bg.Child = glyph;
        var thumb = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true };
        var thumbImg = new Image { Stretch = Stretch.UniformToFill };
        thumb.Child = thumbImg;
        var app = new Image { Width = size * 0.78, Height = size * 0.78, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(app, BitmapScalingMode.HighQuality);
        g.Children.Add(bg); g.Children.Add(thumb); g.Children.Add(app);
        void Apply()
        {
            thumbImg.Source = r.Thumb;
            app.Source = r.AppIcon;
            if (r.Thumb != null || r.AppIcon != null) glyph.Visibility = Visibility.Collapsed;
            if (r.AppIcon != null) bg.Background = Brushes.Transparent;
        }
        r.PropertyChanged += (s, e) => Dispatcher.BeginInvoke(Apply);
        Apply();
        AskThumb(r);
        return g;
    }

    static TextBlock NameText(HitRow r, double size, bool wrap)
    {
        var tb = new TextBlock { FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (wrap) tb.MaxHeight = size * 2.7;
        tb.Inlines.Add(new Run(r.Pre));
        if (r.Mid.Length > 0) tb.Inlines.Add(new Run(r.Mid) { Foreground = HlFg, FontWeight = FontWeights.SemiBold, Background = HlBg });
        tb.Inlines.Add(new Run(r.Post));
        return tb;
    }

    FrameworkElement Tile(HitRow r)
    {
        var sp = new StackPanel();
        var top = new Grid();
        top.Children.Add(IconBox(r, 44, 20));
        var size = new TextBlock { Text = r.SizeText, Foreground = B("TextFaint"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        top.Children.Add(size);
        ((FrameworkElement)top.Children[0]).HorizontalAlignment = HorizontalAlignment.Left;
        sp.Children.Add(top);
        var name = NameText(r, 13.5, true);
        name.FontWeight = FontWeights.SemiBold;
        name.Margin = new Thickness(0, 10, 0, 0);
        sp.Children.Add(name);
        sp.Children.Add(new TextBlock { Text = ShortFolder(r.Folder), Foreground = B("TextFaint"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0), ToolTip = r.Folder });
        var b = new Border { Background = B("Bg2"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 12, 12, 10), Margin = new Thickness(0, 0, 6, 0), Child = sp, Height = 132, Cursor = Cursors.Hand, BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent };
        return b;
    }

    /// <summary>App / setting: a one-line chip with a small icon (separate from the file cards).</summary>
    FrameworkElement AppChip(HitRow r)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var ic = IconBox(r, 26, 12);
        ic.VerticalAlignment = VerticalAlignment.Center;
        sp.Children.Add(ic);
        var name = NameText(r, 13, false);
        name.FontWeight = FontWeights.SemiBold;
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Margin = new Thickness(9, 0, 0, 0);
        name.MaxWidth = 230;
        sp.Children.Add(name);
        if (r.App.Running)
            sp.Children.Add(new TextBlock { Text = Loc.T("qs.app.running"), Foreground = Palette.Brush(0xFF3DDC97), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0) });
        return new Border
        {
            Child = sp, Height = 40, Padding = new Thickness(7, 0, 12, 0), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(8),
            Background = B("Bg2"), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Cursor = Cursors.Hand,
            ToolTip = (r.App.Running ? Loc.F("qs.app.tip.running", r.App.Kind) : r.App.Kind) + (r.App.ExePath != null ? "\n" + r.App.ExePath : ""),
        };
    }

    FrameworkElement Row(HitRow r)
    {
        var g = new Grid { Height = 46, Margin = new Thickness(10, 0, 12, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var ic = IconBox(r, 32, 14);
        ic.HorizontalAlignment = HorizontalAlignment.Left; ic.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(ic);
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 12, 0) };
        sp.Children.Add(NameText(r, 13.5, false));
        sp.Children.Add(new TextBlock { Text = r.Folder, Foreground = B("TextFaint"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(sp, 1); g.Children.Add(sp);
        var size = new TextBlock { Text = r.SizeText, Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 2); g.Children.Add(size);
        return new Border { Child = g, CornerRadius = new CornerRadius(8), Margin = new Thickness(6, 0, 6, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand };
    }

    static string ShortFolder(string f)
    {
        if (string.IsNullOrEmpty(f)) return "";
        var parts = f.TrimEnd('\\').Split('\\');
        return parts.Length <= 2 ? f : "…\\" + string.Join('\\', parts[^2..]);
    }

    void Hook(FrameworkElement el, HitRow r)
    {
        el.MouseEnter += (s, e) => { int i = _items.FindIndex(x => x.el == el); if (i >= 0) Select(i); };
        el.MouseLeftButtonUp += (s, e) => Act(r, (Keyboard.Modifiers & ModifierKeys.Control) != 0);
        el.MouseRightButtonUp += (s, e) => { int i = _items.FindIndex(x => x.el == el); if (i >= 0) Select(i); ShowMenu(r, el); e.Handled = true; };
    }

    void Select(int i)
    {
        if (_items.Count == 0) { _sel = -1; return; }
        _sel = Math.Clamp(i, 0, _items.Count - 1);
        for (int k = 0; k < _items.Count; k++)
        {
            var (el, _, kind) = _items[k];
            if (el is not Border b) continue;
            bool on = k == _sel;
            if (kind != 0) { b.BorderBrush = on ? B("Accent") : Brushes.Transparent; b.Background = on ? B("AccentSoft") : B("Bg2"); }
            else b.Background = on ? B("AccentSoft") : Brushes.Transparent;
        }
    }

    // ---------- right-click menu ----------

    void ShowMenu(HitRow r, FrameworkElement target)
    {
        var m = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        MenuItem MI(string text, string glyph, Action a, string gesture = null)
        {
            var mi = new MenuItem { Header = text, InputGestureText = gesture ?? "", Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13 } };
            mi.Click += (s, e) => a();
            return mi;
        }
        var q = _box.Text;
        if (r.App != null)
        {
            var a = r.App;
            if (a.Running)
            {
                m.Items.Add(MI(Loc.T("qs.menu.switch"), "\uE8A7", () => Act(r, false), "Enter"));
                m.Items.Add(MI(Loc.T("qs.menu.newwindow"), "\uE710", () => { HideNow(acted: true); LaunchApp?.Invoke(a, q, 1); }));
            }
            else m.Items.Add(MI(Loc.T("qs.menu.open"), "\uE8E5", () => Act(r, false), "Enter"));
            if (a.ExePath != null)
            {
                m.Items.Add(MI(Loc.T("qs.menu.admin"), "\uE7EF", () => { HideNow(acted: true); LaunchApp?.Invoke(a, q, 2); }));
                m.Items.Add(MI(Loc.T("qs.menu.location"), "\uEC50", () => Act(r, true), "Ctrl+Enter"));
                m.Items.Add(MI(Loc.T("qs.menu.copypath"), "\uE8C8", () => { try { Clipboard.SetText(a.ExePath); } catch { } HideNow(acted: true); }));
            }
            OpenMenu(m);
            return;
        }
        var n = r.Node;
        m.Items.Add(MI(n.IsDir ? Loc.T("qs.menu.openfolder") : Loc.T("qs.menu.open"), "\uE8E5", () => Act(r, false), "Enter"));
        m.Items.Add(MI(Loc.T("qs.menu.reveal"), "\uEC50", () => Act(r, true), "Ctrl+Enter"));
        m.Items.Add(MI(Loc.T("qs.menu.copypath"), "\uE8C8", () => { try { Clipboard.SetText(n.FullPath); } catch { } HideNow(acted: true); }));
        m.Items.Add(MI(Loc.T("qs.menu.properties"), "\uE946", () => { HideNow(acted: true); FileOps.Properties(n.FullPath); }));
        m.Items.Add(new Separator());
        if (ShowInMap != null) m.Items.Add(MI(Loc.T("qs.menu.showinmap"), "\uE9F9", () => { HideNow(acted: true); ShowInMap(n); }));
        if (VirusScan != null) m.Items.Add(MI(Loc.T("qs.menu.virusscan"), "\uEA18", () => { HideNow(acted: true); VirusScan(n); }));
        OpenMenu(m);
    }

    void OpenMenu(ContextMenu m)
    {
        _menuOpen = true;
        m.Closed += (s, e) =>
        {
            _menuOpen = false;
            // menu closed; if the window is still open, give focus back to the box
            if (IsVisible) Dispatcher.BeginInvoke(() => { if (IsVisible && !IsActive) HideNow(); else _box.Focus(); }, DispatcherPriority.Background);
        };
        m.IsOpen = true;
    }

    static void AskThumb(HitRow r)
    {
        if (r == null || r.ThumbAsked) return;
        if (r.App != null)
        {
            // the app's own icon (as in the Start menu)
            r.ThumbAsked = true;
            var src = r.App.IconSource;
            var c0 = Thumbs.Cached(src, 64, false);
            if (c0 != null) { r.AppIcon = c0.Image; return; }
            Thumbs.Request(src, 64, 64, false, p => r.AppIcon = p.Image);
            return;
        }
        if (r.Node.IsDir) return;
        r.ThumbAsked = true;
        bool thumb = Thumbs.Worth(r.Node);
        var path = r.Node.FullPath;
        void Set(Pic p) { if (p.IsIcon) r.AppIcon = p.Image; else r.Thumb = p.Image; }
        var c = Thumbs.Cached(path, 96, thumb);
        if (c != null) { Set(c); return; }
        Thumbs.Request(path, 96, 48, thumb, Set);
    }

    // ---------- open / close ----------

    /// <summary>Refreshes the results in the open window when the search index is rebuilt.</summary>
    public void Refresh() { if (IsVisible) RunQuery(); }

    /// <summary>Open the window (close it if open).</summary>
    public void Toggle()
    {
        if (IsVisible && IsActive) { HideNow(); return; }
        ShowNow();
    }

    public void ShowNow()
    {
        if (!IsVisible) Show();
        // restore the unfinished search (selected: typing replaces it automatically)
        if (_box.Text.Length == 0 && _draft.Length > 0) _box.Text = _draft;
        Place();
        Activate();
        TrayIcon.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        _box.Focus();
        _box.SelectAll();
        RunQuery();
    }

    /// <summary>Closes; a search that wasn't acted on is kept as a draft and also added to recent searches.</summary>
    void HideNow(bool acted = false)
    {
        if (!IsVisible) return;
        var t = _box.Text.Trim();
        if (acted) _draft = "";
        else
        {
            _draft = t;
            if (t.Length >= 2) RememberQuery?.Invoke(t);
        }
        Hide();
        _box.Clear(); // the draft is put back the next time it opens
    }

    /// <summary>Place it centred just above the taskbar, on the screen where the mouse cursor is.</summary>
    void Place()
    {
        var wa = SystemParameters.WorkArea;
        try
        {
            if (GetCursorPos(out var pt))
            {
                var mon = MonitorFromPoint(pt, 2);
                var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(mon, ref mi))
                {
                    var src = PresentationSource.FromVisual(this);
                    double sx = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1, sy = src?.CompositionTarget?.TransformFromDevice.M22 ?? 1;
                    wa = new Rect(mi.rcWork.Left * sx, mi.rcWork.Top * sy, (mi.rcWork.Right - mi.rcWork.Left) * sx, (mi.rcWork.Bottom - mi.rcWork.Top) * sy);
                }
            }
        }
        catch { }
        double h = ActualHeight > 0 ? ActualHeight : 90;
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Bottom - h - 6;
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (e.Key == Key.Escape)
        {
            if (_box.Text.Length > 0) _box.Clear(); else HideNow();
            e.Handled = true;
        }
        else if (e.Key == Key.Down || e.Key == Key.Up)
        {
            // visual order: list on top, cards below; ↑ goes up (to the list), ↓ goes down (to the cards)
            if (_items.Count == 0) return;
            var order = VisualOrder();
            int pos = Math.Max(0, order.IndexOf(_sel));
            pos += e.Key == Key.Down ? 1 : -1;
            Select(order[Math.Clamp(pos, 0, order.Count - 1)]);
            e.Handled = true;
        }
        else if ((e.Key == Key.Left || e.Key == Key.Right) && ctrl && _sel >= 0 && _items[_sel].kind != 0)
        {
            int j = _sel + (e.Key == Key.Right ? 1 : -1);
            if (j >= 0 && j < _items.Count && _items[j].kind == _items[_sel].kind) Select(j); // move within the same row
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (_sel >= 0 && _sel < _items.Count) Act(_items[_sel].row, ctrl);
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            var q = _box.Text;
            HideNow(acted: true);
            OpenFull?.Invoke(q);
            e.Handled = true;
        }
        else if (e.Key == Key.Apps && _sel >= 0)
        {
            ShowMenu(_items[_sel].row, _items[_sel].el);
            e.Handled = true;
        }
    }

    /// <summary>Top-to-bottom order on screen: list rows, cards, app chips.</summary>
    List<int> VisualOrder()
    {
        var o = new List<int>();
        for (int k = 0; k <= 2; k++)
            for (int i = 0; i < _items.Count; i++) if (_items[i].kind == k) o.Add(i);
        return o;
    }

    void Act(HitRow h, bool reveal)
    {
        var q = _box.Text;
        HideNow(acted: true);
        if (h.App != null)
        {
            if (reveal && h.App.ExePath != null) { FileOps.ShowInExplorer(h.App.ExePath); return; }
            LaunchApp?.Invoke(h.App, q, 0);
            return;
        }
        if (reveal) Reveal?.Invoke(h.Node, q); else Open?.Invoke(h.Node, q);
    }

    async void RunQuery()
    {
        if (!IsVisible) return;
        string text = _box.Text;
        int seq = ++_seq;
        if (Ready?.Invoke() != true)
        {
            // apps are found even while the file index isn't ready
            var appsOnly = AppIndex.Search(text, AppMax, Recent?.Invoke()?.ToHashSet(StringComparer.OrdinalIgnoreCase))
                .Select(a => HitRow.FromApp(a.app, a.pos, a.len)).ToList();
            Fill(Array.Empty<HitRow>(), appsOnly, Loc.T("qs.info.scanning"), false, true);
            return;
        }
        var q = SearchQuery.Parse(text);
        if (q.IsEmpty)
        {
            // empty box: recently opened
            var idx0 = Index();
            var recent = (Recent?.Invoke() ?? Enumerable.Empty<string>()).Take(TileCount + RowCount + AppMax).ToList();
            var rows = await Task.Run(() =>
            {
                var list = new List<HitRow>();
                foreach (var p in recent)
                {
                    if (p.StartsWith("app:", StringComparison.Ordinal))
                    {
                        var a = AppIndex.ByKey(p);
                        if (a != null) list.Add(HitRow.FromApp(a));
                        continue;
                    }
                    var n = idx0.FindByPath(p);
                    // a remembered Windows Recent shortcut: show the real file it points to (or nothing)
                    if (n != null && SearchIndex.IsRecentLink(n)) n = SearchIndex.RecentTarget(n) is string t ? idx0.FindByPath(t) : null;
                    if (n != null) list.Add(HitRow.From(n));
                }
                return list;
            });
            if (seq != _seq) return;
            Fill(rows.Where(r => r.App == null).Take(TileCount + RowCount).ToList(), rows.Where(r => r.App != null).Take(AppMax).ToList(),
                Loc.T("qs.info.start"), true, false);
            return;
        }
        var idx = Index();
        var (hits, total) = await Task.Run(() => { var r = idx.Query(q, TileCount + RowCount, out int t, out _, out _); return (r, t); });
        if (seq != _seq) return;
        // apps and settings in a separate row (chips with small icons); files in the cards and the list
        var fav = Recent?.Invoke()?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var apps = AppIndex.Search(text, AppMax, fav);
        var appRows = apps.Select(a => HitRow.FromApp(a.app, a.pos, a.len)).ToList();
        // Enter: a strongly matching app if there is one ("paint", "task manager"), otherwise the best file; weak hints
        // like "log" don't steal the Enter of someone searching for a file
        bool appFirst = apps.Count > 0 && apps[0].strong;
        var fileRows = hits.Select(h => HitRow.From(h.Node, h.Score, h.MatchPos, h.MatchLen)).ToList();
        int files = fileRows.Count;
        string info = files + appRows.Count == 0 ? Loc.T("qs.info.none")
            : total > files ? Loc.F("qs.info.best", Fmt.Count(total), files)
            : files == 0 ? Loc.T("qs.info.nofiles") : Loc.P("qs.info.files", files, files);
        if (appRows.Count > 0) info = Loc.P("qs.info.apps", appRows.Count, appRows.Count, info);
        Fill(fileRows, appRows, info, false, appFirst);
    }

    void Fill(IList<HitRow> rows, IList<HitRow> apps, string info, bool recent, bool appFirst)
    {
        // when the box is empty: recent-search chips
        _recentChips.Children.Clear();
        if (recent)
        {
            foreach (var q in (RecentQueries?.Invoke() ?? Enumerable.Empty<string>()).Take(8))
            {
                var b = new Button { Content = q, Height = 28, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 4, 6), FontSize = 12.5, Focusable = false };
                var qq = q;
                b.Click += (s, e) => { _box.Text = qq; _box.CaretIndex = qq.Length; _box.Focus(); };
                _recentChips.Children.Add(b);
            }
        }
        _recentChips.Visibility = _recentChips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // the header (and "Clear history") is visible when the box is empty and there is some history
        _recentTitle.Visibility = recent && (_recentChips.Children.Count > 0 || rows.Count > 0 || apps.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        _items.Clear();
        _tiles.Children.Clear();
        _rows.Children.Clear();
        _apps.Children.Clear();
        int nt = Math.Min(TileCount, rows.Count);
        // best matches: cards (best first, left to right)
        for (int i = 0; i < nt; i++)
        {
            var el = Tile(rows[i]);
            Hook(el, rows[i]);
            _tiles.Children.Add(el);
            _items.Add((el, rows[i], 1));
        }
        // fill empty card slots with invisible padding (so cards always keep the same width)
        for (int i = nt; i < TileCount; i++) _tiles.Children.Add(new Border { Margin = new Thickness(0, 0, 6, 0) });
        // other results: list (the most relevant closest to the cards, i.e. at the bottom)
        var rest = rows.Skip(nt).ToList();
        for (int i = rest.Count - 1; i >= 0; i--)
        {
            var el = Row(rest[i]);
            Hook(el, rest[i]);
            _rows.Children.Add(el);
            _items.Add((el, rest[i], 0));
        }
        // apps and settings: a separate row with small icons, right above the box
        int firstApp = -1;
        foreach (var r in apps)
        {
            var el = AppChip(r);
            Hook(el, r);
            _apps.Children.Add(el);
            if (firstApp < 0) firstApp = _items.Count;
            _items.Add((el, r, 2));
        }
        _appsTitle.Text = recent ? Loc.T("qs.recent.apps") : Loc.T("qs.apps");
        _appsTitle.Visibility = _apps.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _tilesTitle.Text = recent ? Loc.T("qs.recent.files") : Loc.T("qs.best");
        _tilesTitle.Visibility = _tiles.Visibility = nt > 0 ? Visibility.Visible : Visibility.Collapsed;
        _rowsTitle.Visibility = _rows.Visibility = rest.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _info.Text = info;
        _results.Visibility = rows.Count > 0 || apps.Count > 0 || _box.Text.Length > 0 || _recentChips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // what Enter opens: a strongly matching app, otherwise the best file card, otherwise the first app
        Select(appFirst && firstApp >= 0 ? firstApp : nt > 0 ? 0 : firstApp >= 0 ? firstApp : 0);
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    // ---------- multiple monitors ----------
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, int flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFO mi);
}
