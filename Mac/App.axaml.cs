using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Tidy;

public partial class App : Application
{
    static MainWindow _main;
    static QuickWindow _quick;
    static Settings _settings;
    public static new App Current => (App)Application.Current;
    public static MainWindow Main => _main;

    /// <summary>The working quick search shortcut ("⌃⌥S"), or null.</summary>
    public static string QuickLabel { get; private set; }

    static uint _quickCode;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // the app's own menu at the top left of the screen. Avalonia looks for it only once, right after this method;
        // later it would show its "About Avalonia" menu instead, and this one must never be replaced by another object
        NativeMenu.SetMenu(this, new NativeMenu { Item(Loc.T("tray.menu.settings"), OpenSettings), Item(Loc.T("settings.updates.check"), CheckForUpdates) });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
            _settings = Settings.Load();
            MacDisks.Setup();
            Dispatcher.UIThread.UnhandledException += (_, e) => { LogError(e.Exception); e.Handled = true; _ = _main?.Tell(Loc.T("app.error.title"), Loc.T("app.error.body") + "\n\n" + e.Exception.Message); };
            TaskScheduler.UnobservedTaskException += (_, e) => { LogError(e.Exception); e.SetObserved(); };
            life.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // ⌘Q, the Dock and logging out (Avalonia can't tell them apart on a Mac): during a move Tidy asks first, like Quit in its own menus
            life.ShutdownRequested += (_, e) => { if (_main is { Moving: true }) { e.Cancel = true; Quit(); } };
            bool hidden = life.Args?.Contains(AppPaths.ArgTray) == true;
            FirstRun();
            LoginItem.AtStart();
            MacUpdate.AtStart();
            RegisterQuick();
            // another keyboard layout may have the letter of the shortcut on another key
            MacNative.WatchKeyboardLayout(() => { if (_settings.QuickKey == "CtrlAltS" && QuickCode(QuickKeys[0]) != _quickCode) RegisterQuick(); });
            _main = new MainWindow(_settings);
            SetupMenus(life);
            if (!hidden) _main.Show();
            // started at login: leave the Mac alone for a moment
            DispatcherTimer.RunOnce(_main.Start, TimeSpan.FromSeconds(hidden ? 20 : 0.3));
            if (!hidden) DispatcherTimer.RunOnce(CheckPendingUpdate, TimeSpan.FromSeconds(1.5));
            DispatcherTimer.RunOnce(() => _ = MacUpdate.Check(_settings, manual: false), TimeSpan.FromSeconds(hidden ? 60 : 8));
            // Tidy can run for weeks; Check itself asks GitHub at most once a day (this constructor starts the timer)
            _ = new DispatcherTimer(TimeSpan.FromHours(3), DispatcherPriority.Background, (_, _) => _ = MacUpdate.Check(_settings, manual: false));
            // a second start (another copy, "open -n") brings up this one
            OneInstance.Watch(_main.BringToFront);
            // a click on the Dock icon while the window is hidden
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime act) act.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) _main.BringToFront(); };
        }
        base.OnFrameworkInitializationCompleted();
    }

    static void FirstRun()
    {
        if (!_settings.IsNew) return;
        _settings.QuickKey = "CtrlAltS";
        _settings.Tray = true;
        _settings.Save();
    }

    static NativeMenuItem Item(string text, Action act) { var i = new NativeMenuItem(text); i.Click += (_, _) => act(); return i; }

    static void OpenSettings() { _main.BringToFront(); _main.ShowSettings(); }

    /// <summary>From the app menu: always ends with an answer on the screen.</summary>
    static async void CheckForUpdates()
    {
        var check = MacUpdate.Check(_settings, true, _main.SetStatus);
        _main.BringToFront();
        if (await check is string answer) await _main.Tell(Loc.T("settings.updates.section"), answer);
        CheckPendingUpdate();
    }

    /// <summary>Asks what had to wait until the window is open (a new version, a failed update…). MainWindow.BringToFront calls this.</summary>
    public static void CheckPendingUpdate() => Dispatcher.UIThread.Post(() => { if (_settings != null) _ = MacUpdate.ShowPending(_settings); });

    void SetupMenus(IClassicDesktopStyleApplicationLifetime life)
    {
        var menu = new NativeMenu();
        menu.Add(Item(Loc.T("tray.menu.quick") + (QuickLabel != null ? "  " + QuickLabel : ""), ShowQuick));
        menu.Add(Item(Loc.T("tray.menu.open"), _main.BringToFront));
        menu.Add(Item(Loc.T("tray.menu.care"), () => { _main.BringToFront(); _main.ShowCare(null); }));
        menu.Add(Item(Loc.T("tray.menu.settings"), OpenSettings));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item(Loc.T("tray.menu.exit"), Quit));
        using var s = AssetLoader.Open(new Uri("avares://Tidy/Assets/menubar.png"));
        var tray = new TrayIcon { Icon = new WindowIcon(s), ToolTipText = AppPaths.Name, Menu = menu };
        MacOSProperties.SetIsTemplateIcon(tray, true);
        if (!OperatingSystem.IsMacOS()) tray.Clicked += (_, _) => _main.BringToFront();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        life.Exit += (_, _) => tray.Dispose();
    }

    public static readonly (string key, string label, uint code, uint mods)[] QuickKeys =
    {
        ("CtrlAltS", "⌃⌥S", 1, Hotkey.Control | Hotkey.Option), ("AltSpace", "⌥Space", 49, Hotkey.Option), ("CmdShiftSpace", "⇧⌘Space", 49, Hotkey.Command | Hotkey.Shift), ("", "", 0, 0),
    };

    /// <summary>The key for S as the current keyboard layout has it; Space is in the same place everywhere.</summary>
    static uint QuickCode((string key, string label, uint code, uint mods) k) => k.key == "CtrlAltS" ? MacNative.KeyCode('s', k.code) : k.code;

    public static void RegisterQuick()
    {
        Hotkey.Clear(); QuickLabel = null;
        var k = QuickKeys.FirstOrDefault(x => x.key == _settings.QuickKey);
        if (!string.IsNullOrEmpty(k.key) && Hotkey.Register(_quickCode = QuickCode(k), k.mods, ShowQuick)) QuickLabel = k.label;
    }

    public static void ShowQuick()
    {
        if (_quick is { IsVisible: true }) { _quick.Close(); return; }
        _quick = new QuickWindow(_main);
        _quick.Show(); _quick.Activate();
    }

    static bool _quitting;

    /// <summary>Quits. While files are being moved to another disk it asks first, and then waits until the half copy is gone.</summary>
    public static async void Quit()
    {
        if (_main is { Moving: true })
        {
            if (_quitting) { _main.BringToFront(); return; }   // the question is already there, or the move is being cancelled
            _quitting = true;
            try { if (!await _main.EndMove()) return; } finally { _quitting = false; }
        }
        _main?.ReallyClose(); (Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    public static void LogError(Exception ex)
    {
        try { Directory.CreateDirectory(Settings.Dir); File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n"); } catch { }
    }
}
