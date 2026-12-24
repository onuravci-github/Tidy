using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Tidy;

/// <summary>
/// The small search window that opens over any app, at the bottom of the screen just above the Dock (the same as on Windows, see
/// QuickSearch.cs). One panel: the box, under it the pinned apps, above it type chips, apps, the best matches as cards and the list of
/// the others. The window itself always has its full height and is clear where nothing is shown: only its content grows
/// upward, so nothing can jump or flicker.
/// </summary>
public sealed partial class QuickWindow : Window
{
    const int TileCount = 4, RowCount = 6, AppMax = 5, MoreRows = 40;   // the list shows 6 of its 40 rows at once
    const double RowHeight = 46, MaxTall = 860, Pad = 13;   // Pad: from the panel's edge to its content

    readonly MainWindow _main;
    readonly TextBox _box = new() { PlaceholderText = Loc.T("mac.quick.hint"), FontSize = 16, Classes = { "plain" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    /// <summary>At the right end of the box: the keys while it is empty, then what was found.</summary>
    readonly TextBlock _info = Ui.Text(Loc.T("qs.keys"), 12, "TextDim", margin: new Thickness(0, 0, 16, 0));
    readonly TextBlock _rowsTitle = Caption(Loc.T("qs.other")), _tilesTitle = Caption(Loc.T("qs.best")), _appsTitle = Caption(Loc.T("qs.apps"));
    readonly UniformGrid _tiles = new() { Rows = 1, Columns = TileCount, Margin = new Thickness(Pad, 0, Pad - 6, 4) };
    readonly StackPanel _rows = new();
    readonly ScrollViewer _scroll;
    readonly WrapPanel _apps = new() { Margin = new Thickness(Pad, 0, Pad - 6, 0) }, _recent = new() { Margin = new Thickness(Pad - 4, 0) };
    readonly Control _recentHead;
    readonly Border _panel, _boxBorder;
    readonly Grid _results;
    readonly Panel _root;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(35) }, _watch = new() { Interval = TimeSpan.FromMilliseconds(500) }, _hold = new() { Interval = TimeSpan.FromMilliseconds(80) };

    /// <summary>What is shown and can be chosen. Kind: 0 row of the list · 1 card · 2 app.</summary>
    readonly List<(Border el, HitRow row, int kind)> _items = new();
    int _sel = -1, _seq, _menus;
    bool _closing, _giveBack = true, _busy, _dropped, _walking;   // busy: its own menu or file dialog is open; walking: the arrow keys are among the results
    Point? _mouse;
    object _state;
    (string text, TypeChip chip) _shownFor; (string text, bool reveal)? _openWhenFound;   // the words the shown results belong to; Return pressed before they arrived

    /// <summary>An unfinished search is still there the next time (until Tidy quits).</summary>
    static string _draft = "";

    public QuickWindow(MainWindow main)
    {
        _main = main;
        MacNative.RememberFrontApp();   // before this window makes Tidy the active app
        Title = Loc.T("qs.title"); Width = 720; CanResize = false; ShowInTaskbar = false; Topmost = true;
        WindowDecorations = WindowDecorations.None; Background = Brushes.Transparent; TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        WindowStartupLocation = WindowStartupLocation.Manual;

        // ---- results: the list on top, the best matches and the apps below it, right above the box
        var clear = Ui.Button(null, Loc.T("qs.clear"), null, "ghost", Loc.T("qs.clear.tip")); clear.Height = 28; clear.FontSize = 12; clear.HorizontalAlignment = HorizontalAlignment.Right; clear.Margin = new Thickness(0, 4, 5, 0);
        clear.Click += (_, _) => { _draft = ""; _main.ClearHistory(); Run(); _box.Focus(); };
        _recentHead = new Panel { Children = { Caption(Loc.T("qs.recent.searches")), clear } };
        _scroll = new ScrollViewer { Content = _rows, MaxHeight = RowHeight * RowCount, Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        // on a low screen the list gets what the other parts leave
        _results = Ui.Grid("*", "Auto,Auto,Auto,*,Auto,Auto,Auto,Auto,Auto", (_recentHead, 0, 0), (_recent, 0, 1), (_rowsTitle, 0, 2), (_scroll, 0, 3), (_tilesTitle, 0, 4), (_tiles, 0, 5), (_appsTitle, 0, 6), (_apps, 0, 7),
            (new Border { Height = 1, Background = Ui.Res("Bg3"), Margin = new Thickness(0, 8, 0, 0) }, 0, 8));
        _results.IsVisible = false;

        // ---- the box, the type chips above it and the pinned apps below it
        _boxBorder = new Border
        {
            Background = Ui.Res("Bg2"), BorderBrush = Ui.Res("Accent"), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10), Margin = new Thickness(Pad, 0),
            Child = Ui.Grid("46,*,Auto", "50", (Ui.Icon("\uE721", 17, "AccentHover"), 0, 0), (_box, 1, 0), (_info, 2, 0)),
        };
        foreach (var c in TypeChips) _chips.Children.Add(MakeChip(c));
        _panel = new Border
        {
            Background = Ui.Res("Bg1"), BorderBrush = Ui.Res("Bg4"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), BoxShadow = Shadow, Margin = new Thickness(14), VerticalAlignment = VerticalAlignment.Bottom,
            Child = Ui.Grid("*", "*,Auto,Auto,Auto", (_results, 0, 0), (_chips, 0, 1), (_boxBorder, 0, 2), (_pinArea, 0, 3)),
        };
        Content = _root = new Panel { Background = Brushes.Transparent, Children = { _panel } };
        PaintChips(); _info.MaxWidth = 340;   // a long name in a message must not take the room for typing

        // ---- typing, keys, pointer
        _box.TextChanged += (_, _) => { _walking = false; _timer.Stop(); _timer.Start(); };
        _timer.Tick += (_, _) => { _timer.Stop(); Run(); };
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, (_, e) => Hover(e), RoutingStrategies.Tunnel, true);
        // a click beside the visible parts (macOS usually hands it to the window behind)
        _root.PointerPressed += (_, e) => { if (e.Source == _root) Leave(giveBack: true); };
        SetupDrop();

        // ---- opening and closing
        PlaceOnScreen();   // before it is shown, so it doesn't jump
        MacNative.Float(this);
        _box.Text = _draft;
        Opened += (_, _) => { MacNative.Float(this); PlaceOnScreen(); RenderPins(); _box.Focus(); _box.SelectAll(); _main.QuickOpened(); _timer.Stop(); Run(); _watch.Start(); };
        // a new index or app list arrived: the same search again
        _watch.Tick += (_, _) => { if (!_busy && !_dragging && !Equals(_state, _main.SearchState)) Run(keep: true); };
        Deactivated += (_, _) => LostFocus_();
        _hold.Tick += (_, _) => HoldTick();
        Closing += (_, _) => _closing = true;
        // closed with Esc or the shortcut: macOS would leave Tidy active without a window and typing would go nowhere
        Closed += (_, _) => { _timer.Stop(); _watch.Stop(); _hold.Stop(); _main.RestPictures(); if (_giveBack) MacNative.ReturnToFrontApp(); };
    }

