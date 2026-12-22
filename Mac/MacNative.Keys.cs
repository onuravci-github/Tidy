using System.Runtime.InteropServices;

namespace Tidy;

/// <summary>What is on a key with the current keyboard layout, and which shortcuts macOS uses itself (main thread only).</summary>
public static unsafe partial class MacNative
{
    static class Hot
    {
        [DllImport(Sys.Carbon)] public static extern int CopySymbolicHotKeys(IntPtr* list);
        [DllImport(Sys.CoreFoundation)] public static extern nint CFArrayGetCount(IntPtr array);
        [DllImport(Sys.CoreFoundation)] public static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
        [DllImport(Sys.CoreFoundation)] public static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
        [DllImport(Sys.CoreFoundation)] public static extern byte CFNumberGetValue(IntPtr number, nint type, long* value);
        [DllImport(Sys.CoreFoundation)] public static extern byte CFBooleanGetValue(IntPtr value);
        [DllImport(Sys.CoreFoundation)] public static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    }

    /// <summary>What the current keyboard layout has on this key ("Ş"), in capitals. Null if it can't tell.</summary>
    public static string KeyCap(KeyPlace key) => Ask(key, KeyCap);

    static T Ask<T>(KeyPlace key, Func<KeyPlace, IntPtr, T> what)
    {
        if (!OperatingSystem.IsMacOS() || !key.Typed || key.Mac < 0) return default;
        try
        {
            var source = Sys.TISCopyCurrentKeyboardLayoutInputSource();
            if (source == IntPtr.Zero) return default;
            try { return what(key, source); } finally { Sys.CFRelease(source); }
        }
        catch (Exception e) { App.LogError(e); return default; }
    }

    /// <summary>What the key types alone and with Shift.</summary>
    static (char? plain, char? shifted) Chars(KeyPlace key, IntPtr source)
    {
        var data = Sys.TISGetInputSourceProperty(source, Sys.Constant(Sys.Carbon, "kTISPropertyUnicodeKeyLayoutData"));   // owned by the source
        if (data == IntPtr.Zero) return default;
        var layout = Sys.CFDataGetBytePtr(data); uint keyboard = Sys.LMGetKbdType();
        return (Typed(layout, keyboard, key.Mac, 0), Typed(layout, keyboard, key.Mac, 2 /* shiftKey >> 8 */));
    }

    static string KeyCap(KeyPlace key, IntPtr source)
    {
        var (plain, shifted) = Chars(key, source);
        // French keyboards have the digits on the second level
        if (key.Name.StartsWith("Digit", StringComparison.Ordinal) && plain is not (>= '0' and <= '9') && shifted is >= '0' and <= '9') return shifted.ToString();
        return plain is char c && char.IsLetter(c) && shifted is char s && char.IsLetter(s) ? s.ToString() : plain?.ToString();
    }

    static char? Typed(IntPtr layout, uint keyboard, int code, uint held)
    {
        uint dead = 0; nuint length = 0; var text = stackalloc char[4];
        return Sys.UCKeyTranslate(layout, (ushort)code, 0 /* key down */, held, keyboard, 1 /* no dead keys */, &dead, 4, &length, text) == 0 && length == 1 && !char.IsControl(text[0]) && !char.IsWhiteSpace(text[0]) ? text[0] : null;
    }

#if LOCAL_TESTS
    [DllImport(Sys.Carbon)] static extern IntPtr TISCreateInputSourceList(IntPtr properties, byte all);
    [DllImport(Sys.CoreFoundation)] static extern byte CFStringGetCString(IntPtr text, byte* buffer, nint size, uint encoding);

    /// <summary>Tests: what an installed layout, switched on or not, has on these keys. Null if there is no such layout.</summary>
    public static string[] KeyCaps(string layoutId, params string[] keys) => Keys(layoutId, KeyCap, keys);
    /// <summary>Tests: the letters of these keys in shortcuts, "-" for none.</summary>
    public static string[] KeyLetters(string layoutId, params string[] keys) => Keys(layoutId, (k, s) => LetterOf(k, Chars(k, s).plain) ?? "-", keys);

