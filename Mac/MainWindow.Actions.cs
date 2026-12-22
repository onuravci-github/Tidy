using System.Collections.Concurrent;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Tidy;

/// <summary>Deleting, moving, refreshing, menus and keys, and live watching of the disks.</summary>
public partial class MainWindow
{
    readonly List<FileSystemWatcher> _watchers = new();
    readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);   // on some Mac disks "a" and "A" are two folders
    readonly ConcurrentDictionary<string, byte> _overflow = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> _lastFullScan = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _liveBusy, _indexDirty, _viewDirty;
    long _lastIndexBuild, _lastInput;
    bool _pressed;

    /// <summary>
    /// The user is clicking, scrolling or typing: lists must not change under the pointer. A press counts for at most half a
    /// minute, because macOS doesn't report the release when the window itself was dragged.
    /// </summary>
    bool UserBusy => Environment.TickCount64 - _lastInput < (_pressed ? 30000 : 2500);

    void SetupLive()
    {
        _liveTimer.Tick += (_, _) => LiveTick();
        // on the way down and even if handled: the lists keep clicks and scrolling to themselves
        void Input(bool pressed) { _lastInput = Environment.TickCount64; _pressed = pressed; }
        AddHandler(PointerPressedEvent, (_, _) => Input(true), RoutingStrategies.Tunnel, true);
        AddHandler(PointerReleasedEvent, (_, _) => Input(false), RoutingStrategies.Tunnel, true);
        AddHandler(PointerWheelChangedEvent, (_, _) => _lastInput = Environment.TickCount64, RoutingStrategies.Tunnel, true);
        Deactivated += (_, _) => _pressed = false;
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
            w.Error += (_, e) =>
            {
                // .NET passes on the FSEvents flags. Mount (0x40) and Unmount (0x80): a disk or disk image came or went, nothing was missed.
                // Everything else means changes were lost, so the disk has to be read again
                int flags = e.GetException() is IOException io ? io.HResult : 0;
                bool disks = (flags & 0xC0) != 0;
                if (disks) Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(() => _ = RefreshDisks(), TimeSpan.FromSeconds(1.5)));
                if (!disks || (flags & 0x27) != 0) _overflow[card.Root] = 0;
            };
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
        if (IsVisible && !UserBusy)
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
        if (_viewRoot != null && (_viewRoot == n || n.IsAncestorOf(_viewRoot)) && parent != null) Dispatcher.UIThread.Post(() => ShowAnalysis(parent, MapView.IsVisible, focus: !SearchBox.IsFocused));
    }

    void RefreshViewIfDirty()
    {
        if (!_viewDirty || _viewRoot == null || !MapView.IsVisible) return;
        _viewDirty = false;
        RebuildRows(); Map.Rerender(); MapInfo.Text = MapCaption(Map.Root); UpdateSummary(); UpdateSideLists();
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
        if (one && first.IsDir) Add(Loc.T("main.menu.searchhere"), "\uE721", () => { SetScope(first, DiskName(first) ?? first.Name); ShowSearch(true); });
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
            case Key.E or Key.Enter when cmd: Files.Reveal(nodes[0].FullPath); return true;
            case Key.M when cmd && shift: MoveNodes(nodes); return true;
            case Key.R when cmd: RefreshNode(nodes[0]); return true;
            case Key.Space when !nodes[0].IsDir: Files.QuickLook(nodes[0].FullPath); return true;
        }
        return false;
    }

    void Window_KeyDown(object s, KeyEventArgs e)
    {
        _lastInput = Environment.TickCount64;
        if (RecordingKey) return;   // every key belongs to the new shortcut
        // on a Mac the menus at the top of the screen have these keys: not twice
        if (e.KeyModifiers == Ui.CmdKey && _menuKeys.Contains(e.Key) && MenusShown) return;
        bool cmd = Ui.Cmd(e.KeyModifiers);
        if (e.KeyModifiers == Ui.CmdKey && e.Key is Key.W or Key.M) { if (e.Key == Key.W) Close(); else WindowState = WindowState.Minimized; e.Handled = true; return; }
        if (OverlayOpen) return;
        if (cmd && e.Key == Key.F) ShowSearch(true);
        else if (cmd && e.Key == Key.D1) ShowHome();
        else if (cmd && e.Key == Key.D2) ShowSearch(true);
        else if (cmd && e.Key == Key.D3) ShowCare(null);
        else if (cmd && e.Key == Key.OemComma) ShowSettings();
        else if (cmd && e.Key == Key.O) PickFolder();
        // in a text ⌘← goes to the start of the line
        else if (cmd && (e.Key == Key.OemOpenBrackets || e.Key == Key.Left && FocusManager.GetFocusedElement() is not TextBox)) StepBack();
        else if (cmd && e.Key == Key.Up && MapView.IsVisible && !SearchBox.IsFocused) MapUp();
        else if (e.Key == Key.F1) ShowHelp();
        else return;
        e.Handled = true;
    }

    /// <summary>One step back: from the map to the disks, from the Xcode list to the cleanup, otherwise to the start page.</summary>
    void StepBack()
    {
        if (MapView.IsVisible) ShowHome();
        else if (CareHost.IsVisible && _care?.Current == "Xcode") ShowCare("Cleaner");
        else ShowLaunch();
    }

    // ---------- delete ----------

    bool _deleting, _cloudCheck;
    readonly List<string> _deleteErrors = new();
    readonly Queue<(Node node, Node parent, string path, long size, bool trash)> _deleteQueue = new();
    int _delDone, _delTotal, _delFailed; long _delFreed; string _delNow;

    async void DeleteNodes(List<Node> nodes, bool permanent)
    {
        nodes = nodes.Where(n => !n.IsRoot && !n.IsSmall && n.Parent != null && (n.Flags & NodeFlags.Gone) == 0).ToList();
        if (nodes.Count == 0) return;
        if (nodes.FirstOrDefault(n => Care.Protected.IsSystemRoot(n.FullPath)) is Node bad) { await Tell(Loc.T("mac.delete.protected.title"), Loc.F("mac.delete.protected.text", bad.FullPath)); return; }
        // asks macOS about every item, so not on the UI thread; a second press meanwhile must not open a second question
        if (_cloudCheck) return;
        _cloudCheck = true; bool cloud; var paths = nodes.Select(n => n.FullPath).ToList();
        try { cloud = await Task.Run(() => paths.Any(Care.Protected.IsCloud)); } finally { _cloudCheck = false; }
        long total = nodes.Sum(n => n.Size); int files = nodes.Sum(n => n.Files);
        string what = nodes.Count == 1 ? $"\"{nodes[0].Name}\"" : Loc.P("main.n.items", nodes.Count, nodes.Count);
        string detail = string.Join("\n", nodes.Take(14).Select(n => n.FullPath)) + (nodes.Count > 14 ? "\n" + Loc.F("main.delete.more", nodes.Count - 14) : "");
        if (!await Ask(Loc.T(permanent ? "main.menu.deleteperm" : "main.delete.recycle.title"), Loc.P(permanent ? "main.delete.perm.text" : "main.delete.recycle.text", files, what, Fmt.Size(total), Fmt.Count(files)) + (cloud ? "\n\n" + Loc.T("mac.delete.cloud") : ""),
            Loc.T(permanent ? "main.delete.perm.ok" : "main.delete.ok"), true, detail, noReturn: permanent)) return;
        int at = TreeList.SelectedIndex;
        foreach (var n in nodes.Where(n => n.Parent != null))
        {
            _deleteQueue.Enqueue((n, n.Parent, n.FullPath, n.Size, !permanent)); _delTotal++;
            RemoveNode(n);   // leaves the list at once; put back if the disk refuses
        }
        AfterTreeChange();
        if (at > 0 && TreeList.SelectedItems.Count == 0 && _rows.Count > 0) TreeList.SelectedIndex = Math.Min(at, _rows.Count - 1);   // the keyboard goes on from the same place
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

    CancellationTokenSource _moving;
    readonly TextBlock _moveText = Ui.Text("", 12, "TextDim"); StackPanel _moveRow; Button _moveStop;

    void CancelMove() { _moving?.Cancel(); _moveStop.IsEnabled = false; _moveText.Text = Loc.T("mac.move.stopping"); }

    public bool Moving => _moving != null;
    /// <summary>Stands in for a long move (null: it has ended).</summary>
    public CancellationTokenSource MoveForTest { set => _moving = value; }

    /// <summary>Before quitting: asks, cancels the move and waits until its half copy is gone. False: the user wants the move to go on.</summary>
    public async Task<bool> EndMove()
    {
        if (!Moving) return true;
        BringToFront();
        if (!await Ask(Loc.T("mac.move.running.title"), Loc.T("mac.move.quit.text"), Loc.T("mac.move.quit.ok"), true, cancel: Loc.T("mac.move.quit.keep"))) return false;
        if (Moving) CancelMove();
        while (Moving) await Task.Delay(100);
        return true;
    }

    bool _cleaningMoves;
    /// <summary>Half copies left by a Tidy that was ended by force; what can't be removed is named once.</summary>
    async Task CleanMoves()
    {
        if (_cleaningMoves || MacState.Now.MovesNow().Length == 0) return;
        _cleaningMoves = true;
        try
        {
            var left = await Task.Run(Files.CleanMoves);
            if (left.Count == 0) return;
            await Tell(Loc.T("mac.move.left.title"), string.Join("\n", left.Select(h => Loc.F("mac.move.partial", h))));
            foreach (var h in left) MacState.Now.Move(h, false);
        }
        catch (Exception e) { App.LogError(e); }
        finally { _cleaningMoves = false; }
    }

    async void MoveNodes(List<Node> nodes)
    {
        nodes = nodes.Where(n => !n.IsRoot && !n.IsSmall && n.Parent != null).ToList();
        if (nodes.Count == 0) return;
        if (_moving != null) { await Tell(Loc.T("mac.move.running.title"), Loc.T("mac.move.running.text")); return; }
        // the paths are kept: a rescan that ends meanwhile replaces the nodes
        var items = nodes.Select(n => (node: n, path: n.FullPath, name: n.Name, size: n.Size)).ToList();
        var dest = await ChooseFolder(nodes.Count == 1 ? Loc.F("main.move.title.single", nodes[0].Name) : Loc.F("main.move.title", nodes.Count));
        if (dest == null) return;
        dest = Scanner.NormalizeRoot(dest);
        if (items.Any(n => NameForm.IsUnder(dest, n.path))) { await Tell(Loc.T("main.move.self.title"), Loc.T("main.move.self.text")); return; }
        if (items.Any(n => NameForm.Paths.Equals(Path.GetDirectoryName(n.path), dest))) { await Tell(Loc.T("main.move.same.title"), Loc.T("main.move.same.text")); return; }
        if (_moving != null) return;   // another one was started while the folder was being chosen
        int moved = 0; var errors = new List<string>();
        using var stop = _moving = new CancellationTokenSource();
        _moveStop.IsEnabled = true;
        // on the same disk a move takes no time; the row with the Cancel button is for the ones that copy
        DispatcherTimer.RunOnce(() => { if (_moving == stop) _moveRow.IsVisible = true; }, TimeSpan.FromSeconds(0.4));
        try
        {
            for (int i = 0; i < items.Count && !stop.IsCancellationRequested; i++)
            {
                var (n, p, name, size) = items[i];
                _moveText.Text = items.Count == 1 ? Loc.F("mac.move.busy", name) + "  " + Fmt.Size(size) : Loc.F("mac.move.progress", i + 1, items.Count, name, Fmt.Size(size));
                string why;
                try { why = await Files.Move(p, dest, stop.Token); } catch (OperationCanceledException) { why = null; }
                if (why == null && !Files.Exists(p)) { moved++; if (((n.Flags & NodeFlags.Gone) == 0 ? n : FindAnywhere(p)) is Node now) RemoveNode(now); }
                else if (!stop.IsCancellationRequested || why != null && why != Loc.T("main.delete.err.cancelled")) errors.Add(why ?? p);   // also after a cancel, if something was left behind
            }
        }
        catch (Exception e) { App.LogError(e); errors.Add(e.Message); }
        finally { _moving = null; _moveRow.IsVisible = false; }
        if (FindAnywhere(dest) is Node t) RefreshNode(t, quiet: true);
        AfterTreeChange();
        Status.Text = stop.IsCancellationRequested ? Loc.F("mac.move.stopped", moved, items.Count) : Loc.P("main.move.done", moved, moved, Shown(dest));
        if (errors.Count > 0) await Tell(Loc.T("main.move.self.title"), string.Join("\n", errors));
        App.CheckPendingUpdate();   // a new version that waited for the move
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
        if (!quiet) Status.Text = Loc.F("main.status.rescanning", Shown(path));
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
        if (!quiet) { RevealInTree(fresh); Status.Text = Loc.P("main.status.refreshed", fresh.Files, Shown(path), Fmt.Size(fresh.Size), Fmt.Count(fresh.Files)); }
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
        RevealInTree(n); SelectOnMap(n); FocusList(TreeList);
    }
}
