using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace Tidy.Care;

/// <summary>
/// "Duplicate files" tool: shows personal files with identical contents in groups. The user (or the "Suggested selection")
/// marks the extras; at least one file of every group stays; the selected files are re-checked and moved to the Recycle Bin.
/// </summary>
public sealed class DuplicatesView : UserControl
{
    readonly ICareHost _host;
    readonly DupOptions _opt = new();          // the filters on screen
    DupOptions _scanOpt;                       // settings of the last scan
    DupResult _result;
    List<DupGroup> _shown = new();
    CancellationTokenSource _cts;
    DupProgress _prog;
    bool _busy, _deleting;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly DispatcherTimer _readyTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // UI parts
    readonly Button _btnFind, _btnSuggest, _btnClear, _btnDelete, _btnCancelDelete;
    readonly RowList _list;
    readonly BulkCollection<object> _rows = new();
    readonly Grid _resultHead;
    readonly TextBlock _sumMain, _sumSub, _selText;
    readonly Button _adminNote;
    readonly Border _notice;
    readonly TextBlock _noticeText;
    readonly Grid _state;
    readonly Border _stateIcon;
    readonly TextBlock _stateGlyph, _stateTitle, _stateText, _stateFoot, _progText;
    readonly ProgressBar _progBar;
    readonly Button _btnCancel;
    readonly StackPanel _progPanel;
    readonly StackPanel _delProg;
    readonly ProgressBar _delBar;
    readonly TextBlock _delText;
    readonly List<ToggleButton> _kindChips = new();
    readonly List<RadioButton> _sizeChips = new();

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style S(string k) => (Style)Application.Current.FindResource(k);
    static FontFamily Icons => (FontFamily)Application.Current.FindResource("Icons");
    static readonly Brush DangerTint = Frozen(Color.FromArgb(0x16, 0xFF, 0x5C, 0x6C));
    static readonly Brush DangerSoft = Frozen(Color.FromArgb(0x2A, 0xFF, 0x5C, 0x6C));
    static readonly Brush OkSoft = Frozen(Color.FromArgb(0x26, 0x3D, 0xDC, 0x97));
    static readonly Brush IoSoft = Frozen(Color.FromArgb(0x22, 0xFF, 0xB5, 0x47));
    static readonly Brush Hover = Frozen(Color.FromRgb(0x1E, 0x21, 0x29));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public DuplicatesView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------- 0) header ----------
        var head = new StackPanel { Margin = new Thickness(2, 4, 0, 0) };
        head.Children.Add(new TextBlock { Text = Loc.T("dup.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = Loc.T("dup.intro"),
            Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), LineHeight = 19, MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left,
        });
        root.Children.Add(head);

        // ---------- 1) action bar ----------
        var bar = new WrapPanel { Margin = new Thickness(0, 12, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        _btnFind = new Button { Style = S("AccentButton"), Height = 34, Padding = new Thickness(16, 0, 18, 0), Content = IconText("\uE721", Loc.T("dup.find")), Margin = new Thickness(0, 0, 22, 0) };
        _btnFind.Click += (s, e) => Find();
        bar.Children.Add(_btnFind);

        bar.Children.Add(BarLabel(Loc.T("dup.minsize")));
        foreach (var (text, size) in new[] { ("100 KB", 100L * 1024), ("1 MB", 1L << 20), ("10 MB", 10L << 20), ("100 MB", 100L << 20) })
        {
            var rb = new RadioButton { Style = S("SmallChip"), Content = text, GroupName = "dupsize", IsChecked = size == _opt.MinSize, VerticalAlignment = VerticalAlignment.Center };
            var sz = size;
            rb.Checked += (s, e) => { _opt.MinSize = sz; OnFilterChanged(); };
            _sizeChips.Add(rb);
            bar.Children.Add(rb);
        }
        bar.Children.Add(new Border { Width = 1, Height = 22, Background = B("Line"), Margin = new Thickness(12, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center });
        bar.Children.Add(BarLabel(Loc.T("dup.kinds")));
        var pill = PillToggleStyle();
        foreach (var (kind, text) in new[] { (Kind.Image, Loc.T("dup.kinds.image")), (Kind.Video, Loc.T("dup.kinds.video")), (Kind.Audio, Loc.T("dup.kinds.audio")), (Kind.Document, Loc.T("dup.kinds.document")), (Kind.Archive, Loc.T("dup.kinds.archive")), (Kind.All, Loc.T("dup.kinds.other")) })
        {
            var tb = new ToggleButton
            {
                Style = pill, Tag = kind, VerticalAlignment = VerticalAlignment.Center,
                Content = IconText(Kinds.Glyph(kind), text, 12),
                IsChecked = kind == Kind.All ? _opt.IncludeOther : _opt.Kinds.Contains(kind),
                ToolTip = kind == Kind.All ? Loc.T("dup.kinds.other.tip") : null,
            };
            var k = kind;
            tb.Click += (s, e) =>
            {
                bool on = tb.IsChecked == true;
                if (k == Kind.All) _opt.IncludeOther = on;
                else if (on) _opt.Kinds.Add(k); else _opt.Kinds.Remove(k);
                OnFilterChanged();
            };
            _kindChips.Add(tb);
            bar.Children.Add(tb);
        }
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // ---------- 2) content card ----------
        var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10) };
        var cg = new Grid();
        cg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cg.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        card.Child = cg;

        // result summary + selection buttons
        _resultHead = new Grid { Height = 56, Margin = new Thickness(18, 0, 12, 0), Visibility = Visibility.Collapsed };
        _resultHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _resultHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sum = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var sumLine = new StackPanel { Orientation = Orientation.Horizontal };
        _sumMain = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _adminNote = new Button
        {
            Style = S("GhostButton"), Height = 24, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(10, 0, 0, 0), Foreground = B("Io"), Background = IoSoft,
            Content = IconText("\uE7EF", Loc.T("dup.admin"), 11.5), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = Loc.T("dup.admin.tip"),
        };
        _adminNote.Click += (s, e) => _host.RequestAdmin(Loc.T("dup.admin.reason"));
        sumLine.Children.Add(_sumMain); sumLine.Children.Add(_adminNote);
        sum.Children.Add(sumLine);
        _sumSub = new TextBlock { Foreground = B("TextDim"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        sum.Children.Add(_sumSub);
        _resultHead.Children.Add(sum);
        var selButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _btnSuggest = new Button
        {
            Content = IconText("\uE73A", Loc.T("dup.suggest")), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 0, 14, 0),
            ToolTip = Loc.T("dup.suggest.tip"),
        };
        _btnSuggest.Click += (s, e) => Suggest();
        _btnClear = new Button { Style = S("GhostButton"), Content = Loc.T("dup.clear"), Padding = new Thickness(10, 0, 10, 0) };
        _btnClear.Click += (s, e) => { if (_result != null) { DuplicatesEngine.ClearSelection(_shown); RefreshAllRows(); UpdateFooter(); } };
        selButtons.Children.Add(_btnSuggest); selButtons.Children.Add(_btnClear);
        Grid.SetColumn(selButtons, 1);
        _resultHead.Children.Add(selButtons);
        cg.Children.Add(_resultHead);

        // "settings changed" notice
        _noticeText = new TextBlock { Foreground = B("Text"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var noticeRow = new DockPanel();
        noticeRow.Children.Add(new TextBlock { Text = "\uE946", FontFamily = Icons, Foreground = B("AccentHover"), FontSize = 14, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        noticeRow.Children.Add(_noticeText);
        _notice = new Border { Background = B("AccentSoft"), CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12, 0, 12, 8), Child = noticeRow, Visibility = Visibility.Collapsed };
        Grid.SetRow(_notice, 1);
        cg.Children.Add(_notice);

        // list
        _list = new RowList(Build)
        {
            Style = S("PlainList"), ItemsSource = _rows, Padding = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed,
            ItemContainerStyle = ContainerStyle(),
        };
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        Grid.SetRow(_list, 2);
        cg.Children.Add(_list);

        // empty / progress / error state
        _state = new Grid();
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520, Margin = new Thickness(24) };
        _stateGlyph = new TextBlock { FontFamily = Icons, FontSize = 24, Foreground = B("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _stateIcon = new Border { Width = 60, Height = 60, CornerRadius = new CornerRadius(30), Background = B("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Center, Child = _stateGlyph };
        sp.Children.Add(_stateIcon);
        _stateTitle = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _stateText = new TextBlock { Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0), LineHeight = 19 };
        sp.Children.Add(_stateTitle); sp.Children.Add(_stateText);
        _progPanel = new StackPanel { Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed, Width = 380 };
        _progBar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6 };
        _progText = new TextBlock { Foreground = B("TextFaint"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        _btnCancel = new Button { Content = Loc.T("dup.cancel"), MinWidth = 96, Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        _btnCancel.Click += (s, e) => _cts?.Cancel();
        _progPanel.Children.Add(_progBar); _progPanel.Children.Add(_progText); _progPanel.Children.Add(_btnCancel);
        sp.Children.Add(_progPanel);
        _stateFoot = new TextBlock { Foreground = B("TextFaint"), FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 18, 0, 0), LineHeight = 18 };
        sp.Children.Add(_stateFoot);
        _state.Children.Add(sp);
        Grid.SetRow(_state, 0); Grid.SetRowSpan(_state, 3);
        cg.Children.Add(_state);

        Grid.SetRow(card, 2);
        root.Children.Add(card);

        // ---------- 3) footer row ----------
        var foot = new Grid { Margin = new Thickness(2, 12, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var footLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _selText = new TextBlock { Foreground = B("TextDim"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        footLeft.Children.Add(_selText);
        _delProg = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _delBar = new ProgressBar { Width = 160, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        _delText = new TextBlock { Foreground = B("TextDim"), Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        _btnCancelDelete = new Button { Content = Loc.T("dup.cancel"), MinWidth = 80, Height = 30 };
        _btnCancelDelete.Click += (s, e) => _cts?.Cancel();
        _delProg.Children.Add(_delBar); _delProg.Children.Add(_delText); _delProg.Children.Add(_btnCancelDelete);
        footLeft.Children.Add(_delProg);
        foot.Children.Add(footLeft);
        _btnDelete = new Button { Style = S("DangerButton"), Height = 34, Padding = new Thickness(16, 0, 18, 0), Content = IconText("\uE74D", Loc.T("dup.delete")), IsEnabled = false };
        _btnDelete.Click += (s, e) => DeleteSelected();
        Grid.SetColumn(_btnDelete, 1);
        foot.Children.Add(_btnDelete);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;

        _timer.Tick += (s, e) => UpdateProgress();
        _readyTimer.Tick += (s, e) => { if (_host.DriveRoots.Count > 0) { _readyTimer.Stop(); ShowIntro(); AutoTest(); } };
        Loaded += (s, e) => { if (_result == null && !_busy) ShowIntro(); };
        Unloaded += (s, e) => { if (!_autoTest) _readyTimer.Stop(); };
        ShowIntro();
        // screenshot test (--shot … --test=care=Duplicates;dupauto;dupsuggest): search automatically once ready
        var script = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--test="));
        if (script != null && Environment.GetCommandLineArgs().Any(a => a.StartsWith("--shot=")) && script.Contains("dupauto"))
        {
            _autoTest = true; _autoSuggest = script.Contains("dupsuggest");
            if (script.Contains("dup100k")) foreach (var rb in FindChips<RadioButton>(bar)) if ((string)rb.Content == "100 KB") rb.IsChecked = true;
            if (_host.DriveRoots.Count > 0) Dispatcher.BeginInvoke(AutoTest); else _readyTimer.Start();
        }
    }

    bool _autoTest, _autoSuggest;

    static IEnumerable<T> FindChips<T>(Panel p) => p.Children.OfType<T>();

    async void AutoTest()
    {
        if (!_autoTest || _busy || _result != null) return;
        Find();
        while (_busy) await Task.Delay(100);
        if (_autoSuggest) Suggest();
        var script = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--test=")) ?? "";
        if (script.Contains("dupend")) { await Task.Delay(300); FindScroll(_list)?.ScrollToEnd(); }
    }

    // =================================================================
    // Small building blocks
    // =================================================================

    static FrameworkElement IconText(string glyph, string text, double size = 12.5)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = size + 0.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    static TextBlock BarLabel(string text) => new() { Text = text, Foreground = B("TextFaint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };

    const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    /// <summary>Multi-select (ToggleButton) chip in the SmallChip look.</summary>
    static Style PillToggleStyle() => (Style)XamlReader.Parse($@"
<Style TargetType='ToggleButton' {Ns}>
  <Setter Property='Foreground' Value='{{DynamicResource TextDim}}'/>
  <Setter Property='Height' Value='30'/>
  <Setter Property='Padding' Value='11,0,12,0'/>
  <Setter Property='Margin' Value='0,0,6,0'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ToggleButton'>
        <Border x:Name='b' Background='{{DynamicResource Bg1}}' BorderBrush='{{DynamicResource Line}}' BorderThickness='1' CornerRadius='15' Padding='{{TemplateBinding Padding}}'>
          <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='b' Property='Background' Value='{{DynamicResource Bg3}}'/>
            <Setter Property='Foreground' Value='{{DynamicResource Text}}'/>
          </Trigger>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='b' Property='Background' Value='{{DynamicResource AccentSoft}}'/>
            <Setter TargetName='b' Property='BorderBrush' Value='{{DynamicResource Accent}}'/>
            <Setter Property='Foreground' Value='White'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

    /// <summary>Square check box (the app's implicit CheckBox is a toggle switch; a square box is clearer for selecting files).</summary>
    static readonly Lazy<Style> BoxStyle = new(() => (Style)XamlReader.Parse($@"
<Style TargetType='CheckBox' {Ns}>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='CheckBox'>
        <Border Background='Transparent' Padding='6'>
          <Border x:Name='box' Width='20' Height='20' CornerRadius='5' BorderThickness='1.5' BorderBrush='#5D6470' Background='Transparent'>
            <TextBlock x:Name='tick' Text='&#xE73E;' FontFamily='Segoe MDL2 Assets' FontSize='12' Foreground='White' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed'/>
          </Border>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'>
            <Setter TargetName='box' Property='BorderBrush' Value='#AEB4BF'/>
          </Trigger>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='box' Property='Background' Value='#FF5C6C'/>
            <Setter TargetName='box' Property='BorderBrush' Value='#FF5C6C'/>
            <Setter TargetName='tick' Property='Visibility' Value='Visible'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>"));

    /// <summary>Row container without selection highlight (rows manage their own background).</summary>
    static Style ContainerStyle() => (Style)XamlReader.Parse($@"
<Style TargetType='ListBoxItem' {Ns}>
  <Setter Property='FocusVisualStyle' Value='{{x:Null}}'/>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
  <Setter Property='Padding' Value='0'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ListBoxItem'>
        <ContentPresenter/>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

    /// <summary>Virtualized list that rebuilds rows whenever they become visible (only on-screen rows are created).</summary>
    sealed class RowList : ListBox
    {
        readonly Func<object, FrameworkElement> _build;
        public RowList(Func<object, FrameworkElement> build) { _build = build; }
        protected override bool IsItemItsOwnContainerOverride(object item) => false;
        protected override DependencyObject GetContainerForItemOverride() => new ListBoxItem();
        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            ((ListBoxItem)element).Content = _build(item);
        }
        protected override void ClearContainerForItemOverride(DependencyObject element, object item)
        {
            if (item is FileRow fr) fr.Refresh = null;
            if (item is MoreRow mr) mr.Refresh = null;
            ((ListBoxItem)element).Content = null;
            base.ClearContainerForItemOverride(element, item);
        }
    }

    sealed class GroupRow { public DupGroup G; public bool First; }
    sealed class FileRow { public DupFile F; public bool Last; public Action Refresh; }
    /// <summary>"Show N more files" row for the files hidden in a large group.</summary>
    sealed class MoreRow { public DupGroup G; public int Hidden; public Action Refresh; }

    const int CollapseOver = 6, CollapsedShow = 4;     // in a group with more than 6 files, the first 4 are shown
    readonly HashSet<DupGroup> _expanded = new();
    List<string> _drives = new();

    // =================================================================
    // States
    // =================================================================

    void ShowState(string glyph, string title, string text, string foot = null, bool progress = false, Brush iconFg = null, Brush iconBg = null)
    {
        _list.Visibility = Visibility.Collapsed;
        _resultHead.Visibility = Visibility.Collapsed;
        _notice.Visibility = Visibility.Collapsed;
        _state.Visibility = Visibility.Visible;
        _stateGlyph.Text = glyph;
        _stateGlyph.Foreground = iconFg ?? B("AccentHover");
        _stateIcon.Background = iconBg ?? B("AccentSoft");
        _stateTitle.Text = title;
        _stateText.Text = text;
        _stateText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        _stateFoot.Text = foot ?? "";
        _stateFoot.Visibility = string.IsNullOrEmpty(foot) ? Visibility.Collapsed : Visibility.Visible;
        _progPanel.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
    }

    static string NeverLooked => Loc.T("dup.neverlooked");

    void ShowIntro()
    {
        if (_busy || _result != null) return;
        bool ready = _host.DriveRoots.Count > 0;
        _btnFind.IsEnabled = ready;
        if (!ready)
        {
            ShowState("\uE895", Loc.T("dup.notready.title"), Loc.T("dup.notready.text"), NeverLooked);
            _readyTimer.Start();
        }
        else
            ShowState("\uE8C8", Loc.T("dup.ready.title"), Loc.T("dup.ready.text"), NeverLooked);
        UpdateFooter();
    }

    // =================================================================
    // Search
    // =================================================================

    async void Find()
    {
        if (_busy) return;
        var roots = _host.DriveRoots;
        if (roots.Count == 0) { ShowIntro(); return; }
        _busy = true;
        _cts = new CancellationTokenSource();
        _prog = new DupProgress();
        var opt = _opt.Clone();
        _drives = roots.Select(r => r.FullPath.TrimEnd('\\')).ToList();
        _expanded.Clear();
        SetBusyUi(true);
        ShowState("\uE721", Loc.T("dup.searching"), Loc.T("dup.stage.collect"), null, progress: true);
        _progBar.Value = 0; _progText.Text = "";
        _timer.Start();
        _host.SetStatus(Loc.T("dup.status.searching"));
        try
        {
            var res = await DuplicatesEngine.FindAsync(roots, opt, _prog, _cts.Token);
            _result = res;
            _scanOpt = opt;
            ApplyFilter();
            _host.SetStatus(res.Groups.Count == 0 ? Loc.T("dup.status.none") : Loc.P("dup.status.found", res.Groups.Count, Fmt.Count(res.Groups.Count), Fmt.Size(res.Wasted)));
        }
        catch (OperationCanceledException)
        {
            if (_result == null) ShowState("\uE71A", Loc.T("dup.stopped.title"), Loc.T("dup.stopped.text"), NeverLooked);
            else ApplyFilter();
            _host.SetStatus(Loc.T("dup.status.stopped"));
        }
        catch (Exception ex)
        {
            ShowState("\uE783", Loc.T("dup.failed.title"), Loc.F("dup.failed.text", ex.Message), null, false, B("Danger"), DangerSoft);
            _host.SetStatus(Loc.T("dup.status.failed"));
        }
        finally
        {
            _timer.Stop();
            _busy = false;
            SetBusyUi(false);
        }
    }

    void SetBusyUi(bool busy)
    {
        _btnFind.IsEnabled = !busy;
        _btnSuggest.IsEnabled = !busy;
        _btnClear.IsEnabled = !busy;
        _list.IsEnabled = !busy;
        foreach (var c in _kindChips) c.IsEnabled = !busy;
        foreach (var c in _sizeChips) c.IsEnabled = !busy;
        UpdateFooter();
    }

    void UpdateProgress()
    {
        var p = _prog;
        if (p == null) return;
        long fd = Interlocked.Read(ref p.FilesDone), ft = Interlocked.Read(ref p.FilesTotal);
        long bd = Interlocked.Read(ref p.BytesDone), bt = Interlocked.Read(ref p.BytesTotal);
        if (_deleting)
        {
            _delBar.Value = p.Fraction;
            _delText.Text = Loc.F("dup.verify.progress", Fmt.Size(bd), Fmt.Size(bt));
            return;
        }
        _progBar.Value = p.Fraction;
        switch (p.Stage)
        {
            case DupProgress.Collect:
                _stateText.Text = Loc.T("dup.stage.collect");
                _progText.Text = "";
                break;
            case DupProgress.Quick:
                _stateText.Text = Loc.T("dup.stage.quick");
                _progText.Text = Loc.P("dup.stage.files", ft, Fmt.Count(fd), Fmt.Count(ft));
                break;
            case DupProgress.Full:
                _stateText.Text = Loc.T("dup.stage.full");
                _progText.Text = Loc.P("dup.stage.filesbytes", ft, Fmt.Count(fd), Fmt.Count(ft), Fmt.Size(bd), Fmt.Size(bt));
                break;
            default:
                _stateText.Text = Loc.T("dup.stage.done");
                break;
        }
    }

    // =================================================================
    // Filters
    // =================================================================

    void OnFilterChanged()
    {
        if (_result == null || _busy) return;
        if (_scanOpt != null && _scanOpt.Covers(_opt))
        {
            // narrowing: filter without rescanning
            ApplyFilter();
        }
        else
        {
            _noticeText.Text = Loc.T("dup.widened");
            _notice.Visibility = Visibility.Visible;
        }
    }

    void ApplyFilter(bool keepScroll = false)
    {
        if (_result == null) return;
        var keep = new List<DupGroup>();
        foreach (var g in _result.Groups)
        {
            bool ok = g.Files.Count >= 2 && g.Size >= _opt.MinSize && _opt.Accepts(g.Kind);
            if (ok) keep.Add(g);
            else foreach (var f in g.Files) f.Checked = false;   // no selection may remain in a hidden group
        }
        _shown = keep;
        bool covered = _scanOpt == null || _scanOpt.Covers(_opt);
        if (_shown.Count == 0)
        {
            bool filtered = _result.Groups.Count > 0;
            ShowState("\uE73E", filtered ? Loc.T("dup.empty.filtered.title") : Loc.T("dup.empty.none.title"),
                filtered
                    ? Loc.T("dup.empty.filtered.text")
                    : Loc.F("dup.empty.none.text", SizeLabel(_scanOpt?.MinSize ?? _opt.MinSize)),
                SkippedText(), false, B("Music"), OkSoft);
            if (!covered) { _notice.Visibility = Visibility.Collapsed; }
            UpdateFooter();
            return;
        }
        _state.Visibility = Visibility.Collapsed;
        _list.Visibility = Visibility.Visible;
        _resultHead.Visibility = Visibility.Visible;
        _notice.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
        RebuildRows(keepScroll);
        UpdateSummary();
        UpdateFooter();
    }

    static string SizeLabel(long b) => b >= 1L << 20 ? (b >> 20) + " MB" : (b >> 10) + " KB";

    string SkippedText()
    {
        if (_result == null) return null;
        var parts = new List<string>();
        if (_result.Unreadable > 0) parts.Add(Loc.P("dup.skipped.busy", _result.Unreadable, Fmt.Count(_result.Unreadable)));
        if (_result.Denied > 0) parts.Add(Loc.P("dup.skipped.denied", _result.Denied, Fmt.Count(_result.Denied)));
        if (_result.CloudOnly > 0) parts.Add(Loc.P("dup.skipped.cloud", _result.CloudOnly, Fmt.Count(_result.CloudOnly)));
        if (_result.ProjectSkipped > 0) parts.Add(Loc.P("dup.skipped.project", _result.ProjectSkipped, Fmt.Count(_result.ProjectSkipped)));
        return parts.Count == 0 ? null : string.Join(" · ", parts) + ".";
    }

    void RebuildRows(bool keepScroll = false)
    {
        var sv = keepScroll ? FindScroll(_list) : null;
        double off = sv?.VerticalOffset ?? 0;
        var items = new List<object>();
        bool first = true;
        foreach (var g in _shown)
        {
            items.Add(new GroupRow { G = g, First = first });
            first = false;
            bool collapse = g.Files.Count > CollapseOver && !_expanded.Contains(g);
            int show = collapse ? CollapsedShow : g.Files.Count;
            for (int i = 0; i < show; i++) items.Add(new FileRow { F = g.Files[i], Last = !collapse && i == g.Files.Count - 1 });
            if (collapse) items.Add(new MoreRow { G = g, Hidden = g.Files.Count - show });
        }
        _rows.ReplaceAll(items);
        if (sv != null) Dispatcher.BeginInvoke(() => sv.ScrollToVerticalOffset(off), DispatcherPriority.Loaded);
    }

    static ScrollViewer FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is ScrollViewer r) return r;
        return null;
    }

    void UpdateSummary()
    {
        long wasted = _shown.Sum(g => g.Wasted);
        int files = _shown.Sum(g => g.Files.Count);
        _sumMain.Text = Loc.P("dup.sum.main", _shown.Count, Fmt.Count(_shown.Count), Fmt.Size(wasted));
        var sub = Loc.P("dup.sum.sub", files, Fmt.Count(files), Fmt.Size(wasted));
        if (_drives.Count > 0) sub += " · " + Loc.F("dup.sum.drives", string.Join(", ", _drives));
        var sk = SkippedText();
        _sumSub.Text = sk == null ? sub : sub + " · " + sk.TrimEnd('.');
        _sumSub.ToolTip = sk;
        _adminNote.Visibility = _result != null && _result.Denied > 0 && !_host.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateFooter()
    {
        int n = 0; long bytes = 0;
        foreach (var g in _shown) foreach (var f in g.Files) if (f.Checked) { n++; bytes += f.Size; }
        if (_result == null || _shown.Count == 0)
            _selText.Text = _result == null ? Loc.T("dup.sel.before") : "";
        else if (n == 0)
            _selText.Text = Loc.T("dup.sel.none");
        else
            _selText.Text = Loc.P("dup.sel.some", n, Fmt.Count(n), Fmt.Size(bytes));
        _selText.Foreground = n > 0 ? B("Text") : B("TextDim");
        _btnDelete.IsEnabled = n > 0 && !_busy;
        _selText.Visibility = _deleting ? Visibility.Collapsed : Visibility.Visible;
    }

    // =================================================================
    // Rows
    // =================================================================

    FrameworkElement Build(object item) => item switch
    {
        GroupRow g => BuildGroup(g),
        FileRow f => BuildFile(f),
        MoreRow m => BuildMore(m),
        _ => new Border(),
    };

    FrameworkElement BuildMore(MoreRow row)
    {
        var bg = new Border { Height = 40, Margin = new Thickness(10, 0, 10, 6), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(68, 0, 0, 0) };
        sp.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = Icons, FontSize = 11, Foreground = B("AccentHover"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 10, 0) });
        var t = new TextBlock { Foreground = B("AccentHover"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        var sel = new TextBlock { Foreground = B("TextDim"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(t); sp.Children.Add(sel);
        bg.Child = sp;
        void Paint()
        {
            t.Text = Loc.P("dup.more", row.Hidden, Fmt.Count(row.Hidden));
            int hiddenChecked = row.G.Files.Skip(CollapsedShow).Count(f => f.Checked);
            sel.Text = hiddenChecked > 0 ? "  ·  " + Loc.P("dup.more.checked", hiddenChecked, Fmt.Count(hiddenChecked)) : "";
        }
        row.Refresh = Paint;
        Paint();
        bg.MouseEnter += (s, e) => bg.Background = Hover;
        bg.MouseLeave += (s, e) => bg.Background = Brushes.Transparent;
        bg.MouseLeftButtonUp += (s, e) => { _expanded.Add(row.G); RebuildRows(keepScroll: true); };
        return bg;
    }

    FrameworkElement BuildGroup(GroupRow row)
    {
        var g = row.G;
        var outer = new StackPanel();
        if (!row.First) outer.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(18, 6, 18, 0) });

        var grid = new Grid { Height = 64, Margin = new Thickness(18, 4, 18, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // preview: a real thumbnail for images/videos, otherwise the icon of the program that opens the file
        var thumbBox = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(8), Background = B("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
        var glyph = new TextBlock { Text = Kinds.Glyph(g.Kind), FontFamily = Icons, FontSize = 18, Foreground = B("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var img = new Image { Stretch = Stretch.UniformToFill, Width = 44, Height = 44, Clip = new RectangleGeometry(new Rect(0, 0, 44, 44), 8, 8) };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var thumbGrid = new Grid();
        thumbGrid.Children.Add(glyph); thumbGrid.Children.Add(img);
        thumbBox.Child = thumbGrid;
        grid.Children.Add(thumbBox);
        var path = g.Files.FirstOrDefault()?.Path;
        if (path != null)
        {
            bool thumb = g.Kind is Kind.Image or Kind.Video || path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
            img.Tag = path;
            Thumbs.Request(path, 88, 32, thumb, pic =>
            {
                if (pic?.Image == null || !Equals(img.Tag, path)) return;
                img.Source = pic.Image;
                if (pic.IsIcon) { img.Stretch = Stretch.Uniform; img.Width = img.Height = 28; img.Clip = null; img.HorizontalAlignment = HorizontalAlignment.Center; img.VerticalAlignment = VerticalAlignment.Center; thumbBox.Background = B("Bg2"); }
                glyph.Visibility = Visibility.Collapsed;
            });
        }

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var titleRow = new DockPanel();
        if (g.Special)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 1, 9, 2), Margin = new Thickness(10, 0, 0, 0), Background = IoSoft, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = g.Sequence ? Loc.T("dup.seq") : Loc.T("dup.placed"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = B("Io") },
                ToolTip = g.Sequence
                    ? Loc.T("dup.seq.tip")
                    : Loc.T("dup.placed.tip"),
            };
            DockPanel.SetDock(pill, Dock.Right);
            titleRow.Children.Add(pill);
        }
        titleRow.Children.Add(new TextBlock { Text = g.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        titleRow.HorizontalAlignment = HorizontalAlignment.Left;
        text.Children.Add(titleRow);
        text.Children.Add(new TextBlock
        {
            Text = Loc.P("dup.group.sub", g.Files.Count, Fmt.Count(g.Files.Count), Fmt.Size(g.Size), KindName(g.Kind)),
            Foreground = B("TextDim"), FontSize = 12, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(new TextBlock { Text = Fmt.Size(g.Wasted), FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right });
        right.Children.Add(new TextBlock { Text = Loc.T("dup.group.wasted"), Foreground = B("TextFaint"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        outer.Children.Add(grid);
        return outer;
    }

    static string KindName(Kind k) => k switch
    {
        Kind.Image => Loc.T("dup.kind.image"), Kind.Video => Loc.T("dup.kind.video"), Kind.Audio => Loc.T("dup.kind.audio"), Kind.Document => Loc.T("dup.kind.document"), Kind.Archive => Loc.T("dup.kind.archive"),
        Kind.Program => Loc.T("dup.kind.program"), Kind.Code => Loc.T("dup.kind.code"), _ => Loc.T("dup.kind.other"),
    };

    FrameworkElement BuildFile(FileRow row)
    {
        var f = row.F;
        var bg = new Border { Height = 50, Margin = new Thickness(10, 0, 10, row.Last ? 6 : 0), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        var grid = new Grid { Margin = new Thickness(8, 0, 8, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });                     // check box (below the preview)
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });   // path
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });                    // date
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });                     // status
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                        // buttons
        bg.Child = grid;

        var cb = new CheckBox { Style = BoxStyle.Value, IsChecked = f.Checked, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(6, 0, 0, 0), ToolTip = Loc.T("dup.file.check.tip") };
        grid.Children.Add(cb);

        var pathPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var folder = new TextBlock { Text = f.Folder, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = f.Path };
        var name = new TextBlock { Text = f.Name, FontSize = 11.5, Foreground = B("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        pathPanel.Children.Add(folder); pathPanel.Children.Add(name);
        Grid.SetColumn(pathPanel, 1);
        grid.Children.Add(pathPanel);

        var date = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        date.Children.Add(new TextBlock { Text = Fmt.Date(f.LastWriteUtc), FontSize = 12, Foreground = B("TextDim") });
        date.Children.Add(new TextBlock { Text = Loc.T("dup.file.modified"), FontSize = 11, Foreground = B("TextFaint"), Margin = new Thickness(0, 1, 0, 0) });
        if (f.CreatedUtc > DateTime.MinValue) date.ToolTip = Loc.F("dup.file.dates", f.CreatedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", Fmt.Culture), Fmt.Date(f.LastWriteUtc));
        Grid.SetColumn(date, 2);
        grid.Children.Add(date);

        var tagText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        var tag = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 2, 9, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = tagText };
        Grid.SetColumn(tag, 3);
        grid.Children.Add(tag);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var open = new Button { Style = S("GhostButton"), Height = 30, Content = IconText("\uE8E5", Loc.T("dup.file.open"), 12), ToolTip = Loc.T("dup.file.open.tip") };
        open.Click += (s, e) => { if (File.Exists(f.Path)) FileOps.Open(f.Path); else _host.SetStatus(Loc.F("dup.file.gone", f.Path)); };
        var show = new Button { Style = S("GhostButton"), Height = 30, Content = IconText("\uE838", Loc.T("dup.file.show"), 12), ToolTip = Loc.T("dup.file.show.tip") };
        show.Click += (s, e) => FileOps.ShowInExplorer(f.Path);
        // for program/script files "Open" would run them: don't show it
        if (!IsRunnable(f.Name)) btns.Children.Add(open);
        btns.Children.Add(show);
        Grid.SetColumn(btns, 4);
        grid.Children.Add(btns);

        bool hover = false;
        void Paint()
        {
            cb.IsChecked = f.Checked;
            bg.Background = f.Checked ? DangerTint : hover ? Hover : Brushes.Transparent;
            bool anyChecked = f.Group != null && f.Group.Files.Any(x => x.Checked);
            if (f.Checked) { tag.Visibility = Visibility.Visible; tag.Background = DangerSoft; tagText.Text = Loc.T("dup.file.tag.delete"); tagText.Foreground = B("Danger"); }
            else if (anyChecked) { tag.Visibility = Visibility.Visible; tag.Background = OkSoft; tagText.Text = Loc.T("dup.file.tag.keep"); tagText.Foreground = B("Music"); }
            else tag.Visibility = Visibility.Collapsed;
        }
        row.Refresh = Paint;
        Paint();

        bg.MouseEnter += (s, e) => { hover = true; Paint(); };
        bg.MouseLeave += (s, e) => { hover = false; Paint(); };
        // clicking the row also toggles the mark (except on buttons)
        bg.MouseLeftButtonUp += (s, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInside<Button>(d)) return;
            if (e.OriginalSource is DependencyObject d2 && IsInside<CheckBox>(d2)) return;
            Toggle(row, !f.Checked);
        };
        cb.Click += (s, e) => Toggle(row, cb.IsChecked == true);
        return bg;
    }

    static readonly HashSet<string> RunnableExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".com", ".scr", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".url", ".reg", ".jar", ".appx", ".msix", ".msixbundle", ".appref-ms", ".cpl", ".pif",
    };
    static bool IsRunnable(string name) => RunnableExts.Contains(Path.GetExtension(name));

    static bool IsInside<T>(DependencyObject d) where T : DependencyObject
    {
        for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T) return true;
        return false;
    }

    void Toggle(FileRow row, bool value)
    {
        if (_busy) { row.Refresh?.Invoke(); return; }
        var msg = DuplicatesEngine.SetChecked(row.F, value);
        if (msg != null)
        {
            _host.SetStatus(msg);
            Dialog.Info(_host.Owner ?? Window.GetWindow(this), Loc.T("dup.keepone.title"), msg);
        }
        RefreshGroup(row.F.Group);
        UpdateFooter();
    }

    void RefreshGroup(DupGroup g)
    {
        foreach (var o in _rows)
        {
            if (o is FileRow fr && fr.F.Group == g) fr.Refresh?.Invoke();
            else if (o is MoreRow mr && mr.G == g) mr.Refresh?.Invoke();
        }
    }

    void RefreshAllRows()
    {
        foreach (var o in _rows)
        {
            if (o is FileRow fr) fr.Refresh?.Invoke();
            else if (o is MoreRow mr) mr.Refresh?.Invoke();
        }
    }

    void Suggest()
    {
        if (_result == null || _shown.Count == 0) return;
        int n = DuplicatesEngine.ApplySuggestion(_shown, _scanOpt ?? _opt);
        RefreshAllRows();
        UpdateFooter();
        int seq = _shown.Count(g => g.Special);
        _host.SetStatus(Loc.P("dup.suggest.status", n, Fmt.Count(n))
            + (seq > 0 ? " " + Loc.P("dup.suggest.status.special", seq, Fmt.Count(seq)) : "") + " " + Loc.T("dup.suggest.status.review"));
    }

    // =================================================================
    // Deletion
    // =================================================================

    async void DeleteSelected()
    {
        if (_busy || _result == null) return;
        var groups = _shown.Where(g => g.Files.Any(f => f.Checked)).ToList();
        var files = groups.SelectMany(g => g.Files.Where(f => f.Checked)).ToList();
        if (files.Count == 0) return;
        long bytes = files.Sum(f => f.Size);
        var owner = _host.Owner ?? Window.GetWindow(this);

        // confirmation: say exactly what will happen
        var detail = new List<string>();
        foreach (var g in groups)
        {
            var keep = g.Files.Where(f => !f.Checked).Select(f => f.Path).ToList();
            foreach (var f in g.Files.Where(f => f.Checked)) detail.Add(Loc.F("dup.confirm.move", f.Path));
            foreach (var k in keep) detail.Add("   " + Loc.F("dup.confirm.keep", k));
        }
        bool ok = Dialog.Ask(owner, Loc.T("dup.confirm.title"),
            Loc.P("dup.confirm.text", files.Count, Fmt.Count(files.Count), Fmt.Size(bytes))
            + (files.Any(f => f.Size >= 2L << 30)
                ? " " + Loc.T("dup.confirm.big")
                : ""),
            Loc.T("dup.confirm.button"), true, string.Join("\n", detail));
        if (!ok) return;

        _busy = true; _deleting = true;
        _cts = new CancellationTokenSource();
        _prog = new DupProgress();
        SetBusyUi(true);
        _delProg.Visibility = Visibility.Visible;
        _delBar.Value = 0; _delText.Text = Loc.T("dup.verify.start");
        _timer.Start();
        DupDeleteResult r = null;
        try
        {
            r = await DuplicatesEngine.DeleteCheckedAsync(groups, _scanOpt ?? _opt,
                paths => SafeDelete.Recycle(owner, paths, allowUserArea: true), _prog, _cts.Token);
        }
        catch (OperationCanceledException) { _host.SetStatus(Loc.T("dup.status.cancelled")); }
        catch (Exception ex) { Dialog.Info(owner, Loc.T("dup.error.title"), Loc.F("dup.error.text", ex.Message)); }
        finally
        {
            _timer.Stop();
            _busy = false; _deleting = false;
            _delProg.Visibility = Visibility.Collapsed;
            SetBusyUi(false);
        }
        if (r == null) { RefreshAllRows(); UpdateFooter(); return; }

        if (r.Deleted.Count > 0) _host.NotifyChanged(r.Deleted);
        // groups with a single file left are no longer duplicates
        _result.Groups.RemoveAll(g => g.Files.Count < 2);
        ApplyFilter(keepScroll: true);

        var msg = r.Deleted.Count > 0
            ? Loc.P("dup.result.moved", r.Deleted.Count, Fmt.Count(r.Deleted.Count), Fmt.Size(r.Bytes))
            : Loc.T("dup.result.none");
        _host.SetStatus(msg);
        if (r.Refused.Count > 0 || r.Failed.Count > 0)
        {
            var lines = r.Refused.Select(x => x.path + "\n   → " + x.reason)
                .Concat(r.Failed.Select(x => x + "\n   → " + Loc.T("dup.result.failedreason")));
            int untouched = r.Refused.Count + r.Failed.Count;
            Dialog.Info(owner, r.Deleted.Count > 0 ? Loc.T("dup.result.partial.title") : Loc.T("dup.result.none"),
                msg + " " + Loc.P("dup.result.untouched", untouched, Fmt.Count(untouched)) + "\n\n" + string.Join("\n", lines.Take(8))
                + (untouched > 8 ? "\n" + Loc.P("dup.result.more", untouched - 8, Fmt.Count(untouched - 8)) : ""));
            if (r.Failed.Count > 0 && !_host.IsAdmin)
                _host.RequestAdmin(Loc.T("dup.result.admin"));
        }
    }
}