    static readonly BoxShadows Shadow = BoxShadows.Parse("0 3 14 0 #90000000");
    static readonly Cursor Hand = new(StandardCursorType.Hand);

    /// <summary>Bottom centre of the working area of the screen with the mouse pointer. Always the full height; see the class.</summary>
    void PlaceOnScreen()
    {
        var screen = MacNative.Pointer() is { } p ? Screens.All.FirstOrDefault(s => s.Bounds.Contains(p)) : null;
        if ((screen ?? Screens.Primary ?? Screens.All.FirstOrDefault())?.WorkingArea is not { } r) { Height = 700; return; }
        // positions on a Mac are in points, whatever the sharpness of the screen: DesktopScaling, not RenderScaling
        double k = DesktopScaling, h = Math.Floor(Math.Min(MaxTall, r.Height / k - 12));
        Height = h; Position = new PixelPoint(r.X + (int)((r.Width - Width * k) / 2), r.Bottom - (int)Math.Ceiling((h + 6) * k));
    }

    /// <summary>Closes. A search that led to nothing is kept as a draft and among the recent searches.</summary>
    /// <param name="giveBack">The keyboard goes back to the app the user was in; not when something else opens now.</param>
    public void Leave(bool acted = false, bool giveBack = false)
    {
        if (_closing || _choosing) return;
        var t = (_box.Text ?? "").Trim(); _draft = acted ? "" : t;
        if (!acted && t.Length >= 2) _main.RememberQuery(t);
        _giveBack = giveBack; Close();
    }

