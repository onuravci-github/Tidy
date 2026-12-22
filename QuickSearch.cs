using System.IO;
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
    public Action<string, Kind> OpenFull;      // all results in the main window (text, kind chip to select there)
    public Func<IEnumerable<string>> Recent;   // recently opened (paths)
    public Action<Node> ShowInMap;             // show in the disk map
    public Action<Node> VirusScan;             // scan with Defender
    public Func<IEnumerable<string>> RecentQueries; // recent searches (typed text)
    public Action<string> RememberQuery;       // remember the typed search
    public Action ClearHistory;                // clear recent searches and recently opened items
    public Action<AppEntry, string, int> LaunchApp;  // (app, query, mode) 0: open or switch to the open window · 1: new window · 2: as administrator
    public Func<List<string>> Pins;            // pinned apps beside the box: "app:<id>" keys or file paths (.exe, .lnk…), in order
    public Action PinsChanged;                 // save the pinned list
    public Action ConfirmShown;                // test hook: the risky-command confirmation is about to open
    public bool StayOpen;                      // test screenshots: losing focus does not close it

    const int TileCount = 4, RowCount = 6, AppMax = 5;
    const int MoreRows = 40;   // a typed search lists this many in the scrollable "other results" (6 visible at once)
    readonly TextBox _box;
    readonly TextBlock _hint;
    readonly UniformGrid _tiles = new() { Rows = 1, Columns = TileCount };
    readonly StackPanel _rows = new();
    readonly ScrollViewer _rowsScroll;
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
    /// <summary>The unfinished search, kept by the main window when this window is closed to save memory.</summary>
    public string Draft { get => _draft; set => _draft = value ?? ""; }
    readonly WrapPanel _recentChips = new() { Margin = new Thickness(12, 0, 12, 4) };
    FrameworkElement _recentTitle;
    const int PinMax = 8, PinRow = 3;          // pinned squares: up to 3 in a row right of the box, the rest in a column going up the right edge
    readonly StackPanel _pinH = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _pinV = new() { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBlock _keys;
    readonly Border _boxBorder;
    bool _dropped;                             // a file was dropped while the button was held in another window
    readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };

    /// <summary>A type chip above the box: a kind (images, folders…) or one extension (png). A hidden filter: the box text is not changed.</summary>
    sealed record TypeChip(string LabelKey, string Glyph, Kind Kind, string Ext, string En, string Tr);
    static readonly TypeChip[] TypeChips =
    {
        new("qs.type.image", "\uEB9F", Kind.Image, null, "image", "resim"),
        new("qs.type.video", "\uE714", Kind.Video, null, "video", "video"),
        new("qs.type.doc", "\uE8A5", Kind.Document, null, "doc", "belge"),
        new("qs.type.audio", "\uE8D6", Kind.Audio, null, "audio", "ses"),
        new("qs.type.png", null, Kind.All, "png", "png", "png"),
        new("qs.type.folder", "\uE8B7", Kind.Folder, null, "folder", "klasör"),
    };
    readonly StackPanel _typeChips = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
    TypeChip _chip;                            // the lit chip (null: none); reset when the window closes
    readonly List<(Border b, TextBlock glyph, TextBlock label, TypeChip chip)> _chipViews = new();

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static readonly Brush HlFg = Freeze(new SolidColorBrush(Color.FromRgb(0xB8, 0xAE, 0xFF)));
    static readonly Brush HlBg = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x25, 0x52)));
    static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    static readonly Brush PinHover = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)));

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
        _rowsScroll = new ScrollViewer { Content = _rows, MaxHeight = 46 * RowCount, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        resPanel.Children.Add(_rowsScroll);
        resPanel.Children.Add(_tilesTitle);
        resPanel.Children.Add(_tiles);
        resPanel.Children.Add(_appsTitle);
        resPanel.Children.Add(_apps);
        resPanel.Children.Add(_info);
        _results = new Border
        {
            Background = B("Bg1"), CornerRadius = new CornerRadius(12), BorderBrush = B("Bg4"), BorderThickness = new Thickness(1),
            Child = resPanel, Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, Padding = new Thickness(0, 4, 0, 0),
        };

        // --- search box (at the bottom) ---
        _box = new TextBox { Style = (Style)Application.Current.FindResource("PlainTextBox"), FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _hint = new TextBlock { Text = Loc.T("qs.hint"), Foreground = B("TextFaint"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        var icon = new TextBlock { Text = "\uE721", FontFamily = (FontFamily)Application.Current.FindResource("Icons"), FontSize = 16, Foreground = B("AccentHover"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) };
        var keys = _keys = new TextBlock { Text = Loc.T("qs.keys"), Foreground = B("TextFaint"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var boxGrid = new Grid { Height = 54 };
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        boxGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        boxGrid.Children.Add(icon);
        Grid.SetColumn(_hint, 1); boxGrid.Children.Add(_hint);
        Grid.SetColumn(_box, 1); boxGrid.Children.Add(_box);
        Grid.SetColumn(keys, 2); boxGrid.Children.Add(keys);
        // type chips under the text: one click adds "type:…" so nobody has to type it
        var boxBorder = _boxBorder = new Border { Background = B("Bg2"), CornerRadius = new CornerRadius(12), BorderBrush = B("Accent"), BorderThickness = new Thickness(1.5), Child = boxGrid };
        // type chips: a slim row right above the box (Images · Videos · … · Folders)
        foreach (var c in TypeChips) _typeChips.Children.Add(MakeTypeChip(c));
        // results + box on the left; pinned apps as a vertical column of squares on the right (a minimal start menu)
        var boxRow = new Grid();
        boxRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        boxRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        boxRow.Children.Add(boxBorder);
        Grid.SetColumn(_pinH, 1); boxRow.Children.Add(_pinH);
        var stack = new Grid { Margin = new Thickness(14) };
        stack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stack.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Results and chips are one cell, and the pinned column stands beside it, continuing straight up from the box row.
        // As two rows with the column across both, WPF gave half of the column's height to the chip row: a gap that grew with every pin.
        stack.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { _results, _typeChips } });
        Grid.SetColumn(_pinV, 1); stack.Children.Add(_pinV);
        Grid.SetRow(boxRow, 1); Grid.SetColumnSpan(boxRow, 2); stack.Children.Add(boxRow);
        stack.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55, Color = Colors.Black };
        Content = stack;

        _box.TextChanged += (s, e) => { _hint.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; _timer.Stop(); _timer.Start(); };
        _timer.Tick += (s, e) => { _timer.Stop(); RunQuery(); };
        PreviewKeyDown += OnKey;
        Deactivated += (s, e) => OnDeactivated();
        _holdTimer.Tick += (s, e) => HoldTick();
        // drop an .exe / .lnk (or any file) to pin it; drag a pinned square to reorder
        AllowDrop = true;
        PreviewDragOver += OnDragOver;
        PreviewDragEnter += OnDragOver;
        PreviewDrop += OnDrop;
        SizeChanged += (s, e) => Place();
        PaintTypeChips();
    }

    // ---------- type chips (Images · Videos · Documents · Audio · PNG · Folders) ----------

    FrameworkElement MakeTypeChip(TypeChip c)
    {
        // text only, so all six fit beside the pinned apps; the glyph shows only on the lit chip
        var glyph = new TextBlock { Text = c.Glyph ?? "", FontFamily = (FontFamily)Application.Current.FindResource("Icons"), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 6, 0), Visibility = Visibility.Collapsed };
        var label = new TextBlock { Text = Loc.T(c.LabelKey), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        var b = new Border
        {
            Height = 24, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand, Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { glyph, label } },
            ToolTip = Loc.T("qs.type.tip"),
        };
        ToolTipService.SetInitialShowDelay(b, 500);
        b.MouseEnter += (s, e) => PaintTypeChips();
        b.MouseLeave += (s, e) => PaintTypeChips();
        b.MouseLeftButtonDown += (s, e) => e.Handled = true;   // keep the focus (and the caret) in the box
        b.MouseLeftButtonUp += (s, e) => { ToggleType(c); e.Handled = true; };
        _chipViews.Add((b, glyph, label, c));
        return b;
    }

    void PaintTypeChips()
    {
        foreach (var (b, glyph, label, c) in _chipViews)
        {
            bool sel = c == _chip, hover = b.IsMouseOver;
            b.Background = sel ? B("AccentSoft") : hover ? B("Bg3") : B("Bg1");
            b.BorderBrush = sel ? B("Accent") : B("Bg4");
            label.Foreground = sel || hover ? B("Text") : B("TextDim");
            glyph.Foreground = B("AccentHover");
            glyph.Visibility = sel && c.Glyph != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Click: this chip becomes the filter (replacing another one); clicking the lit chip clears it. The box text stays as typed.</summary>
    void ToggleType(TypeChip c)
    {
        SetChip(_chip == c ? null : c);
        _box.Focus();
    }

    void SetChip(TypeChip c)
    {
        if (_chip == c) return;
        _chip = c;
        PaintTypeChips();
        if (IsVisible) RunQuery();
    }

#if LOCAL_TESTS
    internal void TestChip(int i) => SetChip(i < 0 ? null : TypeChips[i]);   // screenshot tests: light a chip
#endif

    /// <summary>The query: what was typed, plus the lit chip (a type typed by hand, "type:pdf", wins over the chip).</summary>
    SearchQuery ParseWithChip(string text)
    {
        var q = SearchQuery.Parse(text);
        if (_chip != null) q.AddTypeFilter(_chip.Kind, _chip.Ext);
        return q;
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
            if (on && kind == 0) b.BringIntoView();   // arrow keys scroll the list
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
            AddPinItem(m, a.Key, MI);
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
        AddPinItem(m, n.FullPath, MI);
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
    public void Refresh() { if (IsVisible) { RenderPins(); RunQuery(); } }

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
        RenderPins();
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
        _chip = null; PaintTypeChips();   // the next search starts without a type filter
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
            // first the text, then the lit chip, then the window
            if (_box.Text.Length > 0) _box.Clear(); else if (_chip != null) SetChip(null); else HideNow();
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
            // all results in the main window: a kind chip selects the same chip there; the PNG chip (no such chip
            // there) goes along as a typed filter
            var q = _box.Text.Trim();
            var kind = Kind.All;
            if (_chip != null && !SearchQuery.Parse(q).HasTypeFilter)
            {
                if (_chip.Ext == null) kind = _chip.Kind;
                else q = (q + " " + (Loc.IsTr ? "tür:" : "type:") + _chip.Ext).Trim();
            }
            HideNow(acted: true);
            OpenFull?.Invoke(q, kind);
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
            // a typed command that can shut down or delete data: ask first (Cancel is the default)
            if (h.App.Id?.StartsWith("run:", StringComparison.Ordinal) == true && RiskyCommand.Is(h.App.Id[4..]))
            {
                ConfirmShown?.Invoke();
                if (!Dialog.Ask(null, Loc.T("qs.risky.title"), Loc.F("qs.risky.message", h.App.Id[4..]), Loc.T("qs.risky.ok"), true, cancelDefault: true)) return;
            }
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
            if (RunRow(text) is HitRow run0) appsOnly.Insert(0, run0);
            Fill(Array.Empty<HitRow>(), appsOnly, Loc.T("qs.info.scanning"), false, true);
            return;
        }
        var q = ParseWithChip(text);
        if (q.IsEmpty && !q.HasFilter)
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
        var (hits, total) = await Task.Run(() => { var r = idx.Query(q, TileCount + MoreRows, out int t, out _, out _); return (r, t); });
        if (seq != _seq) return;
        // apps and settings in a separate row (chips with small icons); files in the cards and the list
        var fav = Recent?.Invoke()?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // a filtered search ("type:png") is about files: no apps (like the main window)
        var apps = q.HasFilter ? new List<(AppEntry app, int pos, int len, bool strong)>() : AppIndex.Search(text, AppMax, fav);
        var appRows = apps.Select(a => HitRow.FromApp(a.app, a.pos, a.len)).ToList();
        // Enter: a strongly matching app if there is one ("paint", "task manager"), otherwise the best file; weak hints
        // like "log" don't steal the Enter of someone searching for a file
        bool appFirst = apps.Count > 0 && apps[0].strong;
        // a path (%temp%, C:\…, shell:startup) or a command (shutdown -s -t 60, >ipconfig): first, and Enter runs it
        if (!q.HasFilter && RunRow(text) is HitRow run) { appRows.Insert(0, run); appFirst = true; }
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
        // other results: an ordinary list, the most relevant at the top
        var rest = rows.Skip(nt).ToList();
        for (int i = 0; i < rest.Count; i++)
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
        _rowsTitle.Visibility = _rowsScroll.Visibility = rest.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _info.Text = info;
        _results.Visibility = rows.Count > 0 || apps.Count > 0 || _box.Text.Length > 0 || _chip != null || _recentChips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // what Enter opens: a strongly matching app, otherwise the best file card, otherwise the first app
        _rowsScroll.ScrollToTop();   // a new search starts from the top of the list
        Select(appFirst && firstApp >= 0 ? firstApp : nt > 0 ? 0 : firstApp >= 0 ? firstApp : 0);
        Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
    }

    // ---------- Run box behaviour: paths and commands, like Win+R ----------

    /// <summary>
    /// "%temp%", "C:\Windows", "shell:startup" → open that location. "shutdown -s -t 60" (a program on the PATH followed by arguments)
    /// → run it. ">dir" → run in a command prompt that stays open. Null when the text is neither.
    /// </summary>
    static HitRow RunRow(string text)
    {
        var t = text?.Trim() ?? "";
        if (t.Length < 2) return null;
        AppEntry e = null;
        if (t[0] == '>')
        {
            var c = t[1..].Trim();
            if (c.Length == 0) return null;
            e = new AppEntry { Name = c, Target = Path.Combine(Environment.SystemDirectory, "cmd.exe"), Args = "/k " + c, Kind = Loc.T("qs.run.cmd") };
        }
        else if (t.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            e = new AppEntry { Name = t, Target = "explorer.exe", Args = "\"" + t + "\"", Kind = Loc.T("qs.run.path"), IconPath = "explorer.exe" };
        else
        {
            var p = Environment.ExpandEnvironmentVariables(t.Trim('"'));
            bool looksPath = t.Contains('%') || p.Contains('\\') || p.Contains(':');
            if (looksPath && !p.Contains('%') && (Directory.Exists(p) || File.Exists(p)))
                e = new AppEntry { Name = t, Target = p, Kind = Loc.T("qs.run.path") + " · " + p, IconPath = p };
            else if (!looksPath || t.Contains(' '))
            {
                // program + arguments: only when the first word is a real program on the PATH (shutdown, ping, notepad…)
                var (cmd, args) = SplitCommand(t);
                if (args.Length > 0 && FindOnPath(cmd) is string exe)
                    e = new AppEntry { Name = t, Target = exe, Args = args, ExePath = exe, Kind = Loc.T("qs.run.cmd") + " · " + exe, IconPath = exe };
            }
        }
        if (e == null) return null;
        e.Id = "run:" + t;
        e.Name = (e.Kind.StartsWith(Loc.T("qs.run.path")) ? Loc.T("qs.run.path") : Loc.T("qs.run.cmd")) + ": " + e.Name;
        var r = HitRow.FromApp(e);
        r.Icon = "\uE756";   // command glyph until the real icon arrives
        return r;
    }

    static (string cmd, string args) SplitCommand(string t)
    {
        if (t.StartsWith('"')) { int q = t.IndexOf('"', 1); if (q > 0) return (t[1..q], t[(q + 1)..].Trim()); }
        int sp = t.IndexOf(' ');
        return sp < 0 ? (t, "") : (t[..sp], t[(sp + 1)..].Trim());
    }

    static string FindOnPath(string cmd)
    {
        if (cmd.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        var exts = Path.HasExtension(cmd) ? new[] { "" } : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (Path.IsPathRooted(cmd)) return exts.Select(x => cmd + x).FirstOrDefault(File.Exists);
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Prepend(Environment.SystemDirectory);
        foreach (var d in dirs)
            foreach (var x in exts)
            {
                try { var f = Path.Combine(Environment.ExpandEnvironmentVariables(d.Trim()), cmd + x); if (File.Exists(f)) return f; } catch { }
            }
        return null;
    }

    // ---------- pinned apps beside the box (a minimal start menu) ----------

    /// <summary>Turns a pinned key into something LaunchApp can open: an indexed app, or a file / shortcut / game exe.</summary>
    static AppEntry PinEntry(string key)
    {
        if (key.StartsWith("app:", StringComparison.Ordinal))
            return AppIndex.ByKey(key) ?? new AppEntry { Id = key[4..], Name = key[4..] };   // app list not loaded yet: still opens via the Apps folder
        bool exe = key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        return new AppEntry { Id = key, Name = Path.GetFileNameWithoutExtension(key.TrimEnd('\\')) is { Length: > 0 } nm ? nm : key, Target = key, ExePath = exe ? key : null, IconPath = key };
    }

    bool IsPinned(string key) => Pins?.Invoke()?.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) == true;

    void AddPinItem(ContextMenu m, string key, Func<string, string, Action, string, MenuItem> mi)
    {
        if (Pins == null || key == null) return;
        m.Items.Add(new Separator());
        if (IsPinned(key)) m.Items.Add(mi(Loc.T("qs.pin.unpin"), "\uE77A", () => RemovePin(key), null));
        else m.Items.Add(mi(Loc.T("qs.pin.add"), "\uE718", () => AddPin(key, -1), null));
    }

    /// <summary>Adds (or moves) a pin; at = -1 appends. False if the bar is full.</summary>
    bool AddPin(string key, int at)
    {
        var list = Pins?.Invoke();
        if (list == null || string.IsNullOrWhiteSpace(key)) return false;
        int old = list.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (old < 0 && list.Count >= PinMax)
        {
            _info.Text = Loc.F("qs.pin.full", PinMax);
            _results.Visibility = Visibility.Visible;
            return false;
        }
        if (old >= 0) { list.RemoveAt(old); if (at > old) at--; }
        if (at < 0 || at > list.Count) at = list.Count;
        list.Insert(at, key);
        PinsChanged?.Invoke();
        RenderPins();
        return true;
    }

    void RemovePin(string key)
    {
        var list = Pins?.Invoke();
        if (list == null) return;
        list.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        PinsChanged?.Invoke();
        RenderPins();
    }

    void RenderPins()
    {
        _pinH.Children.Clear(); _pinV.Children.Clear();
        var list = Pins?.Invoke() ?? new List<string>();
        for (int i = 0; i < list.Count; i++)
        {
            var el = PinTile(list[i]);
            if (i < PinRow) { el.Margin = new Thickness(8, 0, 0, 0); _pinH.Children.Add(el); }
            else { el.Margin = new Thickness(10, 0, 0, 8); _pinV.Children.Insert(0, el); }   // the column continues upward from the row's last square
        }
        // with pins the box is narrower: the key hints move into the box's tooltip
        _keys.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _boxBorder.ToolTip = list.Count > 0 ? _keys.Text : null;
    }

    FrameworkElement PinTile(string key)
    {
        var a = PinEntry(key);
        var img = new Image { Width = 42, Height = 42, Stretch = Stretch.Uniform,
            // a soft shadow keeps light icons readable on any wallpaper
            Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 1.5, Opacity = 0.6, Color = Colors.Black } };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var glyph = new TextBlock { Text = "\uE71D", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 22, Foreground = B("TextDim"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var g = new Grid();
        g.Children.Add(glyph); g.Children.Add(img);
        void Set(Pic p) { img.Source = p.Image; glyph.Visibility = Visibility.Collapsed; }
        var c = Thumbs.Cached(a.IconSource, 64, false);
        if (c != null) Set(c);
        else
        {
            void Ask() { Thumbs.Unfail(a.IconSource, 64, false); Thumbs.Request(a.IconSource, 64, 64, false, p => Dispatcher.BeginInvoke(() => Set(p))); }
            Ask();
            // a load can fail or be pushed out of the queue while the results load many thumbnails: try again shortly
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            int tries = 0;
            retry.Tick += (s, e) => { if (img.Source != null || ++tries > 4 || !IsVisible) { retry.Stop(); return; } Ask(); };
            retry.Start();
        }
        var b = new Border
        {
            // no box: just the icon; hover shows a faint backdrop and a slight zoom
            Width = 52, Height = 52, CornerRadius = new CornerRadius(12), Background = Brushes.Transparent,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
            Child = g, Cursor = Cursors.Hand, Tag = key, ToolTip = a.Name + "\n" + Loc.T("qs.pin.tip"),
        };
        ToolTipService.SetInitialShowDelay(b, 250);
        void Zoom(double z) { var st = (ScaleTransform)b.RenderTransform; var an = new System.Windows.Media.Animation.DoubleAnimation(z, TimeSpan.FromMilliseconds(110)); st.BeginAnimation(ScaleTransform.ScaleXProperty, an); st.BeginAnimation(ScaleTransform.ScaleYProperty, an); }
        b.MouseEnter += (s, e) => { b.Background = PinHover; Zoom(1.1); };
        b.MouseLeave += (s, e) => { b.Background = Brushes.Transparent; Zoom(1); };
        Point down = default; bool pressed = false;
        b.MouseLeftButtonDown += (s, e) => { down = e.GetPosition(this); pressed = true; e.Handled = true; };
        b.MouseMove += (s, e) =>
        {
            if (!pressed || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - down;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressed = false;
            b.Opacity = 0.45;
            try { DragDrop.DoDragDrop(b, new DataObject(PinFormat, key), DragDropEffects.Move); }
            finally { b.Opacity = 1; }
        };
        b.MouseLeftButtonUp += (s, e) =>
        {
            if (!pressed) return;
            pressed = false;
            e.Handled = true;
            var q = _box.Text;
            HideNow(acted: true);
            LaunchApp?.Invoke(PinEntry(key), q, 0);   // resolved again: the app list may have loaded meanwhile
        };
        b.MouseRightButtonUp += (s, e) => { ShowPinMenu(key, b); e.Handled = true; };
        return b;
    }

    void ShowPinMenu(string key, FrameworkElement target)
    {
        var a = PinEntry(key);
        var m = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.MousePoint };
        MenuItem MI(string text, string glyph, Action act)
        {
            var mi = new MenuItem { Header = text, Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13 } };
            mi.Click += (s, e) => act();
            return mi;
        }
        m.Items.Add(new MenuItem { Header = a.Name, IsEnabled = false });
        m.Items.Add(MI(Loc.T("qs.menu.open"), "\uE8E5", () => { HideNow(acted: true); LaunchApp?.Invoke(PinEntry(key), "", 0); }));
        if (a.ExePath != null) m.Items.Add(MI(Loc.T("qs.menu.admin"), "\uE7EF", () => { HideNow(acted: true); LaunchApp?.Invoke(PinEntry(key), "", 2); }));
        var file = a.ExePath ?? (a.Target != null && (File.Exists(a.Target) || Directory.Exists(a.Target)) ? a.Target : null);
        if (file != null) m.Items.Add(MI(Loc.T("qs.menu.location"), "\uEC50", () => { HideNow(acted: true); FileOps.ShowInExplorer(file); }));
        m.Items.Add(new Separator());
        m.Items.Add(MI(Loc.T("qs.pin.remove"), "\uE74D", () => RemovePin(key)));
        OpenMenu(m);
    }

    const string PinFormat = "TidyPin";

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(PinFormat) ? DragDropEffects.Move
            : e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        // target: the pinned square under the cursor (insert before it), otherwise the end of the list
        int at = -1;
        for (var d = e.OriginalSource as DependencyObject; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is Border { Tag: string k } && (_pinH.Children.Contains((UIElement)d) || _pinV.Children.Contains((UIElement)d)))
            {
                at = Pins?.Invoke()?.FindIndex(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase)) ?? -1;
                // after it: right half in the row, upper half in the column (the column's order runs upward)
                var pos = e.GetPosition((IInputElement)d); var fe = (FrameworkElement)d;
                if (at >= 0 && (_pinH.Children.Contains(fe) ? pos.X > fe.ActualWidth / 2 : pos.Y < fe.ActualHeight / 2)) at++;
                break;
            }
        if (e.Data.GetData(PinFormat) is string key) { AddPin(key, at); return; }
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _dropped = true;
            foreach (var f in files.Where(f => File.Exists(f) || Directory.Exists(f)))
            {
                if (!AddPin(f, at)) break;
                if (at >= 0) at++;
            }
        }
    }

    /// <summary>
    /// Losing focus closes the window, except while the mouse button is held in another window: that may be a file being
    /// dragged in from Explorer or the desktop. The decision waits until the button is released.
    /// </summary>
    void OnDeactivated()
    {
        if (_menuOpen || StayOpen) return;
        if ((GetAsyncKeyState(0x01) & 0x8000) != 0) { _dropped = false; _holdTimer.Start(); return; }
        HideNow();
    }

    void HoldTick()
    {
        if ((GetAsyncKeyState(0x01) & 0x8000) != 0) return;
        _holdTimer.Stop();
        if (IsActive || !IsVisible) return;
        if (_dropped)
        {
            _dropped = false;
            Activate();
            TrayIcon.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            _box.Focus();
        }
        else HideNow();
    }

    // ---------- multiple monitors ----------
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, int flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFO mi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
}
