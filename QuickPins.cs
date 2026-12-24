namespace Tidy;

/// <summary>
/// The pinned apps under the quick search box, the parts Windows and Mac share: rows of twelve equal tiles, where a dragged one lands,
/// and how an icon is fitted so that icons of every shape look like one set.
/// </summary>
public static class PinGrid
{
    public const int Columns = 12, Max = 24;
    public const double Tile = 48, Gap = 8, Pitch = Tile + Gap;
    /// <summary>The longer side of what is visible of an icon.</summary>
    public const double Icon = 32;

    /// <summary>The place between two tiles that is nearest to a point (measured from the first tile), and where to draw the mark for it.</summary>
    public static (int index, double x, double y) At(double x, double y, int count)
    {
        int rows = Math.Max(1, (count + Columns - 1) / Columns);
        int row = Math.Clamp((int)Math.Floor((y + Gap / 2) / Pitch), 0, rows - 1);
        int inRow = Math.Min(Columns, count - row * Columns);
        int slot = Math.Clamp((int)Math.Round((x + Gap / 2) / Pitch), 0, Math.Max(0, inRow));
        return (row * Columns + slot, slot * Pitch - Gap / 2, row * Pitch);
    }
}

/// <summary>What is visible of an icon: its middle and longer side (as parts of the picture), and whether it would vanish on a black tile.</summary>
public readonly record struct IconLook(double X, double Y, double Size, bool Dark)
{
    /// <summary>Some icons fill their picture, others have a wide empty edge: the size of the picture that shows them all equally big.</summary>
    public double Shown => PinGrid.Icon / Math.Clamp(Size, 0.25, 1);

    /// <param name="px">Four bytes a pixel, colours multiplied by the last one (alpha); the order of the colours doesn't matter much here.</param>
    public static IconLook Of(byte[] px, int w, int h)
    {
        int l = w, t = h, r = -1, b = -1; long seen = 0, sum = 0, bright = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, a = px[i + 3];
                if (a < 32) continue;
                if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > b) b = y;
                if (a < 128) continue;
                int light = (px[i] + 2 * px[i + 1] + px[i + 2]) / 4 * 255 / a;
                seen++; sum += light; if (light > 95) bright++;
            }
        if (r < 0 || seen == 0) return new(0.5, 0.5, 1, false);
        return new((l + r + 1) / 2.0 / w, (t + b + 1) / 2.0 / h, Math.Max((r - l + 1) / (double)w, (b - t + 1) / (double)h), sum / seen < 60 && bright * 8 < seen);
    }

    /// <summary>
    /// Windows gives the icons of Store apps (Settings, Calculator) on a square plate of one colour. Takes that plate out, so the drawing
    /// itself stands on the black tile like the others. False if there is no such plate; the pixels are as they were then.
    /// </summary>
    public static bool TakePlateOff(byte[] px, int w, int h)
    {
        const int Same = 6, Near = 22;   // the edge has to be exactly one colour; inside, a faint shadow on the plate goes with it
        if (w < 16 || h < 16 || px[3] != 255) return false;
        int b0 = px[0], g0 = px[1], r0 = px[2];
        int Far(int i) => Math.Max(Math.Abs(px[i] - b0), Math.Max(Math.Abs(px[i + 1] - g0), Math.Abs(px[i + 2] - r0)));
        for (int k = 0; k < w; k++) foreach (int i in new[] { k * 4, ((h - 1) * w + k) * 4 }) if (px[i + 3] != 255 || Far(i) > Same) return false;
        for (int k = 0; k < h; k++) foreach (int i in new[] { k * w * 4, (k * w + w - 1) * 4 }) if (px[i + 3] != 255 || Far(i) > Same) return false;
        var far = new int[w * h]; int plate = 0;
        for (int p = 0; p < far.Length; p++) { far[p] = Far(p * 4); if (far[p] <= Near) plate++; }
        if (plate * 3 < far.Length || plate == far.Length) return false;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = y * w + x, i = p * 4;
                if (far[p] <= Near) { px[i] = px[i + 1] = px[i + 2] = px[i + 3] = 0; continue; }
                // at the edge of the drawing the plate shines through: as much of it as the strongest neighbour tells
                int most = far[p]; bool edge = false;
                for (int yy = Math.Max(0, y - 1); yy <= Math.Min(h - 1, y + 1); yy++)
                    for (int xx = Math.Max(0, x - 1); xx <= Math.Min(w - 1, x + 1); xx++) { int f = far[yy * w + xx]; if (f <= Near) edge = true; if (f > most) most = f; }
                if (!edge || most == far[p]) continue;
                double a = far[p] / (double)most;
                byte Mix(int c, int c0) => (byte)Math.Clamp(c - c0 * (1 - a), 0, 255 * a);
                px[i] = Mix(px[i], b0); px[i + 1] = Mix(px[i + 1], g0); px[i + 2] = Mix(px[i + 2], r0); px[i + 3] = (byte)(255 * a);
            }
        return true;
    }
}
