using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Tidy.Care;

/// <summary>
/// The "Security" tool: shows the status of Windows Defender and the firewall at a glance, and runs a quick scan /
/// folder-file scan / definition update. Never touches any Defender or firewall setting.
/// </summary>
public sealed class SecurityView : UserControl
{
    readonly ICareHost _host;

    // action bar
    Button _quick, _folder, _file, _update, _refresh;
    TextBlock _scanNote;

    // job (scan/update) card
    Border _activity, _actIcon, _actAdminNote;
    TextBlock _actGlyph, _actTitle, _actSub;
    FrameworkElement _actBusy;
    Button _actCancel, _actClose;

    // overall status
    Border _bannerIcon;
    TextBlock _bannerGlyph, _bannerTitle, _bannerDetail, _bannerWho, _bannerEngine;

    // cards
    UniformGrid _cards;
    readonly Dictionary<string, CardParts> _cardParts = new();

    // threats
    StackPanel _threatList;
    TextBlock _threatCount;

    // footer line
    TextBlock _footer;

    SecuritySnapshot _snap;
    bool _reading;
    DateTime _lastRead = DateTime.MinValue;
    CancellationTokenSource _jobCts;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly Stopwatch _jobSw = new();
    string _jobRunningTitle = "";

    sealed class CardParts
    {
        public Border Card, Icon, Pill;
        public TextBlock Glyph, Value, Detail, PillText;
    }

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static FontFamily Icons => (FontFamily)Application.Current.FindResource("Icons");

    static Brush StateBrush(SecState s) => s switch
    {
        SecState.Ok => B("Music"),
        SecState.Warn => B("Io"),
        SecState.Bad => B("Danger"),
        SecState.Info => B("AccentHover"),
        _ => B("TextFaint"),
    };

