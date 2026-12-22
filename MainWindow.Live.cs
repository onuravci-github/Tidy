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
