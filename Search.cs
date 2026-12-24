using System.IO;

namespace Tidy;

public enum Kind { All, Folder, Document, Image, Video, Audio, Archive, Program, Code }

public static class Kinds
{
    public static readonly Dictionary<Kind, string[]> Exts = new()
    {
        [Kind.Document] = new[] { "pdf", "doc", "docx", "xls", "xlsx", "xlsm", "ppt", "pptx", "txt", "md", "odt", "ods", "rtf", "csv", "epub", "pages", "key", "numbers", "one", "hwp" },
        [Kind.Image] = new[] { "jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "psd", "tif", "tiff", "svg", "ico", "raw", "cr2", "cr3", "nef", "arw", "dng", "kra", "xcf", "ai", "eps", "avif", "jfif", "tga", "exr", "hdr" },
        // "kesit" is a video project file extension (an extension to match, keep it as is)
        [Kind.Video] = new[] { "mp4", "mkv", "avi", "mov", "wmv", "webm", "flv", "m4v", "ts", "mts", "m2ts", "mpg", "mpeg", "3gp", "vob", "kesit", "prproj", "aep" },
        [Kind.Audio] = new[] { "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "opus", "aiff", "aif", "mid", "midi", "flp", "als" },
        [Kind.Archive] = new[] { "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso", "cab", "tgz", "zst", "img", "vhd", "vhdx", "wim" },
#if MAC
        [Kind.Program] = new[] { "app", "dmg", "pkg", "mpkg", "command", "tool", "exe", "msi", "bat", "cmd", "jar", "apk" },
#else
        [Kind.Program] = new[] { "exe", "msi", "bat", "cmd", "lnk", "appx", "msix", "msixbundle", "ps1", "jar", "url", "apk", "reg" },
#endif
        [Kind.Code] = new[] { "cs", "js", "ts", "tsx", "jsx", "py", "cpp", "c", "h", "hpp", "java", "html", "htm", "css", "scss", "json", "xml", "yml", "yaml", "sql", "go", "rs", "php", "rb", "lua", "gd", "xaml", "csproj", "sln", "sh", "kt", "swift", "vue", "ini", "toml", "uproject", "unity", "blend", "fbx", "glb", "gltf", "obj" },
    };

    // what a program itself is made of: typed as a word ("exe", "chrome exe") these mean the files with that ending
#if MAC
    public static readonly string[] Runnable = { "app", "dmg", "pkg" };
    /// <summary>The "Apps" filter of the quick search.</summary>
    public const string ProgramChip = "app,dmg,pkg,mpkg";
#else
    public static readonly string[] Runnable = { "exe", "msi" };
    /// <summary>The "Programs" filter of the quick search: no shortcuts, links or registry files.</summary>
    public const string ProgramChip = "exe,msi,msix,msixbundle,appx,bat,cmd";
#endif

    static Dictionary<string, Kind> _names;
    /// <summary>
    /// Kind names for the "type:" filter: the English ones below, plus the Turkish ones users type (matching data in
    /// Strings.tr.txt, match.search.kind.&lt;kind&gt;), which work whatever the UI language is. Built at first use.
    /// </summary>
    public static Dictionary<string, Kind> Names => _names ??= BuildNames();
    static Dictionary<string, Kind> BuildNames()
    {
        var d = new Dictionary<string, Kind>(StringComparer.OrdinalIgnoreCase)
        {
            ["folder"] = Kind.Folder, ["doc"] = Kind.Document, ["image"] = Kind.Image, ["video"] = Kind.Video, ["audio"] = Kind.Audio,
            ["zip"] = Kind.Archive, ["program"] = Kind.Program, ["programs"] = Kind.Program, ["code"] = Kind.Code,
            // more English equivalents
            ["dir"] = Kind.Folder, ["document"] = Kind.Document, ["documents"] = Kind.Document, ["docs"] = Kind.Document,
            ["picture"] = Kind.Image, ["pictures"] = Kind.Image, ["photo"] = Kind.Image, ["photos"] = Kind.Image, ["images"] = Kind.Image,
            ["movie"] = Kind.Video, ["videos"] = Kind.Video, ["music"] = Kind.Audio, ["sound"] = Kind.Audio,
            ["archive"] = Kind.Archive, ["archives"] = Kind.Archive, ["app"] = Kind.Program, ["apps"] = Kind.Program, ["application"] = Kind.Program,
        };
        foreach (var k in Enum.GetValues<Kind>())
            foreach (var w in Loc.Turkish("match.search.kind." + k.ToString().ToLowerInvariant())) d.TryAdd(w, k);
        return d;
    }

    static readonly Dictionary<string, Kind> _byExt = BuildByExt();
    static Dictionary<string, Kind> BuildByExt()
    {
        var d = new Dictionary<string, Kind>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Exts) foreach (var e in kv.Value) d.TryAdd(e, kv.Key);
        return d;
    }
    public static Kind Of(Node n) => n.IsDir ? Kind.Folder : (_byExt.TryGetValue(ExtTable.Name(n.Ext), out var k) ? k : Kind.All);
    public static Kind OfExt(string ext) => _byExt.TryGetValue(ext, out var k) ? k : Kind.All;

    public static string Glyph(Kind k) => k switch
    {
        Kind.Folder => "\uE8B7",
        Kind.Document => "\uE8A5",
        Kind.Image => "\uEB9F",
        Kind.Video => "\uE714",
        Kind.Audio => "\uE8D6",
        Kind.Archive => "\uE7B8",
        Kind.Program => "\uE756",
        Kind.Code => "\uE943",
        _ => "\uE7C3",
    };
}

/// <summary>The search text the user typed, plus filters.</summary>
public sealed class SearchQuery
{
    public List<string> Tokens = new();      // folded (lower case, Turkish/accented letters simplified)
    public List<string[]> PathTokens = new(); // terms of the form "folder\file"
    public List<string> Excludes = new();
    public HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase);
    public Kind Kind = Kind.All;
    public long MinSize = -1, MaxSize = -1;
    public long MinDate = 0;                  // UTC ticks
    public Node Scope;                        // under this folder
    public string ScopeText;
    public bool OnlyFiles;