    /// <summary>
    /// The user went somewhere else: close. While the mouse button is held down that may be a file on its way here from Finder, so
    /// the decision waits until it is released.
    /// </summary>
    void LostFocus_()
    {
        if (_closing || _busy) return;
        if (MacNative.LeftDown) { _dropped = false; _hold.Start(); return; }
        Leave();
    }

    void HoldTick()
    {
        if (MacNative.LeftDown) return;
        _hold.Stop();
        if (IsActive || _closing || _busy) return;
        if (_dropped) { _dropped = false; Activate(); _box.Focus(); } else Leave();
    }

    /// <summary>The window's own menu or dialog was closed. macOS hands the keyboard back a moment later; only then it is clear whether the user went elsewhere.</summary>
    void BackFromMenu(int ms = 150)
    {
        if (_closing) return;
        _box.Focus(); int turn = ++_menus;
        DispatcherTimer.RunOnce(() => { if (turn != _menus) return; _busy = false; if (_closing || _choosing) return; if (!IsActive) LostFocus_(); else _box.Focus(); }, TimeSpan.FromMilliseconds(ms));
    }

    // ---------- keys ----------

    void Keys(object s, KeyEventArgs e)
    {
        bool cmd = Ui.Cmd(e.KeyModifiers);
        switch (e.Key)
        {
            // first the text, then the lit chip, then the window
            case Key.Escape: if (!string.IsNullOrEmpty(_box.Text)) _box.Text = ""; else if (_chip != null) SetChip(null); else Leave(giveBack: true); break;
            case Key.W when cmd: Leave(giveBack: true); break;
            case Key.Down or Key.Up: Step(e.Key == Key.Down ? 1 : -1); break;
            // among cards and apps the side arrows work too, as long as nothing is typed; otherwise they move the text cursor
            case Key.Left or Key.Right when _walking && !cmd && _sel >= 0 && _items[_sel].kind != 0:
                int j = _sel + (e.Key == Key.Right ? 1 : -1); if (j >= 0 && j < _items.Count && _items[j].kind == _items[_sel].kind) Select(j); break;
            case Key.Enter: Enter(cmd); break;
            case Key.Y when cmd: if (Current is { } q) QuickLook(q); break;
            case Key.Tab: ShowAll(); break;
            default: return;   // also Space: it is part of the words
        }
        e.Handled = true;
    }

    /// <summary>Down and up in the order they are on the screen: list, cards, apps.</summary>
    void Step(int d)
    {
        if (_items.Count == 0) return;
        var order = Enumerable.Range(0, _items.Count).OrderBy(i => _items[i].kind).ToList();   // stable: inside a kind the order stays
        _walking = true; Select(order[Math.Clamp(order.IndexOf(_sel) + d, 0, order.Count - 1)]);
    }

    /// <summary>All results in the main window. A lit kind is chosen there as well; PNG has no chip there and goes along as a filter.</summary>
    void ShowAll()
    {
        var q = (_box.Text ?? "").Trim(); var kind = Kind.All;
        if (_chip != null && !SearchQuery.Parse(q).HasTypeFilter) { if (_chip.Kind != Kind.All) kind = _chip.Kind; else q = (q + " " + (Loc.IsTr ? "tür:" : "type:") + _chip.Ext).Trim(); }
        Leave(acted: true); _main.SearchFor(q, kind);
    }

    /// <summary>Return. If the results still belong to the words typed before, search first and open the right one.</summary>
    void Enter(bool reveal)
    {
        var text = _box.Text ?? "";
        if (_shownFor == (text, _chip)) { if (Current is { } r) Act(r, reveal); return; }
        _openWhenFound = (text, reveal); _timer.Stop(); Run();
    }

