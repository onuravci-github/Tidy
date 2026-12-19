using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace Tidy.Care;

/// <summary>
/// "Broken shortcuts" tool: lists .lnk files whose target was deleted, grouped by location, and
/// moves the selected ones (after re-verifying them) to the Recycle Bin. Shortcuts pointing to a drive
/// that isn't connected sit in a separate information group and can't be selected.
/// </summary>
public sealed class ShortcutsView : UserControl
{
    readonly ICareHost _host;

    // top bar
    readonly Button _scanBtn, _selectBtn;
    readonly TextBlock _scanBtnText;
    readonly StackPanel _busy;
    readonly ProgressBar _bar;
    readonly TextBlock _busyText;
    readonly Button _cancelBtn;
    readonly Border _adminNote;
    readonly TextBlock _adminText;

    // content
    readonly ListBox _list;
    readonly StackPanel _empty;
    readonly TextBlock _emptyGlyph, _emptyTitle, _emptyText;
    readonly Border _emptyIcon;

    // bottom bar
    readonly TextBlock _footer;
    readonly Button _removeBtn;

    ShortcutScan _scan;
    CancellationTokenSource _cts;
    bool _scannedOnce, _syncing, _removing;
    readonly List<Row> _rows = new();
    readonly List<(CheckBox box, List<Row> rows)> _groups = new();

    sealed class Row
    {
        public ShortcutItem Item;
        public CheckBox Check;
    }

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style S(string k) => (Style)Application.Current.FindResource(k);
    static FontFamily Icons => (FontFamily)Application.Current.FindResource("Icons");

    public ShortcutsView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 0: header ----
        var head = new StackPanel { Margin = new Thickness(2, 4, 0, 0) };
        head.Children.Add(new TextBlock { Text = Loc.T("short.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = Loc.T("short.intro"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left,
        });
        root.Children.Add(head);

        // ---- 1: action bar ----
        var bar = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        _scanBtnText = new TextBlock { Text = Loc.T("short.scan"), VerticalAlignment = VerticalAlignment.Center };
        _scanBtn = new Button { Style = S("AccentButton"), Height = 34, Padding = new Thickness(16, 0, 18, 0), Content = IconText("\uE72C", _scanBtnText), ToolTip = Loc.T("short.scan.tip") };
        _scanBtn.Click += async (s, e) => await RunScan();
        left.Children.Add(_scanBtn);
        _selectBtn = new Button { Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0), Content = Loc.T("short.selectall"), Visibility = Visibility.Collapsed };
        _selectBtn.Click += (s, e) => ToggleAll();
        left.Children.Add(_selectBtn);
        bar.Children.Add(left);

