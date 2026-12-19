using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tidy.Care;

/// <summary>
/// "Programs": installed programs with their real sizes; uninstalling always uses the program's own uninstaller,
/// and afterwards the folders left behind are only shown (the ticked ones go to the Recycle Bin).
/// </summary>
public sealed class UninstallView : UserControl
{
    readonly ICareHost _host;
    readonly UninstallEnv _env = UninstallEnv.Default();
    readonly string _group = Guid.NewGuid().ToString("N");

    // data
    List<ProgramEntry> _programs = new();
    List<StoreApp> _store;
    readonly Dictionary<object, Row> _rows = new();
    bool _storeMode;
    string _sort = "size";
    string _filter = "";
    DateTime _loadedAt;
    CancellationTokenSource _loadCts, _storeCts, _waitCts;
    bool _running;   // an uninstaller is running
    bool _deskLoading, _storeLoading;
    string _deskError, _storeError;
    RadioButton _kDesk, _kStore;
    TextBlock _colName;

    // UI
    readonly ListBox _list;
    readonly TextBlock _summary;
    readonly TextBox _search;
    readonly TextBlock _searchHint;
    readonly Button _searchClear;
    readonly Border _banner;
    readonly TextBlock _bannerText;
    readonly ProgressBar _bannerBar;
    readonly Button _bannerButton;
    Action _bannerAction;
    readonly Grid _listArea;
    readonly Grid _overlay;
    readonly TextBlock _overlayTitle, _overlayText;
    readonly ProgressBar _overlayBar;
    readonly Button _overlayButton;
    Action _overlayAction;
    readonly TextBlock _footer;
    readonly TextBlock _colDate;
    readonly Grid _leftPanel;
    readonly StackPanel _leftRows = new();
    readonly TextBlock _leftTitle, _leftSub, _leftSel;
    readonly StackPanel _leftAdmin;
    readonly Button _leftGo, _leftClose;
    readonly Grid _leftBody;
    readonly StackPanel _leftBusy;
    readonly TextBlock _leftBusyText;

    // leftover panel state
    ProgramEntry _leftFor;
    List<Leftover> _leftovers = new();

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style St(string k) => (Style)Application.Current.FindResource(k);
    static FontFamily Icons => (FontFamily)Application.Current.FindResource("Icons");

    sealed class Row
    {
        public ProgramEntry P;
        public StoreApp S;
        public Grid Root;
        public Border IconBox;
        public TextBlock SizeText, SizeNote;
        public Border BarFill;
        public FrameworkElement Bar;
        public FrameworkElement Actions;
        public Button Remove;
        public string Fold;
        public string Name => P?.Name ?? S.DisplayName;
        public long Size => P?.Size ?? S.Size;
        public DateTime Date => P?.InstallDate ?? S.Date;
    }

