using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace Tidy;

/// <summary>The main window's own buttons (red, yellow, green) and the About window. The same way as in the Creaps Hub, where it was tried on a real Mac.</summary>
public static unsafe partial class MacNative
{
    static class Bar
    {
        [StructLayout(LayoutKind.Sequential)] public struct Frame { public double X, Y, W, H; }
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern Frame RectArm(IntPtr o, IntPtr sel);
        [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")] static extern void RectX64(Frame* result, IntPtr o, IntPtr sel);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern void SetFrame(IntPtr o, IntPtr sel, Frame r);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr At(IntPtr o, IntPtr sel, double x, double y);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Get(IntPtr o, IntPtr sel, nint arg);
        public static Frame Rect(IntPtr o) { if (Arm) return RectArm(o, Sel("frame")); Frame r; RectX64(&r, o, Sel("frame")); return r; }
    }

    static IntPtr[] WindowButtons(IntPtr w) => new nint[] { 0, 1, 2 }.Select(i => Bar.Get(w, Sel("standardWindowButton:"), i)).ToArray();   // close, minimize, zoom

    /// <summary>
    /// Puts the Mac's own window buttons in the middle of a title bar that is higher than the usual one: the system's bar gets that
    /// height and the buttons their place in it. macOS moves them back when the window changes, so this is called again then.
    /// </summary>
    public static void CenterWindowButtons(Window window, double height, double left)
    {
        var w = NSWindow(window);
        if (w == IntPtr.Zero) return;
        var b = WindowButtons(w);
        if (b.Contains(IntPtr.Zero)) return;
        var bar = Send(b[0], Sel("superview")); var holder = bar == IntPtr.Zero ? IntPtr.Zero : Send(bar, Sel("superview"));
        if (holder == IntPtr.Zero) return;
        var all = Bar.Rect(w); var f = Bar.Rect(holder); var first = Bar.Rect(b[0]);
        double step = Bar.Rect(b[1]).X - first.X;
        if (step is < 10 or > 60 || all.H < height) return;   // not the layout this knows
        if (f.H != height || f.Y != all.H - height) Bar.SetFrame(holder, Sel("setFrame:"), new() { X = f.X, Y = all.H - height, W = f.W, H = height });
        double y = Math.Round((height - first.H) / 2);
        if (first.Y == y && first.X == left) return;
        for (int i = 0; i < 3; i++) Bar.At(b[i], Sel("setFrameOrigin:"), left + i * step, y);
    }

    /// <summary>The system's own "About" window; it takes icon and version from Info.plist.</summary>
    public static void ShowAbout() { if (Mac) Sys.Give(Send(objc_getClass("NSApplication"), Sel("sharedApplication")), Sel("orderFrontStandardAboutPanel:"), IntPtr.Zero); }

#if LOCAL_TESTS
    [DllImport(ObjC)] static extern IntPtr object_getClassName(IntPtr o);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr MouseEvent(IntPtr o, IntPtr sel, nuint type, double x, double y, nuint flags, double time, nint window, IntPtr context, nint number, nint clicks, float pressure);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr KeyEvent(IntPtr o, IntPtr sel, nuint type, double x, double y, nuint flags, double time, nint window, IntPtr context, IntPtr chars, IntPtr plain, byte repeat, ushort code);
    const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    [DllImport(Graphics)] static extern byte CGPreflightPostEventAccess();
    [DllImport(Graphics)] static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, double x, double y, uint button);
    [DllImport(Graphics)] static extern void CGEventPost(uint tap, IntPtr ev);
    [DllImport(Graphics)] static extern void CGEventSetIntegerValueField(IntPtr ev, uint field, long value);

    /// <summary>The middle of the close button from the window's upper left corner, and what a click at a point of the title bar would reach.</summary>
    internal static (double x, double y, string hit) WindowButtonPlace(Window window, Point at)
    {
        var w = NSWindow(window); var b = WindowButtons(w)[0]; var r = Bar.Rect(b); var h = Bar.Rect(Send(Send(b, Sel("superview")), Sel("superview"))); double top = Bar.Rect(w).H;
        var view = Bar.At(Send(Send(w, Sel("contentView")), Sel("superview")), Sel("hitTest:"), at.X, top - at.Y);
        return (h.X + r.X + r.W / 2, top - (h.Y + r.Y + r.H / 2), view == IntPtr.Zero ? "nothing" : Marshal.PtrToStringUTF8(object_getClassName(view)));
    }

    /// <summary>A press or release of the left button handed to the window itself, as macOS would (no permission needed).</summary>
    internal static void SendMouse(Window window, Point at, bool down)
    {
        var w = NSWindow(window); double top = Bar.Rect(w).H;
        var e = MouseEvent(objc_getClass("NSEvent"), Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"), down ? 1u : 2u, at.X, top - at.Y, 0, Environment.TickCount64 / 1000.0, Send(w, Sel("windowNumber")), IntPtr.Zero, 0, 1, down ? 1 : 0);
        Sys.Give(w, Sel("sendEvent:"), e);
    }

    /// <summary>A key with ⌘ handed to the app the way macOS does it: first to the menus, then to the window.</summary>
    internal static void SendCommandKey(Window window, ushort code, string chars, bool arrow = false)
    {
        var w = NSWindow(window); var app = Send(objc_getClass("NSApplication"), Sel("sharedApplication"));
        foreach (var type in new nuint[] { 10, 11 })   // down, up
            Sys.Give(app, Sel("sendEvent:"), KeyEvent(objc_getClass("NSEvent"), Sel("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"), type, 0, 0, (1u << 20) | (arrow ? (1u << 21) | (1u << 23) : 0), Environment.TickCount64 / 1000.0, Send(w, Sel("windowNumber")), IntPtr.Zero, Str(chars), Str(chars), 0, code));
    }

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint WindowAt(IntPtr o, IntPtr sel, double x, double y, nint below);
    /// <summary>Which window macOS has on top at a point of ours, of any app: "ours", or another number. And who is active.</summary>
    internal static string OnTopAt(Window window, Point at)
    {
        var w = NSWindow(window); var f = Bar.Rect(w); var number = Bar.Get(w, Sel("windowNumber"), 0); var top = WindowAt(objc_getClass("NSWindow"), Sel("windowNumberAtPoint:belowWindowWithWindowNumber:"), f.X + at.X, f.Y + f.H - at.Y, 0);
        var app = Send(objc_getClass("NSApplication"), Sel("sharedApplication")); return $"on top: {(top == number ? "ours" : "window " + top + ", ours is " + number)}, app active {Sys.Is(app, Sel("isActive"), IntPtr.Zero) != 0}, key {Send(app, Sel("keyWindow")) == w}, takes no clicks {Sys.Is(w, Sel("ignoresMouseEvents"), IntPtr.Zero) != 0}";
    }

    /// <summary>May this process move the real mouse (Accessibility)? Asking shows no question.</summary>
    internal static bool MayUseMouse => Mac && CGPreflightPostEventAccess() != 0;
    /// <summary>The real mouse, in points of the screen. 5 move, 1 press, 6 drag, 2 release.</summary>
    internal static void PostMouse(PixelPoint at, uint type) { var e = CGEventCreateMouseEvent(IntPtr.Zero, type, at.X, at.Y, 0); if (e == IntPtr.Zero) return; if (type is 1 or 2) CGEventSetIntegerValueField(e, 1 /* click state */, 1); CGEventPost(0, e); Sys.CFRelease(e); }
#endif
}
