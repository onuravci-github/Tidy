using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Tidy.Care;

// =====================================================================
// Duplicate files: finds files whose contents are byte-for-byte identical.
// Looks ONLY at the user's own content: Windows, Program Files,
// ProgramData, AppData, the Recycle Bin, game libraries, noise
// (cache/developer) folders and program folders that contain .exe/.dll
// files (together with their subtrees) are never scanned.
//
// Algorithm: same size → quick hash (first 64 KB + last 64 KB, SHA-256) →
// full SHA-256 for those that still collide → duplicate groups. At most 4 files
// are read at the same time; cancellable; unreadable / cloud-only files are skipped.
//
// Deletion: every selected file AND the twin that will stay are re-read and
// compared; only if they are still identical is the file handed to the delete
// action (the Recycle Bin in the view). At least one file of every group always stays.
// =====================================================================

/// <summary>Search settings. Tests can supply the root/folder lists from outside.</summary>
public sealed class DupOptions
{
    /// <summary>Files smaller than this are ignored.</summary>
    public long MinSize = 1L << 20;
    /// <summary>Kinds that are scanned (Image, Video, Audio, Document, Archive). Everything else is "Other".</summary>
    public HashSet<Kind> Kinds = new(DuplicatesEngine.MainKinds);
    /// <summary>Should the "Other" kinds (programs, code, no extension…) be scanned too?</summary>
    public bool IncludeOther;
    /// <summary>Folders that are never entered (the folder itself and everything below it). null → <see cref="DuplicatesEngine.DefaultExcludedDirs"/>.</summary>
    public IReadOnlyList<string> ExcludedDirs;
    /// <summary>Places whose files are preferred to stay in the "Suggested selection". null → Pictures, Desktop, Documents.</summary>
    public IReadOnlyList<string> PreferredDirs;
    /// <summary>Places that do not become a "program folder" just because an installer (.exe) sits in them. null → Downloads, Desktop… + drive roots.</summary>
    public IReadOnlyList<string> HomeDirs;
    /// <summary>Exclude game libraries (Steam, Epic…)? (always on; stays on in tests too)</summary>
    public bool CheckGameLibraries = true;
    /// <summary>
    /// For tests: INSIDE these roots the name check (noise/excluded folder names) is applied only to the part below the root
    /// (the sandbox may live under Temp). null in real use.
    /// </summary>
    public IReadOnlyList<string> ScanRoots;
    /// <summary>Maximum number of files read at the same time (≤ 4).</summary>
    public int MaxParallel = 4;

    public bool Accepts(Kind k) => DuplicatesEngine.MainKinds.Contains(k) ? Kinds.Contains(k) : IncludeOther;

    /// <summary>Does the result of a scan with these settings also cover the <paramref name="narrower"/> settings (can it be filtered without rescanning)?</summary>
    public bool Covers(DupOptions narrower) =>
        narrower.MinSize >= MinSize && narrower.Kinds.IsSubsetOf(Kinds) && (!narrower.IncludeOther || IncludeOther);

    public DupOptions Clone() => new()
    {
        MinSize = MinSize, Kinds = new HashSet<Kind>(Kinds), IncludeOther = IncludeOther,
        ExcludedDirs = ExcludedDirs, PreferredDirs = PreferredDirs, HomeDirs = HomeDirs, ScanRoots = ScanRoots,
        CheckGameLibraries = CheckGameLibraries, MaxParallel = MaxParallel,
    };
}

/// <summary>A single file in a duplicate group.</summary>
public sealed class DupFile
{
    public string Path;
    public string Name;
    public string Folder;
    public long Size;
    public long LastWriteUtc;          // ticks
    public DateTime CreatedUtc;        // MinValue if unknown
    public uint Volume;                // to tell hard links apart
    public ulong FileId;
    /// <summary>Is it marked for deletion? Only the user (or the "Suggested selection") marks files.</summary>
    public bool Checked;
    public DupGroup Group;
    public override string ToString() => Path;
}

/// <summary>Files with byte-for-byte identical contents.</summary>
public sealed class DupGroup
{
    public long Size;
    public string Hash;                // full-content SHA-256 (hex)
    public Kind Kind;
    /// <summary>
    /// Numbered files in the same folder (e.g. animation/render frames: frame_0001.png, frame_0002.png…). They may be part
    /// of a project: the "Suggested selection" leaves them alone, and they are listed after the real duplicates.
    /// </summary>
    public bool Sequence;
    /// <summary>
    /// Same-named files that "belong to their folder", in different folders (e.g. album art cover.jpg / folder.jpg, movie poster poster.jpg).
    /// Each folder needs its own copy: the "Suggested selection" leaves them alone, and they are listed after the real duplicates.
    /// </summary>
    public bool Placed;
    /// <summary>A special group the suggested selection does not touch (numbered frames or folder-bound files).</summary>
    public bool Special => Sequence || Placed;
    public readonly List<DupFile> Files = new();
    /// <summary>Space freed if only one copy stays.</summary>
    public long Wasted => Size * Math.Max(0, Files.Count - 1);
    public int CheckedCount { get { int n = 0; foreach (var f in Files) if (f.Checked) n++; return n; } }
    /// <summary>The most common file name in the group (used as the title).</summary>
    public string Title => Files.GroupBy(f => f.Name, NameForm.IgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Length).First().Key;
}

/// <summary>Search/verify progress. The engine updates the fields and the view polls them with a timer (no event flood).</summary>
public sealed class DupProgress
{
    public const int Collect = 0, Quick = 1, Full = 2, Verify = 3, Done = 4;
    public volatile int Stage;
    public long FilesDone, FilesTotal, BytesDone, BytesTotal;
    /// <summary>Number of fully read files (for tests: did the full-hash stage run).</summary>
    public long FullFiles;