    static string[] Keys(string layoutId, Func<KeyPlace, IntPtr, string> what, string[] keys)
    {
        var list = TISCreateInputSourceList(IntPtr.Zero, 1);
        if (list == IntPtr.Zero) return null;
        try
        {
            var idKey = Sys.Constant(Sys.Carbon, "kTISPropertyInputSourceID"); var id = stackalloc byte[256];
            for (nint i = 0, n = Hot.CFArrayGetCount(list); i < n; i++)
            {
                var source = Hot.CFArrayGetValueAtIndex(list, i); var name = Sys.TISGetInputSourceProperty(source, idKey);
                if (name != IntPtr.Zero && CFStringGetCString(name, id, 256, 0x08000100) != 0 && Marshal.PtrToStringUTF8((IntPtr)id) == layoutId) return keys.Select(k => what(KeyPlace.Named(k), source)).ToArray();
            }
            return null;
        }
        finally { Sys.CFRelease(list); }
    }
#endif

    /// <summary>The letter this key has in shortcuts such as ⌘C. Keyboards without Latin letters keep the usual places.</summary>
    public static string KeyLetter(KeyPlace key) => LetterOf(key, Ask(key, Chars).plain);

    /// <param name="plain">What the key types without Shift. Capitals would mislead: on a Turkish keyboard "I" is the capital of ı, and i has "İ".</param>
    internal static string LetterOf(KeyPlace key, char? plain)
    {
        if (plain is char c && char.IsAsciiLetter(c)) return char.ToUpperInvariant(c).ToString();
        return key.Name.Length == 1 && plain is null or > '\u024F' ? key.Name : null;
    }

    /// <summary>Is this one of the shortcuts that are switched on in System Settings → Keyboard (Spotlight, screenshots, Spaces…)?</summary>
    public static bool IsSystemShortcut(uint code, uint mods)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        const uint Utf8 = 0x08000100; const nint Int64 = 4;   // kCFStringEncodingUTF8, kCFNumberSInt64Type
        const uint Held = Hotkey.Command | Hotkey.Shift | Hotkey.Option | Hotkey.Control;   // arrows and F keys carry extra marks (fn)
        IntPtr list = IntPtr.Zero, keyCode = IntPtr.Zero, keyMods = IntPtr.Zero, keyOn = IntPtr.Zero;
        try
        {
            if (Hot.CopySymbolicHotKeys(&list) != 0 || list == IntPtr.Zero) return false;
            keyCode = Hot.CFStringCreateWithCString(IntPtr.Zero, "kHISymbolicHotKeyCode", Utf8); keyMods = Hot.CFStringCreateWithCString(IntPtr.Zero, "kHISymbolicHotKeyModifiers", Utf8); keyOn = Hot.CFStringCreateWithCString(IntPtr.Zero, "kHISymbolicHotKeyEnabled", Utf8);
            for (nint i = 0, n = Hot.CFArrayGetCount(list); i < n; i++)
            {
                var d = Hot.CFArrayGetValueAtIndex(list, i);   // this and its values belong to the list
                IntPtr on = Hot.CFDictionaryGetValue(d, keyOn), c = Hot.CFDictionaryGetValue(d, keyCode), m = Hot.CFDictionaryGetValue(d, keyMods); long cv, mv;
                if (on == IntPtr.Zero || c == IntPtr.Zero || m == IntPtr.Zero || Hot.CFBooleanGetValue(on) == 0) continue;
                if (Hot.CFNumberGetValue(c, Int64, &cv) != 0 && Hot.CFNumberGetValue(m, Int64, &mv) != 0 && cv == code && (mv & Held) == mods) return true;
            }
        }
        catch (Exception e) { App.LogError(e); }
        finally { foreach (var o in new[] { list, keyCode, keyMods, keyOn }) if (o != IntPtr.Zero) Sys.CFRelease(o); }
        return false;
    }
}
