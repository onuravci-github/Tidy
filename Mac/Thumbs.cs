using Avalonia.Media.Imaging;

namespace Tidy;

/// <summary>A picture of a file: what is in it, or (IsIcon) the icon Finder shows for it.</summary>
public sealed record Pic(Bitmap Image, bool IsIcon);

/// <summary>
/// Pictures for the search results, made in the background; the newest request comes first. Picture files are read inside this
/// process; films and documents are drawn by Quick Look, icons by the Finder's icon service. Each has threads of its own, so a
/// service that doesn't answer never holds up the others; for an app its own icon file is the substitute, for the rest the drawn icon.
/// Files that are only in iCloud are never downloaded for this. Used from the UI thread only, so nothing here needs a lock.
/// </summary>
public static class Thumbs
{
    /// <summary>Pixels of the longer side: rows and cards · the preview panel.</summary>
    public const int Small = 128, Big = 640;
    /// <summary>So many are drawn at the same time.</summary>
    public const int AtOnce = 4;
    const int MaxSmall = 400, MaxBig = 12, MaxQueue = 120;   // about 26 MB and 20 MB at most

    sealed class Job { public string Key, Path, Ext; public long Size; public bool Item, Picture; public int Px; public readonly List<Action<Pic>> Done = new(); public readonly List<Action> Nothing = new(); }

    static readonly Worker Files_ = new("files", 4000), Icons_ = new("file icons", 4000);
    static readonly Worker[] Images_ = { new("pictures 1", 8000), new("pictures 2", 8000) }; static int _turn;
    static Worker Reader => Images_[_turn++ & 1] is { Healthy: true } w ? w : Images_[_turn & 1];
    static readonly LinkedList<Job> Queue = new(); static readonly Dictionary<string, Job> Waiting = new();
    static readonly Dictionary<string, Pic> Cache = new(); static readonly Queue<string> SmallKeys = new(), BigKeys = new();
    static readonly HashSet<string> None = new(); static long _noneSince;   // asked in the last ten minutes: there is nothing
    static int _running; static bool _collecting;
#if LOCAL_TESTS
    internal static Func<string, Bitmap> TestIcon;   // pictures of the screens on Windows, where there are no Finder icons
    internal static int Cached => Cache.Count; internal static bool Idle => _running == 0;
    internal static Func<string, Task> TestWait;     // holds every picture up, and tells which one is drawn next
#endif

