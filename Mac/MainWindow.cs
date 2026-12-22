using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Tidy;

/// <summary>The main window on a Mac: title bar, start page, disk list, scanning and the search index.</summary>
public partial class MainWindow : Window
{
    readonly Settings _settings;
    List<DriveCard> _drives = new();
    readonly SemaphoreSlim _scanLock = new(1);
    readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly DispatcherTimer _indexTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer _launchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Dictionary<string, Node> _extraRoots = new(NameForm.Paths);

    SearchIndex _index = new();
    bool _indexReady, _started;
    int _indexSeq;
    string _wantOpen;
    Node _viewRoot;
    readonly HashSet<Node> _expanded = new();

    /// <summary>The height of the bar at the top. macOS keeps its three window buttons higher up; PlaceButtons puts them in the middle of it.</summary>
    internal const double TitleBar = 52;

    // page parts
    readonly Grid Root = new() { RowDefinitions = new RowDefinitions(FormattableString.Invariant($"{TitleBar},*,32")) };
    readonly Panel _pages = new();
    readonly TextBlock Status = Ui.Text("", 12, "TextDim"), IndexStatus = Ui.Text("", 12, "TextFaint"), DeleteText = Ui.Text("", 12, "TextDim");
    readonly StackPanel _nav; readonly Button _home;
    readonly GlyphIcon _navIcon = Ui.Icon("\uEDA2", 20, "AccentHover");
    readonly TextBlock _navName = Ui.Text("", 17, weight: FontWeight.SemiBold);
    readonly ProgressBar _scanBar = new() { Width = 160, Height = 4, MinHeight = 4, Maximum = 1, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    readonly Control LaunchView, HomeView, MapView, SearchView;
    readonly ContentControl CareHost = new() { IsVisible = false };
    WrapPanel _driveList;

    public MainWindow(Settings settings)
    {
        _settings = settings;
        Title = AppPaths.Name;
        Width = _settings.Width; Height = _settings.Height; MinWidth = 1000; MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TitleBar;
        if (_settings.Maximized) WindowState = WindowState.Maximized;
        _index.Favored = new HashSet<string>(_settings.Favored, NameForm.Paths);
        Scanner.SmallLimit = Math.Max(0, _settings.SmallFileKB) * 1024;
        _drives = MacDisks.List(startupOnly: true);   // the others follow in Start, in the background

        Places.DiskName = DiskName;
        _home = Ui.Button("\uE80F", Loc.T("ui.top.backhome"), ShowLaunch, "nav"); _nav = Ui.Row(12, _home, Ui.Row(8, _navIcon, _navName));
        _nav.IsVisible = false;
        Root.Children.Add(BuildTitleBar());
        _pages.Children.AddRange(new[] { LaunchView = BuildLaunch(), HomeView = BuildHome(), MapView = BuildMap(), SearchView = BuildSearch(), CareHost });
        Grid.SetRow(_pages, 1); Root.Children.Add(_pages);
        Root.Children.Add(BuildStatusBar());
        Content = Root;

        SetupMenus(); SetupLive();
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _indexTimer.Tick += (_, _) => { _indexTimer.Stop(); RebuildIndex(); };
        _launchTimer.Tick += (_, _) => UpdateLaunch();
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        Closing += OnClosing;
        Opened += (_, _) => { FitScreen(); PlaceButtons(); }; SizeChanged += (_, _) => PlaceButtons(); Activated += (_, _) => PlaceButtons(); Deactivated += (_, _) => PlaceButtons();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            // full screen has no window buttons, so the logo moves to the edge
            if (MacBar) _barLine.Margin = new Thickness(WindowState == WindowState.FullScreen ? 16 - LogoPad : ButtonsRoom, 0, 12, 0);
            PlaceButtons(); DispatcherTimer.RunOnce(PlaceButtons, TimeSpan.FromSeconds(1.2));   // once more after the full screen animation
        };
        ShowLaunch();
    }

