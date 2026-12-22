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
