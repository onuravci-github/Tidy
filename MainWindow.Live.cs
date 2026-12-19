using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Tidy;

/// <summary>
/// Live watching: catches changes on fixed drives (FileSystemWatcher), re-reads only the direct contents
/// of the changed folder and applies them to the tree. Even if the app stays in the tray for days,
/// search results and sizes stay up to date.
/// </summary>
public partial class MainWindow
{
    readonly List<FileSystemWatcher> _watchers = new();
    readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _overflow = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> _lastFullScan = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _liveBusy, _indexDirty, _viewDirty;
    long _lastIndexBuild, _lastInput;

    void SetupLive()
    {
        _liveTimer.Tick += (s, e) => LiveTick();
        PreviewMouseDown += (s, e) => _lastInput = Environment.TickCount64;
        PreviewMouseWheel += (s, e) => _lastInput = Environment.TickCount64;
        PreviewKeyDown += (s, e) => _lastInput = Environment.TickCount64;
        Activated += (s, e) => RefreshViewIfDirty();
        Closed += (s, e) => { foreach (var w in _watchers) w.Dispose(); _watchers.Clear(); };
    }

    void WatchDrive(DriveCard card, bool force = false)
    {
        if (TestRun && !force) return;
        if (_watchers.Any(w => string.Equals(w.Path, card.Root, StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            var w = new FileSystemWatcher(card.Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            w.Created += (s, e) => MarkDirty(e.FullPath);
            w.Deleted += (s, e) => MarkDirty(e.FullPath);
            w.Changed += (s, e) => MarkDirty(e.FullPath);
            w.Renamed += (s, e) => { MarkDirty(e.OldFullPath); MarkDirty(e.FullPath); };
            w.Error += (s, e) => _overflow[card.Root] = 0; // too many changes: rescan the drive from scratch
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
            if (!_liveTimer.IsEnabled) _liveTimer.Start();
        }
        catch { }
    }

    void MarkDirty(string path)
    {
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

    async void LiveTick()
    {
        if (_liveBusy) return;

        // if the event buffer overflowed: quietly rescan that drive from scratch (at most once every 10 minutes)
        foreach (var root in _overflow.Keys.ToList())
        {
            var card = _drives.FirstOrDefault(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
            if (card == null) { _overflow.TryRemove(root, out _); continue; }
            if (card.Scanner != null) continue;
            if (_lastFullScan.TryGetValue(root, out var t) && (DateTime.Now - t).TotalMinutes < 10) continue;
            _overflow.TryRemove(root, out _);
            _ = ScanDrive(card);
        }

        var work = new List<(DriveCard, string)>();
        foreach (var p in _dirty.Keys.ToList())
        {
            var card = _drives.FirstOrDefault(d => d.Node != null && p.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase));
            if (card == null) { _dirty.TryRemove(p, out _); continue; }
            if (card.Scanner != null) continue; // drive is being scanned: handled later
            _dirty.TryRemove(p, out _);
            work.Add((card, p));
        }

        if (work.Count > 0)
        {
            _liveBusy = true;
            try
            {
                var jobs = await Task.Run(() => PrepareLive(work));
                int changed = 0;
                foreach (var j in jobs) changed += ApplyLive(j);
                if (changed > 0) _indexDirty = true;
            }
            catch { }
            finally { _liveBusy = false; }
        }

        bool idle = Environment.TickCount64 - _lastInput > 2500 && Mouse.LeftButton == MouseButtonState.Released && Mouse.Captured == null;
        if (IsVisible && idle)
        {
            RefreshViewIfDirty();
            // while visible, quietly refresh the index; the result list updates when the user types
            if (_indexDirty && !_indexTimer.IsEnabled && Environment.TickCount64 - _lastIndexBuild > 5000 && _drives.All(d => d.Scanner == null))
                RebuildIndex(rerun: false);
        }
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
            var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in j.Target.Children ?? Node.Empty) if (c.IsDir) existingDirs.Add(c.Name);
            var fresh = j.Entries.Where(e => e.Dir && !e.Reparse && !existingDirs.Contains(e.Name)).ToList();
            if (fresh.Count == 0) return;
            j.NewDirs = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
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
        var byName = new Dictionary<string, Node>(old.Length, StringComparer.OrdinalIgnoreCase);
        Node oldSmall = null;
        foreach (var c in old) { if (c.IsSmall) oldSmall = c; else byName.TryAdd(c.Name, c); }
        var list = new List<Node>(j.Entries.Count);
        bool changed = false;
        bool noise = (node.Flags & NodeFlags.Noise) != 0;
        int limit = Scanner.SmallLimit;
        long smallBytes = 0, smallLw = 0; int smallCount = 0;

        foreach (var e in j.Entries)
        {
            if (!e.Dir && limit > 0 && e.Size < limit && !Scanner.KeepSmall(e.Name, noise))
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

    void LiveGone(Node n)
    {
        Scanner.MarkGone(n);
        _expanded.Remove(n);
        var parent = n.Parent;
        if (Map.Root != null && (Map.Root == n || n.IsAncestorOf(Map.Root))) Map.Root = parent;
        if (_viewRoot != null && (_viewRoot == n || n.IsAncestorOf(_viewRoot)) && parent != null)
            Dispatcher.BeginInvoke(() => ShowAnalysis(parent));
    }

    /// <summary>If the visible tree changed, refreshes the list, map and side panels (without rescanning).</summary>
    void RefreshViewIfDirty()
    {
        if (!_viewDirty || _viewRoot == null || MapView.Visibility != Visibility.Visible) return;
        _viewDirty = false;
        RebuildRows();
        Map.Rerender();
        MapInfo.Text = MapCaption(Map.Root);
        UpdateSummary();
        UpdateSideLists();
    }

    /// <summary>When the window comes back from the tray: show the accumulated changes, refresh the index.</summary>
    void OnShownAgain()
    {
        RefreshViewIfDirty();
        if (_indexDirty && _drives.All(d => d.Scanner == null)) RebuildIndex(rerun: true);
    }
}
