using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;

namespace Tidy;

[Flags]
public enum NodeFlags : byte
{
    None = 0, Dir = 1, Denied = 2, Reparse = 4, Root = 8, Gone = 16,
    Noise = 32,   // folder: lies under system/cache/developer noise (node_modules, AppData, .git…)
    Small = 64,   // aggregate record of a folder's small files (not kept one by one, to save memory)
}

/// <summary>
/// A single file or folder in the scanned tree. Kept small in memory: a file node is 48 bytes
/// (folder fields live in <see cref="DirNode"/>), and the modification time is 4 bytes at one-second resolution.
/// </summary>
public class Node
{
    public static readonly Node[] Empty = Array.Empty<Node>();

    public string Name;
    public Node Parent;
    public long Size;         // for a folder: total of the subtree
    uint _lw;                 // seconds since 1970 (UTC); 0 = unknown
    public ushort Ext;        // file extension id (ExtTable)
    public NodeFlags Flags;

    /// <summary>Null for a file; for a folder an array (possibly empty) sorted by size, largest first.</summary>
    public virtual Node[] Children { get => null; set { if (value != null) throw new InvalidOperationException("a file node cannot have children"); } }
    /// <summary>Number of files in the subtree (1 for a file).</summary>
    public virtual int Files { get => 1; set { } }
    /// <summary>Number of folders in the subtree (excluding itself).</summary>
    public virtual int Dirs { get => 0; set { } }

    const long Epoch = 621355968000000000L;   // 1970-01-01 UTC, ticks
    /// <summary>UTC ticks; for a folder, the newest in the subtree. Stored rounded to whole seconds.</summary>
    public long LastWrite
    {
        get => _lw == 0 ? 0 : Epoch + _lw * TimeSpan.TicksPerSecond;
        set => _lw = value <= Epoch ? 0u : (uint)Math.Min(uint.MaxValue, (value - Epoch) / TimeSpan.TicksPerSecond);
    }

    /// <summary>Rounds a time to the resolution stored in a node (so comparisons stay consistent).</summary>
    public static long RoundTime(long utcTicks) =>
        utcTicks <= Epoch ? 0 : Epoch + Math.Min(uint.MaxValue, (utcTicks - Epoch) / TimeSpan.TicksPerSecond) * TimeSpan.TicksPerSecond;

    public bool IsDir => (Flags & NodeFlags.Dir) != 0;
    public bool IsRoot => (Flags & NodeFlags.Root) != 0;
    /// <summary>Not a real file: the total of a folder's small files.</summary>
    public bool IsSmall => (Flags & NodeFlags.Small) != 0;
    /// <summary>Name to display (a description for a small-files total).</summary>
    public string DisplayName => IsSmall ? Loc.F("node.small", Fmt.Count(Files), Scanner.SmallLimit / 1024) : Name;

    public string FullPath
    {
        get
        {
            if (Parent == null) return Name;
            int depth = 0; for (var n = this; n.Parent != null; n = n.Parent) depth++;
            var parts = new string[depth + 1]; int i = depth;
            for (var n = this; n != null; n = n.Parent) parts[i--] = n.Name;
            var root = parts[0];
            char sep = Path.DirectorySeparatorChar;   // '\\' on Windows, '/' on macOS
            var rest = string.Join(sep, parts, 1, depth);
            return root.EndsWith(sep) ? root + rest : root + sep + rest;
        }
    }

    /// <summary>Path for the status bar and tooltips (for a small-files total: folder + description).</summary>
    public string PathText => IsSmall ? (Parent?.FullPath ?? "") + "  ·  " + DisplayName : FullPath;

    public Node Root { get { var n = this; while (n.Parent != null) n = n.Parent; return n; } }

    public bool IsAncestorOf(Node other)
    {
        for (var n = other?.Parent; n != null; n = n.Parent) if (n == this) return true;
        return false;
    }

    public DateTime LastWriteLocal => LastWrite <= 0 ? DateTime.MinValue : new DateTime(LastWrite, DateTimeKind.Utc).ToLocalTime();

