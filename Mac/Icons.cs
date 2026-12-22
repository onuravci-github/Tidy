using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Tidy;

/// <summary>
/// Line icons drawn by the app itself (24×24 grid). The shared code names icons by the Windows icon font's character codes;
/// that font may not be shipped with a Mac app, so the same codes are drawn here.
/// </summary>
public sealed class GlyphIcon : Control
{
    public static readonly StyledProperty<string> GlyphProperty = AvaloniaProperty.Register<GlyphIcon, string>(nameof(Glyph));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<GlyphIcon, double>(nameof(Size), 16);
    public static readonly StyledProperty<IBrush> BrushProperty = AvaloniaProperty.Register<GlyphIcon, IBrush>(nameof(Brush));

    public string Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    /// <summary>Null: the text colour around it.</summary>
    public IBrush Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    static GlyphIcon()
    {
        AffectsRender<GlyphIcon>(GlyphProperty, BrushProperty, TextElement.ForegroundProperty);
        AffectsMeasure<GlyphIcon>(SizeProperty);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(Glyph)) return;
        var geo = Geo(Glyph);
        var brush = Brush ?? TextElement.GetForeground(this) ?? Brushes.White;
        double s = Size / 24, x = (Bounds.Width - Size) / 2, y = (Bounds.Height - Size) / 2;
        using (dc.PushTransform(Matrix.CreateScale(s, s) * Matrix.CreateTranslation(x, y)))
            dc.DrawGeometry(null, new Pen(brush, Size <= 11 ? 2.6 : Size >= 28 ? 1.4 : 1.8, null, PenLineCap.Round, PenLineJoin.Round), geo);
    }

    static readonly Dictionary<string, Geometry> Cache = new();
    static Geometry Geo(string glyph)
    {
        if (Cache.TryGetValue(glyph, out var g)) return g;
        if (!Paths.TryGetValue(glyph, out var p)) p = Paths["\uE7C3"];
        return Cache[glyph] = Geometry.Parse(p);
    }

    public static bool Known(string glyph) => Paths.ContainsKey(glyph);

    const string Circle = "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12";

    static readonly Dictionary<string, string> Paths = new()
    {
        ["\uE8B7"] = "M3,7 V18 A2,2 0 0 0 5,20 H19 A2,2 0 0 0 21,18 V9 A2,2 0 0 0 19,7 H12 L10,4 H5 A2,2 0 0 0 3,6 Z",                         // folder
        ["\uE838"] = "M4,19 L6.5,11 H22 L19.5,19 Z M4,19 A2,2 0 0 1 3,17 V6 A2,2 0 0 1 5,4 H9 L11,7 H18 A2,2 0 0 1 20,9 V11",                 // open folder
        ["\uE8A5"] = "M14,3 H6 A2,2 0 0 0 4,5 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V9 Z M14,3 V9 H20 M8,13 H16 M8,17 H13",               // document
        ["\uE7C3"] = "M14,3 H6 A2,2 0 0 0 4,5 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V9 Z M14,3 V9 H20",                                   // file
        ["\uEB9F"] = "M5,4 H19 A2,2 0 0 1 21,6 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 V6 A2,2 0 0 1 5,4 Z M10,9 A1.5,1.5 0 1 1 7,9 A1.5,1.5 0 1 1 10,9 M4,19 L10,13 L13,16 L16,13 L21,18", // image
        ["\uE714"] = "M4,6 H14 A2,2 0 0 1 16,8 V16 A2,2 0 0 1 14,18 H4 A2,2 0 0 1 2,16 V8 A2,2 0 0 1 4,6 Z M16,10.5 L22,7 V17 L16,13.5",       // video
        ["\uE8D6"] = "M9,18 V6 L20,4 V16 M9,18 A3,3 0 1 1 3,18 A3,3 0 1 1 9,18 M20,16 A3,3 0 1 1 14,16 A3,3 0 1 1 20,16",                     // music
        ["\uE7B8"] = "M3,8 L12,3 L21,8 V16 L12,21 L3,16 Z M3,8 L12,13 L21,8 M12,13 V21 M7.5,5.5 L16.5,10.5",                                   // archive box
        ["\uE756"] = "M5,4 H19 A2,2 0 0 1 21,6 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 V6 A2,2 0 0 1 5,4 Z M7,9 L10,12 L7,15 M12,15 H16",       // program
        ["\uE943"] = "M8,7 L3,12 L8,17 M16,7 L21,12 L16,17 M14,4 L10,20",                                                                       // code
        ["\uE70D"] = "M5,9 L12,16 L19,9",                                                                                                       // chevron down
        ["\uE76C"] = "M9,5 L16,12 L9,19",                                                                                                       // chevron right
        ["\uE76B"] = "M15,5 L8,12 L15,19",                                                                                                      // chevron left: one step back
        ["\uE80F"] = "M3,11.5 L12,4 L21,11.5 M5.5,9.8 V20 H18.5 V9.8 M10,20 V14 H14 V20",                                                       // house: home
        ["\uE72B"] = "M20,12 H4 M11,5 L4,12 L11,19",                                                                                            // back
        ["\uE74A"] = "M12,20 V4 M5,11 L12,4 L19,11",                                                                                            // up
        ["\uE711"] = "M5,5 L19,19 M19,5 L5,19",                                                                                                 // close
        ["\uE73E"] = "M4,12.5 L9.5,18 L20,6.5",                                                                                                 // check
        ["\uE710"] = "M12,5 V19 M5,12 H19",                                                                                                     // add
        ["\uE721"] = "M18,11 A7,7 0 1 1 4,11 A7,7 0 1 1 18,11 M16,16 L21,21",                                                                  // search
        ["\uE765"] = "M4,6 H20 A2,2 0 0 1 22,8 V16 A2,2 0 0 1 20,18 H4 A2,2 0 0 1 2,16 V8 A2,2 0 0 1 4,6 Z M6,10 H6.1 M10,10 H10.1 M14,10 H14.1 M18,10 H18.1 M8,14 H16",  // keyboard
        ["\uE71E"] = "M18,11 A7,7 0 1 1 4,11 A7,7 0 1 1 18,11 M16,16 L21,21 M11,8 V14 M8,11 H14",                                              // zoom
        ["\uEDA2"] = "M6,5 H18 L21,13 V18 A1.5,1.5 0 0 1 19.5,19.5 H4.5 A1.5,1.5 0 0 1 3,18 V13 Z M3,13 H21 M16.5,16.3 H17.5",                  // disk
        ["\uE88E"] = "M8,10 V4 H16 V10 M6,10 H18 V18 A3,3 0 0 1 15,21 H9 A3,3 0 0 1 6,18 Z M10.5,7 H10.6 M13.5,7 H13.6",                        // usb
        ["\uE8CE"] = "M4,4 H20 V11 H4 Z M12,11 V16 M5,18 H19 M12,16 V20 M8,7.5 H8.1",                                                            // network drive
        ["\uE8FD"] = "M8,6 H21 M8,12 H21 M8,18 H21 M3.5,6 H3.6 M3.5,12 H3.6 M3.5,18 H3.6",                                                       // list
        ["\uE90F"] = "M14.5,6.5 A4.5,4.5 0 0 1 20.3,3.9 L17.3,6.9 L17.9,9 L20,9.6 L20.8,8.6 A4.5,4.5 0 0 1 14.6,12.4 L7,20 A2.1,2.1 0 0 1 4,17 L11.6,9.4 A4.5,4.5 0 0 1 14.5,6.5", // wrench
        ["\uE713"] = "M4,7 H13 M17,7 H20 M17,7 A2,2 0 1 1 13,7 A2,2 0 1 1 17,7 M4,17 H7 M11,17 H20 M11,17 A2,2 0 1 1 7,17 A2,2 0 1 1 11,17",       // settings: two sliders
        ["\uE897"] = Circle + " M9.3,9.3 A2.8,2.8 0 1 1 12.6,12 C12,12.3 12,13 12,13.8 M12,16.8 H12.1",                                          // help
        ["\uE946"] = Circle + " M12,11 V16.5 M12,7.6 H12.1",                                                                                     // info
        ["\uE72C"] = "M20,5 V10 H15 M4,19 V14 H9 M5.2,9.5 A7.5,7.5 0 0 1 18.5,7.5 L20,10 M18.8,14.5 A7.5,7.5 0 0 1 5.5,16.5 L4,14",             // refresh
        ["\uE80A"] = "M4,4 H13 V13 H4 Z M16,4 H20 V9 H16 Z M16,12 H20 V20 H16 Z M4,16 H13 V20 H4 Z",                                             // treemap
        ["\uE9F9"] = "M12,3 A9,9 0 1 0 21,12 H12 Z M15.5,3.7 A9,9 0 0 1 20.3,8.5 H15.5 Z",                                                       // chart
        ["\uE8E5"] = "M14,4 H20 V10 M20,4 L11,13 M18,14 V18 A2,2 0 0 1 16,20 H6 A2,2 0 0 1 4,18 V8 A2,2 0 0 1 6,6 H10",                          // open
        ["\uEC50"] = "M5,4 H19 A2,2 0 0 1 21,6 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 V6 A2,2 0 0 1 5,4 Z M13,4 C11,8 11,11 11,13 H13.5 C13.5,16 13.7,18 14.2,20 M7.5,9 V10.5 M17,9 V10.5 M7,15 C10,17.3 14,17.3 17,15", // Finder
        ["\uE8DE"] = "M3,8 V18 A2,2 0 0 0 5,20 H19 A2,2 0 0 0 21,18 V9 A2,2 0 0 0 19,7 H12 L10,4 H5 A2,2 0 0 0 3,6 V8 M8,13.5 H16 M13,10.5 L16,13.5 L13,16.5", // move
        ["\uE74D"] = "M4,6.5 H20 M9,6.5 V4 H15 V6.5 M6,6.5 L7,20 H17 L18,6.5 M10,10.5 V16 M14,10.5 V16",                                         // trash
        ["\uE894"] = "M4,6.5 H20 M9,6.5 V4 H15 V6.5 M6,6.5 L7,20 H17 L18,6.5 M10,11 L14,16 M14,11 L10,16",                                       // delete for good
        ["\uE8C8"] = "M9,9 H20 V20 H9 Z M15,9 V4 H4 V15 H9",                                                                                     // copy
        ["\uE8CC"] = "M4,5 H20 V10 H4 Z M4,14 H20 V19 H4 Z M7,7.5 H7.1 M7,16.5 H7.1",                                                             // all disks
        ["\uE72E"] = "M6,11 H18 V20 H6 Z M8,11 V8 A4,4 0 0 1 16,8 V11",                                                                          // lock
        ["\uE71D"] = "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",                                            // apps
        ["\uE7E8"] = "M12,3 V12 M7,6.2 A8,8 0 1 0 17,6.2",                                                                                       // power
        ["\uEA18"] = "M12,3 L20,6 V11 C20,16 16.5,19.6 12,21 C7.5,19.6 4,16 4,11 V6 Z M8.5,12 L11,14.5 L15.5,9.5",                               // shield
        ["\uE81C"] = "M4,12 A8.5,8.5 0 1 0 7,5.6 L4,8.5 M4,4 V8.5 H8.5 M12.5,8 V12.5 L15.5,14.5",                                                // history
        ["\uE774"] = Circle + " M3,12 H21 M12,3 C8,7 8,17 12,21 M12,3 C16,7 16,17 12,21",                                                        // globe
        ["\uE783"] = Circle + " M12,7.5 V13 M12,16.3 H12.1",                                                                                     // error
        ["\uE7BA"] = "M12,4 L21.5,20 H2.5 Z M12,10 V14.5 M12,17.3 H12.1",                                                                        // warning
        ["\uE896"] = "M12,4 V15 M7,10.5 L12,15.5 L17,10.5 M5,20 H19",                                                                            // download
        ["\uE715"] = "M4,6 H20 V18 H4 Z M4,7 L12,13 L20,7",                                                                                      // mail
        ["\uE718"] = "M9,4 H15 L14.5,10.5 L18,14 H6 L9.5,10.5 Z M12,14 V21",                                                                    // pin
        ["\uE77A"] = "M9,4 H15 L14.5,10.5 L18,14 H6 L9.5,10.5 Z M12,14 V21 M4,4 L20,20",                                                         // unpin
        ["\uE7B3"] = "M2.5,12 C5,7.5 8.5,5.5 12,5.5 C15.5,5.5 19,7.5 21.5,12 C19,16.5 15.5,18.5 12,18.5 C8.5,18.5 5,16.5 2.5,12 Z M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12", // preview
    };
}
