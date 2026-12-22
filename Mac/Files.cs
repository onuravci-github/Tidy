using System.Diagnostics;
using System.IO;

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
    public static async Task<(int exit, string output)> Tool(string exe, int timeoutMs, params string[] args)
    {
        if (!Mac) return (-1, "");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, ""); }
            return (p.ExitCode, await o + await e);
        }
        catch { return (-1, ""); }
    }

    /// <summary>
    /// Deletes one item: to the Trash, or for good. Null on success, otherwise the reason. macOS, the user folder, Library and
    /// whole disks are always refused, whatever was selected.
    /// </summary>
    public static string Delete(string path, bool trash)
    {
        if (!Path.IsPathFullyQualified(path) || Care.Protected.IsSystemRoot(path)) return Loc.T("mac.delete.protected");
        if (!Exists(path)) return null;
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

    /// <summary>Moves an item into a folder; never replaces something that is already there.</summary>
    public static async Task<string> Move(string path, string destDir)
    {
        if (Care.Protected.IsSystemRoot(path)) return Loc.T("mac.delete.protected");
        var dest = Path.Combine(destDir, Path.GetFileName(path));
        if (Exists(dest)) return Loc.F("mac.move.exists", Path.GetFileName(path));
        if (Mac) { var (exit, output) = await Tool("/bin/mv", 3600_000, "-n", path, dest); return exit == 0 ? null : output.Trim(); }
        try { if (Directory.Exists(path)) Directory.Move(path, dest); else File.Move(path, dest, false); return null; } catch (Exception e) { return e.Message; }
    }
}
