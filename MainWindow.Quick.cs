using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using Tidy.Care;

namespace Tidy;

/// <summary>
/// The small quick-search window (opened by a global hotkey such as Alt+S, at the bottom of the screen) and
/// the "Scan for viruses" item in the right-click menu.
/// </summary>
public partial class MainWindow
{
    QuickSearchWindow _quick;
    /// <summary>How long a hidden Alt+S window is kept for a quick reopen before it is closed and its memory returned.</summary>
    internal static TimeSpan QuickReleaseDelay = TimeSpan.FromSeconds(45);
    DispatcherTimer _quickRelease;
    string _quickDraft = "";

    /// <summary>The Alt+S window was hidden: after a while close it (its pictures and layout are ~100 MB) and trim.</summary>
    void QuickHidden()
    {
        _quickRelease ??= new DispatcherTimer();
        _quickRelease.Stop();
        _quickRelease.Interval = QuickReleaseDelay;
        _quickRelease.Tick -= QuickReleaseTick;
        _quickRelease.Tick += QuickReleaseTick;
        _quickRelease.Start();
    }

    void QuickReleaseTick(object s, EventArgs e)
    {
        _quickRelease.Stop();
        if (_quick == null || _quick.IsVisible) return;
        _quickDraft = _quick.Draft;
        _quick.Close();
        _quick = null;
        if (!IsVisible || WindowState == WindowState.Minimized) TrimMemory();
    }
    bool _quickOk;

    // key: internal key written to settings (not translated) · label: display name
    static (string key, string label, uint mods, uint vk)[] QuickKeys => new (string, string, uint, uint)[]
    {
        ("AltS", "Alt+S", TrayIcon.MOD_ALT, 0x53),
        ("AltQ", "Alt+Q", TrayIcon.MOD_ALT, 0x51),
        ("WinAltS", "Win+Alt+S", TrayIcon.MOD_WIN | TrayIcon.MOD_ALT, 0x53),
        ("", Loc.T("quick.key.off"), 0, 0),
    };

    IntPtr _quickLayout;   // the keyboard layout the label and the key code were read with
    DispatcherTimer _layoutWatch;

    /// <summary>The shortcut the settings ask for: a ready-made one, the user's own, or Alt+S if the saved value can't be used.</summary>
    (string key, string label, uint mods, uint vk) QuickKeyNow()
    {
        var saved = _settings.QuickKey ?? "";
        if (KeyCombo.Parse(saved) is KeyCombo c)
        {
            if (_quickLayout == IntPtr.Zero) _quickLayout = WinKeys.Layout;
            uint vk = WinKeys.Vk(c.Key, _quickLayout);
            if (vk != 0 && c.Refusal(WinKeys.Letter(c.Key, _quickLayout)) == null) return (saved, c.Label(WinKeys.Cap(c.Key, _quickLayout)), WinKeys.Mods(c.Mods), vk);
        }
        var k = QuickKeys.FirstOrDefault(q => q.key == saved);
        return k.label == null ? QuickKeys[0] : k;
    }

