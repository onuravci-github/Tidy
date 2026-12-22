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
    List<AppEntry> _allApps = new();
    int _searchSeq;
    string _hitsFor; (string text, bool reveal)? _openWhenFound;   // the words the shown results belong to; Return pressed before they arrived
    // preview
    Border _preview; Image _prevImage; GlyphIcon _prevIcon; TextBlock _prevName, _prevFolder, _prevMeta; HitRow _prevRow;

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
        _kind = Ui.OneOf(kinds, Kind.All, RunSearch);
        var sizes = new[] { Ui.Chip(null, Loc.T("ui.filter.all"), 0), Ui.Chip(null, "> 10 MB", 10), Ui.Chip(null, "> 100 MB", 100), Ui.Chip(null, "> 1 GB", 1024) }; _size = Ui.OneOf(sizes, 0, RunSearch);
        var dates = new[] { Ui.Chip(null, Loc.T("ui.filter.all"), 0), Ui.Chip(null, Loc.T("ui.date.today"), 1), Ui.Chip(null, Loc.T("ui.date.week"), 7), Ui.Chip(null, Loc.T("ui.date.month"), 31), Ui.Chip(null, Loc.T("ui.date.year"), 365) }; _date = Ui.OneOf(dates, 0, RunSearch);
        var sorts = new[] { Ui.Chip(null, Loc.T("ui.sort.best"), "score"), Ui.Chip(null, Loc.T("ui.sort.size"), "size"), Ui.Chip(null, Loc.T("ui.sort.date"), "date"), Ui.Chip(null, Loc.T("ui.sort.name"), "name") }; _sortBy = Ui.OneOf(sorts, "score", RunSearch);
        _scopeText = new TextBlock { LineHeight = 18, Text = Loc.T("ui.scope.all"), MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var scope = new Button { Height = 30, Content = Ui.Row(8, Ui.Icon("\uE8B7", 13, "TextDim"), _scopeText, Ui.Icon("\uE70D", 9)) }; Ui.Tip(scope, Loc.T("ui.scope.tip"));
        scope.Click += (_, _) => ScopeMenu(scope);

        static WrapPanel Wrap(params IEnumerable<Control>[] groups) { var w = new WrapPanel(); foreach (var g in groups) foreach (var c in g) w.Children.Add(c); return w; }
        var filters = Ui.Col(8, Wrap(new[] { Label("ui.filter.kind") }, kinds), Wrap(new[] { Label("ui.filter.size") }, sizes, new Control[] { Ui.Divider(), Label("ui.filter.date") }, dates, new Control[] { Ui.Divider(), Label("ui.filter.where"), scope }));

        _resultTitle = Ui.Text("", 15, weight: FontWeight.SemiBold); _resultInfo = Ui.Text("", 13, "TextDim");
        var head = Ui.Grid("*,Auto", "Auto", (Ui.Row(14, _resultTitle, _resultInfo, _recent, _apps), 0, 0), (Ui.Row(0, new[] { Label("ui.sort.label") }.Concat(sorts).ToArray()), 1, 0)); head.Margin = new Thickness(0, 14, 0, 8);

        HitList = new ListBox { Focusable = true, SelectionMode = SelectionMode.Multiple, ItemTemplate = new FuncDataTemplate<HitRow>((_, _) => HitRowView(), true) };
        HitList.DoubleTapped += (_, e) => { if ((e.Source as StyledElement)?.DataContext is HitRow h) OpenHit(h.Node, false); };
        HitList.AddHandler(KeyDownEvent, HitList_KeyDown, RoutingStrategies.Tunnel);
        HitList.SelectionChanged += (_, _) => { if (HitList.SelectedItem is HitRow h) ShowNodeStatus(h.Node); UpdatePreview(); };
        HitList.ContextRequested += (_, e) => OpenMenu(HitList, "search", e);
        _empty = Ui.Empty("\uE721", "", ""); _empty.IsVisible = false;

        // preview panel
        _prevImage = new Image { Stretch = Stretch.Uniform }; _prevIcon = Ui.Icon("", 72);
        _prevName = Ui.Text("", 15, weight: FontWeight.SemiBold, wrap: true); _prevFolder = Ui.Text("", 12, "TextFaint", wrap: true); _prevMeta = Ui.Text("", 12, "TextDim", wrap: true); _prevMeta.LineHeight = 20;
        _prevName.MaxLines = 3; _prevFolder.MaxLines = 3;
        var open = Ui.Button(null, Loc.T("ui.preview.open"), () => { if (_prevRow != null) OpenHit(_prevRow.Node, false); }, "accent", Loc.T("ui.preview.open.tip"));
        var show = Ui.Button(null, Loc.T("ui.preview.reveal"), () => { if (_prevRow != null) OpenHit(_prevRow.Node, true); }, tip: Loc.T("ui.preview.reveal.tip"));
        open.HorizontalAlignment = show.HorizontalAlignment = HorizontalAlignment.Stretch;
        var pic = Ui.Card(new Panel { Children = { _prevIcon, _prevImage } }, radius: 8, bg: "Bg2"); pic.Height = 260;
        _preview = Ui.Card(Ui.Grid("*", "Auto,*,Auto", (pic, 0, 0), (Ui.Col(6, _prevName, _prevFolder, new Border { Height = 1, Background = Ui.Res("Line"), Margin = new Thickness(0, 6) }, _prevMeta), 0, 1), (Ui.Grid("*,8,*", "Auto", (open, 0, 0), (show, 2, 0)), 0, 2)), new Thickness(16));
        ((Control)((Grid)_preview.Child).Children[1]).Margin = new Thickness(0, 16, 0, 0);
        _preview.Width = 340; _preview.Margin = new Thickness(12, 0, 0, 0); _preview.IsVisible = false;

        var page = Ui.Grid("*,Auto", "Auto,Auto,*", (filters, 0, 0), (head, 0, 1), (Ui.Card(new Panel { Children = { HitList, _empty } }), 0, 2), (_preview, 1, 2));
        Grid.SetColumnSpan(filters, 2); Grid.SetColumnSpan(head, 2);
        page.Margin = new Thickness(16, 8, 16, 12); page.IsVisible = false;
        page.SizeChanged += (_, _) => UpdatePreview();
        Task.Run(() => AppEntry.List(true)).ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() => _allApps = t.Result); });
        return page;
    }

    static Control HitRowView()
    {
        var glyph = Bind(Bind(Bind(Ui.Icon("", 18), GlyphIcon.GlyphProperty, "Icon"), GlyphIcon.BrushProperty, "IconBrush"), IsVisibleProperty, "GlyphVisibility");
        var thumb = Bind(new Image { Stretch = Stretch.UniformToFill }, Image.SourceProperty, "Thumb");
        var box = Bind(new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(8), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Child = new Panel { Children = { glyph, thumb } } }, Border.BackgroundProperty, "IconBg");
        box.DataContextChanged += (_, _) => { if (box.DataContext is HitRow r) Thumbs.Ask(r); };
        var name = new TextBlock { FontSize = 13.5, LineHeight = 19, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines = new InlineCollection { Bind(new Run(), Run.TextProperty, "Pre"), Bind(new Run { Foreground = new SolidColorBrush(Color.Parse("#B8AEFF")), FontWeight = FontWeight.SemiBold, Background = Ui.Res("AccentSoft") }, Run.TextProperty, "Mid"), Bind(new Run(), Run.TextProperty, "Post") };
        var mid = Ui.Col(2, name, BoundText("Folder", 12, "TextFaint")); mid.VerticalAlignment = VerticalAlignment.Center; mid.Margin = new Thickness(4, 0, 16, 0);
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

    /// <summary>From the quick search window: the same words in the big one.</summary>
    public void SearchFor(string text) { BringToFront(); SearchBox.Text = text; ShowSearch(true); }
    public (SearchIndex index, bool ready) Index => (_index, _indexReady);
    public List<AppEntry> Apps => _allApps;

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
        var m = new ContextMenu();
        m.Items.Add(Ui.Menu(Loc.T("main.scope.all"), "\uE8CC", () => SetScope(null, Loc.T("main.scope.all"))));
        foreach (var d in _drives.Where(d => d.Node != null)) m.Items.Add(Ui.Menu(d.Title, "\uEDA2", () => SetScope(d.Node, d.Title)));
        if (SelectedTreeNode() is Node sel && (sel.IsDir ? sel : sel.Parent) is Node dir) m.Items.Add(Ui.Menu(Loc.F("main.scope.mapfolder", dir.Name), "\uE8B7", () => SetScope(dir, dir.Name)));
        m.Items.Add(new Separator());
        m.Items.Add(Ui.Menu(Loc.T("main.scope.pick"), "\uE838", async () =>
        {
            var p = await ChooseFolder(Loc.T("main.scope.pick.title")); if (p == null) return;
            if (FindAnywhere(Scanner.NormalizeRoot(p)) is Node n) SetScope(n, n.Name); else await Tell(Loc.T("main.scope.notfound.title"), Loc.T("main.scope.notfound.text"));
        }));
        m.Open(at);
    }

    void SetScope(Node n, string label) { _scopeNode = n; _scopeText.Text = label; RunSearch(); }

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
        if (_scopeNode != null && (_scopeNode.Flags & NodeFlags.Gone) == 0) q.Scope = _scopeNode;
        bool blank = q.IsEmpty;

        _recent.Children.Clear(); _apps.Children.Clear();
        if (text.Trim().Length == 0 && _settings.Recent.Count > 0)
        {
            _recent.Children.Add(Ui.Text(Loc.T("main.search.recent"), 12, "TextFaint"));
            foreach (var r in _settings.Recent.Take(5)) { var b = Ui.Button(null, r, () => { SearchBox.Text = r; SearchBox.Focus(); }); b.Height = 26; b.FontSize = 12; _recent.Children.Add(b); }
        }
        if (!blank && !q.HasFilter)
            foreach (var a in MatchApps(text, 4)) { var b = Ui.Button("\uE71D", a.Name, () => Files.Open(a.Path)); b.Height = 26; b.FontSize = 12; _apps.Children.Add(b); }

        if (!_indexReady) { HitList.ItemsSource = null; _hitsFor = null; _openWhenFound = null; _resultTitle.Text = Loc.T(blank ? "main.search.recentchanged" : "main.search.results"); _resultInfo.Text = ""; ShowEmpty("main.search.notready.title", "main.search.notready.text"); return; }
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
        if (rows.Count == 0) ShowEmpty(_apps.Children.Count > 0 ? "main.search.nofiles" : "main.search.none", _apps.Children.Count > 0 ? "main.search.none.apps" : q.HasFilter ? "main.search.none.filtered" : "main.search.none.text"); else _empty.IsVisible = false;
        UpdatePreview();
    }

    /// <summary>Apps whose name has every typed word.</summary>
    public IEnumerable<AppEntry> MatchApps(string text, int max)
    {
        var words = Fold.Str(text.Trim()).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return Array.Empty<AppEntry>();
        return _allApps.Select(a => (a, n: Fold.Str(a.Name))).Where(x => words.All(w => (" " + x.n).Contains(" " + w))).OrderBy(x => x.n.StartsWith(words[0]) ? 0 : 1).ThenBy(x => x.n.Length).Take(max).Select(x => x.a);
    }

    void ShowEmpty(string title, string text) { _empty.IsVisible = true; ((TextBlock)_empty.Children[1]).Text = Loc.T(title); ((TextBlock)_empty.Children[2]).Text = Loc.T(text); }

    void OpenHit(Node n, bool reveal) { Remember(n); if (reveal) Files.Reveal(n.FullPath); else Files.Open(n.FullPath); }

    public void Remember(Node n)
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) _settings.AddRecent(SearchBox.Text);
        _settings.AddFavored(n.FullPath); _index.Favored.Add(n.FullPath); _settings.Save();
    }

    async void UpdatePreview()
    {
        var h = HitList.SelectedItem as HitRow;
        _preview.IsVisible = h != null && SearchView.Bounds.Width >= 1080;
        if (h == null || !_preview.IsVisible) { _prevRow = null; return; }
        if (h == _prevRow) return;
        _prevRow = h; var n = h.Node;
        _prevName.Text = n.Name; _prevFolder.Text = n.Parent?.FullPath ?? "";
        string kind = n.IsDir ? Loc.T("preview.folder") : ExtTable.Name(n.Ext) is { Length: > 0 } ext ? Loc.F("preview.extfile", ext.ToUpperInvariant()) : Loc.T("preview.file");
        _prevMeta.Text = n.IsDir ? Loc.P("preview.meta.dir", n.Files, kind, Fmt.Size(n.Size), Fmt.Count(n.Files), Fmt.Date(n.LastWrite)) : Loc.F("preview.meta.file", kind, Fmt.Size(n.Size), Fmt.Date(n.LastWrite));
        _prevIcon.Glyph = h.Icon; _prevIcon.Brush = h.IconBrush; _prevIcon.IsVisible = true; _prevImage.Source = h.Thumb;
        if (n.IsDir) return;
        var pic = await Thumbs.Large(n);
        if (_prevRow != h || pic == null) return;
        _prevImage.Source = pic; _prevIcon.IsVisible = false;
    }
}