    /// <summary>A soft (translucent) version of the state color: for icon squares and pills.</summary>
    static Brush Soft(SecState s)
    {
        var c = ((SolidColorBrush)StateBrush(s)).Color;
        var b = new SolidColorBrush(Color.FromArgb(0x29, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    static string StateText(SecState s) => s switch
    {
        SecState.Ok => Loc.T("sec.state.ok"),
        SecState.Warn => Loc.T("sec.state.warn"),
        SecState.Bad => Loc.T("sec.state.bad"),
        SecState.Info => Loc.T("sec.state.info"),
        _ => Loc.T("sec.state.unknown"),
    };

    static string StateGlyph(SecState s) => s switch
    {
        SecState.Ok => "\uE73E",     // check mark
        SecState.Warn => "\uE7BA",   // warning
        SecState.Bad => "\uEA39",    // error
        _ => "\uE9CE",               // unknown
    };

    public SecurityView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 0: header
        var head = new StackPanel { Margin = new Thickness(2, 4, 0, 0) };
        head.Children.Add(new TextBlock { Text = Loc.T("sec.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = Loc.T("sec.intro"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), LineHeight = 19,
        });
        root.Children.Add(head);

        // ---- 1: action bar
        var bar = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _quick = IconButton("\uE721", Loc.T("sec.quick"), "AccentButton");
        _quick.ToolTip = Loc.T("sec.quick.tip");
        _folder = IconButton("\uE8B7", Loc.T("sec.folder"));
        _folder.ToolTip = Loc.T("sec.folder.tip");
        _file = IconButton("\uE7C3", Loc.T("sec.file"));
        _file.ToolTip = Loc.T("sec.file.tip");
        _update = IconButton("\uE896", Loc.T("sec.update"));
        _update.ToolTip = Loc.T("sec.update.tip");
        _refresh = IconButton("\uE72C", Loc.T("sec.refresh"));
        _refresh.ToolTip = Loc.T("sec.refresh.tip");
        _refresh.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_refresh, 2);
        bar.Children.Add(_refresh);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(_quick); left.Children.Add(_folder); left.Children.Add(_file); left.Children.Add(_update);
        bar.Children.Add(left);
        // if scanning isn't possible, the reason (e.g. another antivirus) is shown next to the buttons
        _scanNote = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
        Grid.SetColumn(_scanNote, 1);
        bar.Children.Add(_scanNote);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        _quick.Click += async (s, e) => await RunJob(Loc.T("sec.job.quick"), "\uE721", ct => SecurityEngine.QuickScanAsync(ct), r => SecurityEngine.DescribeScan(r, Loc.T("sec.what.computer")), scan: true);
        _folder.Click += async (s, e) => await PickFolderAndScan();
        _file.Click += async (s, e) => await PickFileAndScan();
        _update.Click += async (s, e) => await RunJob(Loc.T("sec.job.update"), "\uE896", ct => SecurityEngine.UpdateSignaturesAsync(ct), SecurityEngine.DescribeUpdate, scan: false);
        _refresh.Click += async (s, e) => await Refresh();

        // ---- 2: content (scrollable)
        var content = new StackPanel();
        content.Children.Add(BuildActivity());
        content.Children.Add(BuildBanner());
        content.Children.Add(BuildCards());
        content.Children.Add(BuildThreats());
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content, Focusable = false };
        Grid.SetRow(sv, 2);
        root.Children.Add(sv);

        // ---- 3: footer line
        var foot = new DockPanel { Margin = new Thickness(2, 10, 0, 0) };
        var openWs = IconButton("\uE8A7", Loc.T("sec.open_ws"));
        openWs.Margin = new Thickness(8, 0, 0, 0);
        openWs.ToolTip = Loc.T("sec.open_ws.tip");
        openWs.Click += (s, e) => { if (!SecurityEngine.OpenWindowsSecurity()) _host.SetStatus(Loc.T("sec.open_ws.failed")); };
        DockPanel.SetDock(openWs, Dock.Right);
        foot.Children.Add(openWs);
        _footer = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Text = Loc.T("sec.reading") };
        foot.Children.Add(_footer);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;

        // scanning via file/folder drag-and-drop
        AllowDrop = true;
        DragOver += (s, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && CanScan && _jobCts == null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += async (s, e) =>
        {
            if (!CanScan || _jobCts != null || e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
            await ScanPaths(paths);
        };

        _timer.Tick += (s, e) => UpdateElapsed();
        // if the app closes (or restarts as administrator), don't leave the MpCmdRun we started orphaned
        Dispatcher.ShutdownStarted += (s, e) => { try { _jobCts?.Cancel(); } catch { } SecurityEngine.StopOwnScans(); };
        SizeChanged += (s, e) => _cards.Columns = e.NewSize.Width < 820 ? 2 : 3;
        Loaded += async (s, e) => { if ((DateTime.Now - _lastRead).TotalSeconds > 60) await Refresh(); };
        ShowLoading();
    }

    // =================================================================
    // Visual parts
    // =================================================================

    static Button IconButton(string glyph, string text, string style = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Content = sp, Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0) };
        if (style != null) b.Style = (Style)Application.Current.FindResource(style);
        ToolTipService.SetShowOnDisabled(b, true);
        return b;
    }

    static Border Square(double size, double radius, out TextBlock glyph, double fontSize)
    {
        glyph = new TextBlock { FontFamily = Icons, FontSize = fontSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(radius), Child = glyph, VerticalAlignment = VerticalAlignment.Center };
    }

