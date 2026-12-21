using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Tidy;

/// <summary>
/// Settings panel (⚙): a page that opens in the middle of the window and clearly shows the state of every setting.
/// Language · start with Windows · run in the tray · quick-search hotkey · memory usage.
/// </summary>
public partial class MainWindow
{
    Grid _settingsOverlay;

    void ShowSettings()
    {
        if (_settingsOverlay != null) { Root.Children.Remove(_settingsOverlay); _settingsOverlay = null; }
        var ov = new Grid { Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)) };
        Grid.SetRowSpan(ov, 3);
        ov.MouseLeftButtonDown += (s, e) => { if (e.OriginalSource == ov) CloseSettings(); };

        var card = new Border
        {
            Background = Res("Bg1"), BorderBrush = Res("Bg4"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Width = 640, MaxHeight = 720, Padding = new Thickness(28, 22, 28, 22), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // header
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = Loc.T("settings.title"), FontSize = 19, FontWeight = FontWeights.SemiBold });
        var close = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE711", FontSize = 11, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Right, ToolTip = Loc.T("settings.close.tip") };
        close.Click += (s, e) => CloseSettings();
        head.Children.Add(close);
        root.Children.Add(head);

        var body = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };

        // --- language (each language is listed by its own name, read from its own strings file; the change applies after a restart) ---
        body.Children.Add(Section(Loc.T("settings.language.section")));
        body.Children.Add(Choices(new[] { ("en", NativeName("en")), ("tr", NativeName("tr")) }, Loc.Lang, lang =>
        {
            _settings.Language = lang;
            if (!TestRun) _settings.Save();
            if (lang == Loc.Lang) return; // already running in this language
            if (Dialog.Ask(this, Loc.T("settings.language.restart.title"), Loc.T("settings.language.restart.message"), Loc.T("settings.language.restart.ok"), false) && !TestRun)
            {
                App.Restart();
                ExitApp();
            }
        }));

        // --- startup and tray ---
        body.Children.Add(Section(Loc.T("settings.startup.section")));
        body.Children.Add(Toggle(Loc.T("settings.startup.title"), Loc.T("settings.startup.desc"),
            TrayIcon.StartsWithWindows, on =>
            {
                if (!TrayIcon.SetStartWithWindows(on)) { Dialog.Info(this, Loc.T("settings.startup.failed.title"), Loc.T("settings.startup.failed.message")); return false; }
                Status.Text = on ? Loc.T("settings.startup.on") : Loc.T("settings.startup.off");
                return true;
            }));
        body.Children.Add(Toggle(Loc.T("settings.tray.title"), Loc.T("settings.tray.desc"),
            _settings.Tray, on => { _settings.Tray = on; if (!TestRun) _settings.Save(); return true; }));

        // --- notifications ---
        body.Children.Add(Section(Loc.T("settings.notifications.section")));
        body.Children.Add(Toggle(Loc.T("settings.notifications.title"), Loc.T("settings.notifications.desc"),
            _settings.Notifications, on => { _settings.Notifications = on; if (!TestRun) _settings.Save(); if (!on) Notice.CloseAll(); return true; }));

        AddUpdateSettings(body);
        AddCreapsSettings(body);

        // --- quick-search hotkey ---
        body.Children.Add(Section(Loc.T("settings.hotkey.section")));
        var keyNote = new TextBlock { Foreground = Res("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        void KeyNote()
        {
            var lbl = QuickKeyLabel();
            keyNote.Text = (_settings.QuickKey ?? "") == "" ? Loc.T("settings.hotkey.off")
                : lbl != null ? Loc.F("settings.hotkey.active", lbl)
                : Loc.T("settings.hotkey.taken");
            keyNote.Foreground = (_settings.QuickKey ?? "") != "" && lbl == null ? Res("Io") : Res("TextDim");
        }
        body.Children.Add(Choices(QuickKeys.Select(k => (k.key, k.label)).ToArray(), _settings.QuickKey ?? "", key =>
        {
            _settings.QuickKey = key;
            if (!TestRun) _settings.Save();
            RegisterQuick();
            UpdateLaunch();
            KeyNote();
        }));
        KeyNote();
        body.Children.Add(keyNote);
        body.Children.Add(new TextBlock { Text = Loc.T("settings.hotkey.note"), Foreground = Res("TextFaint"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

        // --- memory ---
        body.Children.Add(Section(Loc.T("settings.memory.section")));
        body.Children.Add(new TextBlock { Text = Loc.T("settings.memory.desc"), Foreground = Res("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        body.Children.Add(Choices(new[] { ("0", Loc.T("settings.memory.off")), ("10", "10 KB · ~340 MB"), ("25", "25 KB · ~300 MB"), ("50", "50 KB · ~280 MB") },
            _settings.SmallFileKB.ToString(), v => SetSmallLimit(int.Parse(v))));
        body.Children.Add(new TextBlock { Text = Loc.T("settings.memory.note"), Foreground = Res("TextFaint"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });

        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };
        Grid.SetRow(sv, 1);
        root.Children.Add(sv);

        // bottom buttons
        var foot = new Grid { Margin = new Thickness(0, 20, 0, 0) };
        var quit = new Button { Style = (Style)FindResource("GhostButton"), Height = 34, Padding = new Thickness(12, 0, 12, 0), HorizontalAlignment = HorizontalAlignment.Left };
        quit.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "\uE7E8", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13, Foreground = Res("Danger"), VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = Loc.T("settings.quit"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } };
        quit.Click += (s, e) => ExitApp();
        foot.Children.Add(quit);
        var ok = new Button { Style = (Style)FindResource("AccentButton"), Content = Loc.T("settings.ok"), Height = 34, MinWidth = 110, HorizontalAlignment = HorizontalAlignment.Right };
        ok.Click += (s, e) => CloseSettings();
        foot.Children.Add(ok);
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        card.Child = root;
        ov.Children.Add(card);
        ov.PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { CloseSettings(); e.Handled = true; } };
        Root.Children.Add(ov);
        _settingsOverlay = ov;
        ok.Focus();
    }

    void CloseSettings()
    {
        if (_settingsOverlay == null) return;
        Root.Children.Remove(_settingsOverlay);
        _settingsOverlay = null;
    }

    /// <summary>A language's name in that language ("English", and the Turkish name for "tr").</summary>
    static string NativeName(string lang) => Loc.All(lang).TryGetValue("settings.language.native", out var n) ? n : lang;

    TextBlock Section(string t) => new() { Text = Loc.Upper(t), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Res("TextFaint"), Margin = new Thickness(0, 18, 0, 10) };

    /// <summary>A row with an on/off switch. If set returns false, the switch reverts to its previous state.</summary>
    FrameworkElement Toggle(string title, string desc, bool value, Func<bool, bool> set)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sp = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13.5 });
        sp.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = Res("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        g.Children.Add(sp);
        var state = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var cb = new CheckBox { IsChecked = value, VerticalAlignment = VerticalAlignment.Center, Focusable = true };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(state); right.Children.Add(cb);
        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        void Show(bool on) { state.Text = on ? Loc.T("settings.toggle.on") : Loc.T("settings.toggle.off"); state.Foreground = on ? Res("Music") : Res("TextFaint"); }
        Show(value);
        bool busy = false;
        void Flip(bool on)
        {
            if (busy) return;
            busy = true;
            bool ok = set(on);
            cb.IsChecked = ok ? on : !on;
            Show(cb.IsChecked == true);
            busy = false;
        }
        cb.Click += (s, e) => Flip(cb.IsChecked == true);
        g.MouseLeftButtonUp += (s, e) => { if (e.OriginalSource is DependencyObject d && IsInside(d, cb)) return; Flip(cb.IsChecked != true); };
        return g;
    }

    static bool IsInside(DependencyObject d, DependencyObject target)
    {
        for (var x = d; x != null; x = VisualTreeHelper.GetParent(x)) if (x == target) return true;
        return false;
    }

    /// <summary>Single-choice button group: the selected one is highlighted.</summary>
    FrameworkElement Choices((string key, string label)[] items, string current, Action<string> pick)
    {
        var wp = new WrapPanel();
        var buttons = new List<(Border b, TextBlock t, string key)>();
        void Paint(string sel)
        {
            foreach (var (b, t, k) in buttons)
            {
                bool on = k == sel;
                b.Background = on ? Res("AccentSoft") : Res("Bg2");
                b.BorderBrush = on ? Res("Accent") : Res("Bg4");
                t.Foreground = on ? Res("Text") : Res("TextDim");
                ((TextBlock)((StackPanel)b.Child).Children[0]).Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        foreach (var (key, label) in items)
        {
            var tick = new TextBlock { Text = "\uE73E", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 11, Foreground = Res("AccentHover"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var t = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            var b = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 7, 14, 7), Margin = new Thickness(0, 0, 8, 8), Cursor = Cursors.Hand,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { tick, t } },
            };
            var k = key;
            b.MouseLeftButtonUp += (s, e) => { if (k == current) return; current = k; Paint(k); pick(k); };
            b.MouseEnter += (s, e) => { if (k != current) b.Background = Res("Bg3"); };
            b.MouseLeave += (s, e) => { if (k != current) b.Background = Res("Bg2"); };
            buttons.Add((b, t, key));
            wp.Children.Add(b);
        }
        Paint(current);
        return wp;
    }
}
