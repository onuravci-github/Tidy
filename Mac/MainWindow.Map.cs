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
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Tidy;

/// <summary>Disk analysis: the folder tree, the file type / largest file lists and the coloured map.</summary>
public partial class MainWindow
{
    readonly BulkCollection<TreeRow> _rows = new();
    readonly TextBlock ScanTitle = Ui.Text("", 15, weight: FontWeight.SemiBold), ScanSummary = Ui.Text("", 13, "TextDim"), MapInfo = Ui.Text("", 12, "TextDim");
    ListBox TreeList, ExtList, BigList;
    bool _sideBusy;
    readonly TreemapView Map = new();
    ToggleButton _mapChip; StackPanel _reading; readonly ProgressBar _readingBar = new() { Width = 160, IsIndeterminate = true, Maximum = 1, Margin = new Thickness(0, 8, 0, 0) };
    Grid _mapGrid; Control _mapPanel; GridSplitter _mapSplitter; (GridLength list, GridLength map) _mapRows;
    Button _refresh, _up; Button[] _forRows, _forItems;   // what needs a chosen row · one that can be moved or deleted
    string _sort = "size";
    readonly List<(TextBlock t, string key)> _headers = new();

    const string TreeCols = "*,130,92,62,Auto,Auto";
    /// <summary>A cell of the last two columns, files and date; a narrow list leaves them out (App.axaml).</summary>
    static Border Extra(Control c, double width) => new() { Width = width, Child = c, Classes = { "extra" } };

    static T Bind<T>(T c, AvaloniaProperty p, string path) where T : AvaloniaObject { c.Bind(p, new ReflectionBinding(path)); return c; }
    static TextBlock BoundText(string path, double size = 13, string color = "Text", bool right = false, FontWeight weight = default)
    {
        var t = Bind(Ui.Text("", size, color, weight), TextBlock.TextProperty, path);
        if (right) t.HorizontalAlignment = HorizontalAlignment.Right;
        return t;
    }

    /// <summary>The folder of a result, see Ui.PathText.</summary>
    static TextBlock FolderText()
    {
        var t = Ui.PathText(null); t.Bind(TextBlock.TextProperty, new ReflectionBinding("Folder") { Converter = ShortPath.I });
        return Bind(t, ToolTip.TipProperty, "Folder");
    }