    public UninstallView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                       // header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                       // action bar
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                       // uninstaller banner
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });  // list
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                       // footer

        // ---------- header ----------
        var head = new Grid { Margin = new Thickness(2, 4, 0, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = Loc.T("uninst.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock
        {
            Text = Loc.T("uninst.subtitle"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 24, 0), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left,
        });
        head.Children.Add(titles);
        _summary = new TextBlock { FontSize = 13.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 4, 2), Foreground = B("TextDim") };
        Grid.SetColumn(_summary, 1);
        head.Children.Add(_summary);
        root.Children.Add(head);

        // ---------- action bar ----------
        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 12), LastChildFill = false };
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // search box
        var sg = new Grid();
        sg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        sg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sg.Children.Add(new TextBlock { Text = "\uE721", FontFamily = Icons, FontSize = 13, Foreground = B("TextFaint"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        _searchHint = new TextBlock { Text = Loc.T("uninst.search.hint"), Foreground = B("TextFaint"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        Grid.SetColumn(_searchHint, 1);
        sg.Children.Add(_searchHint);
        _search = new TextBox { Style = St("PlainTextBox"), FontSize = 13, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 4, 0) };
        Grid.SetColumn(_search, 1);
        sg.Children.Add(_search);
        _searchClear = new Button { Style = St("IconButton"), Content = "\uE711", FontSize = 10, Width = 28, Height = 28, Foreground = B("TextDim"), Visibility = Visibility.Collapsed, ToolTip = Loc.T("uninst.search.clear"), Margin = new Thickness(0, 0, 3, 0) };
        _searchClear.Click += (s, e) => { _search.Text = ""; _search.Focus(); };
        Grid.SetColumn(_searchClear, 2);
        sg.Children.Add(_searchClear);
        var searchBox = new Border { Width = 280, Height = 34, CornerRadius = new CornerRadius(8), Background = B("Bg1"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), Child = sg, Cursor = Cursors.IBeam };
        searchBox.MouseLeftButtonDown += (s, e) => _search.Focus();
        _search.GotKeyboardFocus += (s, e) => searchBox.BorderBrush = B("Accent");
        _search.LostKeyboardFocus += (s, e) => searchBox.BorderBrush = B("Line");
        _search.TextChanged += (s, e) =>
        {
            _filter = _search.Text.Trim();
            _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _searchClear.Visibility = _search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Refresh(true);
        };
        _search.PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && _search.Text.Length > 0) { _search.Text = ""; e.Handled = true; } };
        DockPanel.SetDock(searchBox, Dock.Left);
        bar.Children.Add(searchBox);

        // kind selection
        var kinds = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _kDesk = Chip(Loc.T("uninst.kind.desktop"), "k" + _group, true);
        _kStore = Chip(Loc.T("uninst.kind.store"), "k" + _group, false);
        _kDesk.Checked += (s, e) => SetMode(false);
        _kStore.Checked += (s, e) => SetMode(true);
        kinds.Children.Add(_kDesk);
        kinds.Children.Add(_kStore);
        DockPanel.SetDock(kinds, Dock.Left);
        bar.Children.Add(kinds);

        // right: refresh + sort
        var refresh = new Button { Height = 34, Padding = new Thickness(12, 0, 14, 0), Margin = new Thickness(12, 0, 0, 0), ToolTip = Loc.T("uninst.refresh.tip") };
        refresh.Content = IconText("\uE72C", Loc.T("uninst.refresh"));
        refresh.Click += async (s, e) => { if (_storeMode) await LoadStore(); else await LoadDesktop(); };
        DockPanel.SetDock(refresh, Dock.Right);
        bar.Children.Add(refresh);
        var sorts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sorts.Children.Add(new TextBlock { Text = Loc.T("uninst.sort"), Style = St("Label"), Foreground = B("TextFaint"), Margin = new Thickness(0, 0, 10, 0) });
        foreach (var (key, text) in new[] { ("size", Loc.T("uninst.sort.size")), ("name", Loc.T("uninst.sort.name")), ("date", Loc.T("uninst.sort.date")) })
        {
            var c = Chip(text, "s" + _group, key == _sort);
            c.Checked += (s, e) => { _sort = key; Refresh(true); };
            sorts.Children.Add(c);
        }
        DockPanel.SetDock(sorts, Dock.Right);
        bar.Children.Add(sorts);

        // ---------- uninstaller-running banner ----------
        var bg = new Grid();
        bg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _bannerBar = new ProgressBar { IsIndeterminate = true, Width = 90, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 16, 0) };
        bg.Children.Add(_bannerBar);
        _bannerText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, LineHeight = 19 };
        Grid.SetColumn(_bannerText, 1);
        bg.Children.Add(_bannerText);
        _bannerButton = new Button { Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _bannerButton.Click += (s, e) => _bannerAction?.Invoke();
        Grid.SetColumn(_bannerButton, 2);
        bg.Children.Add(_bannerButton);
        _banner = new Border { Background = B("Bg2"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 10, 10, 10), Margin = new Thickness(0, 0, 0, 12), Child = bg, Visibility = Visibility.Collapsed };
        Grid.SetRow(_banner, 2);
        root.Children.Add(_banner);

        // ---------- list card ----------
        var card = new Grid();
        _listArea = new Grid();
        _listArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _listArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var cols = RowColumns(new Grid { Margin = new Thickness(14, 10, 22, 6) });
        _colName = ColHead(Loc.T("uninst.col.program"), 1, HorizontalAlignment.Left);
        cols.Children.Add(_colName);
        _colDate = ColHead(Loc.T("uninst.col.installed"), 2, HorizontalAlignment.Left);
        cols.Children.Add(_colDate);
        cols.Children.Add(ColHead(Loc.T("uninst.col.size"), 3, HorizontalAlignment.Right));
        _listArea.Children.Add(cols);
        _listArea.Children.Add(new Border { Height = 1, Background = B("Line"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 0) });
        _list = new ListBox { Style = St("PlainList"), Padding = new Thickness(0, 4, 0, 4) };
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Standard);
        _list.SelectionChanged += (s, e) =>
        {
            foreach (var o in e.RemovedItems) if (o is Grid g && g.Tag is Row r) ShowActions(r, g.IsMouseOver);
            foreach (var o in e.AddedItems) if (o is Grid g && g.Tag is Row r) ShowActions(r, true);
        };
        _list.KeyDown += (s, e) => { if (e.Key == Key.Delete && _list.SelectedItem is Grid g && g.Tag is Row r) { e.Handled = true; Uninstall(r); } };
        Grid.SetRow(_list, 1);
        _listArea.Children.Add(_list);
        card.Children.Add(_listArea);

        // loading / empty / error overlay
        _overlay = new Grid { Visibility = Visibility.Collapsed, Background = B("Bg1") };
        var ov = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 460 };
        _overlayTitle = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _overlayText = new TextBlock { Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        _overlayBar = new ProgressBar { IsIndeterminate = true, Width = 240, Margin = new Thickness(0, 16, 0, 0) };
        _overlayButton = new Button { Height = 32, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        _overlayButton.Click += (s, e) => _overlayAction?.Invoke();
        ov.Children.Add(_overlayTitle);
        ov.Children.Add(_overlayText);
        ov.Children.Add(_overlayBar);
        ov.Children.Add(_overlayButton);
        _overlay.Children.Add(ov);
        card.Children.Add(_overlay);

        // leftover panel
        _leftPanel = new Grid { Visibility = Visibility.Collapsed, Background = B("Bg1") };
        _leftPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _leftPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _leftPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var lh = new Grid { Margin = new Thickness(20, 18, 20, 12) };
        lh.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lh.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lh.Children.Add(new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = new SolidColorBrush(Color.FromArgb(0x26, 0x3D, 0xDC, 0x97)), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0),
            Child = new TextBlock { Text = "\uE73E", FontFamily = Icons, FontSize = 15, Foreground = B("Music"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        var lht = new StackPanel();
        _leftTitle = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _leftSub = new TextBlock { Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), LineHeight = 19 };
        lht.Children.Add(_leftTitle);
        lht.Children.Add(_leftSub);
        Grid.SetColumn(lht, 1);
        lh.Children.Add(lht);
        _leftPanel.Children.Add(lh);

        _leftBody = new Grid();
        _leftBody.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _leftRows, Padding = new Thickness(0, 0, 0, 6) });
        _leftBusy = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _leftBusyText = new TextBlock { Foreground = B("TextDim"), HorizontalAlignment = HorizontalAlignment.Center };
        _leftBusy.Children.Add(_leftBusyText);
        _leftBusy.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 220, Margin = new Thickness(0, 12, 0, 0) });
        _leftBody.Children.Add(_leftBusy);
        Grid.SetRow(_leftBody, 1);
        _leftPanel.Children.Add(_leftBody);

        var lf = new Grid { Margin = new Thickness(20, 12, 16, 16) };
        lf.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lf.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lfl = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _leftSel = new TextBlock { Foreground = B("TextDim") };
        lfl.Children.Add(_leftSel);
        _leftAdmin = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        _leftAdmin.Children.Add(new TextBlock { Text = "\uE7BA", FontFamily = Icons, FontSize = 12, Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _leftAdmin.Children.Add(new TextBlock { Text = Loc.T("uninst.left.admin"), Foreground = B("Io"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var adminBtn = new Button { Style = St("GhostButton"), Content = Loc.T("uninst.left.admin.button"), Height = 24, FontSize = 12, Foreground = B("AccentHover"), Margin = new Thickness(6, 0, 0, 0) };
        adminBtn.Click += (s, e) => AskAdminForLeftovers();
        _leftAdmin.Children.Add(adminBtn);
        lfl.Children.Add(_leftAdmin);
        lf.Children.Add(lfl);
        var lfb = new StackPanel { Orientation = Orientation.Horizontal };
        var close = _leftClose = new Button { Content = Loc.T("uninst.left.close"), Height = 34, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        close.Click += (s, e) => CloseLeftovers();
        _leftGo = new Button { Style = St("AccentButton"), Height = 34, Padding = new Thickness(16, 0, 16, 0), Content = Loc.T("uninst.left.go"), IsEnabled = false };
        _leftGo.Click += (s, e) => RecycleLeftovers();
        lfb.Children.Add(close);
        lfb.Children.Add(_leftGo);
        Grid.SetColumn(lfb, 1);
        lf.Children.Add(lfb);
        Grid.SetRow(lf, 2);
        _leftPanel.Children.Add(lf);
        _leftPanel.Children.Add(new Border { Height = 1, Background = B("Line"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 12, 0), IsHitTestVisible = false });
        Grid.SetRow(_leftPanel.Children[^1], 2);
        card.Children.Add(_leftPanel);

        var cardBorder = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Child = card, ClipToBounds = true };
        Grid.SetRow(cardBorder, 3);
        root.Children.Add(cardBorder);

        // ---------- footer ----------
        _footer = new TextBlock { Foreground = B("TextDim"), FontSize = 12, Margin = new Thickness(4, 10, 4, 0), TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(_footer, 4);
        root.Children.Add(_footer);

        Content = root;
        bool first = true;
        Loaded += async (s, e) =>
        {
            if (first) { first = false; await LoadDesktop(); await RestorePending(); }
        };
        IsVisibleChanged += async (s, e) =>
        {
            // when coming back from another tool, silently refresh if the list is stale
            if (IsVisible && !first && !_running && !_storeMode && _leftPanel.Visibility != Visibility.Visible && (DateTime.Now - _loadedAt).TotalMinutes > 3) await LoadDesktop();
        };
    }

    // =================================================================
    // small building blocks
    // =================================================================

    static RadioButton Chip(string text, string group, bool on) =>
        new() { Content = text, GroupName = group, IsChecked = on, Style = St("SmallChip"), Height = 32 };

    static StackPanel IconText(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    /// <summary>Row columns: icon · name · date · size · actions (the header row uses the same).</summary>
    static Grid RowColumns(Grid g)
    {
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(196) });
        return g;
    }

    static TextBlock ColHead(string text, int col, HorizontalAlignment ha)
    {
        var t = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = B("TextFaint"), HorizontalAlignment = ha, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(t, col);
        return t;
    }

    static Border GlyphBox(string glyph) => new()
    {
        Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = B("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 15, Foreground = B("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    static void SetIcon(Border box, ImageSource img)
    {
        if (img == null) return;
        var im = new Image { Source = img, Width = 28, Height = 28, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(im, BitmapScalingMode.HighQuality);
        box.Background = Brushes.Transparent;
        box.Child = im;
    }

    void ShowActions(Row r, bool on)
    {
        if (r.Actions == null) return;
        bool sel = _list.SelectedItem == r.Root;
        r.Actions.Visibility = on || sel ? Visibility.Visible : Visibility.Hidden;
    }

    // =================================================================
    // rows
    // =================================================================

    Row MakeRow(ProgramEntry p) => BuildRow(new Row { P = p, Fold = Fold.Str(p.Name + " " + p.Publisher) });
    Row MakeRow(StoreApp a) => BuildRow(new Row { S = a, Fold = Fold.Str(a.DisplayName + " " + a.Publisher + " " + a.Name) });

    Row BuildRow(Row r)
    {
        var g = RowColumns(new Grid { Height = 54, Margin = new Thickness(14, 0, 10, 0), Background = Brushes.Transparent, Tag = r });
        r.Root = g;

        // icon
        r.IconBox = GlyphBox(r.P != null ? "\uE71D" : "\uE719");
        g.Children.Add(r.IconBox);
        if (r.P != null)
        {
            var icon = r.P.IconFile;
            if (icon != null)
            {
                var box = r.IconBox;
                Thumbs.Request(icon, 32, 32, false, pic => SetIcon(box, pic?.Image));
            }
        }
        else if (r.S.Logo != null) LoadLogo(r.IconBox, r.S.Logo);

        // name + publisher · version
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        names.Children.Add(new TextBlock { Text = r.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var pub = r.P?.Publisher ?? r.S.Publisher;
        var ver = r.P?.Version ?? r.S.Version;
        var sub = string.Join("  ·  ", new[] { pub, ver.Length > 0 ? Loc.F("uninst.row.version", ver) : "" }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var subText = new TextBlock { Text = sub.Length > 0 ? sub : Loc.T("uninst.row.nopublisher"), FontSize = 12, Foreground = B("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        if (r.S?.Locked != null)
        {
            subText.Inlines.Add(new Run("  ·  " + Loc.T("uninst.row.required")) { Foreground = B("TextDim") });
            subText.ToolTip = r.S.Locked;
        }
        names.Children.Add(subText);
        Grid.SetColumn(names, 1);
        g.Children.Add(names);

        // date
        var date = new TextBlock { Text = r.Date == DateTime.MinValue ? "—" : r.Date.ToString("d MMM yyyy", Fmt.Culture), Foreground = B("TextDim"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(date, 2);
        g.Children.Add(date);

        // size + bar / "approximate"
        var sz = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        r.SizeText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        r.SizeNote = new TextBlock { Text = Loc.T("uninst.size.approx"), FontSize = 11, Foreground = B("TextFaint"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 1, 0, 0) };
        r.BarFill = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        r.Bar = new Border { Width = 64, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("Bg3"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0), Child = r.BarFill };
        sz.Children.Add(r.SizeText);
        sz.Children.Add(r.SizeNote);
        sz.Children.Add(r.Bar);
        Grid.SetColumn(sz, 3);
        g.Children.Add(sz);

        // actions (on hover / when selected)
        var act = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Hidden };
        var folder = FolderOf(r);
        if (folder != null)
        {
            var open = new Button { Style = St("GhostButton"), Content = Loc.T("uninst.open"), Height = 30, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 4, 0), ToolTip = folder };
            open.Click += (s, e) => OpenLocation(r);
            act.Children.Add(open);
        }
        r.Remove = new Button { Content = Loc.T("uninst.remove"), Height = 30, Padding = new Thickness(14, 0, 14, 0) };
        if (r.P != null && !UninstallEngine.UninstallerAvailable(UninstallEngine.BuildUninstallCommand(r.P)))
        {
            r.Remove.IsEnabled = false;
            ToolTipService.SetShowOnDisabled(r.Remove, true);
            r.Remove.ToolTip = r.P.NoRemove ? Loc.T("uninst.noremove")
                : r.P.FilesMissing ? Loc.T("uninst.filesmissing")
                : UninstallEngine.BuildUninstallCommand(r.P) == null ? Loc.T("uninst.nouninstaller.tip")
                : Loc.T("uninst.uninstallermissing.tip");
        }
        if (r.S?.Locked != null)
        {
            r.Remove.IsEnabled = false;
            ToolTipService.SetShowOnDisabled(r.Remove, true);
            r.Remove.ToolTip = Loc.F("uninst.locked.tip", r.S.Locked);
        }
        r.Remove.Click += (s, e) => Uninstall(r);
        act.Children.Add(r.Remove);
        Grid.SetColumn(act, 4);
        g.Children.Add(act);
        r.Actions = act;
        g.MouseEnter += (s, e) => ShowActions(r, true);
        g.MouseLeave += (s, e) => ShowActions(r, false);

        // right-click menu
        var cm = new ContextMenu();
        if (folder != null)
        {
            var mi = new MenuItem { Header = Loc.T("uninst.open") }; mi.Click += (s, e) => OpenLocation(r); cm.Items.Add(mi);
            var mm = new MenuItem { Header = Loc.T("uninst.menu.showinmap") }; mm.Click += (s, e) => _host.ShowInMap(folder); cm.Items.Add(mm);
            cm.Items.Add(new Separator());
        }
        var mk = new MenuItem { Header = Loc.T("uninst.menu.remove"), IsEnabled = r.Remove.IsEnabled }; mk.Click += (s, e) => Uninstall(r); cm.Items.Add(mk);
        g.ContextMenu = cm;

        UpdateSize(r, 0);
        return r;
    }

    void LoadLogo(Border box, string file)
    {
        Task.Run(() =>
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.UriSource = new Uri(file); bi.DecodePixelWidth = 56; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch { return null; }
        }).ContinueWith(t => { if (t.Result != null) SetIcon(box, t.Result); }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    string FolderOf(Row r)
    {
        if (r.P != null)
        {
            foreach (var d in new[] { r.P.SizeFolder, r.P.InstallLocation })
                if (!string.IsNullOrEmpty(d) && !_env.IsGeneric(d) && Directory.Exists(d)) return d;
            var ic = r.P.IconFile;
            return ic != null && !ic.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(ic) : null;
        }
        return null; // Store apps' folder (WindowsApps) cannot be opened in Explorer
    }

    void OpenLocation(Row r)
    {
        var f = FolderOf(r);
        if (f == null) return;
        if (Directory.Exists(f)) FileOps.Open(f);
        else _host.SetStatus(Loc.F("uninst.status.foldernotfound", f));
    }

    void UpdateSize(Row r, long max)
    {
        if (r.P != null)
        {
            if (r.P.SizePending) { r.SizeText.Text = r.P.Size > 0 ? Fmt.Size(r.P.Size) : "…"; r.SizeText.FontWeight = FontWeights.Normal; r.SizeText.Foreground = B("TextDim"); }
            else if (r.P.Size <= 0) { r.SizeText.Text = "—"; r.SizeText.FontWeight = FontWeights.Normal; r.SizeText.Foreground = B("TextFaint"); }
            else { r.SizeText.Text = Fmt.Size(r.P.Size); r.SizeText.FontWeight = FontWeights.SemiBold; r.SizeText.Foreground = B("Text"); }
            bool approx = !r.P.SizeIsReal && r.P.Size > 0 && !r.P.SizePending;
            bool shared = r.P.SizeIsReal && r.P.SharedWith > 0;
            string note = r.P.SizePending ? Loc.T("uninst.size.measuring") : r.P.FilesMissing ? Loc.T("uninst.size.missing") : approx ? Loc.T("uninst.size.approx") : shared ? Loc.T("uninst.size.shared") : null;
            r.SizeNote.Text = note ?? "";
            r.SizeNote.Visibility = note != null ? Visibility.Visible : Visibility.Collapsed;
            r.Bar.Visibility = note != null || r.P.Size <= 0 || r.P.SizePending ? Visibility.Collapsed : Visibility.Visible;
            var tip = r.P.FilesMissing ? Loc.T("uninst.size.missing.tip")
                : shared ? Loc.F("uninst.size.shared.tip", r.P.SharedWith + 1, r.P.SizeFolder)
                : r.P.SizeIsReal ? Loc.F("uninst.size.real.tip", r.P.SizeFolder)
                : approx ? Loc.T("uninst.size.approx.tip") : null;
            r.SizeText.ToolTip = tip;
            r.SizeNote.ToolTip = tip;
        }
        else
        {
            r.SizeText.Text = r.S.Size > 0 ? Fmt.Size(r.S.Size) : "—";
            r.SizeText.Foreground = r.S.Size > 0 ? B("Text") : B("TextFaint");
            r.SizeNote.Visibility = Visibility.Collapsed;
            r.Bar.Visibility = r.S.Size > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (max > 0) r.BarFill.Width = Math.Max(2, 64.0 * Math.Min(1.0, (double)Math.Max(0, r.Size) / max));
    }

    // =================================================================
    // list: filter, sort, summary
    // =================================================================

    void SetMode(bool store)
    {
        if (_storeMode == store) return;
        _storeMode = store;
        if ((store ? _kStore : _kDesk).IsChecked != true) (store ? _kStore : _kDesk).IsChecked = true;
        _colDate.Text = store ? Loc.T("uninst.col.added") : Loc.T("uninst.col.installed");
        _colName.Text = store ? Loc.T("uninst.col.app") : Loc.T("uninst.col.program");
        _search.Text = "";
        if (store && _store == null) _ = LoadStore();
        else Refresh(true);
    }

    IEnumerable<Row> CurrentRows() =>
        _storeMode ? (_store ?? new()).Select(a => _rows.TryGetValue(a, out var r) ? r : null).Where(r => r != null)
                   : _programs.Select(p => _rows.TryGetValue(p, out var r) ? r : null).Where(r => r != null);

    /// <summary>Rebuilds the list. <paramref name="toTop"/>: sort/search/kind changed, scroll to the top (or to the selected row).</summary>
    void Refresh(bool toTop = false)
    {
        var all = CurrentRows().ToList();
        var q = Fold.Str(_filter);
        var shown = q.Length == 0 ? all : all.Where(r => q.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(t => r.Fold.Contains(t))).ToList();
        var cmp = StringComparer.Create(Fmt.Culture, true);
        shown = _sort switch
        {
            "name" => shown.OrderBy(r => r.Name, cmp).ToList(),
            "date" => shown.OrderByDescending(r => r.Date).ThenBy(r => r.Name, cmp).ToList(),
            _ => shown.OrderByDescending(r => r.Size).ThenBy(r => r.Name, cmp).ToList(),
        };
        long max = all.Count == 0 ? 0 : all.Max(r => r.Size);
        foreach (var r in all) UpdateSize(r, max);

        var sel = _list.SelectedItem;
        _list.Items.Clear();
        foreach (var r in shown) _list.Items.Add(r.Root);
        if (sel != null && _list.Items.Contains(sel)) _list.SelectedItem = sel;
        if (toTop)
        {
            if (_list.SelectedItem != null) _list.ScrollIntoView(_list.SelectedItem);
            else FindScroll(_list)?.ScrollToTop();
        }

        // summary
        _summary.Inlines.Clear();
        if (q.Length > 0 && all.Count > 0)
        {
            _summary.Inlines.Add(new Run(Fmt.Count(shown.Count)) { Foreground = B("Text"), FontWeight = FontWeights.SemiBold });
            _summary.Inlines.Add(new Run(" " + Loc.P("uninst.sum.matches", shown.Count) + "  ·  "));
        }
        if (_storeMode)
        {
            if (_store != null)
            {
                _summary.Inlines.Add(new Run(Fmt.Count(_store.Count)) { Foreground = B("Text"), FontWeight = FontWeights.SemiBold });
                _summary.Inlines.Add(new Run(" " + Loc.P("uninst.sum.apps", _store.Count)));
                var tot = _store.Where(a => a.Size > 0).Sum(a => a.Size);
                if (tot > 0) { _summary.Inlines.Add(new Run("  ·  " + Loc.T("uninst.sum.total") + " ")); _summary.Inlines.Add(new Run(Fmt.Size(tot)) { Foreground = B("Text"), FontWeight = FontWeights.SemiBold }); }
            }
        }
        else if (_programs.Count > 0)
        {
            _summary.Inlines.Add(new Run(Fmt.Count(_programs.Count)) { Foreground = B("Text"), FontWeight = FontWeights.SemiBold });
            _summary.Inlines.Add(new Run(" " + Loc.P("uninst.sum.programs", _programs.Count) + "  ·  " + Loc.T("uninst.sum.total") + " "));
            _summary.Inlines.Add(new Run(Fmt.Size(UninstallEngine.Total(_programs))) { Foreground = B("Text"), FontWeight = FontWeights.SemiBold });
        }

        // empty state
        // loading / error / empty states (for the current kind)
        {
            if (_storeMode && _storeLoading) ShowOverlay(Loc.T("uninst.ov.storeloading"), Loc.T("uninst.ov.storeloading.text"), true, Loc.T("uninst.cancel"), () => _storeCts?.Cancel());
            else if (_storeMode && _storeError != null) ShowOverlay(Loc.T("uninst.ov.storeerror"), _storeError, false, Loc.T("uninst.retry"), () => _ = LoadStore());
            else if (!_storeMode && _deskLoading && _programs.Count == 0) ShowOverlay(Loc.T("uninst.ov.deskloading"), null, true, null, null);
            else if (!_storeMode && _deskError != null && _programs.Count == 0) ShowOverlay(Loc.T("uninst.ov.deskerror"), _deskError, false, Loc.T("uninst.retry"), () => _ = LoadDesktop());
            else if (all.Count > 0 && shown.Count == 0) ShowOverlay(Loc.T("uninst.ov.nomatch"), Loc.F(_storeMode ? "uninst.ov.nomatch.app" : "uninst.ov.nomatch.program", _filter), false, Loc.T("uninst.search.clear"), () => _search.Text = "");
            else if (_storeMode && _store != null && _store.Count == 0) ShowOverlay(Loc.T("uninst.ov.nostore"), Loc.T("uninst.ov.nostore.text"), false, null, null);
            else if (!_storeMode && _programs.Count == 0 && _loadedAt != default) ShowOverlay(Loc.T("uninst.ov.noprograms"), Loc.T("uninst.ov.noprograms.text"), false, Loc.T("uninst.retry"), () => _ = LoadDesktop());
            else HideOverlay();
        }
        UpdateFooter();
    }

    int _measuring, _measured;

    static ScrollViewer FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is ScrollViewer f) return f;
        return null;
    }

    void UpdateFooter()
    {
        if (_leftPanel.Visibility == Visibility.Visible)
            _footer.Text = Loc.T("uninst.footer.left");
        else if (_storeMode)
            _footer.Text = Loc.T("uninst.footer.store");
        else if (_measuring > 0 && _measured < _measuring)
            _footer.Text = Loc.F("uninst.footer.measuring", _measured, _measuring);
        else
            _footer.Text = Loc.T("uninst.footer.desk");
    }

    void ShowOverlay(string title, string text, bool busy, string button, Action action)
    {
        _overlayTitle.Text = title;
        _overlayText.Text = text ?? "";
        _overlayText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        _overlayBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _overlayButton.Content = button;
        _overlayButton.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        _overlayAction = action;
        _overlay.Visibility = Visibility.Visible;
    }

    void HideOverlay() => _overlay.Visibility = Visibility.Collapsed;

    void ShowBanner(string text, bool busy, string button, Action action)
    {
        _bannerText.Text = text;
        _bannerBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _bannerButton.Content = button;
        _bannerButton.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        _bannerAction = action;
        _banner.Visibility = Visibility.Visible;
    }

    void HideBanner() => _banner.Visibility = Visibility.Collapsed;

    // =================================================================
    // loading
    // =================================================================

    async Task LoadDesktop()
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        _deskLoading = true; _deskError = null;
        Refresh();
        List<ProgramEntry> list;
        try { list = await Task.Run(() => UninstallEngine.ReadPrograms(UninstallEngine.DefaultSources()), cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { _deskLoading = false; _deskError = ex.Message; Refresh(); return; }
        if (cts.IsCancellationRequested) return;

        // size: disk map tree first (instant); folders not in the tree are measured directly in the background
        var roots = _host.DriveRoots;
        try
        {
            await Task.Run(() =>
            {
                foreach (var p in list) UninstallEngine.ResolveQuick(p, roots, _env, willMeasure: true);
                UninstallEngine.MarkShared(list);
            });
        }
        catch (Exception ex) { if (cts == _loadCts) { _deskLoading = false; _deskError = ex.Message; Refresh(); } return; }
        if (cts.IsCancellationRequested) return;

        foreach (var p in _programs) _rows.Remove(p);
        _programs = list;
        foreach (var p in list) _rows[p] = MakeRow(p);
        _loadedAt = DateTime.Now;
        _deskLoading = false;
        var pending = list.Where(p => p.SizePending).ToList();
        _measuring = pending.Count; _measured = 0;
        Refresh(true);
        if (pending.Count == 0) return;

        try
        {
            await Task.Run(() =>
            {
                foreach (var p in pending)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var (b, _) = UninstallEngine.MeasureFolder(p.SizeFolder, cts.Token);
                    p.Size = b; p.SizeIsReal = true; p.SizePending = false;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (cts != _loadCts) return;   // the list was refreshed in the meantime
                        _measured++;
                        if (_rows.TryGetValue(p, out var r)) UpdateSize(r, 0);
                        // update the row in place; sorting happens once when measuring finishes (so the list doesn't jump while being read)
                        UpdateFooter();
                    });
                }
            }, cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { }
        _measuring = 0;
        Refresh(!_storeMode);
    }

    async Task LoadStore()
    {
        _storeCts?.Cancel();
        var cts = _storeCts = new CancellationTokenSource();
        _storeLoading = true; _storeError = null;
        Refresh();
        List<StoreApp> apps; string err;
        try { (apps, err) = await UninstallEngine.ReadStoreAppsAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            if (cts == _storeCts) { _storeLoading = false; _storeError = Loc.T("uninst.store.cancelled"); Refresh(); }
            return;
        }
        catch (Exception ex) { apps = new(); err = ex.Message; }
        if (cts.IsCancellationRequested) return;
        if (err != null && apps.Count == 0)
        {
            _storeLoading = false; _storeError = err; Refresh();
            return;
        }
        // sizes: from the tree or measured directly (WindowsApps is often admin-only; "—" if it cannot be measured)
        var roots = _host.DriveRoots;
        await Task.Run(() =>
        {
            foreach (var a in apps)
            {
                if (cts.IsCancellationRequested) return;
                if (string.IsNullOrEmpty(a.InstallLocation)) continue;
                var n = UninstallEngine.FindInTree(roots, a.InstallLocation);
                if (n != null && (n.Flags & NodeFlags.Denied) == 0 && n.Size > 0) { a.Size = n.Size; continue; }
                try { var (b, _) = UninstallEngine.MeasureFolder(a.InstallLocation, cts.Token); a.Size = b > 0 ? b : -1; } catch { }
            }
        });
        if (cts.IsCancellationRequested) { if (cts == _storeCts) { _storeLoading = false; _storeError = Loc.T("uninst.store.cancelled"); Refresh(); } return; }
        if (_store != null) foreach (var a in _store) _rows.Remove(a);
        _store = apps;
        foreach (var a in apps) _rows[a] = MakeRow(a);
        _storeLoading = false;
        Refresh(true);
    }

    // =================================================================
    // uninstalling
    // =================================================================

    void Uninstall(Row r)
    {
        if (r.S != null) { RemoveStoreApp(r.S); return; }
        UninstallProgram(r.P);
    }

    async void UninstallProgram(ProgramEntry p)
    {
        var owner = _host.Owner;
        if (_running) { Dialog.Info(owner, Loc.T("uninst.busy.title"), Loc.T("uninst.busy.text")); return; }
        if (!UninstallEngine.EntryExists(p))
        {
            Dialog.Info(owner, Loc.T("uninst.gone.title"), Loc.F("uninst.gone.text", p.Name));
            await LoadDesktop();
            return;
        }
        var cmd = UninstallEngine.BuildUninstallCommand(p);
        if (cmd == null)
        {
            Dialog.Info(owner, Loc.T("uninst.nouninstaller.title"), p.NoRemove ? Loc.T("uninst.noremove") : Loc.T("uninst.nouninstaller.text"));
            return;
        }
        if (!UninstallEngine.UninstallerAvailable(cmd))
        {
            Dialog.Info(owner, Loc.T("uninst.nouninstaller.title"), p.FilesMissing ? Loc.T("uninst.filesmissing") : Loc.T("uninst.uninstallermissing.text"));
            return;
        }
        bool game = p.SizeFolder != null && GameLibraries.Contains(p.SizeFolder);
        var msg = Loc.F("uninst.confirm.text", p.Name);
        if (game) msg += "\n\n" + Loc.T("uninst.confirm.game");
        if (UninstallEngine.RuntimeCaution(p) is string rc) msg += "\n\n" + rc;
        var detail = Loc.F("uninst.detail.program", p.Name + (p.Version.Length > 0 ? " " + p.Version : "")) + "\n" +
                     (p.Publisher.Length > 0 ? Loc.F("uninst.detail.publisher", p.Publisher) + "\n" : "") +
                     (p.SizeFolder != null ? Loc.F("uninst.detail.location", p.SizeFolder) + "\n" : "") +
                     (p.Size > 0 ? Loc.F("uninst.detail.size", Fmt.Size(p.Size) + (p.SizeIsReal ? "" : " " + Loc.T("uninst.detail.approx"))) + "\n" : "") +
                     Loc.T("uninst.detail.command") + "\n" + cmd.Display;
        if (!Dialog.Ask(owner, Loc.F("uninst.confirm.title", p.Name), msg, Loc.T("uninst.confirm.button"), true, detail)) return;

        if (_running) return;   // another uninstall may have started while the confirmation dialog was open
        if (!UninstallEngine.StartUninstaller(cmd, out var proc, out var err)) { Dialog.Info(owner, Loc.T("uninst.startfail.title"), err ?? Loc.T("uninst.unknownerror")); return; }

        _running = true;
        var cts = _waitCts = new CancellationTokenSource();
        ShowBanner(Loc.F("uninst.banner.running", p.Name), true, Loc.T("uninst.banner.stopwaiting"), () => cts.Cancel());
        _host.SetStatus(Loc.F("uninst.status.running", p.Name));
        UninstallEngine.WaitResult res;
        try
        {
            res = await UninstallEngine.WaitForUninstallAsync(proc, p, cts.Token, 600000,
                m => Dispatcher.BeginInvoke(() => { if (_running) _bannerText.Text = $"“{p.Name}”: {m}"; }));
        }
        catch (Exception) { res = UninstallEngine.EntryExists(p) ? UninstallEngine.WaitResult.StillThere : UninstallEngine.WaitResult.Gone; }
        _running = false;
        _waitCts = null;
        try { proc?.Dispose(); } catch { }

        switch (res)
        {
            case UninstallEngine.WaitResult.Gone:
                HideBanner();
                UninstallEngine.RecordUninstalled(p, cmd);
                _host.SetStatus(Loc.F("uninst.status.removed", p.Name));
                if (p.SizeFolder != null) _host.NotifyChanged(new[] { p.SizeFolder });
                // the list may have been refreshed meanwhile: remove the row for the same entry (by key, not by object)
                foreach (var x in _programs.Where(x => x == p || (x.SubKey == p.SubKey && x.Source?.Path == p.Source?.Path && x.Source?.Hive == p.Source?.Hive)).ToList())
                { _programs.Remove(x); _rows.Remove(x); }
                Refresh();
                try { await ShowLeftovers(p, null); }
                catch (Exception ex) { _host.SetStatus(Loc.F("uninst.status.leftscanfail", ex.Message)); }
                break;
            case UninstallEngine.WaitResult.StillThere:
                ShowBanner(Loc.F("uninst.banner.stillthere", p.Name), false, Loc.T("uninst.ok"), HideBanner);
                _host.SetStatus(Loc.F("uninst.status.stillthere", p.Name));
                await LoadDesktop();
                break;
            default:
                HideBanner();
                _host.SetStatus(Loc.T("uninst.status.notwaiting"));
                break;
        }
    }

    async void RemoveStoreApp(StoreApp a)
    {
        var owner = _host.Owner;
        if (_running) { Dialog.Info(owner, Loc.T("uninst.storebusy.title"), Loc.T("uninst.storebusy.text")); return; }
        if (a.Locked != null) { Dialog.Info(owner, Loc.T("uninst.storelocked.title"), a.Locked); return; }
        var detail = Loc.F("uninst.detail.app", a.DisplayName) + "\n" + (a.Publisher.Length > 0 ? Loc.F("uninst.detail.publisher", a.Publisher) + "\n" : "") + (a.Size > 0 ? Loc.F("uninst.detail.size", Fmt.Size(a.Size)) + "\n" : "") + Loc.F("uninst.detail.package", a.FullName);
        if (!Dialog.Ask(owner, Loc.F("uninst.confirm.title", a.DisplayName),
            Loc.T("uninst.storeconfirm.text") +
            (a.Caution != null ? "\n\n" + a.Caution : ""),
            Loc.T("uninst.remove"), true, detail)) return;
        if (_running) return;
        _running = true;
        ShowBanner(Loc.F("uninst.banner.storeremoving", a.DisplayName), true, null, null);
        (bool ok, string msg) r;
        try { r = await UninstallEngine.RemoveStoreAppAsync(a, CancellationToken.None); }
        catch (Exception ex) { r = (false, ex.Message); }
        _running = false;
        if (r.ok)
        {
            HideBanner();
            _host.SetStatus(r.msg);
            _store?.Remove(a);
            _rows.Remove(a);
            Refresh();
        }
        else ShowBanner(Loc.F("uninst.banner.storefail", a.DisplayName, r.msg), false, Loc.T("uninst.ok"), HideBanner);
    }

    // =================================================================
    // leftovers
    // =================================================================

    async Task<List<ProgramEntry>> StillInstalledAsync()
    {
        // includes entries not shown in the list (system components, parts): their folders are protected too
        return await Task.Run(() => UninstallEngine.ReadStillInstalled(UninstallEngine.DefaultSources(), _env));
    }

    async Task ShowLeftovers(ProgramEntry removed, List<string> pendingPaths)
    {
        _leftFor = removed;
        _leftovers = new();
        _leftRows.Children.Clear();
        _leftTitle.Text = pendingPaths == null ? Loc.F("uninst.left.title.removed", removed.Name) : Loc.F("uninst.left.title.pending", removed.Name);
        _leftSub.Text = Loc.T("uninst.left.searching");
        _leftBusyText.Text = Loc.T("uninst.left.busy");
        _leftBusy.Visibility = Visibility.Visible;
        _leftGo.IsEnabled = false;
        _leftSel.Text = "";
        _leftAdmin.Visibility = Visibility.Collapsed;
        _leftPanel.Visibility = Visibility.Visible;
        _listArea.Visibility = Visibility.Hidden;
        UpdateFooter();

        List<Leftover> found;
        try
        {
            var still = await StillInstalledAsync();
            found = await Task.Run(() => pendingPaths == null
                ? UninstallEngine.FindLeftovers(removed, still, _env)
                : UninstallEngine.Recheck(pendingPaths, removed, still, _env));
        }
        catch (Exception ex) { found = new(); _host.SetStatus(Loc.F("uninst.status.leftscanfail", ex.Message)); }
        if (_leftFor != removed) return;   // the panel was closed in the meantime
        _leftBusy.Visibility = Visibility.Collapsed;
        _leftovers = found;
        FillLeftovers();
    }

    void FillLeftovers()
    {
        _leftRows.Children.Clear();
        if (_leftovers.Count == 0)
        {
            _leftSub.Text = Loc.T("uninst.left.clean");
            _leftRows.Children.Add(new TextBlock { Text = Loc.T("uninst.left.none"), Foreground = B("TextFaint"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) });
            _leftGo.Visibility = Visibility.Collapsed;
            UpdateLeftSel();
            return;
        }
        _leftGo.Visibility = Visibility.Visible;
        _leftSub.Text = Loc.T("uninst.left.found");
        foreach (var l in _leftovers)
        {
            var g = new Grid { Height = 58, Margin = new Thickness(20, 0, 18, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(GlyphBox("\uE8B7"));
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            // parent folder dimmed, the folder's own name prominent: so what will be moved is visible at a glance
            var pathText = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = l.Path };
            var parent = Path.GetDirectoryName(l.Path);
            if (parent != null) pathText.Inlines.Add(new Run(parent.TrimEnd('\\') + "\\") { Foreground = B("TextDim") });
            pathText.Inlines.Add(new Run(Path.GetFileName(l.Path)) { FontWeight = FontWeights.SemiBold });
            info.Children.Add(pathText);
            var line = new TextBlock { FontSize = 12, Foreground = B("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
            line.Inlines.Add(new Run(l.Reason + "  ·  " + Loc.P("uninst.left.files", l.Files, Fmt.Count(l.Files))));
            if (l.PersonalCount > 0)
                line.Inlines.Add(new Run("  ·  " + Loc.F("uninst.left.personal", l.PersonalSample)) { Foreground = B("Io") });
            info.Children.Add(line);
            Grid.SetColumn(info, 1);
            g.Children.Add(info);
            var size = new TextBlock { Text = Fmt.Size(l.Size), FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(size, 2);
            g.Children.Add(size);
            var open = new Button { Style = St("GhostButton"), Content = Loc.T("uninst.open"), Height = 30, Margin = new Thickness(14, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var path = l.Path;
            open.Click += (s, e) => { if (Directory.Exists(path)) FileOps.Open(path); };
            Grid.SetColumn(open, 3);
            g.Children.Add(open);
            var cb = new CheckBox { IsChecked = l.Checked, VerticalAlignment = VerticalAlignment.Center, ToolTip = Loc.T("uninst.left.check.tip") };
            var item = l;
            cb.Checked += (s, e) => { item.Checked = true; UpdateLeftSel(); };
            cb.Unchecked += (s, e) => { item.Checked = false; UpdateLeftSel(); };
            Grid.SetColumn(cb, 4);
            g.Children.Add(cb);
            _leftRows.Children.Add(g);
            _leftRows.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(20, 0, 18, 0) });
        }
        UpdateLeftSel();
    }

    void UpdateLeftSel()
    {
        var sel = _leftovers.Where(l => l.Checked).ToList();
        _leftGo.IsEnabled = sel.Count > 0;
        _leftSel.Text = _leftovers.Count == 0 ? "" :
            sel.Count == 0 ? Loc.P("uninst.left.sel.none", _leftovers.Count, _leftovers.Count, Fmt.Size(_leftovers.Sum(l => l.Size)))
                           : Loc.P("uninst.left.sel.some", sel.Count, sel.Count, Fmt.Size(sel.Sum(l => l.Size)));
        _leftAdmin.Visibility = !_host.IsAdmin && sel.Any(l => l.NeedsAdmin) ? Visibility.Visible : Visibility.Collapsed;
    }

    void CloseLeftovers()
    {
        UninstallEngine.ClearPending();
        _leftPanel.Visibility = Visibility.Collapsed;
        _listArea.Visibility = Visibility.Visible;
        _leftFor = null;
        _leftovers = new();
        UpdateFooter();
    }

    void AskAdminForLeftovers()
    {
        if (_leftFor == null) return;
        UninstallEngine.SavePending(new UninstallEngine.PendingLeftovers
        {
            Name = _leftFor.Name, Publisher = _leftFor.Publisher, InstallLocation = _leftFor.InstallLocation,
            Paths = _leftovers.Select(l => l.Path).ToList(),
        });
        _host.RequestAdmin(Loc.F("uninst.left.admin.request", _leftFor.Name));
    }

    async void RecycleLeftovers()
    {
        var sel = _leftovers.Where(l => l.Checked).ToList();
        if (sel.Count == 0 || _leftFor == null) return;
        var total = sel.Sum(l => l.Size);
        var personal = sel.Where(l => l.PersonalCount > 0).ToList();
        var msg = Loc.P("uninst.recycle.text", sel.Count, sel.Count, Fmt.Size(total));
        if (personal.Count > 0) msg += "\n\n" + Loc.P("uninst.recycle.personal", personal.Count, personal.Count);
        var detail = string.Join("\n", sel.Select(l => $"{l.Path}  ({Fmt.Size(l.Size)}, {Loc.P("uninst.left.files", l.Files, Fmt.Count(l.Files))}{(l.PersonalCount > 0 ? ", " + Loc.T("uninst.recycle.maypersonal") : "")})"));
        if (!Dialog.Ask(_host.Owner, Loc.T("uninst.recycle.title"), msg, Loc.T("uninst.recycle.button"), personal.Count > 0, detail)) return;

        var removed = _leftFor;   // the panel may be closed while waiting: capture it now
        _leftGo.IsEnabled = false;
        _leftClose.IsEnabled = false;
        List<string> moved; List<(string path, string why)> skipped;
        try
        {
            var still = await StillInstalledAsync();   // up-to-date list for the final validation
            (moved, skipped) = UninstallEngine.RemoveLeftovers(removed, sel, still, _env, paths => SafeDelete.Recycle(_host.Owner, paths));
        }
        catch (Exception ex)
        {
            _leftClose.IsEnabled = true;
            UpdateLeftSel();
            Dialog.Info(_host.Owner, Loc.T("uninst.recycle.fail.title"), Loc.F("uninst.recycle.fail.text", ex.Message));
            return;
        }
        _leftClose.IsEnabled = true;
        if (_leftFor != removed) return;
        if (moved.Count > 0) _host.NotifyChanged(moved);
        _leftovers.RemoveAll(l => moved.Contains(l.Path, StringComparer.OrdinalIgnoreCase));
        foreach (var l in _leftovers) l.Checked = skipped.Any(s => s.path.Equals(l.Path, StringComparison.OrdinalIgnoreCase)) && l.Checked;
        FillLeftovers();
        if (moved.Count > 0) _host.SetStatus(Loc.P("uninst.status.recycled", moved.Count, moved.Count, Fmt.Size(sel.Where(l => moved.Contains(l.Path, StringComparer.OrdinalIgnoreCase)).Sum(l => l.Size))));
        if (skipped.Count > 0)
        {
            var needAdmin = !_host.IsAdmin && sel.Any(l => l.NeedsAdmin && skipped.Any(s => s.path.Equals(l.Path, StringComparison.OrdinalIgnoreCase)));
            var text = string.Join("\n", skipped.Select(s => $"{s.path}: {s.why}"));
            if (needAdmin) AskAdminForLeftovers();
            else Dialog.Info(_host.Owner, Loc.T("uninst.recycle.skipped.title"), text);
        }
        if (_leftovers.Count == 0) UninstallEngine.ClearPending();
    }

    /// <summary>If reopened as administrator, restores the unfinished leftover list.</summary>
    async Task RestorePending()
    {
        var pend = UninstallEngine.LoadPending();
        if (pend == null || pend.Paths.Count == 0) return;
        var removed = new ProgramEntry { Name = pend.Name, Publisher = pend.Publisher ?? "", InstallLocation = pend.InstallLocation ?? "" };
        await ShowLeftovers(removed, pend.Paths);
        if (_leftovers.Count == 0) CloseLeftovers();
    }
}
