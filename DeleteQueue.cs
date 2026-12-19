using System.Collections.Concurrent;
using System.Windows.Threading;

namespace Tidy;

/// <summary>
/// Deletes files and folders on a background thread so the window never waits for the disk.
/// Jobs run one after another in the order they were queued; each item reports back on the UI thread.
/// </summary>
public sealed class DeleteQueue
{
    public sealed class Item
    {
        public Node Node;        // the node removed from the tree when the job was queued
        public Node Parent;      // where to put it back if deleting fails
        public string Path;
        public long Size;
    }

    public sealed class Job
    {
        public List<Item> Items = new();
        public bool Recycle;
        public int Done, Failed;
        public long Freed;
        public string Current;   // path being deleted now
    }

    readonly BlockingCollection<Job> _jobs = new();
    readonly Dispatcher _ui;
    readonly Func<IntPtr> _owner;
    volatile Job _current;
    int _queuedItems;

    /// <summary>One item finished (UI thread): ok, or the reason it failed.</summary>
    public event Action<Job, Item, bool, string> ItemFinished;
    /// <summary>A job started or finished (UI thread).</summary>
    public event Action<Job> JobChanged;

    /// <summary>For tests: an artificial delay before each item, to make deletions slow enough to observe.</summary>
    public int TestDelayMs;

    public DeleteQueue(Dispatcher ui, Func<IntPtr> owner)
    {
        _ui = ui; _owner = owner;
        // SHFileOperation uses COM: give it its own STA thread
        var t = new Thread(Loop) { IsBackground = true, Name = "delete-queue" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    public Job Current => _current;
    /// <summary>Items not finished yet, in the running and the waiting jobs.</summary>
    public int Pending => Volatile.Read(ref _queuedItems);
    public bool Busy => Pending > 0;

    public void Enqueue(Job job)
    {
        if (job.Items.Count == 0) return;
        Interlocked.Add(ref _queuedItems, job.Items.Count);
        _jobs.Add(job);
    }

    void Loop()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            _current = job;
            _ui.BeginInvoke(() => JobChanged?.Invoke(job));
            foreach (var item in job.Items)
            {
                job.Current = item.Path;
                if (TestDelayMs > 0) Thread.Sleep(TestDelayMs);
                string error = null;
                try
                {
                    bool aborted = false;
                    int code = FileOps.Exists(item.Path) ? FileOps.DeleteQuiet(item.Path, job.Recycle, _owner(), out aborted) : 0;
                    if (aborted) error = Loc.T("main.delete.err.cancelled");
                    else if (FileOps.Exists(item.Path)) error = Describe(code);
                }
                catch (Exception ex) { error = ex.Message; }
                bool ok = error == null;
                if (ok) job.Freed += item.Size; else job.Failed++;
                job.Done++;
                Interlocked.Decrement(ref _queuedItems);
                _ui.BeginInvoke(() => ItemFinished?.Invoke(job, item, ok, error));
            }
            job.Current = null;
            _current = null;
            _ui.BeginInvoke(() => JobChanged?.Invoke(job));
        }
    }

    /// <summary>Plain-language reason for an SHFileOperation / Win32 error code.</summary>
    static string Describe(int code) => code switch
    {
        5 or 0x78 => Loc.T("main.delete.err.denied"),            // access denied (DE_ACCESSDENIEDSRC)
        32 or 33 => Loc.T("main.delete.err.inuse"),              // sharing / lock violation
        0x4C7 => Loc.T("main.delete.err.cancelled"),             // ERROR_CANCELLED
        0 => Loc.T("main.delete.err.still"),
        _ => Loc.F("main.delete.err.other", $"0x{code:X}"),
    };
}