    static Border Pill(out TextBlock text)
    {
        text = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        return new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 2, 9, 3), Child = text, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    }

    static void Paint(Border pill, TextBlock text, SecState s, string label = null)
    {
        pill.Background = Soft(s);
        text.Foreground = StateBrush(s);
        text.Text = label ?? StateText(s);
    }

    /// <summary>Our own sliding "busy" bar (the shared ProgressBar style has no indeterminate-mode animation).</summary>
    static FrameworkElement BusyBar(double width)
    {
        var track = new Grid { Width = width, Height = 4, ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { Background = B("Bg3"), CornerRadius = new CornerRadius(2) });
        var tt = new TranslateTransform(-70, 0);
        track.Children.Add(new Border { Width = 70, Background = B("Accent"), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = tt });
        var anim = new DoubleAnimation(-70, width, new Duration(TimeSpan.FromSeconds(1.3))) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        track.IsVisibleChanged += (s, e) =>
        {
            if (track.IsVisible) tt.BeginAnimation(TranslateTransform.XProperty, anim);
            else tt.BeginAnimation(TranslateTransform.XProperty, null);
        };
        return track;
    }

    FrameworkElement BuildActivity()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _actIcon = Square(36, 9, out _actGlyph, 16);
        _actIcon.HorizontalAlignment = HorizontalAlignment.Left;
        g.Children.Add(_actIcon);

        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        _actTitle = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _actSub = new TextBlock { Foreground = B("TextDim"), FontSize = 12, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        txt.Children.Add(_actTitle); txt.Children.Add(_actSub);
        Grid.SetColumn(txt, 1);
        g.Children.Add(txt);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _actBusy = BusyBar(180);
        _actBusy.Margin = new Thickness(0, 0, 14, 0);
        right.Children.Add(_actBusy);
        // if admin rights are needed: a small orange note + an offer to restart
        var adminBtn = new Button { Content = Loc.T("sec.admin.button"), Height = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(10, 0, 0, 0) };
        adminBtn.Click += (s, e) => _host.RequestAdmin(Loc.T("sec.admin.reason"));
        var adminRow = new StackPanel { Orientation = Orientation.Horizontal };
        adminRow.Children.Add(new TextBlock { Text = "\uE7EF", FontFamily = Icons, FontSize = 12, Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        adminRow.Children.Add(new TextBlock { Text = Loc.T("sec.admin.note"), Foreground = B("Io"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        adminRow.Children.Add(adminBtn);
        _actAdminNote = new Border { Child = adminRow, Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
        right.Children.Add(_actAdminNote);
        _actCancel = new Button { Content = Loc.T("sec.cancel"), Height = 30, Padding = new Thickness(16, 0, 16, 0) };
        _actCancel.Click += (s, e) => { _jobCts?.Cancel(); _actCancel.IsEnabled = false; _actSub.Text = Loc.T("sec.stopping"); };
        right.Children.Add(_actCancel);
        _actClose = new Button { Content = "\uE711", Style = (Style)Application.Current.FindResource("IconButton"), FontSize = 11, Foreground = B("TextDim"), ToolTip = Loc.T("sec.close") };
        _actClose.Click += (s, e) => _activity.Visibility = Visibility.Collapsed;
        right.Children.Add(_actClose);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);

        _activity = new Border
        {
            Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 12, 14), Margin = new Thickness(0, 0, 0, 12),
            BorderThickness = new Thickness(1), BorderBrush = B("Line"), Child = g, Visibility = Visibility.Collapsed,
        };
        return _activity;
    }

    FrameworkElement BuildBanner()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _bannerIcon = Square(48, 24, out _bannerGlyph, 22);
        _bannerIcon.HorizontalAlignment = HorizontalAlignment.Left;
        g.Children.Add(_bannerIcon);
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        _bannerTitle = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _bannerDetail = new TextBlock { Foreground = B("TextDim"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        txt.Children.Add(_bannerTitle); txt.Children.Add(_bannerDetail);
        Grid.SetColumn(txt, 1);
        g.Children.Add(txt);
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        who.Children.Add(new TextBlock { Text = Loc.T("sec.banner.who"), Style = (Style)Application.Current.FindResource("SectionTitle"), Margin = new Thickness(0, 0, 0, 3), HorizontalAlignment = HorizontalAlignment.Right });
        _bannerWho = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        _bannerEngine = new TextBlock { Foreground = B("TextFaint"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 0, 0) };
        who.Children.Add(_bannerWho); who.Children.Add(_bannerEngine);
        Grid.SetColumn(who, 2);
        g.Children.Add(who);
        return new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(18, 16, 20, 16), Margin = new Thickness(0, 0, 0, 12), Child = g };
    }

    FrameworkElement BuildCards()
    {
        _cards = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -12, 0) };
        foreach (var (key, title, glyph) in new[]
        {
            ("realtime", Loc.T("sec.eng.realtime.title"), "\uEA18"),
            ("signatures", Loc.T("sec.eng.sig.title"), "\uE895"),
            ("lastscan", Loc.T("sec.eng.scan.title"), "\uE721"),
            ("firewall", Loc.T("sec.eng.fw.title"), "\uE968"),
            ("tamper", Loc.T("sec.eng.tamper.title"), "\uE72E"),
            ("threats", Loc.T("sec.eng.threats.title"), "\uE7BA"),
        })
        {
            var p = new CardParts();
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            p.Icon = Square(32, 8, out p.Glyph, 15);
            p.Icon.HorizontalAlignment = HorizontalAlignment.Left;
            p.Glyph.Text = glyph;
            top.Children.Add(p.Icon);
            var t = new TextBlock { Text = title, FontSize = 13, Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(t, 1); top.Children.Add(t);
            p.Pill = Pill(out p.PillText);
            Grid.SetColumn(p.Pill, 2); top.Children.Add(p.Pill);
            g.Children.Add(top);
            p.Value = new TextBlock { FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(p.Value, 1); g.Children.Add(p.Value);
            p.Detail = new TextBlock { Foreground = B("TextDim"), FontSize = 12, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = 17, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 35 };
            Grid.SetRow(p.Detail, 2); g.Children.Add(p.Detail);
            var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 0, 12, 12), Height = 146, Child = g };
            p.Card = card;
            _cardParts[key] = p;
            _cards.Children.Add(card);
        }
        return _cards;
    }

    FrameworkElement BuildThreats()
    {
        var sp = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(16, 14, 16, 8) };
        _threatCount = new TextBlock { Foreground = B("TextFaint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_threatCount, Dock.Right);
        head.Children.Add(_threatCount);
        var ht = new StackPanel { Orientation = Orientation.Horizontal };
        ht.Children.Add(new TextBlock { Text = Loc.T("sec.threats.header"), FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(ht);
        sp.Children.Add(head);
        _threatList = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_threatList);
        return new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Child = sp, Margin = new Thickness(0, 0, 0, 2) };
    }

    // =================================================================
    // Reading and showing the status
    // =================================================================

    void ShowLoading()
    {
        _bannerIcon.Background = Soft(SecState.Info);
        _bannerGlyph.Foreground = StateBrush(SecState.Info);
        _bannerGlyph.Text = "\uEA18";
        _bannerTitle.Text = Loc.T("sec.loading.title");
        _bannerDetail.Text = Loc.T("sec.loading.detail");
        _bannerWho.Text = "…"; _bannerEngine.Text = "";
        foreach (var p in _cardParts.Values)
        {
            p.Icon.Background = B("Bg2"); p.Glyph.Foreground = B("TextFaint");
            Paint(p.Pill, p.PillText, SecState.Unknown, Loc.T("sec.loading.pill"));
            p.Value.Text = "…"; p.Value.Foreground = B("TextFaint");
            p.Detail.Text = "";
        }
        _threatList.Children.Clear();
        _threatList.Children.Add(EmptyRow("\uE895", B("TextFaint"), Loc.T("sec.loading.threats")));
        _threatCount.Text = "";
        UpdateButtons();
    }

    async Task Refresh()
    {
        if (_reading) return;
        _reading = true;
        _refresh.IsEnabled = false;
        if (_snap == null) ShowLoading(); else _footer.Text = Loc.T("sec.rereading");
        try
        {
            var snap = await SecurityEngine.ReadAsync();
            _snap = snap;
            _lastRead = DateTime.Now;
            Show(snap);
        }
        catch (Exception ex)
        {
            _footer.Text = Loc.F("sec.read_failed", ex.Message);
            _host.SetStatus(Loc.T("sec.read_failed.status"));
        }
        finally
        {
            _reading = false;
            _refresh.IsEnabled = true;
            UpdateButtons();
        }
    }

    void Show(SecuritySnapshot s)
    {
        // overall status
        var o = s.Overall;
        _bannerIcon.Background = Soft(o);
        _bannerGlyph.Foreground = StateBrush(o);
        _bannerGlyph.Text = o == SecState.Ok ? "\uEA18" : StateGlyph(o);
        _bannerTitle.Text = s.OverallTitle;
        // the protector is shown separately on the right, so use the summary without the "Protected by: …" part (we don't search for and strip that text)
        _bannerDetail.Text = s.OverallCore.Trim();
        if (_bannerDetail.Text.Length == 0) _bannerDetail.Text = Loc.T("sec.eng.sum.all_good");
        _bannerWho.Text = s.ProtectorName.Length > 0 ? s.ProtectorName : Loc.T("sec.banner.none");
        _bannerWho.Foreground = s.ProtectorName.Length > 0 ? B("Text") : B("Io");
        _bannerEngine.Text = s.DefenderActive && s.Defender.ProductVersion.Length > 0 ? Loc.F("sec.banner.version", s.Defender.ProductVersion)
                           : s.ThirdParty != null ? Loc.T("sec.banner.standby") : "";

        // cards
        foreach (var it in s.Items)
        {
            if (!_cardParts.TryGetValue(it.Key, out var p)) continue;
            p.Icon.Background = Soft(it.State);
            p.Glyph.Foreground = StateBrush(it.State);
            Paint(p.Pill, p.PillText, it.State);
            p.Value.Text = it.Value;
            p.Value.Foreground = it.State is SecState.Bad ? B("Danger") : it.State is SecState.Unknown ? B("TextDim") : B("Text");
            p.Detail.Text = it.Detail;
            p.Card.ToolTip = new TextBlock { Text = it.Title + ": " + it.Value + "\n" + it.Detail, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
        }

        // threats
        _threatList.Children.Clear();
        if (s.Threats == null)
        {
            _threatCount.Text = "";
            _threatList.Children.Add(s.ThirdParty != null && !s.DefenderActive
                ? EmptyRow("\uE946", B("TextFaint"), Loc.F("sec.threats.third", s.ThirdParty.Name))
                : EmptyRow("\uE9CE", B("TextFaint"), Loc.T("sec.threats.unreadable")));
        }
        else if (s.Threats.Count == 0)
        {
            _threatCount.Text = "";
            _threatList.Children.Add(EmptyRow("\uE73E", B("Music"), Loc.T("sec.eng.threats.none")));
        }
        else
        {
            _threatCount.Text = Loc.P("sec.threats.count", s.Threats.Count, Fmt.Count(s.Threats.Count));
            bool first = true;
            foreach (var t in s.Threats.Take(50))
            {
                if (!first) _threatList.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(16, 0, 16, 0) });
                first = false;
                _threatList.Children.Add(ThreatRow(t));
            }
            if (s.Threats.Count > 50)
                _threatList.Children.Add(new TextBlock { Text = Loc.F("sec.threats.more", s.Threats.Count - 50), Foreground = B("TextFaint"), Margin = new Thickness(16, 8, 16, 4) });
        }

        // footer line
        // the time is not glued to a grammatical suffix, so languages whose suffix depends on the number never get a wrong one
        _footer.Text = Loc.F("sec.footer", s.ReadAt.ToString("HH:mm", Fmt.Culture), s.ReadTime.TotalSeconds);
        _host.SetStatus(Loc.F("sec.status", s.OverallTitle));
        UpdateButtons();
    }

    FrameworkElement EmptyRow(string glyph, Brush color, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 8, 16, 12) };
        var sq = Square(32, 8, out var gl, 14);
        gl.Text = glyph; gl.Foreground = color;
        sq.Background = color is SolidColorBrush sc ? new SolidColorBrush(Color.FromArgb(0x29, sc.Color.R, sc.Color.G, sc.Color.B)) : B("Bg2");
        sp.Children.Add(sq);
        sp.Children.Add(new TextBlock { Text = text, Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
        return sp;
    }

    FrameworkElement ThreatRow(ThreatInfo t)
    {
        var st = t.Level;
        var g = new Grid { Height = 54, Margin = new Thickness(16, 0, 16, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        var sq = Square(32, 8, out var gl, 14);
        gl.Text = st == SecState.Ok ? "\uE73E" : "\uE7BA"; gl.Foreground = StateBrush(st);
        sq.Background = Soft(st); sq.HorizontalAlignment = HorizontalAlignment.Left;
        g.Children.Add(sq);
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        txt.Children.Add(new TextBlock { Text = t.Name.Length > 0 ? t.Name : Loc.T("sec.threat.unnamed"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var path = t.FirstPath;
        txt.Children.Add(new TextBlock
        {
            Text = path.Length > 0 ? path : Loc.T("sec.threat.no_path"), Foreground = B("TextDim"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
            ToolTip = t.Resources.Length > 0 ? string.Join("\n", t.Resources.Split('|', StringSplitOptions.RemoveEmptyEntries).Take(12)) : null,
        });
        Grid.SetColumn(txt, 1); g.Children.Add(txt);
        var pill = Pill(out var pt);
        Paint(pill, pt, st, t.StatusText);
        pill.Margin = new Thickness(0, 0, 16, 0);
        Grid.SetColumn(pill, 2); g.Children.Add(pill);
        var when = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        when.Children.Add(new TextBlock { Text = t.TimeUtc is DateTime d ? d.ToLocalTime().ToString("d MMMM, HH:mm", Fmt.Culture) : "", HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12.5 });
        if (t.SeverityText.Length > 0)
            when.Children.Add(new TextBlock { Text = Loc.F("sec.threat.severity", t.SeverityText), Foreground = B("TextFaint"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(when, 3); g.Children.Add(when);
        return g;
    }

    /// <summary>Can we scan? (MpCmdRun exists and the main protector is not another antivirus)</summary>
    bool CanScan => _scanBlockReason == null;

    string _scanBlockReason
    {
        get
        {
            if (_snap == null) return Loc.T("sec.reading");
            if (_snap.ThirdParty != null && !_snap.DefenderActive) return Loc.F("sec.eng.scan.third", _snap.ThirdParty.Name);
            if (SecurityEngine.FindMpCmdRun() == null) return Loc.T("sec.block.no_tool");
            if (_snap.Defender.Available && _snap.Defender.AntivirusEnabled == false) return Loc.T("sec.block.defender_off");
            return null;
        }
    }

    void UpdateButtons()
    {
        bool busy = _jobCts != null;
        var reason = _scanBlockReason;
        bool scanOk = reason == null && !busy;
        _quick.IsEnabled = _folder.IsEnabled = _file.IsEnabled = scanOk;
        _update.IsEnabled = !busy && _snap != null && (_snap.DefenderActive || (!_snap.Defender.Available && _snap.ThirdParty == null)) && SecurityEngine.FindMpCmdRun() != null;
        if (_snap != null && reason != null)
        {
            _scanNote.Text = reason;
            _scanNote.ToolTip = reason;
            _scanNote.Visibility = Visibility.Visible;
        }
        else _scanNote.Visibility = Visibility.Collapsed;
    }

    // =================================================================
    // Jobs: scanning and updating
    // =================================================================

    async Task PickFolderAndScan()
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("sec.pick.folder"), Multiselect = false };
        if (dlg.ShowDialog(_host.Owner) != true) return;
        await ScanPaths(new[] { dlg.FolderName });
    }

    async Task PickFileAndScan()
    {
        var dlg = new OpenFileDialog { Title = Loc.T("sec.pick.file"), Multiselect = true, CheckFileExists = true };
        if (dlg.ShowDialog(_host.Owner) != true) return;
        await ScanPaths(dlg.FileNames);
    }

    /// <summary>Scans one or more paths in sequence (for drag-and-drop, the picker dialogs and the main window).</summary>
    public async Task ScanPaths(IEnumerable<string> paths)
    {
        var all = (paths ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var list = all.Take(20).ToList();
        if (list.Count == 0) return;
        // The main window may call this right after opening the tool: if the status hasn't been read yet, read it first instead of silently dropping the request
        if (_snap == null)
        {
            if (_reading) { while (_reading) await Task.Delay(100); }
            else await Refresh();
        }
        if (_jobCts != null) { _host.SetStatus(Loc.T("sec.busy")); return; }
        if (!CanScan) { _host.SetStatus(Loc.F("sec.cant_scan", _scanBlockReason ?? "")); return; }
        if (all.Count > list.Count) _host.SetStatus(Loc.F("sec.too_many", all.Count - 20));
        if (list.Count == 1)
        {
            var p = list[0];
            var name = SecurityEngine.DisplayName(p);
            await RunJob(Loc.F("sec.job.scanning", name), Directory.Exists(p) ? "\uE8B7" : "\uE7C3", ct => SecurityEngine.ScanPathDetailedAsync(p, ct), r => SecurityEngine.DescribeScan(r, name), scan: true, sub: p);
            return;
        }
        await RunJob(Loc.P("sec.job.scanning_n", list.Count, list.Count), "\uE8B7", async ct =>
        {
            // scan them all in sequence; return the worst result (threat > error > clean)
            var total = new SecurityEngine.MpResult();
            var sw = Stopwatch.StartNew();
            foreach (var p in list)
            {
                var r = await SecurityEngine.ScanPathDetailedAsync(p, ct);
                if (r.Cancelled || r.TimedOut || r.NotFound) { r.Elapsed = sw.Elapsed; return r; }
                if (r.ExitCode == 2 || (total.ExitCode == 0 && r.ExitCode != 0)) { total.ExitCode = r.ExitCode; total.Output = r.Output; total.NeedsAdmin = r.NeedsAdmin; }
            }
            total.Elapsed = sw.Elapsed;
            return total;
        }, r => SecurityEngine.DescribeScan(r, Loc.P("sec.what.selected", list.Count, list.Count)), scan: true);
    }

    async Task RunJob(string title, string glyph, Func<CancellationToken, Task<SecurityEngine.MpResult>> work, Func<SecurityEngine.MpResult, string> describe, bool scan, string sub = null)
    {
        if (_jobCts != null) return;
        if (scan && !CanScan) return;
        _jobCts = new CancellationTokenSource();
        _jobRunningTitle = title;
        _jobSub = sub;
        UpdateButtons();

        // put the card into its "in progress" state
        _activity.Visibility = Visibility.Visible;
        _actIcon.Background = Soft(SecState.Info);
        _actGlyph.Foreground = StateBrush(SecState.Info);
        _actGlyph.Text = glyph;
        _actTitle.Text = title;
        _actBusy.Visibility = Visibility.Visible;
        _actCancel.Visibility = Visibility.Visible; _actCancel.IsEnabled = true;
        _actClose.Visibility = Visibility.Collapsed;
        _actAdminNote.Visibility = Visibility.Collapsed;
        _jobSw.Restart();
        UpdateElapsed();
        _timer.Start();
        _host.SetStatus(title + "…");

        SecurityEngine.MpResult r;
        try { r = await Task.Run(() => work(_jobCts.Token)); }
        catch (Exception ex) { r = new SecurityEngine.MpResult { ExitCode = -5, Output = ex.Message }; }
        _timer.Stop();
        _jobSw.Stop();
        var cts = _jobCts; _jobCts = null; cts.Dispose();

        // show the result
        var text = describe(r);
        SecState st = r.Cancelled ? SecState.Unknown
                    : r.ExitCode == 0 ? SecState.Ok
                    : scan && r.ExitCode == 2 ? SecState.Bad
                    : SecState.Warn;
        _actIcon.Background = Soft(st);
        _actGlyph.Foreground = StateBrush(st);
        _actGlyph.Text = r.Cancelled ? "\uE711" : StateGlyph(st);
        _actTitle.Text = text.Trim();
        _actSub.Text = Loc.F("sec.job.done", Elapsed(r.Elapsed > TimeSpan.Zero ? r.Elapsed : _jobSw.Elapsed), DateTime.Now.ToString("HH:mm", Fmt.Culture))
                     + (sub != null && !r.Cancelled ? " · " + sub : "")
                     + (st == SecState.Bad ? " · " + Loc.T("sec.job.choose_in_ws") : "");
        _actBusy.Visibility = Visibility.Collapsed;
        _actCancel.Visibility = Visibility.Collapsed;
        _actClose.Visibility = Visibility.Visible;
        _actAdminNote.Visibility = r.NeedsAdmin && !_host.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        _host.SetStatus(text.Trim());
        UpdateButtons();

        // the scan date, definition version or threat list may have changed
        if (!r.Cancelled) await Refresh();
    }

    string _jobSub;

    void UpdateElapsed()
    {
        if (_jobCts == null || _jobCts.IsCancellationRequested) return;
        _actSub.Text = Loc.F("sec.job.elapsed", Elapsed(_jobSw.Elapsed))
                     + (_jobSub != null ? "\n" + _jobSub : "");
    }

    static string Elapsed(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}
