using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Tidy;

/// <summary>
/// Launch page: three large round choices (Disk analysis · Search · Care). Meanwhile the drives are scanned
/// in the background; the ring of the disk circle fills up as the scan progresses. The top bar shows the section name and "← Home".
/// Also the on/off setting for the coloured map in disk analysis.
/// </summary>
public partial class MainWindow
{
    readonly DispatcherTimer _launchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    Path _diskArc;
    Ellipse _diskFull;
    TextBlock _diskState, _searchState, _careState, _launchSub;

    static Brush Res(string k) => (Brush)Application.Current.FindResource(k);

    void SetupLaunch()
    {
        AppIndex.Refresh(TimeSpan.Zero, () => { if (SearchBox.Text.Length > 0) RunSearch(); _quick?.Refresh(); }); // Start menu apps (in the background, read-only)
        BuildLaunch();
        BtnLogo.Click += (s, e) => ShowLaunch();
        BtnBackHome.Click += (s, e) => ShowLaunch();
        _launchTimer.Tick += (s, e) => UpdateLaunch();

        // Ctrl+1/2/3: quick switch between sections
        PreviewKeyDown += (s, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || HelpOverlay.Visibility == Visibility.Visible) return;
            if (e.Key == Key.D1 || e.Key == Key.NumPad1) { OpenDiskSection(); e.Handled = true; }
            else if (e.Key == Key.D2 || e.Key == Key.NumPad2) { ShowSearchMode(true); e.Handled = true; }
            else if (e.Key == Key.D3 || e.Key == Key.NumPad3) { ShowCareMode(null); e.Handled = true; }
        };