    internal void Begin(int stage, long files, long bytes)
    {
        Interlocked.Exchange(ref FilesDone, 0); Interlocked.Exchange(ref BytesDone, 0);
        Interlocked.Exchange(ref FilesTotal, files); Interlocked.Exchange(ref BytesTotal, bytes);
        Stage = stage;
    }

    /// <summary>Overall progress between 0..1 (quick stage is the first 25%, full read the remaining 75%).</summary>
    public double Fraction
    {
        get
        {
            double part(long d, long t) => t <= 0 ? 0 : Math.Clamp((double)d / t, 0, 1);
            long bd = Interlocked.Read(ref BytesDone), bt = Interlocked.Read(ref BytesTotal);
            return Stage switch
            {
                Quick => 0.25 * part(bd, bt),
                Full => 0.25 + 0.75 * part(bd, bt),
                Verify => part(bd, bt),
                Done => 1,
                _ => 0,
            };
        }
    }
}

public sealed class DupResult
{
    public List<DupGroup> Groups = new();
    public DupOptions Options;
    /// <summary>Number of files that passed the kind/size/location filter.</summary>
    public int Candidates;
    /// <summary>Number of files (that were read) whose size matched another file.</summary>
    public int SameSize;
    /// <summary>In use / could not be read.</summary>
    public int Unreadable;
    /// <summary>Access denied (administrator rights may be needed).</summary>
    public int Denied;
    /// <summary>Cloud-only files (OneDrive etc.): not read, so they don't get downloaded.</summary>
    public int CloudOnly;
    /// <summary>A second name of the same file (hard link): not counted as a duplicate.</summary>
    public int HardLinks;
    /// <summary>Files that turned out, on a fresh look at the disk, to be in a program/game or software project folder (left alone).</summary>
    public int ProjectSkipped;
    /// <summary>Hidden or system files (left alone).</summary>
    public int HiddenSkipped;
    public TimeSpan Elapsed;
    public long Wasted => Groups.Sum(g => g.Wasted);
}

public sealed class DupDeleteResult
{
    public readonly List<string> Deleted = new();
    public readonly List<(string path, string reason)> Refused = new();
    /// <summary>Passed verification but the delete action could not remove it (permissions, user cancelled…).</summary>
    public readonly List<string> Failed = new();
    public long Bytes;
}

public static partial class DuplicatesEngine
{
    public const string Module = "Duplicates";   // id stored in changes.json; shown translated in History
    public static string UndoText => Loc.T("dup.eng.undo");

    /// <summary>Kinds enabled by default. Everything else is "Other".</summary>
    public static readonly Kind[] MainKinds = { Kind.Image, Kind.Video, Kind.Audio, Kind.Document, Kind.Archive };

    const int Q = 64 * 1024;                       // quick-hash chunk size
    const int CloudMask = 0x1000 | 0x40000 | 0x400000; // OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS

    /// <summary>Folders excluded by name everywhere (game/system data; not user content).</summary>
    static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "WindowsApps", "Windows.old",
        "System Volume Information", "$Recycle.Bin", "Recovery", "PerfLogs", "AppData",
        "steamapps", "SteamLibrary", "My Games", "Saved Games",
        // software development roots (identical images/assets inside projects depend on each other)
        "Development", "repos", "source", "src",
    };

#if MAC
    static readonly HashSet<string> MacExcludedNames = new(StringComparer.OrdinalIgnoreCase) { "Library", "System", "Applications", "Developer", "private", "usr", "opt", "cores" };
#endif

    /// <summary>
    /// Extensions that are never offered as duplicates even though their kind counts as image/video/audio/archive: virtual disks,
    /// system images and project files (they reference other files by path, so their location matters).
    /// "kesit" is a video project file extension (same list as in Search.cs): an extension to match, keep it as is.
    /// </summary>
    static readonly HashSet<string> NeverExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "vhd", "vhdx", "avhd", "avhdx", "vmdk", "vdi", "qcow2", "wim", "esd", "swm",
        "kesit", "prproj", "aep", "flp", "als",
    };

    /// <summary>File names (without extension) that every folder needs its own copy of: album covers, movie posters…
    /// English below, plus the Turkish ones (matching data in Strings.tr.txt, match.care.duplicates.placed). Built at first use.</summary>
    static HashSet<string> _placedNames;
    static HashSet<string> PlacedNames => _placedNames ??= new(new[]
    {
        "cover", "folder", "front", "back", "albumart", "albumartsmall", "poster", "fanart", "banner", "logo", "thumb",
        "background", "backdrop", "clearart", "clearlogo", "disc", "cdart", "landscape",
    }.Concat(Loc.Turkish("match.care.duplicates.placed")), StringComparer.OrdinalIgnoreCase);

    // markers showing that a folder is a software project or program folder (directly inside it on disk)
    static readonly HashSet<string> MarkerFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "cargo.toml", "go.mod", "pyproject.toml", "setup.py", "pom.xml", "build.gradle", "cmakelists.txt",
        "makefile", "project.godot", "composer.json", "gemfile",
#if MAC
        "package.swift", "podfile", "project.pbxproj",
#endif
    };
    static readonly HashSet<string> MarkerExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sln", ".csproj", ".vcxproj", ".fsproj", ".vbproj", ".uproject", ".code-workspace",
    };
    static readonly HashSet<string> MarkerDirs = new(StringComparer.OrdinalIgnoreCase) { ".git", ".svn", ".hg", "node_modules", ".vs", ".idea" };
#if MAC
    /// <summary>An Xcode project is a folder with one of these inside.</summary>
    static readonly HashSet<string> MarkerDirExts = new(StringComparer.OrdinalIgnoreCase) { ".xcodeproj", ".xcworkspace", ".playground", ".xcassets" };
#endif

    static readonly char Sep = System.IO.Path.DirectorySeparatorChar;