    public override string ToString() => Name;
}

/// <summary>Folder node (64 bytes).</summary>
public sealed class DirNode : Node
{
    Node[] _children;
    int _files, _dirs;
    public override Node[] Children { get => _children; set => _children = value; }
    public override int Files { get => _files; set => _files = value; }
    public override int Dirs { get => _dirs; set => _dirs = value; }
}

/// <summary>Aggregate record of a folder's small files (56 bytes).</summary>
public sealed class SmallNode : Node
{
    int _files;
    public override int Files { get => _files; set => _files = value; }
}

/// <summary>A single item directly inside a folder (live watching).</summary>
/// <param name="Length">The file's own length when it differs from the space it takes (cloud-only files take none); 0 = same as Size.</param>
public readonly record struct DirEntry(string Name, bool Dir, bool Reparse, long Size, long LastWrite, long Length = 0)
{
    /// <summary>What decides whether a file is "small": a film that is only in the cloud is not, although it takes no space here.</summary>
    public long OwnLength => Math.Max(Size, Length);
}

/// <summary>
/// The same name or path can be written with "ö" as one character or as "o" + a mark. macOS treats both as the same file and
/// reports either one, so on a Mac paths from different places are compared without that difference. Only for comparing:
/// what is opened or deleted always keeps the spelling read from the disk.
/// </summary>
public static class NameForm
{
    /// <summary>The spelling with one character per letter (the same string when there is nothing to change).</summary>
    public static string Nfc(string s)
    {
        if (s == null || !s.AsSpan().ContainsAnyInRange('\u0300', '\uFFFF')) return s;
        try { return s.Normalize(); } catch (ArgumentException) { return s; }   // not valid Unicode
    }

    public static readonly IEqualityComparer<string> Exact = new Comparer(StringComparer.Ordinal), IgnoreCase = new Comparer(StringComparer.OrdinalIgnoreCase);
    /// <summary>For full paths, upper/lower case ignored. NTFS keeps the two spellings apart, macOS doesn't.</summary>
#if MAC
    public static readonly IEqualityComparer<string> Paths = IgnoreCase;
#else
    public static readonly IEqualityComparer<string> Paths = StringComparer.OrdinalIgnoreCase;
#endif

    /// <summary>Is the path this folder or something inside it? Upper/lower case and the spelling of accents don't matter.</summary>
    public static bool IsUnder(string path, string folder)
    {
        path = Nfc(path); folder = Nfc(folder); char sep = Path.DirectorySeparatorChar;
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || folder.EndsWith(sep) || path[folder.Length] == sep);
    }

    sealed class Comparer(StringComparer by) : IEqualityComparer<string>
    {
        public bool Equals(string a, string b) => by.Equals(a, b) || by.Equals(Nfc(a), Nfc(b));
        public int GetHashCode(string s) => by.GetHashCode(Nfc(s));
    }
}

/// <summary>Extension → short id table. 0 = no extension.</summary>
public static class ExtTable
{
    static readonly ConcurrentDictionary<string, ushort> _ids = new(StringComparer.Ordinal);
    static readonly List<string> _names = new() { "" };
    static readonly object _lock = new();

    public static int Count { get { lock (_lock) return _names.Count; } }
    public static string Name(ushort id) { lock (_lock) return id < _names.Count ? _names[id] : ""; }

    static readonly ConcurrentDictionary<string, ushort>.AlternateLookup<ReadOnlySpan<char>> _spanIds = _ids.GetAlternateLookup<ReadOnlySpan<char>>();

