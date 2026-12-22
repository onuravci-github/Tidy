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

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
            _settings = Settings.Load();
            MacDisks.Setup();
            Dispatcher.UIThread.UnhandledException += (_, e) => { LogError(e.Exception); e.Handled = true; _ = _main?.Tell(Loc.T("app.error.title"), Loc.T("app.error.body") + "\n\n" + e.Exception.Message); };
            TaskScheduler.UnobservedTaskException += (_, e) => { LogError(e.Exception); e.SetObserved(); };
            life.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            bool hidden = life.Args?.Contains(AppPaths.ArgTray) == true;
            FirstRun();
            RegisterQuick();
            _main = new MainWindow(_settings);
            SetupMenus(life);
            if (!hidden) _main.Show();
            // started at login: leave the Mac alone for a moment
            DispatcherTimer.RunOnce(_main.Start, TimeSpan.FromSeconds(hidden ? 20 : 0.3));
            DispatcherTimer.RunOnce(() => _ = MacUpdate.Check(_settings, manual: false), TimeSpan.FromSeconds(hidden ? 60 : 8));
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
        // like on Windows: ready after every start, unless it was started from the download folder or the disk image
        if (!AppPaths.IsOverride && LoginItem.Installed) LoginItem.Set(true);
        _settings.Save();
    }

    void SetupMenus(IClassicDesktopStyleApplicationLifetime life)
    {
        NativeMenuItem I(string text, Action act) { var i = new NativeMenuItem(text); i.Click += (_, _) => act(); return i; }
        var menu = new NativeMenu();
        menu.Add(I(Loc.T("tray.menu.quick") + (QuickLabel != null ? "  " + QuickLabel : ""), ShowQuick));
        menu.Add(I(Loc.T("tray.menu.open"), _main.BringToFront));
        menu.Add(I(Loc.T("tray.menu.care"), () => { _main.BringToFront(); _main.ShowCare(null); }));
        menu.Add(I(Loc.T("tray.menu.settings"), () => { _main.BringToFront(); _main.ShowSettings(); }));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(I(Loc.T("tray.menu.exit"), Quit));
        using var s = AssetLoader.Open(new Uri("avares://Tidy/Assets/menubar.png"));
        var tray = new TrayIcon { Icon = new WindowIcon(s), ToolTipText = AppPaths.Name, Menu = menu };
        MacOSProperties.SetIsTemplateIcon(tray, true);
        if (!OperatingSystem.IsMacOS()) tray.Clicked += (_, _) => _main.BringToFront();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        life.Exit += (_, _) => tray.Dispose();
        // the app's own menu at the top left of the screen
        var app = new NativeMenu { I(Loc.T("tray.menu.settings"), () => { _main.BringToFront(); _main.ShowSettings(); }), I(Loc.T("settings.updates.check"), () => { _main.BringToFront(); _ = MacUpdate.Check(_settings, true); }) };
        NativeMenu.SetMenu(this, app);
    }

    public static readonly (string key, string label, uint code, uint mods)[] QuickKeys =
    {
        ("CtrlAltS", "⌃⌥S", 1, Hotkey.Control | Hotkey.Option), ("AltSpace", "⌥Space", 49, Hotkey.Option), ("CmdShiftSpace", "⇧⌘Space", 49, Hotkey.Command | Hotkey.Shift), ("", "", 0, 0),
    };

    public static void RegisterQuick()
    {
        Hotkey.Clear(); QuickLabel = null;
        var k = QuickKeys.FirstOrDefault(x => x.key == _settings.QuickKey);
        if (!string.IsNullOrEmpty(k.key) && Hotkey.Register(k.code, k.mods, ShowQuick)) QuickLabel = k.label;
    }

    public static void ShowQuick()
    {
        if (_quick is { IsVisible: true }) { _quick.Close(); return; }
        _quick = new QuickWindow(_main);
        _quick.Show(); _quick.Activate();
    }

    public static void Quit() { _main?.ReallyClose(); (Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(); }

    public static void LogError(Exception ex)
    {
        try { Directory.CreateDirectory(Settings.Dir); File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n"); } catch { }
    }
}
