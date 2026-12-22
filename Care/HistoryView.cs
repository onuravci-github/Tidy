using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Tidy.Care;

/// <summary>List of every change made by the care tools; undoable ones can be undone with one click.</summary>
public sealed class HistoryView : UserControl
{
    readonly ICareHost _host;
    readonly StackPanel _list = new();
    readonly TextBlock _empty;

    static Brush B(string k) => (Brush)Application.Current.FindResource(k);

    public HistoryView(ICareHost host)
    {
        _host = host;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new StackPanel { Margin = new Thickness(2, 4, 0, 12) };
        head.Children.Add(new TextBlock { Text = Loc.T("care.history.title"), FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock { Text = Loc.T("care.history.intro"), Foreground = B("TextDim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        root.Children.Add(head);

        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list };
        var card = new Border { Background = B("Bg1"), CornerRadius = new CornerRadius(10), Padding = new Thickness(6), Child = sv };
        Grid.SetRow(card, 1);
        root.Children.Add(card);
        _empty = new TextBlock { Text = Loc.T("care.history.empty"), Foreground = B("TextFaint"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(_empty, 1);
        root.Children.Add(_empty);
        Content = root;

        ChangeLog.Changed += Fill;
        Loaded += (s, e) => Fill();
    }

    /// <summary>
    /// ChangeEntry.Module is an id written to disk ("Cleanup", "Startup"…; older Turkish ids are mapped to these by ChangeLog when loading).
    /// The screen shows its name in the selected language; an unknown value is shown as is.
    /// </summary>
    static readonly Dictionary<string, string> ModuleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cleanup"] = "care.history.module.cleanup",
        ["Startup"] = "care.history.module.startup",
        ["Programs"] = "care.history.module.programs",
        ["Duplicates"] = "dup.eng.module",
        ["Shortcuts"] = "short.eng.module",
        ["Security"] = "care.history.module.security",
    };

    static string ModuleName(string module) =>
        module != null && ModuleKeys.TryGetValue(module, out var k) ? Loc.T(k) : module;

    void Fill()
    {
        _list.Children.Clear();
        var items = ChangeLog.All;
        _empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var e in items.Take(500))
        {
            var g = new Grid { Margin = new Thickness(10, 6, 10, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var when = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            when.Children.Add(new TextBlock { Text = e.Time.ToString(Loc.T("fmt.datetime"), Fmt.Culture), Foreground = B("TextDim"), FontSize = 12 });
            when.Children.Add(new TextBlock { Text = ModuleName(e.Module), Foreground = B("TextFaint"), FontSize = 11.5 });
            g.Children.Add(when);
            var what = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            what.Children.Add(new TextBlock { Text = e.Undone ? Loc.F("care.history.undone", e.Title) : e.Title, TextWrapping = TextWrapping.Wrap, Foreground = e.Undone ? B("TextFaint") : B("Text") });
            if (!string.IsNullOrEmpty(e.Detail))
                what.Children.Add(new TextBlock { Text = e.Detail, Foreground = B("TextFaint"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, MaxHeight = 48, TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(what, 1);
            g.Children.Add(what);
            if (ChangeLog.CanUndo(e))
            {
                var b = new Button { Content = Loc.T("care.history.undo"), Height = 30, Padding = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
                var entry = e;
                b.Click += (s, a) =>
                {
                    var (ok, msg) = ChangeLog.Undo(entry);
                    // access denied: English word, or the Turkish word from a Turkish Windows message (matching data in Strings.tr.txt, match.care.history.denied)
                    if (!ok && !_host.IsAdmin && (Loc.Turkish("match.care.history.denied").Any(w => msg.Contains(w, StringComparison.OrdinalIgnoreCase)) || msg.Contains("denied", StringComparison.OrdinalIgnoreCase)))
                        _host.RequestAdmin(Loc.T("care.history.need_admin"));
                    else _host.SetStatus(ok ? Loc.F("care.history.status.undone", entry.Title) : Loc.F("care.history.status.failed", msg));
                };
                Grid.SetColumn(b, 2);
                g.Children.Add(b);
            }
            _list.Children.Add(g);
            _list.Children.Add(new Border { Height = 1, Background = B("Line"), Margin = new Thickness(10, 0, 10, 0) });
        }
    }
}
