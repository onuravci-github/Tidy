using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;

namespace Tidy;

/// <summary>Pictures and facts macOS reads inside this process, without another program that could fail to answer.</summary>
public static partial class MacNative
{
    static class IO
    {
        public const string Lib = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
        [DllImport(Lib)] public static extern IntPtr CGImageSourceCreateWithURL(IntPtr url, IntPtr options);
        [DllImport(Lib)] public static extern IntPtr CGImageSourceCreateThumbnailAtIndex(IntPtr source, nuint index, IntPtr options);
    }

    /// <summary>
    /// A picture file (JPEG, PNG, HEIC, TIFF, camera files, Photoshop…) whose longer side has at most this many pixels, turned the way
    /// the camera was held. Null if macOS can't read it. For a background thread.
    /// </summary>
    public static Bitmap DecodeImage(string path, int px)
    {
        if (!Mac || Foundation() == IntPtr.Zero) return null;
        var pool = objc_autoreleasePoolPush(); IntPtr source = IntPtr.Zero, image = IntPtr.Zero;
        try
        {
            source = IO.CGImageSourceCreateWithURL(Url(path), IntPtr.Zero);
            if (source == IntPtr.Zero) return null;
            var options = Send(objc_getClass("NSMutableDictionary"), Sel("dictionary")); IntPtr yes = SendPtr(objc_getClass("NSNumber"), Sel("numberWithBool:"), 1);
            void Set(string key, IntPtr value) => Img.Give2(options, Sel("setObject:forKey:"), value, Sys.Constant(IO.Lib, key));
            Set("kCGImageSourceCreateThumbnailFromImageAlways", yes); Set("kCGImageSourceCreateThumbnailWithTransform", yes); Set("kCGImageSourceThumbnailMaxPixelSize", SendPtr(objc_getClass("NSNumber"), Sel("numberWithInt:"), px));
            image = IO.CGImageSourceCreateThumbnailAtIndex(source, 0, options);
            return ToBitmap(image, px);
        }
        finally { if (image != IntPtr.Zero) Sys.CFRelease(image); if (source != IntPtr.Zero) Sys.CFRelease(source); objc_autoreleasePoolPop(pool); }
    }

    /// <summary>A text of an app's Info.plist (both kinds of file), or null.</summary>
    public static string InfoText(string app, string key)
    {
        if (!Mac || Foundation() == IntPtr.Zero) return null;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var bundle = SendPtr(objc_getClass("NSBundle"), Sel("bundleWithPath:"), Str(app));
            var value = bundle == IntPtr.Zero ? IntPtr.Zero : SendPtr(bundle, Sel("objectForInfoDictionaryKey:"), Str(key));
            return value != IntPtr.Zero && Sys.Is(value, Sel("isKindOfClass:"), objc_getClass("NSString")) != 0 ? Text(value) : null;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    [DllImport("libc")] static extern void _exit(int code);

    /// <summary>
    /// The last step of quitting, when everything is saved. The usual way out runs the clean-up of every loaded framework, and that can
    /// wait without end for a call that is still stuck in one of them; then the window would be gone but not the app.
    /// </summary>
    public static void EndIfStuck() { if (Mac && Worker.AnyRunning) _exit(0); }

#if LOCAL_TESTS
    /// <summary>Ends the program here and now.</summary>
    internal static void End(int code) { if (Mac) _exit(code); else Environment.Exit(code); }

    // the ways to a Finder icon, one by one (--picturetest)
    internal static bool IconObject(string path)
    {
        var pool = objc_autoreleasePoolPush();
        try { return Img.AppKit && SendPtr(Workspace(), Sel("iconForFile:"), Str(path)) != IntPtr.Zero; } finally { objc_autoreleasePoolPop(pool); }
    }

    internal static unsafe Bitmap IconAsTiff(string path)
    {
        if (!Img.AppKit) return null;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var data = Send(SendPtr(Workspace(), Sel("iconForFile:"), Str(path)), Sel("TIFFRepresentation")); if (data == IntPtr.Zero) return null;
            var rep = SendPtr(objc_getClass("NSBitmapImageRep"), Sel("imageRepWithData:"), data); return rep == IntPtr.Zero ? null : ToBitmap(Send(rep, Sel("CGImage")), 128);
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    [DllImport("/System/Library/Frameworks/Metal.framework/Metal")] static extern IntPtr MTLCreateSystemDefaultDevice();
    /// <summary>The graphics card macOS draws with, or null.</summary>
    internal static string GraphicsCard() { var d = MTLCreateSystemDefaultDevice(); return d == IntPtr.Zero ? null : Text(Send(d, Sel("name"))); }
#endif
}