    /// <summary>Registers the quick-search hotkey according to the settings. False if another program has it.</summary>
    bool RegisterQuick(bool quiet = false)
    {
        if (_tray == null) { _quickOk = TestRun && QuickKeyNow().vk != 0; return true; }   // tests never register a real one
        _quickLayout = WinKeys.Layout;
        var k = QuickKeyNow();
        bool ok = _tray.RegisterQuickHotkey(k.mods, k.vk);
        _quickOk = ok && k.vk != 0;
        if (!ok && !quiet) NotifyMessage(Loc.T("notice.hotkey.title"), Loc.F("quick.key.taken", k.label), warning: true);
        _tray.SetTip(QuickKeyLabel() is string ql ? Loc.F("tray.tip.quick", ql) : _hotkeyOk ? Loc.T("tray.tip.hotkey") : AppPaths.Name);
        // an own shortcut belongs to a place on the keyboard: with another layout that place has another letter and code
        if (_layoutWatch == null) { _layoutWatch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) }; _layoutWatch.Tick += (_, _) => LayoutCheck(); }
        _layoutWatch.IsEnabled = KeyCombo.Parse(_settings.QuickKey) != null;
        return ok;
    }

    void LayoutCheck()
    {
        if (_recording || _tray == null || WinKeys.Layout == _quickLayout) return;
        var old = QuickKeyNow(); _quickLayout = WinKeys.Layout; var now = QuickKeyNow();
        if (now == old && _quickOk) return;
        RegisterQuick(quiet: true);
        UpdateLaunch();
        _showQuickKey?.Invoke();
    }

    /// <summary>Changes the shortcut and saves it. If another program has it nothing changes and the old one works on: false.</summary>
    bool ChooseQuick(string key)
    {
        var old = _settings.QuickKey;
        _settings.QuickKey = key;
        bool ok = RegisterQuick(quiet: true);
        if (!ok) { _settings.QuickKey = old; RegisterQuick(quiet: true); }
        else if (!TestRun) _settings.Save();
        UpdateLaunch();
        return ok;
    }

    /// <summary>Name of the active quick-search hotkey (null if none).</summary>
    string QuickKeyLabel() => _quickOk ? QuickKeyNow().label : null;

    void ShowQuickSearch()
    {
        if (_quick == null)
        {
            _quick = new QuickSearchWindow
            {
                Index = () => _index,
                Ready = () => _indexReady,
                Recent = () => _settings.Favored,
                Open = (n, q) => { RememberQuick(n, q); FileOps.Open(n.FullPath); },
                Reveal = (n, q) => { RememberQuick(n, q); FileOps.ShowInExplorer(n.FullPath); },
                RecentQueries = () => _settings.Recent,
                Pins = () => _settings.QuickPins ??= Settings.DefaultQuickPins(),
                PinsChanged = () => { if (!TestRun) _settings.Save(); },
                LaunchApp = (a, q, mode) =>
                {
                    bool ok = mode == 0 ? AppIndex.Open(a) : AppIndex.Launch(a, admin: mode == 2);
                    if (!ok && mode != 2) Status.Text = Loc.F("quick.app.failed", a.Name); // declining the admin prompt is not an error
                    if (TestRun) return;
                    if (!string.IsNullOrWhiteSpace(q)) _settings.AddRecent(q);
                    if (!a.Id.StartsWith("run:", StringComparison.Ordinal)) _settings.AddFavored(a.Key);   // typed paths/commands are not remembered as apps
                    _settings.Save();
                },
                ClearHistory = () =>
                {
                    _settings.Recent.Clear();
                    _settings.Favored.Clear();
                    _index.Favored.Clear();
                    if (!TestRun) _settings.Save();
                },
                RememberQuery = q => { if (TestRun) return; _settings.AddRecent(q); _settings.Save(); },
                ShowInMap = n => { _openedByHotkey = false; BringToFront(false); ShowInMap(n); },
                VirusScan = n => { _openedByHotkey = false; BringToFront(false); VirusScan(n); },
                Draft = _quickDraft,
                OpenFull = (q, kind) =>
                {
                    _openedByHotkey = true;
                    BringToFront(true);
                    foreach (var rb in KindChips.Children.OfType<RadioButton>()) if ((string)rb.Tag == kind.ToString()) rb.IsChecked = true;
                    SearchBox.Text = q;
                    SearchBox.CaretIndex = q.Length;
                },
            };
        }
        _quickRelease?.Stop();
        _quick.IsVisibleChanged -= QuickVisibleChanged;
        _quick.IsVisibleChanged += QuickVisibleChanged;
        // refresh the index if it got dirty while in the tray (results come instantly from the old index, then update)
        if (_indexDirty && _drives.All(d => d.Scanner == null)) RebuildIndex(rerun: false);
        // app list (refreshed every 10 minutes to pick up newly installed programs)
        AppIndex.Refresh(TimeSpan.FromMinutes(10), () => _quick?.Refresh());
        _quick.Toggle();
    }

    void QuickVisibleChanged(object s, DependencyPropertyChangedEventArgs e) { if (!(bool)e.NewValue) QuickHidden(); else _quickRelease?.Stop(); }

    void RememberQuick(Node n, string q)
    {
        if (TestRun) return;
        _settings.AddRecent(q);
        var p = n.FullPath;
        _settings.AddFavored(p);
        _index.Favored.Add(p);
        _settings.Save();
    }

    /// <summary>Quick-search hotkey choice for the settings menu.</summary>
    MenuItem QuickKeyMenu()
    {
        var mi = new MenuItem { Header = Loc.T("quick.menu.hotkey"), Icon = new TextBlock { Text = "\uE765", FontFamily = (System.Windows.Media.FontFamily)FindResource("Icons"), FontSize = 13 } };
        foreach (var k in QuickKeys)
        {
            var key = k.key;
            string label = k.key == "AltS" ? Loc.F("quick.menu.alts", k.label) : k.label;
            mi.Items.Add(MI(label, (_settings.QuickKey ?? "") == key ? "\uE73E" : "", () =>
            {
                _settings.QuickKey = key;
                if (!TestRun) _settings.Save();
                RegisterQuick();
                UpdateLaunch();
            }));
        }
        return mi;
    }

    // ---------- virus scan (right-click) ----------

    CancellationTokenSource _scanCts;

    async void VirusScan(Node n)
    {
        if (_scanCts != null) { Status.Text = Loc.T("quick.scan.busy"); return; }
        var path = n.FullPath;
        _scanCts = new CancellationTokenSource();
        Status.Text = Loc.F("quick.scan.running", path);
        try
        {
            var (code, summary) = await SecurityEngine.ScanPathAsync(path, _scanCts.Token);
            Status.Text = summary;
            if (code == 2) Dialog.Info(this, Loc.T("quick.scan.threat.title"), summary + "\n\n" + Loc.T("quick.scan.threat.more"));
            else if (code != 0) Dialog.Info(this, Loc.T("quick.scan.failed.title"), summary);
            else Dialog.Info(this, Loc.T("quick.scan.clean.title"), summary);
        }
        catch (OperationCanceledException) { Status.Text = Loc.T("quick.scan.stopped"); }
        catch (Exception ex) { Status.Text = Loc.F("quick.scan.error", ex.Message); }
        finally { _scanCts = null; }
    }
}