#if MAC
    /// <summary>
    /// macOS packages look like one file in Finder but are folders (apps, photo libraries, projects): never looked into. macOS itself
    /// is asked as well (see PlaceCheck), but it only knows the packages of apps installed on this Mac, hence the list.
    /// </summary>
    static readonly string[] PackageExts =
    {
        ".app", ".bundle", ".framework", ".plugin", ".kext", ".photoslibrary", ".photolibrary", ".musiclibrary", ".tvlibrary", ".imovielibrary",
        ".fcpbundle", ".logicx", ".band", ".xcodeproj", ".xcworkspace", ".sparsebundle", ".backupbundle", ".lrdata", ".lrlibrary", ".rtfd", ".pages", ".numbers", ".key",
        ".dtbase2", ".dtsparse", ".scriv", ".aplibrary", ".migratedphotolibrary", ".theater", ".imovieproject", ".cocatalog", ".lrcat-data", ".graffle", ".ofocus", ".oo3", ".textbundle",
        ".xcassets", ".xcarchive", ".xcframework", ".xcdatamodeld", ".playground", ".swiftpm", ".docset", ".dsym", ".appex", ".xpc", ".prefpane", ".saver", ".component", ".vst", ".vst3",
        ".pkg", ".mpkg", ".vmwarevm", ".pvm", ".utm", ".sparseimage",
    };