    bool _reallyExit, _leavingFull;
    void OnClosing(object s, WindowClosingEventArgs e)
    {
        _settings.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; }
        _settings.Save();
        if (_reallyExit || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) { _leavingFull = false; return; }
        // the red button hides the window; Tidy stays in the menu bar so search is always ready (Settings can turn this off)
        e.Cancel = true;
        if (!_settings.Tray) { Dispatcher.UIThread.Post(App.Quit); return; }
        if (_leavingFull) return;
        if (WindowState != WindowState.FullScreen) { Hide(); RestPictures(); return; }
        // hiding a full screen window leaves its empty black Space on screen: go back to a normal window first.
        // Nothing tells when that animation (under a second) is over, so wait a little longer than it takes
        _leavingFull = true; WindowState = WindowState.Normal;
        DispatcherTimer.RunOnce(() => { if (_leavingFull) { _leavingFull = false; Hide(); RestPictures(); } }, TimeSpan.FromSeconds(1.5));
    }

    public void BringToFront()
    {
        _leavingFull = false;   // opened again before it was hidden
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        AskPictures(); RefreshViewIfDirty();
        if (_indexDirty && _drives.All(d => d.Scanner == null)) RebuildIndex();
        _ = RefreshDisks();
        App.CheckPendingUpdate();   // an update found while the window was hidden
    }

    /// <summary>Starts scanning (once). On the very first start the disk-access question comes first.</summary>
    public async void Start()
    {
        if (_started) return;
        _started = true;
        if (!MacDisks.FullAccess && !_settings.TrayHintShown)
        {
            _settings.TrayHintShown = true; _settings.Save();
            if (await Ask(Loc.T("mac.access.title"), Loc.T("mac.access.text"), Loc.T("mac.access.open"), cancel: Loc.T("mac.access.later")))
            {
                Files.OpenUrl(MacDisks.FullAccessSettings);
                await Tell(Loc.T("mac.access.title"), Loc.T("mac.access.after"));
            }
        }
        // at login, external disks can appear a little after Tidy. A server that doesn't answer must not hold up the start-up disk
        await Task.WhenAny(RefreshDisks(), Task.Delay(10_000));
        _firstScan = true;
        foreach (var d in _drives.Where(d => d.Indexed).ToList()) if (d.Node == null) await ScanDrive(d);
        Scanner.ReleaseNamePool();
        await Task.Delay(3000);
        await Task.Run(() => GC.Collect(2, GCCollectionMode.Aggressive, true, true));
    }

    // ---------- frame ----------

    TextBox SearchBox;
    Border _searchBorder; Grid _barLine;

    /// <summary>The logo starts at 92, right of the three window buttons (its button begins a little earlier). In the preview on Windows they are at the other end.</summary>
    const double LogoPad = 9, ButtonsRoom = 92 - LogoPad;
    internal static bool MacBar = OperatingSystem.IsMacOS();

    Control BuildTitleBar()
    {
        using var s = AssetLoader.Open(new Uri("avares://Tidy/Assets/Tidy-512.png"));
        var logo = new Image { Source = Bitmap.DecodeToWidth(s, 96), Width = 28, Height = 28 };
        var home = Ui.Button(null, "", ShowLaunch, "ghost", Loc.T("ui.top.logo.tip"));
        home.Height = 36; home.Content = Ui.Row(8, logo, Ui.Text("Tidy", 16, weight: FontWeight.SemiBold));

        SearchBox = new TextBox { PlaceholderText = Loc.T("ui.search.hint"), FontSize = 14, Classes = { "plain" }, VerticalAlignment = VerticalAlignment.Center };
        var clear = Ui.Button("\uE711", null, () => { SearchBox.Text = ""; SearchBox.Focus(); }, "icon", Loc.T("ui.search.clear.tip"));
        clear.Width = clear.Height = 28; clear.Margin = new Thickness(0, 0, 2, 0); clear.IsVisible = false; ((GlyphIcon)clear.Content).Size = 11;
        var key = new Border { Background = Ui.Res("Bg3"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), Margin = new Thickness(0, 0, 7, 0), Child = Ui.Text("⌘F", 12, "TextDim"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        SearchBox.TextChanged += (_, _) => { clear.IsVisible = !string.IsNullOrEmpty(SearchBox.Text); key.IsVisible = !clear.IsVisible; };
        _searchBorder = Ui.Field(SearchBox, 34, 15, Ui.Row(0, key, clear)); _searchBorder.Margin = new Thickness(16, 0, 12, 0);

        var set = Ui.Button("\uE713", null, ShowSettings, "icon", Loc.T("ui.top.settings.tip")); var help = Ui.Button("\uE897", null, ShowHelp, "icon", Loc.T("ui.top.help.tip"));
        foreach (var b in new[] { set, help }) { b.Width = b.Height = 36; ((GlyphIcon)b.Content).Size = 18; }
        // the search box is always at the same place: 420 wide, less in a small window
        var line = _barLine = Ui.Grid("Auto,*,100*,Auto", "*", (Ui.Row(12, home, _nav), 0, 0), (_searchBorder, 2, 0), (Ui.Row(4, set, help), 3, 0));
        line.ColumnDefinitions[2].MaxWidth = 420 + _searchBorder.Margin.Left + _searchBorder.Margin.Right;
        line.Margin = new Thickness(MacBar ? ButtonsRoom : 2, 0, MacBar ? 12 : 150, 0);
        // every free part of the bar moves the window
        var bar = new Panel { Background = Brushes.Transparent, Children = { line } };
        bar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed || e.Handled || e.Source is Visual v && v.GetSelfAndVisualAncestors().Any(x => x is Button)) return;
            if (e.ClickCount == 2) Zoom(); else BeginMoveDrag(e);
#if LOCAL_TESTS
            BarPressesForTest++;
#endif
        };
        return bar;
    }