    public static ushort IdOf(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot == fileName.Length - 1 || fileName.Length - dot > 12) return 0;
        var span = fileName.AsSpan(dot + 1);
        Span<char> low = stackalloc char[span.Length];
        for (int i = 0; i < span.Length; i++) { char c = span[i]; if (c == ' ') return 0; low[i] = char.ToLowerInvariant(c); }
        // most extensions are already in the table: look them up without allocating a new string
        if (_spanIds.TryGetValue(low, out var id)) return id;
        string ext = Fold.Compose(low.ToString());
        lock (_lock)
        {
            if (_ids.TryGetValue(ext, out id)) return id;
            if (_names.Count >= 60000) return 0;
            id = (ushort)_names.Count; _names.Add(ext); _ids[ext] = id;
            return id;
        }
    }

    public static ushort Find(string ext) => _ids.TryGetValue(Fold.Compose(ext.TrimStart('.').ToLowerInvariant()), out var id) ? id : (ushort)0xFFFF;
}

/// <summary>Multi-threaded folder scanner.</summary>
public sealed class Scanner
{
    /// <summary>
    /// Files below this size are not kept one by one; they are summed into a single "small files" record per folder
    /// (sizes stay correct, memory drops ~4x). 0 = off. Shortcuts, documents and code are exceptions.
    /// </summary>
    public static int SmallLimit = 10 * 1024;