    public bool IsEmpty => Tokens.Count == 0 && PathTokens.Count == 0;
    /// <summary>A type was typed: "type:image", "type:png", "ext:pdf", ".mp4"…</summary>
    public bool HasTypeFilter => Kind != Kind.All || Exts.Count > 0;

    /// <summary>
    /// Adds a type picked with a chip (a kind, or extensions separated by commas) unless a type was already typed by hand, which wins.
    /// Returns whether it was added.
    /// </summary>
    public bool AddTypeFilter(Kind kind, string ext)
    {
        if (HasTypeFilter) return false;
        if (!string.IsNullOrEmpty(ext)) foreach (var e in ext.Split(',')) Exts.Add(e);
        else Kind = kind;
        return HasTypeFilter;
    }

    public bool HasFilter => Exts.Count > 0 || Kind != Kind.All || MinSize >= 0 || MaxSize >= 0 || MinDate > 0 || Scope != null || ScopeText != null;

    static Dictionary<string, string> _filterKeys;
    /// <summary>
    /// Filter keywords ("ext:pdf") → filter ("ext", "kind", "in", "size"): the English ones below, plus the Turkish ones
    /// users type (matching data in Strings.tr.txt, match.search.key.&lt;filter&gt;), which work whatever the UI language is.
    /// </summary>
    static Dictionary<string, string> FilterKeys => _filterKeys ??= BuildFilterKeys();
    static Dictionary<string, string> BuildFilterKeys()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ext"] = "ext", ["extension"] = "ext", ["kind"] = "kind", ["type"] = "kind",
            ["in"] = "in", ["folder"] = "in", ["size"] = "size",
        };
        foreach (var f in new[] { "ext", "kind", "in", "size" })
            foreach (var w in Loc.Turkish("match.search.key." + f)) d.TryAdd(w.ToLowerInvariant(), f);
        return d;
    }

    public static SearchQuery Parse(string text)
    {
        var q = new SearchQuery();
        if (string.IsNullOrWhiteSpace(text)) return q;
        text = Fold.Compose(text);   // so filter words and extensions typed as letter + accent work too
        foreach (var raw in SplitTokens(JoinFilterColons(text)))
        {
            var t = raw.Trim();
            if (t.Length == 0) continue;
            var lower = t.ToLowerInvariant();
            int colon = lower.IndexOf(':');
            if (colon > 1 && colon < lower.Length - 1)
            {
                var key = lower[..colon]; var val = t[(colon + 1)..];
                // filter keyword, English or Turkish (see FilterKeys)
                switch (FilterKeys.TryGetValue(key, out var filter) ? filter : null)
                {
                    case "ext":
                        foreach (var e in val.Split(',', ';')) if (e.Trim().Length > 0) q.Exts.Add(e.Trim().TrimStart('*', '.'));
                        continue;
                    case "kind":
                        // "type:image" is a kind; "type:png" / "type:gif,mp4" are extensions
                        if (Kinds.Names.TryGetValue(val, out var k)) q.Kind = k;
                        else foreach (var e in val.Split(',', ';')) if (e.Trim().Length > 0) q.Exts.Add(e.Trim().TrimStart('*', '.').ToLowerInvariant());
                        continue;
                    case "in":
                        q.ScopeText = val; continue;
                    case "size":
                        ParseSize(val, q); continue;
                }
            }
            if (lower.Length >= 2 && (lower[0] == '>' || lower[0] == '<')) { if (ParseSize(lower, q)) continue; }
            if (lower.StartsWith("*.") && lower.Length > 2 && lower.IndexOf('.', 2) < 0) { q.Exts.Add(lower[2..]); continue; }
            if (lower.Length >= 2 && lower.Length <= 6 && lower[0] == '.' && lower.IndexOf('.', 1) < 0 && char.IsLetterOrDigit(lower[1])) { q.Exts.Add(lower[1..]); continue; }
            // "-word" excludes; "-512" (a dash before a digit, like "Alchemy-512") is part of a name, so it is searched
            if (lower[0] == '-' && lower.Length > 1)
            {
                if (char.IsDigit(lower[1])) { q.Tokens.Add(Fold.Str(lower[1..])); continue; }
                q.Excludes.Add(Fold.Str(lower[1..])); continue;
            }
            if (lower.Contains('\\') || lower.Contains('/'))
            {
                var parts = lower.Split('\\', '/').Where(p => p.Length > 0).Select(Fold.Str).ToArray();
                if (parts.Length == 1) q.Tokens.Add(parts[0]);
                else if (parts.Length > 1) q.PathTokens.Add(parts);
                continue;
            }
            var f = Fold.Str(lower.Replace("*", ""));
            if (f.Length > 0) q.Tokens.Add(f);
        }
        // only "-word" terms and nothing to search for: the dash is part of a name ("-final"), not an exclusion
        if (q.Tokens.Count == 0 && q.PathTokens.Count == 0 && q.Excludes.Count > 0)
        {
            foreach (var x in q.Excludes) q.Tokens.Add(x);
            q.Excludes.Clear();
        }
        return q;
    }

    /// <summary>"type : png", "type :png", "type: png" -> "type:png" (only for known filter words, so "a : b" stays as it is).</summary>
    static string JoinFilterColons(string s)
    {
        if (s.IndexOf(':') < 0) return s;
        return System.Text.RegularExpressions.Regex.Replace(s, @"(?<![\w])([\p{L}]+)\s*:\s*(?=\S)",
            m => FilterKeys.ContainsKey(m.Groups[1].Value.ToLowerInvariant()) ? m.Groups[1].Value + ":" : m.Value);
    }

    static IEnumerable<string> SplitTokens(string s)
    {
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) yield break;
            if (s[i] == '"')
            {
                int j = s.IndexOf('"', i + 1); if (j < 0) j = s.Length;
                yield return s.Substring(i + 1, j - i - 1);
                i = j + 1;
            }
            else
            {
                int j = i; while (j < s.Length && !char.IsWhiteSpace(s[j])) j++;
                yield return s.Substring(i, j - i); i = j;
            }
        }
    }

    static bool ParseSize(string v, SearchQuery q)
    {
        v = v.Trim().ToLowerInvariant();
        bool max = false;
        if (v.StartsWith(">=") || v.StartsWith("<=")) { max = v[0] == '<'; v = v[2..]; }
        else if (v.StartsWith('>') || v.StartsWith('<')) { max = v[0] == '<'; v = v[1..]; }
        long mul = 1;
        foreach (var (suf, m) in new[] { ("tb", 1L << 40), ("gb", 1L << 30), ("mb", 1L << 20), ("kb", 1L << 10), ("t", 1L << 40), ("g", 1L << 30), ("m", 1L << 20), ("k", 1L << 10), ("b", 1L) })
            if (v.EndsWith(suf)) { v = v[..^suf.Length]; mul = m; break; }
        if (!double.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num)) return false;
        long val = (long)(num * mul);
        if (max) q.MaxSize = val; else q.MinSize = val;
        return true;
    }
}

