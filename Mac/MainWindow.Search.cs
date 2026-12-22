using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Tidy;

/// <summary>Search: filters, results and the preview panel.</summary>
public partial class MainWindow
{
    readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(45) };
    ListBox HitList;
    Func<object> _kind, _size, _date, _sortBy;
    Node _scopeNode; TextBlock _scopeText, _resultTitle, _resultInfo;
    StackPanel _empty; readonly StackPanel _apps = Ui.Row(6), _recent = Ui.Row(6);
    List<Avalonia.Controls.Primitives.ToggleButton> _kindChips;
    int _searchSeq;
    string _hitsFor; (string text, bool reveal)? _openWhenFound;   // the words the shown results belong to; Return pressed before they arrived
    // preview
    Border _preview; Image _prevImage, _prevApp; GlyphIcon _prevIcon; TextBlock _prevName, _prevFolder, _prevMeta; HitRow _prevRow;

    static Control Label(string key) { var t = Ui.Text(Loc.T(key), 12, "TextFaint", margin: new Thickness(0, 0, 10, 0)); return t; }

    Control BuildSearch()
    {
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RunSearch(); };
        SearchBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrEmpty(SearchBox.Text) && !SearchView.IsVisible) ShowSearch(false);
            _searchTimer.Stop(); _searchTimer.Start();
        };
        SearchBox.AddHandler(KeyDownEvent, SearchBox_KeyDown, RoutingStrategies.Tunnel);

        var kinds = new List<Avalonia.Controls.Primitives.ToggleButton> { Ui.Chip(null, Loc.T("ui.filter.all"), Kind.All) };
        foreach (var (k, key) in new[] { (Kind.Folder, "folder"), (Kind.Document, "doc"), (Kind.Image, "image"), (Kind.Video, "video"), (Kind.Audio, "audio"), (Kind.Archive, "archive"), (Kind.Program, "program"), (Kind.Code, "code") })
            kinds.Add(Ui.Chip(Kinds.Glyph(k), Loc.T("ui.kind." + key), k));
        _kindChips = kinds; _kind = Ui.OneOf(kinds, Kind.All, RunSearch);
        var sizes = new[] { Ui.Chip(null, Loc.T("ui.filter.all"), 0), Ui.Chip(null, "> 10 MB", 10), Ui.Chip(null, "> 100 MB", 100), Ui.Chip(null, "> 1 GB", 1024) }; _size = Ui.OneOf(sizes, 0, RunSearch);
        var dates = new[] { Ui.Chip(null, Loc.T("ui.filter.all"), 0), Ui.Chip(null, Loc.T("ui.date.today"), 1), Ui.Chip(null, Loc.T("ui.date.week"), 7), Ui.Chip(null, Loc.T("ui.date.month"), 31), Ui.Chip(null, Loc.T("ui.date.year"), 365) }; _date = Ui.OneOf(dates, 0, RunSearch);
        var sorts = new[] { Ui.Chip(null, Loc.T("ui.sort.best"), "score"), Ui.Chip(null, Loc.T("ui.sort.size"), "size"), Ui.Chip(null, Loc.T("ui.sort.date"), "date"), Ui.Chip(null, Loc.T("ui.sort.name"), "name") }; _sortBy = Ui.OneOf(sorts, "score", RunSearch);
        _scopeText = new TextBlock { Text = Loc.T("ui.scope.all"), MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var scope = new Button { Height = 30, Content = Ui.Row(8, Ui.Icon("\uE8B7", 13, "TextDim"), _scopeText, Ui.Icon("\uE70D", 11)) }; Ui.Tip(scope, Loc.T("ui.scope.tip"));
        scope.Click += (_, _) => ScopeMenu(scope);

        static StackPanel Group(string label, IEnumerable<Control> what) => Ui.Row(0, what.Prepend(Label(label)).ToArray());
        var filters = Ui.Col(8, Group("ui.filter.kind", kinds), Ui.Groups(Group("ui.filter.size", sizes), Group("ui.filter.date", dates), Group("ui.filter.where", new[] { scope })));

        _resultTitle = Ui.Text("", 15, weight: FontWeight.SemiBold); _resultInfo = Ui.Text("", 13, "TextDim");
        var head = Ui.Grid("*,Auto", "Auto", (Ui.Row(14, _resultTitle, _resultInfo, _recent, _apps), 0, 0), (Ui.Row(0, new[] { Label("ui.sort.label") }.Concat(sorts).ToArray()), 1, 0)); head.Margin = new Thickness(0, 14, 0, 8);

        HitList = new ListBox { Focusable = true, SelectionMode = SelectionMode.Multiple, ItemTemplate = new FuncDataTemplate<HitRow>((_, _) => HitRowView(), true) };
        HitList.DoubleTapped += (_, e) => { if ((e.Source as StyledElement)?.DataContext is HitRow h) OpenHit(h.Node, false); };
        HitList.AddHandler(KeyDownEvent, HitList_KeyDown, RoutingStrategies.Tunnel);
        HitList.SelectionChanged += (_, _) => { if (HitList.SelectedItem is HitRow h) ShowNodeStatus(h.Node); UpdatePreview(); };
        HitList.ContextRequested += (_, e) => OpenMenu(HitList, "search", e);
        _empty = Ui.Empty("\uE721", "", ""); _empty.IsVisible = false;

        // preview panel
        _prevImage = new Image { Stretch = Stretch.Uniform }; _prevIcon = Ui.Icon("", 72); _prevApp = new Image { Width = 128, Height = 128 };
        _prevName = Ui.Text("", 15, weight: FontWeight.SemiBold, wrap: true); _prevFolder = Ui.Text("", 12, "TextFaint", wrap: true); _prevMeta = Ui.Text("", 12, "TextDim", wrap: true); _prevMeta.LineHeight = 20;
        _prevName.MaxLines = 3; _prevFolder.MaxLines = 3; _prevName.TextTrimming = _prevFolder.TextTrimming = TextTrimming.CharacterEllipsis;
        var open = Ui.Button(null, Loc.T("ui.preview.open"), () => { if (_prevRow != null) OpenHit(_prevRow.Node, false); }, "accent", Loc.T("ui.preview.open.tip"));
        var show = Ui.Button(null, Loc.T("ui.preview.reveal"), () => { if (_prevRow != null) OpenHit(_prevRow.Node, true); }, tip: Loc.T("ui.preview.reveal.tip"));
        open.HorizontalAlignment = show.HorizontalAlignment = HorizontalAlignment.Stretch;
        // icons get smaller with the picture area, pictures fill it
        var pic = Ui.Card(new Panel { Children = { new Viewbox { StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(0, 8), Child = new Panel { Children = { _prevIcon, _prevApp } } }, _prevImage } }, radius: 8, bg: "Bg2");
        _preview = Ui.Card(new PreviewPanel(pic, Ui.Col(6, _prevName, _prevFolder, new Border { Height = 1, Background = Ui.Res("Line"), Margin = new Thickness(0, 6) }, _prevMeta), Ui.Grid("*,8,*", "Auto", (open, 0, 0), (show, 2, 0))), new Thickness(16));
        _preview.Width = 340; _preview.Margin = new Thickness(12, 0, 0, 0); _preview.IsVisible = false;

        var page = Ui.Grid("*,Auto", "Auto,Auto,*", (filters, 0, 0), (head, 0, 1), (Ui.Card(new Panel { Children = { HitList, _empty } }), 0, 2), (_preview, 1, 2));
        Grid.SetColumnSpan(filters, 2); Grid.SetColumnSpan(head, 2);
        page.Margin = new Thickness(16, 8, 16, 12); page.IsVisible = false;
        page.SizeChanged += (_, _) => UpdatePreview();
        ReadApps(); FitScreen();
        return page;
    }

    /// <summary>The usual width is larger than the screen of a small MacBook; the preview on the right would be outside.</summary>
    void FitScreen()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea is not { Width: > 0, Height: > 0 } r) return;
        double k = DesktopScaling, w = r.Width / k, h = r.Height / k;
        if (IsVisible && WindowState != WindowState.Normal || Width <= w && Height <= h) return;
        Width = Math.Max(MinWidth, Math.Min(Width, w)); Height = Math.Max(MinHeight, Math.Min(Height, h));
        if (IsVisible) Position = new PixelPoint(r.X + (int)((r.Width - Width * k) / 2), r.Y + (int)Math.Max(0, (r.Height - Height * k) / 2));
    }

    static Control HitRowView()
    {
        var glyph = Bind(Bind(Bind(Ui.Icon("", 18), GlyphIcon.GlyphProperty, "Icon"), GlyphIcon.BrushProperty, "IconBrush"), IsVisibleProperty, "GlyphVisibility");
        var thumb = Bind(new Image { Stretch = Stretch.UniformToFill }, Image.SourceProperty, "Thumb"); var app = Bind(new Image(), Image.SourceProperty, "AppIcon");
        // a picture with clear parts must not show the drawn icon behind it, and a Finder icon needs no coloured box
        thumb.PropertyChanged += (_, e) => { if (e.Property == Image.SourceProperty) glyph.Opacity = thumb.Source == null ? 1 : 0; };
        var back = Bind(new Border(), Border.BackgroundProperty, "IconBg"); app.PropertyChanged += (_, e) => { if (e.Property == Image.SourceProperty) back.IsVisible = app.Source == null; };
        var box = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(8), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Child = new Panel { Children = { back, glyph, thumb, app } } };
        box.DataContextChanged += (_, _) => { if (box.DataContext is HitRow r) Thumbs.Ask(r); };
        var name = new TextBlock { FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines = new InlineCollection { Bind(new Run(), Run.TextProperty, "Pre"), Bind(new Run { Foreground = new SolidColorBrush(Color.Parse("#B8AEFF")), FontWeight = FontWeight.SemiBold, Background = Ui.Res("AccentSoft") }, Run.TextProperty, "Mid"), Bind(new Run(), Run.TextProperty, "Post") };
        var mid = Ui.Col(2, name, FolderText()); mid.VerticalAlignment = VerticalAlignment.Center; mid.Margin = new Thickness(4, 0, 16, 0);
        var date = BoundText("DateText", 12, "TextDim"); date.Margin = new Thickness(16, 0, 0, 0);
        var g = Ui.Grid("48,*,136,88,128", "52", (box, 0, 0), (mid, 1, 0), (BoundText("KindText", 12, "TextDim"), 2, 0), (BoundText("SizeText", right: true, weight: FontWeight.SemiBold), 3, 0), (date, 4, 0));
        g.Margin = new Thickness(8, 0); return g;
    }

    void ShowSearch(bool focus)
    {
        ShowPage(SearchView, "search");
        if (focus) Dispatcher.UIThread.Post(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
        RunSearch();
    }

    public (SearchIndex index, bool ready) Index => (_index, _indexReady);

    void SearchBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = ""; else ShowLaunch(); e.Handled = true; }
        else if (e.Key == Key.Down && HitList.ItemCount > 0) { HitList.SelectedIndex = Math.Min(1, HitList.ItemCount - 1); HitList.ContainerFromIndex(HitList.SelectedIndex)?.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && SearchView.IsVisible)
        {
            var text = SearchBox.Text ?? ""; e.Handled = true;
            // typed faster than the search: the list still shows the results of the words before
            if (text != _hitsFor) { _openWhenFound = (text, Ui.Cmd(e.KeyModifiers)); _searchTimer.Stop(); RunSearch(); }
            else if ((HitList.SelectedItem ?? HitList.Items.FirstOrDefault()) is HitRow h) OpenHit(h.Node, Ui.Cmd(e.KeyModifiers));
        }
    }

    void HitList_KeyDown(object s, KeyEventArgs e)
    {
        BackToRow(HitList, e);
        var nodes = Selected(HitList);
        if (e.Key == Key.Enter && nodes.Count > 0) { OpenHit(nodes[0], Ui.Cmd(e.KeyModifiers)); e.Handled = true; }
        else if (e.Key == Key.Up && HitList.SelectedIndex <= 0 || e.Key == Key.Escape) { SearchBox.Focus(); e.Handled = true; }
        else if (CommonKeys(e, nodes)) e.Handled = true;
    }

    void ScopeMenu(Control at)
    {
        KeepScope();
        // a drop-down list: right below its button, with a check at the current choice
        var m = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 4 }; bool marked = false;
        void Add(Node n, string label, string text = null) { bool on = n == _scopeNode && !marked; marked |= on; m.Items.Add(Ui.Menu(text ?? label, on ? "\uE73E" : null, () => SetScope(n, label))); }
        Add(null, Loc.T("main.scope.all"));
        foreach (var d in _drives.Where(d => d.Node != null)) Add(d.Node, d.Title);
        if (SelectedTreeNode() is Node sel && (sel.IsDir ? sel : sel.Parent) is Node dir) Add(dir, DiskName(dir) ?? dir.Name, Loc.F("main.scope.mapfolder", DiskName(dir) ?? dir.Name));
        if (!marked) Add(_scopeNode, _scopeText.Text);   // a folder chosen earlier
        m.Items.Add(new Separator());
        m.Items.Add(Ui.Menu(Loc.T("main.scope.pick"), null, async () =>
        {
            var p = await ChooseFolder(Loc.T("main.scope.pick.title")); if (p == null) return;
            if (FindAnywhere(Scanner.NormalizeRoot(p)) is Node n) SetScope(n, DiskName(n) ?? n.Name); else await Tell(Loc.T("main.scope.notfound.title"), Loc.T("main.scope.notfound.text"));
        }));
