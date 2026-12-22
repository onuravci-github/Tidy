namespace Tidy;

/// <summary>What the panel beside the folder tree shows: space per file type and the largest files (shared by Windows and Mac).</summary>
public static class SideLists
{
    public static (List<int> exts, long[] size, int[] cnt, List<Node> big) Collect(Node root)
    {
        int ec = ExtTable.Count + 1;
        var size = new long[Math.Max(ec, 65536)]; var cnt = new int[size.Length];
        var top = new PriorityQueue<Node, long>();
        foreach (var n in Scanner.Walk(root))
        {
            if (n.IsDir || n.IsSmall) continue;
            size[n.Ext] += n.Size; cnt[n.Ext]++;
            if (top.Count < 300) top.Enqueue(n, n.Size);
            else if (n.Size > top.Peek().Size) { top.Dequeue(); top.Enqueue(n, n.Size); }
        }
        var exts = Enumerable.Range(0, size.Length).Where(i => cnt[i] > 0).OrderByDescending(i => size[i]).ToList();
        var big = new List<Node>(); while (top.Count > 0) big.Add(top.Dequeue()); big.Reverse();
        return (exts, size, cnt, big);
    }

    /// <summary>Gives the twelve largest types their colours and builds the rows.</summary>
    public static List<ExtRow> ExtRows((List<int> exts, long[] size, int[] cnt, List<Node> big) res)
    {
        Array.Clear(Palette.ExtColors);
        int k = 0;
        foreach (var e in res.exts) { if (k >= Palette.Colors.Length) break; if (e == 0) continue; Palette.ExtColors[e] = Palette.Colors[k++]; }
        long max = res.exts.Count > 0 ? res.size[res.exts[0]] : 1;
        return res.exts.Take(400).Select(e =>
        {
            string en = ExtTable.Name((ushort)e);
            var kind = Kinds.OfExt(en);
            string kn = kind switch
            {
                Kind.All => "", Kind.Folder => Loc.T("main.extkind.folder"), Kind.Document => Loc.T("main.extkind.doc"), Kind.Image => Loc.T("main.extkind.image"),
                Kind.Video => Loc.T("main.extkind.video"), Kind.Audio => Loc.T("main.extkind.audio"), Kind.Archive => Loc.T("main.extkind.archive"),
                Kind.Program => Loc.T("main.extkind.program"), Kind.Code => Loc.T("main.extkind.code"), _ => "",
            };
            return new ExtRow
            {
                Ext = (ushort)e,
                Name = (e == 0 ? Loc.T("main.ext.none") : "." + en) + (kn.Length > 0 ? "  ·  " + kn : ""),
                Swatch = Palette.Brush(Palette.ExtColors[e] != 0 ? Palette.ExtColors[e] : Palette.Other),
                SizeText = Fmt.Size(res.size[e]),
                CountText = Fmt.Count(res.cnt[e]),
                BarWidth = Math.Max(2, 170.0 * res.size[e] / Math.Max(1, max)),
            };
        }).ToList();
    }
}