public partial class MainWindow
{
    /// <summary>In the main search, apps whose name matches (Paint, Calculator…) shown next to the results header: click to open.</summary>
    void ShowAppMatches(string text)
    {
        AppPanel.Children.Clear();
        var fav = _settings.Favored.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var apps = AppIndex.Search(text, 3, fav);
        if (apps.Count == 0) { AppPanel.Visibility = Visibility.Collapsed; return; }
        AppPanel.Children.Add(new TextBlock { Text = Loc.T("quick.apps.label"), Foreground = (System.Windows.Media.Brush)FindResource("TextFaint"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        foreach (var (a, _, _, _) in apps)
        {
            var img = new Image { Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(img, System.Windows.Media.BitmapScalingMode.HighQuality);
            var c = Thumbs.Cached(a.IconSource, 64, false);
            if (c != null) img.Source = c.Image; else Thumbs.Request(a.IconSource, 64, 64, false, p => img.Source = p.Image);
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(img);
            sp.Children.Add(new TextBlock { Text = a.Name, VerticalAlignment = VerticalAlignment.Center });
            if (a.Running) sp.Children.Add(new TextBlock { Text = " · " + Loc.T("quick.app.running"), Foreground = (System.Windows.Media.Brush)FindResource("TextFaint"), VerticalAlignment = VerticalAlignment.Center });
            var b = new Button { Content = sp, Height = 28, Padding = new Thickness(8, 0, 12, 0), Margin = new Thickness(0, 0, 6, 0), FontSize = 12.5,
                ToolTip = (a.Running ? Loc.F("quick.app.tip.running", a.Kind) : a.Kind) + "\n" + (a.ExePath ?? a.Target ?? Loc.F("quick.app.store", a.Name)) };
            var app = a;
            b.Click += (s, e) =>
            {
                if (!AppIndex.Open(app)) { Status.Text = Loc.F("quick.app.failed", app.Name); return; }
                if (TestRun) return;
                _settings.AddFavored(app.Key);
                _settings.Save();
            };
            AppPanel.Children.Add(b);
        }
        AppPanel.Visibility = Visibility.Visible;
    }
}
