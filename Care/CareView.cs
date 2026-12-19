using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Tidy.Care;

/// <summary>
/// The "Care" tab: tool list on the left, the selected tool's view on the right.
/// Tool views are found by name (Tidy.Care.&lt;Name&gt;View) and created once, when first opened.
/// </summary>
public sealed class CareView : Grid
{
    /// <summary>Tools: key = id (Tidy.Care.&lt;key&gt;View); title/subtitle in the selected language.</summary>
    public static (string key, string title, string sub, string glyph)[] Sections => new[]
    {
        ("Cleaner",    Loc.T("care.view.cleaner.title"),    Loc.T("care.view.cleaner.sub"),    "\uE74D"),
        ("Startup",    Loc.T("care.view.startup.title"),    Loc.T("care.view.startup.sub"),    "\uE7E8"),
        ("Uninstall",  Loc.T("care.view.uninstall.title"),  Loc.T("care.view.uninstall.sub"),  "\uE71D"),
        ("Duplicates", Loc.T("care.view.duplicates.title"), Loc.T("care.view.duplicates.sub"), "\uE8C8"),
        ("Shortcuts",  Loc.T("care.view.shortcuts.title"),  Loc.T("care.view.shortcuts.sub"),  "\uE71B"),
        ("Security",   Loc.T("care.view.security.title"),   Loc.T("care.view.security.sub"),   "\uEA18"),
        ("History",    Loc.T("care.view.history.title"),    Loc.T("care.view.history.sub"),    "\uE81C"),
    };

    readonly ICareHost _host;
    readonly ListBox _nav;
    readonly ContentControl _content = new();
    readonly Dictionary<string, FrameworkElement> _views = new();

    public string Current { get; private set; }

    public CareView(ICareHost host)
    {
        _host = host;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Margin = new Thickness(16, 8, 16, 8);

        _nav = new ListBox { Style = (Style)Application.Current.FindResource("PlainList"), Padding = new Thickness(0, 4, 0, 4) };
        foreach (var s in Sections) _nav.Items.Add(NavItem(s));
        var navBorder = new Border { Background = (Brush)Application.Current.FindResource("Bg1"), CornerRadius = new CornerRadius(10), Child = _nav, Margin = new Thickness(0, 0, 12, 0) };
        Children.Add(navBorder);
        SetColumn(_content, 1);
        Children.Add(_content);
        _nav.SelectionChanged += (s, e) => { if (_nav.SelectedItem is FrameworkElement fe && fe.Tag is string k) Show(k); };
    }

    FrameworkElement NavItem((string key, string title, string sub, string glyph) s)
    {
        var g = new Grid { Height = 52, Margin = new Thickness(10, 0, 8, 0), Tag = s.key };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)Application.Current.FindResource("AccentSoft"),
            Child = new TextBlock { Text = s.glyph, FontFamily = (FontFamily)Application.Current.FindResource("Icons"), FontSize = 15, Foreground = (Brush)Application.Current.FindResource("AccentHover"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        g.Children.Add(icon);
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = s.title, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new TextBlock { Text = s.sub, FontSize = 11.5, Foreground = (Brush)Application.Current.FindResource("TextFaint"), TextTrimming = TextTrimming.CharacterEllipsis });
        SetColumn(sp, 1);
        g.Children.Add(sp);
        return g;
    }

    /// <summary>Opens a tool ("Startup", "Cleaner"…).</summary>
    public void Show(string key)
    {
        Current = key;
        for (int i = 0; i < _nav.Items.Count; i++)
            if (_nav.Items[i] is FrameworkElement fe && (string)fe.Tag == key && _nav.SelectedIndex != i) { _nav.SelectedIndex = i; return; }
        if (!_views.TryGetValue(key, out var v))
        {
            v = Create(key);
            _views[key] = v;
        }
        _content.Content = v;
    }

    FrameworkElement Create(string key)
    {
        try
        {
            var t = Type.GetType($"Tidy.Care.{key}View");
            if (t != null) return (FrameworkElement)Activator.CreateInstance(t, _host);
        }
        catch (Exception ex)
        {
            return Message(Loc.T("care.view.open_failed"), (ex.InnerException ?? ex).Message);
        }
        return Message(Loc.T("care.view.soon"), Loc.T("care.view.soon.text"));
    }

    static FrameworkElement Message(string title, string text)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = text, Foreground = (Brush)Application.Current.FindResource("TextDim"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0) });
        return sp;
    }
}
