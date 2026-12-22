using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Creaps.Updates;

namespace Tidy;

/// <summary>Tray icon, global search hotkey (Ctrl+Shift+Space), start with Windows.</summary>
public partial class MainWindow
{
    TrayIcon _tray;
    bool _hotkeyOk;
    bool _reallyExit;
    bool _openedByHotkey;     // window was opened by the hotkey: Esc or opening a file sends it back to the tray
    bool _started;

#if LOCAL_TESTS
    bool TestRun => _startArgs.Any(x => x.StartsWith("--shot="));
#else
    bool TestRun => false;
#endif

    void SetupTray()
    {
        BtnSettings.Click += (s, e) => ShowSettings();
        if (TestRun) return;
        try
        {
            _tray = new TrayIcon(AppPaths.Name);
            _tray.Click += () => { _openedByHotkey = false; BringToFront(false); };
            _tray.MenuRequested += ShowTrayMenu;
            _tray.HotkeyPressed += OnHotkey;
            _hotkeyOk = _tray.RegisterHotkey(TrayIcon.MOD_CONTROL | TrayIcon.MOD_SHIFT, 0x20 /* Space */);
            _tray.QuickHotkeyPressed += ShowQuickSearch;
            RegisterQuick();
        }
        catch { _tray = null; }
        Closed += (s, e) => { _tray?.Dispose(); _tray = null; };
        Closed += (s, e) => Notice.CloseAll();   // an open card must not keep the app alive
    }

    /// <summary>
    /// The very first run (no settings file yet): "Start with Windows" is turned on (the Run value starts Tidy hidden in
    /// the tray with --tray) and closing the window keeps Tidy in the tray. A saved choice of an existing user is never
    /// changed: once the settings file is written this does nothing.
    /// </summary>
    void ApplyFirstRunDefaults()
    {
        if (!_settings.IsNew || TestRun || AppPaths.IsOverride) return;
        _settings.Tray = true;
        if (!TrayIcon.StartsWithWindows) TrayIcon.SetStartWithWindows(true);
        _settings.Save();   // the file exists from now on, so this runs only once
    }

    /// <summary>Start without showing the window (--tray, at Windows startup).</summary>
    public void StartHidden()
    {
        new WindowInteropHelper(this).EnsureHandle();
        EnsureStarted();
    }

    void EnsureStarted()
    {
        if (_started) return;
        _started = true;
        Start();
    }

    void OnHotkey()
    {
        if (_recording) { SayRecording(Loc.F("quick.own.no.tidy", "Ctrl+Shift+Space")); return; }
        // pressed again while open and in front: hide
        if (IsVisible && IsActive && WindowState != WindowState.Minimized && SearchView.Visibility == Visibility.Visible && _settings.Tray)
        { HideToTray(); return; }
        _openedByHotkey = true;
        BringToFront(true);
    }

    void HideToTray()
    {
        _openedByHotkey = false;
        if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; }
        _settings.Maximized = WindowState == WindowState.Maximized;
        _settings.Save();
        Hide();
    }

    /// <summary>Really closes the app (also leaves the tray).</summary>
    /// <summary>Exits for real (settings saved, tray icon removed); used by --quit.</summary>
    public void Quit() => ExitApp();

    void ExitApp()
    {
        _reallyExit = true;
        Notice.CloseAll();
        try { Care.SecurityEngine.StopOwnScans(); } catch { } // don't leave a half-finished Defender scan behind
        try { _quick?.Close(); } catch { }
        Close();
        _tray?.Dispose(); _tray = null;
        Application.Current.Shutdown();
    }

    void ShowTrayMenu()
    {
        var m = BuildSettingsMenu(true);
        m.Placement = PlacementMode.MousePoint;
        m.Opened += (s, e) =>
        {
            // bring the menu to the foreground so a click outside it can close it
            if (PresentationSource.FromVisual(m) is HwndSource hs) TrayIcon.SetForegroundWindow(hs.Handle);
        };
        m.IsOpen = true;
    }

    /// <summary>The tray icon's right-click menu (settings now live in the ⚙ panel).</summary>
    ContextMenu BuildSettingsMenu(bool fromTray)
    {
        var m = new ContextMenu();
        m.Items.Add(MI(Loc.T("tray.menu.quick"), "\uE721", ShowQuickSearch, QuickKeyLabel()));
        m.Items.Add(MI(Loc.T("tray.menu.shortcut"), "\uE765", ShowQuickKeySettings));
        m.Items.Add(MI(Loc.T("tray.menu.open"), "\uEDA2", () => { _openedByHotkey = false; BringToFront(false); }));
        m.Items.Add(MI(Loc.T("tray.menu.care"), "\uE90F", () => { _openedByHotkey = false; BringToFront(false); ShowCareMode(null); }));
        m.Items.Add(MI(Loc.T("tray.menu.settings"), "\uE713", () => { _openedByHotkey = false; BringToFront(false); ShowSettings(); }));
        m.Items.Add(new Separator());
        m.Items.Add(MI(CreapsLinks.HubInstalled ? Loc.T("tray.menu.hub") : Loc.T("tray.menu.hub.install"), "\uECA5", HubClicked));
        m.Items.Add(new Separator());
        m.Items.Add(MI(Loc.T("tray.menu.exit"), "\uE7E8", ExitApp));
        return m;
    }

    /// <summary>Changes the small-file limit and rescans the drives.</summary>
    async void SetSmallLimit(int kb)
    {
        if (_settings.SmallFileKB == kb) return;
        _settings.SmallFileKB = kb; _settings.Save();
        Scanner.SmallLimit = kb * 1024;
        Status.Text = Loc.T("tray.memory.rescan");
        foreach (var d in _drives.Where(d => d.Node != null).ToList()) await ScanDrive(d);
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }
}
