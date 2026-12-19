using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Tidy;

/// <summary>
/// Deleting from the disk map without freezing the window: confirmed items leave the tree right away (sizes are
/// subtracted from the totals), the files are deleted by <see cref="DeleteQueue"/> in the background, and an item
/// that cannot be deleted (open in another program, no permission) is scanned again and put back, with the reason
/// shown in the status bar.
/// </summary>
public partial class MainWindow
{
    DeleteQueue _deleteQueue;
    readonly List<string> _deleteErrors = new();
    IntPtr _hwnd;

    DeleteQueue Deleter
    {
        get
        {
            if (_deleteQueue != null) return _deleteQueue;
            _hwnd = new WindowInteropHelper(this).Handle;
            _deleteQueue = new DeleteQueue(Dispatcher, () => _hwnd);
            _deleteQueue.ItemFinished += OnDeleteItemFinished;
            _deleteQueue.JobChanged += OnDeleteJobChanged;
            DeleteBox.MouseLeftButtonUp += (s, e) => { if (!_deleteQueue.Busy) { _deleteErrors.Clear(); UpdateDeleteRow(); } };
            return _deleteQueue;
        }
    }

    void DeleteNodes(List<Node> nodes, bool permanent, bool ask = true)
    {
        nodes = nodes.Where(n => !n.IsRoot && n.Parent != null && (n.Flags & NodeFlags.Gone) == 0).ToList();
        // an item inside another selected folder goes with that folder
        nodes = nodes.Where(n => !nodes.Any(o => o != n && o.IsAncestorOf(n))).ToList();
        if (nodes.Count == 0) return;
        long total = nodes.Sum(n => n.Size);
        int files = nodes.Sum(n => n.Files);
        string what = nodes.Count == 1 ? $"\"{nodes[0].Name}\"" : Loc.P("main.n.items", nodes.Count, nodes.Count);
        string msg = Loc.P(permanent ? "main.delete.perm.text" : "main.delete.recycle.text", files, what, Fmt.Size(total), Fmt.Count(files));
        string detail = string.Join(Environment.NewLine, nodes.Take(14).Select(n => n.FullPath)) + (nodes.Count > 14 ? Environment.NewLine + Loc.F("main.delete.more", nodes.Count - 14) : "");
        if (ask && !Dialog.Ask(this, Loc.T(permanent ? "main.menu.deleteperm" : "main.delete.recycle.title"), msg, Loc.T(permanent ? "main.delete.perm.ok" : "main.delete.ok"), true, detail)) return;

        var job = new DeleteQueue.Job { Recycle = !permanent };
        foreach (var n in nodes)
        {
            // a small-files group is not a real path (it stands for many files): never turn it into a delete
            if (n.IsSmall) continue;
            job.Items.Add(new DeleteQueue.Item { Node = n, Parent = n.Parent, Path = n.FullPath, Size = n.Size });
        }
        if (job.Items.Count == 0) return;
        // optimistic: gone from the list and the map now, the disk catches up in the background
        foreach (var it in job.Items) RemoveNode(it.Node);
        AfterTreeChange();
        NoteDeleteQueued(job.Recycle);
        Deleter.Enqueue(job);
        UpdateDeleteRow();
    }

    void OnDeleteItemFinished(DeleteQueue.Job job, DeleteQueue.Item item, bool ok, string error)
    {
        NoteDeleteItem(item, ok, error);
        if (!ok)
        {
            _deleteErrors.Add(Loc.F("main.delete.q.failed", Path.GetFileName(item.Path.TrimEnd('\\')), error));
            RestoreAfterFailedDelete(item);
        }
        else if (FindNodeAnywhere(item.Path) is Node again)
        {
            // the folder was opened or rescanned while this item was being deleted: drop the stale copy too
            RemoveNode(again);
            AfterTreeChange();
        }
        UpdateDeleteRow();
    }

    void OnDeleteJobChanged(DeleteQueue.Job job)
    {
        if (job.Current == null && job.Done == job.Items.Count)
        {
            int removed = job.Done - job.Failed;
            Status.Text = job.Failed == 0
                ? Loc.P("main.delete.done", removed, removed, Fmt.Size(job.Freed))
                : Loc.F("main.delete.partial", removed, job.Items.Count, Fmt.Size(job.Freed));
            foreach (var d in _drives) d.RefreshSpace();
            if (!_deleteQueue.Busy) NoteDeleteIdle();
        }
        UpdateDeleteRow();
    }

    /// <summary>Puts a failed item back by scanning what is left of it (a folder may be partly deleted).</summary>
    async void RestoreAfterFailedDelete(DeleteQueue.Item item)
    {
        var parent = item.Parent;
        if (parent == null || (parent.Flags & NodeFlags.Gone) != 0) return;
        Node fresh = null;
        try
        {
            fresh = await Task.Run(() =>
            {
                if (Directory.Exists(item.Path)) return new Scanner().Scan(item.Path, CancellationToken.None, parent);
                var fi = new FileInfo(item.Path);
                if (!fi.Exists) return null;
                return new Node { Name = fi.Name, Parent = parent, Size = fi.Length, LastWrite = fi.LastWriteTimeUtc.Ticks, Ext = ExtTable.IdOf(fi.Name) };
            });
        }
        catch { }
        if (fresh == null || (parent.Flags & NodeFlags.Gone) != 0) return;
        // a rescan or the live watcher may already have put it back
        if (parent.Children.Any(c => string.Equals(c.Name, fresh.Name, StringComparison.OrdinalIgnoreCase))) return;
        Scanner.ReplaceChild(parent, null, fresh);
        AfterTreeChange();
    }

    /// <summary>Status bar row: what is being deleted, how many are left, and any errors (click to dismiss).</summary>
    void UpdateDeleteRow()
    {
        var q = _deleteQueue;
        var job = q?.Current;
        if (q != null && q.Busy && job != null)
        {
            int total = job.Items.Count, done = job.Done, left = q.Pending;
            var name = job.Current == null ? "" : Path.GetFileName(job.Current.TrimEnd('\\'));
            DeleteText.Text = Loc.F("main.delete.q.progress", Math.Min(done + 1, total), total, name) + (left > total - done ? Loc.F("main.delete.q.queued", left - (total - done)) : "");
            DeleteText.Foreground = (System.Windows.Media.Brush)FindResource("TextDim");
            DeleteFill.Width = 120.0 * done / Math.Max(1, total);
            DeleteBar.Visibility = Visibility.Visible;
            DeleteBox.ToolTip = _deleteErrors.Count > 0 ? string.Join(Environment.NewLine, _deleteErrors) : null;
            DeleteBox.Visibility = Visibility.Visible;
        }
        else if (_deleteErrors.Count > 0)
        {
            DeleteText.Text = _deleteErrors.Count == 1 ? _deleteErrors[0] : Loc.F("main.delete.q.failed.many", _deleteErrors.Count);
            DeleteText.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
            DeleteBar.Visibility = Visibility.Collapsed;
            DeleteBox.ToolTip = string.Join(Environment.NewLine, _deleteErrors) + Environment.NewLine + Loc.T("main.delete.q.dismiss");
            DeleteBox.Visibility = Visibility.Visible;
        }
        else DeleteBox.Visibility = Visibility.Collapsed;
    }
}
