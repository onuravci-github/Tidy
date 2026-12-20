using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tidy;

/// <summary>
/// Gets previews from the Windows thumbnail cache (the one Explorer uses): images, videos, PDFs…
/// Runs on background STA threads; the most recently requested loads first (the visible rows).
/// </summary>
/// <summary>Preview result: the real thumbnail or (if none) the icon of the program that opens the file.</summary>
public sealed record Pic(ImageSource Image, bool IsIcon);

public static class Thumbs
{
    static readonly object _lock = new();
    static readonly LinkedList<(string path, int size, int iconSize, bool tryThumb, Action<Pic> done)> _queue = new();
    static readonly Dictionary<string, Pic> _cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> _order = new();      // small (row) previews
    static readonly LinkedList<string> _orderBig = new();   // large previews (~1 MB): only a few are kept
    static readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim _signal = new(0);
    static bool _started;
    const int MaxCache = 1000, MaxBig = 16, MaxQueue = 150;

    static string Key(string path, int size, bool tryThumb) => size + (tryThumb ? "|t|" : "|i|") + path;

    /// <summary>Empties the preview cache (memory trimming).</summary>
    public static void ClearCache()
    {
        lock (_lock) { _cache.Clear(); _order.Clear(); _orderBig.Clear(); _queue.Clear(); }
    }

    /// <summary>Returns it immediately if it is in the cache.</summary>
    public static Pic Cached(string path, int size, bool tryThumb)
    {
        lock (_lock) return _cache.TryGetValue(Key(path, size, tryThumb), out var s) ? s : null;
    }

    /// <summary>
    /// Requests a preview: if <paramref name="tryThumb"/>, the real thumbnail first, otherwise the program's icon
    /// (at <paramref name="iconSize"/>). When ready, <paramref name="done"/> is called on the UI thread.
    /// </summary>
    /// <summary>Lets an earlier failed load be tried again (pinned app icons: the shell sometimes fails while busy).</summary>
    public static void Unfail(string path, int size, bool tryThumb) { lock (_lock) _failed.Remove(Key(path, size, tryThumb)); }

    public static void Request(string path, int size, int iconSize, bool tryThumb, Action<Pic> done)
    {
        var key = Key(path, size, tryThumb);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var hit)) { done(hit); return; }
            if (_failed.Contains(key)) return;
            _queue.AddFirst((path, size, iconSize, tryThumb, done));
            while (_queue.Count > MaxQueue) _queue.RemoveLast(); // old requests that have scrolled off screen
            if (!_started)
            {
                _started = true;
                for (int i = 0; i < 3; i++)
                {
                    var t = new Thread(Worker) { IsBackground = true, Name = "thumb" + i, Priority = ThreadPriority.BelowNormal };
                    t.SetApartmentState(ApartmentState.STA);
                    t.Start();
                }
            }
        }
        _signal.Release();
    }

    static void Worker()
    {
        var disp = Application.Current?.Dispatcher;
        while (true)
        {
            _signal.Wait();
            (string path, int size, int iconSize, bool tryThumb, Action<Pic> done) item;
            lock (_lock)
            {
                if (_queue.Count == 0) continue;
                item = _queue.First.Value; _queue.RemoveFirst();
            }
            var key = Key(item.path, item.size, item.tryThumb);
            Pic pic;
            lock (_lock) _cache.TryGetValue(key, out pic);
            if (pic == null)
            {
                pic = Load(item.path, item.size, item.iconSize, item.tryThumb);
                lock (_lock)
                {
                    if (pic == null) { _failed.Add(key); continue; }
                    if (!_cache.ContainsKey(key))
                    {
                        _cache[key] = pic;
                        var ord = item.size > 128 ? _orderBig : _order;
                        int max = item.size > 128 ? MaxBig : MaxCache;
                        ord.AddLast(key);
                        while (ord.Count > max) { _cache.Remove(ord.First.Value); ord.RemoveFirst(); }
                    }
                }
            }
            var result = pic;
            disp?.BeginInvoke(() => item.done(result));
        }
    }

    static Pic Load(string path, int size, int iconSize, bool tryThumb)
    {
        try
        {
            SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var f);
            try
            {
                if (tryThumb && Get(f, size, SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK) is BitmapSource t) return new Pic(t, false);
                // no thumbnail: like Explorer, the icon of the program that opens the file (Illustrator, Photoshop, Excel…)
                return Get(f, iconSize, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK) is BitmapSource i ? new Pic(i, true) : null;
            }
            finally { Marshal.ReleaseComObject(f); }
        }
        catch { return null; }
    }

    static BitmapSource Get(IShellItemImageFactory f, int size, int flags)
    {
        IntPtr hbm = IntPtr.Zero;
        try
        {
            int hr = f.GetImage(new SIZE { cx = size, cy = size }, flags, out hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return null;
            return FromHBitmap(hbm);
        }
        catch { return null; }
        finally { if (hbm != IntPtr.Zero) DeleteObject(hbm); }
    }

    /// <summary>Converts the bitmap from the shell to a BitmapSource (keeping transparency, always top-down).</summary>
    static BitmapSource FromHBitmap(IntPtr hbm)
    {
        if (GetObject(hbm, Marshal.SizeOf<DIBSECTION>(), out DIBSECTION ds) != 0 && ds.bmWidth > 0 && ds.bmHeight > 0)
        {
            int w = ds.bmWidth, h = ds.bmHeight, stride = w * 4;
            var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var buf = new byte[stride * h];
            IntPtr dc = GetDC(IntPtr.Zero);
            int lines;
            try { lines = GetDIBits(dc, hbm, 0, (uint)h, buf, ref bi, 0); }
            finally { ReleaseDC(IntPtr.Zero, dc); }
            if (lines == h)
            {
                bool anyAlpha = false;
                if (ds.bmBitsPixel == 32) for (int i = 3; i < buf.Length; i += 4) if (buf[i] != 0) { anyAlpha = true; break; }
                var bs = BitmapSource.Create(w, h, 96, 96, anyAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32, null, buf, stride);
                bs.Freeze();
                return bs;
            }
        }
        var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }

    /// <summary>Is it worth trying a preview for this file type?</summary>
    public static bool Worth(Node n)
    {
        if (n.IsDir) return false;
        var k = Kinds.Of(n);
        if (k is Kind.Image or Kind.Video) return true;
        var e = ExtTable.Name(n.Ext);
        return e is "pdf" or "psd" or "ai" or "eps" or "svg" or "heic" or "webp" or "avif" or "blend" or "fbx" or "obj" or "stl" or "3mf" or "glb" or "gltf";
    }

    const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4, SIIGBF_THUMBNAILONLY = 0x8;

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DIBSECTION
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int dsBitfields0, dsBitfields1, dsBitfields2;
        public IntPtr dshSection;
        public int dsOffset;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory ppv);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out DIBSECTION ds);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int pad0, pad1, pad2; // room for the colour table/masks (so GetDIBits doesn't overflow)
    }
}
