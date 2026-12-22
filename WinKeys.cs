using System.Runtime.InteropServices;

namespace Tidy;

/// <summary>The keyboard on Windows: which key has which code and letter with the layout in use.</summary>
public static class WinKeys
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[] list);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")] static extern uint MapVirtualKeyEx(uint code, uint type, IntPtr layout);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] text, int size, uint flags, IntPtr layout);
    [DllImport("user32.dll")] static extern short GetKeyState(int vk);

    /// <summary>The keyboard layout of the program in front (Tidy itself mostly waits in the tray).</summary>
    public static IntPtr Layout
    {
        get
        {
            var w = GetForegroundWindow();
            var l = w == IntPtr.Zero ? IntPtr.Zero : GetKeyboardLayout(GetWindowThreadProcessId(w, IntPtr.Zero));
            return l != IntPtr.Zero ? l : GetKeyboardLayout(0);
        }
    }

    static IntPtr[] Layouts()
    {
        var list = new IntPtr[Math.Max(0, GetKeyboardLayoutList(0, null))];
        return list.Take(list.Length == 0 ? 0 : GetKeyboardLayoutList(list.Length, list)).ToArray();
    }

    /// <summary>The code RegisterHotKey wants for this key, 0 if the layout has none.</summary>
    public static uint Vk(KeyPlace k, IntPtr layout)
    {
        if (k.Function) return 0x6F + uint.Parse(k.Name[1..]);
        if (k.NumPad) return k.Name switch { "NumPadDecimal" => 0x6E, "NumPadAdd" => 0x6B, "NumPadSubtract" => 0x6D, "NumPadMultiply" => 0x6A, "NumPadDivide" => 0x6F, _ => 0x60 + (uint)(k.Name[^1] - '0') };
        return k.Scan < 0 ? 0 : MapVirtualKeyEx((uint)k.Scan, 3 /* MAPVK_VSC_TO_VK_EX */, layout);
    }

    /// <summary>What the layout has on this key ("Ş"), in capitals. Null if it can't tell.</summary>
    public static string Cap(KeyPlace k, IntPtr layout)
    {
        if (!k.Typed) return null;
        var plain = Char(k, layout); var shifted = Char(k, layout, 0x10);
        // French keyboards have the digits on the second level
        if (k.Name.StartsWith("Digit", StringComparison.Ordinal)) return plain is >= '0' and <= '9' ? plain.ToString() : shifted is >= '0' and <= '9' ? shifted.ToString() : Printable(plain);
        return plain is char c && char.IsLetter(c) && shifted is char s && char.IsLetter(s) ? s.ToString() : Printable(plain);
    }

    static string Printable(char? c) => c is char x && !char.IsWhiteSpace(x) ? x.ToString() : null;

    /// <summary>The letter this key has in shortcuts such as Ctrl+C, null if it has none.</summary>
    public static string Letter(KeyPlace k, IntPtr layout) => k.Typed && Vk(k, layout) is >= 'A' and <= 'Z' and var vk ? ((char)vk).ToString() : null;

    static char? Char(KeyPlace k, IntPtr layout, params int[] held)
    {
        var state = new byte[256]; foreach (var h in held) state[h] = 0x80;
        var text = new char[8]; uint vk = Vk(k, layout);
        if (vk == 0) return null;
        int n = ToUnicodeEx(vk, (uint)k.Scan & 0xFF, state, text, text.Length, 4 /* leave a waiting accent alone */, layout);
        return n != 0 && !char.IsControl(text[0]) ? text[0] : null;   // negative: an accent that waits for its letter
    }

    /// <summary>The character that AltGr (= Ctrl+Alt) types with this key on one of the user's keyboard layouts, or null.</summary>
    public static string AltGr(KeyCombo c)
    {
        if (!c.Key.Typed || (c.Mods & ~KeyMods.Shift) != (KeyMods.Ctrl | KeyMods.Alt)) return null;
        return Layouts().Append(Layout).Distinct().Select(l => c.Mods.HasFlag(KeyMods.Shift) ? Char(c.Key, l, 0x11, 0x12, 0x10) : Char(c.Key, l, 0x11, 0x12)).FirstOrDefault(x => x != null)?.ToString();
    }

    public static uint Mods(KeyMods m) => (m.HasFlag(KeyMods.Alt) ? TrayIcon.MOD_ALT : 0) | (m.HasFlag(KeyMods.Ctrl) ? TrayIcon.MOD_CONTROL : 0) | (m.HasFlag(KeyMods.Shift) ? TrayIcon.MOD_SHIFT : 0) | (m.HasFlag(KeyMods.Meta) ? TrayIcon.MOD_WIN : 0);

    /// <summary>The keys held down right now.</summary>
    public static KeyMods Held()
    {
        static bool Down(int vk) => GetKeyState(vk) < 0;
        return (Down(0x11) ? KeyMods.Ctrl : 0) | (Down(0x12) ? KeyMods.Alt : 0) | (Down(0x10) ? KeyMods.Shift : 0) | (Down(0x5B) || Down(0x5C) ? KeyMods.Meta : 0);
    }

    public static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;

    /// <summary>The key of a WM_KEYDOWN message; null for keys that can't be part of a shortcut.</summary>
    public static KeyPlace Key(int vk, long lParam)
    {
        int scan = (int)(lParam >> 16) & 0xFF;
        if (scan == 0) scan = (int)MapVirtualKeyEx((uint)vk, 4 /* MAPVK_VK_TO_VSC_EX */, Layout);   // sent by a program, not by a keyboard
        else if ((lParam & (1 << 24)) != 0) scan |= 0xE000;
        if (scan == 0xE01C) scan = 0x1C;   // Windows can't tell the two Enter keys apart in a shortcut
        var k = KeyPlace.All.FirstOrDefault(x => x.Scan == scan);
        return k is { NumPad: true } && vk is < 0x60 or > 0x6F ? null : k;   // without Num Lock these are arrows
    }
}