/// <summary>Small and large pictures of files. Images are read directly, everything else is drawn by macOS (Quick Look).</summary>
public static class Thumbs
{
    static readonly SemaphoreSlim Gate = new(3);
    static bool Direct(string ext) => ext is "jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp";
    static bool Worth(Node n) => !n.IsDir && n.Size > 0 && Kinds.Of(n) is Kind.Image or Kind.Video or Kind.Document;

    public static async void Ask(HitRow r)
    {
        if (r.ThumbAsked || r.Node == null || !Worth(r.Node)) return;
        r.ThumbAsked = true;
        var ext = ExtTable.Name(r.Node.Ext); var path = r.Node.FullPath;
        if (!Direct(ext) || r.Node.Size > 40 << 20 || MacNative.IsCloudOnly(path)) return;   // rows: only what is quick to read
        r.Thumb = await Load(path, 80);
    }

    static async Task<Bitmap> Load(string path, int width)
    {
        await Gate.WaitAsync();
        try { return await Task.Run(() => { using var f = File.OpenRead(path); return Bitmap.DecodeToWidth(f, width); }); }
        catch { return null; }
        finally { Gate.Release(); }
    }

    public static async Task<Bitmap> Large(Node n)
    {
        if (!Worth(n)) return null;
        var path = n.FullPath;
        if (MacNative.IsCloudOnly(path)) return null;
        if (Direct(ExtTable.Name(n.Ext)) && n.Size < 80 << 20) return await Load(path, 620);
        if (!OperatingSystem.IsMacOS()) return null;
        var dir = Path.Combine(AppPaths.Cache, "preview", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            await Files.Tool("/usr/bin/qlmanage", 8000, "-t", "-s", "620", "-o", dir, path);
            var png = Directory.GetFiles(dir, "*.png").FirstOrDefault();
            return png == null ? null : await Load(png, 620);
        }
        catch { return null; }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
