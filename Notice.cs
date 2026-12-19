using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Tidy;

/// <summary>What a notification shows. Built by MainWindow (see MainWindow.Notify.cs).</summary>
public sealed class NoticeContent
{
    public enum Look { Freed, Scanned, Info, Warning, Update }

    public Look Kind = Look.Info;
    public string Eyebrow = "";            // small caps line on top ("DELETION FINISHED")
    public string Title = "";              // used when there is no counter
    public double CountTo = -1;            // counter target (bytes or a count); < 0 = no counter
    public Func<double, string> FormatCount = v => v.ToString("N0");
    public string CountLabel = "";         // text after the counter ("freed")
    public string Sub = "";                // one line under the title / counter
    public string NotesTitle = "";         // small heading over Notes ("What's new")
    public string Notes = "";              // longer text (release notes), clipped to a few lines
    public List<string> Problems = new();  // listed in a red box (only the first few)
    public int ProblemsTotal;
    public List<(string label, double fraction)> Bars = new();   // small drive bars (scan finished)
    public List<(string text, bool primary, Action act)> Actions = new();
    public Action Click;                   // clicking the card
    /// <summary>Seconds before it hides on its own (hovering pauses it).</summary>
    public double Seconds = 6;
}

/// <summary>
/// Tidy's own notification card: dark, rounded, slides in at the bottom right. It never takes focus
/// (WS_EX_NOACTIVATE, ShowActivated=false), is topmost, and is not in the taskbar or Alt+Tab. It sits in the corner
/// of the screen that holds the window you are using; when Tidy itself is in front it appears inside Tidy's window
/// instead, as an in-app toast. Several cards stack. Hovering pauses the auto-hide timer.
/// </summary>
public sealed partial class Notice : Window
{
    static readonly List<Notice> Open = new();
    internal const double CardWidth = 384, Gap = 10, Edge = 14;

    readonly NoticeContent _c;
    readonly Window _app;
    readonly Border _card;
    readonly TranslateTransform _slide = new(48, 0);
    readonly Border _timeBar;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    TextBlock _counter;
    Shape _ring;
    double _left;          // seconds left before hiding
    bool _closing;
    IntPtr _hwnd;
    bool _inApp;           // shown inside Tidy's window (Tidy was in front)

    /// <summary>For tests: show at once with no animation and skip the quiet-time checks.</summary>
    public static bool TestMode;
    /// <summary>Raised after a card was shown (tests).</summary>
    public static event Action<Notice> Shown;

    static bool Animate => !TestMode && SystemParameters.ClientAreaAnimation;

    public Notice(NoticeContent c, Window app)
    {
        _c = c; _app = app;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; Focusable = false;
        SizeToContent = SizeToContent.Height; Width = CardWidth + 2 * Edge;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        Title = AppPaths.Name;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var accent = Accent(c.Kind);
        var body = new Grid { Margin = new Thickness(16, 14, 12, 14) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(Badge(c.Kind, accent));

        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        Grid.SetColumn(text, 1);
        text.Children.Add(new TextBlock { Text = Loc.Upper(c.Eyebrow), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Br(0xFF8C93A0), Margin = new Thickness(0, 1, 28, 2), TextTrimming = TextTrimming.CharacterEllipsis });
        if (c.CountTo >= 0)
        {
            var line = new WrapPanel { Margin = new Thickness(0, 0, 0, 1) };
            _counter = new TextBlock { Text = c.FormatCount(Animate ? 0 : c.CountTo), FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = Br(0xFFE7E9EE), VerticalAlignment = VerticalAlignment.Bottom };
            line.Children.Add(_counter);
            line.Children.Add(new TextBlock { Text = c.CountLabel, FontSize = 14, Foreground = accent, Margin = new Thickness(8, 0, 0, 5), VerticalAlignment = VerticalAlignment.Bottom });
            text.Children.Add(line);
        }
        else text.Children.Add(new TextBlock { Text = c.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Br(0xFFE7E9EE), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 24, 2) });
        if (!string.IsNullOrEmpty(c.Sub))
            text.Children.Add(new TextBlock { Text = c.Sub, FontSize = 12.5, Foreground = Br(0xFFB4BAC6), TextWrapping = TextWrapping.Wrap, LineHeight = 18 });

        foreach (var (label, fraction) in c.Bars.Take(4)) text.Children.Add(DriveBar(label, fraction));

        if (!string.IsNullOrWhiteSpace(c.Notes))
        {
            if (!string.IsNullOrEmpty(c.NotesTitle))
                text.Children.Add(new TextBlock { Text = c.NotesTitle, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Br(0xFF8C93A0), Margin = new Thickness(0, 10, 0, 3) });
            text.Children.Add(new Border
            {
                Background = Br(0xFF1D2027), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8),
                Child = new ScrollViewer { MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false,
                    Content = new TextBlock { Text = CleanNotes(c.Notes), FontSize = 12, Foreground = Br(0xFFC9CED8), TextWrapping = TextWrapping.Wrap, LineHeight = 17 } },
            });
        }