        _busy = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _busyText = new TextBlock { Text = Loc.T("short.busy.scanning"), Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        _bar = new ProgressBar { Width = 200, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        _cancelBtn = new Button { Style = S("GhostButton"), Content = Loc.T("short.cancel"), Height = 30, Margin = new Thickness(8, 0, 0, 0) };
        _cancelBtn.Click += (s, e) => _cts?.Cancel();
        _busy.Children.Add(_busyText);
        _busy.Children.Add(_bar);
        _busy.Children.Add(_cancelBtn);
        Grid.SetColumn(_busy, 1);
        bar.Children.Add(_busy);

        // admin note: shared (all users) shortcuts can't be removed without administrator rights
        var adminRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        adminRow.Children.Add(new TextBlock { Text = "\uE7BA", FontFamily = Icons, FontSize = 13, Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        _adminText = new TextBlock { Text = Loc.T("short.admin"), Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center };
        adminRow.Children.Add(_adminText);
        var adminBtn = new Button { Content = Loc.T("short.admin.button"), Height = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(12, 0, 0, 0) };
        adminBtn.Click += (s, e) => _host.RequestAdmin(AdminReason());
        adminRow.Children.Add(adminBtn);
        _adminNote = new Border { Child = adminRow, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_adminNote, 2);
        bar.Children.Add(_adminNote);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // ---- 2: list ----
        var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(6) };
        var cardGrid = new Grid();
        _list = new ListBox { Style = S("PlainList"), Visibility = Visibility.Collapsed };
        cardGrid.Children.Add(_list);
        _empty = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 460 };
        _emptyGlyph = new TextBlock { FontFamily = Icons, FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _emptyIcon = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(28), Background = B("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Center, Child = _emptyGlyph };
        _emptyTitle = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        _emptyText = new TextBlock { Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0), LineHeight = 19 };
        _empty.Children.Add(_emptyIcon);
        _empty.Children.Add(_emptyTitle);
        _empty.Children.Add(_emptyText);
        cardGrid.Children.Add(_empty);
        card.Child = cardGrid;
        Grid.SetRow(card, 2);
        root.Children.Add(card);

        // ---- 3: bottom bar ----
        var foot = new Grid { Margin = new Thickness(2, 12, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _footer = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        foot.Children.Add(_footer);
        _removeBtn = new Button { Style = S("AccentButton"), Height = 34, Padding = new Thickness(16, 0, 18, 0), Content = IconText("\uE74D", new TextBlock { Text = Loc.T("short.remove"), VerticalAlignment = VerticalAlignment.Center }), IsEnabled = false };
        _removeBtn.Click += async (s, e) => await RemoveSelected();
        Grid.SetColumn(_removeBtn, 1);
        foot.Children.Add(_removeBtn);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;
        ShowEmpty("\uE71B", B("AccentHover"), Loc.T("short.empty.notscanned"), Loc.T("short.empty.notscanned.text"));
        UpdateFooter();
        // scan automatically on first open (takes a few seconds, read-only)
        Loaded += async (s, e) => { if (!_scannedOnce) { _scannedOnce = true; await RunScan(); } };
    }

    static StackPanel IconText(string glyph, TextBlock text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 9, 0) });
        sp.Children.Add(text);
        return sp;
    }

    // -----------------------------------------------------------------
    // Scanning
    // -----------------------------------------------------------------

    async Task RunScan()
    {
        if (_cts != null || _removing) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _scanBtn.IsEnabled = false;
        _removeBtn.IsEnabled = false;
        _selectBtn.Visibility = Visibility.Collapsed;
        _busy.Visibility = Visibility.Visible;
        _bar.Visibility = Visibility.Visible;
        _cancelBtn.Visibility = Visibility.Visible;
        _adminNote.Visibility = Visibility.Collapsed;
        _bar.Value = 0;
        _busyText.Text = Loc.T("short.busy.searching");
        if (_scan == null) ShowEmpty("\uE721", B("AccentHover"), Loc.T("short.empty.scanning"), Loc.T("short.empty.scanning.text"));
        _host.SetStatus(Loc.T("short.status.searching"));

        int lastPct = -1;
        void Progress(int done, int total)
        {
            int pct = total == 0 ? 100 : done * 100 / total;
            if (pct == lastPct) return;
            lastPct = pct;
            Dispatcher.BeginInvoke(() =>
            {
                _bar.Value = total == 0 ? 1 : (double)done / total;
                _busyText.Text = Loc.P("short.busy.progress", total, Fmt.Count(done), Fmt.Count(total));
            });
        }

        ShortcutScan scan = null;
        string error = null;
        try
        {
            var locs = ShortcutsEngine.DefaultLocations();
            scan = await Task.Run(() => ShortcutsEngine.Scan(locs, null, ct, Progress));
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _busy.Visibility = Visibility.Collapsed;
            _scanBtn.IsEnabled = true;
            _scanBtnText.Text = Loc.T("short.rescan");
        }

        if (error != null)
        {
            if (_scan == null) ShowEmpty("\uE783", B("Danger"), Loc.T("short.failed"), error);
            _host.SetStatus(Loc.F("short.status.failed", error));
            UpdateFooter();
            return;
        }
        if (scan.Cancelled)
        {
            if (_scan == null) ShowEmpty("\uE71B", B("AccentHover"), Loc.T("short.stopped"), Loc.T("short.stopped.text"));
            _host.SetStatus(Loc.T("short.status.cancelled"));
            UpdateFooter();
            return;
        }
        _scan = scan;
        Render();
        _host.SetStatus(scan.Broken.Count == 0 ? Loc.P("short.status.clean", scan.Total, Fmt.Count(scan.Total)) : Loc.P("short.status.found", scan.Broken.Count, Fmt.Count(scan.Broken.Count)));
    }

    // -----------------------------------------------------------------
    // List
    // -----------------------------------------------------------------

    void ShowEmpty(string glyph, Brush glyphBrush, string title, string text)
    {
        _list.Visibility = Visibility.Collapsed;
        _empty.Visibility = Visibility.Visible;
        _emptyGlyph.Text = glyph;
        _emptyGlyph.Foreground = glyphBrush;
        _emptyTitle.Text = title;
        _emptyText.Text = text;
        _emptyText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void Render()
    {
        _list.Items.Clear();
        _rows.Clear();
        _groups.Clear();
        var scan = _scan;
        if (scan == null) return;

        if (scan.Broken.Count == 0 && scan.DriveMissing.Count == 0)
        {
            ShowEmpty("\uE73E", B("Music"), Loc.T("short.none"),
                scan.Total == 0 ? Loc.T("short.none.nothing") : Loc.P("short.none.allgood", scan.Total, Fmt.Count(scan.Total)));
            UpdateFooter();
            return;
        }
        _empty.Visibility = Visibility.Collapsed;
        _list.Visibility = Visibility.Visible;

        if (scan.Broken.Count == 0)
        {
            int fine = scan.Total - scan.DriveMissing.Count;
            _list.Items.Add(Static(Banner("\uE73E", B("Music"), Loc.T("short.none"),
                (fine > 0 ? Loc.P("short.none.fine", fine, Fmt.Count(fine)) + " " : "") + Loc.T("short.none.drivesonly")), first: true));
        }

        bool first = scan.Broken.Count > 0;
        foreach (var grp in scan.Broken.GroupBy(i => i.Location))
        {
            var rows = new List<Row>();
            var gbox = MakeCheck();
            gbox.IsThreeState = false;
            _list.Items.Add(Static(GroupHeader(grp.Key.Glyph, grp.Key.Title, Loc.F("short.group.broken", Fmt.Count(grp.Count())), gbox, null), first));
            first = false;
            foreach (var it in grp)
            {
                var row = new Row { Item = it };
                _list.Items.Add(ItemRow(row));
                rows.Add(row);
                _rows.Add(row);
            }
            var gr = (gbox, rows);
            _groups.Add(gr);
            gbox.Click += (s, e) =>
            {
                bool on = gbox.IsChecked == true;
                _syncing = true;
                foreach (var r in rows) r.Check.IsChecked = on;
                _syncing = false;
                SyncGroups();
                UpdateFooter();
            };
        }

        if (scan.DriveMissing.Count > 0)
        {
            _list.Items.Add(Static(GroupHeader("\uE88E", Loc.T("short.group.nodrive"), Loc.P("short.group.count", scan.DriveMissing.Count, Fmt.Count(scan.DriveMissing.Count)),
                null, Loc.T("short.group.nodrive.note")), first));
            foreach (var it in scan.DriveMissing) _list.Items.Add(InfoRow(it));
        }

        SyncGroups();
        UpdateFooter();
    }

    /// <summary>A list item that can't be selected and doesn't change color on hover (headers).</summary>
    static ListBoxItem Static(FrameworkElement content, bool first)
    {
        var item = new ListBoxItem { Content = content, Focusable = false, Margin = new Thickness(0, first ? 0 : 10, 0, 0) };
        item.Style = StaticItemStyle;
        return item;
    }

    static Style _staticItemStyle, _rowItemStyle, _checkStyle;

    static Style StaticItemStyle => _staticItemStyle ??= (Style)XamlReader.Parse(
        @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='ListBoxItem'>
            <Setter Property='FocusVisualStyle' Value='{x:Null}' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'/>
            <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
            <Setter Property='Template'><Setter.Value>
              <ControlTemplate TargetType='ListBoxItem'><ContentPresenter/></ControlTemplate>
            </Setter.Value></Setter>
          </Style>");

    /// <summary>Shortcut row: light highlight on hover, no selection color (selection is done with the check box).</summary>
    static Style RowItemStyle => _rowItemStyle ??= (Style)XamlReader.Parse(
        @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ListBoxItem'>
            <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
            <Setter Property='Focusable' Value='False'/>
            <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
            <Setter Property='Cursor' Value='Hand'/>
            <Setter Property='Template'><Setter.Value>
              <ControlTemplate TargetType='ListBoxItem'>
                <Border x:Name='b' Background='Transparent' CornerRadius='8' SnapsToDevicePixels='True'><ContentPresenter/></Border>
                <ControlTemplate.Triggers>
                  <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#1E2129'/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value></Setter>
          </Style>");

    /// <summary>Square check box (the app's default CheckBox is a toggle switch; a box is clearer in a list).</summary>
    static Style CheckStyle => _checkStyle ??= (Style)XamlReader.Parse(
        @"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='CheckBox'>
            <Setter Property='Cursor' Value='Hand'/>
            <Setter Property='Focusable' Value='False'/>
            <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
            <Setter Property='Template'><Setter.Value>
              <ControlTemplate TargetType='CheckBox'>
                <Grid Background='Transparent' Width='28' Height='28'>
                  <Border x:Name='box' Width='18' Height='18' CornerRadius='5' BorderThickness='1.5' BorderBrush='#4A505D' Background='Transparent'>
                    <Grid>
                      <TextBlock x:Name='tick' Text='&#xE73E;' FontFamily='Segoe MDL2 Assets' FontSize='11' Foreground='White' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed'/>
                      <Border x:Name='dash' Width='8' Height='2' CornerRadius='1' Background='White' Visibility='Collapsed'/>
                    </Grid>
                  </Border>
                </Grid>
                <ControlTemplate.Triggers>
                  <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource AccentHover}'/></Trigger>
                  <Trigger Property='IsChecked' Value='True'>
                    <Setter TargetName='box' Property='Background' Value='{DynamicResource Accent}'/>
                    <Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource Accent}'/>
                    <Setter TargetName='tick' Property='Visibility' Value='Visible'/>
                  </Trigger>
                  <Trigger Property='IsChecked' Value='{x:Null}'>
                    <Setter TargetName='box' Property='Background' Value='{DynamicResource Accent}'/>
                    <Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource Accent}'/>
                    <Setter TargetName='dash' Property='Visibility' Value='Visible'/>
                  </Trigger>
                  <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.35'/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value></Setter>
          </Style>");

    static CheckBox MakeCheck() => new() { Style = CheckStyle, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };

    FrameworkElement GroupHeader(string glyph, string title, string count, CheckBox box, string note)
    {
        var g = new Grid { Margin = new Thickness(10, 6, 12, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (box != null) { box.ToolTip = Loc.T("short.group.check.tip"); g.Children.Add(box); }
        else g.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, Foreground = B("Io"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        if (box != null) line.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) });
        line.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new TextBlock { Text = "  ·  " + count, FontSize = 12, Foreground = B("TextFaint"), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(line);
        if (note != null) sp.Children.Add(new TextBlock { Text = note, FontSize = 12, Foreground = B("TextFaint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(sp, 1);
        g.Children.Add(sp);
        var wrap = new StackPanel();
        wrap.Children.Add(g);
        wrap.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(10, 4, 10, 2) });
        return wrap;
    }

    FrameworkElement Banner(string glyph, Brush brush, string title, string text)
    {
        var g = new Grid { Margin = new Thickness(10, 8, 12, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = B("Bg2"), HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 15, Foreground = brush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(sp, 1);
        g.Children.Add(sp);
        return g;
    }

    /// <summary>Icon box: a placeholder glyph first, then the shortcut's icon once the shell provides it.</summary>
    static Border IconBox(string lnkPath, string glyph)
    {
        var glyphText = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 14, Foreground = B("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var box = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = B("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = glyphText };
        try
        {
            Thumbs.Request(lnkPath, 32, 32, false, pic =>
            {
                if (pic?.Image == null) return;
                box.Background = B("Bg2");
                box.Child = new Image { Source = pic.Image, Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(box.Child, BitmapScalingMode.HighQuality);
            });
        }
        catch { }
        return box;
    }

    ListBoxItem ItemRow(Row row)
    {
        var it = row.Item;
        var g = new Grid { Height = 54, Margin = new Thickness(10, 0, 8, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });                  // check box
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });                  // icon
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // name + target
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                     // location / admin
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                     // show in folder

        row.Check = MakeCheck();
        row.Check.IsChecked = it.CanDelete || _host.IsAdmin;
        row.Check.Checked += (s, e) => OnRowCheck();
        row.Check.Unchecked += (s, e) => OnRowCheck();
        g.Children.Add(row.Check);

        var icon = IconBox(it.LnkPath, "\uE71B");
        Grid.SetColumn(icon, 1);
        g.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = it.Name, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis });
        var tl = new TextBlock { FontSize = 11.5, Foreground = B("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        tl.Inlines.Add(new System.Windows.Documents.Run(Loc.T("short.row.missing") + "  ") { Foreground = B("TextDim") });
        tl.Inlines.Add(new System.Windows.Documents.Run(it.Target));
        text.Children.Add(tl);
        text.ToolTip = Loc.F("short.row.tip", it.Name, it.LnkPath, it.Target) + "\n" + it.Reason;
        Grid.SetColumn(text, 2);
        g.Children.Add(text);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!it.CanDelete && !_host.IsAdmin)
            right.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xB5, 0x47)), CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = Loc.T("short.admin"), FontSize = 11.5, Foreground = B("Io") },
                ToolTip = Loc.T("short.row.admin.tip"),
            });
        var where = it.SubFolder; // the group header already names the location; only the subfolder here
        right.Children.Add(new TextBlock { Text = where, Foreground = B("TextDim"), FontSize = 12, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = it.Where });
        Grid.SetColumn(right, 3);
        g.Children.Add(right);