/// <summary>
/// Lower-casing + Turkish/accent folding table. The same name can be written in two ways: "ö" as one character, or as "o"
/// followed by the mark U+0308 (usual in Mac file names, also found in archives made on a Mac). Names and typed words are
/// therefore brought to the first form before they are compared; the names themselves stay as they are on the disk.
/// </summary>
public static class Fold
{
    // letter << 16 | mark → the one character for both, and the way back; characters that Unicode always writes in parts
    static readonly Dictionary<uint, char> Pairs = new();
    static readonly Dictionary<char, uint> Halves = new();
    static readonly Dictionary<char, string> Apart = new();
    static readonly bool[] Special = new bool[65536];   // may belong to the letter before it, or is in Apart
    public static readonly char[] Map = Build();
    static char[] Build()
    {
        var m = new char[65536];
        for (int i = 0; i < 65536; i++) m[i] = char.ToLowerInvariant((char)i);
        void S(string from, char to) { foreach (var c in from) { m[c] = to; m[char.ToUpperInvariant(c)] = to; } }
        // accent folding table: Turkish and other accented letters (Windows file names / user input) folded to plain ASCII
        // (dotless i, dotted capital I, s/g/u/o/c with cedilla, breve, umlaut… — written as \uXXXX escapes)
        S("\u0131\u0130", 'i'); m['I'] = 'i'; m['\u0130'] = 'i';
        S("\u015F\u0219", 's'); S("\u011F", 'g'); S("\u00FC\u00FB\u00F9\u00FA\u00FC", 'u'); S("\u00F6\u00F4\u00F2\u00F3\u00F5\u00F8", 'o'); S("\u00E7\u0107", 'c');
        S("\u00E2\u00E0\u00E1\u00E4\u00E3\u00E5", 'a'); S("\u00EE\u00EC\u00ED\u00EF", 'i'); S("\u00E9\u00E8\u00EA\u00EB", 'e'); S("\u00F1", 'n'); S("\u00FD", 'y'); S("\u017E", 'z');
        m['_'] = ' '; m['-'] = ' ';
        AddForms(m);
        return m;
    }

    static void AddForms(char[] m)
    {
        var parts = new Dictionary<string, char>(StringComparer.Ordinal);
        for (int i = 0xC0; i < 0xFFF0; i++)
        {
            // left out: Chinese characters, Korean syllables (calculated in Join), halves of longer characters, private use
            if (i == 0x3400) i = 0xA000; else if (i == 0xAC00) i = 0xF900;
            var one = ((char)i).ToString(); string d, w;
            try { d = one.Normalize(System.Text.NormalizationForm.FormD); w = one.Normalize(); } catch (ArgumentException) { continue; }
            if (d == one || d.Any(char.IsSurrogate)) continue;
#if MAC
            // accents don't matter for any letter, not only for those in the table above
            if (d.Length > 1 && char.IsLetter((char)i) && d.Skip(1).All(IsMark)) m[i] = m[d[0]];
            else
#endif
            if (w.Length == 1 && w[0] != i) m[i] = m[w[0]];   // a second code for the same character
            if (w.Length > 1) { Apart[(char)i] = w; Special[i] = true; }
            else if (w[0] == i && d.Length > 1) parts[d] = (char)i;
        }
        foreach (var (d, c) in parts)
        {
            char a = d[0];
            if (d.Length > 2 && !parts.TryGetValue(d[..^1], out a)) continue;
            uint key = (uint)a << 16 | d[^1]; Pairs[key] = c; Halves[c] = key; Special[d[^1]] = true;
        }
        for (int i = 0x300; i < 0x370; i++) Special[i] = true;
        for (int i = 0x1161; i <= 0x1175; i++) Special[i] = true;
        for (int i = 0x11A8; i <= 0x11C2; i++) Special[i] = true;
    }

    static bool IsMark(char c) => c >= '\u0300' && c < '\u0370';

    /// <summary>Joins a mark (or the next part of a Korean syllable) to the character before it.</summary>
    static bool Join(ref char a, char b)
    {
        if (b >= '\u1161' && b <= '\u11C2')
        {
            if (b <= '\u1175' && a >= '\u1100' && a <= '\u1112') { a = (char)(0xAC00 + ((a - 0x1100) * 21 + b - 0x1161) * 28); return true; }
            if (b >= '\u11A8' && a >= '\uAC00' && a <= '\uD7A3' && (a - 0xAC00) % 28 == 0) { a = (char)(a + b - 0x11A7); return true; }
            return false;
        }
        if (Pairs.TryGetValue((uint)a << 16 | b, out var c)) { a = c; return true; }
        // several marks in another order: "ê" + dot below is "ẹ" + circumflex
        if (Halves.TryGetValue(a, out var h) && Pairs.TryGetValue(h & 0xFFFF0000 | b, out c) && Pairs.TryGetValue((uint)c << 16 | h & 0xFFFF, out c)) { a = c; return true; }
        return false;
    }

