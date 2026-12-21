using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Tidy;

public partial class MainWindow : Window
{
    readonly Settings _settings = Settings.Load();
    readonly List<DriveCard> _drives = new();
    readonly SemaphoreSlim _scanLock = new(1);
    readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(45) };
    readonly DispatcherTimer _indexTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly Dictionary<string, Node> _extraRoots = new(StringComparer.OrdinalIgnoreCase);

    SearchIndex _index = new();
    bool _indexReady;
    int _searchSeq;
    string _wantOpen;            // path to open once the scan finishes
    Node _viewRoot;              // root shown in the analysis view
    readonly BulkCollection<TreeRow> _rows = new();
    readonly HashSet<Node> _expanded = new();
    string _sort = "size";
    Node _scopeNode; string _scopeLabel = Loc.T("main.scope.all");
    readonly string[] _startArgs;

    public MainWindow(string[] args)
    {
        _startArgs = args ?? Array.Empty<string>();
        InitializeComponent();

        Width = _settings.Width; Height = _settings.Height;
        var wa = SystemParameters.WorkArea;
        if (Width > wa.Width || Height > wa.Height) { Width = Math.Min(Width, wa.Width - 40); Height = Math.Min(Height, wa.Height - 40); }
        if (_settings.Maximized) WindowState = WindowState.Maximized;
        _index.Favored = new HashSet<string>(_settings.Favored, StringComparer.OrdinalIgnoreCase);
        Scanner.SmallLimit = Math.Max(0, _settings.SmallFileKB) * 1024;

        // window buttons
        BtnMin.Click += (s, e) => WindowState = WindowState.Minimized;
        BtnMax.Click += (s, e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        BtnClose.Click += (s, e) => Close();
        StateChanged += (s, e) =>
        {
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            BtnMax.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Closing += (s, e) =>
        {
            if (TestRun) return; // a test run doesn't write settings
            _settings.Cushion = ChkCushion.IsChecked == true;
            if (!_reallyExit && _settings.Tray && _tray != null)
            {
                // close button: minimize to the tray so the search hotkey keeps working
                e.Cancel = true;
                HideToTray();
                if (!_settings.TrayHintShown)
                {
                    _settings.TrayHintShown = true; _settings.Save();
                    NotifyMessage(Loc.T("main.tray.hint.title"), QuickKeyLabel() is string ql ? Loc.F("main.tray.hint.withkey", ql) : Loc.T("main.tray.hint"));
                }
                return;
            }
            _settings.Maximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; }
            _settings.Save();
        };

        BtnAdmin.Visibility = FileOps.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        BtnAdmin.Click += (s, e) =>
        {
            if (!Dialog.Ask(this, Loc.T("main.admin.title"), Loc.T("main.admin.text"), Loc.T("main.admin.ok"), false)) return;
            if (FileOps.RestartAsAdmin()) ExitApp();
        };
        BtnHelp.Click += (s, e) => HelpOverlay.Visibility = Visibility.Visible;
        FillHelp();
        BtnHelpClose.Click += (s, e) => HelpOverlay.Visibility = Visibility.Collapsed;
        HelpOverlay.MouseLeftButtonDown += (s, e) => { if (e.OriginalSource == HelpOverlay) HelpOverlay.Visibility = Visibility.Collapsed; };

        TabMap.Checked += (s, e) =>
        {
            ShowMapMode();
            // when coming back from another tab, don't leave that tab's text in the status bar
            if (_onHome) Status.Text = Loc.T("main.status.home");
            else if (_viewRoot != null && SelectedTreeNode() is Node n) ShowNodeStatus(n);
        };
        TabSearch.Checked += (s, e) => ShowSearchMode(false);
        // ShowCareMode checks the tab itself; in that case don't open it a second time (with the default tool)
        TabCare.Checked += (s, e) =>
        {
            Status.Text = Loc.T("main.status.care");
            if (CareHostBox.Visibility != Visibility.Visible) ShowCareMode(null);
        };

        SetupHome();
        SetupTree();
        SetupMap();
        SetupSearch();
        SetupActions();
        SetupTray();
        SetupLive();
        SetupPreview();
        SetupLaunch();
        SetupMemory();
        SetupUpdates();
        ApplyFirstRunDefaults();

        _progressTimer.Tick += (s, e) => UpdateProgress();
        _indexTimer.Tick += (s, e) => { _indexTimer.Stop(); RebuildIndex(); };
        PreviewKeyDown += Window_PreviewKeyDown;

        Loaded += (s, e) =>
        {
            EnsureStarted();
#if LOCAL_TESTS
            var shot = _startArgs.FirstOrDefault(a => a.StartsWith("--shot="));
            var test = _startArgs.FirstOrDefault(a => a.StartsWith("--test="));
            if (shot != null) RunTestScript(shot[7..], test?[7..] ?? "");
#endif
        };
    }

    /// <summary>Brings the window to the front when another launch request arrives.</summary>
    public void BringToFront(bool search)
    {
        if (!search) _openedByHotkey = false;
        if (WindowState == WindowState.Minimized) WindowState = _settings.Maximized ? WindowState.Maximized : WindowState.Normal;
        _startDelay.Cancel();
        Show(); Activate();
        Topmost = true; Topmost = false;
        if (search) ShowSearchMode(true);
        OnShownAgain();
    }

    void FillHelp()
    {
        // twoPairs: shortcuts in two columns (key · description · key · description); otherwise the syntax table (monospaced text)
        void Table(Grid g, (string a, string b)[] rows, bool twoPairs)
        {
            int cols = twoPairs ? 4 : 2;
            for (int c = 0; c < cols; c++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = c % 2 == 0 ? new GridLength(twoPairs ? 144 : 240) : new GridLength(1, GridUnitType.Star) });
            int per = twoPairs ? 2 : 1;
            for (int i = 0; i < rows.Length; i++)
            {
                int r = i / per, c = (i % per) * 2;
                while (g.RowDefinitions.Count <= r) g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
                var k = new TextBlock { Text = rows[i].a, FontFamily = twoPairs ? new FontFamily("Segoe UI") : new FontFamily("Consolas"), FontWeight = twoPairs ? FontWeights.SemiBold : FontWeights.Normal, FontSize = twoPairs ? 12 : 12.5, Foreground = (Brush)FindResource("Text"), VerticalAlignment = VerticalAlignment.Center };
                var v = new TextBlock { Text = rows[i].b, Foreground = (Brush)FindResource("TextDim"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetRow(k, r); Grid.SetColumn(k, c); Grid.SetRow(v, r); Grid.SetColumn(v, c + 1);
                g.Children.Add(k); g.Children.Add(v);
            }
        }
        // syntax examples in the selected language (the search engine accepts keywords in both languages)
        Table(SyntaxGrid, Enumerable.Range(1, 7).Select(i => (Loc.T($"main.help.syntax{i}.q"), Loc.T($"main.help.syntax{i}.d"))).ToArray(), false);
        Table(KeysGrid, new[]
        {
            ("Ctrl+F", Loc.T("main.help.key.find")), ("Esc", Loc.T("main.help.key.clear")),
            ("Enter", Loc.T("main.help.key.open")), ("Ctrl+Enter", Loc.T("main.help.key.reveal")),
            ("Ctrl+E", Loc.T("main.help.key.explorer")), ("Ctrl+C", Loc.T("main.help.key.copy")),
            ("Del", Loc.T("main.help.key.recycle")), ("Shift+Del", Loc.T("main.help.key.deleteperm")),
            ("Ctrl+M", Loc.T("main.help.key.move")), ("F5", Loc.T("main.help.key.refresh")),
            ("Backspace", Loc.T("main.help.key.up")), ("Alt+←", Loc.T("main.help.key.drives")),
            ("Alt+S", Loc.T("main.help.key.quick")), ("Ctrl+Shift+Space", Loc.T("main.help.key.bigsearch")),
            ("Ctrl+1 / 2 / 3", Loc.T("main.help.key.tabs")), ("F1", Loc.T("main.help.key.help")),
            ("A – Z", Loc.T("main.help.key.type")), ("Ctrl+F5", Loc.T("main.help.key.rescan")),
        }, true);
    }

    static string FilesText(long n) => Loc.P("main.n.files", n, Fmt.Count(n));
    static string FoldersText(long n) => Loc.P("main.n.folders", n, Fmt.Count(n));

    // =====================================================================
    // Startup and scanning
    // =====================================================================

    void Start()
    {
        string openPath = _startArgs.FirstOrDefault(a => !a.StartsWith("--") && (Directory.Exists(a)));
        bool searchFirst = _startArgs.Contains(AppPaths.ArgSearch);
        var careArg = _startArgs.FirstOrDefault(a => a.StartsWith(AppPaths.ArgCare));
        if (careArg != null) { ShowCareMode(careArg[AppPaths.ArgCare.Length..]); searchFirst = false; openPath = null; }
        if (careArg != null) { }
        else if (searchFirst) { TabSearch.IsChecked = true; SearchBox.Focus(); }
        else if (openPath != null) { OpenPath(openPath); }
        else ShowLaunch();

        // scan fixed disks one by one in the background (for the search index).
        // At Windows startup (tray start, AppPaths.ArgTray) wait a bit so sign-in isn't slowed down; stop waiting if the window opens.
        bool trayStart = _startArgs.Contains(AppPaths.ArgTray);
        _ = Task.Run(async () =>
        {
            if (trayStart) { try { await Task.Delay(20000, _startDelay.Token); } catch { } }
            foreach (var d in _drives.Where(d => d.Indexed).ToList())
                await Dispatcher.InvokeAsync(() => d.Node == null ? ScanDrive(d) : Task.CompletedTask).Task.Unwrap();
            // give the temporary memory allocated during the scan back to Windows
            Scanner.ReleaseNamePool();
            await Task.Delay(3000);
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        });
    }

    readonly CancellationTokenSource _startDelay = new();

    void SetupHome()
    {
#if LOCAL_TESTS
        bool demo = SetupDemoDrive();
#else
        const bool demo = false;
#endif
        foreach (var di in demo ? Array.Empty<DriveInfo>() : DriveInfo.GetDrives())
        {
            try
            {
                if (!di.IsReady) continue;
                var card = new DriveCard
                {
                    Root = di.Name,
                    Indexed = di.DriveType == DriveType.Fixed,
                    Icon = di.DriveType switch { DriveType.Removable => "\uE88E", DriveType.Network => "\uE8CE", DriveType.CDRom => "\uE958", _ => "\uEDA2" },
                };
                string label = string.IsNullOrWhiteSpace(di.VolumeLabel) ? Loc.T(di.DriveType == DriveType.Fixed ? "main.drive.local" : di.DriveType == DriveType.Removable ? "main.drive.removable" : "main.drive.disk") : di.VolumeLabel;
                card.Title = di.Name.TrimEnd('\\') + "  " + label;
                string type = di.DriveType switch { DriveType.Removable => Loc.T("main.drive.type.removable"), DriveType.Network => Loc.T("main.drive.type.network"), DriveType.CDRom => "CD/DVD", _ => "" };
                card.Format = di.DriveFormat + (type.Length > 0 ? " · " + type : "");
                card.RefreshSpace();
                card.SetState(Loc.T(card.Indexed ? "main.drive.queued" : "main.drive.clicktoscan"), 0xFF5D6470);
                _drives.Add(card);
            }
            catch { }
        }
        DriveList.ItemsSource = _drives;
        DriveList.PreviewMouseLeftButtonUp += (s, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is DriveCard c) OpenDrive(c);
        };
        DriveList.PreviewMouseRightButtonUp += (s, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not DriveCard c) return;
            var m = new ContextMenu();
            m.Items.Add(MI(Loc.T("main.drive.menu.explore"), "\uE9F9", () => OpenDrive(c)));
            m.Items.Add(MI(Loc.T("main.menu.rescan"), "\uE72C", async () => { var sw = Stopwatch.StartNew(); await ScanDrive(c); NoteScanFinished(new[] { c }, sw.Elapsed); }));
            m.Items.Add(MI(Loc.T("main.drive.menu.openexplorer"), "\uEC50", () => FileOps.OpenFolder(c.Root)));
            m.IsOpen = true; e.Handled = true;
        };
        BtnPickFolder.Click += (s, e) =>
        {
            var dlg = new OpenFolderDialog { Title = Loc.T("main.pickfolder.title") };
            if (dlg.ShowDialog(this) == true) OpenPath(dlg.FolderName);
        };
        BtnRescanAll.Click += async (s, e) =>
        {
            var sw = Stopwatch.StartNew();
            var cards = _drives.Where(d => d.Indexed || d.Node != null).ToList();
            foreach (var d in cards) await ScanDrive(d);
            NoteScanFinished(cards, sw.Elapsed);
        };
        BtnHome.Click += (s, e) => ShowHome();


        // home page columns, and a simpler title bar in a narrow window
        HomePanel.SizeChanged += (s, e) => UpdateHomeColumns();
        SizeChanged += (s, e) => AppName.Visibility = ActualWidth < 1120 ? Visibility.Collapsed : Visibility.Visible;
    }

    UniformGrid _drivePanel;

    void DrivePanel_Loaded(object sender, RoutedEventArgs e) { _drivePanel = sender as UniformGrid; UpdateHomeColumns(); }

    /// <summary>
    /// Adjusts the card grids on the home page to the width: at most 3 columns for drives, 4 for maintenance cards.
    /// Both use the same width so their edges stay aligned.
    /// </summary>
    void UpdateHomeColumns()
    {
        double w = HomePanel.ActualWidth;
        if (w <= 0) return;
        int driveCols = w >= 960 ? 3 : w >= 600 ? 2 : 1;
        // with two drives don't leave a third column empty (at least 2, so a single drive doesn't stretch to full width)
        if (driveCols > 1) driveCols = Math.Clamp(_drives.Count, 2, driveCols);
        if (_drivePanel != null) _drivePanel.Columns = driveCols;
    }

    void OpenDrive(DriveCard c)
    {
        if (c.Node != null && c.Scanner == null) { ShowAnalysis(c.Node); return; }
        _wantOpen = c.Root;
        ShowMapPlaceholder(c.Root);
        if (c.Scanner == null) _ = ScanDrive(c);
    }

    /// <summary>Opens any folder: instantly if it's on a scanned drive, otherwise scans it separately.</summary>
    async void OpenPath(string path)
    {
        path = Scanner.NormalizeRoot(path);
        var drive = _drives.FirstOrDefault(d => path.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase));
        if (drive != null && path.Length <= 3) { OpenDrive(drive); return; }
        if (drive?.Node != null && drive.Scanner == null)
        {
            var n = Scanner.FindPath(drive.Node, path);
            if (n != null && n.IsDir) { ShowAnalysis(n); RefreshNode(n, quiet: true); return; }
        }
        if (drive != null && drive.Scanner != null && drive.Indexed)
        {
            // the drive is being scanned: show the folder when it finishes
            _wantOpen = path; ShowMapPlaceholder(path); return;
        }
        ShowMapPlaceholder(path);
        var sc = new Scanner();
        _progressTimer.Start();
        Status.Text = Loc.F("main.status.scanning", path);
        try
        {
            var sw = Stopwatch.StartNew();
            var node = await Task.Run(() => sc.Scan(path, CancellationToken.None));
            _extraRoots[path] = node;
            ShowAnalysis(node);
            Status.Text = Loc.P("main.status.scanned", node.Files, path, Fmt.Count(node.Files), sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex) { Dialog.Info(this, Loc.T("main.scanfail.title"), ex.Message); ShowHome(); }
    }

    async Task ScanDrive(DriveCard card)
    {
        if (card.Scanner != null) return;
        var sc = new Scanner();
        card.Scanner = sc;
        if (card.Indexed) WatchDrive(card);   // changes made during the scan are queued too
        card.Queued = true;
        card.SetState(Loc.T("main.drive.queued"), 0xFF8C93A0);
        await _scanLock.WaitAsync();
        card.Queued = false;
        try
        {
            card.SetState(Loc.T("main.drive.scanning"), 0xFFB8AEFF);
            _progressTimer.Start();
            var sw = Stopwatch.StartNew();
            Node node = await Task.Run(() => sc.Scan(card.Root, CancellationToken.None));
            sw.Stop();
            var old = card.Node;
            card.Node = node;
            card.Scanner = null;
            Scanner.ReleaseNamePool(); // names stay shared in the nodes; the helper table is no longer needed
            _lastFullScan[card.Root] = DateTime.Now;
            card.RefreshSpace();
            string denied = sc.Denied > 0 ? " · " + Loc.P("main.drive.denied", sc.Denied, sc.Denied) : "";
            card.SetState(Loc.P("main.drive.ready", node.Files, Fmt.Count(node.Files), sw.Elapsed.TotalSeconds) + denied, 0xFF3DDC97);
            if (old != null) Scanner.MarkGone(old);
            ScheduleIndex(0);

            if (_viewRoot != null && (_viewRoot == old || (old != null && old.IsAncestorOf(_viewRoot))))
            {
                var path = _viewRoot.FullPath;
                var sel = SelectedTreeNode()?.FullPath;
                var nv = Scanner.FindPath(node, path) ?? node;
                ShowAnalysis(nv);
                if (sel != null && Scanner.FindPath(node, sel) is Node sn) RevealInTree(sn, true);
            }
            if (_wantOpen != null && _wantOpen.StartsWith(card.Root, StringComparison.OrdinalIgnoreCase))
            {
                var want = _wantOpen; _wantOpen = null;
                var n = Scanner.FindPath(node, want) ?? node;
                ShowAnalysis(node);
                if (n != node) RevealInTree(n, true);
            }
        }
        catch (Exception ex)
        {
            card.Scanner = null;
            card.SetState(Loc.F("main.drive.error", ex.Message), 0xFFFF5C6C);
        }
        finally { _scanLock.Release(); }
    }

    void UpdateProgress()
    {
        bool any = false;
        foreach (var d in _drives)
        {
            var sc = d.Scanner;
            if (sc == null || d.Queued) continue;
            any = true;
            double pct = d.Used > 0 ? Math.Min(1, (double)Interlocked.Read(ref sc.Bytes) / d.Used) : 0;
            long fc = Interlocked.Read(ref sc.FileCount), by = Interlocked.Read(ref sc.Bytes);
            d.SetState(Loc.P("main.drive.progress", fc, Fmt.Count(fc), Fmt.Size(by)), 0xFFB8AEFF);
            ScanProgressBox.Visibility = Visibility.Visible;
            ScanProgressFill.Width = 160 * pct;
            IndexStatus.Text = Loc.P("main.index.scanning", fc, d.Root.TrimEnd('\\'), Fmt.Count(fc));
            if (MapView.Visibility == Visibility.Visible && _viewRoot == null)
                ScanSummary.Text = Loc.P("main.scan.progress", fc, Fmt.Count(fc), Fmt.Size(by), pct * 100);
        }
        if (!any)
        {
            ScanProgressBox.Visibility = Visibility.Collapsed;
            if (_drives.All(d => d.Scanner == null)) _progressTimer.Stop();
            UpdateIndexStatus();
        }
    }

    void UpdateIndexStatus()
    {
        if (_drives.Any(d => d.Scanner != null)) return;
        IndexStatus.Text = _indexReady ? Loc.P("main.index.ready", _index.Count, Fmt.Count(_index.Count)) + (_watchers.Count > 0 ? " · " + Loc.T("main.index.live") : "") : Loc.T("main.index.building");
    }

    void ScheduleIndex(int delayMs = 400)
    {
        _indexTimer.Stop();
        _indexTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _indexTimer.Start();
    }

    int _indexSeq;

    async void RebuildIndex(bool rerun = true)
    {
        int seq = ++_indexSeq;
        _indexDirty = false;
        _lastIndexBuild = Environment.TickCount64;
        var roots = _drives.Where(d => d.Node != null).Select(d => d.Node).ToArray();
        var favored = _index.Favored;
        var idx = await Task.Run(() => { var x = new SearchIndex { Favored = favored }; x.Build(roots); return x; });
        if (seq != _indexSeq) return; // a newer build has started
        bool wasReady = _indexReady;
        _index = idx;
        _indexReady = roots.Length > 0;
        UpdateIndexStatus();
        if (SearchView.Visibility == Visibility.Visible && (rerun || !wasReady)) RunSearch();
        _quick?.Refresh(); // if the small search window is open, show new files right away
    }

    // =====================================================================
    // Views
    // =====================================================================

    bool _onHome = true;

    void ShowHome()
    {
        _onHome = true;
        foreach (var d in _drives) d.RefreshSpace();
        if (TabMap.IsChecked != true) TabMap.IsChecked = true;
        ShowMapMode();
        Status.Text = Loc.T("main.status.home");
    }

    void ShowMapMode()
    {
        SetSection("disk");
        SearchView.Visibility = Visibility.Collapsed; CareHostBox.Visibility = Visibility.Collapsed;
        HomeView.Visibility = _onHome ? Visibility.Visible : Visibility.Collapsed;
        MapView.Visibility = _onHome ? Visibility.Collapsed : Visibility.Visible;
    }

    void ShowSearchMode(bool focusBox)
    {
        SetSection("search");
        HomeView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Visible; CareHostBox.Visibility = Visibility.Collapsed;
        if (TabSearch.IsChecked != true) TabSearch.IsChecked = true;
        if (focusBox) { SearchBox.Focus(); SearchBox.SelectAll(); }
        RunSearch();
    }

    void ShowMapPlaceholder(string path)
    {
        _viewRoot = null;
        _onHome = false;
        SetSection("disk");
        TabMap.IsChecked = true;
        HomeView.Visibility = Visibility.Collapsed; SearchView.Visibility = Visibility.Collapsed; CareHostBox.Visibility = Visibility.Collapsed; MapView.Visibility = Visibility.Visible;
        ScanTitle.Text = path;
        ScanSummary.Text = Loc.T("main.scan.scanning");
        _rows.ReplaceAll(Array.Empty<TreeRow>());
        ExtList.ItemsSource = null; BigList.ItemsSource = null;
        Map.Root = null;
        MapInfo.Text = "";
    }

    void ShowAnalysis(Node root)
    {
        _viewRoot = root;
        _onHome = false;
        SetSection("disk");
        if (TabMap.IsChecked != true) TabMap.IsChecked = true;
        HomeView.Visibility = Visibility.Collapsed; SearchView.Visibility = Visibility.Collapsed; CareHostBox.Visibility = Visibility.Collapsed; MapView.Visibility = Visibility.Visible;
        ScanTitle.Text = root.FullPath;
        UpdateSummary();
        _expanded.Clear();
        _expanded.Add(root);
        RebuildRows();
        if (_rows.Count > 0) TreeList.SelectedIndex = 0;
        Map.Root = root;
        SelectOnMap(root);
        MapInfo.Text = MapCaption(root);
        UpdateSideLists();
        TreeList.Focus();
    }

    void UpdateSummary()
    {
        if (_viewRoot == null) return;
        var r = _viewRoot;
        string free = "";
        var drive = _drives.FirstOrDefault(d => r.FullPath.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase));
        if (drive != null && r.IsRoot && r.FullPath.Length <= 3)
        {
            long other = drive.Used - r.Size;
            free = " · " + Loc.F("main.summary.free", Fmt.Size(drive.Free));
            if (other > (1L << 30)) free += " · " + Loc.F("main.summary.other", Fmt.Size(other));
        }
        ScanSummary.Text = $"{Fmt.Size(r.Size)} · {FilesText(r.Files)} · {FoldersText(r.Dirs)}{free}";
    }

    // =====================================================================
    // Tree list
    // =====================================================================

    void SetupTree()
    {
        TreeList.ItemsSource = _rows;
        TreeList.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (e.OriginalSource is TextBlock tb && tb.Tag as string == "chevron" && tb.DataContext is TreeRow r)
            {
                Toggle(r); e.Handled = true;
            }
        };
        TreeList.MouseDoubleClick += (s, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not TreeRow r) return;
            if (r.CanExpand) Toggle(r); else if (r.Node.IsSmall) FileOps.OpenFolder(r.Node.Parent.FullPath); else if (!r.Node.IsDir) FileOps.Open(r.Node.FullPath);
        };
        TreeList.SelectionChanged += (s, e) =>
        {
            var n = SelectedTreeNode();
            if (n == null) return;
            SelectOnMap(n);
            ShowNodeStatus(n);
        };
        TreeList.PreviewKeyDown += Tree_KeyDown;
        TreeList.ContextMenuOpening += (s, e) =>
        {
            var nodes = SelectedNodes(TreeList);
            if (nodes.Count == 0) { e.Handled = true; return; }
            TreeList.ContextMenu = BuildMenu(nodes, "tree");
        };
        TreeList.ContextMenu = new ContextMenu();

        foreach (var b in new[] { HdrName, HdrSize, HdrFiles, HdrDate })
            b.Click += (s, e) => { _sort = (string)((Button)s).Tag; UpdateSortHeaders(); RebuildRows(); };
    }

    void UpdateSortHeaders()
    {
        HdrNameT.Text = Loc.T("main.col.name") + (_sort == "name" ? " ▴" : "");
        HdrSizeT.Text = Loc.T("main.col.size") + (_sort == "size" ? " ▾" : "");
        HdrFilesT.Text = Loc.T("main.col.files") + (_sort == "files" ? " ▾" : "");
        HdrDateT.Text = Loc.T("main.col.date") + (_sort == "date" ? " ▾" : "");
    }

    IEnumerable<Node> SortedChildren(Node n)
    {
        var ch = n.Children ?? Node.Empty;
        return _sort switch
        {
            "name" => ch.OrderBy(c => c.IsDir ? 0 : 1).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
            "files" => ch.OrderByDescending(c => c.Files).ThenByDescending(c => c.Size),
            "date" => ch.OrderByDescending(c => c.LastWrite),
            _ => ch,
        };
    }

    void AddRows(List<TreeRow> list, Node n, int depth)
    {
        var row = new TreeRow(n, depth) { Expanded = _expanded.Contains(n) };
        list.Add(row);
        if (row.Expanded && n.Children != null)
            foreach (var c in SortedChildren(n)) AddRows(list, c, depth + 1);
    }

    /// <summary>Rebuilds all rows from the expanded folders (keeps the selection and scroll position).</summary>
    void RebuildRows()
    {
        if (_viewRoot == null) return;
        var selected = SelectedNodes(TreeList);
        var sv = FindScroll(TreeList);
        double off = sv?.VerticalOffset ?? 0;
        var list = new List<TreeRow>();
        AddRows(list, _viewRoot, 0);
        _rows.ReplaceAll(list);
        if (selected.Count > 0)
        {
            var set = new HashSet<Node>(selected);
            foreach (var r in _rows) if (set.Contains(r.Node)) TreeList.SelectedItems.Add(r);
        }
        if (sv != null) Dispatcher.BeginInvoke(() => sv.ScrollToVerticalOffset(off), DispatcherPriority.Loaded);
    }

    static ScrollViewer FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var r = FindScroll(VisualTreeHelper.GetChild(d, i)); if (r != null) return r; }
        return null;
    }

    void Toggle(TreeRow r) { if (r.Expanded) Collapse(r); else Expand(r); }

    void Expand(TreeRow r)
    {
        if (r.Expanded || !r.CanExpand) return;
        r.Expanded = true; _expanded.Add(r.Node); r.Refresh();
        int i = _rows.IndexOfRef(r);
        var list = new List<TreeRow>();
        foreach (var c in SortedChildren(r.Node)) AddRows(list, c, r.Depth + 1);
        var sel = TreeList.SelectedItems.Cast<TreeRow>().ToList();
        _rows.InsertRange(i + 1, list);
        foreach (var s in sel) if (!TreeList.SelectedItems.Contains(s)) TreeList.SelectedItems.Add(s);
    }

    void Collapse(TreeRow r)
    {
        if (!r.Expanded) return;
        r.Expanded = false; _expanded.Remove(r.Node); r.Refresh();
        int i = _rows.IndexOfRef(r);
        int j = i + 1;
        while (j < _rows.Count && _rows[j].Depth > r.Depth) { _expanded.Remove(_rows[j].Node); j++; }
        bool selInside = TreeList.SelectedItems.Cast<TreeRow>().Any(x => { int k = _rows.IndexOfRef(x); return k > i && k < j; });
        _rows.RemoveRange(i + 1, j - i - 1);
        if (selInside || TreeList.SelectedItem == null) { TreeList.SelectedItem = r; }
    }

    TreeRow RowOf(Node n) => _rows.FirstOrDefault(r => r.Node == n);

    /// <summary>Makes the node visible in the list: expands its ancestors, selects it and scrolls to it.</summary>
    void RevealInTree(Node n, bool focus)
    {
        if (_viewRoot == null || n == null) return;
        if (n != _viewRoot && !_viewRoot.IsAncestorOf(n)) return;
        var chain = new List<Node>();
        for (var p = n.Parent; p != null && p != _viewRoot.Parent; p = p.Parent) chain.Add(p);
        chain.Reverse();
        foreach (var a in chain)
        {
            var r = RowOf(a);
            if (r != null && !r.Expanded) Expand(r);
        }
        var row = RowOf(n);
        if (row == null) return;
        TreeList.SelectedItems.Clear();
        TreeList.SelectedItem = row;
        TreeList.ScrollIntoView(row);
        if (focus) Dispatcher.BeginInvoke(() => (TreeList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus(), DispatcherPriority.Background);
    }

    Node SelectedTreeNode() => (TreeList.SelectedItem as TreeRow)?.Node;

    void Tree_KeyDown(object sender, KeyEventArgs e)
    {
        var r = TreeList.SelectedItem as TreeRow;
        if (r == null) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Right:
                if (r.CanExpand && !r.Expanded) Expand(r);
                else if (r.Expanded) { int i = _rows.IndexOfRef(r); if (i + 1 < _rows.Count) SelectRow(_rows[i + 1]); }
                e.Handled = true; break;
            case Key.Left:
                if (r.Expanded) Collapse(r);
                else if (r.Node.Parent != null && r.Node != _viewRoot) { var p = RowOf(r.Node.Parent); if (p != null) SelectRow(p); }
                e.Handled = true; break;
            case Key.Enter when !ctrl:
                if (r.Node.IsDir) Toggle(r); else FileOps.Open(r.Node.FullPath);
                e.Handled = true; break;
        }
    }

    void SelectRow(TreeRow row)
    {
        TreeList.SelectedItems.Clear();
        TreeList.SelectedItem = row;
        TreeList.ScrollIntoView(row);
        Dispatcher.BeginInvoke(() => (TreeList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus(), DispatcherPriority.Background);
    }

    void ShowNodeStatus(Node n)
    {
        string kind = n.IsDir ? FilesText(n.Files) + ", " + FoldersText(n.Dirs) : ExtTable.Name(n.Ext) is { Length: > 0 } x ? Loc.F("main.node.extfile", x) : Loc.T("main.node.file");
        if (n.IsSmall) { Status.Text = $"{n.PathText}   ·   {Fmt.Size(n.Size)}   ·   {Loc.T("main.node.small")}"; return; }
        Status.Text = $"{n.FullPath}   ·   {Fmt.Size(n.Size)}   ·   {kind}   ·   {Fmt.Date(n.LastWrite)}";
    }

    // =====================================================================
    // Map + side panels
    // =====================================================================

    void SetupMap()
    {
        Map.ColorOf = Palette.Of;
        ChkCushion.IsChecked = _settings.Cushion;
        Map.Cushion = _settings.Cushion;
        ChkCushion.Click += (s, e) => { Map.Cushion = ChkCushion.IsChecked == true; Map.Rerender(); };
        Map.NodeClicked += n => { RevealInTree(n, false); ShowNodeStatus(n); };
        Map.NodeDoubleClicked += n =>
        {
            // go one level deeper in the map
            var cur = Map.Root; if (cur == null) return;
            Node step = n;
            while (step.Parent != null && step.Parent != cur) step = step.Parent;
            if (step.Parent == cur && step.IsDir && step.Children?.Length > 0) { Map.Root = step; MapInfo.Text = MapCaption(step); SelectOnMap(SelectedTreeNode()); }
            else if (n.IsSmall) FileOps.OpenFolder(n.Parent.FullPath);
            else if (!n.IsDir) FileOps.Open(n.FullPath);
        };
        Map.NodeRightClicked += n =>
        {
            if (n.IsSmall) n = n.Parent;
            if (n == null) return;
            var m = BuildMenu(new List<Node> { n }, "map");
            m.PlacementTarget = Map; m.IsOpen = true;
        };
        Map.HoverChanged += n => { MapInfo.Text = n == null ? MapCaption(Map.Root) : $"{n.PathText}  ·  {Fmt.Size(n.Size)}"; };
        BtnMapUp.Click += (s, e) => MapUp();

        SideTypes.Checked += (s, e) => { ExtList.Visibility = Visibility.Visible; BigList.Visibility = Visibility.Collapsed; };
        SideBig.Checked += (s, e) => { ExtList.Visibility = Visibility.Collapsed; BigList.Visibility = Visibility.Visible; };

        ExtList.PreviewMouseLeftButtonDown += (s, e) =>
        {
            var item = ItemsControl.ContainerFromElement(ExtList, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (item != null && item.IsSelected) { ExtList.SelectedItem = null; e.Handled = true; }
        };
        ExtList.SelectionChanged += (s, e) =>
        {
            Map.HighlightExt = ExtList.SelectedItem is ExtRow r ? r.Ext : (ushort)0xFFFF;
            Map.Rerender();
        };
        BigList.SelectionChanged += (s, e) => { if (BigList.SelectedItem is HitRow h) { RevealInTree(h.Node, false); ShowNodeStatus(h.Node); } };
        BigList.MouseDoubleClick += (s, e) => { if ((e.OriginalSource as FrameworkElement)?.DataContext is HitRow h) FileOps.Open(h.Node.FullPath); };
        BigList.ContextMenuOpening += (s, e) =>
        {
            var nodes = SelectedNodes(BigList);
            if (nodes.Count == 0) { e.Handled = true; return; }
            BigList.ContextMenu = BuildMenu(nodes, "big");
        };
        BigList.ContextMenu = new ContextMenu();
        BigList.PreviewKeyDown += (s, e) => { if (HandleCommonKeys(e, SelectedNodes(BigList))) e.Handled = true; };
    }

    void MapUp()
    {
        var cur = Map.Root;
        if (cur == null || cur == _viewRoot || cur.Parent == null) return;
        Map.Root = cur.Parent; MapInfo.Text = MapCaption(cur.Parent); SelectOnMap(SelectedTreeNode());
    }

    string MapCaption(Node n) => n == null ? "" : $"{n.FullPath}  ·  {Fmt.Size(n.Size)}";

    async void UpdateSideLists()
    {
        var root = _viewRoot;
        if (root == null) return;
        var res = await Task.Run(() =>
        {
            int ec = ExtTable.Count + 1;
            var size = new long[Math.Max(ec, 65536)]; var cnt = new int[size.Length];
            var top = new PriorityQueue<Node, long>();
            foreach (var n in Scanner.Walk(root))
            {
                if (n.IsDir || n.IsSmall) continue;
                size[n.Ext] += n.Size; cnt[n.Ext]++;
                if (top.Count < 300) top.Enqueue(n, n.Size);
                else if (n.Size > top.Peek().Size) { top.Dequeue(); top.Enqueue(n, n.Size); }
            }
            var exts = Enumerable.Range(0, size.Length).Where(i => cnt[i] > 0).OrderByDescending(i => size[i]).ToList();
            var big = new List<Node>(); while (top.Count > 0) big.Add(top.Dequeue()); big.Reverse();
            return (exts, size, cnt, big);
        });
        if (_viewRoot != root) return;

        Array.Clear(Palette.ExtColors);
        int k = 0;
        foreach (var e in res.exts) { if (k >= Palette.Colors.Length) break; if (e == 0) continue; Palette.ExtColors[e] = Palette.Colors[k++]; }
        long max = res.exts.Count > 0 ? res.size[res.exts[0]] : 1;
        var rows = res.exts.Take(400).Select(e =>
        {
            string en = ExtTable.Name((ushort)e);
            var kind = Kinds.OfExt(en);
            string kn = kind switch
            {
                Kind.All => "", Kind.Folder => Loc.T("main.extkind.folder"), Kind.Document => Loc.T("main.extkind.doc"), Kind.Image => Loc.T("main.extkind.image"),
                Kind.Video => Loc.T("main.extkind.video"), Kind.Audio => Loc.T("main.extkind.audio"), Kind.Archive => Loc.T("main.extkind.archive"),
                Kind.Program => Loc.T("main.extkind.program"), Kind.Code => Loc.T("main.extkind.code"), _ => "",
            };
            return new ExtRow
            {
                Ext = (ushort)e,
                Name = (e == 0 ? Loc.T("main.ext.none") : "." + en) + (kn.Length > 0 ? "  ·  " + kn : ""),
                Swatch = Palette.Brush(Palette.ExtColors[e] != 0 ? Palette.ExtColors[e] : Palette.Other),
                SizeText = Fmt.Size(res.size[e]),
                CountText = Fmt.Count(res.cnt[e]),
                BarWidth = Math.Max(2, 170.0 * res.size[e] / Math.Max(1, max)),
            };
        }).ToList();
        ExtList.ItemsSource = rows;
        BigList.ItemsSource = res.big.Select(n => HitRow.From(n)).ToList();
        Map.HighlightExt = 0xFFFF;
        Map.Rerender();
        foreach (var r in _rows) r.Refresh();
    }

    // =====================================================================
    // Search
    // =====================================================================

    void SetupSearch()
    {
        SearchBox.TextChanged += (s, e) =>
        {
            bool has = SearchBox.Text.Length > 0;
            SearchHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            SearchKeyHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            BtnClearSearch.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            if (has && SearchView.Visibility != Visibility.Visible) ShowSearchMode(false);
            _searchTimer.Stop(); _searchTimer.Start();
        };
        SearchBox.GotKeyboardFocus += (s, e) => SearchBorder.BorderBrush = (Brush)FindResource("Accent");
        SearchBox.LostKeyboardFocus += (s, e) => SearchBorder.BorderBrush = (Brush)FindResource("Line");
        SearchBox.PreviewMouseLeftButtonUp += (s, e) => { if (SearchView.Visibility != Visibility.Visible) ShowSearchMode(false); };
        _searchTimer.Tick += (s, e) => { _searchTimer.Stop(); RunSearch(); };
        BtnClearSearch.Click += (s, e) => { SearchBox.Clear(); SearchBox.Focus(); };
        SearchBox.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (SearchBox.Text.Length > 0) SearchBox.Clear();
                else if (_openedByHotkey && _tray != null) HideToTray();
                else { TabMap.IsChecked = true; TreeList.Focus(); }
                e.Handled = true;
            }
            else if (e.Key == Key.Down && HitList.Items.Count > 0)
            {
                HitList.SelectedIndex = HitList.Items.Count > 1 ? 1 : 0;
                FocusHit(); e.Handled = true;
            }
            else if (e.Key == Key.Enter && HitList.Items.Count > 0)
            {
                _searchTimer.Stop();
                var h = (HitList.SelectedItem ?? HitList.Items[0]) as HitRow;
                if (h != null) { if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) RevealFromSearch(h.Node, true); else OpenFromSearch(h.Node); }
                e.Handled = true;
            }
        };

        foreach (var panel in new Panel[] { KindChips, SizeChips, DateChips, SortChips })
            foreach (var rb in panel.Children.OfType<RadioButton>()) rb.Checked += (s, e) => { if (IsLoaded) RunSearch(); };

        HitList.MouseDoubleClick += (s, e) => { if ((e.OriginalSource as FrameworkElement)?.DataContext is HitRow h) OpenFromSearch(h.Node); };
        HitList.PreviewKeyDown += (s, e) =>
        {
            var nodes = SelectedNodes(HitList);
            if (e.Key == Key.Enter && nodes.Count > 0)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) RevealFromSearch(nodes[0], true); else OpenFromSearch(nodes[0]);
                e.Handled = true;
            }
            else if (e.Key == Key.Up && HitList.SelectedIndex <= 0) { SearchBox.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
            else if (HandleCommonKeys(e, nodes)) e.Handled = true;
            else if (e.Key >= Key.A && e.Key <= Key.Z && Keyboard.Modifiers == ModifierKeys.None) { SearchBox.Focus(); SearchBox.CaretIndex = SearchBox.Text.Length; }
        };
        HitList.SelectionChanged += (s, e) => { if (HitList.SelectedItem is HitRow h) ShowNodeStatus(h.Node); };
        HitList.ContextMenuOpening += (s, e) =>
        {
            var nodes = SelectedNodes(HitList);
            if (nodes.Count == 0) { e.Handled = true; return; }
            HitList.ContextMenu = BuildMenu(nodes, "search");
        };
        HitList.ContextMenu = new ContextMenu();

        BtnScope.Click += (s, e) =>
        {
            var m = new ContextMenu { PlacementTarget = BtnScope, Placement = PlacementMode.Bottom };
            m.Items.Add(MI(Loc.T("main.scope.all"), "\uE8CC", () => SetScope(null, Loc.T("main.scope.all"))));
            foreach (var d in _drives.Where(d => d.Node != null))
                m.Items.Add(MI(d.Title, "\uEDA2", () => SetScope(d.Node, d.Root.TrimEnd('\\'))));
            var sel = SelectedTreeNode();
            if (sel != null) { var dir = sel.IsDir ? sel : sel.Parent; if (dir != null) m.Items.Add(MI(Loc.F("main.scope.mapfolder", dir.Name), "\uE8B7", () => SetScope(dir, dir.Name))); }
            m.Items.Add(new Separator());
            m.Items.Add(MI(Loc.T("main.scope.pick"), "\uE838", () =>
            {
                var dlg = new OpenFolderDialog { Title = Loc.T("main.scope.pick.title") };
                if (dlg.ShowDialog(this) != true) return;
                var p = Scanner.NormalizeRoot(dlg.FolderName);
                var drive = _drives.FirstOrDefault(d => d.Node != null && p.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase));
                var n = drive == null ? null : Scanner.FindPath(drive.Node, p);
                if (n == null) Dialog.Info(this, Loc.T("main.scope.notfound.title"), Loc.T("main.scope.notfound.text"));
                else SetScope(n, n.Name);
            }));
            m.IsOpen = true;
        };
    }

    void SetScope(Node n, string label)
    {
        _scopeNode = n; _scopeLabel = label;
        ScopeText.Text = label;
        RunSearch();
    }

    void FocusHit()
    {
        HitList.UpdateLayout();
        var item = HitList.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, HitList.SelectedIndex)) as ListBoxItem;
        if (HitList.SelectedIndex < 0) HitList.SelectedIndex = 0;
        HitList.ScrollIntoView(HitList.SelectedItem);
        (item ?? HitList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
    }

    string Chip(Panel p) => p.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "";

    async void RunSearch()
    {
        if (!IsLoaded) return;
        string text = SearchBox.Text;
        var q = SearchQuery.Parse(text);
        if (q.Kind == Kind.All && Enum.TryParse<Kind>(Chip(KindChips), out var k)) q.Kind = k;
        if (q.MinSize < 0 && long.TryParse(Chip(SizeChips), out var mb) && mb > 0) q.MinSize = mb << 20;
        if (int.TryParse(Chip(DateChips), out var days) && days > 0)
        {
            var since = days switch { 1 => DateTime.Today, 7 => DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7)), 31 => new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1), _ => new DateTime(DateTime.Today.Year, 1, 1) };
            q.MinDate = since.ToUniversalTime().Ticks;
        }
        if (q.Scope == null && _scopeNode != null && (_scopeNode.Flags & NodeFlags.Gone) == 0) q.Scope = _scopeNode;
        string sort = Chip(SortChips);

        RecentPanel.Children.Clear();
        bool empty = q.IsEmpty;
        if (empty && text.Trim().Length == 0 && _settings.Recent.Count > 0)
        {
            RecentPanel.Children.Add(new TextBlock { Text = Loc.T("main.search.recent"), Foreground = (Brush)FindResource("TextFaint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            foreach (var r in _settings.Recent.Take(6))
            {
                var b = new Button { Content = r, Height = 26, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 6, 0), FontSize = 12 };
                b.Click += (s, e) => { SearchBox.Text = r; SearchBox.CaretIndex = r.Length; SearchBox.Focus(); };
                RecentPanel.Children.Add(b);
            }
            RecentPanel.Visibility = Visibility.Visible;
        }
        else RecentPanel.Visibility = Visibility.Collapsed;
        ShowAppMatches(empty || q.HasFilter || q.Scope != null ? "" : text); // apps aren't shown in a filtered search

        if (!_indexReady)
        {
            HitList.ItemsSource = null;
            ResultTitle.Text = Loc.T(empty ? "main.search.recentchanged" : "main.search.results");
            ResultInfo.Text = "";
            SearchEmpty.Visibility = Visibility.Visible;
            SearchEmptyTitle.Text = Loc.T("main.search.notready.title");
            SearchEmptyText.Text = Loc.T("main.search.notready.text");
            return;
        }

        int seq = ++_searchSeq;
        var idx = _index;
        var sw = Stopwatch.StartNew();
        var (hits, total, fuzzy) = await Task.Run(() =>
        {
            var r = idx.Query(q, 500, out int t, out bool f, out int sim);
            return (r, t, (f, sim));
        });
        sw.Stop();
        if (seq != _searchSeq) return;

        IEnumerable<SearchHit> ordered = sort switch
        {
            "size" => hits.OrderBy(h => h.Fuzzy).ThenByDescending(h => h.Node.Size),
            "date" => hits.OrderBy(h => h.Fuzzy).ThenByDescending(h => h.Node.LastWrite),
            "name" => hits.OrderBy(h => h.Fuzzy).ThenBy(h => h.Node.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => hits,
        };
        var rows = ordered.Select(h => HitRow.From(h.Node, h.Score, h.MatchPos, h.MatchLen)).ToList();
        HitList.ItemsSource = rows;
        if (rows.Count > 0) { HitList.SelectedIndex = 0; HitList.ScrollIntoView(rows[0]); }

        ResultTitle.Text = Loc.T(empty ? (q.HasFilter ? "main.search.filtered" : "main.search.recentchanged") : "main.search.results");
        string info = Loc.P("main.search.info", total, Fmt.Count(total), sw.ElapsedMilliseconds);
        if (total > rows.Count) info += " · " + Loc.F("main.search.top", rows.Count);
        if (fuzzy.Item1) info += " · " + Loc.T("main.search.fuzzy");
        else if (fuzzy.Item2 > 0) info += " · " + Loc.P("main.search.similar", fuzzy.Item2, fuzzy.Item2);
        ResultInfo.Text = info;
        SearchEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0)
        {
            SearchEmptyTitle.Text = Loc.T(AppPanel.Visibility == Visibility.Visible ? "main.search.nofiles" : "main.search.none");
            SearchEmptyText.Text = Loc.T(q.HasFilter || _scopeNode != null ? "main.search.none.filtered" : "main.search.none.text");
            if (AppPanel.Visibility == Visibility.Visible) SearchEmptyText.Text = Loc.T("main.search.none.apps");
        }
    }

    void OpenFromSearch(Node n)
    {
        RememberSearch(n);
        FileOps.Open(n.FullPath);
        if (_openedByHotkey && _tray != null) HideToTray(); // if opened via the hotkey, get out of the way once done
    }

    void RevealFromSearch(Node n, bool explorer)
    {
        RememberSearch(n);
        if (explorer) FileOps.ShowInExplorer(n.FullPath); else ShowInMap(n);
    }

    void RememberSearch(Node n)
    {
        if (_startArgs.Any(x => x.StartsWith("--shot="))) return;
        _settings.AddRecent(SearchBox.Text);
        var p = n.FullPath;
        _settings.AddFavored(p);
        _index.Favored.Add(p);
        _settings.Save();
    }

    void ShowInMap(Node n)
    {
        var root = n.Root;
        if (_viewRoot == null || !(_viewRoot == n || _viewRoot.IsAncestorOf(n))) ShowAnalysis(root);
        else { TabMap.IsChecked = true; ShowMapMode(); }
        RevealInTree(n, true);
        SelectOnMap(n);
    }

    /// <summary>Draws the selection on the map; if the map itself (the root) is selected, no thick frame is drawn around the whole map.</summary>
    void SelectOnMap(Node n) => Map.Selected = n == null || n == Map.Root ? null : n;

    // =====================================================================
    // Actions: open, delete, move, refresh
    // =====================================================================

    void SetupActions()
    {
        BtnOpen.Click += (s, e) => { var n = SelectedNodes(TreeList).FirstOrDefault(); if (n != null) FileOps.Open(n.FullPath); };
        BtnExplorer.Click += (s, e) => { var n = SelectedNodes(TreeList).FirstOrDefault(); if (n != null) FileOps.ShowInExplorer(n.FullPath); };
        BtnDelete.Click += (s, e) => DeleteNodes(SelectedNodes(TreeList), (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        BtnMove.Click += (s, e) => MoveNodes(SelectedNodes(TreeList));
        BtnRefresh.Click += (s, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { RefreshWholeRoot(); return; }
            var n = SelectedTreeNode() ?? _viewRoot; if (n != null) RefreshNode(n);
        };
    }

    /// <summary>Selected nodes; if a folder and its contents are selected together, only the folder is kept.</summary>
    List<Node> SelectedNodes(ListBox list)
    {
        var nodes = new List<Node>();
        foreach (var o in list.SelectedItems)
        {
            if (o is TreeRow r) { if (!r.Node.IsSmall) nodes.Add(r.Node); } // no actions on the small-files aggregate
            else if (o is HitRow h) nodes.Add(h.Node);
        }
        nodes = nodes.Where(n => (n.Flags & NodeFlags.Gone) == 0).Distinct().ToList();
        return nodes.Where(n => !nodes.Any(o => o != n && o.IsAncestorOf(n))).ToList();
    }

    bool HandleCommonKeys(KeyEventArgs e, List<Node> nodes)
    {
        if (nodes.Count == 0) return false;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Delete: DeleteNodes(nodes, shift); return true;
            case Key.C when ctrl: Clipboard.SetText(string.Join(Environment.NewLine, nodes.Select(n => n.FullPath))); Status.Text = Loc.F("main.status.pathcopied", nodes[0].FullPath); return true;
            case Key.E when ctrl: FileOps.ShowInExplorer(nodes[0].FullPath); return true;
            case Key.M when ctrl: MoveNodes(nodes); return true;
            case Key.F5: RefreshNode(nodes[0]); return true;
        }
        return false;
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (HelpOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape || e.Key == Key.Enter) { HelpOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
            return;
        }
        if (e.Key == Key.F && ctrl) { ShowSearchMode(true); e.Handled = true; return; }
        if (e.Key == Key.F1) { HelpOverlay.Visibility = Visibility.Visible; e.Handled = true; return; }
        if (e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            // from the map → drives; from drives/search/maintenance → home page
            if (MapView.Visibility == Visibility.Visible) ShowHome(); else ShowLaunch();
            e.Handled = true; return;
        }

        if (MapView.Visibility == Visibility.Visible && !SearchBox.IsKeyboardFocused)
        {
            if (e.Key == Key.F5 && ctrl) { RefreshWholeRoot(); e.Handled = true; return; }
            if (e.Key == Key.Back) { MapUp(); e.Handled = true; return; }
            if (TreeList.IsKeyboardFocusWithin && HandleCommonKeys(e, SelectedNodes(TreeList))) { e.Handled = true; return; }
            if (e.Key == Key.F5) { var n = SelectedTreeNode() ?? _viewRoot; if (n != null) RefreshNode(n); e.Handled = true; return; }
        }
        // typing a letter while not in a list switches to search
        if (!SearchBox.IsKeyboardFocused && !ctrl && Keyboard.Modifiers == ModifierKeys.None && e.Key >= Key.A && e.Key <= Key.Z
            && HomeView.Visibility == Visibility.Visible)
        {
            ShowSearchMode(true);
        }
    }

    ContextMenu BuildMenu(List<Node> nodes, string source)
    {
        var m = new ContextMenu();
        var first = nodes[0];
        bool one = nodes.Count == 1;
        if (one)
        {
            m.Items.Add(MI(Loc.T(first.IsDir ? "main.menu.openfolder" : "main.menu.open"), "\uE8E5", () => { if (source == "search") OpenFromSearch(first); else FileOps.Open(first.FullPath); }, "Enter"));
            m.Items.Add(MI(Loc.T("main.menu.showexplorer"), "\uEC50", () => { if (source == "search") RememberSearch(first); FileOps.ShowInExplorer(first.FullPath); }, "Ctrl+E"));
        }
        m.Items.Add(MI(one ? Loc.T("main.menu.copypath") : Loc.F("main.menu.copypaths", nodes.Count), "\uE8C8", () => { Clipboard.SetText(string.Join(Environment.NewLine, nodes.Select(n => n.FullPath))); Status.Text = Loc.T("main.status.copied"); }, "Ctrl+C"));
        if (one) m.Items.Add(MI(Loc.T("main.menu.properties"), "\uE946", () => FileOps.Properties(first.FullPath)));
        if (one) m.Items.Add(MI(Loc.T("main.menu.virusscan"), "\uEA18", () => VirusScan(first)));
        m.Items.Add(new Separator());
        if (one && source != "tree") m.Items.Add(MI(Loc.T("main.menu.showmap"), "\uE9F9", () => ShowInMap(first)));
        if (one && source == "map" && first.Parent != null)
        {
            var dir = first.IsDir ? first : first.Parent;
            m.Items.Add(MI(Loc.T("main.menu.focusmap"), "\uE71E", () => { Map.Root = dir; MapInfo.Text = MapCaption(dir); SelectOnMap(SelectedTreeNode()); }));
        }
        if (one && first.IsDir) m.Items.Add(MI(Loc.T("main.menu.searchhere"), "\uE721", () => { SetScope(first, first.Name); ShowSearchMode(true); }));
        if (one) m.Items.Add(MI(Loc.T("main.menu.rescan"), "\uE72C", () => RefreshNode(first), "F5"));
        m.Items.Add(new Separator());
        long total = nodes.Sum(n => n.Size);
        m.Items.Add(MI(Loc.T("main.menu.move"), "\uE8DE", () => MoveNodes(nodes), "Ctrl+M"));
        m.Items.Add(MI(Loc.F("main.menu.recycle", Fmt.Size(total)), "\uE74D", () => DeleteNodes(nodes, false), "Del"));
        m.Items.Add(MI(Loc.T("main.menu.deleteperm"), "\uE894", () => DeleteNodes(nodes, true), "Shift+Del"));
        return m;
    }

    MenuItem MI(string text, string glyph, Action act, string gesture = null)
    {
        var mi = new MenuItem
        {
            Header = text,
            Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            InputGestureText = gesture ?? "",
        };
        mi.Click += (s, e) => act();
        return mi;
    }

    void MoveNodes(List<Node> nodes, string destDir = null)
    {
        nodes = nodes.Where(n => !n.IsRoot && n.Parent != null).ToList();
        if (nodes.Count == 0) return;
        if (destDir == null)
        {
            var dlg = new OpenFolderDialog { Title = nodes.Count == 1 ? Loc.F("main.move.title.single", nodes[0].Name) : Loc.F("main.move.title", nodes.Count) };
            if (dlg.ShowDialog(this) != true) return;
            destDir = dlg.FolderName;
        }
        var dest = Scanner.NormalizeRoot(destDir);
        var paths = nodes.Select(n => n.FullPath).ToList();
        if (paths.Any(p => dest.Equals(p, StringComparison.OrdinalIgnoreCase) || dest.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
        { Dialog.Info(this, Loc.T("main.move.self.title"), Loc.T("main.move.self.text")); return; }
        if (nodes.Any(n => n.Parent.FullPath.Equals(dest, StringComparison.OrdinalIgnoreCase)))
        { Dialog.Info(this, Loc.T("main.move.same.title"), Loc.T("main.move.same.text")); return; }

        FileOps.Move(this, paths, dest, out _);
        int moved = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (FileOps.Exists(paths[i])) continue;
            moved++; RemoveNode(nodes[i]);
        }
        // if the destination is on a scanned drive, refresh that folder
        var target = FindNodeAnywhere(dest);
        if (target != null) RefreshNode(target, quiet: true);
        AfterTreeChange();
        Status.Text = Loc.P("main.move.done", moved, moved, dest);
    }

    /// <summary>Looks up the path in all scanned trees (the visible root, drives, separately scanned folders).</summary>
    Node FindNodeAnywhere(string path)
    {
        var roots = new List<Node>();
        if (_viewRoot != null) roots.Add(_viewRoot.Root);
        roots.AddRange(_drives.Where(d => d.Node != null).Select(d => d.Node));
        roots.AddRange(_extraRoots.Values);
        foreach (var r in roots.Distinct())
        {
            var n = Scanner.FindPath(r, path);
            if (n != null && (n.Flags & NodeFlags.Gone) == 0) return n;
        }
        return null;
    }

    void RemoveNode(Node n)
    {
        var parent = n.Parent;
        if (parent == null) return;
        _expanded.Remove(n);
        Scanner.MarkGone(n);
        Scanner.RemoveChild(parent, n);
        if (Map.Root != null && (Map.Root == n || n.IsAncestorOf(Map.Root))) Map.Root = parent;
    }

    async void RefreshNode(Node n, bool quiet = false)
    {
        if (n == null) return;
        if (!n.IsDir) n = n.Parent;
        if (n == null) return;
        if (n.IsRoot && n.Parent == null) { RefreshWholeRoot(); return; }
        string path = n.FullPath;
        if (!Directory.Exists(path)) { RemoveNode(n); AfterTreeChange(); return; }
        if (!quiet) Status.Text = Loc.F("main.status.rescanning", path);
        var sc = new Scanner();
        Node fresh;
        try { fresh = await Task.Run(() => sc.Scan(path, CancellationToken.None, n.Parent)); }
        catch (Exception ex) { Status.Text = Loc.F("main.status.refreshfail", ex.Message); return; }
        if ((n.Flags & NodeFlags.Gone) != 0 || n.Parent == null) return;
        bool wasExpanded = _expanded.Contains(n);
        var parent = n.Parent;
        Scanner.MarkGone(n);
        _expanded.Remove(n);
        Scanner.ReplaceChild(parent, n, fresh);
        if (wasExpanded) _expanded.Add(fresh);
        if (_viewRoot == n) { _viewRoot = fresh; _expanded.Add(fresh); }
        if (Map.Root == n) { Map.Root = fresh; MapInfo.Text = MapCaption(fresh); }
        AfterTreeChange();
        var row = RowOf(fresh);
        if (row != null && !quiet) SelectRow(row);
        if (!quiet) Status.Text = Loc.P("main.status.refreshed", fresh.Files, path, Fmt.Size(fresh.Size), Fmt.Count(fresh.Files));
    }

    void RefreshWholeRoot()
    {
        if (_viewRoot == null) return;
        var root = _viewRoot.Root;
        var card = _drives.FirstOrDefault(d => d.Node == root);
        if (card != null) { _wantOpen = _viewRoot.FullPath; ShowMapPlaceholder(_viewRoot.FullPath); _ = ScanDrive(card); }
        else OpenPath(root.FullPath);
    }

    /// <summary>After the tree changes, refreshes the list, map, side panels, drive cards and the search index.</summary>
    void AfterTreeChange()
    {
        RebuildRows();
        Map.Rerender();
        MapInfo.Text = MapCaption(Map.Root);
        UpdateSummary();
        UpdateSideLists();
        foreach (var d in _drives) d.RefreshSpace();
        ScheduleIndex();
    }
}
