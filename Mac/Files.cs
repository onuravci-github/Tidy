using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Tidy;

/// <summary>Opening, showing, moving and deleting files on a Mac.</summary>
public static class Files
{
    static readonly bool Mac = OperatingSystem.IsMacOS();
    static readonly string Demo = Environment.GetEnvironmentVariable("TIDY_DEMO");

    public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    static bool Run(string exe, params string[] args)
    {
        if (!Mac) return false;
        try { var psi = new ProcessStartInfo(exe) { UseShellExecute = false }; foreach (var a in args) psi.ArgumentList.Add(a); using var p = Process.Start(psi); return true; }
        catch (Exception e) { App.LogError(e); return false; }
    }

    public static void Open(string path) => Run("/usr/bin/open", "--", path);
    public static void OpenUrl(string url) => Run("/usr/bin/open", url);
    public static void Reveal(string path) => Run("/usr/bin/open", "-R", "--", path);
    public static void QuickLook(string path) => Run("/usr/bin/qlmanage", "-p", path);

    /// <summary>Runs a system tool and returns its output ("" if it can't run).</summary>
    public static Task<(int exit, string output)> Tool(string exe, int timeoutMs, params string[] args) => RunTool(exe, timeoutMs, default, args);

    // goes on on any thread: whoever waits for it, even the main thread, never waits for himself
    static async Task<(int exit, string output)> RunTool(string exe, int timeoutMs, CancellationToken ct, params string[] args)
    {
        if (!Mac) return (-1, "");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // wait until it is really gone: what it was writing may be cleaned up next
                try { p.Kill(true); await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
                return (-1, "");
            }
            return (p.ExitCode, await o.ConfigureAwait(false) + await e.ConfigureAwait(false));
        }
        catch { return (-1, ""); }
    }

    /// <summary>
    /// Deletes one item: to the Trash, or for good. Null on success, otherwise the reason. macOS, the user's main and cloud folders
    /// and whole disks are always refused, whatever was selected, and so is a folder with another disk or a server connected inside it.
    /// </summary>
    public static string Delete(string path, bool trash)
    {
        if (!Path.IsPathFullyQualified(path) || Care.Protected.IsSystemRoot(path)) return Loc.T("mac.delete.protected");
        if (!Exists(path)) return null;
        if (Connected(path, !trash) is string other) return Loc.F("mac.delete.othervolume", other);
        if (!Mac)
        {
            // development preview: only inside the demo folder
            if (string.IsNullOrEmpty(Demo) || !Path.GetFullPath(path).StartsWith(Path.GetFullPath(Demo) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return "demo folder only";
        }
        else if (trash)
        {
            var why = MacNative.Trash(path);
            return why ?? (Exists(path) ? Loc.T("main.delete.err.still") : null);
        }
        try
        {
            // a link is removed itself, never what it points to
            var a = File.GetAttributes(path);
            if ((a & FileAttributes.Directory) != 0 && (a & FileAttributes.ReparsePoint) == 0) Directory.Delete(path, true); else File.Delete(path);
            return null;
        }
        catch (UnauthorizedAccessException) { return Loc.T("main.delete.err.denied"); }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>
    /// Another disk or server connected at or inside this place: deleting would erase its files too. The system's list answers at
    /// once; before something is erased for good (<paramref name="walk"/>), every folder is checked as well.
    /// </summary>
    static string Connected(string path, bool walk, CancellationToken ct = default) => MacDisks.ConnectedIn(path) ?? (walk ? MacNative.OtherVolumeIn(path, ct) : null);

    public static bool IsLink(string path) { try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch { return false; } }
    static bool IsLink(FileSystemInfo f) => (f.Attributes & FileAttributes.ReparsePoint) != 0;
    static string Text(Exception e) => e is UnauthorizedAccessException ? Loc.T("main.delete.err.denied") : string.IsNullOrWhiteSpace(e.Message) ? e.GetType().Name : e.Message;

    /// <summary>
    /// Moves an app to the Trash. Apps from the App Store and from many installers belong to the system account. Only Finder can
    /// move those, after asking for a password, so it is asked to when macOS refuses Tidy for that reason.
    /// </summary>
    public static async Task<string> TrashApp(string path)
    {
        if (!Mac) return Delete(path, true);
        if (!Path.IsPathFullyQualified(path) || Care.Protected.IsSystemRoot(path)) return Loc.T("mac.delete.protected");
        if (Connected(path, false) is string other) return Loc.F("mac.delete.othervolume", other);
        var (why, denied) = await Task.Run(() => { var w = MacNative.Trash(path, out var d); return (w, d); });
        // not for a link: Finder would be given the app it points to
        if (why != null && denied && !IsLink(new DirectoryInfo(path))) why = await TrashWithFinder(path);
        return why ?? (Exists(path) ? Loc.T("main.delete.err.still") : null);
    }

    static async Task<string> TrashWithFinder(string path)
    {
        // the path is an argument, never part of the script. Finder's password window waits for the user, so the usual two minutes are too short
        var (exit, output) = await Tool("/usr/bin/osascript", 660_000, "-e", "on run argv", "-e", "set theApp to POSIX file (item 1 of argv) as alias", "-e", "with timeout of 600 seconds",
            "-e", "tell application \"Finder\" to delete theApp", "-e", "end timeout", "-e", "end run", path);
        if (exit == 0) return null;
        if (output.Contains("(-128)")) return Loc.T("main.delete.err.cancelled");
        return Loc.T(output.Contains("(-1743)") ? "mac.apps.finder" : "main.delete.err.denied");   // -1743: Tidy may not ask Finder
    }

    /// <summary>
    /// Moves an item into a folder; never replaces something that is already there. Null on success, otherwise the reason. Takes as
    /// long as it needs; cancelling leaves the original untouched.
    /// </summary>
    public static async Task<string> Move(string path, string destDir, CancellationToken ct = default)
    {
        if (Care.Protected.IsSystemRoot(path)) return Loc.T("mac.delete.protected");
        var dest = Path.Combine(destDir, Path.GetFileName(path));
        if (Exists(dest)) return Loc.F("mac.move.exists", Path.GetFileName(path));
        try
        {
            if (Mac) return await Task.Run(() => MoveMac(path, destDir, dest, ct));
            if (Directory.Exists(path)) Directory.Move(path, dest); else File.Move(path, dest, false);
            return null;
        }
        catch (OperationCanceledException) { return Loc.T("main.delete.err.cancelled"); }
        catch (Exception e) { return Text(e); }
    }

    static async Task<string> MoveMac(string path, string destDir, string dest, CancellationToken ct)
    {
        string Why(int err) => err switch
        {
            MacNative.EEXIST => Loc.F("mac.move.exists", Path.GetFileName(path)),
            MacNative.EPERM or MacNative.EACCES => Loc.T("main.delete.err.denied"),
            _ => Marshal.GetPInvokeErrorMessage(err) is { Length: > 0 } m ? m : Loc.T("mac.move.failed"),
        };
        ct.ThrowIfCancellationRequested();
        if (MacDisks.ConnectedIn(path) is string inside) return Loc.F("mac.delete.othervolume", inside);
        int e = MacNative.Rename(path, dest);
        if (e == 0) return null;
        if (e != MacNative.EXDEV) return Why(e);

        // to another disk: copy under a temporary name, compare, give it its name, and only then remove the original
        if (Connected(path, true, ct) is string other) return Loc.F("mac.delete.othervolume", other);
        var hold = Path.Combine(destDir, HoldName + Guid.NewGuid().ToString("N")[..8]); var copy = Path.Combine(hold, Path.GetFileName(path));
        string why;
        // written down first: if Tidy is ended in the middle, the next start removes the half copy
        _hold = hold; MacState.Now.Move(hold, true);
        try
        {
            Directory.CreateDirectory(hold);
            var started = DateTime.UtcNow;
            var (exit, output) = await RunTool("/bin/cp", Timeout.Infinite, ct, "-PRp", "--", path, copy);   // what mv does as well
            ct.ThrowIfCancellationRequested();
            if (exit != 0) why = Short(output) ?? Loc.T("mac.move.failed");
            else if (!SameTree(path, copy, started, ct)) why = Loc.T("mac.move.changed");
            else why = (e = MacNative.Rename(copy, dest)) == 0 ? null : Why(e);
        }
        catch (OperationCanceledException) { why = Loc.T("main.delete.err.cancelled"); }
        catch (Exception x) { why = Text(x); }
        if (why != null)
        {
            try { if (Directory.Exists(hold)) Directory.Delete(hold, true); MacState.Now.Move(hold, false); } catch { why += "\n" + Loc.F("mac.move.partial", hold); }
            _hold = null; return why;
        }
        try { Directory.Delete(hold, false); MacState.Now.Move(hold, false); } catch { }
        _hold = null;
        try { FileSystemInfo f = new FileInfo(path); if (!IsLink(f) && Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); return null; }
        catch { return Loc.F("mac.move.source", dest); }
    }

    const string HoldName = ".tidy-move-";
    static volatile string _hold;   // of the move that runs now

    /// <summary>
    /// Removes the half copies of moves during which Tidy was ended by force. Only the folders Tidy wrote down itself; the originals
    /// never were in there. One on a disk that isn't connected waits. Returns those that couldn't be removed.
    /// </summary>
    public static List<string> CleanMoves()
    {
        var left = new List<string>();
        foreach (var hold in MacState.Now.MovesNow())
        {
            if (hold == _hold) continue;
            var name = Path.GetFileName(hold);
            bool ours = Path.IsPathFullyQualified(hold) && name.Length == HoldName.Length + 8 && name.StartsWith(HoldName, StringComparison.Ordinal) && name[HoldName.Length..].All(char.IsAsciiHexDigit);
            if (ours && !Directory.Exists(Path.GetDirectoryName(hold))) continue;
            // the copying program can still be running for a moment; without its folder it gives up
            for (int i = 0; ours && i < 5 && Directory.Exists(hold) && !IsLink(hold) && MacDisks.ConnectedIn(hold) == null; i++)
            {
                if (i > 0) Thread.Sleep(1000);
                try { Directory.Delete(hold, true); } catch { }
            }
            if (ours && Directory.Exists(hold) && !IsLink(hold)) left.Add(hold); else MacState.Now.Move(hold, false);
        }
        return left;
    }

    /// <summary>The first lines of a tool's error text; null if it said nothing.</summary>
    static string Short(string output)
    {
        var l = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(3).Select(x => x.Length > 200 ? x[..200] + "…" : x).ToList();
        return l.Count == 0 ? null : string.Join("\n", l);
    }

    /// <summary>Is everything of the original in the copy, with the same kind and size, and was nothing changed since copying started?</summary>
    public static bool SameTree(string original, string copy, DateTime startedUtc, CancellationToken ct)
    {
        var todo = new Stack<(FileSystemInfo src, string dst)>();
        FileSystemInfo first = new FileInfo(original);
        todo.Push((!IsLink(first) && Directory.Exists(original) ? new DirectoryInfo(original) : first, copy));
        while (todo.TryPop(out var x))
        {
            ct.ThrowIfCancellationRequested();
            var (src, dst) = x;
            if (IsLink(src)) { if (new FileInfo(dst).LinkTarget != src.LinkTarget) return false; continue; }
            if (src is FileInfo f)
            {
                var c = new FileInfo(dst);
                if (!c.Exists || IsLink(c) || c.Length != f.Length || f.LastWriteTimeUtc > startedUtc && f.LastWriteTimeUtc <= DateTime.UtcNow) return false;
                continue;
            }
            if (!Directory.Exists(dst)) return false;
            var names = new List<string>();
            foreach (var e in ((DirectoryInfo)src).EnumerateFileSystemInfos()) { names.Add(e.Name); todo.Push((e, Path.Combine(dst, e.Name))); }
            // "Report" and "report" can be two files; on a disk that doesn't tell them apart, one would have replaced the other
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Count && names.Except(Directory.EnumerateFileSystemEntries(dst).Select(Path.GetFileName), StringComparer.Ordinal).Any()) return false;
        }
        return true;
    }
}
