using System.Globalization;

namespace Tidy;

[Flags] public enum KeyMods { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Meta = 8 }   // Alt is Option on a Mac; Meta is Cmd there and Win on Windows

/// <summary>One key of the keyboard by its place, whatever is printed on it.</summary>
/// <param name="Name">The key's name on a US keyboard; the settings file and Avalonia's PhysicalKey use the same names.</param>
/// <param name="Mac">Virtual key code on a Mac (a position), -1 if there is none.</param>
/// <param name="Scan">Scan code on Windows, -1 if there is none.</param>
/// <param name="Text">What to call the key; null if the keyboard layout decides (letters, digits, punctuation).</param>
public sealed record KeyPlace(string Name, int Mac, int Scan, string Text)
{
    /// <summary>Types a character that depends on the keyboard layout.</summary>
    public bool Typed => Text == null;
    public bool Function => Name.Length > 1 && Name[0] == 'F' && char.IsAsciiDigit(Name[1]);
    public bool NumPad => Name.StartsWith("NumPad", StringComparison.Ordinal);

    // name, Mac code, Windows scan code (hex)
    const string Letters = "A 00 1E,B 0B 30,C 08 2E,D 02 20,E 0E 12,F 03 21,G 05 22,H 04 23,I 22 17,J 26 24,K 28 25,L 25 26,M 2E 32,N 2D 31,O 1F 18,P 23 19,Q 0C 10,R 0F 13,S 01 1F,T 11 14,U 20 16,V 09 2F,W 0D 11,X 07 2D,Y 10 15,Z 06 2C," +
        "Digit1 12 02,Digit2 13 03,Digit3 14 04,Digit4 15 05,Digit5 17 06,Digit6 16 07,Digit7 1A 08,Digit8 1C 09,Digit9 19 0A,Digit0 1D 0B,Minus 1B 0C,Equal 18 0D,BracketLeft 21 1A,BracketRight 1E 1B,Semicolon 29 27,Quote 27 28,Backquote 32 29,Backslash 2A 2B,Comma 2B 33,Period 2F 34,Slash 2C 35,IntlBackslash 0A 56,IntlRo 5E 73,IntlYen 5D 7D";
    const string Others = "Space 31 39 Space,ArrowLeft 7B E04B ←,ArrowRight 7C E04D →,ArrowUp 7E E048 ↑,ArrowDown 7D E050 ↓," +
        "F1 7A 3B,F2 78 3C,F3 63 3D,F4 76 3E,F5 60 3F,F6 61 40,F7 62 41,F8 64 42,F9 65 43,F10 6D 44,F11 67 57,F12 6F 58,F13 69 64,F14 6B 65,F15 71 66,F16 6A 67,F17 40 68,F18 4F 69,F19 50 6A,F20 5A 6B,F21 - 6C,F22 - 6D,F23 - 6E,F24 - 76," +
        "NumPad0 52 52 Num_0,NumPad1 53 4F Num_1,NumPad2 54 50 Num_2,NumPad3 55 51 Num_3,NumPad4 56 4B Num_4,NumPad5 57 4C Num_5,NumPad6 58 4D Num_6,NumPad7 59 47 Num_7,NumPad8 5B 48 Num_8,NumPad9 5C 49 Num_9,NumPadDecimal 41 53 Num_.,NumPadAdd 45 4E Num_+,NumPadSubtract 4E 4A Num_-,NumPadMultiply 43 37 Num_*,NumPadDivide 4B E035 Num_/," +
#if MAC
        "Enter 24 1C Return,Tab 30 0F Tab,Backspace 33 0E ⌫,Delete 75 E053 ⌦,Insert 72 E052 Insert,Home 73 E047 Home,End 77 E04F End,PageUp 74 E049 Page_Up,PageDown 79 E051 Page_Down";
#else
        "Enter 24 1C Enter,Tab 30 0F Tab,Backspace 33 0E Backspace,Delete 75 E053 Del,Insert 72 E052 Insert,Home 73 E047 Home,End 77 E04F End,PageUp 74 E049 Page_Up,PageDown 79 E051 Page_Down";
#endif

