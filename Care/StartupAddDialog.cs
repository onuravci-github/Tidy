using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace Tidy.Care;

/// <summary>What the user chose in the "Add to startup" dialog.</summary>
public sealed record StartupAddChoice(string Name, string Args, bool AllUsers);

/// <summary>
/// The "Add program" dialog: name, file to run, extra arguments and who it is for (this user / everyone).
/// Writes nothing; it only returns the choice (the writing happens in StartupEngine.AddProgram).
/// </summary>
public sealed class StartupAddDialog
{
    readonly StartupAddPlan _plan;
    readonly bool _isAdmin;
    readonly TextBox _name, _args;
    readonly TextBlock _cmd, _adminHint, _nameHint;
    readonly Border _optMe, _optAll;
    readonly Button _ok, _cancel;
    readonly Border _iconHost;
    bool _allUsers;
    public FrameworkElement Root { get; }
    event Action<bool> Closed;

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);
    static Style S(string k) => (Style)Application.Current.FindResource(k);
    static FontFamily IconFont => (FontFamily)Application.Current.FindResource("Icons");
    static readonly Brush IoSoft = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xB5, 0x47));

    static TextBlock Glyph(string g, double size, Brush fg) => new()
    {
        Text = g, FontFamily = IconFont, FontSize = size, Foreground = fg,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };

    static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = B("TextDim"), Margin = new Thickness(0, 14, 0, 6) };

    StartupAddDialog(StartupAddPlan plan, bool isAdmin)
    {
        _plan = plan;
        _isAdmin = isAdmin;
        var root = new Border { BorderBrush = B("Bg4"), BorderThickness = new Thickness(1), Padding = new Thickness(22, 18, 22, 18), Background = B("Bg1") };
        var sp = new StackPanel();
        root.Child = sp;

        // ---- header: icon + title + file name
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _iconHost = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(9), Background = B("AccentSoft"), Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center, Child = Glyph("\uE71D", 17, B("AccentHover")),
        };
        head.Children.Add(_iconHost);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = Loc.T("start.add.title"), FontSize = 16, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock
        {
            Text = Loc.T("start.add.intro"),
            Foreground = B("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), LineHeight = 17,
        });
        Grid.SetColumn(titles, 1);
        head.Children.Add(titles);
        sp.Children.Add(head);
        if (!string.IsNullOrEmpty(plan.Target) && File.Exists(plan.Target))
        {
            try
            {
                Thumbs.Request(plan.Target, 32, 32, false, pic =>
                {
                    if (pic?.Image == null) return;
                    _iconHost.Background = Brushes.Transparent;
                    var img = new Image { Source = pic.Image, Width = 32, Height = 32, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    _iconHost.Child = img;
                });
            }
            catch { }
        }

        // ---- name
        sp.Children.Add(Label(Loc.T("start.add.name")));
        _name = new TextBox { Text = plan.Name, Height = 32, MaxLength = StartupEngine.MaxNameLength + 20 };
        sp.Children.Add(_name);
        _nameHint = new TextBlock { Text = Loc.T("start.add.name.hint"), FontSize = 11.5, Foreground = B("TextFaint"), Margin = new Thickness(0, 5, 0, 0) };
        sp.Children.Add(_nameHint);

        // ---- file to run
        sp.Children.Add(Label(Loc.T("start.add.file")));
        var fileBox = new StackPanel();
        fileBox.Children.Add(new TextBlock { Text = plan.Target, FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = B("Text"), TextWrapping = TextWrapping.Wrap });
        if (plan.IsLink)
            fileBox.Children.Add(new TextBlock { Text = Loc.F("start.add.from_lnk", Path.GetFileName(plan.Source)), FontSize = 11.5, Foreground = B("TextFaint"), Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        sp.Children.Add(new Border { Background = B("Bg0"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 8, 10, 8), Child = fileBox });

        // ---- extra arguments
        sp.Children.Add(Label(Loc.T("start.add.args")));
        _args = new TextBox { Text = plan.Args, Height = 32, FontFamily = new FontFamily("Consolas"), FontSize = 12.5 };
        sp.Children.Add(_args);
        _cmd = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 11, Foreground = B("TextFaint"), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        sp.Children.Add(_cmd);

        // ---- who it is for
        sp.Children.Add(Label(Loc.T("start.add.who")));
        var opts = new UniformGrid { Columns = 2 };
        _optMe = Option(Loc.T("start.add.me"), Loc.T("start.add.me.sub"), false);
        _optAll = Option(Loc.T("start.add.all"), isAdmin ? Loc.T("start.add.all.sub") : Loc.T("start.add.all.sub_admin"), true);
        _optMe.Margin = new Thickness(0, 0, 5, 0);
        _optAll.Margin = new Thickness(5, 0, 0, 0);
        _optMe.MouseLeftButtonDown += (s, e) => { e.Handled = true; _optMe.Focus(); SetAllUsers(false); };
        _optAll.MouseLeftButtonDown += (s, e) => { e.Handled = true; _optAll.Focus(); SetAllUsers(true); };
        // keyboard: Tab reaches the cards; Space selects, left/right arrows switch to the other one
        foreach (var (o, all) in new[] { (_optMe, false), (_optAll, true) })
        {
            o.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Space) { e.Handled = true; SetAllUsers(all); }
                else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
                {
                    e.Handled = true;
                    bool next = e.Key is Key.Right or Key.Down;
                    SetAllUsers(next);
                    (next ? _optAll : _optMe).Focus();
                }
            };
            o.GotKeyboardFocus += (s, e) => SetAllUsers(_allUsers);
            o.LostKeyboardFocus += (s, e) => SetAllUsers(_allUsers);
        }
        opts.Children.Add(_optMe);
        opts.Children.Add(_optAll);
        sp.Children.Add(opts);
        _adminHint = new TextBlock
        {
            Text = Loc.T("start.add.admin_hint"),
            FontSize = 11.5, Foreground = B("Io"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0), Visibility = Visibility.Collapsed,
        };
        sp.Children.Add(_adminHint);

        // ---- location warning
        if (!string.IsNullOrEmpty(plan.Warning))
        {
            var wg = new Grid();
            wg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            wg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var wi = Glyph("\uE7BA", 14, B("Io"));
            wi.VerticalAlignment = VerticalAlignment.Top; wi.Margin = new Thickness(0, 1, 10, 0);
            wg.Children.Add(wi);
            var wt = new TextBlock { Text = plan.Warning, Foreground = B("Io"), FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 17 };
            Grid.SetColumn(wt, 1);
            wg.Children.Add(wt);
            sp.Children.Add(new Border { Background = IoSoft, CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 14, 0, 0), Child = wg });
        }

        // ---- buttons
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        _cancel = new Button { Content = Loc.T("start.add.cancel"), MinWidth = 96, Height = 32, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        _cancel.Click += (s, e) => Closed?.Invoke(false);
        buttons.Children.Add(_cancel);
        _ok = new Button { MinWidth = 130, Height = 32, Padding = new Thickness(14, 0, 14, 0), IsDefault = true, Style = S("AccentButton") };
        _ok.Click += (s, e) => { if (CanConfirm) Closed?.Invoke(true); };
        buttons.Children.Add(_ok);
        sp.Children.Add(buttons);

        _name.TextChanged += (s, e) => Refresh();
        _args.TextChanged += (s, e) => Refresh();
        Root = root;
        SetAllUsers(false);
    }

    Border Option(string title, string sub, bool needsAdmin)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var radio = Glyph("\uECCA", 15, B("TextDim"));
        radio.VerticalAlignment = VerticalAlignment.Top; radio.Margin = new Thickness(0, 1, 9, 0);
        g.Children.Add(radio);
        var txt = new StackPanel();
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (needsAdmin && !_isAdmin)
        {
            var sh = Glyph("\uEA18", 11, B("Io")); sh.Margin = new Thickness(6, 1, 0, 0);
            line.Children.Add(sh);
        }
        txt.Children.Add(line);
        txt.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(txt, 1);
        g.Children.Add(txt);
        return new Border
        {
            Child = g, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(11, 9, 11, 10),
            Cursor = Cursors.Hand, Tag = radio, Focusable = true, FocusVisualStyle = null,
        };
    }

    void SetAllUsers(bool all)
    {
        _allUsers = all;
        foreach (var (o, on) in new[] { (_optMe, !all), (_optAll, all) })
        {
            o.Background = on ? B("AccentSoft") : B("Bg2");
            // keyboard focus: the border gets stronger (instead of a focus rectangle)
            o.BorderBrush = o.IsKeyboardFocused ? B("AccentHover") : on ? B("Accent") : B("Line");
            o.BorderThickness = new Thickness(o.IsKeyboardFocused ? 2 : 1);
            o.Padding = o.IsKeyboardFocused ? new Thickness(10, 8, 10, 9) : new Thickness(11, 9, 11, 10);
            var r = (TextBlock)o.Tag;
            r.Text = on ? "\uECCB" : "\uECCA";
            r.Foreground = on ? B("AccentHover") : B("TextDim");
        }
        bool needAdmin = all && !_isAdmin;
        _adminHint.Visibility = needAdmin ? Visibility.Visible : Visibility.Collapsed;
        _ok.Content = needAdmin ? Loc.T("start.add.ok_admin") : Loc.T("start.add.ok");
        Refresh();
    }

    bool CanConfirm => StartupEngine.SanitizeName(_name.Text).Length > 0;

    void Refresh()
    {
        _ok.IsEnabled = CanConfirm;
        _nameHint.Text = CanConfirm ? Loc.T("start.add.name.hint") : Loc.T("start.add.name.empty");
        _nameHint.Foreground = CanConfirm ? B("TextFaint") : B("Io");
        _cmd.Text = Loc.F("start.add.command", StartupEngine.BuildCommand(_plan.Target, _args.Text));
    }

    StartupAddChoice Choice => new(StartupEngine.SanitizeName(_name.Text), (_args.Text ?? "").Trim(), _allUsers);

    /// <summary>Shows the dialog; returns the choice if it is closed with "Add to startup", or null if cancelled.</summary>
    public static StartupAddChoice Show(Window owner, StartupAddPlan plan, bool isAdmin)
    {
        var d = new StartupAddDialog(plan, isAdmin);
        var w = new Window
        {
            Owner = owner?.IsVisible == true ? owner : null,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            SizeToContent = SizeToContent.Height,
            Width = 540,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Title = Loc.T("start.add.title"),
            Background = B("Bg1"),
            Foreground = B("Text"),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            UseLayoutRounding = true,
            Content = d.Root,
        };
        WindowChrome.SetWindowChrome(w, new WindowChrome { CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false });
        d.Root.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { w.DragMove(); } catch { } };
        bool result = false;
        d.Closed += ok => { result = ok; w.Close(); };
        w.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) { result = false; w.Close(); e.Handled = true; }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                // Enter depends on the focused button: Enter must not add while "Cancel" is focused
                if (Keyboard.FocusedElement == d._cancel) { result = false; w.Close(); }
                else if (d.CanConfirm) { result = true; w.Close(); }
            }
        };
        w.Loaded += (s, e) => { d._name.Focus(); d._name.SelectAll(); };
        w.ShowDialog();
        return result ? d.Choice : null;
    }

    /// <summary>For the screenshot test: renders the dialog content to a PNG without showing the window (writes/adds nothing).</summary>
    public static void RenderPreview(StartupAddPlan plan, bool isAdmin, bool allUsers, string png)
    {
        var d = new StartupAddDialog(plan, isAdmin);
        if (allUsers) d.SetAllUsers(true);
        var root = d.Root;
        TextElement.SetFontFamily(root, new FontFamily("Segoe UI"));
        TextElement.SetFontSize(root, 13);
        TextElement.SetForeground(root, B("Text"));
        root.Measure(new Size(540, double.PositiveInfinity));
        root.Arrange(new Rect(0, 0, 540, root.DesiredSize.Height));
        root.UpdateLayout();
        int w = 540, h = (int)Math.Ceiling(root.DesiredSize.Height);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(png);
        enc.Save(fs);
    }
}
