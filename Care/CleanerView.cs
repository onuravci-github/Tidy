using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tidy.Care;

/// <summary>
/// "Safe cleanup": measures only known temp-file and cache locations and cleans them with the user's confirmation.
/// Layout (same as every care tool): header · action bar · content card · footer summary + main action.
/// </summary>
public sealed class CleanerView : UserControl
{
    readonly ICareHost _host;
    readonly CleanerPaths _paths = CleanerPaths.Real();
    List<CleanCategory> _cats = new();
    readonly List<Row> _rows = new();
    /// <summary>The user's selection (kept across rescans).</summary>
    readonly Dictionary<string, bool> _choice = new();

    readonly StackPanel _list = new();
    readonly TextBlock _summary;
    readonly Button _cleanBtn, _rescanBtn, _recommendBtn, _noneBtn, _cancelBtn;
    readonly ProgressBar _bar;
    readonly TextBlock _progText;
    readonly FrameworkElement _progPanel, _adminPanel;
    readonly Border _resultCard;
    readonly TextBlock _resultTitle, _resultSub;
    readonly Button _resultOpen;
    string _lastReport;

    CancellationTokenSource _cts;
    bool _busy, _started;

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style S(string k) => (Style)Application.Current.FindResource(k);
    static readonly FontFamily IconFont = (FontFamily)Application.Current.FindResource("Icons");
    static readonly Brush IoSoft = Freeze(new SolidColorBrush(Color.FromRgb(0x33, 0x2A, 0x17)));
    static readonly Brush DangerSoft = Freeze(new SolidColorBrush(Color.FromRgb(0x36, 0x1C, 0x21)));
    static readonly Brush OkSoft = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x30, 0x27)));
    static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    sealed class Row
    {
        public CleanCategory Cat;
        public Border Root;
        public CheckBox Toggle;
        public TextBlock Explain, Note, Size, Count, BadgeText;
        public Border Badge;
    }

    public CleanerView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 0: header ----
        var head = new StackPanel { Margin = new Thickness(2, 4, 0, 0) };
        head.Children.Add(new TextBlock { Text = Loc.T("cleaner.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = Loc.T("cleaner.intro"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left,
        });
        root.Children.Add(head);

        // ---- 1: action bar ----
        var bar = new Grid { Margin = new Thickness(0, 12, 0, 12), MinHeight = 34 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        _rescanBtn = IconTextButton("\uE72C", Loc.T("cleaner.rescan"));
        _rescanBtn.Click += async (s, e) => await Guard(ScanAsync, Loc.T("cleaner.measure_failed"));
        _recommendBtn = IconTextButton("\uE73E", Loc.T("cleaner.select_recommended"));
        _recommendBtn.Margin = new Thickness(8, 0, 0, 0);
        _recommendBtn.Click += (s, e) => SelectRecommended();
        _noneBtn = new Button { Content = Loc.T("cleaner.select_none"), Height = 34, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 0, 0), Style = S("GhostButton") };
        _noneBtn.Click += (s, e) => { foreach (var r in _rows) { _choice[r.Cat.Key] = false; if (r.Toggle.IsEnabled) r.Toggle.IsChecked = false; } UpdateSummary(); };
        left.Children.Add(_rescanBtn);
        left.Children.Add(_recommendBtn);
        left.Children.Add(_noneBtn);
        bar.Children.Add(left);

        // right: progress (while working) or the admin note
        var prog = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _progText = new TextBlock { Foreground = B("TextDim"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), MaxWidth = 300, TextTrimming = TextTrimming.CharacterEllipsis };
        _bar = new ProgressBar { Width = 160, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        _cancelBtn = new Button { Content = Loc.T("cleaner.cancel"), Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(12, 0, 0, 0) };
        _cancelBtn.Click += (s, e) => { _cts?.Cancel(); _cancelBtn.IsEnabled = false; _progText.Text = Loc.T("cleaner.stopping"); };
        prog.Children.Add(_progText);
        prog.Children.Add(_bar);
        prog.Children.Add(_cancelBtn);
        Grid.SetColumn(prog, 1);
        bar.Children.Add(prog);
        _progPanel = prog;

        var admin = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        admin.Children.Add(new TextBlock { Text = "\uE7BA", FontFamily = IconFont, FontSize = 13, Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        admin.Children.Add(new TextBlock { Text = Loc.T("cleaner.admin.note"), Foreground = B("Io"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var adminBtn = new Button { Content = Loc.T("cleaner.admin.button"), Height = 30, Padding = new Thickness(12, 0, 12, 0) };
        adminBtn.Click += (s, e) => _host.RequestAdmin(Loc.T("cleaner.admin.reason"));
        admin.Children.Add(adminBtn);
        admin.Visibility = _host.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(admin, 1);
        bar.Children.Add(admin);
        _adminPanel = admin;
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // ---- 2: content card ----
        var content = new StackPanel();
        _resultCard = BuildResultCard(out _resultTitle, out _resultSub, out _resultOpen);
        content.Children.Add(_resultCard);
        content.Children.Add(_list);
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content, Padding = new Thickness(0, 0, 2, 0) };
        // the "never touched" note does not scroll: the reassuring info is always visible
        var cardGrid = new Grid();
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardGrid.Children.Add(sv);
        var note = BuildUntouchedNote();
        Grid.SetRow(note, 1);
        cardGrid.Children.Add(note);
        var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Child = cardGrid };
        Grid.SetRow(card, 2);
        root.Children.Add(card);

        // ---- 3: footer summary + main action ----
        var foot = new Grid { Margin = new Thickness(2, 12, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _summary = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) };
        foot.Children.Add(_summary);
        _cleanBtn = new Button { Style = S("AccentButton"), Height = 34, Padding = new Thickness(18, 0, 18, 0), MinWidth = 200, IsEnabled = false, Content = Loc.T("cleaner.clean") };
        _cleanBtn.Click += async (s, e) => await Guard(CleanAsync, Loc.T("cleaner.clean_failed"));
        Grid.SetColumn(_cleanBtn, 1);
        foot.Children.Add(_cleanBtn);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;

        // build the rows right away (measuring runs in the background)
        _cats = CleanerEngine.Build(_paths);
        RebuildRows();
        Loaded += async (s, e) => { if (!_started) { _started = true; await Guard(ScanAsync, Loc.T("cleaner.measure_failed")); } };
    }

    /// <summary>An unexpected error must not close the app: show the user a plain message and restore the screen.</summary>
    async Task Guard(Func<Task> work, string title)
    {
        try { await work(); }
        catch (Exception ex)
        {
            if (_busy) SetBusy(false);
            Dialog.Info(_host.Owner, title, Loc.F("cleaner.unexpected", ex.Message));
        }
    }

    // ------------------------------------------------------------------
    // View parts
    // ------------------------------------------------------------------

    static Button IconTextButton(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return new Button { Content = sp, Height = 34, Padding = new Thickness(14, 0, 14, 0) };
    }

    static Border IconSquare(string glyph, Brush bg, Brush fg) => new()
    {
        Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = bg,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 15, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    Border BuildResultCard(out TextBlock title, out TextBlock sub, out Button open)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(IconSquare("\uE73E", OkSoft, B("Music")));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold };
        sub = new TextBlock { Foreground = B("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        texts.Children.Add(title);
        texts.Children.Add(sub);
        Grid.SetColumn(texts, 1);
        g.Children.Add(texts);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        open = IconTextButton("\uE8A5", Loc.T("cleaner.result.list"));
        open.Height = 30;
        open.Click += (s, e) => OpenReport();
        var close = new Button { Style = S("IconButton"), Content = "\uE711", FontSize = 11, Width = 30, Height = 30, Margin = new Thickness(6, 0, 0, 0), ToolTip = Loc.T("cleaner.result.close"), Foreground = B("TextDim") };
        btns.Children.Add(open);
        btns.Children.Add(close);
        Grid.SetColumn(btns, 2);
        g.Children.Add(btns);
        var card = new Border { Background = B("Bg2"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 12, 12, 12), Margin = new Thickness(2, 2, 2, 8), Child = g, Visibility = Visibility.Collapsed };
        close.Click += (s, e) => card.Visibility = Visibility.Collapsed;
        return card;
    }

    static FrameworkElement BuildUntouchedNote()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = "\uEA18", FontFamily = IconFont, FontSize = 15, Foreground = B("Music"), VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = B("TextDim") };
        t.Inlines.Add(new System.Windows.Documents.Run(Loc.T("cleaner.untouched.head") + " ") { Foreground = B("Text"), FontWeight = FontWeights.SemiBold });
        t.Inlines.Add(new System.Windows.Documents.Run(Loc.T("cleaner.untouched.body")));
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        return new Border
        {
            Background = B("Bg0"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(2, 8, 2, 0), Child = g,
            ToolTip = Loc.T("cleaner.untouched.tip"),
        };
    }

    void RebuildRows()
    {
        _list.Children.Clear();
        _rows.Clear();
        for (int i = 0; i < _cats.Count; i++)
        {
            if (i > 0) _list.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(56, 0, 12, 0) });
            var r = MakeRow(_cats[i]);
            _rows.Add(r);
            _list.Children.Add(r.Root);
            UpdateRow(r, measuring: true);
        }
    }

    Row MakeRow(CleanCategory c)
    {
        var r = new Row { Cat = c };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });

        g.Children.Add(IconSquare(c.Glyph, B("AccentSoft"), B("AccentHover")));

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        texts.Children.Add(new TextBlock { Text = c.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        r.Explain = new TextBlock { Text = ExplainText(c), Foreground = B("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        texts.Children.Add(r.Explain);
        r.Note = new TextBlock { Foreground = B("Io"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), Visibility = Visibility.Collapsed };
        texts.Children.Add(r.Note);
        Grid.SetColumn(texts, 1);
        g.Children.Add(texts);

        r.BadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
        r.Badge = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 3, 9, 3), VerticalAlignment = VerticalAlignment.Center, Child = r.BadgeText, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(r.Badge, 2);
        g.Children.Add(r.Badge);

        var size = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        r.Size = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        r.Count = new TextBlock { FontSize = 11.5, Foreground = B("TextFaint"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 1, 0, 0) };
        size.Children.Add(r.Size);
        size.Children.Add(r.Count);
        Grid.SetColumn(size, 3);
        g.Children.Add(size);

        r.Toggle = new CheckBox { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, IsEnabled = false };
        r.Toggle.Checked += (s, e) => { if (!_syncing) { _choice[c.Key] = true; UpdateSummary(); } };
        r.Toggle.Unchecked += (s, e) => { if (!_syncing) { _choice[c.Key] = false; UpdateSummary(); } };
        Grid.SetColumn(r.Toggle, 4);
        g.Children.Add(r.Toggle);

        r.Root = new Border { Child = g, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, MinHeight = 56, Cursor = Cursors.Hand };
        r.Root.MouseEnter += (s, e) => r.Root.Background = B("Bg2");
        r.Root.MouseLeave += (s, e) => r.Root.Background = Brushes.Transparent;
        // clicking anywhere on the row flips the switch
        r.Root.MouseLeftButtonUp += (s, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsWithin(d, r.Toggle)) return;
            if (r.Toggle.IsEnabled && !_busy) r.Toggle.IsChecked = r.Toggle.IsChecked != true;
        };
        return r;
    }

    static bool IsWithin(DependencyObject d, DependencyObject ancestor)
    {
        while (d != null) { if (d == ancestor) return true; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d); }
        return false;
    }

    static string ExplainText(CleanCategory c)
    {
        if (c.Key != "Browsers") return c.Explain;
        var found = c.Targets.Select(t => t.Group).Where(x => x != null).Distinct().ToList();
        return c.Explain + " " + (found.Count > 0 ? Loc.F("cleaner.browsers.found", CleanerEngine.JoinList(found)) : Loc.T("cleaner.browsers.none"));
    }

    bool _syncing;

    /// <summary>Updates a row from the category's last measurement.</summary>
    void UpdateRow(Row r, bool measuring = false)
    {
        var c = r.Cat;
        bool admin = _host.IsAdmin;
        bool needsAdmin = c.AdminOnly && !admin;

        // badge: admin required / irreversible / optional
        if (needsAdmin) SetBadge(r, Loc.T("cleaner.badge.admin"), B("Io"), IoSoft);
        else if (c.Kind == CleanKind.RecycleBin) SetBadge(r, Loc.T("cleaner.badge.irreversible"), B("Danger"), DangerSoft);
        else if (!c.Recommended) SetBadge(r, Loc.T("cleaner.badge.optional"), B("TextDim"), B("Bg3"));
        else r.Badge.Visibility = Visibility.Collapsed;

        r.Explain.Text = ExplainText(c);

        if (measuring || !c.Measured)
        {
            r.Size.Text = "…";
            r.Size.Foreground = B("TextFaint");
            r.Count.Text = _busy || measuring ? Loc.T("cleaner.row.measuring") : Loc.T("cleaner.row.not_measured");
            r.Note.Visibility = Visibility.Collapsed;
            SetToggle(r, false, false);
            return;
        }

        bool hasWork = c.Bytes > 0 || c.Files > 0;
        // if every existing root was skipped for safety (e.g. it contains a protected area), saying "Clean" would be misleading
        var present = c.Targets.Where(t => !t.Missing).ToList();
        bool allRefused = c.Kind == CleanKind.Files && present.Count > 0 && present.All(t => t.Refused);
        // there is content that can only be cleaned with admin rights (category that partly needs admin)
        bool onlyAdminWork = !admin && !hasWork && c.AdminBytes > 0;
        if (onlyAdminWork) SetBadge(r, Loc.T("cleaner.badge.admin"), B("Io"), IoSoft);

        // notes
        var notes = new List<string>(c.Notes);
        if (allRefused)
            notes = new List<string> { Loc.F("cleaner.row.refused", string.Join(", ", present.Select(t => t.RefuseReason).Where(x => x != null).Distinct())) };
        if (!c.AdminOnly && !admin && c.AdminBytes > 0 && hasWork) notes.Add(Loc.F("cleaner.row.admin_more", Fmt.Size(c.AdminBytes)));
        r.Note.Text = string.Join(" ", notes);
        r.Note.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (needsAdmin || onlyAdminWork)
        {
            r.Size.Text = c.AdminBytes > 0 ? Fmt.Size(c.AdminBytes) : "—";
            r.Size.Foreground = B("TextFaint");
            r.Count.Text = c.AdminBytes > 0 ? Loc.T("cleaner.row.with_admin") : Loc.T("cleaner.row.admin_to_measure");
            SetToggle(r, false, false);
            return;
        }
        if (c.Unknown)
        {
            r.Size.Text = "—";
            r.Size.Foreground = B("TextFaint");
            r.Count.Text = Loc.T("cleaner.row.unmeasurable");
            // Delivery Optimization: the Windows command can run even if the size can't be read
            bool can = c.Kind == CleanKind.DeliveryOptimization && admin;
            SetToggle(r, can, can && Choice(c));
            return;
        }
        if (allRefused)
        {
            r.Size.Text = "—";
            r.Size.Foreground = B("TextFaint");
            r.Count.Text = Loc.T("cleaner.row.skipped");
            SetToggle(r, false, false);
            return;
        }
        if (!hasWork)
        {
            r.Size.Text = c.Kind == CleanKind.RecycleBin ? Loc.T("cleaner.row.empty") : Loc.T("cleaner.row.clean");
            r.Size.Foreground = B("Music");
            r.Count.Text = c.BlockedBytes > 0 ? Loc.T("cleaner.row.for_now") : Loc.T("cleaner.row.nothing");
            SetToggle(r, false, false);
            return;
        }
        bool bin = c.Kind == CleanKind.RecycleBin;
        // the Recycle Bin may show size 0 (very small items): then the item count comes first
        r.Size.Text = bin && c.Bytes == 0 ? Loc.P("cleaner.items", c.Files, Fmt.Count(c.Files)) : Fmt.Size(c.Bytes);
        r.Size.Foreground = B("Text");
        r.Count.Text = bin ? (c.Bytes == 0 ? Loc.T("cleaner.row.tiny") : Loc.P("cleaner.items", c.Files, Fmt.Count(c.Files))) : Loc.P("cleaner.files", c.Files, Fmt.Count(c.Files));
        SetToggle(r, true, Choice(c));
    }

    bool Choice(CleanCategory c) => _choice.TryGetValue(c.Key, out var v) ? v : c.DefaultOn(_host.IsAdmin);

    void SetToggle(Row r, bool enabled, bool on)
    {
        _syncing = true;
        r.Toggle.IsEnabled = enabled && !_busy;
        r.Toggle.IsChecked = enabled && on;
        r.Toggle.Opacity = enabled ? 1 : 0.35;
        _syncing = false;
    }

    static void SetBadge(Row r, string text, Brush fg, Brush bg)
    {
        r.BadgeText.Text = text;
        r.BadgeText.Foreground = fg;
        r.Badge.Background = bg;
        r.Badge.Visibility = Visibility.Visible;
    }

    void SelectRecommended()
    {
        foreach (var r in _rows)
        {
            bool on = r.Cat.DefaultOn(_host.IsAdmin);
            _choice[r.Cat.Key] = on;
            if (r.Toggle.IsEnabled) r.Toggle.IsChecked = on;
        }
        UpdateSummary();
    }

    List<CleanCategory> Selected() =>
        _rows.Where(r => r.Toggle.IsEnabled && r.Toggle.IsChecked == true).Select(r => r.Cat).ToList();

    void UpdateSummary()
    {
        if (_busy) return;
        var sel = Selected();
        long bytes = sel.Sum(c => c.Bytes);
        long files = sel.Where(c => c.Kind != CleanKind.RecycleBin).Sum(c => c.Files);
        long total = _cats.Where(c => c.Measured && !(c.AdminOnly && !_host.IsAdmin)).Sum(c => c.Bytes);
        if (!_cats.Any(c => c.Measured)) _summary.Text = Loc.T("cleaner.measuring");
        else if (sel.Count == 0)
            _summary.Text = total > 0 ? Loc.F("cleaner.summary.total", Fmt.Size(total)) : Loc.T("cleaner.summary.nothing");
        else
            _summary.Text = Loc.P("cleaner.summary.selected", sel.Count, sel.Count, Fmt.Size(bytes))
                + (files > 0 ? " · " + Loc.P("cleaner.files", files, Fmt.Count(files)) : "")
                + (total > bytes ? "  ·  " + Loc.F("cleaner.summary.if_all", Fmt.Size(total)) : "");
        _cleanBtn.Content = sel.Count == 0 ? Loc.T("cleaner.clean") : Loc.F("cleaner.clean_size", Fmt.Size(bytes));
        _cleanBtn.IsEnabled = sel.Count > 0;
    }

    void SetBusy(bool busy, string text = null)
    {
        _busy = busy;
        _progPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _adminPanel.Visibility = !busy && !_host.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        _rescanBtn.IsEnabled = _recommendBtn.IsEnabled = _noneBtn.IsEnabled = !busy;
        _cleanBtn.IsEnabled = !busy;
        _cancelBtn.IsEnabled = true;
        if (text != null) _progText.Text = text;
        foreach (var r in _rows) if (busy) r.Toggle.IsEnabled = false;
        if (!busy) { foreach (var r in _rows) UpdateRow(r); UpdateSummary(); }
    }

    // ------------------------------------------------------------------
    // Measuring
    // ------------------------------------------------------------------

    async Task ScanAsync()
    {
        if (_busy) return;
        _cats = CleanerEngine.Build(_paths);   // browser profiles etc. may have changed
        RebuildRows();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true, Loc.T("cleaner.measuring"));
        _summary.Text = Loc.T("cleaner.measuring_safe");
        _cleanBtn.Content = Loc.T("cleaner.clean");
        bool admin = _host.IsAdmin;
        try
        {
            for (int i = 0; i < _cats.Count; i++)
            {
                var c = _cats[i];
                _progText.Text = Loc.F("cleaner.progress.measuring", c.Name);
                _bar.Value = (double)i / _cats.Count;
                try { await Task.Run(() => CleanerEngine.Measure(c, _paths, admin, ct), ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { c.Measured = true; c.Unknown = true; c.Notes.Add(Loc.F("cleaner.measure_error", ex.Message)); }
                UpdateRow(_rows[i]);
                _rows[i].Toggle.IsEnabled = false;
            }
            _bar.Value = 1;
            long rec = _cats.Where(c => c.Recommended && !(c.AdminOnly && !admin)).Sum(c => c.Bytes);
            long all = _cats.Where(c => !(c.AdminOnly && !admin)).Sum(c => c.Bytes);
            _host.SetStatus(all > rec ? Loc.F("cleaner.status.measured_optional", Fmt.Size(rec), Fmt.Size(all)) : Loc.F("cleaner.status.measured", Fmt.Size(rec)));
        }
        catch (OperationCanceledException) { _host.SetStatus(Loc.T("cleaner.status.measure_stopped")); }
        finally { SetBusy(false); }
    }

    // ------------------------------------------------------------------
    // Cleaning
    // ------------------------------------------------------------------

    async Task CleanAsync()
    {
        if (_busy) return;
        var sel = Selected();
        if (sel.Count == 0) return;
        bool admin = _host.IsAdmin;
        var owner = _host.Owner;

        var files = sel.Where(c => c.Kind != CleanKind.RecycleBin).ToList();
        var bin = sel.FirstOrDefault(c => c.Kind == CleanKind.RecycleBin);

        // 1) one confirmation for cache / temp files; the details list the locations per category
        if (files.Count > 0)
        {
            long bytes = files.Sum(c => c.Bytes), count = files.Sum(c => c.Files);
            var detail = new System.Text.StringBuilder();
            foreach (var c in files)
            {
                detail.Append("• ").Append(c.Name).Append(" — ").Append(c.Unknown ? Loc.T("cleaner.confirm.size_unknown") : Fmt.Size(c.Bytes));
                if (c.Files > 0) detail.Append(", ").Append(Loc.P("cleaner.files", c.Files, Fmt.Count(c.Files)));
                detail.AppendLine();
                if (c.MinAgeDays > 0) detail.Append("    ").AppendLine(Loc.P("cleaner.confirm.older_than", c.MinAgeDays, c.MinAgeDays));
                if (c.Kind == CleanKind.DeliveryOptimization) detail.Append("    ").AppendLine(Loc.F("cleaner.confirm.command", "Delete-DeliveryOptimizationCache"));
                foreach (var t in c.Targets.Where(t => !t.Refused && !t.Denied && !t.Blocked && (admin || !t.Admin) && (t.Files > 0 || c.Kind == CleanKind.DeliveryOptimization)))
                    detail.Append("    ").Append(t.Root).Append(t.Filter != null ? "  " + Loc.T("cleaner.confirm.dmp_only") : "").AppendLine();
            }
            var msg = (count > 0
                          ? Loc.P("cleaner.confirm.amount_files", files.Count, files.Count, Fmt.Size(bytes), Loc.P("cleaner.files", count, Fmt.Count(count)))
                          : Loc.P("cleaner.confirm.amount", files.Count, files.Count, Fmt.Size(bytes)))
                      + " " + Loc.T("cleaner.confirm.body")
                      + (bin != null ? " " + Loc.T("cleaner.confirm.bin_later") : "");
            if (!Dialog.Ask(owner, Loc.T("cleaner.confirm.title"), msg, Loc.T("cleaner.confirm.button"), false, detail.ToString().TrimEnd())) return;
        }

        // 2) Recycle Bin: a separate, explicit confirmation (irreversible)
        if (bin != null)
        {
            var (size, items, _) = CleanerEngine.RecycleBinInfo();
            bool ok = items > 0 && Dialog.Ask(owner, Loc.T("cleaner.bin.title"),
                Loc.P("cleaner.bin.text", items, Fmt.Count(items), Fmt.Size(size)),
                Loc.T("cleaner.bin.button"), true);
            if (items == 0 && files.Count == 0) { Dialog.Info(owner, Loc.T("cleaner.bin.already_empty"), Loc.T("cleaner.bin.already_empty.text")); await ScanAsync(); return; }
            if (!ok) { bin = null; if (files.Count == 0) return; }
            else bin.ConfirmedItems = items;   // the engine empties it only while it holds no more than this many items
        }

        var todo = files.ToList();
        if (bin != null) todo.Add(bin);

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true, Loc.T("cleaner.cleaning"));
        _summary.Text = Loc.T("cleaner.cleaning_note");
        var deleted = new List<string>();
        void OnDeleted(string p) { lock (deleted) deleted.Add(p); }
        var results = new List<CategoryResult>();
        bool cancelled = false;
        try
        {
            for (int i = 0; i < todo.Count; i++)
            {
                var c = todo[i];
                _progText.Text = Loc.F("cleaner.progress.cleaning", c.Name);
                _bar.Value = (double)i / todo.Count;
                CategoryResult res;
                try { res = await CleanerEngine.CleanAsync(c, _paths, admin, OnDeleted, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { res = new CategoryResult { Category = c }; res.Notes.Add(Loc.F("cleaner.clean_error", ex.Message)); }
                results.Add(res);
                if (res.Cancelled || ct.IsCancellationRequested) { cancelled = true; break; }
            }
            _bar.Value = 1;
        }
        catch (OperationCanceledException) { cancelled = true; }
        finally { if (bin != null) bin.ConfirmedItems = -1; }

        // report, history, map refresh
        List<string> snapshot;
        lock (deleted) snapshot = deleted.ToList();
        var freed = results.Sum(r => r.Bytes);
        // cancelling may drop the result of the interrupted category, but its deleted files are in the list: record it anyway
        var report = results.Count > 0 || snapshot.Count > 0 ? await Task.Run(() => CleanerEngine.WriteReport(_paths.ReportDir, results, snapshot)) : null;
        if (results.Any(r => r.Ran || r.Bytes > 0) || snapshot.Count > 0) CleanerEngine.Record(results, report);
        var roots = results.SelectMany(r => r.Roots).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (roots.Count > 0) try { _host.NotifyChanged(roots); } catch { }
        ShowResult(results, freed, report, cancelled);
        _host.SetStatus(Loc.F(cancelled ? "cleaner.status.clean_stopped" : "cleaner.status.clean_done", Fmt.Size(freed)));

        SetBusy(false);
        await ScanAsync();   // measure again
    }

    void ShowResult(List<CategoryResult> results, long freed, string report, bool cancelled)
    {
        long files = results.Where(r => r.Category.Kind != CleanKind.RecycleBin).Sum(r => r.Files);
        int inUse = results.Sum(r => r.InUse);
        var title = freed > 0 ? Loc.F("cleaner.result.freed", Fmt.Size(freed)) : Loc.T("cleaner.result.done");
        _resultTitle.Text = cancelled ? Loc.F("cleaner.result.stopped", title) : title;
        var parts = new List<string>();
        if (files > 0) parts.Add(Loc.P("cleaner.result.deleted", files, Fmt.Count(files)));
        var rb = results.FirstOrDefault(r => r.Category.Kind == CleanKind.RecycleBin && r.Ran);
        if (rb != null) parts.Add(Loc.T("cleaner.result.bin_emptied"));
        if (inUse > 0) parts.Add(Loc.P("cleaner.result.in_use", inUse, Fmt.Count(inUse)));
        var notes = results.SelectMany(r => r.Notes).Distinct().ToList();
        var text = parts.Count > 0 ? Loc.Cap(string.Join(" · ", parts)) + "." : Loc.T("cleaner.result.nothing");
        if (notes.Count > 0) text += " " + string.Join(" ", notes);
        _resultSub.Text = text;
        _lastReport = report;
        _resultOpen.Visibility = report != null && File.Exists(report) ? Visibility.Visible : Visibility.Collapsed;
        _resultCard.Visibility = Visibility.Visible;
    }

    void OpenReport()
    {
        if (_lastReport == null || !File.Exists(_lastReport)) return;
        try { Process.Start(new ProcessStartInfo(_lastReport) { UseShellExecute = true }); }
        catch (Exception ex) { Dialog.Info(_host.Owner, Loc.T("cleaner.result.open_failed"), ex.Message); }
    }
}