    Control BuildMap()
    {
        // toolbar
        var show = _mapChip = Ui.Chip("\uE80A", Loc.T("ui.map.showmap")); show.IsChecked = _settings.ShowMap; Ui.Tip(show, Loc.T("ui.map.showmap.tip"));
        show.Click += (_, _) => ShowMap(show.IsChecked == true);
        Button B(string glyph, string key, Action act, string color = null) => Ui.Button(glyph, Loc.T(key), act, "ghost", Loc.T(key + ".tip"), color);
        ScanTitle.MaxWidth = 280; MapInfo.TextTrimming = TextTrimming.PathSegmentEllipsis; ScanSummary.Margin = new Thickness(12, 0, 16, 0);
        var back = Ui.Button("\uE76B", Loc.T("ui.map.drives"), ShowHome, "nav", Loc.T("ui.map.drives.tip")); back.Margin = new Thickness(0, 0, 14, 0);
        var shorter = new[]
        {
            B("\uE8E5", "ui.map.open", () => { if (Selected(TreeList).FirstOrDefault() is Node n) Files.Open(n.FullPath); }),
            B("\uEC50", "ui.map.explorer", () => { if (Selected(TreeList).FirstOrDefault() is Node n) Files.Reveal(n.FullPath); }),
            B("\uE8DE", "ui.map.move", () => MoveNodes(Selected(TreeList))),
        };
        var delete = B("\uE74D", "ui.map.delete", () => DeleteNodes(Selected(TreeList), false), "Danger"); _refresh = B("\uE72C", "ui.map.refresh", () => RefreshNode(SelectedTreeNode() ?? _viewRoot));
        _forRows = shorter[..2]; _forItems = new[] { shorter[2], delete };
        var bar = Ui.Grid("Auto,Auto,*,Auto", "50", (back, 0, 0), (ScanTitle, 1, 0), (ScanSummary, 2, 0),
            (Ui.Row(0, show, shorter[0], shorter[1], shorter[2], Ui.Divider(4), delete, Ui.Divider(4), _refresh), 3, 0));
        // in a small window these three are icons only, so the size of the disk stays readable
        bar.SizeChanged += (_, e) => { foreach (var b in shorter) ((StackPanel)b.Content).Children[1].IsVisible = e.NewSize.Width >= 1118; };

        // tree
        Button H(string key, string sort, bool right)
        {
            var t = Ui.Text("", 12, "TextDim"); _headers.Add((t, sort));
            var b = new Button { Content = t, Classes = { "ghost" }, Height = 28, HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Padding = new Thickness(right ? 4 : 8, 0) };
            b.Click += (_, _) => { _sort = sort; UpdateHeaders(); RebuildRows(); };
            return b;
        }
        var share = Ui.Text(Loc.T("ui.tree.col.share"), 12, "TextDim", margin: new Thickness(14, 0, 0, 0));
        var pc = Ui.Text("%", 12, "TextDim", margin: new Thickness(0, 0, 10, 0)); pc.HorizontalAlignment = HorizontalAlignment.Right;
        var header = Ui.Grid(TreeCols, "36", (H("name", "name", false), 0, 0), (share, 1, 0), (H("size", "size", true), 2, 0), (pc, 3, 0), (Extra(H("files", "files", true), 92), 4, 0), (Extra(H("date", "date", false), 140), 5, 0));
        header.Margin = new Thickness(6, 0, 12, 0);
        UpdateHeaders();
        TreeList = new ListBox { Focusable = true, ItemsSource = _rows, SelectionMode = SelectionMode.Multiple, ItemTemplate = new FuncDataTemplate<TreeRow>((_, _) => TreeRowView(), true) };
        TreeList.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if ((e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Tag as string == "chevron") is { DataContext: TreeRow r }) { Toggle(r); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        TreeList.DoubleTapped += (_, e) => { if ((e.Source as StyledElement)?.DataContext is TreeRow r) { if (r.CanExpand) Toggle(r); else if (r.Node.IsSmall) Files.Open(r.Node.Parent.FullPath); else Files.Open(r.Node.FullPath); } };
        TreeList.SelectionChanged += (_, _) => { UpdateTools(); if (SelectedTreeNode() is Node n) { SelectOnMap(n); ShowNodeStatus(n); } };
        TreeList.AddHandler(KeyDownEvent, Tree_KeyDown, RoutingStrategies.Tunnel);
        TreeList.ContextRequested += (_, e) => OpenMenu(TreeList, "tree", e);

        // side lists
        ExtList = new ListBox { ItemTemplate = new FuncDataTemplate<ExtRow>((_, _) => ExtRowView(), true) };
        Ui.Tip(ExtList, Loc.T("ui.side.types.tip"));
        ExtList.SelectionMode = SelectionMode.Single | SelectionMode.Toggle;
        ExtList.SelectionChanged += (_, _) => { Map.HighlightExt = ExtList.SelectedItem is ExtRow r ? r.Ext : (ushort)0xFFFF; Map.Rerender(); };
        BigList = new ListBox { Focusable = true, SelectionMode = SelectionMode.Multiple, IsVisible = false, ItemTemplate = new FuncDataTemplate<HitRow>((_, _) => BigRowView(), true) };
        BigList.SelectionChanged += (_, _) => { if (!_sideBusy && BigList.SelectedItem is HitRow h) { RevealInTree(h.Node); ShowNodeStatus(h.Node); } };
        BigList.DoubleTapped += (_, e) => { if ((e.Source as StyledElement)?.DataContext is HitRow h) Files.Open(h.Node.FullPath); };
        BigList.ContextRequested += (_, e) => OpenMenu(BigList, "big", e);
        BigList.AddHandler(KeyDownEvent, (_, e) =>   // before the rows see it: they take Space for selecting
        {
            BackToRow(BigList, e);
            var nodes = Selected(BigList);
            if (e.Key == Key.Enter && !Ui.Cmd(e.KeyModifiers) && nodes.Count > 0) { Files.Open(nodes[0].FullPath); e.Handled = true; }
            else if (CommonKeys(e, nodes)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        var tabs = new[] { Ui.Chip(null, Loc.T("ui.side.types"), "types", "tab"), Ui.Chip(null, Loc.T("ui.side.big"), "big", "tab") };
        Func<object> which = null;
        which = Ui.OneOf(tabs, "types", () => { ExtList.IsVisible = (string)which() == "types"; BigList.IsVisible = !ExtList.IsVisible; });
        var tabBar = Ui.Card(Ui.Grid("*,*", "*", (tabs[0], 0, 0), (tabs[1], 1, 0)), new Thickness(3), 8, "Bg0"); tabBar.Margin = new Thickness(8, 8, 8, 4);
        var side = Ui.Card(Ui.Grid("*", "Auto,*", (tabBar, 0, 0), (ExtList, 0, 1), (BigList, 0, 1)));

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,340") };
        // while a disk is read for the first time the list is empty: say so in the middle of it
        _reading = Ui.Empty("\uEDA2", "", ""); _reading.Children.Add(_readingBar); _reading.IsVisible = false;
        var treeCard = Ui.Card(Ui.Grid("*", "Auto,*", (header, 0, 0), (TreeList, 0, 1), (_reading, 0, 1)));
        treeCard.SizeChanged += (_, e) => treeCard.Classes.Set("narrow", e.NewSize.Width < 740);
        var split = new GridSplitter { Background = Brushes.Transparent, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(split, 1); Grid.SetColumn(side, 2);
        top.Children.Add(treeCard); top.Children.Add(split); top.Children.Add(side);

        // map
        var shaded = Ui.Chip(null, Loc.T("ui.map.cushion")); shaded.IsChecked = Map.Cushion = _settings.Cushion; Ui.Tip(shaded, Loc.T("ui.map.cushion.tip"));
        shaded.Click += (_, _) => { Map.Cushion = _settings.Cushion = shaded.IsChecked == true; _settings.Save(); Map.Rerender(); };
        MapInfo.Margin = new Thickness(12, 0, 16, 0);
        _up = Ui.Button("\uE74A", Loc.T("ui.map.up"), MapUp, "nav", Loc.T("ui.map.up.tip")); _up.Height = 30; Map.RootChanged += () => _up.IsEnabled = CanGoUp;
        _mapPanel = Ui.Grid("Auto,*,Auto", "36,*", (_up, 0, 0), (MapInfo, 1, 0),
            (Ui.Row(12, Ui.Text(Loc.T("ui.map.hint"), 12, "TextFaint"), shaded), 2, 0), (Ui.Card(Map), 0, 1));
        Grid.SetColumnSpan(((Grid)_mapPanel).Children[3], 3);
        Map.NodeClicked += n => { RevealInTree(n); ShowNodeStatus(n); };
        Map.NodeDoubleClicked += n =>
        {
            var cur = Map.Root; if (cur == null) return;
            var step = n; while (step.Parent != null && step.Parent != cur) step = step.Parent;
            if (step.Parent == cur && step.IsDir && step.Children?.Length > 0) FocusMap(step);
            else if (n.IsSmall) Files.Open(n.Parent.FullPath); else if (!n.IsDir) Files.Open(n.FullPath);
        };
        Map.NodeRightClicked += n => { if (n.IsSmall) n = n.Parent; if (n != null) BuildMenu(new List<Node> { n }, "map").Open(Map); };
        Map.HoverChanged += n => MapInfo.Text = n == null ? MapCaption(Map.Root) : $"{Shown(n)}  ·  {Fmt.Size(n.Size)}";

        _mapSplitter = new GridSplitter { Background = Brushes.Transparent, ResizeDirection = GridResizeDirection.Rows };
        _mapGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,8,0.75*"), Margin = new Thickness(16, 0, 16, 12), IsVisible = false };
        Grid.SetRow(top, 1); Grid.SetRow(_mapSplitter, 2); Grid.SetRow(_mapPanel, 3);
        _mapGrid.Children.AddRange(new Control[] { bar, top, _mapSplitter, _mapPanel });
        ApplyMapVisible(); UpdateTools();
        return _mapGrid;
    }

#if LOCAL_TESTS
    public void ShowMapForTest(bool on = true) => ShowMap(on);
    internal void FocusMapForTest(Node n) => FocusMap(n);
    internal TextBlock StatusForTest => Status;
    internal void ReadingForTest() => ShowMapPlaceholder(_drives[0].Root);
    /// <summary>The empty disk page while pretended disks are being read, and one of them was opened.</summary>
    internal void ReadingForTest(DriveCard[] disks, string open) { _drives.AddRange(disks.Except(_drives)); _wantOpen = open; ShowMapPlaceholder(open); UpdateProgress(); }
    internal void ReadForTest(DriveCard[] disks) { _wantOpen = null; foreach (var d in disks) _drives.Remove(d); UpdateProgress(); }
#endif

    /// <summary>The map is there when it is switched on and there is something to draw: while a disk is read, the message about it has the whole page.</summary>
    void ApplyMapVisible()
    {
        bool on = _settings.ShowMap && _viewRoot != null; if (on == _mapPanel.IsVisible) return;
        var rows = _mapGrid.RowDefinitions; if (!on) _mapRows = (rows[1].Height, rows[3].Height);   // as they were dragged
        rows[1].Height = on ? _mapRows.list : GridLength.Star; rows[2].Height = new GridLength(on ? 8 : 0); rows[3].Height = on ? _mapRows.map : new GridLength(0);
        _mapSplitter.IsVisible = _mapPanel.IsVisible = on;
        Map.Enabled = on;
    }

    /// <summary>Greys out what has nothing to act on. The disk itself can be opened, but not moved or deleted.</summary>
    void UpdateTools()
    {
        bool row = false, item = false;
        foreach (var n in TreeList.SelectedItems.OfType<TreeRow>().Select(r => r.Node).Where(n => !n.IsSmall && (n.Flags & NodeFlags.Gone) == 0)) { row = true; if (item = !n.IsRoot && n.Parent != null) break; }
        foreach (var b in _forRows) b.IsEnabled = row;
        foreach (var b in _forItems) b.IsEnabled = item;
        _refresh.IsEnabled = _viewRoot != null; _up.IsEnabled = CanGoUp;
    }

    static Control TreeRowView()
    {
        var chevron = new Border { Tag = "chevron", Width = 24, Height = 28, Background = Brushes.Transparent, Child = Bind(Ui.Icon("", 11, "TextDim"), GlyphIcon.GlyphProperty, "Chevron") };
        var icon = Bind(Bind(Ui.Icon("", 15), GlyphIcon.GlyphProperty, "Icon"), GlyphIcon.BrushProperty, "IconBrush"); icon.Margin = new Thickness(0, 0, 8, 0);
        var name = Bind(BoundText("Name"), TextBlock.ForegroundProperty, "NameBrush");
        var lockIcon = Bind(Ui.Icon("\uE72E", 12, "Io"), IsVisibleProperty, "DeniedVis"); lockIcon.Margin = new Thickness(6, 0, 0, 0); Ui.Tip(lockIcon, Loc.T("ui.tree.denied.tip"));
        var first = Bind(Ui.Grid("Auto,Auto,Auto,Auto", "*", (chevron, 0, 0), (icon, 1, 0), (name, 2, 0), (lockIcon, 3, 0)), MarginProperty, "Indent");
        first.ClipToBounds = true;
        var fill = Bind(Bind(new Border { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) }, WidthProperty, "BarWidth"), Border.BackgroundProperty, "BarBrush");
        var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = Ui.Res("Bg3"), Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center, Child = fill };
        var size = BoundText("SizeText", right: true, weight: FontWeight.SemiBold); var pct = BoundText("PctText", color: "TextDim", right: true); var files = BoundText("FilesText", color: "TextDim", right: true); var date = BoundText("DateText", color: "TextDim");
        size.Margin = pct.Margin = files.Margin = new Thickness(0, 0, 10, 0); date.Margin = new Thickness(8, 0, 0, 0);
        return Ui.Grid(TreeCols, "28", (first, 0, 0), (track, 1, 0), (size, 2, 0), (pct, 3, 0), (Extra(files, 92), 4, 0), (Extra(date, 140), 5, 0));
    }

    static Control ExtRowView()
    {
        var swatch = Bind(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left }, Border.BackgroundProperty, "Swatch");
        var bar = Bind(Bind(new Border { Height = 3, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0.7 }, Border.BackgroundProperty, "Swatch"), WidthProperty, "BarWidth");
        var mid = Ui.Col(4, BoundText("Name"), bar); mid.VerticalAlignment = VerticalAlignment.Center;
        var g = Ui.Grid("20,*,80,68", "36", (swatch, 0, 0), (mid, 1, 0), (BoundText("SizeText", right: true, weight: FontWeight.SemiBold), 2, 0), (BoundText("CountText", 12, "TextFaint", right: true), 3, 0));
        g.Margin = new Thickness(8, 0); return g;
    }

    static Control BigRowView()
    {
        var icon = Bind(Bind(Ui.Icon("", 15), GlyphIcon.GlyphProperty, "Icon"), GlyphIcon.BrushProperty, "IconBrush"); icon.HorizontalAlignment = HorizontalAlignment.Left;
        var mid = Ui.Col(0, BoundText("Name"), FolderText()); mid.VerticalAlignment = VerticalAlignment.Center;
        var g = Ui.Grid("26,*,80", "42", (icon, 0, 0), (mid, 1, 0), (BoundText("SizeText", right: true, weight: FontWeight.SemiBold), 2, 0));
        g.Margin = new Thickness(8, 0); return g;
    }

    void UpdateHeaders() { foreach (var (t, k) in _headers) t.Text = Loc.T("main.col." + k) + (k != _sort ? "" : k == "name" ? " ▴" : " ▾"); }

    void ClearAnalysis()
    {
        _viewRoot = null; _rows.ReplaceAll(Array.Empty<TreeRow>());
        ExtList.ItemsSource = null; BigList.ItemsSource = null; Map.Root = null; MapInfo.Text = "";
        ApplyMapVisible(); UpdateTools();
    }

    void ShowMapPlaceholder(string path)
    {
        ClearAnalysis();
        ShowPage(MapView, "disk");
        SetTitle(Shown(path), path); ToolTip.SetTip(ScanSummary, null);
        ((TextBlock)_reading.Children[2]).Text = Shown(path); _reading.IsVisible = true;
        ShowReading(); Status.Text = WaitsFor is { Queued: true } ? Loc.T("main.drive.queued") : Loc.F("main.status.scanning", Shown(path));
    }

    /// <summary>The disk the empty page waits for. A folder that is read separately has none.</summary>
    DriveCard WaitsFor => _wantOpen == null ? null : DriveOf(_wantOpen);

    /// <summary>What the empty page says: how far its own disk is, never another one that is being read at the same time.</summary>
    void ShowReading()
    {
        if (_viewRoot != null || !MapView.IsVisible) return;
        var d = WaitsFor; bool queued = d is { Queued: true }; var (files, bytes, part) = queued ? default : Progress(d);
        ((TextBlock)_reading.Children[1]).Text = Loc.T(queued ? "main.drive.queued" : "main.drive.scanning");
        ScanSummary.Text = files > 0 ? Loc.P("main.scan.progress", files, Fmt.Count(files), Fmt.Size(bytes), part * 100) : Loc.T(queued ? "main.drive.queued" : "main.scan.scanning");
        _readingBar.IsIndeterminate = files == 0; _readingBar.Value = part;
        if (d is { Queued: false } && Status.Text == Loc.T("main.drive.queued")) Status.Text = Loc.F("main.status.scanning", Shown(_wantOpen));   // its turn has come
    }

    void SetTitle(string name, string path)
    {
        ScanTitle.Text = name; ToolTip.SetTip(ScanTitle, path);
        ScanTitle.TextTrimming = name == ShortPath.Of(path) ? TextTrimming.PathSegmentEllipsis : TextTrimming.CharacterEllipsis;   // of a disk's name the beginning counts
    }

    void ShowAnalysis(Node root, bool show = true, bool focus = true)
    {
        _viewRoot = root; _reading.IsVisible = false; ApplyMapVisible();
        if (show) ShowPage(MapView, "disk");
        SetTitle(Shown(root), root.FullPath);
        UpdateSummary();
        _expanded.Clear(); _expanded.Add(root);
        RebuildRows();
        if (_rows.Count > 0) TreeList.SelectedIndex = 0;
        FocusMap(root);
        UpdateSideLists();
        if (show && focus) FocusList(TreeList);
    }

    /// <summary>The disk on screen was scanned again: the same view with the new data. Open folders, selection and map stay as they were.</summary>
    void SwapAnalysis(Node tree)
    {
        Node Now(Node n) => n == null ? null : n.IsSmall ? Scanner.FindPath(tree, n.Parent?.FullPath ?? "")?.Children?.FirstOrDefault(c => c.IsSmall) : Scanner.FindPath(tree, n.FullPath);
        var root = Now(_viewRoot) ?? tree; var map = Now(Map.Root) ?? root;
        var open = _expanded.Select(Now).Where(n => n is { IsDir: true }).ToList();
        _viewRoot = root; SetTitle(Shown(root), root.FullPath); UpdateSummary();
        _expanded.Clear(); _expanded.Add(root); _expanded.UnionWith(open);
        RebuildRows(Now);
        FocusMap(map);
        UpdateSideLists();
    }

    void UpdateSummary()
    {
        if (_viewRoot is not Node r) return;
        string free = "";
        if (_drives.FirstOrDefault(d => d.Node == r) is DriveCard drive)
        {
            free = " · " + Loc.F("main.summary.free", Fmt.Size(drive.Free));
            if (drive.Used - r.Size > 1L << 30) free += " · " + Loc.F("main.summary.other", Fmt.Size(drive.Used - r.Size));
        }
        ScanSummary.Text = $"{Fmt.Size(r.Size)} · {Loc.P("main.n.files", r.Files, Fmt.Count(r.Files))} · {Loc.P("main.n.folders", r.Dirs, Fmt.Count(r.Dirs))}{free}";
        ToolTip.SetTip(ScanSummary, ScanSummary.Text);   // the end can be cut off in a small window
    }

    // ---------- tree ----------

    IEnumerable<Node> SortedChildren(Node n) => _sort switch
    {
        "name" => (n.Children ?? Node.Empty).OrderBy(c => c.IsDir ? 0 : 1).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
        "files" => (n.Children ?? Node.Empty).OrderByDescending(c => c.Files).ThenByDescending(c => c.Size),
        "date" => (n.Children ?? Node.Empty).OrderByDescending(c => c.LastWrite),
        _ => n.Children ?? Node.Empty,
    };

    void AddRows(List<TreeRow> list, Node n, int depth)
    {
        var row = new TreeRow(n, depth) { Expanded = _expanded.Contains(n) };
        list.Add(row);
        if (row.Expanded) foreach (var c in SortedChildren(n)) AddRows(list, c, depth + 1);
    }

    /// <summary>Fills the tree again; selection, place and keyboard stay. After a new scan, now() tells which node stands for an old one.</summary>
    void RebuildRows(Func<Node, Node> now = null)
    {
        if (_viewRoot == null) return;
        now ??= n => n;
        var selected = new HashSet<Node>(TreeList.SelectedItems.OfType<TreeRow>().Select(r => now(r.Node)));
        var focus = FocusManager.GetFocusedElement() is ListBoxItem { DataContext: TreeRow f } ? now(f.Node) : null;
        var list = new List<TreeRow>(); AddRows(list, _viewRoot, 0);
        ReplaceRows(TreeList, () =>
        {
            _rows.ReplaceAll(list);
            foreach (var r in _rows) if (selected.Contains(r.Node)) TreeList.SelectedItems.Add(r);
        }, () => focus != null && RowOf(focus) is TreeRow r && TreeList.SelectedItems.Contains(r) ? r : null);
        UpdateTools();
    }

    // ---------- the keyboard in lists ----------
    // New rows throw the old ones away, and the keyboard focus with them. The list itself holds it meanwhile (that is why the
    // lists are Focusable), then a row takes it back.

    /// <summary>Runs a change that replaces all rows of a list, and keeps its scroll position and the keyboard.</summary>
    void ReplaceRows(ListBox list, Action change, Func<object> focus)
    {
        var sv = list.FindDescendantOfType<ScrollViewer>(); var off = sv?.Offset ?? default;
        bool had = list.IsKeyboardFocusWithin;
        if (had) list.Focus();
        change();
        if (sv != null) Dispatcher.UIThread.Post(() => sv.Offset = off, DispatcherPriority.Loaded);
        if (had) FocusRowOf(list, focus, scroll: false);
    }

    /// <summary>Hands the keyboard from the list to one of its rows (the selected one if row() has none), unless the user has moved on.</summary>
    static void FocusRowOf(ListBox list, Func<object> row, bool scroll) => Dispatcher.UIThread.Post(() =>
    {
        if (!list.IsFocused || (row() ?? list.SelectedItem) is not { } r) return;
        if (scroll) list.ScrollIntoView(r);
        list.ContainerFromItem(r)?.Focus();
    }, DispatcherPriority.Background);

    void FocusList(ListBox list)
    {
        if (OverlayOpen) return;   // the card on top needs the keyboard; it is given back when it closes
        list.Focus(); FocusRowOf(list, () => null, scroll: true);
    }

    /// <summary>The list holds the keyboard because the selected row is out of view: an arrow key goes on from that row, not from the top.</summary>
    static void BackToRow(ListBox list, KeyEventArgs e)
    {
        if (!list.IsFocused || e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown) || list.SelectedItem is not { } r) return;
        list.ScrollIntoView(r); list.ContainerFromItem(r)?.Focus();
    }

    void Toggle(TreeRow r) { if (r.Expanded) Collapse(r); else Expand(r); }

    void Expand(TreeRow r)
    {
        if (r.Expanded || !r.CanExpand) return;
        _expanded.Add(r.Node); Relist(r.Node);
    }

    void Collapse(TreeRow r)
    {
        if (!r.Expanded) return;
        bool inside = TreeList.SelectedItems.OfType<TreeRow>().Any(x => r.Node.IsAncestorOf(x.Node));
        foreach (var n in _expanded.Where(x => r.Node.IsAncestorOf(x)).ToList()) _expanded.Remove(n);
        _expanded.Remove(r.Node); Relist(inside ? r.Node : null);
    }

    void Relist(Node select)
    {
        RebuildRows();
        if (select != null && TreeList.SelectedItems.Count == 0 && RowOf(select) is TreeRow row) TreeList.SelectedItem = row;
    }

    TreeRow RowOf(Node n) => _rows.FirstOrDefault(r => r.Node == n);

    void RevealInTree(Node n)
    {
        if (_viewRoot == null || n == null || n != _viewRoot && !_viewRoot.IsAncestorOf(n)) return;
        bool added = false;
        for (var p = n.Parent; p != null && p != _viewRoot.Parent; p = p.Parent) added |= _expanded.Add(p);
        if (added) RebuildRows();
        if (RowOf(n) is not TreeRow row) return;
        TreeList.SelectedItems.Clear(); TreeList.SelectedItem = row;
        Dispatcher.UIThread.Post(() => { TreeList.ScrollIntoView(row); if (TreeList.IsKeyboardFocusWithin) TreeList.ContainerFromItem(row)?.Focus(); }, DispatcherPriority.Background);
    }

    Node SelectedTreeNode() => (TreeList.SelectedItem as TreeRow)?.Node;

    void Tree_KeyDown(object s, KeyEventArgs e)
    {
        BackToRow(TreeList, e);
        if (TreeList.SelectedItem is not TreeRow r) return;
        if (e.Key == Key.Right && r.CanExpand && !r.Expanded) { Expand(r); FocusRow(r.Node); e.Handled = true; }
        else if (e.Key == Key.Left && r.Expanded) { Collapse(r); FocusRow(r.Node); e.Handled = true; }
        else if (e.Key == Key.Left && r.Node != _viewRoot && r.Node.Parent != null) { FocusRow(r.Node.Parent); e.Handled = true; }
        else if (e.Key == Key.Enter && !Ui.Cmd(e.KeyModifiers)) { if (r.Node.IsDir) Toggle(r); else if (!r.Node.IsSmall) Files.Open(r.Node.FullPath); e.Handled = true; }
        else if (CommonKeys(e, Selected(TreeList))) e.Handled = true;
    }

    void FocusRow(Node n)
    {
        if (RowOf(n) is not TreeRow row) return;
        TreeList.SelectedItems.Clear(); TreeList.SelectedItem = row; TreeList.ScrollIntoView(row);
        Dispatcher.UIThread.Post(() => TreeList.ContainerFromItem(row)?.Focus(), DispatcherPriority.Background);
    }

    string _nodeStatus;
    void ShowNodeStatus(Node n)
    {
        Status.Text = _nodeStatus = NodeText(n);
        Status.TextTrimming = TextTrimming.PathSegmentEllipsis; ToolTip.SetTip(Status, n.IsSmall ? n.Parent?.FullPath : n.FullPath);
    }

    /// <summary>Nothing is chosen any more: the line at the bottom must not go on about the last file.</summary>
    void ClearNodeStatus() { if (Status.Text == _nodeStatus) Status.Text = ""; }

    string NodeText(Node n) => n.IsSmall
        ? $"{Shown(n)}   ·   {Fmt.Size(n.Size)}   ·   {Loc.T("main.node.small")}"
        : $"{Shown(n)}   ·   {Fmt.Size(n.Size)}   ·   {(n.IsDir ? Loc.P("main.n.files", n.Files, Fmt.Count(n.Files)) : ExtTable.Name(n.Ext) is { Length: > 0 } x ? Loc.F("main.node.extfile", x) : Loc.T("main.node.file"))}   ·   {Fmt.Date(n.LastWrite)}";

    // ---------- map + side lists ----------

    void FocusMap(Node n) { Map.Root = n; MapInfo.Text = MapCaption(n); SelectOnMap(SelectedTreeNode()); }
    bool CanGoUp => Map.Root is { Parent: not null } cur && cur != _viewRoot;
    void MapUp() { if (CanGoUp) FocusMap(Map.Root.Parent); }
    string MapCaption(Node n) => n == null ? "" : $"{Shown(n)}  ·  {Fmt.Size(n.Size)}";
    void SelectOnMap(Node n) => Map.Selected = n == null || n == Map.Root ? null : n;

    async void UpdateSideLists()
    {
        var root = _viewRoot;
        if (root == null) return;
        var res = await Task.Run(() => SideLists.Collect(root));
        if (_viewRoot != root) return;
        ExtList.ItemsSource = SideLists.ExtRows(res);
        var big = res.big.Select(n => HitRow.From(n)).ToList();
        var selected = BigList.SelectedItems.OfType<HitRow>().Select(h => h.Node).ToHashSet();
        var focus = FocusManager.GetFocusedElement() is ListBoxItem { DataContext: HitRow f } ? f.Node : null;
        _sideBusy = true;   // putting the selection back must not move the tree
        try
        {
            ReplaceRows(BigList, () => { BigList.ItemsSource = big; foreach (var h in big) if (selected.Contains(h.Node)) BigList.SelectedItems.Add(h); },
                () => big.FirstOrDefault(h => h.Node == focus));
        }
        finally { _sideBusy = false; }
        Map.HighlightExt = 0xFFFF; Map.Rerender();
        foreach (var r in _rows) r.Refresh();
    }
}
