using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Creaps.Updates;

namespace Tidy;

/// <summary>
/// Settings → Creaps: open / install Creaps Hub, send feedback (a ready mail draft), and "Buy me a coffee"
/// (designed and wired, but hidden while CreapsLinks.CoffeeEnabled is false). The tray menu also has a Creaps Hub item.
/// </summary>
public partial class MainWindow
{
    bool _hubInstalling;
    string _hubProgress;        // "Installing… 42%" while the Hub downloads
    Action _hubChanged;         // repaints the Hub button of the open Settings page (if any)

    /// <summary>Tidy's version: the installed one, or the exe's own for a dev build.</summary>
    string AppVersion => _installed?.Version ?? (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "");

    void AddCreapsSettings(StackPanel body)
    {
        body.Children.Add(Section(Loc.T("settings.creaps.section")));
        body.Children.Add(new TextBlock { Text = Loc.T("settings.creaps.desc"), Foreground = Res("TextDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var wp = new WrapPanel();

        // Creaps Hub: open it, or install it
        var hubLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var hub = CreapsButton("\uECA5", hubLabel, Res("AccentHover"));
        void PaintHub()
        {
            hubLabel.Text = _hubInstalling ? (_hubProgress ?? Loc.T("creaps.hub.installing"))
                : CreapsLinks.HubInstalled ? Loc.T("creaps.hub.open") : Loc.T("creaps.hub.install");
            hub.IsEnabled = !_hubInstalling;
            hub.ToolTip = CreapsLinks.HubInstalled ? Loc.T("creaps.hub.open.tip") : Loc.T("creaps.hub.install.tip");
        }
        PaintHub();
        _hubChanged = PaintHub;
        hub.Click += (s, e) => HubClicked();
        wp.Children.Add(hub);

        // feedback: the mail app if there is one, otherwise Gmail in the browser
        var fb = CreapsButton("\uE715", new TextBlock { Text = Loc.T("creaps.feedback"), VerticalAlignment = VerticalAlignment.Center }, Res("AccentHover"));
        fb.ToolTip = Loc.F("creaps.feedback.tip", CreapsLinks.FeedbackAddress);
        fb.Click += (s, e) => SendFeedback();
        wp.Children.Add(fb);

        // buy me a coffee: warm and small; hidden until the account exists (CreapsLinks.CoffeeEnabled)
        var coffee = CreapsButton("\uEC32", new TextBlock { Text = Loc.T("creaps.coffee"), VerticalAlignment = VerticalAlignment.Center }, Freeze(Color.FromRgb(0xFF, 0xC2, 0x7A)));
        coffee.Background = Freeze(Color.FromRgb(0x33, 0x27, 0x1C));
        coffee.BorderBrush = Freeze(Color.FromRgb(0x5A, 0x41, 0x2A));
        coffee.Foreground = Freeze(Color.FromRgb(0xFF, 0xDD, 0xB3));
        coffee.ToolTip = Loc.T("creaps.coffee.tip");
        coffee.Visibility = CreapsLinks.CoffeeEnabled && !string.IsNullOrEmpty(CreapsLinks.CoffeeUrl) ? Visibility.Visible : Visibility.Collapsed;
#if LOCAL_TESTS
        if (_startArgs.Contains("--showcoffee")) coffee.Visibility = Visibility.Visible;   // screenshot check of its design
#endif
        coffee.Click += (s, e) => { if (!string.IsNullOrEmpty(CreapsLinks.CoffeeUrl)) CreapsLinks.OpenUrl(CreapsLinks.CoffeeUrl); };
        wp.Children.Add(coffee);

        body.Children.Add(wp);
    }

    static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>A small rounded button with a glyph and a label (the default button look).</summary>
    Button CreapsButton(string glyph, TextBlock label, Brush glyphBrush)
    {
        var b = new Button { Height = 32, Padding = new Thickness(12, 0, 14, 0), Margin = new Thickness(0, 0, 8, 8) };
        b.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13, Foreground = glyphBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, label },
        };
        return b;
    }

    /// <summary>Tray menu and Settings: open the Hub if it is installed, otherwise download and install it.</summary>
    void HubClicked()
    {
        if (CreapsLinks.HubInstalled)
        {
            if (!CreapsLinks.OpenHub()) NotifyMessage(Loc.T("creaps.hub.title"), Loc.T("creaps.hub.openfailed"), warning: true);
            return;
        }
        InstallHub();
    }

    async void InstallHub()
    {
        if (_hubInstalling || TestRun) return;
        _hubInstalling = true; _hubProgress = null;
        _hubChanged?.Invoke();
        string ua = "Creaps-" + AppPaths.Name + "/" + AppVersion;
        int lastPct = -1;
        string err;
        try
        {
            err = await Task.Run(() => CreapsLinks.InstallHub(ua, (got, total) =>
            {
                int pct = total > 0 ? (int)(got * 100 / total) : -1;
                if (pct == lastPct) return;
                lastPct = pct;
                Dispatcher.BeginInvoke(() => { _hubProgress = pct >= 0 ? Loc.F("creaps.hub.progress", pct) : null; _hubChanged?.Invoke(); });
            }, null));
        }
        catch (Exception ex) { err = ex.Message; }
        _hubInstalling = false; _hubProgress = null;
        if (err != null)
        {
            App.LogError(new Exception("Creaps Hub install failed: " + err));   // English diagnostic line for error.log
            if (IsVisible) Dialog.Info(this, Loc.T("creaps.hub.failed.title"), Loc.T("creaps.hub.failed.message"));
            else NotifyMessage(Loc.T("creaps.hub.failed.title"), Loc.T("creaps.hub.failed.message"), warning: true);
        }
        else Status.Text = Loc.T("creaps.hub.done");
        _hubChanged?.Invoke();
    }

    /// <summary>Opens a feedback mail draft to Creaps (app, version, Windows and language filled in).</summary>
    void SendFeedback()
    {
        string v = AppVersion;
        bool tr = Loc.IsTr;
        bool ok = CreapsLinks.HasMailApp()
            ? CreapsLinks.OpenUrl(CreapsLinks.FeedbackMailto(AppPaths.Name, v, tr)) || CreapsLinks.OpenUrl(CreapsLinks.FeedbackGmailUrl(AppPaths.Name, v, tr))
            : CreapsLinks.OpenUrl(CreapsLinks.FeedbackGmailUrl(AppPaths.Name, v, tr));
        if (!ok) Dialog.Info(this, Loc.T("creaps.feedback"), Loc.F("creaps.feedback.failed", CreapsLinks.FeedbackAddress));
    }
}