    /// <summary>Writes s with joined marks (room for 3 × its length needed); marks that fit no letter are left out. 'at': where each character starts in s.</summary>
    static int Compose(ReadOnlySpan<char> s, Span<char> to, Span<int> at)
    {
        int k = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (Special[c])
            {
                if (k > 0 && Join(ref to[k - 1], c) || IsMark(c)) continue;
                if (Apart.TryGetValue(c, out var parts)) { foreach (var p in parts) { if (!at.IsEmpty) at[k] = i; to[k++] = p; } continue; }
            }
            if (!at.IsEmpty) at[k] = i;
            to[k++] = c;
        }
        return k;
    }

    static bool NeedsCompose(ReadOnlySpan<char> s)
    {
        if (!s.ContainsAnyInRange('\u0300', '\uFFFF')) return false;   // almost every name ends here
        foreach (var c in s) if (Special[c]) return true;
        return false;
    }

    /// <summary>The name with joined marks: the name itself when there is nothing to join, otherwise written into buf (no allocation).</summary>
    public static ReadOnlySpan<char> Plain(string s, ref char[] buf)
    {
        if (!NeedsCompose(s)) return s;
        if (buf == null || buf.Length < s.Length * 3) buf = new char[Math.Max(768, s.Length * 3)];
        return buf.AsSpan(0, Compose(s, buf, default));
    }

    public static string Compose(string s)
    {
        if (s == null || !NeedsCompose(s)) return s;
        char[] buf = null; return Plain(s, ref buf).ToString();
    }

    /// <summary>Turns a position in the joined form into the one in the original name, marks included (for highlighting).</summary>
    public static void Original(string name, ref int pos, ref int len)
    {
        if (pos < 0 || len <= 0 || !NeedsCompose(name)) return;
        var at = new int[name.Length * 3 + 1];
        int k = Compose(name, new char[name.Length * 3], at); at[k] = name.Length;
        if (pos + len > k) return;
        int start = pos == 0 ? 0 : at[pos]; len = at[pos + len] - start; pos = start;
    }

    public static string Str(string s)
    {
        s = Compose(s);
        var a = new char[s.Length];
        for (int i = 0; i < s.Length; i++) a[i] = Map[s[i]];
        return new string(a);
    }
}

public sealed class SearchHit
{
    public Node Node;
    public int Score;
    public int MatchPos = -1, MatchLen;
    public bool Fuzzy;   // a similar name found with typo tolerance
}

/// <summary>Fast in-memory search over all scanned trees.</summary>
public sealed class SearchIndex
{
    Node[] _all = Array.Empty<Node>();
    byte[] _info = Array.Empty<byte>();     // bit0 system/noise, bit1 user folder, bit2 noise other than AppData itself (many programs live in AppData)
    byte[] _depth = Array.Empty<byte>();
    int[] _programs = Array.Empty<int>();   // places of the programs in _all: a second look at them costs next to nothing
    public int Count => _all.Length;
    public IReadOnlyList<Node> Roots { get; private set; } = Array.Empty<Node>();

    /// <summary>Paths the user opened before (ranked higher).</summary>
    public HashSet<string> Favored = new(NameForm.Paths);

    // User folders: the English names below, plus the Turkish Windows names (matching data in Strings.tr.txt, match.search.userfolders)
    static readonly string[] UserNames = { "desktop", "downloads", "documents", "pictures", "videos", "music", "onedrive" };

    public void Build(IEnumerable<Node> roots)
    {
        var rs = roots.Where(r => r != null).ToArray();
        // Count the real nodes first: Files also counts small-file totals (millions), so sizing by it would
        // temporarily waste tens of MB. The arrays are allocated once at full size, with no intermediate list/copy.
        int total = 0;
        foreach (var r in rs) total += CountIndexed(r);
        var all = new Node[total];
        var info = new byte[total];
        var depth = new byte[total];
        int k = 0;
        var programs = new List<int>();
        var noise = Scanner.NoiseNames;
        var user = new HashSet<string>(UserNames.Concat(Loc.Turkish("match.search.userfolders")), StringComparer.OrdinalIgnoreCase);
        // the Start Menu folder: English name plus the Turkish Windows name (matching data in Strings.tr.txt, match.search.startmenu)
        var startMenu = new HashSet<string>(Loc.Turkish("match.search.startmenu").Prepend("Start Menu"), StringComparer.OrdinalIgnoreCase);
        var userSpan = user.GetAlternateLookup<ReadOnlySpan<char>>(); var startSpan = startMenu.GetAlternateLookup<ReadOnlySpan<char>>(); char[] buf = null;
        var st = new Stack<(Node n, byte inf, byte d)>();
        foreach (var r in rs)
        {
            st.Push((r, 0, 0));
            while (st.Count > 0)
            {
                var (n, inf, d) = st.Pop();
                if (n != r && !n.IsSmall && k < total) { if (IsProgram(n)) programs.Add(k); all[k] = n; info[k] = inf; depth[k] = d; k++; }
                var ch = n.Children;
                if (ch == null) continue;
                foreach (var c in ch)
                {
                    byte ci = inf;
                    if (c.IsDir)
                    {
                        var cn = Fold.Plain(c.Name, ref buf);
                        bool appData = string.Equals(c.Name, "AppData", StringComparison.OrdinalIgnoreCase);
                        if (appData) ci |= 1;
                        else if (noise.Contains(c.Name) || c.Name.StartsWith('$') || (c.Name.StartsWith('.') && c.Name.Length > 1)) ci |= 5;
                        if (d <= 3 && userSpan.Contains(cn)) ci |= 2;
                        if (startSpan.Contains(cn)) ci = (byte)((ci & ~5) | 2);
                    }
                    st.Push((c, ci, (byte)Math.Min(255, d + 1)));
                }
            }
        }
        if (k < total) { Array.Resize(ref all, k); Array.Resize(ref info, k); Array.Resize(ref depth, k); }
        _all = all; _info = info; _depth = depth; _programs = programs.ToArray();
        Roots = rs;
    }

