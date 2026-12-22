using System.Buffers.Binary;
using System.IO;
using Avalonia.Media.Imaging;

namespace Tidy;

/// <summary>
/// The icon of an app from the app's own files, without asking macOS: the .icns file named in Info.plist holds the icon in many
/// sizes, most of them as ordinary PNG pictures. For when the icon service doesn't answer.
/// </summary>
public static class AppIconFile
{
    const int MaxBytes = 40 << 20;

    /// <summary>The app's .icns file, or null (iPad apps and a few of Apple's have none).</summary>
    public static string Find(string app)
    {
        var res = Path.Combine(app, "Contents", "Resources"); var name = MacNative.InfoText(app, "CFBundleIconFile");
        foreach (var n in new[] { name, "AppIcon" })
        {
            if (string.IsNullOrWhiteSpace(n) || n.Contains("..") || Path.IsPathRooted(n)) continue;
            foreach (var f in new[] { Path.Combine(res, n), Path.Combine(res, n + ".icns") }) if (f.EndsWith(".icns", StringComparison.OrdinalIgnoreCase) && File.Exists(f)) return f;
        }
        return null;
    }

    /// <summary>The app's icon with this many pixels, or null. Reads files: for a background thread.</summary>
    public static Bitmap Read(string app, int px)
    {
        var file = Find(app);
        if (file == null || new FileInfo(file).Length is 0 or > MaxBytes) return null;
        var data = File.ReadAllBytes(file); var (at, length) = Png(data, px);
        // very old icons have no PNG in them; ImageIO knows those, and it works inside this process too
        if (length == 0) return MacNative.DecodeImage(file, px);
        using var s = new MemoryStream(data, at, length); return Bitmap.DecodeToWidth(s, px);
    }

    /// <summary>Where the best PNG of an .icns file is: the smallest that has enough pixels, else the largest. Length 0 if there is none.</summary>
    internal static (int at, int length) Png(ReadOnlySpan<byte> d, int px)
    {
        // "icns", length of the file; then parts: four letters, length with these eight bytes, content. All numbers big-endian
        (int at, int length) best = default; int width = 0;
        if (d.Length < 8 || !d[..4].SequenceEqual("icns"u8)) return best;
        for (int i = 8; i + 8 <= d.Length;)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(d[(i + 4)..]);
            if (n < 8 || n > d.Length - i) break;
            var part = d.Slice(i + 8, n - 8);
            if (part.Length > 24 && part[..8].SequenceEqual(Signature))
            {
                int w = BinaryPrimitives.ReadInt32BigEndian(part[16..]);
                if (width < px ? w > width : w >= px && w < width) { width = w; best = (i + 8, n - 8); }
            }
            i += n;
        }
        return best;
    }

    static ReadOnlySpan<byte> Signature => new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 };
}
