using System.IO;

namespace Tidy.Care;

// ---------------------------------------------------------------------
// Safe delete: only under an allowed root, without following links
// ---------------------------------------------------------------------

public sealed class CleanResult
{
    public long Bytes;
    public int Files;
    public int Skipped;          // locked, read-only, personal extension or protected
    public int Dirs;             // deleted empty folders
    public readonly List<string> Errors = new();
}

public static class SafeDelete
{
    /// <summary>
    /// PERMANENTLY deletes the files under <paramref name="root"/> that are older than <paramref name="olderThanUtc"/>.
    /// Rules: the root cannot be a protected area; link (junction/symlink) folders are not entered; every file's
    /// real path must be inside the root; personal extensions, read-only, system and locked files are skipped.
    /// With <paramref name="dryRun"/> nothing is deleted; files are only counted.
    /// </summary>
    public static CleanResult CleanFolder(string root, DateTime olderThanUtc, bool dryRun, CancellationToken ct, Func<string, bool> fileFilter = null, bool removeEmptyDirs = true, Action<string> onDeleted = null)
    {
        var res = new CleanResult();
        string r;
        try { r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar); } catch { res.Errors.Add(Loc.F("care.common.err.invalid_path", root)); return res; }
        if (!Directory.Exists(r)) return res;
        if (Protected.IsDriveRoot(r) || Protected.IsUserArea(r) || Protected.ContainsUserArea(r) || Protected.IsCleanForbidden(r))
        { res.Errors.Add(Loc.F("care.common.err.protected", r)); return res; }
        try { if ((File.GetAttributes(r) & FileAttributes.ReparsePoint) != 0) { res.Errors.Add(Loc.F("care.common.err.link", r)); return res; } }
        catch { return res; }
#if MAC
        // a disk or server can be connected anywhere, also inside a cache folder; its files are not a cache
        if (MacNative.IsMountPoint(r)) { res.Errors.Add(Loc.F("care.common.err.protected", r)); return res; }
        long volume = MacNative.Device(r);
#endif

        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(r);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = stack.Pop();
            if (d != r) dirs.Add(d);
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(d).ToList(); }
            catch { res.Skipped++; continue; }
            foreach (var e in entries)
            {
                FileAttributes a;
                try { a = File.GetAttributes(e); } catch { res.Skipped++; continue; }
                if ((a & FileAttributes.Directory) != 0)
                {
                    if ((a & FileAttributes.ReparsePoint) != 0) { res.Skipped++; continue; } // don't follow links
                    if (Protected.IsUserArea(e)) { res.Skipped++; continue; }
#if MAC
                    if (MacNative.Device(e) != volume) { res.Skipped++; continue; }
#endif
                    stack.Push(e);
                    continue;
                }
                if ((a & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) { res.Skipped++; continue; }
                if (!IsInside(e, r) || Protected.IsUserArea(e) || Protected.IsPersonalFile(e)) { res.Skipped++; continue; }
                if (fileFilter != null && !fileFilter(e)) { res.Skipped++; continue; }
                long len; DateTime lw;
                try { var fi = new FileInfo(e); len = fi.Length; lw = fi.LastWriteTimeUtc; if (fi.CreationTimeUtc > lw) lw = fi.CreationTimeUtc; }
                catch { res.Skipped++; continue; }
                if (lw > olderThanUtc) { res.Skipped++; continue; }
                if (dryRun) { res.Files++; res.Bytes += len; continue; }
                try { File.Delete(e); res.Files++; res.Bytes += len; onDeleted?.Invoke(e); }
                catch { res.Skipped++; } // in use: skip
            }
        }
        if (!dryRun && removeEmptyDirs)
        {
            // remove subfolders left empty, deepest first (the root itself stays)
            foreach (var d in dirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (!IsInside(d, r) || Protected.MustNotDelete(d)) continue;
                    if (!Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d, false); res.Dirs++; }
                }
                catch { }
            }
        }
        return res;
    }

    /// <summary>Is the path really inside the root (no escaping via ..)?</summary>
    public static bool IsInside(string path, string root)
    {
        try
        {
            var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            return p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

#if MAC
    /// <summary>Name of a folder that is being deleted; one that is still there was left by an interrupted cleanup.</summary>
    public const string Doomed = ".tidy-delete-";

    /// <summary>
    /// PERMANENTLY deletes a tool's cache folder as one piece, or leaves it whole: a half-emptied cache (a git copy without its
    /// HEAD, a Gradle entry without its metadata) breaks the tool, so the read-only and personal-file rules of CleanFolder don't
    /// apply here. The caller passes known tool caches only. Nothing happens if anything in it is newer than
    /// <paramref name="olderThanUtc"/>, can't be read or is on another volume. Links are removed, never followed.
    /// </summary>
    public static CleanResult RemoveWhole(string dir, DateTime olderThanUtc, bool dryRun, CancellationToken ct, Action<string> onDeleted = null)
    {
        var res = new CleanResult();
        string r;
        try { r = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar); } catch { res.Errors.Add(Loc.F("care.common.err.invalid_path", dir)); return res; }
        if (!Directory.Exists(r)) return res;
        if (Protected.MustNotDelete(r) || Protected.IsCleanForbidden(r) || MacNative.IsMountPoint(r)) { res.Errors.Add(Loc.F("care.common.err.protected", r)); return res; }
        if ((new DirectoryInfo(r).Attributes & FileAttributes.ReparsePoint) != 0) { res.Errors.Add(Loc.F("care.common.err.link", r)); return res; }
        bool half = Path.GetFileName(r).StartsWith(Doomed, StringComparison.Ordinal);
        long volume = MacNative.Device(r);

        // false: leave the folder alone
        bool Count(string top, bool check, out long bytes, out int files)
        {
            bytes = 0; files = 0;
            var todo = new Stack<string>(); todo.Push(top);
            while (todo.TryPop(out var d))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var e in new DirectoryInfo(d).EnumerateFileSystemInfos())
                    {
                        if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (e is DirectoryInfo)
                        {
                            if (check && (Protected.IsUserArea(e.FullName) || MacNative.Device(e.FullName) != volume)) return false;
                            todo.Push(e.FullName); continue;
                        }
                        if (check && !half && (e.LastWriteTimeUtc > olderThanUtc || e.CreationTimeUtc > olderThanUtc)) return false;
                        bytes += ((FileInfo)e).Length; files++;
                    }
                }
                catch (Exception x) when (x is not OperationCanceledException) { if (check) return false; }
            }
            return true;
        }

        if (!Count(r, true, out var size, out var n)) { res.Skipped++; return res; }
        res.Bytes = size; res.Files = n;
        if (dryRun) return res;
        // first out of the tool's sight in one step, then deleted: whatever happens in between, the tool never sees half a cache
        var gone = half ? r : Path.Combine(Path.GetDirectoryName(r), Doomed + Guid.NewGuid().ToString("N")[..8]);
        if (!half) try { Directory.Move(r, gone); } catch { res.Bytes = 0; res.Files = 0; res.Skipped++; return res; }
        try { Directory.Delete(gone, true); }
        catch (Exception e) { res.Errors.Add(e.Message); Count(gone, false, out var left, out var leftFiles); res.Bytes = Math.Max(0, size - left); res.Files = Math.Max(0, n - leftFiles); }
        res.Dirs++; onDeleted?.Invoke(r);
        return res;
    }
#endif

#if !MAC
    /// <summary>Moves files/folders to the Recycle Bin (refuses protected ones). Returns the ones moved successfully.</summary>
    public static List<string> Recycle(System.Windows.Window owner, IEnumerable<string> paths, bool allowUserArea = false)
    {
        var ok = paths.Where(p => !Protected.IsSystemRoot(p) && !Protected.ContainsUserArea(p) && (allowUserArea || !Protected.IsUserArea(p)) && FileOps.Exists(p)).ToList();
        if (ok.Count == 0) return ok;
        FileOps.Delete(owner, ok, recycle: true, out _);
        return ok.Where(p => !FileOps.Exists(p)).ToList();
    }
#endif
}
