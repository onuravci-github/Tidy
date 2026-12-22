using System.Collections.Concurrent;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace Tidy;

/// <summary>Deleting, moving, refreshing, menus and keys, and live watching of the disks.</summary>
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
        _liveTimer.Tick += (_, _) => LiveTick();
        PointerPressed += (_, _) => _lastInput = Environment.TickCount64;
        PointerWheelChanged += (_, _) => _lastInput = Environment.TickCount64;
        Activated += (_, _) => RefreshViewIfDirty();
        Closed += (_, _) => { foreach (var w in _watchers) w.Dispose(); _watchers.Clear(); };
    }

    void WatchDrive(DriveCard card)
    {
        if (_watchers.Any(w => w.Path == card.Root)) return;
        try
        {
            var w = new FileSystemWatcher(card.Root)
            { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite };
            w.Created += (_, e) => MarkDirty(e.FullPath); w.Deleted += (_, e) => MarkDirty(e.FullPath); w.Changed += (_, e) => MarkDirty(e.FullPath);
            w.Renamed += (_, e) => { MarkDirty(e.OldFullPath); MarkDirty(e.FullPath); };
            w.Error += (_, _) => _overflow[card.Root] = 0;
            w.EnableRaisingEvents = true;
            _watchers.Add(w); _liveTimer.Start();
        }
        catch (Exception e) { App.LogError(e); }
    }

    async void LiveTick()
    {
        if (_liveBusy) return;
        foreach (var root in _overflow.Keys.ToList())
        {
            var card = _drives.FirstOrDefault(d => d.Root == root);
            if (card == null) { _overflow.TryRemove(root, out _); continue; }
            if (card.Scanner != null || _lastFullScan.TryGetValue(root, out var t) && (DateTime.Now - t).TotalMinutes < 10) continue;
            _overflow.TryRemove(root, out _); _ = ScanDrive(card);
        }
        var work = new List<(DriveCard, string)>();
        foreach (var p in _dirty.Keys.ToList())
        {
            var card = DriveOf(p);
            if (card?.Node == null && card?.Scanner == null) { _dirty.TryRemove(p, out _); continue; }
            if (card.Scanner != null) continue;
            _dirty.TryRemove(p, out _); work.Add((card, p));
        }
        if (work.Count > 0)
        {
            _liveBusy = true;
            try { foreach (var j in await Task.Run(() => PrepareLive(work))) if (ApplyLive(j) > 0) _indexDirty = true; }
            catch (Exception e) { App.LogError(e); }
            finally { _liveBusy = false; }
        }
        if (IsVisible && Environment.TickCount64 - _lastInput > 2500)
        {
            RefreshViewIfDirty();
            if (_indexDirty && !_indexTimer.IsEnabled && Environment.TickCount64 - _lastIndexBuild > 5000 && _drives.All(d => d.Scanner == null)) RebuildIndex(rerun: false);
        }
    }

    void LiveGone(Node n)
    {
        Scanner.MarkGone(n); _expanded.Remove(n);
        var parent = n.Parent;
        if (Map.Root != null && (Map.Root == n || n.IsAncestorOf(Map.Root))) Map.Root = parent;
        if (_viewRoot != null && (_viewRoot == n || n.IsAncestorOf(_viewRoot)) && parent != null) Dispatcher.UIThread.Post(() => ShowAnalysis(parent, MapView.IsVisible));
    }

    void RefreshViewIfDirty()
    {
        if (!_viewDirty || _viewRoot == null || !MapView.IsVisible) return;
        _viewDirty = false;
        RebuildRows(); Map.Rerender(); UpdateSummary(); UpdateSideLists();
    }

    /// <summary>The disk was changed by one of the care tools.</summary>
    public void NotifyChanged(IEnumerable<string> paths) { foreach (var p in paths) { MarkDirty(p); if (Directory.Exists(p)) _dirty[p] = 0; } }

    // ---------- selection, menu, keys ----------

    static List<Node> Selected(ListBox list)
    {
        var nodes = list.SelectedItems.Cast<object>().Select(o => o is TreeRow r ? (r.Node.IsSmall ? null : r.Node) : (o as HitRow)?.Node)
            .Where(n => n != null && (n.Flags & NodeFlags.Gone) == 0).Distinct().ToList();
        return nodes.Where(n => !nodes.Any(o => o != n && o.IsAncestorOf(n))).ToList();
    }

    void OpenMenu(ListBox list, string source, ContextRequestedEventArgs e)
    {
        var nodes = Selected(list);
        if (nodes.Count > 0) BuildMenu(nodes, source).Open(list);
        e.Handled = true;
    }

    static KeyGesture G(Key k, KeyModifiers m = KeyModifiers.None) => new(k, m);

    ContextMenu BuildMenu(List<Node> nodes, string source)
    {
        var m = new ContextMenu(); var first = nodes[0]; bool one = nodes.Count == 1; var cmd = Ui.CmdKey;
        void Add(string text, string glyph, Action act, KeyGesture g = null) => m.Items.Add(Ui.Menu(text, glyph, act, g));
        if (one)
        {
            Add(Loc.T(first.IsDir ? "main.menu.openfolder" : "main.menu.open"), "\uE8E5", () => { if (source == "search") Remember(first); Files.Open(first.FullPath); }, G(Key.Enter));
            Add(Loc.T("main.menu.showexplorer"), "\uEC50", () => { if (source == "search") Remember(first); Files.Reveal(first.FullPath); }, G(Key.E, cmd));
            if (!first.IsDir) Add(Loc.T("mac.menu.quicklook"), "\uE7B3", () => Files.QuickLook(first.FullPath), G(Key.Space));
        }
        Add(one ? Loc.T("main.menu.copypath") : Loc.F("main.menu.copypaths", nodes.Count), "\uE8C8", () => CopyPaths(nodes), G(Key.C, cmd));
        m.Items.Add(new Separator());
        if (one && source != "tree") Add(Loc.T("main.menu.showmap"), "\uE9F9", () => ShowInMap(first));
        if (one && source == "map" && (first.IsDir ? first : first.Parent) is Node dir) Add(Loc.T("main.menu.focusmap"), "\uE71E", () => FocusMap(dir));
        if (one && first.IsDir) Add(Loc.T("main.menu.searchhere"), "\uE721", () => { SetScope(first, first.Name); ShowSearch(true); });
        if (one) Add(Loc.T("main.menu.rescan"), "\uE72C", () => RefreshNode(first), G(Key.R, cmd));
        m.Items.Add(new Separator());
        Add(Loc.T("main.menu.move"), "\uE8DE", () => MoveNodes(nodes), G(Key.M, cmd | KeyModifiers.Shift));
        Add(Loc.F("main.menu.recycle", Fmt.Size(nodes.Sum(n => n.Size))), "\uE74D", () => DeleteNodes(nodes, false), G(Key.Back, cmd));
        Add(Loc.T("main.menu.deleteperm"), "\uE894", () => DeleteNodes(nodes, true), G(Key.Back, cmd | KeyModifiers.Alt));
        return m;
    }

    async void CopyPaths(List<Node> nodes)
    {
        await Clipboard.SetTextAsync(string.Join(Environment.NewLine, nodes.Select(n => n.FullPath)));
        Status.Text = Loc.F("main.status.pathcopied", nodes[0].FullPath);
    }

    bool CommonKeys(KeyEventArgs e, List<Node> nodes)
    {
        if (nodes.Count == 0) return false;
        bool cmd = Ui.Cmd(e.KeyModifiers), alt = (e.KeyModifiers & KeyModifiers.Alt) != 0, shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        switch (e.Key)
        {
            case Key.Back when cmd: DeleteNodes(nodes, alt); return true;
            case Key.Delete: DeleteNodes(nodes, shift); return true;
            case Key.C when cmd: CopyPaths(nodes); return true;
            case Key.E when cmd: Files.Reveal(nodes[0].FullPath); return true;
            case Key.M when cmd && shift: MoveNodes(nodes); return true;
            case Key.R when cmd: RefreshNode(nodes[0]); return true;
            case Key.Space when !nodes[0].IsDir: Files.QuickLook(nodes[0].FullPath); return true;
        }
        return false;
    }

    void Window_KeyDown(object s, KeyEventArgs e)
    {
        _lastInput = Environment.TickCount64;
        if (OverlayOpen) return;
        bool cmd = Ui.Cmd(e.KeyModifiers);
        if (cmd && e.Key == Key.F) ShowSearch(true);
        else if (cmd && e.Key == Key.D1) ShowHome();
        else if (cmd && e.Key == Key.D2) ShowSearch(true);
        else if (cmd && e.Key == Key.D3) ShowCare(null);
        else if (cmd && e.Key == Key.OemComma) ShowSettings();
        else if (cmd && e.Key == Key.W) Close();
        else if (cmd && e.Key is Key.OemOpenBrackets or Key.Left && !SearchBox.IsFocused) { if (MapView.IsVisible) ShowHome(); else ShowLaunch(); }
        else if (cmd && e.Key == Key.Up && MapView.IsVisible && !SearchBox.IsFocused) MapUp();
        else if (e.Key == Key.F1) ShowHelp();
        else return;
        e.Handled = true;
    }

    // ---------- delete ----------

    bool _deleting;
    readonly List<string> _deleteErrors = new();
    readonly Queue<(Node node, Node parent, string path, long size, bool trash)> _deleteQueue = new();
    int _delDone, _delTotal, _delFailed; long _delFreed; string _delNow;

    async void DeleteNodes(List<Node> nodes, bool permanent)
    {
        nodes = nodes.Where(n => !n.IsRoot && !n.IsSmall && n.Parent != null && (n.Flags & NodeFlags.Gone) == 0).ToList();
        if (nodes.Count == 0) return;
        if (nodes.FirstOrDefault(n => Care.Protected.IsSystemRoot(n.FullPath)) is Node bad) { await Tell(Loc.T("mac.delete.protected.title"), Loc.F("mac.delete.protected.text", bad.FullPath)); return; }
        long total = nodes.Sum(n => n.Size); int files = nodes.Sum(n => n.Files);
        string what = nodes.Count == 1 ? $"\"{nodes[0].Name}\"" : Loc.P("main.n.items", nodes.Count, nodes.Count);
        string detail = string.Join("\n", nodes.Take(14).Select(n => n.FullPath)) + (nodes.Count > 14 ? "\n" + Loc.F("main.delete.more", nodes.Count - 14) : "");
        if (!await Ask(Loc.T(permanent ? "main.menu.deleteperm" : "main.delete.recycle.title"), Loc.P(permanent ? "main.delete.perm.text" : "main.delete.recycle.text", files, what, Fmt.Size(total), Fmt.Count(files)),
            Loc.T(permanent ? "main.delete.perm.ok" : "main.delete.ok"), true, detail)) return;
        foreach (var n in nodes.Where(n => n.Parent != null))
        {
            _deleteQueue.Enqueue((n, n.Parent, n.FullPath, n.Size, !permanent)); _delTotal++;
            RemoveNode(n);   // leaves the list at once; put back if the disk refuses
        }
        AfterTreeChange();
        if (_deleting) return;
        _deleting = true;
        while (_deleteQueue.TryDequeue(out var it))
        {
            _delNow = Path.GetFileName(it.path); UpdateDeleteRow();
            var why = await Task.Run(() => Files.Delete(it.path, it.trash));
            _delDone++;
            if (why == null) _delFreed += it.size;
            else { _delFailed++; _deleteErrors.Add(Loc.F("main.delete.q.failed", Path.GetFileName(it.path), why)); await PutBack(it.path, it.parent); }
        }
        int ok = _delDone - _delFailed;
        Status.Text = _delFailed == 0 ? Loc.P("main.delete.done", ok, ok, Fmt.Size(_delFreed)) : Loc.F("main.delete.partial", ok, _delDone, Fmt.Size(_delFreed));
        _deleting = false; _delDone = _delTotal = _delFailed = 0; _delFreed = 0;
        foreach (var d in _drives) d.RefreshSpace();
        UpdateDeleteRow();
    }

    async Task PutBack(string path, Node parent)
    {
        if ((parent.Flags & NodeFlags.Gone) != 0) return;
        var fresh = await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(path)) return new Scanner().Scan(path, CancellationToken.None, parent);
                var fi = new FileInfo(path);
                return fi.Exists ? new Node { Name = fi.Name, Parent = parent, Size = fi.Length, LastWrite = fi.LastWriteTimeUtc.Ticks, Ext = ExtTable.IdOf(fi.Name) } : null;
            }
            catch { return null; }
        });
        if (fresh == null || parent.Children.Any(c => c.Name == fresh.Name)) return;
        Scanner.ReplaceChild(parent, null, fresh); AfterTreeChange();
    }

    void UpdateDeleteRow()
    {
        DeleteText.IsVisible = _deleting || _deleteErrors.Count > 0;
        if (_deleting) DeleteText.Text = Loc.F("main.delete.q.progress", Math.Min(_delDone + 1, _delTotal), _delTotal, _delNow);
        else if (_deleteErrors.Count > 0) DeleteText.Text = _deleteErrors.Count == 1 ? _deleteErrors[0] : Loc.F("main.delete.q.failed.many", _deleteErrors.Count);
        DeleteText.Foreground = Ui.Res(_deleting ? "TextDim" : "Danger");
        ToolTip.SetTip(DeleteText, _deleteErrors.Count > 0 ? string.Join("\n", _deleteErrors) + "\n" + Loc.T("main.delete.q.dismiss") : null);
    }

    // ---------- move, refresh ----------

    async void MoveNodes(List<Node> nodes)
    {
        nodes = nodes.Where(n => !n.IsRoot && n.Parent != null).ToList();
        if (nodes.Count == 0) return;
        var dest = await ChooseFolder(nodes.Count == 1 ? Loc.F("main.move.title.single", nodes[0].Name) : Loc.F("main.move.title", nodes.Count));
        if (dest == null) return;
        dest = Scanner.NormalizeRoot(dest);
        if (nodes.Any(n => dest.Equals(n.FullPath, StringComparison.OrdinalIgnoreCase) || dest.StartsWith(n.FullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) { await Tell(Loc.T("main.move.self.title"), Loc.T("main.move.self.text")); return; }
        if (nodes.Any(n => n.Parent.FullPath.Equals(dest, StringComparison.OrdinalIgnoreCase))) { await Tell(Loc.T("main.move.same.title"), Loc.T("main.move.same.text")); return; }
        int moved = 0; var errors = new List<string>();
        foreach (var n in nodes)
        {
            var p = n.FullPath;
            Status.Text = Loc.F("mac.move.busy", n.Name);
            var why = await Files.Move(p, dest);
            if (why == null && !Files.Exists(p)) { moved++; RemoveNode(n); } else errors.Add(why ?? p);
        }
        if (FindAnywhere(dest) is Node t) RefreshNode(t, quiet: true);
        AfterTreeChange();
        Status.Text = Loc.P("main.move.done", moved, moved, dest);
        if (errors.Count > 0) await Tell(Loc.T("main.move.self.title"), string.Join("\n", errors));
    }

    Node FindAnywhere(string path) => new[] { _viewRoot?.Root }.Concat(_drives.Where(d => d == DriveOf(path)).Select(d => d.Node)).Concat(_extraRoots.Values)
        .Where(r => r != null).Distinct().Select(r => Scanner.FindPath(r, path)).FirstOrDefault(n => n != null && (n.Flags & NodeFlags.Gone) == 0);

    void RemoveNode(Node n)
    {
        var parent = n.Parent; if (parent == null) return;
        if (Map.Root != null && (Map.Root == n || n.IsAncestorOf(Map.Root))) Map.Root = parent;
        _expanded.Remove(n); Scanner.MarkGone(n); Scanner.RemoveChild(parent, n);
    }

    async void RefreshNode(Node n, bool quiet = false)
    {
        if (n is { IsDir: false }) n = n.Parent;
        if (n == null) return;
        if (n.IsRoot)
        {
            if (_drives.FirstOrDefault(d => d.Node == n) is DriveCard c) await ScanDrive(c); else { _extraRoots.Remove(n.FullPath); OpenPath(n.FullPath); }
            return;
        }
        string path = n.FullPath;
        if (!Directory.Exists(path)) { RemoveNode(n); AfterTreeChange(); return; }
        if (!quiet) Status.Text = Loc.F("main.status.rescanning", path);
        Node fresh;
        try { fresh = await Task.Run(() => new Scanner().Scan(path, CancellationToken.None, n.Parent)); }
        catch (Exception ex) { Status.Text = Loc.F("main.status.refreshfail", ex.Message); return; }
        if ((n.Flags & NodeFlags.Gone) != 0 || n.Parent == null) return;
        bool open = _expanded.Remove(n), wasMap = Map.Root == n;
        Scanner.MarkGone(n); Scanner.ReplaceChild(n.Parent, n, fresh);
        if (open) _expanded.Add(fresh);
        if (_viewRoot == n) { _viewRoot = fresh; _expanded.Add(fresh); }
        if (wasMap) Map.Root = fresh;
        AfterTreeChange();
        if (!quiet) { RevealInTree(fresh); Status.Text = Loc.P("main.status.refreshed", fresh.Files, path, Fmt.Size(fresh.Size), Fmt.Count(fresh.Files)); }
    }

    void AfterTreeChange()
    {
        RebuildRows(); Map.Rerender(); MapInfo.Text = MapCaption(Map.Root); UpdateSummary(); UpdateSideLists();
        foreach (var d in _drives) d.RefreshSpace();
        ScheduleIndex();
    }

    public void ShowInMap(Node n)
    {
        if (_viewRoot == null || !(_viewRoot == n || _viewRoot.IsAncestorOf(n))) ShowAnalysis(n.Root); else ShowPage(MapView, "disk");
        RevealInTree(n); SelectOnMap(n);
    }
}