    /// <summary>Noise folders: system, cache and developer-tool folders (ranked lower in search).</summary>
    public static readonly HashSet<string> NoiseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "$recycle.bin", "system volume information", "$winreagent", "config.msi", "winsxs", "node_modules", ".git", "__pycache__",
#if MAC
        "system", "library", "private", "usr", "bin", "sbin", "opt", "cores", "deriveddata",
#endif
        "$windows.~bt", "$windows.~ws", "msocache", "package cache", "installer", "temp", "cache", "caches", "obj", ".vs", "servicing", "driverstore", "appdata", "packagecache", "shadercache",
    };

    public static bool IsNoiseName(string name) =>
        NoiseNames.Contains(name) || name.StartsWith('$') || (name.Length > 1 && name[0] == '.');

    // small files kept one by one everywhere (even in noise folders): shortcuts and programs (many small ones live in AppData)
    static readonly HashSet<string> AlwaysKeep = new(StringComparer.OrdinalIgnoreCase) { "lnk", "url", "appref-ms", "website", "exe", "msi" };
    // small files kept one by one outside noise folders: the documents and code people search for
    static readonly HashSet<string> KeepOutsideNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "rtf", "doc", "docx", "xls", "xlsx", "xlsm", "csv", "ppt", "pptx", "odt", "ods", "odp", "pdf", "pages", "numbers", "key",
        "cs", "py", "js", "ts", "tsx", "jsx", "html", "htm", "css", "xaml", "ps1", "bat", "cmd", "pyw", "sh", "lua", "cpp", "c", "h", "hpp", "java", "kt", "swift", "go", "rs", "php", "sql", "shader", "hlsl", "glsl",
        "exe", "msi", "reg", "ini", "torrent", "kdbx", "key", "pem", "ovpn",
    };

    /// <summary>Should a small file still be kept on its own (so it stays searchable)?</summary>
    public static bool KeepSmall(ReadOnlySpan<char> name, bool noise)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1 || name.Length - dot > 10) return false;
        var ext = name[(dot + 1)..].ToString();
        return AlwaysKeep.Contains(ext) || (!noise && KeepOutsideNoise.Contains(ext));
    }

    /// <summary>Derives a folder's noise flag from its parent and its own name.</summary>
    public static void InheritNoise(Node dir)
    {
        if ((dir.Parent != null && (dir.Parent.Flags & NodeFlags.Noise) != 0) || (dir.Parent != null && IsNoiseName(dir.Name)))
            dir.Flags |= NodeFlags.Noise;
    }

    /// <summary>Creates a small-files total record.</summary>
    public static Node MakeSmall(Node dir, long bytes, int count, long lastWrite) =>
        new SmallNode { Name = "", Parent = dir, Flags = NodeFlags.Small, Size = bytes, Files = count, LastWrite = lastWrite };

    /// <summary>
    /// Keeps identical names ("README.md", "icon.png"…) as a single copy. A fixed-size, lock-free cache: another name
    /// landing in the same slot evicts the previous one (a miss only means a little duplication). Memory is bounded
    /// (1 MB) and no new string is allocated for a repeated name. Released with <see cref="ReleaseNamePool"/> once scans finish.
    /// </summary>
    public static bool InternNames = Environment.GetEnvironmentVariable("TIDY_INTERN") != "0";
    const int NameSlots = 1 << 17;
    static string[] NamePool;
    static readonly object NamePoolLock = new();

    static string NameOf(ReadOnlySpan<char> name)
    {
        var pool = NamePool;
        if (pool == null || !InternNames) return name.ToString();
        int slot = string.GetHashCode(name) & (NameSlots - 1);
        var hit = Volatile.Read(ref pool[slot]);
        if (hit != null && name.SequenceEqual(hit)) return hit;
        var s = name.ToString();
        Volatile.Write(ref pool[slot], s);
        return s;
    }

    static void EnsureNamePool() { lock (NamePoolLock) NamePool ??= new string[NameSlots]; }

    /// <summary>Releases the name table (the names stay shared in the nodes).</summary>
    public static void ReleaseNamePool() { lock (NamePoolLock) NamePool = null; }

    /// <summary>
    /// Folders that are listed but not entered (full path). Null on Windows; on macOS other volumes and the system's
    /// second view of the same disk (/System/Volumes) are left out, otherwise everything would be counted twice.
    /// </summary>
    public static Func<string, bool> SkipDir;

    /// <summary>
    /// The space a file really takes (path, its length → bytes). Null on Windows; on macOS virtual disks and cloud-only files
    /// claim far more than they use. Asked only for files of 1 MB and up.
    /// </summary>
    public static Func<string, long, long> DiskSize;

    static long LengthOf(ref FileSystemEntry e)
    {
        long len = e.Length;
        return DiskSize != null && len >= 1 << 20 ? DiskSize(e.ToFullPath(), len) : len;
    }

    public long Bytes, FileCount, DirCount, Denied;
    public volatile string Current = "";

    static readonly EnumerationOptions Opts = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        BufferSize = 64 * 1024,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Win32,
    };

    public static string NormalizeRoot(string path)
    {
        path = Path.GetFullPath(path);
        if (path.Length > (OperatingSystem.IsWindows() ? 3 : 1)) path = path.TrimEnd(Path.DirectorySeparatorChar);
        return path;
    }

    /// <summary>Scans the given path; when done, returns the root node with its totals computed.</summary>
    public Node Scan(string path, CancellationToken ct, Node parent = null)
    {
        EnsureNamePool();
        var root = new DirNode { Name = NormalizeRoot(path), Flags = NodeFlags.Dir, Parent = parent };
        if (parent == null) root.Flags |= NodeFlags.Root;
        else { root.Name = Path.GetFileName(root.Name); InheritNoise(root); }
        string fullRoot = NormalizeRoot(path);
        try { root.LastWrite = Directory.GetLastWriteTimeUtc(fullRoot).Ticks; } catch { }

        var work = new ConcurrentStack<(Node node, string path)>();
        work.Push((root, fullRoot));
        int pending = 1;
        int threads = Math.Clamp(Environment.ProcessorCount, 4, 24);
        using var sem = new SemaphoreSlim(1);
        bool done = false;

        void Worker()
        {
            while (true)
            {
                try { sem.Wait(ct); } catch (OperationCanceledException) { return; }
                if (Volatile.Read(ref done)) { sem.Release(); return; }
                if (!work.TryPop(out var item)) continue;
                var subs = ScanDir(item.node, item.path);
                if (subs != null && subs.Count > 0 && !ct.IsCancellationRequested)
                {
                    Interlocked.Add(ref pending, subs.Count);
                    work.PushRange(subs.ToArray());
                    sem.Release(subs.Count);
                }
                if (Interlocked.Decrement(ref pending) == 0)
                {
                    Volatile.Write(ref done, true);
                    sem.Release(threads);
                    return;
                }
            }
        }

        var ts = new Thread[threads];
        for (int i = 0; i < threads; i++) { ts[i] = new Thread(Worker, 256 * 1024) { IsBackground = true, Name = "scan" + i }; ts[i].Start(); }
        foreach (var t in ts) t.Join();
        ct.ThrowIfCancellationRequested();

        Finalize(root);
        return root;
    }

    /// <summary>Scans a small subtree on a single thread (for new folders during live watching).</summary>
    public Node ScanSerial(string path, Node parent)
    {
        var root = new DirNode { Name = Path.GetFileName(path), Flags = NodeFlags.Dir, Parent = parent, Children = Node.Empty };
        InheritNoise(root);
        try { root.LastWrite = Directory.GetLastWriteTimeUtc(path).Ticks; } catch { }
        var st = new Stack<(Node, string)>();
        st.Push((root, path));
        while (st.Count > 0)
        {
            var (n, p) = st.Pop();
            var subs = ScanDir(n, p);
            if (subs != null) foreach (var s in subs) st.Push(s);
        }
        Finalize(root);
        return root;
    }

    /// <summary>Lists only a folder's direct contents. Null if it is inaccessible or missing.</summary>
    public static List<DirEntry> ListDir(string path)
    {
        try
        {
            var en = new FileSystemEnumerable<DirEntry>(path, (ref FileSystemEntry e) =>
            {
                long lw = 0; try { lw = Node.RoundTime(e.LastWriteTimeUtc.UtcTicks); } catch { }
                bool dir = e.IsDirectory;
                return new DirEntry(e.FileName.ToString(), dir, dir && (e.Attributes & FileAttributes.ReparsePoint) != 0, dir ? 0 : LengthOf(ref e), lw, dir ? 0 : e.Length);
            }, Opts);
            return en.ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return null; }
    }

    List<(Node, string)> ScanDir(Node dir, string path)
    {
        Current = path;
        var list = new List<Node>(32);
        List<(Node, string)> subs = null;
        bool noise = (dir.Flags & NodeFlags.Noise) != 0;
        int limit = SmallLimit;
        long smallBytes = 0, smallLw = 0; int smallCount = 0;
        try
        {
            var en = new FileSystemEnumerable<Node>(path, (ref FileSystemEntry e) =>
            {
                long len = e.IsDirectory ? 0 : LengthOf(ref e);
                if (!e.IsDirectory && limit > 0 && e.Length < limit && !KeepSmall(e.FileName, noise))
                {
                    // small file: don't create a node, add it to the folder's total
                    smallBytes += len; smallCount++;
                    try { long lw = e.LastWriteTimeUtc.UtcTicks; if (lw > smallLw && lw < FutureLimit) smallLw = lw; } catch { }
                    return null;
                }
                var nm = NameOf(e.FileName);
                Node n = e.IsDirectory ? new DirNode { Name = nm, Parent = dir } : new Node { Name = nm, Parent = dir };
                try { n.LastWrite = e.LastWriteTimeUtc.UtcTicks; } catch { }
                if (e.IsDirectory)
                {
                    n.Flags = NodeFlags.Dir;
                    n.Children = Node.Empty;
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0) n.Flags |= NodeFlags.Reparse;
                    if (noise || IsNoiseName(n.Name)) n.Flags |= NodeFlags.Noise;
                }
                else
                {
                    n.Size = len;
                }
                return n;
            }, Opts);
            foreach (var n in en)
            {
                if (n == null) continue;
                list.Add(n);
                if (n.IsDir)
                {
                    Interlocked.Increment(ref DirCount);
                    if ((n.Flags & NodeFlags.Reparse) == 0)
                    {
                        var full = Path.Join(path, n.Name);
                        if (SkipDir != null && SkipDir(full)) n.Flags |= NodeFlags.Reparse;
                        else (subs ??= new()).Add((n, full));
                    }
                }
                else
                {
                    Interlocked.Increment(ref FileCount);
                    Interlocked.Add(ref Bytes, n.Size);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            dir.Flags |= NodeFlags.Denied;
            Interlocked.Increment(ref Denied);
        }
        if (smallCount > 0)
        {
            list.Add(MakeSmall(dir, smallBytes, smallCount, smallLw));
            Interlocked.Add(ref FileCount, smallCount);
            Interlocked.Add(ref Bytes, smallBytes);
        }
        dir.Children = list.Count == 0 ? Node.Empty : list.ToArray();
        return subs;
    }

    // ---------- totals ----------

    public static readonly Comparison<Node> BySizeDesc = (a, b) =>
    {
        int c = b.Size.CompareTo(a.Size);
        return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    };

    /// <summary>Computes the subtree's size/count totals, sorts the children by size and assigns extensions.</summary>
    public static void Finalize(Node root)
    {
        var ch = root.Children;
        if (ch == null) return;
        var dirs = ch.Where(c => c.IsDir && c.Children != null && c.Children.Length > 0).ToArray();
        if (dirs.Length > 1)
            Parallel.ForEach(dirs, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, d => FinalizeDeep(d, 1));
        else foreach (var d in dirs) FinalizeDeep(d, 1);
        Sum(root);
    }

    static void FinalizeDeep(Node d, int depth)
    {
        var ch = d.Children;
        if (depth < 3)
        {
            var big = ch.Where(c => c.IsDir && c.Children != null && c.Children.Length > 0).ToArray();
            if (big.Length > 3) { Parallel.ForEach(big, x => FinalizeDeep(x, depth + 1)); Sum(d); return; }
        }
        foreach (var c in ch)
        {
            if (c.IsDir) { if (c.Children != null && c.Children.Length > 0) FinalizeDeep(c, depth + 1); else { c.Size = 0; c.Files = 0; c.Dirs = 0; } }
        }
        Sum(d);
    }

    /// <summary>Dates later than this are treated as bogus and don't count toward a folder's date.</summary>
    public static readonly long FutureLimit = DateTime.UtcNow.AddDays(2).Ticks;

    /// <summary>Builds this node's totals from its children's ready totals (and sorts the children).</summary>
    public static void Sum(Node d)
    {
        long size = 0, lw = d.LastWrite; int files = 0, dirs = 0;
        foreach (var c in d.Children)
        {
            if (!c.IsDir) c.Ext = ExtTable.IdOf(c.Name);
            size += c.Size; files += c.Files; dirs += c.Dirs + (c.IsDir ? 1 : 0);
            if (c.LastWrite > lw && c.LastWrite < FutureLimit) lw = c.LastWrite;
        }
        d.Size = size; d.Files = files; d.Dirs = dirs; d.LastWrite = lw;
        if (d.Children.Length > 1) Array.Sort(d.Children, BySizeDesc);
    }

    /// <summary>Updates the ancestors' totals after a node's size changes.</summary>
    public static void PropagateUp(Node from)
    {
        for (var p = from; p != null; p = p.Parent)
        {
            long size = 0, lw = 0; int files = 0, dirs = 0;
            foreach (var c in p.Children) { size += c.Size; files += c.Files; dirs += c.Dirs + (c.IsDir ? 1 : 0); if (c.LastWrite > lw && c.LastWrite < FutureLimit) lw = c.LastWrite; }
            p.Size = size; p.Files = files; p.Dirs = dirs; if (lw > p.LastWrite) p.LastWrite = lw;
            if (p.Children.Length > 1) Array.Sort(p.Children, BySizeDesc);
        }
    }

    /// <summary>Marks a deleted/refreshed subtree so that search drops it.</summary>
    public static void MarkGone(Node n)
    {
        foreach (var x in Walk(n)) x.Flags |= NodeFlags.Gone;
    }

    public static void RemoveChild(Node parent, Node child)
    {
        parent.Children = parent.Children.Where(c => c != child).ToArray();
        child.Parent = null;
        PropagateUp(parent);
    }

    public static void ReplaceChild(Node parent, Node oldChild, Node newChild)
    {
        var arr = parent.Children.ToArray();
        int i = Array.IndexOf(arr, oldChild);
        if (i < 0) arr = arr.Append(newChild).ToArray(); else arr[i] = newChild;
        newChild.Parent = parent;
        parent.Children = arr;
        PropagateUp(parent);
    }

    /// <summary>Walks every node in the subtree (including itself).</summary>
    public static IEnumerable<Node> Walk(Node root)
    {
        var st = new Stack<Node>(); st.Push(root);
        while (st.Count > 0)
        {
            var n = st.Pop(); yield return n;
            if (n.Children != null) for (int i = n.Children.Length - 1; i >= 0; i--) st.Push(n.Children[i]);
        }
    }

    /// <summary>Finds a node by full path (under this root).</summary>
    public static Node FindPath(Node root, string path)
    {
        string rp = root.FullPath;
        if (!path.StartsWith(rp, StringComparison.OrdinalIgnoreCase))
        {
#if MAC
            path = NameForm.Nfc(path); rp = NameForm.Nfc(rp);   // the same folder with its accents written differently
            if (!path.StartsWith(rp, StringComparison.OrdinalIgnoreCase))
#endif
            return null;
        }
        var rest = path.Substring(rp.Length).Trim(Path.DirectorySeparatorChar);
        if (rest.Length == 0) return root;
        var n = root;
        foreach (var part in rest.Split(Path.DirectorySeparatorChar))
        {
            if (n.Children == null) return null;
            Node next = null;
#if MAC
            // some Mac disks keep "Report" and "report" apart: the exact name wins, then the same name with its accents written
            // differently, and upper/lower case is only ignored if there is none
            foreach (var c in n.Children) if (string.Equals(c.Name, part, StringComparison.Ordinal)) { next = c; break; }
            if (next == null)
                foreach (var c in n.Children)
                {
                    if (NameForm.Exact.Equals(c.Name, part)) { next = c; break; }
                    if (next == null && NameForm.IgnoreCase.Equals(c.Name, part)) next = c;
                }
#else
            foreach (var c in n.Children) if (string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase)) { next = c; break; }
#endif
            if (next == null) return null;
            n = next;
        }
        return n;
    }
}