#if LOCAL_TESTS
        ScopeMenuForTest = m;
#endif
        m.Open(at);
    }

#if LOCAL_TESTS
    internal ContextMenu ScopeMenuForTest;
#endif

    void SetScope(Node n, string label) { _scopeNode = n; _scopeText.Text = label; RunSearch(); }

    /// <summary>A new scan replaces the nodes: the chosen place is looked up again. If it is gone, the search is everywhere, and the button says so.</summary>
    void KeepScope()
    {
        if (_scopeNode == null || (_scopeNode.Flags & NodeFlags.Gone) == 0) return;
        if ((_scopeNode = FindAnywhere(_scopeNode.FullPath)) == null) _scopeText.Text = Loc.T("main.scope.all");
    }

    async void RunSearch()
    {
        if (HitList == null || !SearchView.IsVisible) return;
        string text = SearchBox.Text ?? "";
        var q = SearchQuery.Parse(text);
        if (q.Kind == Kind.All) q.Kind = (Kind)_kind();
        if (q.MinSize < 0 && (int)_size() is int mb and > 0) q.MinSize = (long)mb << 20;
        if ((int)_date() is int days and > 0)
        {
            var t = DateTime.Today;
            var since = days switch { 1 => t, 7 => t.AddDays(-(((int)t.DayOfWeek + 6) % 7)), 31 => new DateTime(t.Year, t.Month, 1), _ => new DateTime(t.Year, 1, 1) };
            q.MinDate = since.ToUniversalTime().Ticks;
        }
        KeepScope(); if (_scopeNode != null) q.Scope = _scopeNode;
        bool blank = q.IsEmpty;

        _recent.Children.Clear(); _apps.Children.Clear();
        if (text.Trim().Length == 0 && _settings.Recent.Count > 0)
        {
            _recent.Children.Add(Ui.Text(Loc.T("main.search.recent"), 12, "TextFaint"));
            foreach (var r in _settings.Recent.Take(5)) { var b = Ui.Button(null, r, () => { SearchBox.Text = r; SearchBox.Focus(); }); b.Height = 28; _recent.Children.Add(b); }
        }
        if (!blank && !q.HasFilter)
            foreach (var (a, _, _, _) in FindApps(text, 4)) _apps.Children.Add(AppButton(a, text));

        if (!_indexReady) { HitList.ItemsSource = null; _hitsFor = null; _openWhenFound = null; _resultTitle.Text = Loc.T(blank ? "main.search.recentchanged" : "main.search.results"); _resultInfo.Text = ""; ShowEmpty("main.search.notready.title", "main.search.notready.text"); ClearNodeStatus(); return; }
        int seq = ++_searchSeq; var idx = _index; var sw = Stopwatch.StartNew();
        var (hits, total, fuzzy, similar) = await Task.Run(() => { var r = idx.Query(q, 500, out int t, out bool f, out int sim); return (r, t, f, sim); });
        if (seq != _searchSeq) return;
        IEnumerable<SearchHit> ordered = (string)_sortBy() switch
        {
            "size" => hits.OrderBy(h => h.Fuzzy).ThenByDescending(h => h.Node.Size), "date" => hits.OrderBy(h => h.Fuzzy).ThenByDescending(h => h.Node.LastWrite),
            "name" => hits.OrderBy(h => h.Fuzzy).ThenBy(h => h.Node.Name, StringComparer.CurrentCultureIgnoreCase), _ => hits,
        };
        var rows = ordered.Select(h => HitRow.From(h.Node, h.Score, h.MatchPos, h.MatchLen)).ToList();
        // the user is in the list (a file was deleted, another sorting…): stay on the same file, or on the one that took its place
        bool had = HitList.IsKeyboardFocusWithin; int at = HitList.SelectedIndex, pick = 0;
        if (had && HitList.SelectedItem is HitRow { Node: var cur })
        {
            pick = rows.FindIndex(r => r.Node == cur);
            if (pick < 0) pick = text == _hitsFor && (cur.Flags & NodeFlags.Gone) != 0 ? Math.Min(at, rows.Count - 1) : 0;
        }
        if (had) HitList.Focus();
        HitList.ItemsSource = rows; _hitsFor = text;
        if (rows.Count > 0) { HitList.SelectedIndex = pick; HitList.ScrollIntoView(pick); if (had) FocusRowOf(HitList, () => null, scroll: true); }
        _resultTitle.Text = Loc.T(blank ? (q.HasFilter ? "main.search.filtered" : "main.search.recentchanged") : "main.search.results");
        string info = Loc.P("main.search.info", total, Fmt.Count(total), sw.ElapsedMilliseconds);
        if (total > rows.Count) info += " · " + Loc.F("main.search.top", rows.Count);
        if (fuzzy) info += " · " + Loc.T("main.search.fuzzy"); else if (similar > 0) info += " · " + Loc.P("main.search.similar", similar, similar);
        _resultInfo.Text = info;
        if (_openWhenFound is { } w) { _openWhenFound = null; if (rows.Count > 0 && w.text == text && SearchBox.Text == text && SearchView.IsVisible) OpenHit(rows[0].Node, w.reveal); }
        if (rows.Count == 0) ClearNodeStatus();
        if (rows.Count == 0) ShowEmpty(_apps.Children.Count > 0 ? "main.search.nofiles" : "main.search.none", _apps.Children.Count > 0 ? "main.search.none.apps" : q.HasFilter ? "main.search.none.filtered" : "main.search.none.text"); else _empty.IsVisible = false;
        UpdatePreview();
    }

    Button AppButton(AppEntry a, string text)
    {
        var icon = new Image { Width = 18, Height = 18, IsVisible = false }; var glyph = Ui.Icon("\uE71D", 14);
        var words = new TextBlock { Text = a.Name + (a.Running ? " · " + Loc.T("quick.app.running") : ""), VerticalAlignment = VerticalAlignment.Center };
        var b = new Button { Height = 28, Padding = new Thickness(8, 0), Content = Ui.Row(7, new Panel { Children = { glyph, icon } }, words) }; Ui.Tip(b, a.Path);
        Thumbs.Icon(a.Path, p => { if (p == null) return; icon.Source = p.Image; icon.IsVisible = true; glyph.IsVisible = false; });
        b.Click += (_, _) => { Files.Open(a.Path); RememberOpened(a.Path, text); };
        return b;
    }

    void ShowEmpty(string title, string text) { _empty.IsVisible = true; ((TextBlock)_empty.Children[1]).Text = Loc.T(title); ((TextBlock)_empty.Children[2]).Text = Loc.T(text); }

    void OpenHit(Node n, bool reveal) { Remember(n); if (reveal) Files.Reveal(n.FullPath); else Files.Open(n.FullPath); }

    public void Remember(Node n) => RememberOpened(n.FullPath, SearchBox.Text ?? "");

    async void UpdatePreview()
    {
        var h = HitList.SelectedItem as HitRow;
        // it also fits beside the list in the smallest window (1000 wide); there it is a little narrower
        double room = SearchView.Bounds.Width;
        _preview.IsVisible = h != null && room >= 940;
        _preview.Width = Math.Clamp(Math.Round(room * 0.28 / 8) * 8, 300, 420);
        if (h == null || !_preview.IsVisible) { _prevRow = null; return; }
        if (h == _prevRow) return;
        _prevRow = h; var n = h.Node;
        _prevName.Text = n.Name; _prevFolder.Text = ShortPath.Of(h.Folder); ToolTip.SetTip(_prevFolder, h.Folder);
        string kind = n.IsDir ? Loc.T("preview.folder") : ExtTable.Name(n.Ext) is { Length: > 0 } ext ? Loc.F("preview.extfile", ext.ToUpperInvariant()) : Loc.T("preview.file");
        _prevMeta.Text = n.IsDir ? Loc.P("preview.meta.dir", n.Files, kind, Fmt.Size(n.Size), Fmt.Count(n.Files), Fmt.Date(n.LastWrite)) : Loc.F("preview.meta.file", kind, Fmt.Size(n.Size), Fmt.Date(n.LastWrite));
        _prevIcon.Glyph = h.Icon; _prevIcon.Brush = h.IconBrush;
        ShowPicture(h.Thumb as Bitmap, h.AppIcon as Bitmap);   // what the row already has, until the large one is there
        var pic = await Thumbs.Large(n);
        if (_prevRow == h && pic != null) ShowPicture(pic.IsIcon ? null : pic.Image, pic.IsIcon ? pic.Image : null);
    }

    /// <summary>
    /// Picture, words and buttons below each other. The words and the buttons always have their own room; the picture gets what they
    /// leave, 260 at most, so in a low window it is smaller.
    /// </summary>
    internal sealed class PreviewPanel : Panel
    {
        const double Tall = 260, Low = 60, Gap = 16;
        readonly Control _pic, _words, _buttons; double _height;
        public PreviewPanel(Control pic, Control words, Control buttons) { _pic = pic; _words = words; _buttons = buttons; words.ClipToBounds = true; Children.AddRange(new[] { pic, words, buttons }); }

        protected override Size MeasureOverride(Size room)
        {
            _words.Measure(new Size(room.Width, double.PositiveInfinity)); _buttons.Measure(new Size(room.Width, double.PositiveInfinity));
            double rest = _words.DesiredSize.Height + _buttons.DesiredSize.Height + 2 * Gap; _height = Math.Clamp(room.Height - rest, Low, Tall);
            _pic.Measure(new Size(room.Width, _height)); return new Size(0, Math.Min(room.Height, rest + _height));
        }

        protected override Size ArrangeOverride(Size size)
        {
            double below = size.Height - _buttons.DesiredSize.Height, top = _height + Gap;
            _pic.Arrange(new Rect(0, 0, size.Width, _height)); _words.Arrange(new Rect(0, top, size.Width, Math.Max(0, Math.Min(_words.DesiredSize.Height, below - Gap - top)))); _buttons.Arrange(new Rect(0, below, size.Width, _buttons.DesiredSize.Height));
            return size;
        }
    }

    void ShowPicture(Bitmap picture, Bitmap icon) { _prevImage.Source = picture; _prevApp.Source = picture == null ? icon : null; _prevIcon.IsVisible = picture == null && icon == null; }
}