#endif

    /// <summary>A folder that is never entered because of its name.</summary>
    static bool ExcludedName(string name)
    {
#if MAC
        if (MacExcludedNames.Contains(name)) return true;
        foreach (var e in PackageExts) if (name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
#endif
        return ExcludedNames.Contains(name) || Scanner.IsNoiseName(name);
    }

    static string F(Environment.SpecialFolder f) { try { var p = Environment.GetFolderPath(f); return string.IsNullOrEmpty(p) ? null : p; } catch { return null; } }

    static string Norm(string p)
    {
        try { p = System.IO.Path.GetFullPath(p); } catch { }
        return Protected.IsDriveRoot(p) ? p : p.TrimEnd(Sep);
    }

    /// <summary>Folders that are never entered on the real system.</summary>
    public static List<string> DefaultExcludedDirs()
    {
        var l = new List<string>();
        void A(string p) { if (!string.IsNullOrWhiteSpace(p)) l.Add(Norm(p)); }
#if MAC
        foreach (var p in Protected.SystemFolders) A(p);
        A(System.IO.Path.Combine(F(Environment.SpecialFolder.UserProfile) ?? "/", "Library"));
#endif
        A(F(Environment.SpecialFolder.Windows));
        A(F(Environment.SpecialFolder.ProgramFiles));
        A(F(Environment.SpecialFolder.ProgramFilesX86));
        A(Environment.GetEnvironmentVariable("ProgramW6432"));
        A(F(Environment.SpecialFolder.CommonApplicationData));
        A(F(Environment.SpecialFolder.ApplicationData));
        A(F(Environment.SpecialFolder.LocalApplicationData));
        var profile = F(Environment.SpecialFolder.UserProfile);
        if (profile != null) { A(System.IO.Path.Combine(profile, "AppData")); A(System.IO.Path.Combine(profile, "Saved Games")); }
        A(System.IO.Path.GetTempPath());
        A(AppContext.BaseDirectory);
        return l.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Places whose files are preferred to stay in the "Suggested selection": Pictures, Desktop, Documents.</summary>
    public static List<string> DefaultPreferredDirs() =>
        new[] { F(Environment.SpecialFolder.MyPictures), F(Environment.SpecialFolder.DesktopDirectory), F(Environment.SpecialFolder.MyDocuments) }
            .Where(p => p != null).Select(Norm).ToList();

    /// <summary>Places where people casually leave installers: a single .exe here does not make the folder a "program folder".</summary>
    public static List<string> DefaultHomeDirs()
    {
        var profile = F(Environment.SpecialFolder.UserProfile);
        var l = new List<string>
        {
            profile, F(Environment.SpecialFolder.DesktopDirectory), F(Environment.SpecialFolder.MyDocuments), F(Environment.SpecialFolder.MyPictures),
            F(Environment.SpecialFolder.MyVideos), F(Environment.SpecialFolder.MyMusic),
        };
        if (profile != null) { l.Add(System.IO.Path.Combine(profile, "Downloads")); l.Add(System.IO.Path.Combine(profile, "OneDrive")); }
        return l.Where(p => p != null).Select(Norm).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static bool IsUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.EndsWith(Sep) ? root : root + Sep, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Is this path in an excluded place? (below one of the excluded folders, in a game library, or with an excluded folder name on its path)
    /// Also called right before deleting.
    /// </summary>
    public static bool IsExcludedPath(string path, DupOptions opt)
    {
        var p = Norm(path);
        foreach (var r in opt.ExcludedDirs ?? DefaultExcludedDirs()) if (IsUnder(p, r)) return true;
        if (opt.CheckGameLibraries && GameLibraries.Contains(p)) return true;
        var parts = p.Split(Sep);
        int start = 1;                                // skip the drive letter
        if (opt.ScanRoots != null)
            foreach (var r in opt.ScanRoots)
            {
                var rn = Norm(r);
                if (IsUnder(p, rn)) { start = Math.Max(start, rn.TrimEnd(Sep).Split(Sep).Length); break; }
            }
        for (int i = start; i < parts.Length - 1; i++) // every folder, excluding the file name
        {
            var s = parts[i];
            if (ExcludedName(s)) return true;
        }
        return false;
    }

    static bool IsBinaryExt(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    /// <summary>Does this path's drive have a Recycle Bin? (local fixed disk; on removable and network drives deletion is permanent)</summary>
    static bool HasRecycleBin(string path)
    {
        try
        {
#if MAC
            return MacNative.HasTrash(path);
#else
            var root = System.IO.Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return false;
            return new DriveInfo(root).DriveType == DriveType.Fixed;
#endif
        }
        catch { return false; }
    }

    static bool IsNeverExt(string name)
    {
        var e = System.IO.Path.GetExtension(name);
        return e.Length > 1 && NeverExts.Contains(e[1..]);
    }

    /// <summary>Names that Windows path normalization could turn into another file (trailing dot/space), or names with wildcards.</summary>
    static bool IsOddName(string name) =>
        name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(new[] { '*', '?' }) >= 0;

    /// <summary>
    /// Takes a fresh look at the disk (independent of the tree): does the file's folder or one of its parent folders directly
    /// contain an .exe/.dll (small ones included) or a software project marker (package.json, .sln, .git…)? Personal folders
    /// and the drive root are exempt from this check (so a single installer left there doesn't hide everything). Each folder
    /// is listed once (cached); read-only.
    /// </summary>
    sealed class PlaceCheck
    {
        readonly ConcurrentDictionary<string, bool> _cache = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _homes;
        readonly List<string> _scanRoots;

        public PlaceCheck(DupOptions opt)
        {
            _homes = new HashSet<string>((opt.HomeDirs ?? DefaultHomeDirs()).Select(Norm), StringComparer.OrdinalIgnoreCase);
            _scanRoots = opt.ScanRoots?.Select(Norm).ToList();
        }

        /// <summary>Is the file inside a program/game or project folder?</summary>
        public bool InProgramOrProject(string filePath)
        {
            string fp = Norm(filePath), dir;
            try { dir = System.IO.Path.GetDirectoryName(fp); } catch { return true; }
            string stop = _scanRoots?.FirstOrDefault(r => IsUnder(fp, r));
            while (!string.IsNullOrEmpty(dir) && !Protected.IsDriveRoot(dir))
            {
                if (!_homes.Contains(dir) && _cache.GetOrAdd(dir, IsMarked)) return true;
                if (stop != null && dir.Equals(stop, StringComparison.OrdinalIgnoreCase)) break;
                dir = System.IO.Path.GetDirectoryName(dir);
            }
            return false;
        }

        static bool IsMarked(string dir)
        {
#if MAC
            if (MacNative.IsPackage(dir)) return true;   // a database, library or project of some app: its files belong together
#endif
            var list = Scanner.ListDir(dir);
            if (list == null) return false;
            bool assets = false, settings = false;
            foreach (var e in list)
            {
                if (e.Dir)
                {
                    if (MarkerDirs.Contains(e.Name)) return true;
#if MAC
                    if (MarkerDirExts.Contains(System.IO.Path.GetExtension(e.Name))) return true;
#endif
                    if (e.Name.Equals("Assets", StringComparison.OrdinalIgnoreCase)) assets = true;
                    else if (e.Name.Equals("ProjectSettings", StringComparison.OrdinalIgnoreCase)) settings = true;   // Unity project
                    continue;
                }
                if (MarkerFiles.Contains(e.Name)) return true;
                var ext = System.IO.Path.GetExtension(e.Name);
                if (ext.Length > 1 && MarkerExts.Contains(ext)) return true;
            }
            return assets && settings;
        }
    }

    /// <summary>A candidate file (collected from the tree).</summary>
    public readonly record struct Candidate(string Path, long Size, long LastWrite, Kind Kind);

    // ------------------------------------------------------------------
    // 1) Collect candidates (from the in-memory tree, without touching the disk)
    // ------------------------------------------------------------------

    /// <summary>
    /// Collects duplicate candidates from the trees. Skipped: small-file aggregates (IsSmall), noise/link folders,
    /// excluded folders, game libraries, and the ENTIRE subtree of program folders that contain an .exe/.dll
    /// (except for the odd installer sitting in personal folders or drive roots).
    /// </summary>
    public static List<Candidate> CollectCandidates(IEnumerable<Node> roots, DupOptions opt, CancellationToken ct)
    {
        var list = new List<Candidate>();
        var excluded = new HashSet<string>((opt.ExcludedDirs ?? DefaultExcludedDirs()).Select(Norm), StringComparer.OrdinalIgnoreCase);
        if (opt.CheckGameLibraries) foreach (var g in GameLibraries.Detect()) excluded.Add(Norm(g));
        var homes = new HashSet<string>((opt.HomeDirs ?? DefaultHomeDirs()).Select(Norm), StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // so nested roots don't yield the same file twice

        foreach (var root in roots)
        {
            if (root == null || !root.IsDir) continue;
            var rootPath = Norm(root.FullPath);
            if (excluded.Any(x => IsUnder(rootPath, x))) continue;
            var st = new Stack<(Node node, string path)>();
            st.Push((root, rootPath));
            while (st.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (dir, path) = st.Pop();
                var ch = dir.Children;
                if (ch == null) continue;

                // a program/game folder? (contains an .exe or .dll directly) → its whole subtree is skipped
                bool home = Protected.IsDriveRoot(path) || homes.Contains(path);
                if (!home)
                {
                    bool bin = false;
                    foreach (var c in ch) if (!c.IsDir && !c.IsSmall && IsBinaryExt(c.Name)) { bin = true; break; }
                    if (bin) continue;
                }

                foreach (var c in ch)
                {
                    if ((c.Flags & NodeFlags.Gone) != 0) continue;
                    if (c.IsDir)
                    {
                        if ((c.Flags & (NodeFlags.Noise | NodeFlags.Reparse)) != 0) continue;
                        if (ExcludedName(c.Name)) continue;
                        var cp = path.EndsWith(Sep) ? path + c.Name : path + Sep + c.Name;
                        if (excluded.Contains(cp)) continue;
                        st.Push((c, cp));
                        continue;
                    }
                    if (c.IsSmall || c.Size < opt.MinSize || c.Size <= 0) continue;
                    if (IsNeverExt(c.Name) || IsOddName(c.Name)) continue;
                    var k = Kinds.Of(c);
                    if (!opt.Accepts(k)) continue;
                    // the name can't be a shortcut/link; anyway, things like .lnk/.url are of kind "Program", which is off by default
                    var fp = path.EndsWith(Sep) ? path + c.Name : path + Sep + c.Name;
                    if (!seenPaths.Add(fp)) continue;
                    list.Add(new Candidate(fp, c.Size, c.LastWrite, k));
                }
            }
        }
        return list;
    }

    // ------------------------------------------------------------------
    // 2) Find
    // ------------------------------------------------------------------

    /// <summary>Scans a folder (Scanner) and searches it for duplicates. For tests and single-folder searches.</summary>
    public static async Task<DupResult> FindInFolderAsync(string folder, DupOptions opt, DupProgress progress, CancellationToken ct)
    {
        var root = await Task.Run(() => new Scanner().Scan(folder, ct), ct);
        return await FindAsync(new[] { root }, opt, progress, ct);
    }

    /// <summary>Searches the given trees for duplicate groups (in the background). Groups are sorted by wasted space, largest first.</summary>
    public static Task<DupResult> FindAsync(IEnumerable<Node> roots, DupOptions opt, DupProgress progress, CancellationToken ct)
    {
        var rl = roots.ToList();
        return Task.Run(() => Find(rl, opt, progress ?? new DupProgress(), ct), ct);
    }

    sealed class Probe
    {
        public Candidate C;
        public bool Ok;
        public string Quick;        // quick hash
        public string FullHash;     // full hash (for small files it comes together with the quick hash)
        public uint Vol; public ulong Id; public DateTime Created;
    }

    static DupResult Find(List<Node> roots, DupOptions opt, DupProgress p, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var res = new DupResult { Options = opt.Clone() };
        p.Begin(DupProgress.Collect, 0, 0);
        var cands = CollectCandidates(roots, opt, ct);
        res.Candidates = cands.Count;

        // files of the same size
        var sizeGroups = cands.GroupBy(c => c.Size).Where(g => g.Count() >= 2).Select(g => g.ToList()).ToList();

        // take a fresh look at the disk: files in program/game or software project folders (small .dlls not visible in the tree,
        // package.json, .sln, .git…) are never read. Only the folders of same-size candidates are listed.
        var place = new PlaceCheck(opt);
        int projectSkipped = 0;
        var kept = new List<Candidate>();
        foreach (var c in sizeGroups.SelectMany(g => g))
        {
            ct.ThrowIfCancellationRequested();
            if (place.InProgramOrProject(c.Path)) projectSkipped++; else kept.Add(c);
        }
        res.ProjectSkipped = projectSkipped;
        var probes = kept.GroupBy(c => c.Size).Where(g => g.Count() >= 2).SelectMany(g => g).Select(c => new Probe { C = c }).ToList();
        res.SameSize = probes.Count;
        int par = Math.Clamp(opt.MaxParallel, 1, 4);
        int unreadable = 0, denied = 0, cloud = 0, hidden = 0;

        // quick hash: first 64 KB + last 64 KB (files under 128 KB are read entirely → the full hash comes out too)
        p.Begin(DupProgress.Quick, probes.Count, probes.Sum(x => Math.Min(x.C.Size, 2L * Q)));
        Parallel.ForEach(probes, new ParallelOptions { MaxDegreeOfParallelism = par, CancellationToken = ct }, pr =>
        {
            var r = TryOpen(pr.C.Path, out var fs);
            if (r == OpenResult.Hidden) { Interlocked.Increment(ref hidden); Interlocked.Increment(ref p.FilesDone); return; }
            if (r != OpenResult.Ok) { Count(r, ref unreadable, ref denied, ref cloud); Interlocked.Increment(ref p.FilesDone); return; }
            try
            {
                using (fs)
                {
                    if (fs.Length != pr.C.Size) { Interlocked.Increment(ref unreadable); return; } // changed since the scan
                    if (GetInfo(fs.SafeFileHandle, out var info)) { pr.Vol = info.vol; pr.Id = info.id; pr.Created = info.created; }
                    if (pr.C.Size <= 2L * Q) { pr.FullHash = HashAll(fs, pr.C.Size, p, ct); pr.Quick = pr.FullHash; }
                    else pr.Quick = QuickHash(fs, pr.C.Size, p);
                    pr.Ok = pr.Quick != null;
                    if (!pr.Ok) Interlocked.Increment(ref unreadable);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (UnauthorizedAccessException) { Interlocked.Increment(ref denied); }
            catch { Interlocked.Increment(ref unreadable); }
            finally { Interlocked.Increment(ref p.FilesDone); }
        });
        ct.ThrowIfCancellationRequested();

        // weed out hard links, group by quick hash
        var byKey = new List<List<Probe>>();
        int hard = 0;
        foreach (var g in probes.Where(x => x.Ok).GroupBy(x => x.C.Size))
        {
            var seen = new HashSet<(uint, ulong)>();
            var uniq = new List<Probe>();
            foreach (var x in g)
            {
                if (x.Id != 0 && !seen.Add((x.Vol, x.Id))) { hard++; continue; } // a second name of the same file
                uniq.Add(x);
            }
            foreach (var q in uniq.GroupBy(x => x.Quick)) if (q.Count() >= 2) byKey.Add(q.ToList());
        }
        res.HardLinks = hard;

        // (large) files that need a full hash
        var needFull = byKey.Where(l => l[0].FullHash == null).SelectMany(l => l).ToList();
        p.Begin(DupProgress.Full, needFull.Count, needFull.Sum(x => x.C.Size));
        Parallel.ForEach(needFull.OrderByDescending(x => x.C.Size), new ParallelOptions { MaxDegreeOfParallelism = par, CancellationToken = ct }, pr =>
        {
            var r = TryOpen(pr.C.Path, out var fs);
            if (r == OpenResult.Hidden) { Interlocked.Increment(ref hidden); pr.Ok = false; Interlocked.Increment(ref p.FilesDone); return; }
            if (r != OpenResult.Ok) { Count(r, ref unreadable, ref denied, ref cloud); pr.Ok = false; Interlocked.Increment(ref p.FilesDone); return; }
            try
            {
                using (fs) pr.FullHash = fs.Length == pr.C.Size ? HashAll(fs, pr.C.Size, p, ct) : null;
                if (pr.FullHash == null) { pr.Ok = false; Interlocked.Increment(ref unreadable); }
                else Interlocked.Increment(ref p.FullFiles);
            }
            catch (OperationCanceledException) { throw; }
            catch (UnauthorizedAccessException) { pr.Ok = false; Interlocked.Increment(ref denied); }
            catch { pr.Ok = false; Interlocked.Increment(ref unreadable); }
            finally { Interlocked.Increment(ref p.FilesDone); }
        });
        ct.ThrowIfCancellationRequested();

        foreach (var l in byKey)
            foreach (var g in l.Where(x => x.Ok && x.FullHash != null).GroupBy(x => x.FullHash))
            {
                if (g.Count() < 2) continue;
                var grp = new DupGroup { Size = g.First().C.Size, Hash = g.Key };
                foreach (var x in g.OrderBy(x => x.C.Path, StringComparer.OrdinalIgnoreCase))
                    grp.Files.Add(MakeFile(x, grp));
                grp.Kind = Kinds.OfExt(System.IO.Path.GetExtension(grp.Files[0].Name).TrimStart('.'));
                grp.Sequence = LooksLikeSequence(grp);
                grp.Placed = !grp.Sequence && LooksPlaced(grp);
                res.Groups.Add(grp);
            }

        // real duplicates first (by wasted space), numbered frames and folder-bound files after them
        res.Groups = res.Groups.OrderBy(g => g.Special ? 1 : 0).ThenByDescending(g => g.Wasted).ThenByDescending(g => g.Size).ToList();
        res.Unreadable = unreadable; res.Denied = denied; res.CloudOnly = cloud; res.HiddenSkipped = hidden;
        res.Elapsed = sw.Elapsed;
        p.Stage = DupProgress.Done;
        return res;
    }

    static DupFile MakeFile(Probe x, DupGroup g) => new()
    {
        Path = x.C.Path,
        Name = System.IO.Path.GetFileName(x.C.Path),
        Folder = System.IO.Path.GetDirectoryName(x.C.Path) ?? "",
        Size = x.C.Size,
        LastWriteUtc = x.C.LastWrite,
        CreatedUtc = x.Created,
        Volume = x.Vol,
        FileId = x.Id,
        Group = g,
    };

    // ------------------------------------------------------------------
    // File reading and hashes
    // ------------------------------------------------------------------

    enum OpenResult { Ok, Unreadable, Denied, Cloud, Hidden }

    static void Count(OpenResult r, ref int unreadable, ref int denied, ref int cloud)
    {
        if (r == OpenResult.Denied) Interlocked.Increment(ref denied);
        else if (r == OpenResult.Cloud) Interlocked.Increment(ref cloud);
        else Interlocked.Increment(ref unreadable);
    }

    /// <summary>Opens the file read-only. Does not open links or cloud-only files (so no download is triggered).</summary>
    static OpenResult TryOpen(string path, out FileStream fs)
    {
        fs = null;
        FileAttributes a;
        try { a = File.GetAttributes(path); }
        catch (UnauthorizedAccessException) { return OpenResult.Denied; }
        catch { return OpenResult.Unreadable; }
        if ((a & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return OpenResult.Unreadable;
#if MAC
        if (MacNative.IsCloudOnly(path)) return OpenResult.Cloud;
#endif
        if (((int)a & CloudMask) != 0) return OpenResult.Cloud;
        // hidden/system files (e.g. Windows' folder picture folder.jpg, AlbumArt*.jpg) are invisible to the user and tied to their location
        if ((a & (FileAttributes.Hidden | FileAttributes.System)) != 0) return OpenResult.Hidden;
        try
        {
            fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.SequentialScan, BufferSize = 0,
            });
            return OpenResult.Ok;
        }
        catch (UnauthorizedAccessException) { return OpenResult.Denied; }
        catch { return OpenResult.Unreadable; }
    }

    static string QuickHash(FileStream fs, long size, DupProgress p)
    {
        var buf = ArrayPool<byte>.Shared.Rent(2 * Q);
        try
        {
            fs.Position = 0;
            fs.ReadExactly(buf, 0, Q);
            fs.Position = size - Q;
            fs.ReadExactly(buf, Q, Q);
            Interlocked.Add(ref p.BytesDone, 2L * Q);
            return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, 2 * Q)));
        }
        catch { return null; }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>SHA-256 hash of the whole content (chunked, cancellable). null if the size doesn't match.</summary>
    static string HashAll(FileStream fs, long size, DupProgress p, CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            fs.Position = 0;
            long total = 0;
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                h.AppendData(buf, 0, n);
                total += n;
                if (p != null) Interlocked.Add(ref p.BytesDone, n);
            }
            return total == size ? Convert.ToHexString(h.GetHashAndReset()) : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

#if MAC
    static bool GetInfo(SafeFileHandle h, out (uint vol, ulong id, DateTime created) info) => MacNative.FileId(h, out info);
#else
    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);

    static bool GetInfo(SafeFileHandle h, out (uint vol, ulong id, DateTime created) info)
    {
        info = default;
        try
        {
            if (!GetFileInformationByHandle(h, out var i)) return false;
            long ft = ((long)i.CreationHigh << 32) | i.CreationLow;
            DateTime created = DateTime.MinValue;
            try { if (ft > 0) created = DateTime.FromFileTimeUtc(ft); } catch { }
            info = (i.VolumeSerial, ((ulong)i.IndexHigh << 32) | i.IndexLow, created);
            return true;
        }
        catch { return false; }
    }
#endif

    /// <summary>A file's current full hash and identity (for re-checking before deletion). hash is null if it can't be read.</summary>
    static (string hash, uint vol, ulong id, string why) Rehash(string path, long expectedSize, DupProgress p, CancellationToken ct)
    {
        if (!File.Exists(path)) return (null, 0, 0, Loc.T("dup.eng.why.gone"));
        var r = TryOpen(path, out var fs);
        if (r == OpenResult.Cloud) return (null, 0, 0, Loc.T("dup.eng.why.cloud"));
        if (r == OpenResult.Denied) return (null, 0, 0, Loc.T("dup.eng.why.denied"));
        if (r == OpenResult.Hidden) return (null, 0, 0, Loc.T("dup.eng.why.hidden"));
        if (r != OpenResult.Ok) return (null, 0, 0, Loc.T("dup.eng.why.busy"));
        using (fs)
        {
            if (fs.Length != expectedSize) return (null, 0, 0, Loc.T("dup.eng.why.size"));
            GetInfo(fs.SafeFileHandle, out var info);
            var h = HashAll(fs, expectedSize, p, ct);
            return h == null ? (null, 0, 0, Loc.T("dup.eng.why.unreadable")) : (h, info.vol, info.id, null);
        }
    }

    // ------------------------------------------------------------------
    // 3) Selection rules
    // ------------------------------------------------------------------

    /// <summary>
    /// Does the group consist of numbered files in the same folder? (at least 3 files, names differ only in the last
    /// number: frame_0001.png, frame_0002.png…). Copy names with parentheses like "photo (1).jpg" do not count as a sequence.
    /// </summary>
    public static bool LooksLikeSequence(DupGroup g)
    {
        if (g.Files.Count < 3) return false;
        var folder = g.Files[0].Folder;
        string pattern = null;
        var nums = new HashSet<string>();
        foreach (var f in g.Files)
        {
            if (!f.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) return false;
            var stem = NameForm.Nfc(System.IO.Path.GetFileNameWithoutExtension(f.Name));   // copies from another system can have their accents written differently
            int e = stem.Length - 1;
            while (e >= 0 && !char.IsDigit(stem[e])) e--;
            if (e < 0) return false;                                // no number
            int b = e;
            while (b > 0 && char.IsDigit(stem[b - 1])) b--;
            if (b > 0 && stem[b - 1] == '(' && e + 1 < stem.Length && stem[e + 1] == ')') return false; // "(1)" copy pattern
            var pat = stem[..b] + "#" + stem[(e + 1)..] + System.IO.Path.GetExtension(f.Name);
            if (pattern == null) pattern = pat;
            else if (!pat.Equals(pattern, StringComparison.OrdinalIgnoreCase)) return false;
            if (!nums.Add(stem.Substring(b, e - b + 1))) return false;
        }
        return true;
    }

    /// <summary>
    /// Does the group consist of same-named "folder-bound" files in different folders? (cover.jpg, folder.jpg, poster.jpg…:
    /// every album/movie folder needs its own copy; deleting one takes away that folder's cover.)
    /// </summary>
    public static bool LooksPlaced(DupGroup g)
    {
        if (g.Files.Count < 2) return false;
        var name = g.Files[0].Name;
        if (!PlacedNames.Contains(System.IO.Path.GetFileNameWithoutExtension(name))) return false;
        if (!g.Files.All(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
        return g.Files.Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count() == g.Files.Count;
    }

    /// <summary>
    /// The file in the group suggested to stay: first one inside Pictures/Desktop/Documents, then the oldest created,
    /// then the one with the shortest path.
    /// </summary>
    public static DupFile SuggestKeep(DupGroup g, DupOptions opt)
    {
        var pref = opt.PreferredDirs ?? DefaultPreferredDirs();
        bool InPref(DupFile f) => pref.Any(r => IsUnder(Norm(f.Path), r));
        return g.Files
            .OrderBy(f => InPref(f) ? 0 : 1)
            .ThenBy(f => f.CreatedUtc == DateTime.MinValue ? DateTime.MaxValue : f.CreatedUtc)
            .ThenBy(f => f.Path.Length)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    /// <summary>"Suggested selection": marks all but one file in every group (leaves numbered frames and folder-bound files alone). Returns the number of files marked.</summary>
    public static int ApplySuggestion(IEnumerable<DupGroup> groups, DupOptions opt)
    {
        int n = 0;
        foreach (var g in groups)
        {
            if (g.Files.Count < 2 || g.Special) { foreach (var f in g.Files) f.Checked = false; continue; } // numbered frames / covers: no suggestion
            var keep = SuggestKeep(g, opt);
            foreach (var f in g.Files) { f.Checked = f != keep; if (f.Checked) n++; }
        }
        return n;
    }

    public static void ClearSelection(IEnumerable<DupGroup> groups)
    {
        foreach (var g in groups) foreach (var f in g.Files) f.Checked = false;
    }

    /// <summary>
    /// Changes a file's mark. Marking the last unmarked file in a group is not allowed: the file just clicked is
    /// unmarked again and an explanation is returned (null otherwise).
    /// </summary>
    public static string SetChecked(DupFile f, bool value)
    {
        if (!value) { f.Checked = false; return null; }
        f.Checked = true;
        if (f.Group != null && f.Group.Files.All(x => x.Checked))
        {
            f.Checked = false;
            return Loc.T("dup.eng.keepone");
        }
        return null;
    }

    // ------------------------------------------------------------------
    // 4) Deletion (re-check + the supplied delete action)
    // ------------------------------------------------------------------

    /// <summary>
    /// Deletes the marked files. First every selected file and the twin that will stay are re-read and compared;
    /// only files that are still byte-for-byte identical are handed to the <paramref name="delete"/> action (in the view: the Recycle Bin,
    /// in tests: permanent deletion inside the sandbox). The action must return the paths it actually removed. Deleted files are
    /// removed from their groups and written to the change history. <paramref name="delete"/> runs on the caller's thread (the UI).
    /// </summary>
    public static async Task<DupDeleteResult> DeleteCheckedAsync(IEnumerable<DupGroup> groups, DupOptions opt, Func<List<string>, List<string>> delete,
        DupProgress progress, CancellationToken ct, bool toRecycleBin = true)
    {
        var gl = groups.ToList();
        var p = progress ?? new DupProgress();
        var res = new DupDeleteResult();
        var plan = await Task.Run(() => Verify(gl, opt, p, res, ct, toRecycleBin), ct);
        if (plan.Count == 0) return res;
        ct.ThrowIfCancellationRequested();

        var paths = plan.Select(x => x.file.Path).ToList();
        List<string> removed;
        try { removed = delete(paths) ?? new List<string>(); }
        catch
        {
            // even if the action stopped halfway, the files it actually removed must be recorded
            removed = paths.Where(x => !File.Exists(x)).ToList();
        }
        var removedSet = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);

        var lines = new List<string>();
        foreach (var (file, twin) in plan)
        {
            // even if the action says "removed", don't count the file as deleted while it still exists
            if (removedSet.Contains(file.Path) && !File.Exists(file.Path))
            {
                res.Deleted.Add(file.Path);
                res.Bytes += file.Size;
                lines.Add(Loc.F("dup.eng.log.line", file.Path, twin));
                file.Group?.Files.Remove(file);
                file.Checked = false;
            }
            else res.Failed.Add(file.Path);
        }

        if (res.Deleted.Count > 0)
        {
            ChangeLog.Record(new ChangeEntry
            {
                Module = Module,
                Title = toRecycleBin
                    ? Loc.P("dup.eng.log.recycled", res.Deleted.Count, Fmt.Count(res.Deleted.Count), Fmt.Size(res.Bytes))
                    : Loc.P("dup.eng.log.deleted", res.Deleted.Count, Fmt.Count(res.Deleted.Count), Fmt.Size(res.Bytes)),
                Detail = (toRecycleBin ? UndoText + ".\n" : "") + string.Join("\n", lines),
                UndoKind = "",
                Data = new Dictionary<string, string>
                {
                    ["undo"] = toRecycleBin ? UndoText : "",
                    ["count"] = res.Deleted.Count.ToString(),
                    ["bytes"] = res.Bytes.ToString(),
                    ["paths"] = string.Join("|", res.Deleted),
                },
            });
        }
        return res;
    }

    /// <summary>Produces the (file, remaining twin) pairs that are safe to delete; writes the rejected ones with their reason to <paramref name="res"/>.Refused.</summary>
    static List<(DupFile file, string twin)> Verify(List<DupGroup> groups, DupOptions opt, DupProgress p, DupDeleteResult res, CancellationToken ct, bool toRecycleBin)
    {
        var plan = new List<(DupFile, string)>();
        var place = new PlaceCheck(opt);
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = groups.Where(g => g.Files.Any(f => f.Checked)).ToList();
        p.Begin(DupProgress.Verify, work.Sum(g => g.Files.Count), work.Sum(g => g.Size * g.Files.Count));
        foreach (var g in work)
        {
            ct.ThrowIfCancellationRequested();
            var ticked = g.Files.Where(f => f.Checked).ToList();
            var kept = g.Files.Where(f => !f.Checked).ToList();
            if (kept.Count == 0)
            {
                foreach (var f in ticked) res.Refused.Add((f.Path, Loc.T("dup.eng.why.allchecked")));
                continue;
            }

            // the twin that stays: it must still exist and have the same content
            DupFile keep = null; uint keepVol = 0; ulong keepId = 0;
            foreach (var k in kept)
            {
                var (h, vol, id, _) = Rehash(k.Path, g.Size, p, ct);
                Interlocked.Increment(ref p.FilesDone);
                if (h != null && h == g.Hash) { keep = k; keepVol = vol; keepId = id; break; }
            }
            if (keep == null)
            {
                foreach (var f in ticked) res.Refused.Add((f.Path, Loc.T("dup.eng.why.keepchanged")));
                continue;
            }

            // also catch the same physical file being selected twice (with the one that stays or with each other)
            var ids = new HashSet<(uint, ulong)> { (keepVol, keepId) };
            foreach (var f in ticked)
            {
                ct.ThrowIfCancellationRequested();
                if (!System.IO.Path.IsPathFullyQualified(f.Path) || f.Path.StartsWith(@"\\", StringComparison.Ordinal) || IsOddName(f.Name))
                { res.Refused.Add((f.Path, Loc.T("dup.eng.why.path"))); continue; }
                if (Norm(f.Path).Equals(Norm(keep.Path), StringComparison.OrdinalIgnoreCase) || !planned.Add(Norm(f.Path)))
                { res.Refused.Add((f.Path, Loc.T("dup.eng.why.samepath"))); continue; }
                if (IsExcludedPath(f.Path, opt) || Protected.IsSystemRoot(f.Path) || IsNeverExt(f.Name)) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.protected"))); continue; }
                if (place.InProgramOrProject(f.Path)) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.project"))); continue; }
                if (toRecycleBin && !HasRecycleBin(f.Path)) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.norecycle"))); continue; }
                FileAttributes a;
                try { a = File.GetAttributes(f.Path); }
                catch { res.Refused.Add((f.Path, Loc.T("dup.eng.why.gone"))); continue; }
                if ((a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.link"))); continue; }
                var (h, vol, id, why) = Rehash(f.Path, g.Size, p, ct);
                Interlocked.Increment(ref p.FilesDone);
                if (h == null) { res.Refused.Add((f.Path, why)); continue; }
                if (h != g.Hash) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.content"))); continue; }
                // if the identity is unknown we can't be sure it's a separate file: leave it alone
                if (id == 0 || keepId == 0) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.noid"))); continue; }
                if (!ids.Add((vol, id))) { res.Refused.Add((f.Path, Loc.T("dup.eng.why.hardlink"))); continue; }
                plan.Add((f, keep.Path));
            }
        }
        p.Stage = DupProgress.Done;
        return plan;
    }

}