        if (c.Problems.Count > 0)
        {
            var list = new StackPanel();
            foreach (var p in c.Problems.Take(3))
                list.Children.Add(new TextBlock { Text = "•  " + p, FontSize = 12, Foreground = Br(0xFFFFB3BB), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 1) });
            if (c.ProblemsTotal > 3)
                list.Children.Add(new TextBlock { Text = Loc.F("notice.problems.more", c.ProblemsTotal - 3), FontSize = 12, Foreground = Br(0xFFFF8A96), Margin = new Thickness(0, 2, 0, 0) });
            text.Children.Add(new Border { Background = Br(0x26FF5C6C), BorderBrush = Br(0x55FF5C6C), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 7), Margin = new Thickness(0, 10, 0, 0), Child = list });
        }

        if (c.Actions.Count > 0)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            foreach (var (label, primary, act) in c.Actions) row.Children.Add(Button(label, primary, () => { act(); Dismiss(); }));
            text.Children.Add(row);
        }
        body.Children.Add(text);

        var close = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0), ToolTip = Loc.T("notice.close"),
            Child = new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Foreground = Br(0xFF8C93A0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        close.MouseEnter += (s, e) => close.Background = Br(0xFF282C35);
        close.MouseLeave += (s, e) => close.Background = Brushes.Transparent;
        close.MouseLeftButtonUp += (s, e) => { e.Handled = true; Dismiss(); };

        _timeBar = new Border { Height = 2, Background = accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(1), Margin = new Thickness(14, 0, 14, 0), Opacity = 0.7, Width = CardWidth - 28 };

        var inner = new Grid();
        inner.Children.Add(body);
        inner.Children.Add(close);
        inner.Children.Add(_timeBar);

        _card = new Border
        {
            Width = CardWidth, Background = Br(0xFF15171C), BorderBrush = Br(0xFF333844), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Child = inner, Cursor = c.Click != null ? Cursors.Hand : Cursors.Arrow,
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.45, Color = Colors.Black },
        };
        // a thin accent line on the left edge gives each kind its color
        var edge = new Border { Width = 3, CornerRadius = new CornerRadius(2), Background = accent, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 16) };
        var root = new Grid { Margin = new Thickness(Edge), RenderTransform = _slide };
        root.Children.Add(_card);
        root.Children.Add(edge);
        Content = root;

        _card.MouseLeftButtonUp += (s, e) => { if (_c.Click == null) return; _c.Click(); Dismiss(); };
        MouseEnter += (s, e) => _timer.Stop();
        MouseLeave += (s, e) => { if (!_closing) _timer.Start(); };
        _timer.Tick += (s, e) =>
        {
            _left -= _timer.Interval.TotalSeconds;
            _timeBar.Width = Math.Max(0, (CardWidth - 28) * _left / _c.Seconds);
            if (_left <= 0) Dismiss();
        };
        SourceInitialized += (s, e) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
        Loaded += (s, e) => { PlaceAll(); Appear(); };
        Opacity = Animate ? 0 : 1;
        if (!Animate) _slide.X = 0;
    }

    // ---------------------------------------------------------------------
    // Showing, quiet hours

    /// <summary>
    /// Shows a card unless notifications are off or Windows says now is not a good time (full-screen app or game,
    /// presentation, Do Not Disturb / Focus assist, notifications turned off). Returns null when nothing was shown.
    /// </summary>
    public static Notice Show(NoticeContent c, Window app, bool enabled, bool force = false)
    {
        if (!enabled || (!force && !TestMode && IsQuietTime())) return null;
        var n = new Notice(c, app);
        Open.Add(n);
        n.Closed += (s, e) => { Open.Remove(n); foreach (var o in Open) o.Place(); };
        n.Show();
        Shown?.Invoke(n);
        return n;
    }

    public static void CloseAll() { foreach (var n in Open.ToList()) n.Close(); }

    /// <summary>True when Windows would hold back its own notifications too.</summary>
    public static bool IsQuietTime()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
                // 1 not present (locked/screensaver), 2 busy (full-screen app), 3 Direct3D full screen (game),
                // 4 presentation mode, 6 quiet time (first hour after setup); 5 and 7 = fine to notify
                if (state is 1 or 2 or 3 or 4 or 6) return true;
        }
        catch { }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            // Do Not Disturb (Windows 11) / all notifications turned off
            if (k?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") is int on && on == 0) return true;
        }
        catch { }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications");
            if (k?.GetValue("ToastEnabled") is int on && on == 0) return true;
        }
        catch { }
        return false;
    }

    // ---------------------------------------------------------------------
    // Placement (physical pixels, so it lands right at any DPI)

    void PlaceAll() { foreach (var n in Open) n.Place(); }

    void Place()
    {
        if (_hwnd == IntPtr.Zero || !IsLoaded) return;
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget == null) return;
        var m = src.CompositionTarget.TransformToDevice;
        // in-app: inside Tidy's window when Tidy is the window in front; otherwise the work area of the monitor
        // that holds the window in front (the "active" monitor)
        var appHwnd = _app == null ? IntPtr.Zero : new WindowInteropHelper(_app).Handle;
        var fg = GetForegroundWindow();
        _inApp = appHwnd != IntPtr.Zero && _app.IsVisible && _app.WindowState != WindowState.Minimized && fg == appHwnd;
        RECT area;
        if (_inApp && GetWindowRect(appHwnd, out var wr))
        {
            int status = (int)(34 * m.M22);   // keep above Tidy's status bar
            area = new RECT { Left = wr.Left, Top = wr.Top, Right = wr.Right - (int)(6 * m.M11), Bottom = wr.Bottom - status };
        }
        else
        {
            var mon = MonitorFromWindow(fg != IntPtr.Zero ? fg : appHwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return;
            area = mi.rcWork;
        }
        int w = (int)Math.Ceiling(ActualWidth * m.M11), h = (int)Math.Ceiling(ActualHeight * m.M22);
        int bottom = area.Bottom;
        foreach (var o in Open)
        {
            if (o == this) break;
            bottom -= (int)Math.Ceiling(o.ActualHeight * m.M22) - (int)((2 * Edge - Gap) * m.M22);
        }
        SetWindowPos(_hwnd, HWND_TOPMOST, area.Right - w, bottom - h, w, h, SWP_NOACTIVATE | SWP_NOSIZE_IF_SAME);
    }

    // ---------------------------------------------------------------------
    // Animation

    void Appear()
    {
        _left = _c.Seconds;
        if (Animate)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)));
            _slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        }
        if (_counter != null)
        {
            if (Animate) RunCounter(); else _counter.Text = _c.FormatCount(_c.CountTo);
        }
        if (_ring != null && Animate) SpinRing();
        if (!TestMode) _timer.Start();
    }

    /// <summary>Counts up from 0 to the target in about a second, easing out (the "X GB freed" moment).</summary>
    void RunCounter()
    {
        var start = DateTime.UtcNow;
        const double ms = 1100;
        var t = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        t.Tick += (s, e) =>
        {
            double p = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / ms);
            double eased = 1 - Math.Pow(1 - p, 3);
            _counter.Text = _c.FormatCount(_c.CountTo * eased);
            if (p >= 1) t.Stop();
        };
        t.Start();
    }

    void SpinRing()
    {
        var rt = new RotateTransform(0, 26, 26);
        _ring.RenderTransform = rt;
        rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1100)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        if (!Animate) { Close(); return; }
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        a.Completed += (s, e) => Close();
        BeginAnimation(OpacityProperty, a);
        _slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(36, TimeSpan.FromMilliseconds(180)));
    }

    // ---------------------------------------------------------------------
    // Parts

    /// <summary>Release notes are Markdown: drop heading marks and turn list marks into bullets.</summary>
    static string CleanNotes(string md)
    {
        var lines = md.Replace("\r", "").Split('\n').Select(l => l.TrimEnd())
            .Select(l => l.StartsWith("#") ? l.TrimStart('#', ' ') : l.StartsWith("- ") || l.StartsWith("* ") ? "•  " + l[2..] : l);
        return string.Join("\n", lines).Trim();
    }

    static Brush Accent(NoticeContent.Look k) => k switch
    {
        NoticeContent.Look.Freed => Br(0xFF3DDC97),
        NoticeContent.Look.Warning => Br(0xFFFFB547),
        _ => Br(0xFF9084FF),
    };

    /// <summary>Round icon on the left: a gradient disc with a ring that sweeps once as the card appears.</summary>
    FrameworkElement Badge(NoticeContent.Look kind, Brush accent)
    {
        var g = new Grid { Width = 52, Height = 52, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        var grad = new LinearGradientBrush(Color.FromRgb(0x9A, 0x7B, 0xFF), Color.FromRgb(0x5E, 0x9B, 0xFF), 45);
        if (kind == NoticeContent.Look.Freed) grad = new LinearGradientBrush(Color.FromRgb(0x3D, 0xDC, 0x97), Color.FromRgb(0x2E, 0xA8, 0xC4), 45);
        if (kind == NoticeContent.Look.Warning) grad = new LinearGradientBrush(Color.FromRgb(0xFF, 0xB5, 0x47), Color.FromRgb(0xFF, 0x7A, 0x59), 45);
        g.Children.Add(new Ellipse { Fill = grad, Margin = new Thickness(5), Opacity = 0.95 });
        // sweep ring: a 3/4 arc in the accent color
        _ring = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M26,2 A24,24 0 1 1 2,26"), Stroke = accent, StrokeThickness = 2.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = 0.9,
        };
        g.Children.Add(_ring);
        string glyph = kind switch
        {
            NoticeContent.Look.Freed => "\uE74D",     // delete
            NoticeContent.Look.Scanned => "\uEDA2",   // drive
            NoticeContent.Look.Warning => "\uE7BA",   // warning
            NoticeContent.Look.Update => "\uE896",    // download
            _ => "\uE946",                             // info
        };
        g.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 19, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return g;
    }

    static FrameworkElement DriveBar(string label, double fraction)
    {
        var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = Br(0xFFB4BAC6), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 28 });
        var track = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { Background = Br(0xFF282C35), CornerRadius = new CornerRadius(2.5) });
        var fill = new Border { CornerRadius = new CornerRadius(2.5), HorizontalAlignment = HorizontalAlignment.Left, Background = fraction >= 0.9 ? Br(0xFFFF5C6C) : Br(0xFF7B6CFF) };
        track.Children.Add(fill);
        track.SizeChanged += (s, e) => fill.Width = Math.Max(4, e.NewSize.Width * Math.Clamp(fraction, 0, 1));
        Grid.SetColumn(track, 1);
        g.Children.Add(track);
        return g;
    }

    static FrameworkElement Button(string text, bool primary, Action click)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 6, 14, 7), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand,
            Background = primary ? Br(0xFF7B6CFF) : Br(0xFF282C35),
            Child = new TextBlock { Text = text, FontSize = 12.5, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, Foreground = primary ? Brushes.White : Br(0xFFE7E9EE) },
        };
        b.MouseEnter += (s, e) => b.Background = primary ? Br(0xFF9084FF) : Br(0xFF333844);
        b.MouseLeave += (s, e) => b.Background = primary ? Br(0xFF7B6CFF) : Br(0xFF282C35);
        b.MouseLeftButtonUp += (s, e) => { e.Handled = true; click(); };
        return b;
    }

    static SolidColorBrush Br(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    public bool InApp => _inApp;
    public IntPtr Handle => _hwnd;

    // ---------------------------------------------------------------------
    // Win32

    const int GWL_EXSTYLE = -20, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
    const uint SWP_NOACTIVATE = 0x0010, SWP_NOSIZE_IF_SAME = 0;
    static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    public static int GetWindowLongPublic(IntPtr h) => GetWindowLong(h, GWL_EXSTYLE);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
}