    public static readonly KeyPlace[] All = Letters.Split(',').Select(l => l.Split(' ')).Select(p => new KeyPlace(p[0], Code(p[1]), Code(p[2]), null))
        .Concat(Others.Split(',').Select(l => l.Split(' ')).Select(p => new KeyPlace(p[0], Code(p[1]), Code(p[2]), p.Length > 3 ? p[3].Replace('_', ' ') : p[0]))).ToArray();
    static int Code(string hex) => hex == "-" ? -1 : int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    public static KeyPlace Named(string name) => All.FirstOrDefault(k => k.Name == name);
}

/// <summary>
/// A shortcut the user recorded. The settings keep the place of the key ("own:Ctrl+Alt+Semicolon"), so it stays on the same key
/// whatever the keyboard layout is. Older versions and the other system don't know such a value and use their usual shortcut.
/// </summary>
public sealed record KeyCombo(KeyMods Mods, KeyPlace Key)
{
    const string Prefix = "own:";
#if MAC
    const string MetaName = "Cmd";
#else
    const string MetaName = "Win";
#endif
    static readonly (KeyMods mod, string name)[] Names = { (KeyMods.Ctrl, "Ctrl"), (KeyMods.Alt, "Alt"), (KeyMods.Shift, "Shift"), (KeyMods.Meta, MetaName) };

    public string Saved => Prefix + string.Concat(Names.Where(n => Mods.HasFlag(n.mod)).Select(n => n.name + "+")) + Key.Name;

