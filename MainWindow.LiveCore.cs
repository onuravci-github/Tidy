using System.IO;

namespace Tidy;

/// <summary>
/// Live watching, the part without window code (shared by Windows and Mac): reads changed folders again and applies the
/// differences to the tree. The watchers themselves are in MainWindow.Live.cs (Windows) and Mac\MainWindow.Actions.cs.
/// </summary>
public partial class MainWindow
{
#if MAC
    // some Mac disks keep "Report.mov" and "report.mov" apart; mixing them up would show one under the name of the other. On the
    // usual disks a pure upper/lower case change then counts as a rename, like any other
    static readonly StringComparer NameComparer = StringComparer.Ordinal;
#else
    static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
#endif

    void MarkDirty(string path)
    {
#if MAC
        path = MacDisks.Visible(path);
#endif
        var dir = Path.GetDirectoryName(path);
        if (dir != null) _dirty[dir] = 0;
    }

    sealed class LiveJob
    {
        public DriveCard Card;
        public Node Target;
        public string Path;
        public List<DirEntry> Entries;
        public Dictionary<string, Node> NewDirs;
    }

    /// <summary>In the background: finds the changed folders, reads their contents, scans new subfolders.</summary>
    List<LiveJob> PrepareLive(List<(DriveCard card, string path)> work)
    {
        var jobs = new Dictionary<Node, LiveJob>();
        foreach (var (card, path0) in work)
        {
            var root = card.Node;
            if (root == null) continue;
            // folder not yet in the tree: sync the nearest existing parent folder
            string p = path0; Node n = null;
            while (p != null)
            {
                n = Scanner.FindPath(root, p);
                if (n != null) break;
                p = Path.GetDirectoryName(p);
            }
            if (n == null || !n.IsDir || (n.Flags & (NodeFlags.Reparse | NodeFlags.Gone)) != 0) continue;
#if MAC
            if (!n.IsRoot && Scanner.SkipDir?.Invoke(n.FullPath) == true) continue;   // another disk or a server was connected here since the scan
#endif
            if (!jobs.ContainsKey(n)) jobs[n] = new LiveJob { Card = card, Target = n, Path = n.FullPath };
        }

        var list = jobs.Values.ToList();
        Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4 }, j =>
        {
            j.Entries = Scanner.ListDir(j.Path);
            if (j.Entries == null)
            {
                // folder no longer exists: sync the parent folder
                if (!Directory.Exists(j.Path) && j.Target.Parent != null) MarkDirty(j.Path);
                return;
            }
#if MAC
            // a disk or server connected inside this folder is listed but not entered, as in the scan
            if (Scanner.SkipDir != null) j.Entries = j.Entries.Select(e => e.Dir && !e.Reparse && Scanner.SkipDir(Path.Join(j.Path, e.Name)) ? e with { Reparse = true } : e).ToList();
#endif
            var existingDirs = new HashSet<string>(NameComparer);
            foreach (var c in j.Target.Children ?? Node.Empty) if (c.IsDir) existingDirs.Add(c.Name);
            var fresh = j.Entries.Where(e => e.Dir && !e.Reparse && !existingDirs.Contains(e.Name)).ToList();
            if (fresh.Count == 0) return;
            j.NewDirs = new Dictionary<string, Node>(NameComparer);
            foreach (var e in fresh)
            {
                try
                {
                    var full = Path.Join(j.Path, e.Name);
                    // only a few new folders: scan each one multi-threaded (large moves finish quickly)
                    var sub = fresh.Count <= 4 ? new Scanner().Scan(full, CancellationToken.None, j.Target) : new Scanner().ScanSerial(full, j.Target);
                    j.NewDirs[e.Name] = sub;
                }
                catch { }
            }
        });
        return list;
    }

    /// <summary>On the UI thread: compares the prepared contents with the tree and applies the differences.</summary>
    int ApplyLive(LiveJob j)
    {
        if (j.Entries == null) return 0;
        var node = j.Card.Node == null ? null : Scanner.FindPath(j.Card.Node, j.Path);
        if (node == null || !node.IsDir || (node.Flags & NodeFlags.Gone) != 0) return 0;

        var old = node.Children ?? Node.Empty;
        var byName = new Dictionary<string, Node>(old.Length, NameComparer);
        Node oldSmall = null;
        foreach (var c in old) { if (c.IsSmall) oldSmall = c; else byName.TryAdd(c.Name, c); }
        var list = new List<Node>(j.Entries.Count);
        bool changed = false;
        bool noise = (node.Flags & NodeFlags.Noise) != 0;
        int limit = Scanner.SmallLimit;
        long smallBytes = 0, smallLw = 0; int smallCount = 0;

        foreach (var e in j.Entries)
        {
            if (!e.Dir && limit > 0 && e.OwnLength < limit && !Scanner.KeepSmall(e.Name, noise))
            {
                // small file: add to the aggregate entry (drop it if it was previously kept individually)
                smallBytes += e.Size; smallCount++;
                if (e.LastWrite > smallLw && e.LastWrite < Scanner.FutureLimit) smallLw = e.LastWrite;
                if (byName.Remove(e.Name, out var was)) { LiveGone(was); changed = true; }
                continue;
            }
            byName.Remove(e.Name, out var ex);
            if (e.Dir)
            {
                if (ex != null && ex.IsDir) { list.Add(ex); continue; }
                if (ex != null) LiveGone(ex);
                changed = true;
                if (!e.Reparse && j.NewDirs != null && j.NewDirs.TryGetValue(e.Name, out var nd)) nd.Parent = node;
                else
                {
                    nd = new DirNode { Name = e.Name, Parent = node, Flags = NodeFlags.Dir | (e.Reparse ? NodeFlags.Reparse : 0), Children = Node.Empty, LastWrite = e.LastWrite };
                    Scanner.InheritNoise(nd);
                    if (!e.Reparse) _dirty[Path.Join(j.Path, e.Name)] = 0; // read its contents on the next round
                }
                list.Add(nd);
            }
            else
            {
                if (ex != null && !ex.IsDir)
                {
                    if (ex.Size != e.Size || ex.LastWrite != e.LastWrite) { ex.Size = e.Size; ex.LastWrite = e.LastWrite; changed = true; }
                    list.Add(ex); continue;
                }
                if (ex != null) LiveGone(ex);
                changed = true;
                list.Add(new Node { Name = e.Name, Parent = node, Size = e.Size, LastWrite = e.LastWrite, Files = 1, Ext = ExtTable.IdOf(e.Name) });
            }
        }
        foreach (var gone in byName.Values) { LiveGone(gone); changed = true; }
        // small-file total
        if (smallCount > 0)
        {
            if (oldSmall != null && oldSmall.Size == smallBytes && oldSmall.Files == smallCount && oldSmall.LastWrite == smallLw) list.Add(oldSmall);
            else { list.Add(Scanner.MakeSmall(node, smallBytes, smallCount, smallLw)); if (oldSmall != null) oldSmall.Flags |= NodeFlags.Gone; changed = true; }
        }
        else if (oldSmall != null) { oldSmall.Flags |= NodeFlags.Gone; changed = true; }
        if (!changed) return 0;

        var arr = list.ToArray();
        node.Children = arr;
        Scanner.PropagateUp(node); // propagates sizes upwards and sorts
        if (_viewRoot != null && (node == _viewRoot || _viewRoot.IsAncestorOf(node) || node.IsAncestorOf(_viewRoot))) _viewDirty = true;
        return 1;
    }

#if MAC && LOCAL_TESTS
    /// <summary>For tests: applies a folder listing to a tree that isn't on a real disk.</summary>
    public int ApplyLiveForTest(Node root, List<DirEntry> entries) => ApplyLive(new LiveJob { Card = new DriveCard { Root = root.Name, Node = root }, Target = root, Path = root.FullPath, Entries = entries });
#endif
}
