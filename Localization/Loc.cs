using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace Tidy;

/// <summary>
/// UI text (English / Turkish). The strings live in the embedded files Localization\Strings.&lt;lang&gt;.txt:
/// one <c>key=value</c> per line, <c>\n</c> for a new line, <c>#</c> for a comment. A missing key falls back to
/// English, and if that is missing too, to the key itself.
/// </summary>
public static class Loc
{
    static Dictionary<string, string> _cur = new(), _en = new();

    /// <summary>Active language: "en" or "tr".</summary>
    public static string Lang { get; private set; } = "en";
    public static bool IsTr => Lang == "tr";
    /// <summary>Culture of the selected language, for numbers, dates and case conversions.</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");

    /// <summary>For tests: keys that were requested but not found in the file.</summary>
    public static readonly HashSet<string> Missing = new();

    /// <summary>The language from settings ("", "en", "tr"); if empty, it is chosen from the Windows language.</summary>
    public static void Init(string setting)
    {
        var lang = setting is "en" or "tr" ? setting : DefaultLang();
        var env = Environment.GetEnvironmentVariable("CREAPS_LANG");
        if (env is "en" or "tr") lang = env;
        Lang = lang;
        Culture = CultureInfo.GetCultureInfo(lang == "tr" ? "tr-TR" : "en-US");
        _en = Load("en");
        _cur = lang == "en" ? _en : Load(lang);
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        Thread.CurrentThread.CurrentUICulture = Culture;
    }

    public static string DefaultLang() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr" || CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "tr" ? "tr" : "en";

    static Dictionary<string, string> Load(string lang)
    {
        var d = new Dictionary<string, string>();
        ReadInto(d, $"Tidy.Strings.{lang}.txt");
#if MAC
        ReadInto(d, $"Tidy.Strings.mac.{lang}.txt");   // Finder, Trash, ⌘… instead of the Windows words
#endif
        return d;
    }

    static void ReadInto(Dictionary<string, string> d, string resource)
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            if (s == null) return;
            using var r = new StreamReader(s, Encoding.UTF8);
            string line;
            while ((line = r.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line[..eq].Trim()] = Unescape(line[(eq + 1)..]);
            }
        }
        catch { }
    }

    static string Unescape(string v)
    {
        if (v.IndexOf('\\') < 0) return v;
        var sb = new StringBuilder(v.Length);
        for (int i = 0; i < v.Length; i++)
        {
            if (v[i] == '\\' && i + 1 < v.Length)
            {
                char c = v[++i];
                if (c == 'n') sb.Append('\n');
                else if (c == 't') sb.Append('\t');
                else if (c == '\\') sb.Append('\\');
                else sb.Append('\\').Append(c);
            }
            else sb.Append(v[i]);
        }
        return sb.ToString();
    }

    /// <summary>The key's text in the selected language.</summary>
    public static string T(string key)
    {
        if (_cur.TryGetValue(key, out var v)) return v;
        lock (Missing) Missing.Add(key);
        return _en.TryGetValue(key, out v) ? v : key;
    }

    /// <summary>Formatted text: <c>{0}</c>, <c>{1:N0}</c>… using the selected language's culture.</summary>
    public static string F(string key, params object[] args)
    {
        var fmt = T(key);
        try { return string.Format(Culture, fmt, args); }
        catch (FormatException) { return fmt; }
    }

    /// <summary>
    /// Count-dependent formatted text: in English, when n == 1, "<c>key.one</c>" is tried first (e.g. "1 file" / "3 files").
    /// Turkish has no plural suffix after a number, so only "<c>key</c>" is defined there.
    /// </summary>
    public static string P(string key, long n, params object[] args)
    {
        if (n == 1 && _cur.ContainsKey(key + ".one")) key += ".one";
        return F(key, args);
    }

    /// <summary>Is the key defined in the current language?</summary>
    public static bool Has(string key) => _cur.ContainsKey(key);

    /// <summary>For tests: all keys of a language.</summary>
    public static IReadOnlyDictionary<string, string> All(string lang) => lang == Lang ? _cur : Load(lang);

    static Dictionary<string, string> _turkish;

    /// <summary>
    /// Turkish matching data: words that must match Turkish text coming from Windows or typed by the user
    /// (Turkish folder names such as Downloads, Turkish search keywords, Turkish app-name synonyms). They live in
    /// Strings.tr.txt under "match." keys, separated by '|', and are used whatever the UI language is.
    /// </summary>
    public static string[] Turkish(string key)
    {
        var d = _turkish ??= Lang == "tr" ? _cur : Load("tr");
        return d.TryGetValue(key, out var v) ? v.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
    }

    /// <summary>Upper case using the selected language's rules (in Turkish, i → dotted capital I, U+0130).</summary>
    public static string Upper(string s) => s?.ToUpper(Culture);
    public static string Lower(string s) => s?.ToLower(Culture);
    /// <summary>Capitalizes the first letter.</summary>
    public static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0], Culture) + s[1..];
}