    /// <summary>Null for everything that isn't a recorded shortcut of this system.</summary>
    public static KeyCombo Parse(string saved)
    {
        if (saved == null || !saved.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var parts = saved[Prefix.Length..].Split('+'); var mods = KeyMods.None;
        foreach (var p in parts[..^1])
        {
            var m = Names.FirstOrDefault(n => n.name == p).mod;
            if (m == KeyMods.None || mods.HasFlag(m)) return null;
            mods |= m;
        }
        return KeyPlace.Named(parts[^1]) is KeyPlace key ? new(mods, key) : null;
    }

    /// <summary>"⌃⌥" on a Mac, "Ctrl+Alt+" on Windows.</summary>
    public static string ModText(KeyMods m) =>
#if MAC
        (m.HasFlag(KeyMods.Ctrl) ? "⌃" : "") + (m.HasFlag(KeyMods.Alt) ? "⌥" : "") + (m.HasFlag(KeyMods.Shift) ? "⇧" : "") + (m.HasFlag(KeyMods.Meta) ? "⌘" : "");
#else
        (m.HasFlag(KeyMods.Meta) ? "Win+" : "") + (m.HasFlag(KeyMods.Ctrl) ? "Ctrl+" : "") + (m.HasFlag(KeyMods.Alt) ? "Alt+" : "") + (m.HasFlag(KeyMods.Shift) ? "Shift+" : "");
#endif

    /// <param name="cap">What the current keyboard layout has on the key; only used for keys that depend on it.</param>
    public string Label(string cap) => ModText(Mods) + (Key.Text ?? (string.IsNullOrEmpty(cap) ? UsCap : cap));
    /// <summary>The key's name on a US keyboard, for when the layout can't be read.</summary>
    string UsCap => Key.Name.StartsWith("Digit", StringComparison.Ordinal) ? Key.Name[5..] : Key.Name switch
    { "Minus" => "-", "Equal" => "=", "BracketLeft" => "[", "BracketRight" => "]", "Semicolon" => ";", "Quote" => "'", "Backquote" => "`", "Backslash" => "\\", "Comma" => ",", "Period" => ".", "Slash" => "/", _ => Key.Name };

    // Shortcuts nobody should lose, by the letter they are known by. Each line: the held keys, then the keys.
    const string Digits = " 0 1 2 3 4 5 6 7 8 9";
    const string Moving = "Enter Tab Backspace Delete Insert Home End PageUp PageDown ArrowLeft ArrowRight ArrowUp ArrowDown";
#if MAC
    static readonly (KeyMods mods, string keys)[] OfSystem =
    {
        (KeyMods.Meta, "Space Tab Backquote H M"), (KeyMods.Meta | KeyMods.Shift, "Tab Backquote Q 3 4 5 6"), (KeyMods.Meta | KeyMods.Alt, "Space D H M"),
        (KeyMods.Meta | KeyMods.Ctrl, "Space Q F D"), (KeyMods.Meta | KeyMods.Ctrl | KeyMods.Shift, "3 4"), (KeyMods.Meta | KeyMods.Alt | KeyMods.Shift, "Q V"),
        (KeyMods.Ctrl, "Space Tab"), (KeyMods.Ctrl | KeyMods.Shift, "Tab"), (KeyMods.Ctrl | KeyMods.Alt, "Space"),
    };
    static readonly (KeyMods mods, string keys)[] OfApps =
    {
        (KeyMods.Meta, "A B C D E F G I J K L N O P Q R S T U V W X Y Z Comma Period Minus Equal NumPadAdd NumPadSubtract" + Digits), (KeyMods.Meta | KeyMods.Shift, "A C D F G N O P R S T V W Z Slash"),
        (KeyMods.Meta | KeyMods.Alt, "C F I S V W"), (KeyMods.Ctrl, "A B C D E F G H K L N O P R T U V W X Y Z"),
    };
#else
    static readonly (KeyMods mods, string keys)[] OfSystem =
    {
        (KeyMods.Alt, "Tab Space F4"), (KeyMods.Alt | KeyMods.Shift, "Tab"), (KeyMods.Ctrl | KeyMods.Alt, "Tab Delete"), (KeyMods.Shift, "F10"), (KeyMods.None, "F12" /* kept for debuggers */),
        (KeyMods.Meta | KeyMods.Ctrl, "C D F L M N O Q S V Enter Space F4 ArrowLeft ArrowRight ArrowUp ArrowDown" + Digits), (KeyMods.Meta | KeyMods.Alt, "B D G K R W Enter Space ArrowLeft ArrowRight ArrowUp ArrowDown" + Digits),
    };
    // with the Win key alone (or with Shift) nearly everything belongs to Windows
    const string OfWin = "A B C D E F G H I K L M N O P Q R S T U V W X Z F1 Space Comma Period Semicolon Minus Equal NumPadAdd NumPadSubtract " + Moving + Digits;
    static readonly (KeyMods mods, string keys)[] OfApps =
    {
        (KeyMods.Ctrl, "A B C D E F G H I K L N O P R S T U V W X Y Z F4 Minus Equal NumPadAdd NumPadSubtract NumPad0" + Digits), (KeyMods.Ctrl | KeyMods.Shift, "A B C F I N O P S T V W Z"),
    };
#endif

    static bool In(string keys, string id) => (" " + keys + " ").Contains(" " + id + " ", StringComparison.Ordinal);

    /// <summary>Why this can't be the shortcut (a text key), or null. It would work in every program, so it must not take something they need.</summary>
    /// <param name="letter">The A-Z letter this key has in shortcuts with the current layout, null if it has none.</param>
    public string Refusal(string letter)
    {
        var real = Mods & ~KeyMods.Shift;
        // a letter or digit is known by itself, everything else by the key's name
        var id = Key.Name.StartsWith("Digit", StringComparison.Ordinal) ? Key.Name[5..] : letter ?? (Key.Name.Length == 1 ? "" : Key.Name);
        if (OfSystem.Any(l => l.mods == Mods && In(l.keys, id))) return "quick.own.no.system";
        if (real == 0) return Key.Function ? null : "quick.own.no.modifier";
#if MAC
        if (real == KeyMods.Alt && (Key.Typed || Key.NumPad)) return "quick.own.no.typing";   // ⌥ with a letter types a special character
#else
        if (real == KeyMods.Meta && In(OfWin, id)) return "quick.own.no.system";
        if (real == KeyMods.Alt && Key.NumPad) return "quick.own.no.typing";   // Alt+0169 types ©
        if (Mods == (KeyMods.Ctrl | KeyMods.Shift) && id == "Space") return "quick.own.no.tidy";
#endif
        if (OfApps.Any(l => l.mods == Mods && In(l.keys, id)) || In(Moving, id) && real is KeyMods.Ctrl or KeyMods.Alt or KeyMods.Meta) return "quick.own.no.apps";
        return null;
    }
}