        var show = new Button { Style = S("IconButton"), Content = "\uEC50", Width = 32, Height = 32, Margin = new Thickness(10, 0, 0, 0), Foreground = B("TextDim"), ToolTip = Loc.T("short.row.show.tip") };
        show.Click += (s, e) => FileOps.ShowInExplorer(it.LnkPath);
        Grid.SetColumn(show, 4);
        g.Children.Add(show);

        var item = new ListBoxItem { Content = g, Style = RowItemStyle };
        // clicking anywhere on the row toggles the check box (buttons and the check box handle their own clicks)
        item.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (IsInside<ButtonBase>(e.OriginalSource as DependencyObject, item)) return;
            row.Check.IsChecked = row.Check.IsChecked != true;
            e.Handled = true;
        };
        return item;
    }

    ListBoxItem InfoRow(ShortcutItem it)
    {
        var g = new Grid { Height = 50, Margin = new Thickness(10, 0, 8, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = IconBox(it.LnkPath, "\uE88E");
        icon.Opacity = 0.8;
        Grid.SetColumn(icon, 1);
        g.Children.Add(icon);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = it.Name, FontSize = 13.5, Foreground = B("TextDim"), TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = it.Target, FontSize = 11.5, Foreground = B("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        text.ToolTip = Loc.F("short.row.tip", it.Name, it.LnkPath, it.Target);
        Grid.SetColumn(text, 2);
        g.Children.Add(text);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(new TextBlock { Text = it.Reason, Foreground = B("TextFaint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) });
        right.Children.Add(new TextBlock { Text = it.Where, Foreground = B("TextDim"), FontSize = 12, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(right, 3);
        g.Children.Add(right);
        var show = new Button { Style = S("IconButton"), Content = "\uEC50", Width = 32, Height = 32, Margin = new Thickness(10, 0, 0, 0), Foreground = B("TextDim"), ToolTip = Loc.T("short.row.show.tip") };
        show.Click += (s, e) => FileOps.ShowInExplorer(it.LnkPath);
        Grid.SetColumn(show, 4);
        g.Children.Add(show);
        return new ListBoxItem { Content = g, Style = StaticItemStyle, Focusable = false };
    }

    static bool IsInside<T>(DependencyObject d, DependencyObject stop) where T : DependencyObject
    {
        while (d != null && d != stop)
        {
            if (d is T) return true;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    void OnRowCheck()
    {
        if (_syncing) return;
        SyncGroups();
        UpdateFooter();
    }

    /// <summary>Updates the group check boxes from the rows (all / none / some).</summary>
    void SyncGroups()
    {
        _syncing = true;
        foreach (var (box, rows) in _groups)
        {
            int on = rows.Count(r => r.Check.IsChecked == true);
            box.IsChecked = on == 0 ? false : on == rows.Count ? true : null;
        }
        _syncing = false;
    }

    void ToggleAll()
    {
        bool anyOff = _rows.Any(r => r.Check.IsChecked != true);
        _syncing = true;
        foreach (var r in _rows) r.Check.IsChecked = anyOff;
        _syncing = false;
        SyncGroups();
        UpdateFooter();
    }

    void UpdateFooter()
    {
        int broken = _rows.Count, sel = _rows.Count(r => r.Check.IsChecked == true);
        if (_scan == null) _footer.Text = "";
        else
        {
            var parts = new List<string>();
            parts.Add(broken == 0 ? Loc.T("short.none") : Loc.P("short.foot.broken", broken, Fmt.Count(broken)));
            if (broken > 0) parts.Add(Loc.F("short.foot.selected", Fmt.Count(sel)));
            if (_scan.DriveMissing.Count > 0) parts.Add(Loc.P("short.foot.nodrive", _scan.DriveMissing.Count, Fmt.Count(_scan.DriveMissing.Count)));
            parts.Add(Loc.P("short.foot.total", _scan.Total, Fmt.Count(_scan.Total)));
            if (_scan.DeniedFolders.Count > 0) parts.Add(Loc.P("short.foot.denied", _scan.DeniedFolders.Count, Fmt.Count(_scan.DeniedFolders.Count)));
            _footer.Text = string.Join("  ·  ", parts);
        }
        bool idle = _cts == null && !_removing;
        _removeBtn.IsEnabled = sel > 0 && idle;
        _selectBtn.Visibility = broken > 1 && idle ? Visibility.Visible : Visibility.Collapsed;
        _selectBtn.Content = _rows.Any(r => r.Check.IsChecked != true) ? Loc.T("short.selectall") : Loc.T("short.selectnone");

        int needAdmin = _host.IsAdmin ? 0 : _rows.Count(r => !r.Item.CanDelete);
        bool denied = !_host.IsAdmin && (_scan?.DeniedFolders.Count ?? 0) > 0;
        _adminNote.Visibility = (needAdmin > 0 || denied) && idle ? Visibility.Visible : Visibility.Collapsed;
        _adminText.Text = needAdmin > 0 ? Loc.P("short.admin.count", needAdmin, Fmt.Count(needAdmin)) : Loc.T("short.admin.folders");
    }

    string AdminReason()
    {
        int n = _rows.Count(r => !r.Item.CanDelete);
        return n > 0
            ? Loc.P("short.admin.reason", n, Fmt.Count(n))
            : Loc.T("short.admin.reason.folders");
    }

    // -----------------------------------------------------------------
    // Removal
    // -----------------------------------------------------------------

    async Task RemoveSelected()
    {
        if (_removing || _cts != null) return;
        var sel = _rows.Where(r => r.Check.IsChecked == true).Select(r => r.Item).ToList();
        if (sel.Count == 0) return;
        var needAdmin = _host.IsAdmin ? new List<ShortcutItem>() : sel.Where(i => !i.CanDelete).ToList();
        var doable = sel.Except(needAdmin).ToList();
        if (doable.Count == 0)
        {
            _host.RequestAdmin(Loc.P("short.admin.reason.selected", needAdmin.Count, Fmt.Count(needAdmin.Count)));
            return;
        }

        var detail = string.Join("\n", doable.Select(i => $"{i.Name}\n   {i.LnkPath}\n   " + Loc.F("short.confirm.target", i.Target)));
        var msg = (doable.Count == 1 ? Loc.F("short.confirm.single", doable[0].Name) : Loc.F("short.confirm.many", Fmt.Count(doable.Count)))
                  + " " + Loc.T("short.confirm.text");
        if (needAdmin.Count > 0) msg += "\n\n" + Loc.P("short.confirm.skipadmin", needAdmin.Count, Fmt.Count(needAdmin.Count));
        if (doable.Any(i => i.LnkPath.Contains(@"\User Pinned\TaskBar\", StringComparison.OrdinalIgnoreCase)))
            msg += "\n\n" + Loc.T("short.confirm.taskbar");
        if (!Dialog.Ask(_host.Owner, Loc.T("short.confirm.title"), msg, Loc.T("short.confirm.button"), false, detail)) return;

        // the final check (re-reading the shortcut, asking Windows) can take a few seconds: do it without freezing the UI;
        // moving to the Recycle Bin needs a Windows window, so it runs on the UI thread
        _removing = true;
        _scanBtn.IsEnabled = false;
        _busy.Visibility = Visibility.Visible;
        _bar.Visibility = Visibility.Collapsed;
        _cancelBtn.Visibility = Visibility.Collapsed;
        _busyText.Text = Loc.T("short.busy.removing");
        UpdateFooter();
        ShortcutRemoveResult res;
        var owner = _host.Owner;
        try
        {
            res = await Task.Run(() => ShortcutsEngine.Remove(doable,
                paths => Dispatcher.Invoke(() => SafeDelete.Recycle(owner, paths, allowUserArea: true))));
        }
        catch (Exception ex)
        {
            Dialog.Info(_host.Owner, Loc.T("short.error.title"), ex.Message);
            return;
        }
        finally
        {
            _removing = false;
            _busy.Visibility = Visibility.Collapsed;
            _bar.Visibility = Visibility.Visible;
            _cancelBtn.Visibility = Visibility.Visible;
            _scanBtn.IsEnabled = true;
            UpdateFooter();
        }

        if (res.Removed.Count > 0)
        {
            _host.NotifyChanged(res.Removed.Select(i => i.LnkPath));
            var removed = new HashSet<string>(res.Removed.Select(i => i.LnkPath), StringComparer.OrdinalIgnoreCase);
            _scan.Broken.RemoveAll(i => removed.Contains(i.LnkPath));
            _scan.Total -= res.Removed.Count;
        }
        // also remove the ones that are no longer broken from the list
        foreach (var item in res.NoLongerBroken)
            _scan.Broken.RemoveAll(i => i.LnkPath.Equals(item.LnkPath, StringComparison.OrdinalIgnoreCase));
        Render();

        _host.SetStatus(res.Removed.Count switch
        {
            0 => Loc.T("short.result.none"),
            1 => Loc.F("short.result.single", res.Removed[0].Name),
            _ => Loc.F("short.result.many", Fmt.Count(res.Removed.Count)),
        });

        if (res.Skipped.Count > 0)
            Dialog.Info(_host.Owner, Loc.T("short.skipped.title"),
                Loc.P("short.skipped.text", res.Skipped.Count, Fmt.Count(res.Skipped.Count)) + "\n\n" +
                string.Join("\n", res.Skipped.Take(12).Select(s => $"• {s.item.Name}: {s.reason}")) +
                (res.Skipped.Count > 12 ? "\n" + Loc.F("short.skipped.more", Fmt.Count(res.Skipped.Count - 12)) : ""));

        int adminLeft = needAdmin.Count + res.NeedAdmin.Count;
        if (adminLeft > 0 && !_host.IsAdmin)
            _host.RequestAdmin(Loc.P("short.admin.reason", adminLeft, Fmt.Count(adminLeft)));
    }
}
