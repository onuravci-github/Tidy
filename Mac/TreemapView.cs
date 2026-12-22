using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Tidy;

/// <summary>The coloured box map. Layout and painting are shared (TreemapCore); this is the Mac control around them.</summary>
public sealed class TreemapView : Control
{
    Node _root, _selected, _hover;
    WriteableBitmap _bmp;
    int _bw, _bh, _seq;
    bool _enabled;
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(60) };

    public ushort HighlightExt = 0xFFFF;
    public bool Cushion;
    public event Action<Node> NodeClicked, NodeDoubleClicked, NodeRightClicked, HoverChanged;
    public event Action RootChanged;

    public TreemapView()
    {
        ClipToBounds = true;
        _debounce.Tick += (_, _) => { _debounce.Stop(); StartRender(); };
        SizeChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
    }

    public Node Root { get => _root; set { _root = value; _hover = null; Rerender(); RootChanged?.Invoke(); } }
    public Node Selected { get => _selected; set { _selected = value; InvalidateVisual(); } }
    public bool Enabled { get => _enabled; set { _enabled = value; if (value) Rerender(); else { _seq++; _bmp = null; InvalidateVisual(); } } }
    public void Rerender() { _debounce.Stop(); StartRender(); }

    double Scale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    async void StartRender()
    {
        if (!_enabled) return;
        if (_root is not { Size: > 0 }) { _seq++; _bmp = null; InvalidateVisual(); return; }   // nothing to draw: the plain card, not a black picture
        double sc = Scale;
        int w = (int)Math.Round(Bounds.Width * sc), h = (int)Math.Round(Bounds.Height * sc);
        if (w < 4 || h < 4) return;
        int seq = ++_seq; var root = _root; var hl = HighlightExt; bool cushion = Cushion;
        int[] px;
        try
        {
            px = await Task.Run(() =>
            {
                var a = new int[w * h];
                new TreemapCore.Painter(a, w, h, Palette.Of, hl, cushion).Paint(root);
                for (int i = 0; i < a.Length; i++) a[i] |= unchecked((int)0xFF000000);
                return a;
            });
        }
        catch { return; }   // the tree changed while drawing: the change itself asks for a new drawing
        if (seq != _seq) return;
        var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
            for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(px, y * w, fb.Address + y * fb.RowBytes, w);
        _bmp = bmp; _bw = w; _bh = h;
        InvalidateVisual();
    }

    static readonly IPen SelOuter = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 4), Sel = new Pen(Brushes.White, 2), HoverPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1);

    public override void Render(DrawingContext dc)
    {
        dc.FillRectangle(Ui.Res("Bg1"), new Rect(Bounds.Size));
        if (_bmp == null) return;
        dc.DrawImage(_bmp, new Rect(0, 0, _bw, _bh), new Rect(Bounds.Size));
        if (_hover != null && _hover != _selected && RectOf(_hover) is Rect h && h.Width > 2) dc.DrawRectangle(null, HoverPen, ToView(h).Deflate(0.5));
        if (_selected != null && RectOf(_selected) is Rect r)
        {
            var d = ToView(r).Deflate(1);
            if (d.Width < 4 || d.Height < 4) d = new Rect(d.X - 2, d.Y - 2, Math.Max(4, d.Width + 4), Math.Max(4, d.Height + 4));
            dc.DrawRectangle(null, SelOuter, d); dc.DrawRectangle(null, Sel, d);
        }
    }

    Rect ToView(Rect r) { double s = _bw / Math.Max(1, Bounds.Width); return new Rect(r.X / s, r.Y / s, r.Width / s, r.Height / s); }

    Rect? RectOf(Node target)
    {
        if (_root == null || target == null) return null;
        var cur = new Rect(0, 0, _bw, _bh);
        if (target == _root) return cur;
        if (!_root.IsAncestorOf(target)) return null;
        var path = new List<Node>();
        for (var n = target; n != _root; n = n.Parent) path.Add(n);
        path.Reverse();
        var at = _root;
        foreach (var step in path)
        {
            Rect? found = null;
            TreemapCore.Layout(at, cur, (c, rc) => { if (c == step) found = rc; });
            if (found == null) return cur;
            cur = found.Value; at = step;
            if (cur.Width < 1 || cur.Height < 1) break;
        }
        return cur;
    }

    Node HitNode(Point p)
    {
        if (_root == null || _bw == 0) return null;
        double s = _bw / Math.Max(1, Bounds.Width);
        var q = new Point(p.X * s, p.Y * s);
        var n = _root; var r = new Rect(0, 0, _bw, _bh);
        while (n.IsDir && n.Children?.Length > 0 && r.Width >= TreemapCore.MinDirPx && r.Height >= TreemapCore.MinDirPx)
        {
            Node hit = null; Rect hr = default;
            TreemapCore.Layout(n, r, (c, rc) => { if (hit == null && rc.Contains(q)) { hit = c; hr = rc; } });
            if (hit == null) break;
            n = hit; r = hr;
        }
        return n;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var n = HitNode(e.GetPosition(this));
        if (n != _hover) { _hover = n; HoverChanged?.Invoke(n); InvalidateVisual(); }
    }
    protected override void OnPointerExited(PointerEventArgs e) { _hover = null; HoverChanged?.Invoke(null); InvalidateVisual(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var n = HitNode(e.GetPosition(this));
        if (n == null) return;
        var pt = e.GetCurrentPoint(this).Properties;
        if (pt.IsRightButtonPressed || (e.KeyModifiers & KeyModifiers.Control) != 0 && OperatingSystem.IsMacOS()) { NodeClicked?.Invoke(n); NodeRightClicked?.Invoke(n); }
        else if (e.ClickCount == 2) NodeDoubleClicked?.Invoke(n);
        else NodeClicked?.Invoke(n);
        e.Handled = true;
    }
}
