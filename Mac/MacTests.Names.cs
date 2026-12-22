#if LOCAL_TESTS
using System.IO;
using System.Text;

namespace Tidy;

/// <summary>
/// Self-tests for names with accents: "ö" as one character or as "o" + a mark (usual in Mac file names). Both spellings of a name
/// must be found by both spellings of the typed text, with the same score and the right letters highlighted.
/// </summary>
static class NameTests
{
    static string C(string s) => s.Normalize(NormalizationForm.FormC);
    static string D(string s) => s.Normalize(NormalizationForm.FormD);
    static string Hex(string s) => s == null ? "null" : string.Concat(s.Select(c => c < 127 ? c.ToString() : $"<{(int)c:X4}>"));

    static DirNode Dir(Node parent, string name) => Add(parent, new DirNode { Name = name, Flags = NodeFlags.Dir, Children = Node.Empty });
    static Node File_(Node parent, string name) => Add(parent, new Node { Name = name, Size = 5 << 20, LastWrite = DateTime.UtcNow.AddDays(-90).Ticks });
    static T Add<T>(Node parent, T n) where T : Node { n.Parent = parent; if (!n.IsDir) n.Ext = ExtTable.IdOf(n.Name); parent.Children = parent.Children.Append(n).ToArray(); return n; }
    static DirNode Root() => new() { Name = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "names")), Flags = NodeFlags.Dir | NodeFlags.Root, Children = Node.Empty };
    static List<SearchHit> Find(Node root, string text) { var ix = new SearchIndex(); ix.Build(new[] { root }); return ix.Query(SearchQuery.Parse(text), 50, out _); }

    public static void Run(Action<string, bool, object> check, string box)
    {
        // typed text → name and the part of it that must be highlighted; every combination of spellings, and all four agree on the score
        void Same(string name, string typed, string part)
        {
            var bad = new List<string>(); var scores = new HashSet<int>();
            foreach (var n in new[] { C(name), D(name) }) foreach (var t in new[] { C(typed), D(typed) })
            {
                var r = Root(); File_(r, n); File_(r, "other.txt"); var h = Find(r, t).FirstOrDefault(x => x.Node.Name == n);
                var mid = h == null ? null : HitRow.From(h.Node, 0, h.MatchPos, h.MatchLen).Mid; if (h != null) scores.Add(h.Score);
                if (h == null || C(mid) != C(part) || part.Length > 0 && !n.Contains(mid, StringComparison.Ordinal)) bad.Add($"{Hex(t)} in {Hex(n)}: {Hex(mid)}");
            }
            check($"names: '{typed}' finds '{name}' in both spellings", bad.Count == 0 && scores.Count == 1, string.Join(" | ", bad) + " scores " + string.Join(",", scores));
        }
        Same("öasğ", "ö", "ö"); Same("öasğ", "öasğ", "öasğ"); Same("öasğ", "oasg", "öasğ"); Same("öasğ.txt", "ASĞ", "asğ"); Same("Büyük öasğ rapor.pdf", "öasğ", "öasğ");
        Same("İstanbul.jpg", "istanbul", "İstanbul"); Same("İstanbul.jpg", "İSTANBUL", "İstanbul"); Same("Ilık ığdır.txt", "ılık", "Ilık"); Same("Ilık ığdır.txt", "IĞDIR", "ığdır");
        Same("Şeker çayı.txt", "şeker", "Şeker"); Same("Şeker çayı.txt", "çayı", "çayı"); Same("Fotoğraflar", "fotoğraf", "fotoğraf".Replace('f', 'F')[..1] + "otoğraf");
        Same("한글 문서.txt", "한글", "한글"); Same("한글 문서.txt", "문서", "문서"); Same("ガイド.pdf", "ガイ", "ガイ"); Same("мой файл.txt", "мой", "мой");
        Same("Việt Nam.txt", "việt", "Việt"); Same("Dvořák.mp3", "dvořák", "Dvořák"); Same("क़लम.txt", "क़लम", "क़लम");
#if MAC
        Same("Việt Nam.txt", "viet", "Việt"); Same("Dvořák.mp3", "dvorak", "Dvořák"); Same("Dvořák.mp3", "dvor", "Dvoř"); Same("Ǖber.txt", "uber", "Ǖber");
#endif
        Same("Fotoğraf.jpg", "fotoğrfa", ""); Same("Günlüğüm.txt", "günlğüm", "");                 // typing mistakes
        Same("Çok Önemli Şey.txt", "çöş", ""); Same("Çok Önemli Şey.txt", "cos", "");                // first letters
        Same("DoğumGünü.mp4", "günü", "Günü"); Same("rapor2ö.txt", "2ö", "2ö");                      // word starts without a space

        // marks in an unusual order, more than one on a letter, a mark after a letter that has none in Unicode, a mark alone
        var odd = Root(); foreach (var n in new[] { "vie\u0302\u0323t.txt", "i\u0307zmir.txt", "s\u0327\u0308ok.txt", "q\u0308uiz.txt", "\u0308tek.txt", "a\u030Angstrom.txt", "\u212Bngs.txt" }) File_(odd, n);
        bool Finds(string typed, string name) => Find(odd, typed).Any(h => h.Node.Name == name);
        check("names: marks in any order and number", Finds("vi\u1EC7t", "vie\u0302\u0323t.txt") && Finds("vie\u0323\u0302t", "vie\u0302\u0323t.txt") && Finds("izmir", "i\u0307zmir.txt") && Finds("\u0130zmir", "i\u0307zmir.txt") && Finds("i\u0307zmir", "i\u0307zmir.txt")
            && Finds("şok", "s\u0327\u0308ok.txt") && Finds("quiz", "q\u0308uiz.txt") && Finds("q\u0308uiz", "q\u0308uiz.txt") && Finds("tek", "\u0308tek.txt") && Finds("ångstrom", "a\u030Angstrom.txt") && Finds("ång", "\u212Bngs.txt"), null);
        var orphan = Find(odd, "tek")[0]; check("names: a mark at the start belongs to the match", HitRow.From(orphan.Node, 0, orphan.MatchPos, orphan.MatchLen).Mid == "\u0308tek", Hex(HitRow.From(orphan.Node, 0, orphan.MatchPos, orphan.MatchLen).Mid));

        // folder parts, "in:", words left out, extensions and kinds
        foreach (var form in new Func<string, string>[] { C, D })
        {
            var r = Root(); var f = Dir(r, form("Düğün Fotoğrafları")); var g = File_(f, form("gözlük.jpg")); File_(r, form("gözlük müzik.txt")); var e = File_(r, form("dosya.özg"));
            foreach (var typed in new Func<string, string>[] { C, D })
            {
                bool One(string q, Node want) { var l = Find(r, typed(q)); return l.Count == 1 && l[0].Node == want; }
                check($"names: folders, exclusions, filters ({(form(".ö") == ".ö" ? "one character" : "letter + mark")} on disk, {(typed("ö") == "ö" ? "one character" : "letter + mark")} typed)",
                    One("düğün/gözlük", g) && One("gözlük in:düğün", g) && One("gözlük fotoğrafları", g) && One("gözlük -müzik", g) && One("ext:özg", e) && One("*.özg", e) && One("tür:resim gözlük", g) && One("içinde:düğün gözlük", g), null);
            }
        }

        // paths: the same place in the other spelling; two different files that differ only in it stay two
        var pr = Root(); pr.Name = D(Path.Combine(pr.Name, "Müzik")); var pd = Dir(pr, D("Şarkılar")); var pf = File_(pd, D("öasğ.txt"));
        check("paths: found in either spelling", Scanner.FindPath(pr, pf.FullPath) == pf && Scanner.FindPath(pr, C(pf.FullPath)) == pf && Scanner.FindPath(pr, C(pf.FullPath).ToUpperInvariant()) == pf && Scanner.FindPath(pr, C(pr.Name)) == pr && pf.FullPath == D(pf.FullPath), Hex(pf.FullPath));
        var one = File_(pd, C("çift.txt")); var two = File_(pd, D("çift.txt")); var upper = File_(pd, C("ÇİFT.TXT"));
        check("paths: the exact spelling wins", Scanner.FindPath(pr, Path.Combine(pd.FullPath, C("çift.txt"))) == one && Scanner.FindPath(pr, Path.Combine(pd.FullPath, D("çift.txt"))) == two && Scanner.FindPath(pr, Path.Combine(pd.FullPath, D("ÇİFT.TXT"))) == upper, null);
        check("paths: inside a folder", NameForm.IsUnder(C(pf.FullPath), pr.Name) && NameForm.IsUnder(C(pr.Name), pr.Name) && !NameForm.IsUnder(pr.Name + "2", pr.Name) && NameForm.IsUnder("/Users/x", "/") == (Path.DirectorySeparatorChar == '/'), null);
        var fav = new SearchIndex { Favored = new HashSet<string>(new[] { C(pf.FullPath) }, NameForm.Paths) }; fav.Build(new[] { pr }); int With() => fav.Query(SearchQuery.Parse("öasğ"), 5, out _)[0].Score; int with = With(); fav.Favored.Clear();
        check("paths: opened before, saved in the other spelling", with - With() == 400, with - With());
        var set = new Settings(); set.AddRecent(C("öasğ")); set.AddRecent(D("öasğ")); set.AddFavored(C(pf.FullPath)); set.AddFavored(pf.FullPath); check("recent words and files are kept once", set.Recent.Count == 1 && set.Favored.Count == 1 && set.Favored[0] == pf.FullPath, $"{set.Recent.Count} {set.Favored.Count}");
        check("names on the disk are not changed", pf.Name == D("öasğ.txt") && one.Name != two.Name, null);

        Disk(check, Path.Combine(box, "accents"));
    }

    /// <summary>Real files with "letter + mark" names: scanned, searched, found by path, and reported by the system when they change.</summary>
    static void Disk(Action<string, bool, object> check, string dir)
    {
        dir = Path.Combine(MacNative.Target(Directory.CreateDirectory(dir).FullName), D("Çalışma")); Directory.CreateDirectory(dir); var path = Path.Combine(dir, D("öasğ.txt")); File.WriteAllBytes(path, new byte[70_000]); File.WriteAllBytes(Path.Combine(dir, C("ığdır.txt")), new byte[70_000]);
        var top = Path.GetDirectoryName(dir); var root = new Scanner().Scan(top, CancellationToken.None); var node = Scanner.Walk(root).First(n => C(n.Name) == C("öasğ.txt"));
        var h = Find(root, C("öasğ")).FirstOrDefault(); check("disk: 'öasğ' is found", h?.Node == node && C(HitRow.From(h.Node, 0, h.MatchPos, h.MatchLen).Mid) == C("öasğ"), Hex(node.Name));
        check("disk: found by path in either spelling, and the path opens", Scanner.FindPath(root, C(path)) == node && Scanner.FindPath(root, D(path)) == node && File.Exists(node.FullPath), Hex(node.FullPath));
        if (OperatingSystem.IsMacOS()) check("disk: both spellings are one file here", File.Exists(C(path)) && File.Exists(D(path)), null);

        // what the system reports leads to the folder in the tree, whichever spelling the change was made with
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var w = new FileSystemWatcher(top) { IncludeSubdirectories = true })
        {
            w.Created += (_, e) => seen.Enqueue(e.FullPath); w.Changed += (_, e) => seen.Enqueue(e.FullPath); w.EnableRaisingEvents = true; Thread.Sleep(500);
            var into = OperatingSystem.IsMacOS() ? C(dir) : dir; File.WriteAllBytes(Path.Combine(into, C("yeni ç.txt")), new byte[70_000]); File.WriteAllBytes(Path.Combine(into, D("yeni ü.txt")), new byte[70_000]);
            string[] New() => seen.Where(p => C(p).Contains("yeni")).ToArray();
            for (int i = 0; i < 100 && New().Select(C).Distinct().Count() < 2; i++) Thread.Sleep(100);
            var l = New(); check("disk: reported changes lead to the folder in the tree", l.Select(C).Distinct().Count() == 2 && l.All(p => Scanner.FindPath(root, Path.GetDirectoryName(p)) is { } d && C(d.Name) == C("Çalışma")), string.Join(" | ", l.Distinct().Select(Hex)));
        }
        var again = new Scanner().Scan(top, CancellationToken.None); check("disk: new files are found after the next look", Find(again, "\"yeni ç\"").Count(h => !h.Fuzzy) == 1 && Find(again, D("\"yeni ü\"")).Count(h => !h.Fuzzy) == 1, null);
    }

    /// <summary>The window's own live update: a change below an accented folder, reported in the other spelling, reaches the tree.</summary>
    public static void Live(Action<string, bool, object> check, MainWindow w, string folder, Action<double, Func<bool>> pump)
    {
        var dir = Path.Combine(folder, D("Gösteri Çekimi")); Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, D("ilk ö.mov")), new byte[1 << 20]);
        Node Now(string p) => Scanner.FindPath(w.DriveRoots[0], p);
        w.NotifyChanged(new[] { dir }); pump(10, () => Now(Path.Combine(dir, D("ilk ö.mov"))) != null); var first = Now(dir);
        File.WriteAllBytes(Path.Combine(dir, D("ikinci ü.mov")), new byte[1 << 20]);
        var reported = Path.Combine(C(dir), C("ikinci ü.mov")); w.NotifyChanged(new[] { reported }); pump(10, () => Now(reported) != null);
        check("live update: reported in the other spelling", first != null && Now(reported) is { } n && n.Parent == first && Now(dir) == first && first.Children.Count(c => !c.IsSmall) == 2 && File.Exists(n.FullPath), Hex(Now(reported)?.FullPath));
    }
}
#endif
