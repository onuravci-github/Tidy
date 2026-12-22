#if MAC
using Avalonia;
#else
using System.Windows;
#endif

namespace Tidy;

/// <summary>Squarified treemap layout and pixel painting; no window code, shared by Windows and Mac.</summary>
public static class TreemapCore
{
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

    public const double MinDirPx = 3; // folders smaller than this are not descended into

    // ---------- pixel painter ----------

    public sealed class Painter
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