    /// <summary>Number of nodes going into the index (excluding the root and small-file totals).</summary>
    static int CountIndexed(Node root)
    {
        int n = 0;
        var st = new Stack<Node>(); st.Push(root);
        while (st.Count > 0)
        {
            var x = st.Pop();
            var ch = x.Children;
            if (ch == null) continue;
            foreach (var c in ch) { if (!c.IsSmall) n++; if (c.IsDir) st.Push(c); }
        }
        return n;
    }

    /// <summary>Node by full path (within the scanned roots; null if deleted).</summary>
    public Node FindByPath(string path)
    {
        foreach (var r in Roots ?? Array.Empty<Node>())
        {
            var n = Scanner.FindPath(r, path);
            if (n != null && (n.Flags & NodeFlags.Gone) == 0) return n;
        }
        return null;
    }

    // ---------- matching ----------

    const int SAcroExact = 760, SExact = 1000, SPrefix = 700, SWord = 520, SSub = 320, SAcro = 260, SFuzzy1 = 180, SFuzzy2 = 110, SAncestor = 140, SEnding = 760;

    static bool IsBoundary(ReadOnlySpan<char> s, int i)
    {
        if (i == 0) return true;
        char p = s[i - 1], c = s[i];
        if (p == ' ' || p == '_' || p == '-' || p == '.' || p == '(' || p == '[' || p == '+' || p == ',') return true;
        if (char.IsLower(p) && char.IsUpper(c)) return true;
        if (char.IsLetter(p) != char.IsLetter(c) && char.IsDigit(c) != char.IsDigit(p)) return true;
        return false;
    }

    /// <summary>Word start for acronyms: after a space/_/-, or a lower→UPPER transition (a dot doesn't count).</summary>
    static bool IsWordStart(ReadOnlySpan<char> s, int i)
    {
        if (i == 0) return true;
        char p = s[i - 1], c = s[i];
        if (p == ' ' || p == '_' || p == '-' || p == '(' || p == '[' || p == '+') return true;
        if (char.IsLower(p) && char.IsUpper(c)) return true;
        if (char.IsDigit(c) && char.IsLetter(p)) return true;
        return false;
    }

    /// <summary>Scores how a term occurs in a name; 0 if it doesn't.</summary>
    static int MatchToken(ReadOnlySpan<char> name, string tok, out int pos, bool allowFuzzy)
    {
        var map = Fold.Map;
        int n = name.Length, m = tok.Length;
        pos = -1;
        if (m == 0) return 0;
        int first = -1, word = -1;
        if (m <= n)
        {
            char t0 = tok[0];
            for (int i = 0; i <= n - m; i++)
            {
                if (map[name[i]] != t0) continue;
                int j = 1;
                while (j < m && map[name[i + j]] == tok[j]) j++;
                if (j < m) continue;
                if (first < 0) first = i;
                if (IsBoundary(name, i)) { word = i; break; }
            }
        }
        if (first >= 0)
        {
            if (word == 0)
            {
                pos = 0;
                if (m == n) return SExact;
                int dot = name.LastIndexOf('.');
                if (dot == m) return SExact - 50;
                return SPrefix;
            }
            if (word > 0) { pos = word; return SWord; }
            pos = first; return SSub;
        }
        // initials / acronym: "wds" → WinDirStat, "ps" → "Photoshop Setup"
        if (m >= 2 && m <= 8 && n > 0 && (allowFuzzy || map[name[0]] == tok[0]))
        {
            int ti = 0, starts = 0, dot = name.LastIndexOf('.'), end = dot > 0 ? dot : n;
            for (int i = 0; i < end; i++)
            {
                if (!char.IsLetterOrDigit(name[i]) || !IsWordStart(name, i)) continue;
                starts++;
                if (ti < m && map[name[i]] == tok[ti]) ti++;
            }
            if (ti == m) { pos = 0; return starts == m ? SAcroExact : (allowFuzzy ? SAcro : 0); }
        }
        if (!allowFuzzy || m < 3) return 0;

        // typo tolerance: a substring match within at most 1 edit (2 for long terms)
        // Typo tolerance applies only at word starts and only to words starting with the same letter:
        // "photgraph" → "Photograph" matches, but mid-word fragments (e.g. "ourney" inside "Journey") never do.
        // 4 letters or fewer: no tolerance.
        if (m >= 5)
        {
            int k = m >= 9 ? 2 : 1;
            int best = k + 1;
            for (int i = 0; i < n && best > 1; i++)
            {
                if (!char.IsLetterOrDigit(name[i]) || !IsBoundary(name, i) || map[name[i]] != tok[0]) continue;
                int d = ApproxPrefix(name, i, tok, k, map);
                if (d < best) best = d;
            }
            if (best == 1) return SFuzzy1;
            if (best == 2 && k >= 2) return SFuzzy2;
        }
        return 0;
    }

    /// <summary>Minimum number of edits for tok to match a prefix starting at name[start..] (k+1 if more than k).</summary>
    static int ApproxPrefix(ReadOnlySpan<char> name, int start, string tok, int k, char[] map)
    {
        int m = tok.Length, n = Math.Min(name.Length - start, m + k);
        if (n < m - k) return k + 1;
        Span<int> prev = stackalloc int[m + 1];
        Span<int> cur = stackalloc int[m + 1];
        Span<int> prev2 = stackalloc int[m + 1];
        for (int i = 0; i <= m; i++) prev[i] = i;
        int best = prev[m];
        char lastC = '\0';
        for (int j = 1; j <= n; j++)
        {
            char c = map[name[start + j - 1]];
            cur[0] = j; // anchored at the start: cannot begin mid-word
            for (int i = 1; i <= m; i++)
            {
                int cost = tok[i - 1] == c ? 0 : 1;
                int v = Math.Min(Math.Min(prev[i] + 1, cur[i - 1] + 1), prev[i - 1] + cost);
                if (i > 1 && j > 1 && tok[i - 1] == lastC && tok[i - 2] == c) v = Math.Min(v, prev2[i - 2] + 1);
                cur[i] = v;
            }
            if (j >= m - k && cur[m] < best) best = cur[m];
            var tmp = prev2; prev2 = prev; prev = cur; cur = tmp;
            lastC = c;
        }
        return Math.Min(best, k + 1);
    }

