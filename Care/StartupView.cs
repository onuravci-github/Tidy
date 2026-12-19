using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Tidy.Care;

/// <summary>
/// The "Startup" tool: apps, scheduled tasks and services that run when the computer starts.
/// Enables/disables them undoably, the way Task Manager does; never deletes any program.
/// The page layout matches all the care tools: title · action bar · list in a card · footer.
/// </summary>
public sealed class StartupView : UserControl
{
    readonly ICareHost _host;
    readonly StartupEnv _env = StartupEnv.Real();
    List<StartupItem> _items = new();
    CancellationTokenSource _cts;
    bool _loadedOnce, _dirty, _loading, _working;   // _working: a removal is in progress (guards against double clicks)
    string _filter = "all";   // all | on | off | broken

    // controls
    readonly TextBlock _counter = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _list = new() { Margin = new Thickness(6, 4, 6, 8) };
    readonly ScrollViewer _scroll;
    readonly TextBox _search;
    readonly TextBlock _searchHint;
    readonly CheckBox _showWin;
    readonly Button _rescan, _add;
    // the item just added via "Add program": highlighted in the list and scrolled into view
    RegLoc _hlLoc;
    string _hlName;
    bool _hlScroll;
    readonly FrameworkElement _adminNote;
    readonly Grid _busy;
    readonly TextBlock _busyText;
    readonly StackPanel _empty;
    readonly TextBlock _emptyTitle, _emptyText;
    readonly TextBlock _summary;
    readonly Button _removeAll;
    readonly RadioButton _chipAll, _chipOn, _chipOff, _chipBroken;

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style S(string k) => (Style)Application.Current.FindResource(k);
    static FontFamily IconFont => (FontFamily)Application.Current.FindResource("Icons");
    static readonly Brush RowHover = new SolidColorBrush(Color.FromRgb(0x1E, 0x21, 0x29));
    static readonly Brush DangerSoft = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0x5C, 0x6C));
    static readonly Brush IoSoft = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xB5, 0x47));

    static TextBlock Glyph(string g, double size, Brush fg) => new()
    {
        Text = g, FontFamily = IconFont, FontSize = size, Foreground = fg,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };

    public StartupView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------- 0: title + counter ----------
        var head = new Grid { Margin = new Thickness(2, 4, 0, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = Loc.T("start.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock
        {
            Text = Loc.T("start.intro"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 24, 0), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left, LineHeight = 19,
        });
        head.Children.Add(titles);
        var counterBox = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 8, 16, 8), VerticalAlignment = VerticalAlignment.Top, Child = _counter };
        Grid.SetColumn(counterBox, 1);
        head.Children.Add(counterBox);
        root.Children.Add(head);

        // ---------- 1: action bar ----------
        var bar = new DockPanel { Margin = new Thickness(0, 12, 0, 12), LastChildFill = false };
        _rescan = new Button { Style = S("AccentButton"), Height = 34, Padding = new Thickness(14, 0, 16, 0), Content = IconText("\uE72C", Loc.T("start.rescan"), Brushes.White) };
        _rescan.Click += async (s, e) => { _hlName = null; await Reload(); };
        DockPanel.SetDock(_rescan, Dock.Left);
        bar.Children.Add(_rescan);
        _add = new Button
        {
            Height = 34, Padding = new Thickness(12, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0), Content = IconText("\uE710", Loc.T("start.btn.add"), B("Text")),
            ToolTip = Loc.T("start.btn.add.tip"),
        };
        _add.Click += async (s, e) => await AddProgram();
        DockPanel.SetDock(_add, Dock.Left);
        bar.Children.Add(_add);

        // search box
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.Children.Add(Glyph("\uE721", 12, B("TextFaint")));
        _search = new TextBox { Style = S("PlainTextBox"), FontSize = 12.5, Margin = new Thickness(0, 0, 8, 0) };
        _searchHint = new TextBlock { Text = Loc.T("start.search.hint"), Foreground = B("TextFaint"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        Grid.SetColumn(_search, 1); Grid.SetColumn(_searchHint, 1);
        searchGrid.Children.Add(_searchHint);
        searchGrid.Children.Add(_search);
        var searchBox = new Border
        {
            Background = B("Bg2"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
            Height = 34, Width = 230, Margin = new Thickness(10, 0, 14, 0), Child = searchGrid, Cursor = Cursors.IBeam,
        };
        searchBox.MouseLeftButtonDown += (s, e) => _search.Focus();
        _search.TextChanged += (s, e) => { _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Fill(); };
        _search.KeyDown += (s, e) => { if (e.Key == Key.Escape) _search.Text = ""; };
        DockPanel.SetDock(searchBox, Dock.Left);
        bar.Children.Add(searchBox);

        // filter chips
        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        RadioButton Chip(string text, string key)
        {
            var rb = new RadioButton { Style = S("SmallChip"), Content = text, GroupName = "startupFilter" + GetHashCode(), Tag = key, IsChecked = key == "all" };
            rb.Checked += (s, e) => { _filter = key; Fill(); };
            chips.Children.Add(rb);
            return rb;
        }
        _chipAll = Chip(Loc.T("start.chip.all"), "all");
        _chipOn = Chip(Loc.T("start.chip.on"), "on");
        _chipOff = Chip(Loc.T("start.chip.off"), "off");
        _chipBroken = Chip(Loc.T("start.chip.broken"), "broken");
        DockPanel.SetDock(chips, Dock.Left);
        bar.Children.Add(chips);

        _showWin = new CheckBox
        {
            Content = new TextBlock { Text = Loc.T("start.show_win"), Foreground = B("TextDim") },
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0),
            ToolTip = Loc.T("start.show_win.tip"),
        };
        _showWin.Checked += (s, e) => Fill();
        _showWin.Unchecked += (s, e) => Fill();
        DockPanel.SetDock(_showWin, Dock.Left);
        bar.Children.Add(_showWin);

        // admin note (on the right)
        var adminBtn = new Button
        {
            Style = S("GhostButton"), Height = 30, Padding = new Thickness(10, 0, 10, 0),
            Content = IconText("\uEA18", Loc.T("start.admin"), B("Io"), 12),
            ToolTip = Loc.T("start.admin.tip"),
        };
        adminBtn.Click += (s, e) => _host.RequestAdmin(Loc.T("start.admin.request"));
        _adminNote = new Border { Background = IoSoft, CornerRadius = new CornerRadius(7), Child = adminBtn, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        DockPanel.SetDock(_adminNote, Dock.Right);
        bar.Children.Add(_adminNote);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // ---------- 2: list card ----------
        var cardGrid = new Grid();
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _list };
        cardGrid.Children.Add(_scroll);

        _busyText = new TextBlock { Text = Loc.T("start.loading"), Foreground = B("TextDim"), HorizontalAlignment = HorizontalAlignment.Center };
        var busyPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Width = 320 };
        busyPanel.Children.Add(_busyText);
        busyPanel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 12, 0, 14) });
        var cancel = new Button { Content = Loc.T("start.cancel"), MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Center };
        cancel.Click += (s, e) => _cts?.Cancel();
        busyPanel.Children.Add(cancel);
        _busy = new Grid { Background = B("Bg1"), Visibility = Visibility.Collapsed };
        _busy.Children.Add(busyPanel);
        cardGrid.Children.Add(_busy);

        _empty = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440, Visibility = Visibility.Collapsed };
        _empty.Children.Add(Glyph("\uE73E", 22, B("Music")));
        _emptyTitle = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        _emptyText = new TextBlock { Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        _empty.Children.Add(_emptyTitle);
        _empty.Children.Add(_emptyText);
        cardGrid.Children.Add(_empty);

        var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Child = cardGrid, ClipToBounds = true };
        Grid.SetRow(card, 2);
        root.Children.Add(card);

        // ---------- 3: footer ----------
        var foot = new DockPanel { Margin = new Thickness(2, 12, 0, 0), LastChildFill = true };
        _removeAll = new Button { Height = 34, Padding = new Thickness(14, 0, 16, 0), Visibility = Visibility.Collapsed };
        _removeAll.Click += async (s, e) => await RemoveAllBroken();
        DockPanel.SetDock(_removeAll, Dock.Right);
        foot.Children.Add(_removeAll);
        _summary = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        foot.Children.Add(_summary);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;

        Loaded += async (s, e) =>
        {
            if (!_loadedOnce) { _loadedOnce = true; await Reload(); PreviewForShot(); }
            else if (_dirty) await Reload();
        };
        // external changes such as an undo from History: refresh when visible
        ChangeLog.Changed += () => { if (!_loading) _dirty = true; };
        IsVisibleChanged += async (s, e) => { if (IsVisible && _loadedOnce && _dirty && !_loading) await Reload(); };
    }

    static StackPanel IconText(string glyph, string text, Brush fg, double size = 12.5)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var g = Glyph(glyph, size - 0.5, fg); g.Margin = new Thickness(0, 1, 8, 0);
        sp.Children.Add(g);
        sp.Children.Add(new TextBlock { Text = text, Foreground = fg, FontSize = size, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    // =================================================================
    // Loading
    // =================================================================

    async Task Reload()
    {
        if (_loading) return;
        _loading = true; _dirty = false;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _busy.Visibility = Visibility.Visible;
        _empty.Visibility = Visibility.Collapsed;
        _rescan.IsEnabled = false;
        _busyText.Text = Loc.T("start.loading");
        _host.SetStatus(Loc.T("start.loading"));
        try
        {
            _items = await StartupEngine.LoadAsync(_env, ct);
            _host.SetStatus(Loc.P("start.status.loaded", _items.Count, Fmt.Count(_items.Count)));
        }
        catch (OperationCanceledException)
        {
            _host.SetStatus(Loc.T("start.status.cancelled"));
            if (_items.Count == 0) ShowEmpty("\uE711", B("TextFaint"), Loc.T("start.empty.cancelled.title"), Loc.T("start.empty.cancelled.text"));
        }
        catch (Exception ex)
        {
            _items = new();
            ShowEmpty("\uE783", B("Danger"), Loc.T("start.empty.error.title"), ex.Message);
        }
        finally
        {
            _busy.Visibility = Visibility.Collapsed;
            _rescan.IsEnabled = true;
            _loading = false;
            _dirty = false;
        }
        Fill();
    }

    // =================================================================
    // List
    // =================================================================

    bool Visible(StartupItem i) => !i.IsWindowsTask || _showWin.IsChecked == true;

    bool Matches(StartupItem i, string q)
    {
        if (q.Length == 0) return true;
        foreach (var t in new[] { i.Name, i.RawName, i.Publisher, i.Command, i.SourceLabel, i.TaskPath, i.Description })
            if (!string.IsNullOrEmpty(t) && t.Contains(q, StringComparison.CurrentCultureIgnoreCase)) return true;
        return false;
    }

    void Fill()
    {
        if (_chipAll == null) return;   // still being constructed
        var pool = _items.Where(Visible).ToList();
        int on = pool.Count(i => i.Enabled), off = pool.Count(i => !i.Enabled), broken = pool.Count(i => i.Missing);
        UpdateCounter(on, off);
        _chipBroken.Content = broken > 0 ? Loc.F("start.chip.broken.count", broken) : Loc.T("start.chip.broken");
        _adminNote.Visibility = !_host.IsAdmin && pool.Any(i => i.NeedsAdmin && i.CanToggle) ? Visibility.Visible : Visibility.Collapsed;

        var q = _search.Text.Trim();
        var shown = pool.Where(i => Matches(i, q)).Where(i => _filter switch
        {
            "on" => i.Enabled && !i.ReadOnly,
            "off" => !i.Enabled,
            "broken" => i.Missing,
            _ => true,
        }).ToList();

        _list.Children.Clear();
        var cmp = StringComparer.Create(Fmt.Culture, true);
        foreach (var (grp, title, sub) in new[]
        {
            (StartupGroup.App, Loc.T("start.group.apps"), Loc.T("start.group.apps.sub")),
            (StartupGroup.Task, Loc.T("start.group.tasks"), Loc.T("start.group.tasks.sub")),
            (StartupGroup.Service, Loc.T("start.group.services"), Loc.T("start.group.services.sub")),
        })
        {
            var g = shown.Where(i => i.Group == grp).OrderBy(i => i.IsWindowsTask).ThenBy(i => i.ReadOnly).ThenBy(i => i.Name, cmp).ToList();
            if (g.Count == 0) continue;
            string extra = "";
            if (grp == StartupGroup.Task && _showWin.IsChecked != true)
            {
                int hidden = _items.Count(i => i.IsWindowsTask);
                if (hidden > 0) extra = " · " + Loc.P("start.group.win_hidden", hidden, Fmt.Count(hidden));
            }
            _list.Children.Add(GroupHeader(title, g.Count, sub + extra, _list.Children.Count == 0));
            for (int n = 0; n < g.Count; n++)
            {
                if (n > 0) _list.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(58, 0, 10, 0) });
                _list.Children.Add(Row(g[n]));
            }
        }

        // empty states
        if (!_loading)
        {
            if (_items.Count == 0 && _empty.Visibility == Visibility.Visible) { /* an error is being shown */ }
            else if (shown.Count == 0)
            {
                if (q.Length > 0) ShowEmpty("\uE721", B("TextFaint"), Loc.T("start.empty.no_match.title"), Loc.F("start.empty.no_match.text", q));
                else if (_filter == "broken") ShowEmpty("\uE73E", B("Music"), Loc.T("start.empty.no_broken.title"), Loc.T("start.empty.no_broken.text"));
                else if (_filter == "off") ShowEmpty("\uE73E", B("Music"), Loc.T("start.empty.no_off.title"), Loc.T("start.empty.no_off.text"));
                else ShowEmpty("\uE73E", B("Music"), Loc.T("start.empty.nothing.title"), Loc.T("start.empty.nothing.text"));
            }
            else _empty.Visibility = Visibility.Collapsed;
        }

        // footer
        int apps = pool.Count(i => i.Group == StartupGroup.App), tasks = pool.Count(i => i.Group == StartupGroup.Task), svcs = pool.Count(i => i.Group == StartupGroup.Service);
        var parts = new List<string> { Loc.P("start.sum.apps", apps, Fmt.Count(apps)), Loc.P("start.sum.tasks", tasks, Fmt.Count(tasks)), Loc.P("start.sum.services", svcs, Fmt.Count(svcs)) };
        if (broken > 0) parts.Add(Loc.P("start.sum.broken", broken, Fmt.Count(broken)));
        int locked = pool.Count(i => i.Locked);
        if (locked > 0) parts.Add(Loc.P("start.sum.locked", locked, Fmt.Count(locked)));
        _summary.Text = _items.Count == 0 ? "" : string.Join(" · ", parts) + "  —  " + Loc.T("start.sum.tail");
        var removable = pool.Where(i => i.CanRemove).ToList();
        _removeAll.Visibility = removable.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _removeAll.Content = IconText("\uE74D", Loc.F("start.remove_all", removable.Count), B("Text"));
    }

    void UpdateCounter(int on, int off)
    {
        _counter.Inlines.Clear();
        _counter.Inlines.Add(new Run(Fmt.Count(on)) { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = B("Text") });
        _counter.Inlines.Add(new Run(" " + Loc.T("start.counter.on")) { Foreground = B("TextDim"), FontSize = 13 });
        _counter.Inlines.Add(new Run("   ·   ") { Foreground = B("TextFaint"), FontSize = 13 });
        _counter.Inlines.Add(new Run(Fmt.Count(off)) { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = B("Text") });
        _counter.Inlines.Add(new Run(" " + Loc.T("start.counter.off")) { Foreground = B("TextDim"), FontSize = 13 });
    }

    void ShowEmpty(string glyph, Brush fg, string title, string text)
    {
        var g = (TextBlock)_empty.Children[0];
        g.Text = glyph; g.Foreground = fg;
        _emptyTitle.Text = title;
        _emptyText.Text = text;
        _empty.Visibility = Visibility.Visible;
    }

    FrameworkElement GroupHeader(string title, int count, string sub, bool first)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, first ? 10 : 22, 10, 6) };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new Border
        {
            Background = B("Bg3"), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = Fmt.Count(count), FontSize = 11, Foreground = B("TextDim") },
        });
        sp.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = B("TextFaint"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return sp;
    }

    FrameworkElement Row(StartupItem it)
    {
        var g = new Grid { Height = 56 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });                      // icon
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });    // name + command
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                         // badge
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });                     // source
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                         // buttons
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });                     // switch
        bool dim = !it.Enabled && !it.ReadOnly;

        // icon: the real program icon, otherwise a glyph based on the group
        var iconHost = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = B("AccentSoft"),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
            Opacity = dim ? 0.5 : 1,
        };
        string fallback = it.Missing ? "\uE7BA" : it.Group switch { StartupGroup.Task => "\uE823", StartupGroup.Service => "\uE912", _ => "\uE71D" };
        iconHost.Child = Glyph(fallback, 14, it.Missing ? B("Io") : B("AccentHover"));
        var iconPath = it.IconPath;   // found during the scan: no disk/network query here
        if (iconPath != null)
        {
            Thumbs.Request(iconPath, 32, 32, false, pic =>
            {
                if (pic?.Image == null) return;
                iconHost.Background = Brushes.Transparent;
                iconHost.Child = new Image { Source = pic.Image, Width = 26, Height = 26, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(iconHost.Child, BitmapScalingMode.HighQuality);
            });
        }
        g.Children.Add(iconHost);

        // name, publisher, command
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var nameLine = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        nameLine.Inlines.Add(new Run(it.Name) { FontSize = 13.5, Foreground = dim ? B("TextDim") : B("Text") });
        nameLine.Inlines.Add(new Run("   " + (it.Publisher.Length > 0 ? it.Publisher : Loc.T("start.row.no_publisher"))) { FontSize = 12, Foreground = it.Publisher.Length > 0 ? B("TextDim") : B("TextFaint") });
        text.Children.Add(nameLine);
        var cmd = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(it.Command) ? Loc.T("start.row.no_command") : it.Command, FontSize = 11.5, Foreground = B("TextFaint"),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
        };
        text.Children.Add(cmd);
        text.ToolTip = Tip(it);
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        // badges
        var badges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        bool hl = _hlName != null && it.Kind == StartupKind.RegistryRun && it.RawName == _hlName && it.RunLoc == _hlLoc;
        if (hl) badges.Children.Add(Pill(Loc.T("start.pill.new"), B("AccentHover"), B("AccentSoft"), Loc.T("start.pill.new.tip")));
        if (it.EmptyCommand) badges.Children.Add(Pill(Loc.T("start.pill.empty"), B("Danger"), DangerSoft, Loc.T("start.pill.empty.tip")));
        else if (it.Missing) badges.Children.Add(Pill(Loc.T("start.pill.missing"), B("Danger"), DangerSoft, Loc.F("start.pill.missing.tip", it.Target)));
        if (it.NeedsAdmin && it.CanToggle && !_host.IsAdmin)
        {
            var sh = Glyph("\uEA18", 12, B("TextFaint"));
            sh.ToolTip = Loc.T("start.row.admin.tip");
            sh.Margin = new Thickness(8, 0, 0, 0);
            badges.Children.Add(sh);
        }
        Grid.SetColumn(badges, 2);
        g.Children.Add(badges);

        // source
        var src = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        src.Children.Add(new TextBlock { Text = it.SourceLabel, FontSize = 12, Foreground = B("TextDim"), TextTrimming = TextTrimming.CharacterEllipsis });
        var note = it.StateNote;
        if (it.ReadOnly) note = Loc.T("start.row.run_once");
        if (!string.IsNullOrEmpty(note))
            src.Children.Add(new TextBlock { Text = note, FontSize = 11.5, Foreground = B("TextFaint"), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(src, 3);
        g.Children.Add(src);

        // buttons: open location, (if broken) remove entry
        var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var open = new Button { Style = S("IconButton"), Content = "\uED25", FontSize = 14, Foreground = B("TextDim"), ToolTip = Loc.T("start.row.open"), IsEnabled = it.Location != null };
        open.Click += (s, e) => OpenLocation(it);
        acts.Children.Add(open);
        if (it.CanRemove)
        {
            var rm = new Button { Style = S("IconButton"), Content = "\uE74D", FontSize = 14, Foreground = B("Danger"), ToolTip = Loc.T("start.row.remove") };
            rm.Click += async (s, e) => await RemoveOne(it);
            acts.Children.Add(rm);
        }
        else acts.Children.Add(new Border { Width = 34 });   // keep the alignment
        Grid.SetColumn(acts, 4);
        g.Children.Add(acts);

        // state switch / lock
        FrameworkElement state;
        if (it.Locked || it.ReadOnly)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
            sp.Children.Add(Glyph(it.Locked ? "\uE72E" : "\uE946", 12, B("TextFaint")));
            sp.Children.Add(new TextBlock { Text = it.Locked ? Loc.T("start.row.locked") : Loc.T("start.row.readonly"), FontSize = 12, Foreground = B("TextFaint"), Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.ToolTip = it.Locked ? it.LockReason : it.ReadOnlyReason;
            state = sp;
        }
        else
        {
            var cb = new CheckBox
            {
                IsChecked = it.Enabled, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = SwitchText(it), Foreground = it.Enabled ? B("Text") : B("TextDim"), FontSize = 12.5 },
                ToolTip = it.Group == StartupGroup.Service ? Loc.T("start.row.svc.tip") : it.Enabled ? Loc.T("start.row.disable.tip") : Loc.T("start.row.enable.tip"),
            };
            // must not flip by itself: confirm first, then act (mouse and keyboard)
            cb.PreviewMouseLeftButtonDown += async (s, e) => { e.Handled = true; await Toggle(it, cb); };
            cb.PreviewKeyDown += async (s, e) =>
            {
                if (e.Key is not (Key.Space or Key.Enter)) return;
                e.Handled = true;
                await Toggle(it, cb);
            };
            state = cb;
        }
        state.Margin = new Thickness(0, 0, 16, 0);
        Grid.SetColumn(state, 5);
        g.Children.Add(state);

        var row = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(8), Child = g };
        row.MouseEnter += (s, e) => row.Background = RowHover;
        row.MouseLeave += (s, e) => row.Background = Brushes.Transparent;
        if (hl && _hlScroll)
        {
            _hlScroll = false;
            // a short highlight: appears, then slowly fades out
            var flash = new SolidColorBrush(Color.FromArgb(0x55, 0x7B, 0x6C, 0xFF));
            row.Background = flash;
            flash.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(1400)) { BeginTime = TimeSpan.FromMilliseconds(1800) });
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => row.BringIntoView());
        }
        return row;
    }

    static string SwitchText(StartupItem it) => Loc.T(it.Group == StartupGroup.Service ? (it.Enabled ? "start.switch.auto" : "start.switch.manual") : it.Enabled ? "start.switch.on" : "start.switch.off");

    static FrameworkElement Pill(string text, Brush fg, Brush bg, string tip) => new Border
    {
        Background = bg, CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 2, 9, 3), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip,
        Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = fg },
    };

    static string Tip(StartupItem it)
    {
        var lines = new List<string> { it.Name };
        if (it.RawName != it.Name && !string.IsNullOrEmpty(it.RawName)) lines.Add(Loc.F("start.tip.raw_name", it.RawName));
        if (!string.IsNullOrEmpty(it.Description) && it.Description != it.Name) lines.Add(it.Description);
        if (!string.IsNullOrEmpty(it.TaskPath)) lines.Add(Loc.F("start.tip.task", it.TaskPath));
        if (!string.IsNullOrEmpty(it.Command)) lines.Add(Loc.F("start.tip.command", it.Command));
        if (!string.IsNullOrEmpty(it.LnkPath)) lines.Add(Loc.F("start.tip.shortcut", it.LnkPath));
        if (it.Locked) lines.Add(it.LockReason);
        return string.Join("\n", lines);
    }

    // =================================================================
    // Actions
    // =================================================================

    void OpenLocation(StartupItem it)
    {
        var p = it.Location;
        if (p == null || !(File.Exists(p) || Directory.Exists(p))) { _host.SetStatus(Loc.T("start.loc.not_found")); return; }
        try
        {
            if (File.Exists(p)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("explorer.exe", $"\"{p}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { _host.SetStatus(Loc.F("start.loc.failed", ex.Message)); }
    }

    async Task Toggle(StartupItem it, CheckBox cb)
    {
        if (!it.CanToggle || _loading) return;
        bool enable = !it.Enabled;
        if (it.NeedsAdmin && !_host.IsAdmin)
        {
            _host.RequestAdmin(Loc.F("start.toggle.admin", it.Name));
            return;
        }
        string title, msg, ok;
        string detail = $"{it.SourceLabel}{(it.TaskPath != null ? " · " + it.TaskPath : "")}\n{it.Command}";
        switch (it.Group)
        {
            case StartupGroup.Service:
                title = Loc.T(enable ? "start.toggle.svc_on.title" : "start.toggle.svc_off.title");
                msg = Loc.F(enable ? "start.toggle.svc_on.msg" : "start.toggle.svc_off.msg", it.Name);
                ok = Loc.T(enable ? "start.toggle.svc_on.ok" : "start.toggle.svc_off.ok");
                break;
            case StartupGroup.Task:
                title = Loc.T(enable ? "start.toggle.task_on.title" : "start.toggle.task_off.title");
                msg = enable ? TaskEnableMessage(it) : Loc.F("start.toggle.task_off.msg", it.Name);
                ok = Loc.T(enable ? "start.toggle.on.ok" : "start.toggle.off.ok");
                break;
            default:
                title = Loc.T(enable ? "start.toggle.app_on.title" : "start.toggle.app_off.title");
                msg = Loc.F(enable ? "start.toggle.app_on.msg" : "start.toggle.app_off.msg", it.Name);
                ok = Loc.T(enable ? "start.toggle.on.ok" : "start.toggle.off.ok");
                break;
        }
        if (!Dialog.Ask(_host.Owner, title, msg, ok, false, detail)) return;

        cb.IsEnabled = false;
        StartupResult r;
        try { r = await Task.Run(() => StartupEngine.SetEnabled(_env, it, enable)); }
        catch (Exception ex) { r = StartupResult.Fail(ex.Message); }
        _dirty = false;
        if (r.NeedAdmin) { cb.IsEnabled = true; _host.RequestAdmin(Loc.F("start.toggle.admin_item", it.Name)); return; }
        if (r.Stale) { _host.SetStatus(r.Message); await Reload(); return; }
        if (!r.Ok) { cb.IsEnabled = true; Dialog.Info(_host.Owner, Loc.T("start.toggle.failed"), r.Message); return; }
        _host.SetStatus(r.Message);
        Fill();
    }

    /// <summary>The "Re-enable the task?" text: a separate sentence per trigger (instead of embedding the displayed note in a sentence).
    /// The engine builds StateNote from the same Loc keys; if it isn't recognized, falls back to the generic sentence.</summary>
    static string TaskEnableMessage(StartupItem it)
    {
        var n = it.StateNote ?? "";
        if (n == Loc.T("start.eng.task.boot_logon")) return Loc.F("start.toggle.task_on.msg.boot_logon", it.Name);
        if (n == Loc.T("start.eng.task.logon")) return Loc.F("start.toggle.task_on.msg.logon", it.Name);
        if (n == Loc.T("start.eng.task.boot")) return Loc.F("start.toggle.task_on.msg.boot", it.Name);
        return n.Length > 0 ? Loc.F("start.toggle.task_on.msg", it.Name, Loc.Lower(n)) : Loc.F("start.toggle.task_on.msg.plain", it.Name);
    }

    async Task AddProgram()
    {
        if (_loading || _working) return;
        // called from an event handler: an unhandled exception on the UI thread must not crash the app
        try { await AddProgramCore(); }
        catch (Exception ex)
        {
            _working = false; _add.IsEnabled = true;
            Dialog.Info(_host.Owner, Loc.T("start.addprog.failed"), Loc.F("start.addprog.unexpected", ex.Message));
        }
    }

    async Task AddProgramCore()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("start.addprog.pick"),
            Filter = Loc.T("start.addprog.filter") + " (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd",
            DereferenceLinks = false,   // take the shortcut itself: we resolve its target and parameters ourselves
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(_host.Owner) != true) return;
        var file = dlg.FileName;
        _working = true; _add.IsEnabled = false;
        StartupAddPlan plan;
        try { plan = await Task.Run(() => StartupEngine.PlanAdd(_env, file)); }
        finally { _working = false; _add.IsEnabled = true; }
        if (plan.Error != null) { Dialog.Info(_host.Owner, Loc.T("start.addprog.cant"), plan.Error); return; }

        var choice = StartupAddDialog.Show(_host.Owner, plan, _host.IsAdmin);
        if (choice == null) return;
        if (choice.AllUsers && !_host.IsAdmin)
        {
            _host.RequestAdmin(Loc.T("start.eng.add.admin_all"));
            return;
        }

        StartupResult r;
        _working = true; _add.IsEnabled = false;
        try { r = await Task.Run(() => StartupEngine.AddProgram(_env, plan.Target, choice.Args, choice.Name, choice.AllUsers)); }
        catch (Exception ex) { r = StartupResult.Fail(ex.Message); }
        finally { _working = false; _add.IsEnabled = true; }
        if (r.NeedAdmin) { _host.RequestAdmin(r.Message); return; }
        if (!r.Ok) { Dialog.Info(_host.Owner, Loc.T("start.addprog.not_added"), r.Message); return; }
        _host.SetStatus(r.Message);
        // make the new item visible: search and filter are reset, the item is highlighted and scrolled into view
        _hlLoc = r.AddedLoc; _hlName = r.AddedName; _hlScroll = true;
        _search.Text = "";
        _chipAll.IsChecked = true;
        // if another read is in progress (it may have started before the write), wait for it to finish, then read again
        for (int i = 0; _loading && i < 600; i++) await Task.Delay(50);
        await Reload();
    }

    /// <summary>Screenshot test (--shot … --test=care=Startup;startupadd): renders a preview of the add dialog
    /// to PNG. No window is shown and nothing is added.</summary>
    void PreviewForShot()
    {
        var args = Environment.GetCommandLineArgs();
        var shot = args.FirstOrDefault(a => a.StartsWith("--shot="))?[7..];
        var script = args.FirstOrDefault(a => a.StartsWith("--test=")) ?? "";
        if (shot == null || !script.Contains("startupadd")) return;
        try
        {
            var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
            var plan = StartupEngine.PlanAdd(_env, notepad);
            plan.Args = "/example";
            plan.Warning = StartupEngine.LocationWarning(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "example.exe"));
            var stem = Path.ChangeExtension(shot, null);
            StartupAddDialog.RenderPreview(plan, _host.IsAdmin, false, stem + "-add.png");
            plan.Warning = null;
            StartupAddDialog.RenderPreview(plan, false, true, stem + "-add-all-users.png");
        }
        catch (Exception ex) { File.WriteAllText(Path.ChangeExtension(shot, null) + "-add-error.txt", ex.ToString()); }
    }

    async Task RemoveOne(StartupItem it)
    {
        if (_loading || _working) return;
        if (it.NeedsAdmin && !_host.IsAdmin)
        {
            _host.RequestAdmin(Loc.F("start.remove.admin_item", it.Name));
            return;
        }
        bool lnk = it.Kind == StartupKind.StartupFolder;
        var msg = Loc.F(it.EmptyCommand ? "start.remove.msg.empty" : "start.remove.msg.missing", it.Name) + " "
                + Loc.T(lnk ? "start.remove.msg.lnk" : "start.remove.msg.reg");
        var detail = $"{it.SourceLabel}\n{(lnk ? it.LnkPath : it.Command)}\n" + (it.EmptyCommand ? Loc.T("start.remove.detail.empty") : Loc.F("start.remove.detail.missing", it.Target));
        if (!Dialog.Ask(_host.Owner, Loc.T("start.remove.title"), msg, Loc.T("start.row.remove"), true, detail)) return;
        StartupResult r;
        _working = true;
        try { r = lnk ? StartupEngine.RemoveBroken(_env, it, _host.Owner) : await Task.Run(() => StartupEngine.RemoveBroken(_env, it, _host.Owner)); }
        finally { _working = false; }
        if (r.NeedAdmin) { _host.RequestAdmin(Loc.T("start.remove.admin")); return; }
        if (!r.Ok && !r.Stale) { Dialog.Info(_host.Owner, Loc.T("start.remove.failed"), r.Message); return; }
        _host.SetStatus(r.Message);
        if (lnk && r.Ok) _host.NotifyChanged(new[] { it.LnkPath });
        await Reload();
    }

    async Task RemoveAllBroken()
    {
        if (_loading || _working) return;
        var all = _items.Where(Visible).Where(i => i.CanRemove).ToList();
        var can = all.Where(i => !i.NeedsAdmin || _host.IsAdmin).ToList();
        int needAdmin = all.Count - can.Count;
        if (can.Count == 0)
        {
            if (needAdmin > 0) _host.RequestAdmin(Loc.T("start.remove_all.admin"));
            return;
        }
        var msg = Loc.P("start.remove_all.msg", can.Count, Fmt.Count(can.Count))
                + (needAdmin > 0 ? " " + Loc.P("start.remove_all.skipped", needAdmin, Fmt.Count(needAdmin)) : "");
        var detail = string.Join("\n", can.Select(i => $"• {i.Name} — {i.SourceLabel}\n  {(i.Kind == StartupKind.StartupFolder ? i.LnkPath : i.Command)}"));
        if (!Dialog.Ask(_host.Owner, Loc.T("start.remove_all.title"), msg, Loc.P("start.remove_all.ok", can.Count, Fmt.Count(can.Count)), true, detail)) return;
        int done = 0; var fails = new List<string>();
        _working = true; _removeAll.IsEnabled = false;
        try
        {
            foreach (var it in can)
            {
                var r = it.Kind == StartupKind.StartupFolder ? StartupEngine.RemoveBroken(_env, it, _host.Owner) : await Task.Run(() => StartupEngine.RemoveBroken(_env, it, _host.Owner));
                if (r.Ok) { done++; if (it.LnkPath != null) _host.NotifyChanged(new[] { it.LnkPath }); }
                else if (r.NeedAdmin) fails.Add($"{it.Name}: {Loc.T("start.remove_all.fail_admin")}");
                else fails.Add($"{it.Name}: {r.Message}");
            }
        }
        finally { _working = false; _removeAll.IsEnabled = true; }
        _host.SetStatus(Loc.P("start.remove_all.done", done, Fmt.Count(done)) + (fails.Count > 0 ? " " + Loc.P("start.remove_all.not_done", fails.Count, fails.Count) : ""));
        if (fails.Count > 0) Dialog.Info(_host.Owner, Loc.T("start.remove_all.some_failed"), string.Join("\n", fails));
        await Reload();
    }
}