public static class Fmt
{
    /// <summary>Culture of the selected UI language (number and date formats, upper/lower case).</summary>
    public static CultureInfo Culture => Loc.Culture;

    public static string Size(long b)
    {
        if (b < 0) b = 0;
        if (b < 1024) return b + " B";
        double v = b; string[] u = { "KB", "MB", "GB", "TB", "PB" }; int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
        return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", Culture) + " " + u[i];
    }

    public static string Count(long n) => n.ToString("#,0", Culture);

    public static string Date(long utcTicks)
    {
        if (utcTicks <= 0) return "";
        var d = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
        return d.ToString(Loc.T("fmt.datetime"), Culture);
    }

    /// <summary>Short date (day month year) in the selected language's format.</summary>
    public static string Day(DateTime d) => d.ToString(Loc.T("fmt.date"), Culture);

    public static string Ago(long utcTicks)
    {
        if (utcTicks <= 0) return "";
        var d = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
        var span = DateTime.Now - d;
        if (span.TotalMinutes < 1) return Loc.T("fmt.ago.now");
        if (span.TotalHours < 1) return Loc.F("fmt.ago.min", (int)span.TotalMinutes);
        if (d.Date == DateTime.Today) return Loc.F("fmt.ago.today", d.ToString("HH:mm"));
        if (d.Date == DateTime.Today.AddDays(-1)) return Loc.F("fmt.ago.yesterday", d.ToString("HH:mm"));
        if (span.TotalDays < 7) return Loc.P("fmt.ago.days", (int)span.TotalDays, (int)span.TotalDays);
        return Day(d);
    }

    public static string Pct(double f) => (f * 100).ToString(f >= 0.1 ? "0" : "0.0", Culture) + "%";
}