    /// <summary>Sellers algorithm: minimum number of edits for tok to occur in name (k+1 if more than k).</summary>
    static int ApproxSubstring(ReadOnlySpan<char> name, string tok, int k, char[] map)
    {
        int m = tok.Length, n = name.Length;
        if (n < m - k) return k + 1;
        // q-gram prefilter: each edit breaks at most 2 bigrams
        int need = (m - 1) - 2 * k;
        if (need > 0)
        {
            int have = 0;
            for (int b = 0; b < m - 1 && have < need; b++)
            {
                char c0 = tok[b], c1 = tok[b + 1];
                for (int i = 0; i < n - 1; i++)
                    if (map[name[i]] == c0 && map[name[i + 1]] == c1) { have++; break; }
                if (have + (m - 2 - b) < need) return k + 1;
            }
            if (have < need) return k + 1;
        }
        Span<int> prev = stackalloc int[m + 1];
        Span<int> cur = stackalloc int[m + 1];
        Span<int> prev2 = stackalloc int[m + 1];
        for (int i = 0; i <= m; i++) prev[i] = i;
        int best = prev[m];
        char lastC = '\0';
        for (int j = 1; j <= n; j++)
        {
            char c = map[name[j - 1]];
            cur[0] = 0;
            int colMin = 0;
            for (int i = 1; i <= m; i++)
            {
                int cost = tok[i - 1] == c ? 0 : 1;
                int v = Math.Min(Math.Min(prev[i] + 1, cur[i - 1] + 1), prev[i - 1] + cost);
                if (i > 1 && j > 1 && tok[i - 1] == lastC && tok[i - 2] == c) v = Math.Min(v, prev2[i - 2] + 1); // transposition
                cur[i] = v;
                if (v < colMin || i == 1) colMin = i == 1 ? v : Math.Min(colMin, v);
            }
            if (cur[m] < best) best = cur[m];
            if (best == 0) return 0;
            var tmp = prev2; prev2 = prev; prev = cur; cur = tmp;
            lastC = c;
        }
        return Math.Min(best, k + 1);
    }

    static bool ContainsFolded(ReadOnlySpan<char> name, string tok)
    {
        var map = Fold.Map;
        int n = name.Length, m = tok.Length;
        for (int i = 0; i <= n - m; i++)
        {
            int j = 0;
            while (j < m && map[name[i + j]] == tok[j]) j++;
            if (j == m) return true;
        }
        return false;
    }

    /// <summary>
    /// For the quick search: the same results, but a program with that name is always among the first four (the cards). Folders are often
    /// named like the program inside them and would push it far down: for "unity" the first .exe came at place 30.
    /// </summary>
    public List<SearchHit> QueryQuick(SearchQuery q, int limit, out int total)
    {
        const int Cards = 4;
        var r = Query(q, limit, out total);
        if (q.HasFilter || q.IsEmpty || q.Tokens.Sum(t => t.Length) < 2) return r;
        var programs = new SearchQuery { Tokens = q.Tokens, PathTokens = q.PathTokens, Excludes = q.Excludes, Exts = new(Kinds.Runnable, StringComparer.OrdinalIgnoreCase) };
        var found = QueryCore(programs, 24, null, new int[q.Tokens.Count], out _, _programs);
        var whole = found.FirstOrDefault(h => IsWholeName(h.Node, q));
        // only part of the name: at the start of a word, and not from a cache or temporary folder
        var best = whole ?? found.FirstOrDefault(h => h.MatchPos >= 0 && IsBoundary(h.Node.Name, h.MatchPos) && (h.Node.Parent.Flags & NodeFlags.Noise) == 0);
        if (best == null) return r;
        int place = whole != null ? 1 : Cards - 1, now = r.FindIndex(h => h.Node == best.Node);
        if (now >= 0 && now <= place || whole == null && r.Take(Cards).Any(h => IsProgram(h.Node))) return r;
        if (now >= 0) r.RemoveAt(now);
        r.Insert(Math.Min(place, r.Count), best);
        if (r.Count > limit) r.RemoveRange(limit, r.Count - limit);
        return r;
    }

