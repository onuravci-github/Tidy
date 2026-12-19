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

    /// <summary>Lays out the children in the rectangle, squarified (Children must be sorted by size, descending).</summary>
    public static void Layout(Node dir, Rect r, Action<Node, Rect> place)
    {
        var items = dir.Children;
        if (items == null || items.Length == 0 || dir.Size <= 0 || r.Width <= 0 || r.Height <= 0) return;
        double x = r.X, y = r.Y, w = r.Width, h = r.Height;
        double scale = w * h / dir.Size;
        int count = items.Length, start = 0;
        while (start < count && items[start].Size > 0)
        {
            bool vertical = w >= h; // lay the row along the short side
            double side = vertical ? h : w;
            if (side <= 0) break;
            int end = start; double rowSum = 0, worst = double.MaxValue;
            double maxS = items[start].Size * scale;
            while (end < count && items[end].Size > 0)
            {
                double s = items[end].Size * scale;
                double ns = rowSum + s;
                double ss = side * side, n2 = ns * ns;
                double ratio = Math.Max(ss * maxS / n2, n2 / (ss * s));
                if (end > start && ratio > worst) break;
                worst = ratio; rowSum = ns; end++;
            }
            // gather the remaining very small pieces into the last row
            double thick = rowSum / side;
            double pos = 0;
            for (int i = start; i < end; i++)
            {
                double len = items[i].Size * scale / thick;
                if (i == end - 1) len = side - pos;
                place(items[i], vertical ? new Rect(x, y + pos, thick, Math.Max(0, len)) : new Rect(x + pos, y, Math.Max(0, len), thick));
                pos += len;
            }
            if (vertical) { x += thick; w -= thick; } else { y += thick; h -= thick; }
            start = end;
            if (w < 0.01 || h < 0.01) break;
        }
    }

    const double MinDirPx = 3; // folders smaller than this are not descended into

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
            Layout(curNode, cur, (c, rc) => { if (c == step) found = rc; });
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
        while (n.IsDir && n.Children != null && n.Children.Length > 0 && r.Width >= MinDirPx && r.Height >= MinDirPx)
        {
            Node hit = null; Rect hr = default;
            Layout(n, r, (c, rc) => { if (hit == null && rc.Contains(px, py)) { hit = c; hr = rc; } });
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
                new Painter(px, w, h, colorOf, hl, cushion).Paint(root);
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

    // ---------- pixel painter ----------

    sealed class Painter
    {
        readonly int[] _px; readonly int _w, _h;
        readonly Func<Node, uint> _color; readonly ushort _hl; readonly bool _cushion;
        const double H0 = 0.40, F = 0.88, Ia = 0.30, Is = 0.78;
        static readonly double Lx, Ly, Lz;
        static Painter() { double lx = -1, ly = -1, lz = 10, len = Math.Sqrt(lx * lx + ly * ly + lz * lz); Lx = lx / len; Ly = ly / len; Lz = lz / len; }

        public Painter(int[] px, int w, int h, Func<Node, uint> color, ushort hl, bool cushion)
        { _px = px; _w = w; _h = h; _color = color; _hl = hl; _cushion = cushion; }

        public void Paint(Node root)
        {
            Array.Fill(_px, 0x15171C);
            var s = new double[4];
            Draw(root, new Rect(0, 0, _w, _h), s, H0, true);
        }

        void Draw(Node n, Rect r, double[] parentS, double h, bool isRoot)
        {
            int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y), x1 = (int)Math.Round(r.Right), y1 = (int)Math.Round(r.Bottom);
            if (x1 <= x0 || y1 <= y0) return;
            var s = (double[])parentS.Clone();
            if (!isRoot)
            {
                AddRidge(r.X, r.Right, h, ref s[0], ref s[2]);
                AddRidge(r.Y, r.Bottom, h, ref s[1], ref s[3]);
            }
            bool leaf = !n.IsDir || n.Children == null || n.Children.Length == 0 || n.Size <= 0
                        || (x1 - x0) < MinDirPx || (y1 - y0) < MinDirPx;
            if (leaf)
            {
                uint col = n.IsDir ? 0xFF4A5060 : _color(n);
                bool dim = _hl != 0xFFFF && (n.IsDir || n.Ext != _hl);
                Fill(x0, y0, x1, y1, col, s, dim);
                return;
            }
            Layout(n, r, (c, rc) => Draw(c, rc, s, h * F, false));
        }

        static void AddRidge(double a, double b, double h, ref double s1, ref double s2)
        {
            double d = b - a; if (d <= 0) return;
            s1 += 4 * h * (b + a) / d;
            s2 -= 4 * h / d;
        }

        void Fill(int x0, int y0, int x1, int y1, uint col, double[] s, bool dim)
        {
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(_w, x1); y1 = Math.Min(_h, y1);
            double cr = (col >> 16) & 0xFF, cg = (col >> 8) & 0xFF, cb = col & 0xFF;
            if (dim) { cr = cr * 0.22 + 20; cg = cg * 0.22 + 22; cb = cb * 0.22 + 26; }
            if (!_cushion)
            {
                int fill = Rgb(cr, cg, cb), edge = Rgb(cr * 0.55, cg * 0.55, cb * 0.55);
                bool border = (x1 - x0) >= 3 && (y1 - y0) >= 3;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * _w;
                    for (int x = x0; x < x1; x++)
                        _px[row + x] = border && (x == x1 - 1 || y == y1 - 1) ? edge : fill;
                }
                return;
            }
            for (int y = y0; y < y1; y++)
            {
                double ny = -(2 * s[3] * (y + 0.5) + s[1]);
                int row = y * _w;
                for (int x = x0; x < x1; x++)
                {
                    double nx = -(2 * s[2] * (x + 0.5) + s[0]);
                    double cosa = (nx * Lx + ny * Ly + Lz) / Math.Sqrt(nx * nx + ny * ny + 1);
                    double I = Ia + Is * Math.Max(0, cosa);
                    _px[row + x] = Rgb(cr * I, cg * I, cb * I);
                }
            }
        }

        static int Rgb(double r, double g, double b)
        {
            int R = r > 255 ? 255 : (int)r, G = g > 255 ? 255 : (int)g, B = b > 255 ? 255 : (int)b;
            return (R << 16) | (G << 8) | B;
        }
    }
}
