using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tidy;

/// <summary>Line height for a font size, for every text of the app (App.axaml): the font's own line is so tight that dots are cut off.</summary>
public sealed class LineRoom : Avalonia.Data.Converters.IValueConverter
{
    public static readonly LineRoom I = new();
    public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c) => v is double size ? Math.Round(size * 1.38) : double.NaN;
    public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
}

/// <summary>A path the way a Mac shows it: "~/Documents" for what is in the user's own folder.</summary>
public sealed class ShortPath : Avalonia.Data.Converters.IValueConverter
{
    public static readonly ShortPath I = new();
    static readonly string Home = NameForm.Nfc(Path.TrimEndingDirectorySeparator(Path.GetFullPath(CareView.Home)));
    public static string Of(string path) => path != null && NameForm.IsUnder(path, Home) ? "~" + NameForm.Nfc(path)[Home.Length..] : path;
    public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c) => Of(v as string);
    public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Small building blocks for the Mac screens.</summary>
public static class Ui
{
    public static IBrush Res(string key) => Application.Current.TryGetResource(key, null, out var v) && v is IBrush b ? b : Brushes.White;

    public static TextBlock Text(string text, double size = 13, string color = "Text", FontWeight weight = default, Thickness margin = default, bool wrap = false)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight == default ? FontWeight.Normal : weight, Margin = margin,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        if (color == "TextFaint") t.Classes.Add("faint"); else t.Foreground = Res(color);   // a class, so it can get lighter in a selected row
        return t;
    }

    /// <summary>A path in one line: short, cut in the middle so its last part stays, the whole of it in the tooltip.</summary>
    public static TextBlock PathText(string path, double size = 12, string color = "TextFaint")
    {
        var t = Text(ShortPath.Of(path), size, color); t.TextTrimming = TextTrimming.PathSegmentEllipsis;
        return Tip(t, path);
    }

    public static GlyphIcon Icon(string glyph, double size = 15, string color = null) => new()
    { Glyph = glyph, Size = size, Brush = color == null ? null : Res(color), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

    public static StackPanel Row(double spacing, params Control[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        p.Children.AddRange(children); return p;
    }

    public static StackPanel Col(double spacing, params Control[] children)
    {
        var p = new StackPanel { Spacing = spacing };
        p.Children.AddRange(children); return p;
    }

    /// <summary>A label that takes its colour from the button around it.</summary>
    static TextBlock Plain(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>kind: "", "accent", "danger", "ghost", "icon", "nav" (the way back).</summary>
    public static Button Button(string glyph, string text, Action click, string kind = "", string tip = null, string glyphColor = null)
    {
        var b = new Button();
        if (kind.Length > 0) b.Classes.Add(kind);
        b.Content = text == null ? Icon(glyph, 16, glyphColor) : glyph == null ? Plain(text) : Row(8, Icon(glyph, kind == "nav" ? 16 : 14, glyphColor), Plain(text));
        if (tip != null) ToolTip.SetTip(b, tip);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Groups side by side; one that doesn't fit goes to the next line as a whole, with its label.</summary>
    public static WrapPanel Groups(params Control[] groups)
    {
        var w = new WrapPanel { LineSpacing = 8 };
        foreach (var g in groups) { g.Margin = new Thickness(0, 0, 14, 0); w.Children.Add(g); }
        return w;
    }

    /// <summary>A search field: magnifier, the box (class "plain") and what stands at its right end.</summary>
    public static Border Field(TextBox box, double height, double iconSize, Control end = null)
    {
        var b = new Border
        {
            Height = height, CornerRadius = new CornerRadius(7), VerticalAlignment = VerticalAlignment.Center, Background = Res("Bg2"), BorderBrush = Res("Line"), BorderThickness = new Thickness(1), Cursor = new Cursor(StandardCursorType.Ibeam),
            Child = Grid("Auto,*,Auto", "*", (Icon(glyph: "\uE721", iconSize, "TextDim"), 0, 0), (box, 1, 0), (end ?? new Panel(), 2, 0)),
        };
        ((Grid)b.Child).Children[0].Margin = new Thickness(10, 0, 8, 0);
        box.GotFocus += (_, _) => b.BorderBrush = Res("Accent"); box.LostFocus += (_, _) => b.BorderBrush = Res("Line");
        b.PointerPressed += (_, e) => { if (e.Handled) return; box.Focus(); e.Handled = true; };   // also beside the text
        return b;
    }

    public static ToggleButton Chip(string glyph, string text, object tag = null, string kind = null)
    {
        var t = new ToggleButton { Tag = tag, Content = glyph == null ? Plain(text) : Row(6, Icon(glyph, 13), Plain(text)) };
        if (kind != null) t.Classes.Add(kind);
        return t;
    }

    /// <summary>Makes chips single-choice. Returns a function that tells the chosen tag.</summary>
    public static Func<object> OneOf(IReadOnlyList<ToggleButton> chips, object initial, Action changed)
    {
        object cur = initial;
        foreach (var c in chips)
        {
            c.IsChecked = Equals(c.Tag, initial);
            c.Click += (_, _) =>
            {
                bool same = Equals(cur, c.Tag);
                cur = c.Tag;
                foreach (var o in chips) o.IsChecked = Equals(o.Tag, cur);
                if (!same) changed?.Invoke();
            };
        }
        return () => cur;
    }

    public static Grid Grid(string cols, string rows, params (Control c, int col, int row)[] items)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(cols), RowDefinitions = new RowDefinitions(rows) };
        foreach (var (c, col, row) in items) { Avalonia.Controls.Grid.SetColumn(c, col); Avalonia.Controls.Grid.SetRow(c, row); g.Children.Add(c); }
        return g;
    }

    public static Border Card(Control child, Thickness padding = default, double radius = 10, string bg = "Bg1") => new()
    { Background = Res(bg), CornerRadius = new CornerRadius(radius), Padding = padding, Child = child, ClipToBounds = true };

    public static Border Divider(double margin = 8) => new() { Width = 1, Height = 20, Background = Res("Line"), Margin = new Thickness(margin, 0), VerticalAlignment = VerticalAlignment.Center };

    public static T Tip<T>(T c, string tip) where T : Control { ToolTip.SetTip(c, tip); return c; }

    /// <summary>⌘ on a Mac; Ctrl in the development preview on other systems.</summary>
    public static bool Cmd(KeyModifiers m) => (m & (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) != 0;
    public static KeyModifiers CmdKey => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    public static MenuItem Menu(string text, string glyph, Action act, KeyGesture gesture = null)
    {
        var m = new MenuItem { Header = text, Icon = glyph == null ? null : Icon(glyph, 14), InputGesture = gesture };
        m.Click += (_, _) => act();
        return m;
    }

    /// <summary>A round icon, a title and a text in the middle of an empty area.</summary>
    public static StackPanel Empty(string glyph, string title, string text)
    {
        var p = Col(8, new Border { Width = 60, Height = 60, CornerRadius = new CornerRadius(30), Background = Res("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Center, Child = Icon(glyph, 26, "AccentHover"), Margin = new Thickness(0, 0, 0, 8) },
            Text(title, 16, weight: FontWeight.SemiBold), Text(text, 13, "TextDim", wrap: true));
        p.MaxWidth = 520; p.HorizontalAlignment = HorizontalAlignment.Center; p.VerticalAlignment = VerticalAlignment.Center;
        foreach (var t in p.Children.OfType<TextBlock>()) { t.HorizontalAlignment = HorizontalAlignment.Center; t.TextAlignment = TextAlignment.Center; }
        return p;
    }
}