#if LOCAL_TESTS
    internal int BarPressesForTest;
#endif

    void Zoom() { if (WindowState != WindowState.FullScreen) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }

    /// <summary>The system's window buttons in line with the logo.</summary>
    void PlaceButtons()
    {
        if (!OperatingSystem.IsMacOS()) return;
        void Now() { if (IsVisible && WindowState != WindowState.FullScreen) MacNative.CenterWindowButtons(this, TitleBar, 20); }
        try { Now(); Dispatcher.UIThread.Post(Now, DispatcherPriority.Background); }   // once more after macOS has laid out its part
        catch (Exception e) { App.LogError(e); }
    }

    Control BuildStatusBar()
    {
        DeleteText.IsVisible = false; DeleteText.MaxWidth = 420;
        DeleteText.PointerPressed += (_, _) => { if (!_deleting) { _deleteErrors.Clear(); UpdateDeleteRow(); } };
        Status.Margin = new Thickness(16, 0);
        // only the line about a file has a path to cut and to show in full (ShowNodeStatus)
        Status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) { Status.TextTrimming = TextTrimming.CharacterEllipsis; ToolTip.SetTip(Status, null); } };
        _moveText.MaxWidth = 420; _moveStop = Ui.Button(null, Loc.T("dialog.cancel"), CancelMove); _moveStop.Height = 28; _moveStop.FontSize = 12; _moveStop.Padding = new Thickness(10, 0); _moveStop.CornerRadius = new CornerRadius(5);
        _moveRow = Ui.Row(8, _moveText, _moveStop); _moveRow.IsVisible = false;
        var right = Ui.Row(14, _moveRow, DeleteText, _scanBar, IndexStatus); right.Margin = new Thickness(0, 0, 16, 0);
        var b = new Border { Background = Ui.Res("Bg1"), BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Child = Ui.Grid("*,Auto", "*", (Status, 0, 0), (right, 1, 0)) };
        Grid.SetRow(b, 2);
        return b;
    }

    void ShowPage(Control page, string section)
    {
        bool leaving = !page.IsVisible;
        foreach (var p in _pages.Children) p.IsVisible = p == page;
        if (_mapItem != null) _mapItem.IsEnabled = page == MapView;
        // the words belong to the search page: another page starts with an empty box and without the keyboard in it
        if (leaving && section != "search" && SearchBox != null)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
            if (SearchBox.IsFocused) FocusManager.Focus(null);
        }
        if (leaving && page == MapView) RefreshViewIfDirty();   // what changed while another page was shown
        _nav.IsVisible = section != null; HomeKey(page != MapView);
        if (section == null) { _launchTimer.Start(); return; }
        _launchTimer.Stop();
        (_navIcon.Glyph, _navName.Text) = section switch
        {
            "search" => ("\uE721", Loc.T("launch.section.search")), "care" => ("\uE90F", Loc.T("launch.section.care")), _ => ("\uEDA2", Loc.T("launch.section.disk")),
        };
    }

    /// <summary>⌘← is named on the Home button only where it leads home: from the map and the Xcode list it is one step back (StepBack).</summary>
    internal void HomeKey(bool leadsHome) => ToolTip.SetTip(_home, Loc.T(leadsHome ? "ui.top.backhome.tip" : "mac.top.backhome.tip"));

    // ---------- start page ----------

    readonly Avalonia.Controls.Shapes.Path _diskArc = new() { StrokeThickness = 5, StrokeLineCap = PenLineCap.Round };
    TextBlock _launchSub, _diskState, _searchState;

    void ShowLaunch() { ShowPage(LaunchView, null); UpdateLaunch(); }

    Control BuildLaunch()
    {
        _diskArc.Stroke = Ui.Res("Accent");
        _launchSub = Ui.Text("", 14, "TextDim", margin: new Thickness(0, 8, 0, 44)); _launchSub.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Ui.Text(Loc.T("launch.title"), 26, weight: FontWeight.SemiBold); title.HorizontalAlignment = HorizontalAlignment.Center;
        var row = Ui.Row(52,
            Circle("\uEDA2", Loc.T("launch.disk.title"), Loc.T("launch.disk.desc"), ShowHome, out _diskState, _diskArc),
            Circle("\uE721", Loc.T("launch.search.title"), Loc.T("launch.search.desc"), () => ShowSearch(true), out _searchState, null),
            Circle("\uE90F", Loc.T("launch.care.title"), Loc.T("launch.care.desc"), () => ShowCare(null), out var care, null));
        care.Text = Loc.T("launch.care.state");
        row.HorizontalAlignment = HorizontalAlignment.Center;
        var center = Ui.Col(0, title, _launchSub, row); center.VerticalAlignment = VerticalAlignment.Center;
        var foot = Ui.Text(Loc.T("launch.foot"), 12, "TextFaint", margin: new Thickness(0, 0, 0, 20)); foot.HorizontalAlignment = HorizontalAlignment.Center;
        return Ui.Grid("*", "*,Auto", (center, 0, 0), (foot, 0, 1));
    }

    static Control Circle(string glyph, string title, string desc, Action click, out TextBlock state, Avalonia.Controls.Shapes.Path arc)
    {
        const double D = 196, Ring = 5;
        var track = new Ellipse { Stroke = Ui.Res(arc != null ? "Bg3" : "AccentSoft"), StrokeThickness = Ring };
        var face = new Ellipse { Fill = Ui.Res("Bg1"), Margin = new Thickness(Ring + 8) };
        var name = Ui.Text(title, 17, weight: FontWeight.SemiBold); name.HorizontalAlignment = HorizontalAlignment.Center;
        var inner = Ui.Col(14, Ui.Icon(glyph, 46, "AccentHover"), name); inner.VerticalAlignment = VerticalAlignment.Center;
        var g = new Panel { Width = D, Height = D, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent, RenderTransform = new ScaleTransform(1, 1) };
        g.Transitions = new Avalonia.Animation.Transitions { new Avalonia.Animation.TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(140) } };
        g.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
        g.Children.Add(track); g.Children.Add(face); if (arc != null) g.Children.Add(arc); g.Children.Add(inner);
        void Hover(bool on) { g.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(on ? "scale(1.04)" : "scale(1)"); face.Fill = Ui.Res(on ? "Bg2" : "Bg1"); }
        g.PointerEntered += (_, _) => Hover(true); g.PointerExited += (_, _) => Hover(false);
        g.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) { Hover(false); click(); } };
        var d = Ui.Text(desc, 13, "TextDim", margin: new Thickness(0, 18, 0, 0)); d.HorizontalAlignment = HorizontalAlignment.Center;
        state = Ui.Text("", 12, "TextFaint", margin: new Thickness(0, 6, 0, 0), wrap: true); state.TextAlignment = TextAlignment.Center; state.HorizontalAlignment = HorizontalAlignment.Center; state.MinHeight = 34;
        var p = Ui.Col(0, g, d, state); p.Width = 236; return p;
    }

    void UpdateLaunch()
    {
        var drives = _drives.Where(d => d.Indexed).ToList();
        long total = 0, done = 0; int ready = 0;
        foreach (var d in drives)
        {
            long used = Math.Max(1, d.Used); total += used;
            if (d.Node != null && d.Scanner == null) { done += used; ready++; }
            else if (d.Scanner != null) done += Math.Min(used, Interlocked.Read(ref d.Scanner.Bytes));
        }
        double f = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
        bool all = drives.Count > 0 && ready == drives.Count;
        SetArc(all ? 1 : f);
        _diskState.Text = all ? Loc.P("launch.disk.ready", drives.Count, drives.Count, Fmt.Size(drives.Sum(d => d.Used))) : Loc.F("launch.disk.scanning", f * 100, ready, drives.Count);
        _diskState.Foreground = Ui.Res(all ? "Music" : "TextFaint");
        _launchSub.Text = Loc.T(all ? "launch.sub.ready" : "launch.sub.scanning");
        if (LaunchView.IsVisible) Status.Text = Loc.T(all ? "launch.status.ready" : "launch.status.scanning");
        var key = App.QuickLabel;
        _searchState.Text = (_indexReady ? Loc.P("launch.search.ready", _index.Count, Fmt.Count(_index.Count)) : Loc.T("launch.search.preparing")) + (key != null ? "\n" + Loc.F("launch.search.hotkey", key) : "");
    }

    void SetArc(double f)
    {
        const double D = 196, Ring = 5; double r = (D - Ring) / 2, c = D / 2;
        _diskArc.IsVisible = f > 0.002;
        if (f >= 0.999) { _diskArc.Data = new EllipseGeometry(new Rect(Ring / 2, Ring / 2, D - Ring, D - Ring)); return; }
        double a = f * 2 * Math.PI;
        var g = new StreamGeometry();
        using (var x = g.Open()) { x.BeginFigure(new Point(c, c - r), false); x.ArcTo(new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0, f > 0.5, SweepDirection.Clockwise); x.EndFigure(false); }
        _diskArc.Data = g;
    }

    // ---------- disk list ----------

    Control BuildHome()
    {
        _driveList = new WrapPanel();
        foreach (var d in _drives) _driveList.Children.Add(DriveTile(d));
        var head = Ui.Grid("*,Auto", "Auto",
            (Ui.Col(4, Ui.Text(Loc.T("ui.home.title"), 18, weight: FontWeight.SemiBold), Ui.Text(Loc.T("ui.home.sub"), 13, "TextDim", wrap: true)), 0, 0),
            (Ui.Row(8, Ui.Button("\uE838", Loc.T("ui.home.pickfolder"), PickFolder, tip: Loc.T("ui.home.pickfolder.tip")),
                Ui.Button("\uE72C", Loc.T("ui.home.rescanall"), async () => { await RefreshDisks(); foreach (var d in _drives.Where(d => d.Indexed || d.Node != null).ToList()) await ScanDrive(d); }, tip: Loc.T("ui.home.rescanall.tip"))), 1, 0));
        head.Children[0].Margin = new Thickness(0, 0, 24, 0);   // room between the sentence and the buttons
        var body = Ui.Col(24, head, _driveList); body.Margin = new Thickness(32, 24); body.MaxWidth = 1240;
        return new ScrollViewer { Content = body, IsVisible = false };
    }

    Control DriveTile(DriveCard d)
    {
        static T Bound<T>(T c, AvaloniaProperty p, string path) where T : Control { c.Bind(p, new ReflectionBinding(path)); return c; }
        var pct = Bound(Bound(Ui.Text("", 18, weight: FontWeight.SemiBold), TextBlock.TextProperty, "PctText"), TextBlock.ForegroundProperty, "PctBrush");
        var bar = new ProgressBar { Maximum = 100, Height = 8, MinHeight = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 16, 0, 8) };
        Bound(Bound(bar, RangeBase.ValueProperty, "UsedPct"), TemplatedControl.ForegroundProperty, "BarBrush");
        var free = Bound(Ui.Text("", 12, "TextDim"), TextBlock.TextProperty, "FreeText");
        var dot = Bound(new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center }, Shape.FillProperty, "StateBrush");
        var go = Ui.Text(Loc.T("ui.drive.card.go"), 12, "TextFaint");
        var card = Ui.Card(Ui.Col(0,
            Ui.Grid("Auto,*,Auto", "Auto", (new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(8), Background = Ui.Res("Bg3"), Child = Ui.Icon(d.Icon, 20) }, 0, 0),
                (new Border { Margin = new Thickness(12, 0, 8, 0), Child = Ui.Col(2, Ui.Text(d.Title, 15, weight: FontWeight.SemiBold), Bound(Ui.Text("", 12, "TextDim"), TextBlock.TextProperty, "Sub")) }, 1, 0), (pct, 2, 0)),
            bar, Ui.Grid("*,Auto", "Auto", (Bound(Ui.Text("", 12), TextBlock.TextProperty, "UsedText"), 0, 0), (free, 1, 0)),
            new Border { Height = 1, Background = Ui.Res("Line"), Margin = new Thickness(0, 14, 0, 10) },
            Ui.Grid("Auto,*,Auto", "Auto", (dot, 0, 0), (Bound(Ui.Text("", 12, "TextDim"), TextBlock.TextProperty, "State"), 1, 0), (go, 2, 0))), new Thickness(20, 18));
        card.BorderBrush = Ui.Res("Line"); card.BorderThickness = new Thickness(1); card.Width = 376; card.Margin = new Thickness(0, 0, 16, 16);
        card.Cursor = new Cursor(StandardCursorType.Hand); card.DataContext = d; Ui.Tip(card, Loc.T("ui.drive.card.tip"));
        card.PointerEntered += (_, _) => { card.BorderBrush = Ui.Res("Accent"); card.Background = Ui.Res("Bg2"); go.Foreground = Ui.Res("AccentHover"); };
        card.PointerExited += (_, _) => { card.BorderBrush = Ui.Res("Line"); card.Background = Ui.Res("Bg1"); go.Foreground = Ui.Res("TextFaint"); };
        card.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) OpenDrive(d); };
        card.ContextRequested += (_, e) =>
        {
            var m = new ContextMenu();
            m.Items.Add(Ui.Menu(Loc.T("main.drive.menu.explore"), "\uE9F9", () => OpenDrive(d)));
            m.Items.Add(Ui.Menu(Loc.T("main.menu.rescan"), "\uE72C", () => _ = ScanDrive(d)));
            m.Items.Add(Ui.Menu(Loc.T("main.drive.menu.openexplorer"), "\uEC50", () => Files.Open(d.Root)));
            m.Open(card); e.Handled = true;
        };
        return card;
    }

    void ShowHome()
    {
        foreach (var d in _drives) d.RefreshSpace();
        ShowPage(HomeView, "disk");
        Status.Text = Loc.T("main.status.home");
        _ = RefreshDisks();
    }

    Task _disksTask; bool _disksAgain, _firstScan;

    /// <summary>
    /// Disks connected or taken out since the last look. After the first scan has begun, a new one waits for a click before it is
    /// scanned: opening any disk image counts as a new disk, and a running scan would keep it from being ejected.
    /// </summary>
    Task RefreshDisks()
    {
        if (_disksTask is { IsCompleted: false }) { _disksAgain = true; return _disksTask; }
        return _disksTask = LookForDisks();
    }

    async Task LookForDisks()
    {
        try
        {
            do
            {
                _disksAgain = false;
                var now = await Task.Run(() => MacDisks.List());   // a sleeping disk or a lost server can take seconds to answer
                if (now.Count == 0) return;
                foreach (var gone in _drives.Where(d => now.All(n => n.Root != d.Root)).ToList()) RemoveDrive(gone);
                foreach (var n in now.Where(n => _drives.All(d => d.Root != n.Root)).ToList())
                {
                    if (_firstScan) { n.Indexed = false; n.SetState(Loc.T("main.drive.clicktoscan"), 0xFF7F8794); }
                    _drives.Add(n); _driveList.Children.Add(DriveTile(n));
                }
            } while (_disksAgain);
            _ = CleanMoves();   // the disk of an unfinished move may be back
        }
        catch (Exception e) { App.LogError(e); }
    }

    void RemoveDrive(DriveCard c)
    {
        bool waited = _wantOpen != null && DriveOf(_wantOpen) == c;
        _drives.Remove(c);
        if (_driveList.Children.FirstOrDefault(t => t.DataContext == c) is Control tile) _driveList.Children.Remove(tile);
        foreach (var w in _watchers.Where(w => w.Path == c.Root).ToList()) { w.Dispose(); _watchers.Remove(w); }
        _lastFullScan.Remove(c.Root); _overflow.TryRemove(c.Root, out _);
        var under = c.Root + System.IO.Path.DirectorySeparatorChar;
        bool shown = _viewRoot != null && (_viewRoot.Root == c.Node || _viewRoot.FullPath.StartsWith(under, StringComparison.OrdinalIgnoreCase));
        foreach (var (path, node) in _extraRoots.Where(x => x.Key.StartsWith(under, StringComparison.OrdinalIgnoreCase)).ToList()) { Scanner.MarkGone(node); _extraRoots.Remove(path); }
        if (waited) _wantOpen = null;
        if (c.Node != null) { Scanner.MarkGone(c.Node); ScheduleIndex(1); }
        if (_scopeNode != null && (_scopeNode.Flags & NodeFlags.Gone) != 0) SetScope(null, Loc.T("main.scope.all"));
        if (shown) { _expanded.Clear(); ClearAnalysis(); }
        if ((shown || waited) && MapView.IsVisible) ShowHome();
    }

    async void PickFolder()
    {
        var p = await ChooseFolder(Loc.T("main.pickfolder.title"));
        if (p != null) OpenPath(p);
    }

    async Task<string> ChooseFolder(string title)
    {
        _choosingFolder = true;
        try { var r = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title }); return r.Count > 0 ? r[0].TryGetLocalPath() : null; }
        finally { _choosingFolder = false; }
    }

    // ---------- scanning ----------

    /// <summary>"Macintosh HD" for the top folder of a disk (its path is only "/"), null for everything else.</summary>
    string DiskName(Node n) => n is { Parent: null } ? _drives.FirstOrDefault(d => d.Node == n || d.Root == n.Name)?.Title : null;
    /// <summary>A place as people know it: the disk's name or the path, "~" for the user's own folder.</summary>
    string Shown(Node n) => n.IsSmall && n.Parent != null ? Shown(n.Parent) + "  ·  " + n.DisplayName : DiskName(n) ?? ShortPath.Of(n.FullPath);
    string Shown(string path) => _drives.FirstOrDefault(d => d.Root == path)?.Title ?? ShortPath.Of(path);

    /// <summary>The disk a path is on: the longest matching root ("/Volumes/X" before "/").</summary>
    DriveCard DriveOf(string path) => _drives
        .Where(d => NameForm.IsUnder(path, d.Root))
        .OrderByDescending(d => d.Root.Length).FirstOrDefault();

    void OpenDrive(DriveCard c)
    {
        if (c.Node != null && c.Scanner == null) { ShowAnalysis(c.Node); return; }
        _wantOpen = c.Root;
        if (c.Scanner == null) _ = ScanDrive(c);   // first, so the page knows if the disk has to wait for another one
        ShowMapPlaceholder(c.Root);
    }

    /// <summary>Opens any folder: instantly if its disk is scanned, otherwise after scanning it separately.</summary>
    async void OpenPath(string path)
    {
        path = Scanner.NormalizeRoot(MacDisks.Visible(path));
        var drive = DriveOf(path);
        if (drive != null && path.Equals(drive.Root, StringComparison.OrdinalIgnoreCase)) { OpenDrive(drive); return; }
        if (drive?.Node != null && drive.Scanner == null && Scanner.FindPath(drive.Node, path) is { IsDir: true } n) { ShowAnalysis(n); RefreshNode(n, quiet: true); return; }
        _wantOpen = drive is { Scanner: not null } ? path : null;
        ShowMapPlaceholder(path);
        if (_wantOpen != null) return;
        try
        {
            var sw = Stopwatch.StartNew();
            var node = await Task.Run(() => new Scanner().Scan(path, CancellationToken.None));
            _extraRoots[path] = node;
            ShowAnalysis(node);
            Status.Text = Loc.P("main.status.scanned", node.Files, Shown(path), Fmt.Count(node.Files), sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex) { await Tell(Loc.T("main.scanfail.title"), ex.Message); ShowHome(); }
    }

    async Task ScanDrive(DriveCard card)
    {
        if (card.Scanner != null) return;
        var sc = new Scanner();
        card.Scanner = sc;
        if (card.Indexed) WatchDrive(card);
        card.Queued = true;
        card.SetState(Loc.T("main.drive.queued"), 0xFF8C93A0);
        await _scanLock.WaitAsync();
        card.Queued = false;
        try
        {
            if (!_drives.Contains(card)) { card.Scanner = null; return; }   // taken out while it waited
            card.SetState(Loc.T("main.drive.scanning"), 0xFFB8AEFF);
            _progressTimer.Start();
            var sw = Stopwatch.StartNew();
            var node = await Task.Run(() => sc.Scan(card.Root, CancellationToken.None));
            if (!_drives.Contains(card)) { card.Scanner = null; return; }   // taken out during the scan
            var old = card.Node;
            card.Node = node; card.Scanner = null;
            Scanner.ReleaseNamePool();
            _lastFullScan[card.Root] = DateTime.Now;
            card.RefreshSpace();
            card.SetState(Loc.P("main.drive.ready", node.Files, Fmt.Count(node.Files), sw.Elapsed.TotalSeconds) + (sc.Denied > 0 ? " · " + Loc.P("main.drive.denied", sc.Denied, sc.Denied) : ""), 0xFF3DDC97);
            if (old != null) Scanner.MarkGone(old);
            ScheduleIndex(1);
            if (_viewRoot != null && old != null && (_viewRoot == old || old.IsAncestorOf(_viewRoot)))
                SwapAnalysis(node);
            if (_wantOpen != null && DriveOf(_wantOpen) == card)
            {
                var want = Scanner.FindPath(node, _wantOpen) ?? node; _wantOpen = null;
                if (MapView.IsVisible) { ShowAnalysis(node, focus: !SearchBox.IsFocused); if (want != node) RevealInTree(want); }
            }
        }
        catch (Exception ex) { card.Scanner = null; card.SetState(Loc.F("main.drive.error", ex.Message), 0xFFFF5C6C); App.LogError(ex); }
        finally { _scanLock.Release(); }
    }

    static (long files, long bytes, double part) Progress(DriveCard d)
    {
        if (d?.Scanner is not { } s) return default;
        long fc = Interlocked.Read(ref s.FileCount), by = Interlocked.Read(ref s.Bytes);
        return (fc, by, d.Used > 0 ? Math.Min(1, (double)by / d.Used) : 0);
    }

    void UpdateProgress()
    {
        ShowReading();
        var d = _drives.FirstOrDefault(x => x.Scanner != null && !x.Queued);
        _scanBar.IsVisible = d != null;
        if (d == null) { if (_drives.All(x => x.Scanner == null)) _progressTimer.Stop(); UpdateIndexStatus(); return; }
        var (fc, by, pct) = Progress(d);
        d.SetState(Loc.P("main.drive.progress", fc, Fmt.Count(fc), Fmt.Size(by)), 0xFFB8AEFF);
        _scanBar.Value = pct;
        IndexStatus.Text = Loc.P("main.index.scanning", fc, d.Title, Fmt.Count(fc));
    }

    void UpdateIndexStatus()
    {
        if (_drives.Any(d => d.Scanner != null)) return;
        IndexStatus.Text = _indexReady ? Loc.P("main.index.ready", _index.Count, Fmt.Count(_index.Count)) + (_watchers.Count > 0 ? " · " + Loc.T("main.index.live") : "") : Loc.T("main.index.building");
    }

    void ScheduleIndex(int ms = 400) { _indexTimer.Stop(); _indexTimer.Interval = TimeSpan.FromMilliseconds(ms); _indexTimer.Start(); }

    async void RebuildIndex(bool rerun = true)
    {
        int seq = ++_indexSeq;
        _indexDirty = false; _lastIndexBuild = Environment.TickCount64;
        var roots = _drives.Where(d => d.Node != null).Select(d => d.Node).ToArray();
        var favored = _index.Favored;
        var idx = await Task.Run(() => { var x = new SearchIndex { Favored = favored }; x.Build(roots); return x; });
        if (seq != _indexSeq) return;
        bool was = _indexReady;
        _index = idx; _indexReady = roots.Length > 0;
        UpdateIndexStatus();
        if (LaunchView.IsVisible) UpdateLaunch();
        if (SearchView.IsVisible && (rerun || !was)) RunSearch();
    }

    // ---------- questions inside the window ----------

    public Task Tell(string title, string text) => Ask(title, text, Loc.T("dialog.ok"), cancel: null);

    /// <param name="noReturn">For what can't be undone: Return does nothing, the red button has to be clicked.</param>
    public Task<bool> Ask(string title, string text, string ok, bool danger = false, string detail = null, string cancel = "", bool noReturn = false)
    {
        if (cancel == "") cancel = Loc.T("dialog.cancel");
        var done = new TaskCompletionSource<bool>();
        Control layer = null;
        void Close(bool r) { Root.Children.Remove(layer); done.TrySetResult(r); }
        var body = Ui.Col(12, Ui.Text(title, 17, weight: FontWeight.SemiBold), new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Res("TextDim"), LineHeight = 20 });
        if (!string.IsNullOrEmpty(detail))
            body.Children.Add(Ui.Card(new ScrollViewer { MaxHeight = 200, Content = new SelectableTextBlock { Text = detail, FontSize = 12, Foreground = Ui.Res("TextDim"), TextWrapping = TextWrapping.Wrap } }, new Thickness(12, 10), 8, "Bg0"));
        var buttons = Ui.Row(8); buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 10, 0, 0);
        if (cancel != null) buttons.Children.Add(CancelButton(cancel, () => Close(false)));
        var okb = Ui.Button(null, ok, () => Close(true), danger ? "danger" : "accent"); okb.MinWidth = 96; buttons.Children.Add(okb);
        body.Children.Add(buttons);
        layer = Overlay(body, 520, () => Close(false), noReturn ? null : () => Close(true));
        return done.Task;
    }

    static Button CancelButton(string text, Action act) { var b = Ui.Button(null, text, act); b.MinWidth = 84; return b; }

    IInputElement _focusBefore;   // what had the keyboard before a card opened

    /// <summary>A closed card takes the keyboard with it: give it back, or the arrow keys, Return and Space stop working in the lists.</summary>
    void ReturnFocus()
    {
        if (OverlayOpen) { Root.Children[^1].Focus(); return; }   // another card is still (or already) open
        var c = _focusBefore as Control; _focusBefore = null;
        if (FocusManager.GetFocusedElement() != null) return;
        if (c is not { IsEffectivelyVisible: true } || TopLevel.GetTopLevel(c) == null) c = MapView.IsVisible ? TreeList : SearchView.IsVisible ? HitList : null;
        if (c is ListBox l) FocusList(l); else c?.Focus();
    }

    /// <summary>A card over the dimmed window. Esc or a click outside closes it; Return confirms.</summary>
    Control Overlay(Control content, double width, Action cancel, Action confirm = null)
    {
        var card = new Border { Background = Ui.Res("Bg1"), BorderBrush = Ui.Res("Bg4"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Width = width, Padding = new Thickness(28, 22), Margin = new Thickness(32), Child = content, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var ov = new Panel { Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)), Focusable = true };
        Grid.SetRowSpan(ov, 3);
        ov.Children.Add(card);
        ov.PointerPressed += (_, e) => { if (e.Source == ov) cancel(); };
        ov.KeyDown += (_, e) => { if (e.Key == Key.Escape) { cancel(); e.Handled = true; } else if (e.Key == Key.Enter && confirm != null) { confirm(); e.Handled = true; } };
        // of a list row only the list is remembered: the row itself can be gone or show something else by then
        if (!OverlayOpen && FocusManager.GetFocusedElement() is { } f) _focusBefore = f is ListBoxItem i ? ItemsControl.ItemsControlFromItemContainer(i) : f;
        ov.DetachedFromVisualTree += (_, _) => Dispatcher.UIThread.Post(ReturnFocus, DispatcherPriority.Background);
        Root.Children.Add(ov);
        Dispatcher.UIThread.Post(() => ov.Focus());
        return ov;
    }

#if LOCAL_TESTS
    internal void CloseCardForTest() { if (OverlayOpen) Root.Children[^1].RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape }); }
#endif

    internal bool OverlayOpen => Root.Children.Count > 3;
}