    HitRow Current => _sel >= 0 && _sel < _items.Count ? _items[_sel].row : null;
    static string PathOf(HitRow r) => r.App?.Path ?? r.Node.FullPath;

    // ---------- doing something with a result ----------

    void Act(HitRow r, bool reveal)
    {
        var path = PathOf(r); var q = _box.Text ?? "";
        // moved or deleted a moment ago; a server that doesn't answer isn't waited for
        if (OperatingSystem.IsMacOS() && Task.Run(() => Files.Exists(path)) is var look && look.Wait(500) && !look.Result) { Say(Loc.F("quick.app.failed", r.Name)); return; }
        if (r.App is { Typed: true }) _main.RememberQuery(q); else _main.RememberOpened(path, q);
        Leave(acted: true);
        if (reveal) Files.Reveal(path); else Files.Open(path);
    }

    void QuickLook(HitRow r) { Leave(); Files.QuickLook(PathOf(r)); }   // the search is still there afterwards

    async void CopyPath(string path)
    {
        try { await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(Clipboard, path); } catch (Exception e) { App.LogError(e); }
        Leave(acted: true, giveBack: true);
    }

    void Say(string text) { _info.Text = text; _info.Foreground = Ui.Res("Danger"); }

    void ShowMenu(HitRow r, Control at)
    {
        var m = new ContextMenu(); var path = PathOf(r); var cmd = Ui.CmdKey; bool folder = r.Node is { IsDir: true } && !Thumbs.IsApp(path);
        m.Items.Add(Ui.Menu(Loc.T(folder ? "qs.menu.openfolder" : r.App is { Running: true } ? "qs.menu.switch" : "qs.menu.open"), "\uE8E5", () => Act(r, false), new KeyGesture(Key.Enter)));
        m.Items.Add(Ui.Menu(Loc.T("qs.menu.reveal"), "\uEC50", () => Act(r, true), new KeyGesture(Key.Enter, cmd)));
        if (r.Node is { IsDir: false }) m.Items.Add(Ui.Menu(Loc.T("mac.menu.quicklook"), "\uE7B3", () => QuickLook(r), new KeyGesture(Key.Y, cmd)));
        m.Items.Add(Ui.Menu(Loc.T("qs.menu.copypath"), "\uE8C8", () => CopyPath(path)));
        m.Items.Add(new Separator());
        if (r.Node is { } n) m.Items.Add(Ui.Menu(Loc.T("qs.menu.showinmap"), "\uE9F9", () => { Leave(acted: true); _main.BringToFront(); _main.ShowInMap(n); }));
        if (IsPinned(path)) m.Items.Add(Ui.Menu(Loc.T("qs.pin.unpin"), "\uE77A", () => RemovePin(path)));
        else m.Items.Add(Ui.Menu(Loc.T("qs.pin.add"), "\uE718", () => AddPin(path, -1)));
        OpenMenu(m, at);
    }

    void OpenMenu(ContextMenu m, Control at) { _busy = true; _menus++; m.Closed += (_, _) => BackFromMenu(); m.Open(at); }

    // ---------- searching ----------

    SearchQuery Parse(string text)
    {
        var q = SearchQuery.Parse(text);
        if (_chip != null) q.AddTypeFilter(_chip.Kind, _chip.Ext);   // a type typed by hand ("type:pdf") wins
        return q;
    }

