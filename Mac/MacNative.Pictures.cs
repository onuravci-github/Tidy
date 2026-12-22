using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Tidy;

/// <summary>System calls for pictures (Quick Look, Finder icons) and for the quick search window (pointer, running apps, choosing apps).</summary>
public static partial class MacNative
{
    [StructLayout(LayoutKind.Sequential)] struct CGPoint { public double X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CGSize { public double W, H; }
    [StructLayout(LayoutKind.Sequential)] struct CGRect { public double X, Y, W, H; }

    static unsafe class Img
    {
        const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", Msg = "objc_msgSend";
        [DllImport(CG)] public static extern nuint CGImageGetWidth(IntPtr image);
        [DllImport(CG)] public static extern nuint CGImageGetHeight(IntPtr image);
        [DllImport(CG)] public static extern IntPtr CGColorSpaceCreateWithName(IntPtr name);
        [DllImport(CG)] public static extern IntPtr CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bits, nuint stride, IntPtr space, uint info);
        [DllImport(CG)] public static extern void CGContextSetInterpolationQuality(IntPtr ctx, int quality);
        [DllImport(CG)] public static extern void CGContextDrawImage(IntPtr ctx, CGRect r, IntPtr image);
        [DllImport(CG)] public static extern IntPtr CGEventCreate(IntPtr source);
        [DllImport(CG)] public static extern CGPoint CGEventGetLocation(IntPtr ev);
        [DllImport(CG)] public static extern byte CGEventSourceButtonState(int state, uint button);

        // objc_msgSend with the exact argument types of each method
        [DllImport(ObjC, EntryPoint = Msg)] public static extern IntPtr Send3(IntPtr o, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);
        [DllImport(ObjC, EntryPoint = Msg)] public static extern void Give2(IntPtr o, IntPtr sel, IntPtr a, IntPtr b);
        [DllImport(ObjC, EntryPoint = Msg)] public static extern IntPtr UrlSize(IntPtr o, IntPtr sel, IntPtr url, CGSize size, double scale, nuint types);
        [DllImport(ObjC, EntryPoint = Msg)] public static extern void SetBool(IntPtr o, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool v);

        public static readonly bool AppKit = Load("AppKit");
        public static bool Load(string framework) => NativeLibrary.TryLoad($"/System/Library/Frameworks/{framework}.framework/{framework}", out _);
    }

