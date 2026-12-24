using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Tidy;

/// <summary>What the quick search shows: type chips, cards, rows and apps.</summary>
public sealed partial class QuickWindow
{
    // ---------- type chips ----------

    /// <summary>A kind (images, folders…) or certain endings (png). It filters without changing the typed words.</summary>
    sealed record TypeChip(string LabelKey, string Glyph, Kind Kind, string Ext = null);
    static readonly TypeChip[] TypeChips =
    {
        new("qs.type.image", "\uEB9F", Kind.Image), new("qs.type.video", "\uE714", Kind.Video), new("qs.type.doc", "\uE8A5", Kind.Document),
        new("qs.type.audio", "\uE8D6", Kind.Audio), new("qs.type.png", null, Kind.All, "png"), new("qs.type.folder", "\uE8B7", Kind.Folder),
        new("qs.type.program", "\uE71D", Kind.Program, Kinds.ProgramChip),
    };
    readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(Pad, 10), HorizontalAlignment = HorizontalAlignment.Left };
    readonly List<(Border b, GlyphIcon glyph, TextBlock label, TypeChip chip)> _chipViews = new();
    TypeChip _chip;   // the lit one, null: none

    Border MakeChip(TypeChip c)
    {
        var glyph = Ui.Icon(c.Glyph, 12, "AccentHover"); glyph.IsVisible = false; glyph.Margin = new Thickness(0, 0, 6, 0);
        var label = Ui.Text(Loc.T(c.LabelKey), 12, "TextDim");
        var b = new Border { Height = 28, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(12, 0), Child = Ui.Row(0, glyph, label) };
        Ui.Tip(b, (c.Kind == Kind.Program ? Loc.T("qs.type.program.tip") + "\n" : "") + Loc.T("qs.type.tip")); _chipViews.Add((b, glyph, label, c));
        b.PointerEntered += (_, _) => PaintChips(); b.PointerExited += (_, _) => PaintChips();
        b.Tapped += (_, _) => { SetChip(_chip == c ? null : c); _box.Focus(); };   // the lit one again: no filter
        return b;
    }

    void PaintChips()
    {
        foreach (var (b, glyph, label, c) in _chipViews)
        {
            bool on = c == _chip, hover = b.IsPointerOver;
            b.Background = Ui.Res(on ? "AccentSoft" : hover ? "Bg3" : "Bg2"); b.BorderBrush = Ui.Res(on ? "Accent" : "Bg3");
            label.Foreground = Ui.Res(on || hover ? "Text" : "TextDim"); glyph.IsVisible = on && c.Glyph != null;
        }
    }

    void SetChip(TypeChip c) { if (_chip == c) return; _chip = c; PaintChips(); _timer.Stop(); Run(); }

    // ---------- results ----------

    static TextBlock Caption(string t) => Ui.Text(t, 12, "TextFaint", FontWeight.SemiBold, new Thickness(Pad + 2, 10, Pad + 2, 6));

    /// <summary>The picture of a file, the icon of an app, or until then the drawn icon of its kind.</summary>
    static Panel IconBox(HitRow r, double size, double glyphSize)
    {
        var glyph = Ui.Icon(r.Icon, glyphSize); glyph.Brush = r.IconBrush;
        var back = new Border { CornerRadius = new CornerRadius(8), Background = r.IconBg, Child = glyph };
        var image = new Image { Stretch = Stretch.UniformToFill }; var thumb = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = image };
        var app = new Image { Width = size * (r.App != null ? 0.96 : 0.86), Height = size * (r.App != null ? 0.96 : 0.86) }; RenderOptions.SetBitmapInterpolationMode(app, BitmapInterpolationMode.HighQuality); RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        void Show() { image.Source = r.Thumb; app.Source = r.Thumb == null ? r.AppIcon : null; back.IsVisible = r.Thumb == null && r.AppIcon == null; }
        r.PropertyChanged += (_, _) => Show(); Show();   // Fill asks for the pictures, all together
        return new Panel { Width = size, Height = size, Children = { back, thumb, app } };
    }

    static readonly IBrush MarkText = new SolidColorBrush(Color.Parse("#B8AEFF"));

    static TextBlock NameText(HitRow r, double size, int lines = 1)
    {
        var t = Ui.Text("", size); t.Inlines = new InlineCollection { new Run(r.Pre) };
        if (r.Mid.Length > 0) t.Inlines.Add(new Run(r.Mid) { Foreground = MarkText, Background = Ui.Res("AccentSoft"), FontWeight = FontWeight.SemiBold });
        t.Inlines.Add(new Run(r.Post));
        if (lines > 1) { t.TextWrapping = TextWrapping.Wrap; t.MaxLines = lines; }
        return t;
    }

    static Border Tile(HitRow r)
    {
        var box = IconBox(r, 44, 20); box.HorizontalAlignment = HorizontalAlignment.Left;
        var size = Ui.Text(r.SizeText, 12, "TextFaint"); size.HorizontalAlignment = HorizontalAlignment.Right; size.VerticalAlignment = VerticalAlignment.Top;
        var name = NameText(r, 13.5, 2); name.FontWeight = FontWeight.SemiBold; name.Margin = new Thickness(0, 8, 0, 0); var folder = Ui.Text(ShortFolder(ShortPath.Of(r.Folder)), 12, "TextFaint", margin: new Thickness(0, 3, 0, 0));
        var b = new Border { Height = 134, Background = Ui.Res("Bg2"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 12, 12, 8), Margin = new Thickness(0, 0, 6, 0), Cursor = Hand, BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent,
            Child = Ui.Col(0, new Panel { Children = { box, size } }, name, folder) };
        return Ui.Tip(b, r.Folder);
    }

    static Border Row(HitRow r)
    {
        var box = IconBox(r, 32, 14); box.HorizontalAlignment = HorizontalAlignment.Left;
        var words = Ui.Col(0, NameText(r, 13.5), Ui.PathText(r.Folder)); words.VerticalAlignment = VerticalAlignment.Center; words.Margin = new Thickness(2, 0, 12, 0);
        var g = Ui.Grid("42,*,Auto", "46", (box, 0, 0), (words, 1, 0), (Ui.Text(r.SizeText, 13, "TextDim"), 2, 0)); g.Margin = new Thickness(10, 0, 12, 0);
        return new Border { Height = RowHeight, Child = g, CornerRadius = new CornerRadius(8), Margin = new Thickness(6, 0), Background = Brushes.Transparent };
    }

    static Border AppChip(HitRow r)
    {
        var name = NameText(r, 13); name.FontWeight = FontWeight.SemiBold; name.Margin = new Thickness(9, 0, 0, 0); name.MaxWidth = r.App.Typed ? 520 : 230;
        var line = Ui.Row(0, IconBox(r, 28, 13), name);
        if (r.App.Running) { var on = Ui.Text(Loc.T("qs.app.running"), 11, "Music"); on.Margin = new Thickness(8, 1, 0, 0); line.Children.Add(on); }
        var b = new Border { Height = 40, Padding = new Thickness(7, 0, 12, 0), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(8), Background = Ui.Res("Bg2"), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Cursor = Hand, Child = line };
        return Ui.Tip(b, (r.App.Running ? Loc.F("qs.app.tip.running", r.App.Kind) : r.App.Kind) + "\n" + r.App.Path);
    }

    static string ShortFolder(string f)
    {
        char s = Path.DirectorySeparatorChar; var parts = (f ?? "").Split(s, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 || parts is ["~", _, _] ? f : "…" + s + string.Join(s, parts[^2..]);
    }

    void Hook(Border el, HitRow r)
    {
        el.Tapped += (_, e) => Act(r, Ui.Cmd(e.KeyModifiers));
        el.ContextRequested += (_, e) => { int i = _items.FindIndex(x => x.el == el); if (i >= 0) Paint(i); ShowMenu(r, el); e.Handled = true; };
    }
}