    /// <param name="keep">The same words again: the user stays on the result he is on.</param>
    async void Run(bool keep = false)
    {
        if (_closing) return;
        var text = _box.Text ?? ""; var chip = _chip; int seq = ++_seq; var (index, ready) = _main.Index; _state = _main.SearchState;
        var q = Parse(text); bool blank = q.IsEmpty && !q.HasFilter, appFirst = false; string info;
        List<HitRow> files, apps;
        if (blank)
        {
            // empty box: what was opened last
            var last = _main.RecentItems.Take(TileCount + RowCount + AppMax + 10).ToList();
            var found = await Task.Run(() => last.Where(p => !Thumbs.IsApp(p)).Select(index.FindByPath).Where(n => n != null).Take(TileCount + RowCount).ToList());
            if (seq != _seq || _closing) return;
            files = found.Select(n => HitRow.From(n)).ToList(); apps = last.Where(Thumbs.IsApp).Take(AppMax).Select(p => HitRow.FromApp(_main.AppAt(p))).ToList();
            info = Loc.T(ready ? "qs.keys" : "qs.info.scanning");
        }
        else
        {
            // a filtered search ("type:png") is about files, except with the Apps chip. Apps are found even while the disks are being read
            var hit = q.HasFilter && _chip?.Kind != Kind.Program ? new() : _main.FindApps(text, AppMax);
            apps = hit.Select(a => HitRow.FromApp(a.app, a.pos, a.len)).ToList(); appFirst = hit.Count > 0 && hit[0].strong;
            var (hits, total, typed) = await Task.Run(() => { int t = 0; var l = ready ? index.QueryQuick(q, TileCount + MoreRows, out t) : new(); return (l, t, q.HasFilter ? null : TypedPath(text)); });
            if (seq != _seq || _closing) return;
            var shown = apps.Select(a => a.App.Path).ToHashSet(NameForm.Paths);
            files = hits.Where(h => !(Thumbs.IsApp(h.Node.Name) && shown.Contains(h.Node.FullPath))).Select(h => HitRow.From(h.Node, h.Score, h.MatchPos, h.MatchLen)).ToList();
            if (typed != null) { apps.Insert(0, HitRow.FromApp(new AppEntry { Name = Loc.T("qs.run.path") + ": " + text.Trim(), Path = typed, Kind = Loc.T("qs.run.path"), Typed = true })); appFirst = true; }
            info = !ready ? Loc.T("qs.info.scanning") : files.Count + apps.Count == 0 ? Loc.T("qs.info.none") : total > files.Count && files.Count > 0 ? Loc.F("qs.info.best", Fmt.Count(total), files.Count)
                : files.Count == 0 ? Loc.T("qs.info.nofiles") : Loc.P("qs.info.files", files.Count, files.Count);
            if (ready && apps.Count > 0) info = Loc.P("qs.info.apps", apps.Count, apps.Count, info);
        }
        var stay = keep && Current is { } c ? PathOf(c) : null;
#if LOCAL_TESTS
        var clock = System.Diagnostics.Stopwatch.StartNew(); Fill(files, apps, info, blank, appFirst, stay); UpdateLayout(); if (clock.ElapsedMilliseconds < FastestForTest && files.Count > 12) FastestForTest = clock.ElapsedMilliseconds;
#endif
        Fill(files, apps, info, blank, appFirst, stay); _shownFor = (text, chip);
        if (_openWhenFound is { } w) { _openWhenFound = null; if (w.text == text && _box.Text == text && Current is { } r) Act(r, w.reveal); }
    }

    /// <summary>"~/Downloads" or "/usr/local": a place that exists, otherwise null. A server that doesn't answer isn't waited for.</summary>
    static string TypedPath(string text)
    {
        var t = text.Trim().Trim('"'); var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (t == "~" || t.StartsWith("~/", StringComparison.Ordinal)) t = home + t[1..];
        if (t.Length < 2 || t[0] != '/' && !t.StartsWith(home, StringComparison.Ordinal)) return null;
        var look = Task.Run(() => Files.Exists(t)); return look.Wait(800) && look.Result ? t.TrimEnd('/') : null;
    }

