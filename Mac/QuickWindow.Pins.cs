using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;

namespace Tidy;

/// <summary>The pinned apps beside the box: up to three in a row, the others in a column going up from the last one, then the + button.</summary>
public sealed partial class QuickWindow
{
    const int PinMax = 8, PinRow = 3;
    readonly StackPanel _pinH = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _pinV = new() { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right };
    bool _choosing, _dragging;   // the file dialog is open · a pinned app is being moved
    static readonly IBrush PinHover = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)), PinTarget = new SolidColorBrush(Color.FromArgb(0x60, 0x7B, 0x6C, 0xFF));

    bool IsPinned(string path) => _main.Pins.Any(p => NameForm.Paths.Equals(p, path));

    /// <summary>Adds or moves one; at = -1 puts it at the end. False if there is no room.</summary>
    bool AddPin(string path, int at)
    {
        var list = _main.Pins; int old = list.FindIndex(p => NameForm.Paths.Equals(p, path));
        if (old < 0 && list.Count >= PinMax) { Say(Loc.F("qs.pin.full", PinMax)); return false; }
        if (old >= 0) { list.RemoveAt(old); if (at > old) at--; }
        list.Insert(at < 0 || at > list.Count ? list.Count : at, path); _main.SavePins(); RenderPins();
        return true;
    }

    void AddPins(IEnumerable<string> paths, int at) { foreach (var p in paths) { bool known = IsPinned(p); if (!AddPin(p, at)) break; if (at >= 0 && !known) at++; } }

    void RemovePin(string path) { _main.Pins.RemoveAll(p => NameForm.Paths.Equals(p, path)); _main.SavePins(); RenderPins(); }

    void RenderPins()
    {
        _pinH.Children.Clear(); _pinV.Children.Clear(); var list = _main.Pins;
        void Place(Control el, int i) { if (i < PinRow || el is Button && i == PinRow) { el.Margin = new Thickness(8, 0, 0, 0); _pinH.Children.Add(el); } else { el.Margin = new Thickness(10, 0, 0, 8); _pinV.Children.Insert(0, el); } }
        for (int i = 0; i < list.Count; i++) Place(PinTile(list[i]), i);
        if (list.Count < PinMax)
        {
            var add = Ui.Button("\uE710", null, ChoosePins, tip: Loc.T("mac.quick.pin.tip")); bool column = list.Count > PinRow;
            add.Width = column ? 52 : 34; add.Height = column ? 30 : 52; add.Padding = default; add.CornerRadius = new CornerRadius(10); add.Background = Ui.Res("Bg1"); add.BorderBrush = Ui.Res("Bg4"); add.Foreground = Ui.Res("TextDim");
            Place(add, list.Count);
        }
        // with pinned apps the box is too narrow for the key hints: they are in its tooltip
        _keys.IsVisible = list.Count == 0; Ui.Tip(_boxBorder, list.Count > 0 ? Loc.T("mac.quick.foot") : null);
    }

    Border PinTile(string path)
    {
        var a = _main.AppAt(path);
        // a soft shadow keeps light icons readable on any wallpaper
        var img = new Image { Width = 44, Height = 44, Effect = new DropShadowEffect { BlurRadius = 6, OffsetX = 0, OffsetY = 1.5, Opacity = 0.55, Color = Colors.Black } }; RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
        var glyph = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(10), Background = Ui.Res("Bg2"), Child = Ui.Icon(Thumbs.IsApp(path) ? "\uE71D" : "\uE7C3", 20, "TextDim") };
        Thumbs.Icon(path, p => { if (p == null) return; img.Source = p.Image; glyph.IsVisible = false; });
        var b = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(12), Background = Brushes.Transparent, Cursor = Hand, Tag = path, Child = new Panel { Children = { glyph, img } }, RenderTransform = TransformOperations.Parse("scale(1)") };
        b.Transitions = new Avalonia.Animation.Transitions { new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(110) } };
        Ui.Tip(b, a.Name + "\n" + Loc.T("qs.pin.tip"));
        void Look(bool on) { b.Background = on ? PinHover : Brushes.Transparent; b.RenderTransform = TransformOperations.Parse(on ? "scale(1.1)" : "scale(1)"); }
        b.PointerEntered += (_, _) => Look(true); b.PointerExited += (_, _) => Look(false);

        // a click opens it, dragging moves it to another place (the pointer belongs to this tile until the button is released)
        Point? down = null;
        b.PointerPressed += (_, e) => { if (e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) down = e.GetPosition(this); };
        b.PointerMoved += (_, e) =>
        {
            if (down is not { } d) return;
            var p = e.GetPosition(this);
            if (!_dragging && Math.Abs(p.X - d.X) < 5 && Math.Abs(p.Y - d.Y) < 5) return;
            _dragging = true; b.Opacity = 0.45; MarkPin(TileAt(p));
        };
        b.PointerReleased += (_, e) =>
        {
            if (down == null || e.InitialPressMouseButton != MouseButton.Left) return;
            bool moved = _dragging; down = null; _dragging = false; b.Opacity = 1; var p = e.GetPosition(this);
            if (moved) { MarkPin(null); if (TileAt(p) is { } t && t != b) AddPin(path, PinIndex(t, p)); }
            else if (new Rect(b.Bounds.Size).Contains(e.GetPosition(b))) OpenPin(path, false);
        };
        b.PointerCaptureLost += (_, _) => { if (_dragging && down != null) { _dragging = false; MarkPin(null); b.Opacity = 1; } down = null; };
        b.ContextRequested += (_, e) => { PinMenu(path, b); e.Handled = true; };
        return b;
    }

    IEnumerable<Border> PinTiles => _pinH.Children.Concat(_pinV.Children).OfType<Border>();
    Border TileAt(Point p) => PinTiles.FirstOrDefault(t => t.TranslatePoint(default, this) is { } o && new Rect(o, t.Bounds.Size).Inflate(4).Contains(p));
    void MarkPin(Border tile) { foreach (var t in PinTiles) t.Background = t == tile ? PinTarget : Brushes.Transparent; }

    /// <summary>The place in the list for something let go over this tile: before it, or after it in the second half (the column runs upward).</summary>
    int PinIndex(Border tile, Point p)
    {
        int i = _main.Pins.FindIndex(k => k.Equals((string)tile.Tag, StringComparison.OrdinalIgnoreCase)); if (i < 0) return -1;
        var o = tile.TranslatePoint(default, this) ?? default;
        return (_pinH.Children.Contains(tile) ? p.X - o.X > tile.Bounds.Width / 2 : p.Y - o.Y < tile.Bounds.Height / 2) ? i + 1 : i;
    }

    void OpenPin(string path, bool reveal) => Act(HitRow.FromApp(_main.AppAt(path)), reveal);

    void PinMenu(string path, Control at)
    {
        var m = new ContextMenu(); m.Items.Add(new MenuItem { Header = _main.AppAt(path).Name, IsEnabled = false });
        m.Items.Add(Ui.Menu(Loc.T("qs.menu.open"), "\uE8E5", () => OpenPin(path, false)));
        m.Items.Add(Ui.Menu(Loc.T("qs.menu.reveal"), "\uEC50", () => OpenPin(path, true)));
        m.Items.Add(new Separator()); m.Items.Add(Ui.Menu(Loc.T("qs.pin.remove"), "\uE74D", () => RemovePin(path)));
        OpenMenu(m, at);
    }

    /// <summary>The + button.</summary>
    async void ChoosePins()
    {
        if (_busy) return;
        _busy = _choosing = true; _menus++; List<string> paths = new();
        try { paths = await MacNative.ChooseApps(this, "/Applications", Loc.T("mac.quick.pin.choose"), Loc.T("mac.quick.pin.ok")); } catch (Exception e) { App.LogError(e); }
        _choosing = false; if (_closing) return;
        AddPins(paths, -1); Activate(); BackFromMenu(600);
    }

    // ---------- dropping an app or file ----------

    void SetupDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        void Over(object s, DragEventArgs e) { e.DragEffects = e.Source != _root && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Link : DragDropEffects.None; e.Handled = true; }
        DragDrop.AddDragEnterHandler(this, Over); DragDrop.AddDragOverHandler(this, Over);
        DragDrop.AddDropHandler(this, (_, e) =>
        {
            e.Handled = true; if (e.Source == _root) return;
            List<string> paths = null;
            try { paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Select(p => p.Length > 1 ? p.TrimEnd('/') : p).ToList(); } catch (Exception x) { App.LogError(x); }
            if (paths is not { Count: > 0 }) return;
            _dropped = true; var at = e.GetPosition(this); AddPins(paths, TileAt(at) is { } t ? PinIndex(t, at) : -1);
        });
    }
}