    static bool Direct(string ext) => ext is "jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp";
    /// <summary>Kinds whose content says something as a picture; the others get the icon of their type.</summary>
    static bool Worth(string ext) => Kinds.OfExt(ext) is Kind.Image or Kind.Video or Kind.Document or Kind.Audio || ext is "stl" or "obj" or "usdz" or "blend";
    public static bool IsApp(string path) => path.EndsWith(".app", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fills in the picture of a result once: at once if it is known, otherwise when macOS has drawn it.</summary>
    public static void Ask(HitRow r)
    {
        if (r == null || r.ThumbAsked) return;
        r.ThumbAsked = true;
        void Set(Pic p)
        {
            if (p == null) r.ThumbAsked = false;   // left out because newer rows were more urgent: ask again when it is shown again
            else if (p.IsIcon) r.AppIcon = p.Image; else r.Thumb = p.Image;
        }
        if (r.App != null) Get(r.App.Path, null, Small, Set); else Get(r.Node, Small, Set);
    }

    /// <summary>The same for a whole list of results, the most important ones first.</summary>
    public static void Ask(IReadOnlyList<HitRow> rows)
    {
        // each request goes to the front of the queue, so the last one asked for is drawn first; nothing starts before all are in it
        _collecting = true;
        try { for (int i = rows.Count - 1; i >= 0; i--) Ask(rows[i]); } finally { _collecting = false; }
        Next();
    }

    /// <summary>An app's or folder's own icon.</summary>
    public static void Icon(string path, Action<Pic> done) => Get(path, null, Small, done);

    /// <summary>The same with an answer in every case. No icon and dropped: newer requests pushed this one out of the queue, it can be asked for again.</summary>
    public static Task<(Pic icon, bool dropped)> IconOf(string path)
    {
        var t = new TaskCompletionSource<(Pic, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);   // not in the middle of the queue's own work
        if (!Get(path, null, Small, p => t.TrySetResult((p, p == null)), () => t.TrySetResult(default))) t.TrySetResult(default);
        return t.Task;
    }

    /// <summary>The large picture for the preview panel; null if there is nothing to show.</summary>
    public static Task<Pic> Large(Node n)
    {
        // only the file that is selected now counts
        foreach (var j in Queue.Where(j => j.Px > Small).ToList()) Drop(j);
        var t = new TaskCompletionSource<Pic>(); if (!Get(n, Big, t.SetResult)) t.TrySetResult(null); return t.Task;
    }

    static bool Get(Node n, int px, Action<Pic> done)
    {
        if (n == null || n.IsSmall || n.IsDir && !IsApp(n.Name)) return false;   // folders keep the drawn icon
        return Get(n.FullPath, n, px, done);
    }

    /// <summary>False if there is no picture. <paramref name="done"/> can come at once, with null when the request was dropped; <paramref name="nothing"/> when none was found.</summary>
    static bool Get(string path, Node file, int px, Action<Pic> done, Action nothing = null)
    {
        var ext = file is { IsDir: false } ? (ExtTable.Name(file.Ext) ?? "").ToLowerInvariant() : null;
        bool picture = ext != null && file.Size > 0 && Worth(ext);
        if (ext == "") return false;
        // a changed file is another picture; files without one share the icon of their type
        var key = px + (picture ? "|p|" + file.LastWrite + "|" + path : ext != null ? "|t|" + ext : "|i|" + path);
        if (Cache.TryGetValue(key, out var hit)) { done(hit); return true; }
        if (Environment.TickCount64 - _noneSince > 600_000) { None.Clear(); _noneSince = Environment.TickCount64; }
        if (None.Contains(key)) return false;
        if (Waiting.TryGetValue(key, out var same)) { same.Done.Add(done); if (nothing != null) same.Nothing.Add(nothing); if (Queue.Remove(same)) Queue.AddFirst(same); return true; }   // still wanted: urgent again
        var job = new Job { Key = key, Path = path, Ext = ext, Size = file?.Size ?? 0, Item = ext == null, Picture = picture, Px = px }; job.Done.Add(done); if (nothing != null) job.Nothing.Add(nothing);
        Waiting[key] = job; Queue.AddFirst(job);
        while (Queue.Count > MaxQueue) Drop(Queue.Last.Value);
        Next();
        return true;
    }

    static void Drop(Job j) { Queue.Remove(j); Waiting.Remove(j.Key); foreach (var d in j.Done) d(null); }

    static void Next() { while (!_collecting && _running < AtOnce && Queue.First?.Value is { } j) { Queue.RemoveFirst(); _running++; Run(j); } }

    static async void Run(Job j)
    {
        Pic p = null;
        try { p = await Load(j); } catch (Exception e) { App.LogError(e); }
        _running--; Waiting.Remove(j.Key);
        if (p == null) { if (Icons_.Healthy && Images_.All(w => w.Healthy) && MacNative.QuickLookAnswers) None.Add(j.Key); }
        else
        {
            Cache[j.Key] = p; var keys = j.Px > Small ? BigKeys : SmallKeys; keys.Enqueue(j.Key);
            if (keys.Count > (j.Px > Small ? MaxBig : MaxSmall)) Cache.Remove(keys.Dequeue());
            foreach (var d in j.Done) try { d(p); } catch (Exception e) { App.LogError(e); }
        }
        if (p == null && j.Px > Small) foreach (var d in j.Done) d(null);   // the preview panel waits for an answer
        if (p == null) foreach (var n in j.Nothing) n();
        Next();
    }

    static async Task<Pic> Load(Job j)
    {
#if LOCAL_TESTS
        if (TestWait != null) { await TestWait(j.Path); return TestIcon?.Invoke(j.Path) is { } own ? new Pic(own, true) : null; }   // macOS isn't asked
        if (TestIcon != null && !OperatingSystem.IsMacOS() && !(j.Picture && Direct(j.Ext))) return TestIcon(j.Item ? j.Path : j.Ext) is { } t ? new Pic(t, true) : null;
#endif
        // no answer (a server that is gone): treated like a file that isn't here
        if (j.Picture && !await Files_.Ask(() => MacNative.IsCloudOnly(j.Path), true, 4000))
        {
            Bitmap b = null; bool image = Kinds.OfExt(j.Ext) == Kind.Image;
            if (image && j.Size <= 300 << 20) b = await Reader.Ask(() => MacNative.DecodeImage(j.Path, j.Px), null, 8000);
            if (b == null && Direct(j.Ext) && j.Size <= 40 << 20)
                b = await Reader.Ask(() => { try { using var f = File.OpenRead(j.Path); return Bitmap.DecodeToWidth(f, j.Px); } catch { return null; } }, null, 8000);
            if (b == null && !Direct(j.Ext)) b = await MacNative.QuickLookPicture(j.Path, j.Px);
            if (b != null) return new Pic(b, false);
        }
        return await FinderIcon(j) is { } icon ? new Pic(icon, true) : null;
    }

    /// <summary>The icon Finder shows. When its service has just failed to answer, an app's own file comes first.</summary>
    static async Task<Bitmap> FinderIcon(Job j)
    {
        int px = Math.Min(j.Px, 256); bool app = j.Item && IsApp(j.Path);
        Task<Bitmap> Own() => Files_.Ask(() => AppIconFile.Read(j.Path, px), null, 4000);
        if (app && !Icons_.Healthy && await Own() is { } own) return own;
        var icon = await Icons_.Ask(() => MacNative.FinderIcon(j.Item ? j.Path : null, j.Ext, px), null, 4000);
        if (icon == null && app) icon = await Own();
        // Quick Look takes its icons from the same service: only asked while that one answers
        if (icon == null && j.Item && Icons_.Healthy) icon = await MacNative.QuickLookPicture(j.Path, px, icon: true);
        return icon;
    }

    /// <summary>Gives the memory back when no window shows pictures any more.</summary>
    public static void Clear() { Cache.Clear(); SmallKeys.Clear(); BigKeys.Clear(); None.Clear(); }
}