    void Fill(List<HitRow> files, List<HitRow> apps, string info, bool blank, bool appFirst, string stay)
    {
        _recent.Children.Clear(); _tiles.Children.Clear(); _rows.Children.Clear(); _apps.Children.Clear(); _items.Clear(); _sel = -1;
        if (blank)
            foreach (var q in _main.RecentQueries.Take(8))
            {
                var b = Ui.Button(null, q, () => { _box.Text = q; _box.CaretIndex = q.Length; _box.Focus(); }); b.Height = 28; b.Margin = new Thickness(4, 0, 4, 6); _recent.Children.Add(b);
            }
        void Add(Panel to, Border el, HitRow r, int kind) { Hook(el, r); to.Children.Add(el); _items.Add((el, r, kind)); }
        int tiles = Math.Min(TileCount, files.Count), rest = files.Count - tiles;
        for (int i = 0; i < tiles; i++) Add(_tiles, Tile(files[i]), files[i], 1);
        foreach (var r in files.Skip(tiles)) Add(_rows, Row(r), r, 0);
        int firstApp = _items.Count;
        foreach (var r in apps) Add(_apps, AppChip(r), r, 2);
        Thumbs.Ask(files.Take(tiles + RowCount).Concat(apps).Concat(files.Skip(tiles + RowCount)).ToList());   // what is on the screen first
        _recent.IsVisible = _recent.Children.Count > 0; _recentHead.IsVisible = blank && (_recent.IsVisible || _items.Count > 0);
        _rowsTitle.IsVisible = _scroll.IsVisible = rest > 0; _tilesTitle.IsVisible = _tiles.IsVisible = tiles > 0; _appsTitle.IsVisible = _apps.IsVisible = apps.Count > 0;
        _tilesTitle.Text = Loc.T(blank ? "qs.recent.files" : "qs.best"); _appsTitle.Text = Loc.T(blank ? "qs.recent.apps" : "qs.apps");
        // nothing to show: only the chips, the box and the pinned apps (the box says "Nothing found")
        _info.Text = info; _info.Foreground = Ui.Res("TextDim"); _results.IsVisible = _items.Count > 0 || _recent.IsVisible;
        // Return opens a strongly matching app, otherwise the best file, otherwise the first app
        int at = stay == null ? -1 : _items.FindIndex(x => PathOf(x.row) == stay);
        if (at < 0) _scroll.Offset = default;
        Select(at >= 0 ? at : apps.Count > 0 && (appFirst || tiles == 0) ? firstApp : 0);
    }

    /// <summary>The pointer chooses only when the mouse is really moved: results that appear under a resting pointer must not take Return away from the best match.</summary>
    void Hover(PointerEventArgs e)
    {
        var p = e.GetPosition(this); bool moved = _mouse is { } old && old != p; _mouse = p;
        if (!moved || _dragging || e.Source is not Visual v) return;
        int i = _items.FindIndex(x => x.el == v || x.el.IsVisualAncestorOf(v));
        if (i >= 0 && i != _sel) { Paint(i); _walking = false; }
    }

    void Select(int i)
    {
        if (_items.Count == 0) { _sel = -1; return; }
        Paint(Math.Clamp(i, 0, _items.Count - 1));
        if (_items[_sel].kind == 0) _items[_sel].el.BringIntoView();
    }

    void Paint(int sel)
    {
        void One(int i, bool on)
        {
            if (i < 0 || i >= _items.Count) return;
            var (el, _, kind) = _items[i];
            el.Background = on ? Ui.Res("AccentSoft") : kind == 0 ? Brushes.Transparent : Ui.Res("Bg2");
            el.Classes.Set("picked", on);   // its faint text gets lighter
            if (kind != 0) el.BorderBrush = on ? Ui.Res("Accent") : Brushes.Transparent;
        }
        One(_sel, false); _sel = sel; One(sel, true);
    }

#if LOCAL_TESTS
    internal string InfoForTest => _info.Text;
    internal static string DraftForTest { get => _draft; set => _draft = value; }
    internal List<HitRow> ShownForTest => _items.Select(i => i.row).ToList();
    internal static long FastestForTest = 9999;
    internal HitRow CurrentForTest => Current;
    internal void ChipForTest(int i) => SetChip(i < 0 ? null : TypeChips[i]);
    internal void MenuForTest(int i) => ShowMenu(_items[i].row, _items[i].el);
    internal (double left, double top, double bottom) BoxForTest { get { var p = _boxBorder.TranslatePoint(default, this) ?? default; return (p.X, p.Y, p.Y + _boxBorder.Bounds.Height); } }
#endif
}
