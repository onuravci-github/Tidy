using System.Windows;
using System.Windows.Controls;
using Creaps.Updates;

namespace Tidy;

/// <summary>
/// Updates from GitHub Releases (the Creaps Installer does the download, the check and the install).
/// Only an installed copy checks: a dev build has no CreapsSetup.exe next to the exe, so the button is hidden.
/// The automatic check runs a few seconds after start, at most once a day (Settings → Updates).
/// </summary>
public partial class MainWindow
{
    InstalledApp _installed;
    NoticeContent _lastUpdateNotice;   // for tests
    bool _updateCheckRunning;

    void SetupUpdates()
    {
        _installed = UpdateCheck.FindInstalled(AppContext.BaseDirectory);
#if LOCAL_TESTS
        // tests point the check (and the installer started from here) at a local fake GitHub server
        var api = Environment.GetEnvironmentVariable("CREAPS_GITHUB_API");
        if (!string.IsNullOrEmpty(api)) { UpdateCheck.ApiBase = api; UpdateCheck.DownloadBase = api; }
#endif
        if (_installed == null) return;
        if (TestRun && !_startArgs.Contains("--updatecheck")) return;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(TestRun ? 1 : 8) };
        t.Tick += (s, e) => { t.Stop(); CheckForUpdates(manual: false); };
        t.Start();
    }

    /// <summary>Asks GitHub for the latest release on a background thread; manual = the user pressed the button.</summary>
    async void CheckForUpdates(bool manual, Action<string> report = null)
    {
        if (_installed == null || _updateCheckRunning) return;
        if (!manual && !UpdateCheck.ShouldCheckAutomatically(_settings.LastUpdateCheckUtc, _settings.CheckForUpdatesAutomatically)) return;
        _updateCheckRunning = true;
        report?.Invoke(Loc.T("update.checking"));
        UpdateInfo info;
        try { info = await Task.Run(() => UpdateCheck.CheckLatest(_installed)); }
        finally { _updateCheckRunning = false; }
        _settings.LastUpdateCheckUtc = DateTime.UtcNow;
        if (!TestRun) _settings.Save();
        App.LogError(new Exception("Update check: " + info.Status + " " + info.Message));   // English diagnostic line for error.log
        switch (info.Status)
        {
            case UpdateStatus.Available:
                report?.Invoke(Loc.F("update.ready", AppPaths.Name, info.Version));
                if (manual || info.Version != _settings.SkippedVersion) ShowUpdateNotice(info, manual);
                break;
            case UpdateStatus.UpToDate:
                report?.Invoke(Loc.T("update.uptodate"));
                break;
            default:
                // automatic checks stay silent when offline, rate-limited or the repo isn't there
                report?.Invoke(Loc.T("update.failed"));
                break;
        }
    }

    Notice ShowUpdateNotice(UpdateInfo info, bool manual)
    {
        var notes = info.Notes(Loc.Lang);
        var c = new NoticeContent
        {
            Kind = NoticeContent.Look.Update,
            Eyebrow = Loc.T("update.eyebrow"),
            Title = Loc.F("update.ready", AppPaths.Name, info.Version),
            NotesTitle = string.IsNullOrWhiteSpace(notes) ? "" : Loc.T("update.whatsnew"),
            Notes = notes ?? "",
            Seconds = 25,
            Click = () => BringToFront(false),
        };
        c.Actions.Add((Loc.T("update.update"), true, () =>
        {
            if (UpdateCheck.LaunchUpdate(_installed, info.Version, true)) Status.Text = Loc.F("update.starting", info.Version);
            else NotifyMessage(Loc.T("update.eyebrow"), Loc.T("update.launchfailed"), warning: true);
        }));
        c.Actions.Add((Loc.T("update.later"), false, () => { }));
        c.Actions.Add((Loc.T("update.skip"), false, () => { _settings.SkippedVersion = info.Version; if (!TestRun) _settings.Save(); }));
        _lastUpdateNotice = c;
        // a check the user asked for is shown even in quiet hours or with notifications off
        return Notice.Show(c, this, _settings.Notifications || manual, force: manual);
    }

    /// <summary>Settings → Updates: automatic check switch, version, and the "Check for updates" button.</summary>
    void AddUpdateSettings(StackPanel body)
    {
        body.Children.Add(Section(Loc.T("settings.updates.section")));
        body.Children.Add(Toggle(Loc.T("settings.updates.auto.title"), Loc.T("settings.updates.auto.desc"),
            _settings.CheckForUpdatesAutomatically, on => { _settings.CheckForUpdatesAutomatically = on; if (!TestRun) _settings.Save(); return true; }));
        var row = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var version = _installed?.Version ?? (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "");
        var note = new TextBlock { Text = Loc.F("settings.updates.version", AppPaths.Name, version) + (_installed == null ? "  ·  " + Loc.T("settings.updates.devbuild") : ""), Foreground = Res("TextDim"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        row.Children.Add(note);
        if (_installed != null)
        {
            var btn = new Button { Style = (Style)FindResource("GhostButton"), Content = Loc.T("settings.updates.check"), Height = 32, Padding = new Thickness(14, 0, 14, 0) };
            btn.Click += (s, e) => CheckForUpdates(manual: true, msg => note.Text = msg);
            Grid.SetColumn(btn, 1);
            row.Children.Add(btn);
        }
        body.Children.Add(row);
    }
}