    static IntPtr Workspace() => Send(objc_getClass("NSWorkspace"), Sel("sharedWorkspace"));
    static bool Can(IntPtr o, string sel) => o != IntPtr.Zero && Sys.Is(o, Sel("respondsToSelector:"), Sel(sel)) != 0;
    static string Text(IntPtr nsString) => nsString == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(nsString, Sel("UTF8String")));
    static string PathOf(IntPtr url) => url == IntPtr.Zero ? null : Text(Send(url, Sel("path")))?.TrimEnd('/');

    // ---------- pictures ----------

    /// <summary>An image as a bitmap whose longer side has at most this many pixels, in sRGB.</summary>
    static unsafe Bitmap ToBitmap(IntPtr img, int max)
    {
        if (img == IntPtr.Zero) return null;
        double w0 = Img.CGImageGetWidth(img), h0 = Img.CGImageGetHeight(img);
        if (w0 < 1 || h0 < 1) return null;
        double k = Math.Min(1, max / Math.Max(w0, h0));
        int w = Math.Max(1, (int)Math.Round(w0 * k)), h = Math.Max(1, (int)Math.Round(h0 * k));
        var space = Img.CGColorSpaceCreateWithName(Sys.Constant("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", "kCGColorSpaceSRGB"));
        if (space == IntPtr.Zero) return null;
        var px = new byte[w * h * 4];
        try
        {
            fixed (byte* b = px)
            {
                var ctx = Img.CGBitmapContextCreate(b, (nuint)w, (nuint)h, 8, (nuint)w * 4, space, 2 | 8192);   // BGRA, premultiplied
                if (ctx == IntPtr.Zero) return null;
                Img.CGContextSetInterpolationQuality(ctx, 3);
                Img.CGContextDrawImage(ctx, new CGRect { W = w, H = h }, img);
                Sys.CFRelease(ctx);
                return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (IntPtr)b, new PixelSize(w, h), new Vector(96, 96), w * 4);
            }
        }
        finally { Sys.CFRelease(space); }
    }

    /// <summary>The Finder icon of one item, or (path null) the icon of all files with this ending: that one never touches a file.</summary>
    public static unsafe Bitmap FinderIcon(string path, string ext, int px)
    {
        if (!Mac || !Img.AppKit) return null;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var ws = Workspace();
            if (path == null && !Can(ws, "iconForFileType:")) return null;
            var icon = SendPtr(ws, Sel(path != null ? "iconForFile:" : "iconForFileType:"), Str(path ?? ext));
            if (icon == IntPtr.Zero) return null;
            var r = new CGRect { W = px, H = px };
            return ToBitmap(Img.Send3(icon, Sel("CGImageForProposedRect:context:hints:"), (IntPtr)(&r), IntPtr.Zero, IntPtr.Zero), px);
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    /// <summary>
    /// What Quick Look draws for a file: a film frame, the first page… Null when it has only an icon. macOS works in another process and
    /// answers when it is ready, or never: after a few questions without an answer Quick Look is left alone for some minutes.
    /// Never asked for icons: it takes them from the same service as Finder, and one that doesn't answer blocks its previews too.
    /// </summary>
    public static async Task<Bitmap> QuickLookPicture(string path, int px)
    {
        if (!Mac) return null;
        if (Volatile.Read(ref _lookMisses) >= LookTries)
        {
            // one question after the pause; the others still get no picture until it is answered
            long since = Interlocked.Read(ref _lookMissed);
            if (Environment.TickCount64 - since < LookPause || Interlocked.CompareExchange(ref _lookMissed, Environment.TickCount64, since) != since) return null;
        }
        // the calls themselves run on a thread of their own, because the first one has to reach the service
        var done = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = await Looks.Ask(() => Img.Load("QuickLookThumbnailing") ? StartQuickLook(path, px, done) : IntPtr.Zero, IntPtr.Zero, 5000).ConfigureAwait(false);
        if (request == IntPtr.Zero) { done.TrySetResult(IntPtr.Zero); return null; }
        if (await Task.WhenAny(done.Task, Task.Delay(LookLimit)).ConfigureAwait(false) != done.Task && done.TrySetResult(IntPtr.Zero))
        {
            Interlocked.Exchange(ref _lookMissed, Environment.TickCount64); Interlocked.Increment(ref _lookMisses);
            _ = Looks.Ask(() => { StopQuickLook(request); Sys.objc_release(request); return true; }, false, 5000);
            return null;
        }
        Volatile.Write(ref _lookMisses, 0);
        var answer = await done.Task.ConfigureAwait(false);
        return await Looks.Ask(() =>
        {
            try { return FromAnswer(answer, px); }
            finally { if (answer != IntPtr.Zero) Sys.objc_release(answer); Sys.objc_release(request); }
        }, null, 5000).ConfigureAwait(false);
    }

    const int LookLimit = 12_000, LookTries = 3, LookPause = 5 * 60_000;
    static readonly Worker Looks = new("Quick Look", 5000);
    static int _lookMisses; static long _lookMissed;   // questions in a row without an answer, and when the last one was

    /// <summary>False while Quick Look is left alone.</summary>
    public static bool QuickLookAnswers => Volatile.Read(ref _lookMisses) < LookTries && Looks.Healthy;

    /// <summary>Returns the request, which belongs to the caller.</summary>
    static unsafe IntPtr StartQuickLook(string path, int px, TaskCompletionSource<IntPtr> done)
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            const nuint Picture = 4;   // QLThumbnailGenerationRequestRepresentationType
            var request = Img.UrlSize(Send(objc_getClass("QLThumbnailGenerationRequest"), Sel("alloc")), Sel("initWithFileAtURL:size:scale:representationTypes:"), Url(path), new CGSize { W = px / 2.0, H = px / 2.0 }, 2, Picture);
            if (request == IntPtr.Zero) return request;
            var generator = Send(objc_getClass("QLThumbnailGenerator"), Sel("sharedGenerator"));
            WithBlock((IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnQuickLook, "v24@?0@8@16", done, block => Img.Give2(generator, Sel("generateBestRepresentationForRequest:completionHandler:"), request, block));
            return request;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    static void StopQuickLook(IntPtr request)
    {
        var pool = objc_autoreleasePoolPush();
        try { Sys.Give(Send(objc_getClass("QLThumbnailGenerator"), Sel("sharedGenerator")), Sel("cancelRequest:"), request); } finally { objc_autoreleasePoolPop(pool); }
    }

    static Bitmap FromAnswer(IntPtr representation, int px)
    {
        if (representation == IntPtr.Zero) return null;
        var pool = objc_autoreleasePoolPush();
        try { return ToBitmap(Send(representation, Sel("CGImage")), px); } finally { objc_autoreleasePoolPop(pool); }
    }

    // comes on any thread. The result is kept for the waiting task, which gives it back
    [UnmanagedCallersOnly]
    static void OnQuickLook(IntPtr block, IntPtr representation, IntPtr error)
    {
        try
        {
            var done = (TaskCompletionSource<IntPtr>)StateOf(block);
            if (representation != IntPtr.Zero) Sys.objc_retain(representation);
            if (!done.TrySetResult(representation) && representation != IntPtr.Zero) Sys.objc_release(representation);   // too late: nobody waits any more
        }
        catch (Exception e) { App.LogError(e); }
    }

    // ---------- completion blocks ----------

    [StructLayout(LayoutKind.Sequential)] struct BlockInfo { public nuint Reserved, Size; public IntPtr Signature; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct Block { public IntPtr Isa; public int Flags, Reserved; public IntPtr Invoke; public BlockInfo* Info; public IntPtr State; }

    static readonly Dictionary<string, IntPtr> BlockInfos = new();
    static IntPtr _stackBlock;

    /// <summary>
    /// Calls a method that takes a block. The block lies on the stack; a method that answers later copies it to the heap itself.
    /// It must be called exactly once, because <see cref="StateOf"/> frees the state.
    /// </summary>
    static unsafe void WithBlock(IntPtr invoke, string signature, object state, Action<IntPtr> call)
    {
        IntPtr info;
        lock (BlockInfos)
        {
            if (_stackBlock == IntPtr.Zero) _stackBlock = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteStackBlock");
            if (!BlockInfos.TryGetValue(signature, out info))
            {
                var i = (BlockInfo*)NativeMemory.AllocZeroed((nuint)sizeof(BlockInfo));
                i->Size = (nuint)sizeof(Block); i->Signature = Marshal.StringToCoTaskMemUTF8(signature);
                BlockInfos[signature] = info = (IntPtr)i;
            }
        }
        var b = new Block { Isa = _stackBlock, Flags = 1 << 30 /* has a signature */, Invoke = invoke, Info = (BlockInfo*)info, State = GCHandle.ToIntPtr(GCHandle.Alloc(state)) };
        call((IntPtr)(&b));
    }

    static unsafe object StateOf(IntPtr block) { var h = GCHandle.FromIntPtr(((Block*)block)->State); var state = h.Target; h.Free(); return state; }

    // ---------- apps ----------

    /// <summary>The packages of the apps that are open and have a Dock icon.</summary>
    public static HashSet<string> RunningApps()
    {
        var set = new HashSet<string>(NameForm.Paths);
        if (!Mac || !Img.AppKit) return set;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var apps = Send(Workspace(), Sel("runningApplications")); long n = apps == IntPtr.Zero ? 0 : (long)Send(apps, Sel("count"));
            for (long i = 0; i < n; i++)
            {
                var app = SendPtr(apps, Sel("objectAtIndex:"), (IntPtr)i);
                if (Send(app, Sel("activationPolicy")) != IntPtr.Zero || PathOf(Send(app, Sel("bundleURL"))) is not { Length: > 0 } p) continue;
                // Safari really lives in a sealed place; everybody knows it in Applications
                set.Add(p.Contains("/Cryptexes/", StringComparison.Ordinal) ? "/Applications/" + Path.GetFileName(p) : p);
            }
        }
        catch (Exception e) { App.LogError(e); }
        finally { objc_autoreleasePoolPop(pool); }
        return set;
    }

    /// <summary>The name Finder shows for an app, in the user's language ("Hesap Makinesi"), without ".app". Null if macOS doesn't tell.</summary>
    public static string ShownName(string app)
    {
        if (!Mac || Foundation() == IntPtr.Zero) return null;
        var pool = objc_autoreleasePoolPush();
        try
        {
            var name = Text(SendPtr(Send(objc_getClass("NSFileManager"), Sel("defaultManager")), Sel("displayNameAtPath:"), Str(app)))?.Normalize();
            return name == null ? null : name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    /// <summary>
    /// Lets the user choose apps or files. Avalonia's own dialog leaves out everything that is a folder on the disk, and apps are
    /// folders. Main thread only.
    /// </summary>
    public static Task<List<string>> ChooseApps(Window owner, string folder, string message, string button)
    {
        var done = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Mac || !Img.AppKit) { done.SetResult(new()); return done.Task; }
        ShowPanel(owner, folder, message, button, done);
        return done.Task;
    }

    static unsafe void ShowPanel(Window owner, string folder, string message, string button, TaskCompletionSource<List<string>> done)
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            var panel = Send(objc_getClass("NSOpenPanel"), Sel("openPanel"));
            if (panel == IntPtr.Zero) { done.SetResult(new()); return; }
            Img.SetBool(panel, Sel("setCanChooseFiles:"), true); Img.SetBool(panel, Sel("setCanChooseDirectories:"), false);
            Img.SetBool(panel, Sel("setAllowsMultipleSelection:"), true); Img.SetBool(panel, Sel("setTreatsFilePackagesAsDirectories:"), false);
            Sys.Give(panel, Sel("setDirectoryURL:"), Url(folder)); Sys.Give(panel, Sel("setMessage:"), Str(message)); Sys.Give(panel, Sel("setPrompt:"), Str(button));
            Sys.objc_retain(panel);   // until the answer is there
            var window = NSWindow(owner);
            WithBlock((IntPtr)(delegate* unmanaged<IntPtr, nint, void>)&OnPanel, "v16@?0q8", (panel, done), block =>
            {
                if (window != IntPtr.Zero) Img.Give2(panel, Sel("beginSheetModalForWindow:completionHandler:"), window, block);
                else Sys.Give(panel, Sel("beginWithCompletionHandler:"), block);
            });
        }
        catch (Exception e) { App.LogError(e); done.TrySetResult(new()); }
        finally { objc_autoreleasePoolPop(pool); }
    }

    [UnmanagedCallersOnly]
    static void OnPanel(IntPtr block, nint response)
    {
        try
        {
            var (panel, done) = ((IntPtr, TaskCompletionSource<List<string>>))StateOf(block); var list = new List<string>();
            if (response == 1)   // NSModalResponseOK
            {
                var urls = Send(panel, Sel("URLs")); long n = urls == IntPtr.Zero ? 0 : (long)Send(urls, Sel("count"));
                for (long i = 0; i < n; i++) if (PathOf(SendPtr(urls, Sel("objectAtIndex:"), (IntPtr)i)) is { Length: > 0 } p) list.Add(p);
            }
            Sys.objc_release(panel); done.TrySetResult(list);
        }
        catch (Exception e) { App.LogError(e); }
    }

    // ---------- pointer and window ----------

    /// <summary>The mouse pointer in screen points from the top left of the main screen; null on other systems.</summary>
    public static PixelPoint? Pointer()
    {
        if (!Mac) return null;
        var e = Img.CGEventCreate(IntPtr.Zero);
        if (e == IntPtr.Zero) return null;
        var p = Img.CGEventGetLocation(e); Sys.CFRelease(e);
        return new PixelPoint((int)p.X, (int)p.Y);
    }

    /// <summary>Is the left mouse button held down, in whatever app?</summary>
    public static bool LeftDown => Mac && Img.CGEventSourceButtonState(0, 0) != 0;

    static IntPtr NSWindow(Window w) => Mac && w?.TryGetPlatformHandle() is IMacOSTopLevelPlatformHandle h ? h.NSWindow : IntPtr.Zero;

    /// <summary>
    /// A small window over everything: on the Space the user is in, also over a full screen app. macOS draws no shadow (it would keep the
    /// shape the window had first; ours is drawn) and no opening animation.
    /// </summary>
    public static void Float(Window w)
    {
        var h = NSWindow(w);
        if (h == IntPtr.Zero) return;
        Img.SetBool(h, Sel("setHasShadow:"), false);
        Sys.Give(h, Sel("setLevel:"), 25);
        Sys.Give(h, Sel("setCollectionBehavior:"), 1 | 16 | 64 | 256);   // all Spaces, stays put, not in ⌘`, beside full screen apps
        Sys.Give(h, Sel("setAnimationBehavior:"), 2);
    }
}