    static bool IsProgram(Node n)
    {
#if MAC
        if (n.IsDir) return IsAppFolder(n);
#else
        if (n.IsDir) return false;
#endif
        foreach (var e in Kinds.Runnable) if (n.Name.Length > e.Length + 1 && n.Name[^(e.Length + 1)] == '.' && n.Name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The typed words are the whole name of the program, with or without its ending.</summary>
    static bool IsWholeName(Node n, SearchQuery q)
    {
        if (q.PathTokens.Count > 0) return false;
        // "chrome", "chrome.exe" and "chrome exe" all mean chrome.exe
        var name = Fold.Str(n.Name); int dot = name.LastIndexOf('.'); var typed = string.Join(' ', q.Tokens).Replace('.', ' ');
        return name.Replace('.', ' ') == typed || dot > 0 && name[..dot].Replace('.', ' ') == typed;
    }

    /// <summary>A Mac app is a folder, but for the user it is one thing with an ending. Not the helper apps inside another one.</summary>
    static bool IsAppFolder(Node n)
    {
        if (!n.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return false;
        for (var p = n.Parent; p != null; p = p.Parent) if (p.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>Runs the query; returns the best 'limit' results by score.</summary>
    public List<SearchHit> Query(SearchQuery q, int limit, out int total) => Query(q, limit, out total, out _);

    /// <summary>Exact/substring matches first; if there are few results, a second, typo-tolerant pass.</summary>
    public List<SearchHit> Query(SearchQuery q, int limit, out int total, out bool usedFuzzy) => Query(q, limit, out total, out usedFuzzy, out _);

    /// <param name="usedFuzzy">There were no exact matches; everything shown is a similar name.</param>
    /// <param name="similar">Number of similar names added below the exact matches.</param>
    public List<SearchHit> Query(SearchQuery q, int limit, out int total, out bool usedFuzzy, out int similar)
    {
        usedFuzzy = false; similar = 0;
        var tokHits = new int[q.Tokens.Count];
        var r = QueryCore(q, limit, null, tokHits, out total);
        if (total < 25)
        {
            // apply tolerance only to terms that hardly ever occur in names (most likely misspelled)
            var fz = new bool[q.Tokens.Count]; bool any = false;
            for (int i = 0; i < fz.Length; i++) if (q.Tokens[i].Length >= 5 && tokHits[i] < 25) { fz[i] = true; any = true; }
            if (any)
            {
                var r2 = QueryCore(q, limit, fz, new int[q.Tokens.Count], out int t2);
                // exact matches always stay on top; similar names are only added below them
                var seen = new HashSet<Node>(r.Select(h => h.Node));
                foreach (var h in r2)
                {
                    if (r.Count >= limit) break;
                    if (!seen.Add(h.Node)) continue;
                    h.Fuzzy = true;
                    r.Add(h); similar++;
                }
                usedFuzzy = total == 0 && similar > 0;
                if (similar > 0) total = Math.Max(t2, r.Count); // the second pass also includes the exact matches
            }
        }
#if MAC
        return r;
#else
        return ResolveRecentLinks(r);
#endif
    }

#if !MAC
    // ---------- Windows "Recent" shortcuts ----------

    internal static string RecentDir = (Environment.GetFolderPath(Environment.SpecialFolder.Recent) ?? "").TrimEnd('\\') + "\\";
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long stamp, string target)> LinkCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a .lnk that Windows keeps in %APPDATA%\Microsoft\Windows\Recent (a pointer to something you opened).</summary>
    public static bool IsRecentLink(Node n) =>
        !n.IsDir && n.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && RecentDir.Length > 1
        && n.FullPath.StartsWith(RecentDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>The file or folder a Recent shortcut points to, if it still exists (cached per shortcut version).</summary>
    public static string RecentTarget(Node link)
    {
        string path = link.FullPath;
        if (LinkCache.TryGetValue(path, out var c) && c.stamp == link.LastWrite) return c.target;
        string target = null;
        try
        {
            var t = Care.ShellLink.Read(path).target;
            if (!string.IsNullOrWhiteSpace(t) && Path.IsPathFullyQualified(t) && (File.Exists(t) || Directory.Exists(t))) target = Path.GetFullPath(t);
        }
        catch { }
        LinkCache[path] = (link.LastWrite, target);
        return target;
    }

    /// <summary>
    /// Shortcuts from the Recent folder are replaced by what they point to: the real file or folder (its own name, path,
    /// Open and Show in Explorer). A shortcut whose target is gone, not scanned, or not a file at all (GUID-named shell
    /// items, temporary items) is left out. Duplicates of a hit already in the list are dropped.
    /// </summary>
    List<SearchHit> ResolveRecentLinks(List<SearchHit> hits)
    {
        if (!hits.Any(h => IsRecentLink(h.Node))) return hits;
        var seen = new HashSet<Node>();
        var result = new List<SearchHit>(hits.Count);
        foreach (var h in hits)
        {
            var n = h.Node;
            if (IsRecentLink(n))
            {
                var t = RecentTarget(n);
                n = t == null ? null : FindByPath(t);
                if (n == null) continue;
                h.Node = n; h.MatchPos = -1; h.MatchLen = 0;
            }
            if (seen.Add(n)) result.Add(h);
        }
        return result;
    }
#endif

    /// <param name="only">Look only at these places of the index.</param>
    List<SearchHit> QueryCore(SearchQuery q, int limit, bool[] fuzzyTok, int[] tokHits, out int total, int[] only = null)
    {
        var all = _all; var info = _info; var depth = _depth;
        total = 0;
        int count = only?.Length ?? all.Length;
        if (count == 0) return new List<SearchHit>();

        // filter setup
        bool[] extOk = null;
        var extSet = new HashSet<string>(q.Exts, StringComparer.OrdinalIgnoreCase);
        if (q.Kind != Kind.All && q.Kind != Kind.Folder) foreach (var e in Kinds.Exts[q.Kind]) extSet.Add(e);
        if (extSet.Count > 0)
        {
            extOk = new bool[65536];
            foreach (var e in extSet) { var id = ExtTable.Find(e); if (id != 0xFFFF) extOk[id] = true; }
        }
        bool onlyDirs = q.Kind == Kind.Folder;
#if MAC
        bool apps = extSet.Contains("app");   // an app is a folder there
#else
        const bool apps = false;
#endif
        bool onlyPrograms = extSet.Count > 0 && extSet.All(e => Kinds.OfExt(e) == Kind.Program);
        // "exe" typed as a word means the ending: those files come before names that only begin with it ("exec")
        var runnable = Kinds.Runnable.Select(ExtTable.Find).ToArray();
        var ending = q.Tokens.Select(t => Array.IndexOf(Kinds.Runnable, t) is >= 0 and var k ? runnable[k] : (ushort)0xFFFF).ToArray();
        Node scope = q.Scope;
        string scopeFold = q.ScopeText != null && scope == null ? Fold.Str(q.ScopeText.ToLowerInvariant()) : null;
        long nowTicks = DateTime.UtcNow.Ticks;
        long week = TimeSpan.FromDays(7).Ticks, month = TimeSpan.FromDays(30).Ticks;
        var tokens = q.Tokens.ToArray();
        var paths = q.PathTokens.ToArray();
        var excl = q.Excludes.ToArray();
        bool empty = q.IsEmpty;
        var favored = Favored;

        int parts = only != null ? Math.Clamp(count / 4000, 1, 4) : Math.Clamp(Environment.ProcessorCount, 1, 32);
        int chunk = (count + parts - 1) / parts;
        var partial = new List<SearchHit>[parts];
        var counts = new int[parts];

        Parallel.For(0, parts, p =>
        {
            int start = p * chunk, end = Math.Min(count, start + chunk);
            var local = new List<SearchHit>();
            int minKept = int.MinValue; int cnt = 0;
            char[] buf = null, buf2 = null;   // names with joined marks (own name, parent folders)
            for (int at = start; at < end; at++)
            {
                int i = only == null ? at : only[at];
                var n = all[i];
                if ((n.Flags & NodeFlags.Gone) != 0) continue; // deleted / refreshed
                if (onlyDirs && !n.IsDir) continue;
                if (extOk != null && (n.IsDir ? !(apps && IsAppFolder(n)) : !extOk[n.Ext])) continue;
                if (q.OnlyFiles && n.IsDir) continue;
                if (q.MinSize >= 0 && n.Size < q.MinSize) continue;
                if (q.MaxSize >= 0 && n.Size > q.MaxSize) continue;
                if (q.MinDate > 0 && n.LastWrite < q.MinDate) continue;
                if (empty && n.IsDir && !onlyDirs && extOk == null) continue;

                var name = Fold.Plain(n.Name, ref buf);
                int score = 0, mpos = -1, mlen = 0;
                if (!empty)
                {
                    bool ok = true; int nameHits = 0;
                    // try every term on the name first; if none matches, don't look at the parent folders at all
                    int missMask = 0;
                    for (int t = 0; t < tokens.Length; t++)
                    {
                        int s = MatchToken(name, tokens[t], out int pos, fuzzyTok != null && fuzzyTok[t]);
                        if (s == 0) { missMask |= 1 << Math.Min(t, 30); continue; }
                        if (ending[t] != 0xFFFF && s < SEnding && !n.IsDir && n.Ext == ending[t]) s = SEnding;
                        Interlocked.Increment(ref tokHits[t]);
                        nameHits++;
                        score += s;
                        if (mpos < 0 && pos >= 0 && s >= SSub && s != SAcroExact) { mpos = pos; mlen = tokens[t].Length; }
                    }
                    if (nameHits == 0 && (tokens.Length > 0 || paths.Length == 0)) continue;
                    if (missMask != 0)
                    {
                        for (int t = 0; t < tokens.Length && ok; t++)
                        {
                            if ((missMask & (1 << Math.Min(t, 30))) == 0) continue;
                            int a = 0; bool found = false;
                            for (var par = n.Parent; par != null && a < 8; par = par.Parent, a++)
                                if (ContainsFolded(Fold.Plain(par.Name, ref buf2), tokens[t])) { found = true; break; }
                            if (found) score += SAncestor - a * 10; else ok = false;
                        }
                    }
                    if (!ok || nameHits == 0 && paths.Length == 0) continue;
                    foreach (var pt in paths)
                    {
                        int s = MatchToken(name, pt[^1], out int pos, false);
                        if (s == 0) { ok = false; break; }
                        int need = pt.Length - 2;
                        for (var par = n.Parent; par != null && need >= 0; par = par.Parent)
                            if (ContainsFolded(Fold.Plain(par.Name, ref buf2), pt[need])) need--;
                        if (need >= 0) { ok = false; break; }
                        score += s + 200;
                        if (mpos < 0 && pos >= 0) { mpos = pos; mlen = pt[^1].Length; }
                    }
                    if (!ok) continue;
                    if (excl.Length > 0)
                    {
                        bool bad = false;
                        foreach (var x in excl) if (ContainsFolded(name, x)) { bad = true; break; }
                        if (bad) continue;
                    }
                    score -= Math.Min(name.Length, 80) * 2;
                    score -= depth[i] * 4;
                    if (n.IsDir) score += 30;
                }
                else
                {
                    // empty query: most recently changed first
                    if (n.LastWrite > Scanner.FutureLimit) continue;
                    long age = nowTicks - n.LastWrite;
                    score = (int)Math.Clamp(1_000_000 - age / TimeSpan.TicksPerMinute, -1_000_000_000, 1_000_000);
                    if ((info[i] & 1) != 0 && !q.HasFilter) continue;
                    // programs that change all the time in build, cache and temporary folders: after the others
                    if (onlyPrograms && (info[i] & 4) != 0) score -= 400 * 24 * 60;
                }

                if (scope != null && !scope.IsAncestorOf(n)) continue;
                if (scopeFold != null)
                {
                    bool f = false;
                    for (var par = n.Parent; par != null; par = par.Parent) if (ContainsFolded(Fold.Plain(par.Name, ref buf2), scopeFold)) { f = true; break; }
                    if (!f) continue;
                }

                if (!empty)
                {
                    long age = nowTicks - n.LastWrite;
                    if (age < week) score += 80; else if (age < month) score += 40;
                    if ((info[i] & 1) != 0) score -= (info[i] & 4) == 0 && !n.IsDir && Array.IndexOf(runnable, n.Ext) >= 0 ? 120 : 380;
                    if ((info[i] & 2) != 0) score += 60;
                }

                cnt++;
                if (local.Count >= limit && score <= minKept) continue;
                if (favored.Count > 0 && favored.Contains(n.FullPath)) score += 400;
                local.Add(new SearchHit { Node = n, Score = score, MatchPos = mpos, MatchLen = mlen });
                if (local.Count >= limit * 2)
                {
                    local.Sort((a, b) => b.Score.CompareTo(a.Score));
                    local.RemoveRange(limit, local.Count - limit);
                    minKept = local[^1].Score;
                }
            }
            partial[p] = local; counts[p] = cnt;
        });

        total = counts.Sum();
        var res = partial.SelectMany(x => x).ToList();
        res.Sort((a, b) => { int c = b.Score.CompareTo(a.Score); return c != 0 ? c : b.Node.Size.CompareTo(a.Node.Size); });
        if (res.Count > limit) res.RemoveRange(limit, res.Count - limit);
        foreach (var h in res) Fold.Original(h.Node.Name, ref h.MatchPos, ref h.MatchLen);
        return res;
    }
}
