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

/// <summary>The pinned apps under the box: rows of twelve black tiles (see PinGrid), then the + button.</summary>
public sealed partial class QuickWindow
{
    readonly WrapPanel _pins = new() { Width = PinGrid.Columns * PinGrid.Pitch, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Border _pinMark = new() { Width = 3, Height = PinGrid.Tile, CornerRadius = new CornerRadius(1.5), Background = Ui.Res("AccentHover"), IsVisible = false };
    readonly Panel _pinArea = new() { Margin = new Thickness(Pad, 12, 0, Pad - PinGrid.Gap), Background = Brushes.Transparent };
    bool _choosing, _dragging;   // the file dialog is open · a pinned app is being moved
    // nearly black, a little lighter at the top
    static readonly IBrush TileBg = TileBrush("#17191F", "#07080A"), TileHover = TileBrush("#2B2F39", "#14161B");
    static IBrush TileBrush(string top, string bottom) => new LinearGradientBrush { StartPoint = new(0, 0, RelativeUnit.Relative), EndPoint = new(0, 1, RelativeUnit.Relative), GradientStops = { new(Color.Parse(top), 0), new(Color.Parse(bottom), 1) } }.ToImmutable();

    bool IsPinned(string path) => _main.Pins.Any(p => NameForm.Paths.Equals(p, path));

    /// <summary>Adds or moves one; at = -1 puts it at the end. False if there is no room.</summary>
    bool AddPin(string path, int at)
    {
        var list = _main.Pins; int old = list.FindIndex(p => NameForm.Paths.Equals(p, path));
        if (old < 0 && list.Count >= PinGrid.Max) { Say(Loc.F("qs.pin.full", PinGrid.Max)); return false; }
        if (old >= 0) { list.RemoveAt(old); if (at > old) at--; }
        list.Insert(at < 0 || at > list.Count ? list.Count : at, path); _main.SavePins(); RenderPins();
        return true;
    }

    void AddPins(IEnumerable<string> paths, int at) { foreach (var p in paths) { bool known = IsPinned(p); if (!AddPin(p, at)) break; if (at >= 0 && !known) at++; } }

    void RemovePin(string path) { _main.Pins.RemoveAll(p => NameForm.Paths.Equals(p, path)); _main.SavePins(); RenderPins(); }

    void RenderPins()
    {
        if (_pinArea.Children.Count == 0) { _pinArea.Children.Add(_pins); _pinArea.Children.Add(new Canvas { IsHitTestVisible = false, Children = { _pinMark } }); }
        _pins.Children.Clear(); var list = _main.Pins;
        foreach (var path in list) _pins.Children.Add(PinTile(path));
        if (list.Count >= PinGrid.Max) return;
        var add = Ui.Button("\uE710", null, ChoosePins, tip: Loc.T("mac.quick.pin.tip"));
        add.Width = add.Height = PinGrid.Tile; add.Margin = new Thickness(0, 0, PinGrid.Gap, PinGrid.Gap); add.Padding = default; add.CornerRadius = new CornerRadius(12); add.Background = Brushes.Transparent; add.BorderBrush = Ui.Res("Bg3"); add.Foreground = Ui.Res("TextDim");
        _pins.Children.Add(add);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, object> Looks = new();
    static unsafe IconLook LookOf(Bitmap b)
    {
        if (Looks.TryGetValue(b, out var known)) return (IconLook)known;
        var look = new IconLook(0.5, 0.5, 1, false);
        try
        {
            var s = b.PixelSize; var px = new byte[s.Width * s.Height * 4];
            fixed (byte* p = px) b.CopyPixels(new PixelRect(s), (IntPtr)p, px.Length, s.Width * 4);
            look = IconLook.Of(px, s.Width, s.Height);
        }
        catch (Exception e) { App.LogError(e); }   // a kind of picture that can't be read: shown as it is
        Looks.AddOrUpdate(b, look); return look;
    }

    Border PinTile(string path)
    {
        var a = _main.AppAt(path);
        var img = new Image { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }; RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
        var glyph = Ui.Icon(Thumbs.IsApp(path) ? "\uE71D" : "\uE7C3", 20, "TextDim");
        Thumbs.Icon(path, p =>
        {
            if (p == null) return;
            // every icon equally big and in the middle, whatever empty edge its picture has; a dark one gets a light rim
            var look = LookOf(p.Image); img.Width = img.Height = look.Shown; img.RenderTransform = new TranslateTransform((0.5 - look.X) * look.Shown, (0.5 - look.Y) * look.Shown);
            img.Effect = look.Dark ? new DropShadowEffect { BlurRadius = 7, OffsetX = 0, OffsetY = 0, Opacity = 0.9, Color = Color.Parse("#C9CEDC") } : null;
            img.Source = p.Image; glyph.IsVisible = false;
        });
        var b = new Border { Width = PinGrid.Tile, Height = PinGrid.Tile, Margin = new Thickness(0, 0, PinGrid.Gap, PinGrid.Gap), CornerRadius = new CornerRadius(12), Background = TileBg, BorderBrush = Ui.Res("Bg3"), BorderThickness = new Thickness(1), Cursor = Hand, Tag = path, Child = new Panel { Children = { glyph, img } }, RenderTransform = TransformOperations.Parse("scale(1)") };
        b.Transitions = new Avalonia.Animation.Transitions { new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(110) } };
        Ui.Tip(b, a.Name + "\n" + Loc.T("qs.pin.tip"));
        void Look(bool on) { b.Background = on ? TileHover : TileBg; b.BorderBrush = Ui.Res(on ? "Accent" : "Bg3"); b.RenderTransform = TransformOperations.Parse(on ? "scale(1.06)" : "scale(1)"); }
        b.PointerEntered += (_, _) => Look(true); b.PointerExited += (_, _) => Look(false);

        // a click opens it, dragging moves it to another place (the pointer belongs to this tile until the button is released)
        Point? down = null;
        b.PointerPressed += (_, e) => { if (e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) down = e.GetPosition(this); };
        b.PointerMoved += (_, e) =>
        {
            if (down is not { } d) return;
            var p = e.GetPosition(this);
            if (!_dragging && Math.Abs(p.X - d.X) < 5 && Math.Abs(p.Y - d.Y) < 5) return;
            _dragging = true; b.Opacity = 0.45; MarkPin(p);
        };
        b.PointerReleased += (_, e) =>
        {
            if (down == null || e.InitialPressMouseButton != MouseButton.Left) return;
            bool moved = _dragging; down = null; _dragging = false; b.Opacity = 1; var p = e.GetPosition(this);
            if (moved) { MarkPin(null); if (PinPlace(p) is { } at) AddPin(path, at.index); }
            else if (new Rect(b.Bounds.Size).Contains(e.GetPosition(b))) OpenPin(path, false);
        };
        b.PointerCaptureLost += (_, _) => { if (_dragging && down != null) { _dragging = false; MarkPin(null); b.Opacity = 1; } down = null; };
        b.ContextRequested += (_, e) => { PinMenu(path, b); e.Handled = true; };
        return b;
    }

    /// <summary>Where among the pinned apps something would land; null when it is held over another part of the panel.</summary>
    (int index, double x, double y)? PinPlace(Point inWindow)
    {
        int n = _main.Pins.Count; if (n == 0 || this.TranslatePoint(inWindow, _pins) is not { } p) return null;
        return p.Y < -6 || p.Y > _pins.Bounds.Height || p.X < -Pad || p.X > _pins.Bounds.Width + Pad ? null : PinGrid.At(p.X, p.Y, n);
    }

    void MarkPin(Point? inWindow)
    {
        var at = inWindow is { } w ? PinPlace(w) : null; _pinMark.IsVisible = at != null;
        if (at is { } p) { Canvas.SetLeft(_pinMark, p.x - _pinMark.Width / 2); Canvas.SetTop(_pinMark, p.y); }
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
        void Over(object s, DragEventArgs e) { e.DragEffects = e.Source != _root && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Link : DragDropEffects.None; MarkPin(e.DragEffects == DragDropEffects.None ? null : e.GetPosition(this)); e.Handled = true; }
        DragDrop.AddDragEnterHandler(this, Over); DragDrop.AddDragOverHandler(this, Over); DragDrop.AddDragLeaveHandler(this, (_, _) => MarkPin(null));
        DragDrop.AddDropHandler(this, (_, e) =>
        {
            e.Handled = true; MarkPin(null); if (e.Source == _root) return;
            List<string> paths = null;
            try { paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Select(p => p.Length > 1 ? p.TrimEnd('/') : p).ToList(); } catch (Exception x) { App.LogError(x); }
            if (paths is not { Count: > 0 }) return;
            _dropped = true; var at = e.GetPosition(this); AddPins(paths, PinPlace(at)?.index ?? -1);
        });
    }
}
