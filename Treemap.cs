using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tidy;

/// <summary>Squarified treemap; drawn into a pixel buffer in the background (cushion-shaded or flat).</summary>
public sealed class TreemapView : FrameworkElement
{
    Node _root, _selected, _hover;
    WriteableBitmap _bmp;
    int _bw, _bh;
    int _renderSeq;
    readonly System.Windows.Threading.DispatcherTimer _debounce;

    public Func<Node, uint> ColorOf = _ => 0xFF6B7280;
    public ushort HighlightExt = 0xFFFF;
    public bool Cushion = true;

    public event Action<Node> NodeClicked, NodeDoubleClicked, NodeRightClicked;
    public event Action<Node> HoverChanged;

    public TreemapView()
    {
        ClipToBounds = true;
        Focusable = false;
        _debounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _debounce.Tick += (s, e) => { _debounce.Stop(); StartRender(); };
        SizeChanged += (s, e) => _debounce.Start();
    }

    public Node Root { get => _root; set { _root = value; Rerender(); } }
    public Node Selected { get => _selected; set { _selected = value; InvalidateVisual(); } }

    public void Rerender() { _debounce.Stop(); StartRender(); }

    // ---------- layout ----------

    /// <summary>A node's rectangle on the map (recomputed from the root).</summary>
    public Rect? RectOf(Node target)
    {
        if (_root == null || target == null) return null;
        var full = new Rect(0, 0, _bw, _bh);
        if (target == _root) return full;
        if (!_root.IsAncestorOf(target)) return null;
        var path = new List<Node>();
        for (var n = target; n != _root; n = n.Parent) path.Add(n);
        path.Reverse();
        Rect cur = full; Node curNode = _root;
        foreach (var step in path)
        {
            Rect? found = null;
            TreemapCore.Layout(curNode, cur, (c, rc) => { if (c == step) found = rc; });
            if (found == null) return cur.Width > 0 ? cur : null;
            cur = found.Value; curNode = step;
            if (cur.Width < 1 || cur.Height < 1) break;
        }
        return cur;
    }

    public Node HitTest(Point p)
    {
        if (_root == null) return null;
        var scale = PixelScale();
        double px = p.X * scale.X, py = p.Y * scale.Y;
        Node n = _root; Rect r = new(0, 0, _bw, _bh);
        while (n.IsDir && n.Children != null && n.Children.Length > 0 && r.Width >= TreemapCore.MinDirPx && r.Height >= TreemapCore.MinDirPx)
        {
            Node hit = null; Rect hr = default;
            TreemapCore.Layout(n, r, (c, rc) => { if (hit == null && rc.Contains(px, py)) { hit = c; hr = rc; } });
            if (hit == null) break;
            n = hit; r = hr;
        }
        return n;
    }

    Vector PixelScale()
    {
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget == null) return new Vector(1, 1);
        var m = src.CompositionTarget.TransformToDevice;
        return new Vector(m.M11, m.M22);
    }

    // ---------- drawing ----------

    /// <summary>Nothing is drawn while off (map hidden: don't spend CPU and memory).</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) { _renderSeq++; _bmp = null; InvalidateVisual(); } // release the image memory
            else Rerender();
        }
    }
    bool _enabled = true;

    void StartRender()
    {
        if (!_enabled) return;
        var root = _root;
        var sc = PixelScale();
        int w = (int)Math.Round(ActualWidth * sc.X), h = (int)Math.Round(ActualHeight * sc.Y);
        if (w < 4 || h < 4) return;
        int seq = ++_renderSeq;
        var colorOf = ColorOf; var hl = HighlightExt; bool cushion = Cushion;
        Task.Run(() =>
        {
            var px = new int[w * h];
            if (root != null && root.Size > 0)
                new TreemapCore.Painter(px, w, h, colorOf, hl, cushion).Paint(root);
            return px;
        }).ContinueWith(t =>
        {
            if (seq != _renderSeq || t.IsFaulted) return;
            if (_bmp == null || _bmp.PixelWidth != w || _bmp.PixelHeight != h)
                _bmp = new WriteableBitmap(w, h, 96 * sc.X, 96 * sc.Y, PixelFormats.Bgr32, null);
            _bmp.WritePixels(new Int32Rect(0, 0, w, h), t.Result, w * 4, 0);
            _bw = w; _bh = h;
            InvalidateVisual();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    static readonly Pen SelPenOuter = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 4));
    static readonly Pen SelPen = Freeze(new Pen(Brushes.White, 2));
    static readonly Pen HoverPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1));
    static Pen Freeze(Pen p) { p.Freeze(); return p; }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x15, 0x17, 0x1C)), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_bmp == null) return;
        dc.DrawImage(_bmp, new Rect(0, 0, ActualWidth, ActualHeight));
        var sc = PixelScale();
        if (_hover != null && _hover != _selected)
        {
            var hr = RectOf(_hover);
            if (hr is Rect h && h.Width > 2) dc.DrawRectangle(null, HoverPen, Scale(h, sc, 0.5));
        }
        if (_selected != null)
        {
            var r = RectOf(_selected);
            if (r is Rect rr)
            {
                var d = Scale(rr, sc, 1);
                if (d.Width < 4) d = new Rect(d.X - 2, d.Y - 2, Math.Max(4, d.Width + 4), Math.Max(4, d.Height + 4));
                dc.DrawRectangle(null, SelPenOuter, d);
                dc.DrawRectangle(null, SelPen, d);
            }
        }
    }

    static Rect Scale(Rect r, Vector sc, double inset)
    {
        var x = Math.Round(r.X) / sc.X; var y = Math.Round(r.Y) / sc.Y;
        var w = (Math.Round(r.Right) - Math.Round(r.X)) / sc.X; var h = (Math.Round(r.Bottom) - Math.Round(r.Y)) / sc.Y;
        return new Rect(x + inset, y + inset, Math.Max(0, w - 2 * inset), Math.Max(0, h - 2 * inset));
    }

    // ---------- mouse ----------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var n = HitTest(e.GetPosition(this));
        if (n != _hover) { _hover = n; HoverChanged?.Invoke(n); InvalidateVisual(); }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = null; HoverChanged?.Invoke(null); InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var n = HitTest(e.GetPosition(this));
        if (n == null) return;
        if (e.ClickCount == 2) NodeDoubleClicked?.Invoke(n); else NodeClicked?.Invoke(n);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var n = HitTest(e.GetPosition(this));
        if (n != null) { NodeClicked?.Invoke(n); NodeRightClicked?.Invoke(n); }
        e.Handled = true;
    }
}