        // coloured map: off by default, turned on on request
        ChkShowMap.IsChecked = _settings.ShowMap;
        ApplyMapVisible(_settings.ShowMap);
        ChkShowMap.Click += (s, e) =>
        {
            _settings.ShowMap = ChkShowMap.IsChecked == true;
            if (!TestRun) _settings.Save();
            ApplyMapVisible(_settings.ShowMap);
        };
    }

    double _mapRowStar = 0.75;

    void ApplyMapVisible(bool on)
    {
        if (on)
        {
            MapRow.MinHeight = 120;
            MapRow.Height = new GridLength(_mapRowStar, GridUnitType.Star);
            MapSplitter.Visibility = Visibility.Visible;
            MapPanel.Visibility = Visibility.Visible;
            Map.Enabled = true;
            ChkShowMapText.Text = Loc.T("launch.map.hide");
        }
        else
        {
            if (MapRow.Height.IsStar && MapRow.Height.Value > 0) _mapRowStar = MapRow.Height.Value;
            MapRow.MinHeight = 0;
            MapRow.Height = new GridLength(0);
            MapSplitter.Visibility = Visibility.Collapsed;
            MapPanel.Visibility = Visibility.Collapsed;
            Map.Enabled = false;
            ChkShowMapText.Text = Loc.T("launch.map.show");
        }
    }

    /// <summary>Sets the section name in the top bar (null: launch page).</summary>
    void SetSection(string key)
    {
        if (key == null)
        {
            NavBox.Visibility = Visibility.Collapsed;
            return;
        }
        LaunchView.Visibility = Visibility.Collapsed;
        _launchTimer.Stop();
        NavBox.Visibility = Visibility.Visible;
        (SectionIcon.Text, SectionName.Text) = key switch
        {
            "search" => ("\uE721", Loc.T("launch.section.search")),
            "care" => ("\uE90F", Loc.T("launch.section.care")),
            _ => ("\uEDA2", Loc.T("launch.section.disk")),
        };
    }

    /// <summary>Shows the launch page.</summary>
    void ShowLaunch()
    {
        HomeView.Visibility = Visibility.Collapsed;
        MapView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Collapsed;
        CareHostBox.Visibility = Visibility.Collapsed;
        LaunchView.Visibility = Visibility.Visible;
        // the tabs are invisible but kept for internal state: none should be selected so the next selection fires an event
        TabMap.IsChecked = false; TabSearch.IsChecked = false; TabCare.IsChecked = false;
        SetSection(null);
        Status.Text = Loc.T("launch.status.scanning");
        UpdateLaunch();
        _launchTimer.Start();
    }

    /// <summary>Disk analysis: if only one drive was scanned, open it directly, otherwise open the drive list.</summary>
    void OpenDiskSection()
    {
        _onHome = true;
        ShowHome();
    }

    void BuildLaunch()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 0, 24, 24) };
        center.Children.Add(new TextBlock { Text = Loc.T("launch.title"), FontSize = 26, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        _launchSub = new TextBlock { Text = "", Foreground = Res("TextDim"), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 44), TextAlignment = TextAlignment.Center };
        center.Children.Add(_launchSub);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(Circle("\uEDA2", Loc.T("launch.disk.title"), Loc.T("launch.disk.desc"), OpenDiskSection, out _diskState, withProgress: true));
        row.Children.Add(Circle("\uE721", Loc.T("launch.search.title"), Loc.T("launch.search.desc"), () => ShowSearchMode(true), out _searchState, withProgress: false));
        row.Children.Add(Circle("\uE90F", Loc.T("launch.care.title"), Loc.T("launch.care.desc"), () => ShowCareMode(null), out _careState, withProgress: false));
        center.Children.Add(row);
        root.Children.Add(center);

        var foot = new TextBlock
        {
            Text = Loc.T("launch.foot"),
            Foreground = Res("TextFaint"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 20),
        };
        Grid.SetRow(foot, 1);
        root.Children.Add(foot);
        LaunchView.Children.Add(root);
    }

    /// <summary>Large round choice: ring + icon + name; below it a description and a status line.</summary>
    FrameworkElement Circle(string glyph, string title, string desc, Action click, out TextBlock state, bool withProgress)
    {
        const double D = 196, Ring = 5;
        var outer = new StackPanel { Margin = new Thickness(26, 0, 26, 0), Width = 236 };

        var g = new Grid { Width = D, Height = D, Cursor = Cursors.Hand, Background = Brushes.Transparent, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1) };
        var track = new Ellipse { Stroke = Res("Bg3"), StrokeThickness = Ring };
        var face = new Ellipse { Fill = Res("Bg1"), Margin = new Thickness(Ring + 8) };
        g.Children.Add(track);
        g.Children.Add(face);
        if (withProgress)
        {
            _diskArc = new Path { Stroke = Res("Accent"), StrokeThickness = Ring, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            _diskFull = new Ellipse { Stroke = Res("Accent"), StrokeThickness = Ring, Visibility = Visibility.Collapsed };
            g.Children.Add(_diskArc);
            g.Children.Add(_diskFull);
        }
        else
        {
            g.Children.Add(new Ellipse { Stroke = Res("AccentSoft"), StrokeThickness = Ring });
        }
        var inner = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        inner.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 46, Foreground = Res("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center });
        inner.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) });
        g.Children.Add(inner);

        // on hover, grow slightly and lighten the face
        void Hover(bool on)
        {
            var st = (ScaleTransform)g.RenderTransform;
            var a = new DoubleAnimation(on ? 1.04 : 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = new QuadraticEase() };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            face.Fill = on ? Res("Bg2") : Res("Bg1");
            track.Stroke = on ? Res("Bg4") : Res("Bg3");
        }
        g.MouseEnter += (s, e) => Hover(true);
        g.MouseLeave += (s, e) => Hover(false);
        g.MouseLeftButtonUp += (s, e) => { Hover(false); click(); };

        outer.Children.Add(g);
        outer.Children.Add(new TextBlock { Text = desc, Foreground = Res("TextDim"), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) });
        state = new TextBlock { Foreground = Res("TextFaint"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MinHeight = 34 };
        outer.Children.Add(state);
        return outer;
    }

    /// <summary>Refreshes the states on the launch page (scan ring, index, hotkey).</summary>
    void UpdateLaunch()
    {
        if (LaunchView.Visibility != Visibility.Visible || _diskArc == null) return;
        var drives = _drives.Where(d => d.Indexed).ToList();
        long total = 0, done = 0;
        int ready = 0;
        foreach (var d in drives)
        {
            long used = Math.Max(1, d.Used);
            total += used;
            if (d.Node != null && d.Scanner == null) { done += used; ready++; }
            else if (d.Scanner != null) done += Math.Min(used, Interlocked.Read(ref d.Scanner.Bytes));
        }
        double f = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
        bool all = drives.Count > 0 && ready == drives.Count;
        SetArc(all ? 1 : f);
        _diskState.Text = all
            ? Loc.P("launch.disk.ready", drives.Count, drives.Count, Fmt.Size(drives.Sum(d => d.Used)))
            : Loc.F("launch.disk.scanning", f * 100, ready, drives.Count);
        _diskState.Foreground = all ? Res("Music") : Res("TextFaint");
        _launchSub.Text = all ? Loc.T("launch.sub.ready") : Loc.T("launch.sub.scanning");
        Status.Text = all ? Loc.T("launch.status.ready") : Loc.T("launch.status.scanning");

        string key = QuickKeyLabel();
        _searchState.Text = (_indexReady ? Loc.P("launch.search.ready", _index.Count, Fmt.Count(_index.Count)) : Loc.T("launch.search.preparing"))
            + (key != null ? "\n" + Loc.F("launch.search.hotkey", key) : "");
        _careState.Text = Loc.T("launch.care.state");
    }

    void SetArc(double f)
    {
        const double D = 196, Ring = 5;
        double r = (D - Ring) / 2, c = D / 2;
        if (f >= 0.999) { _diskArc.Visibility = Visibility.Collapsed; _diskFull.Visibility = Visibility.Visible; return; }
        _diskFull.Visibility = Visibility.Collapsed;
        _diskArc.Visibility = f <= 0.002 ? Visibility.Collapsed : Visibility.Visible;
        double a = f * 2 * Math.PI;
        var start = new Point(c, c - r);
        var end = new Point(c + r * Math.Sin(a), c - r * Math.Cos(a));
        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, f > 0.5, SweepDirection.Clockwise, true));
        _diskArc.Data = new PathGeometry(new[] { fig });
    }
}
