using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Creaps.Updates;

namespace Tidy;

/// <summary>
/// Updates from the same GitHub releases as the Windows app. A release that has no Mac file yet is simply not offered.
/// The new version is checked with SHA-256, swapped in after Tidy has closed, and opened again.
/// </summary>
public static class MacUpdate
{
    const string Repo = "onuravci-github/Tidy";
    public static string Version => typeof(MacUpdate).Assembly.GetName().Version.ToString(3);
    static string Arch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    /// <summary>"/Applications/Tidy.app", or null when not running from an installed app package.</summary>
    static string Bundle { get { var b = AppContext.BaseDirectory; int i = b.IndexOf(".app/", StringComparison.Ordinal); return LoginItem.Installed && i > 0 ? b[..(i + 4)] : null; } }
    public static bool CanUpdate => Bundle != null;
    static bool _busy;

    public static async Task Check(Settings s, bool manual, Action<string> report = null)
    {
        if (_busy || !CanUpdate || !manual && !UpdateCheck.ShouldCheckAutomatically(s.LastUpdateCheckUtc, s.CheckForUpdatesAutomatically)) return;
        _busy = true;
        try
        {
            report?.Invoke(Loc.T("update.checking"));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Creaps-Tidy/" + Version);
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
            s.LastUpdateCheckUtc = DateTime.UtcNow; s.Save();
            var v = doc.RootElement.GetProperty("tag_name").GetString().TrimStart('v');
            var name = $"Tidy-{v}-Mac-{Arch}.zip";
            string Url(string n) => doc.RootElement.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == n).Select(a => a.GetProperty("browser_download_url").GetString()).FirstOrDefault();
            string zipUrl = Url(name), shaUrl = Url(name + ".sha256");
            bool newer = zipUrl != null && shaUrl != null && UpdateCheck.BelongsToRepo(zipUrl, Repo) && UpdateCheck.BelongsToRepo(shaUrl, Repo) && UpdateCheck.CompareVersions(v, Version) > 0;
            if (!newer) { report?.Invoke(Loc.T("update.uptodate")); return; }
            report?.Invoke(Loc.F("update.ready", AppPaths.Name, v));
            if (!manual && (v == s.SkippedVersion || !App.Main.IsVisible)) return;
            if (!await App.Main.Ask(Loc.F("update.ready", AppPaths.Name, v), Loc.T("mac.update.text"), Loc.T("update.update"), detail: Notes(doc.RootElement.GetProperty("body").GetString()), cancel: Loc.T(manual ? "update.later" : "update.skip")))
            { if (!manual) { s.SkippedVersion = v; s.Save(); } return; }
            report?.Invoke(Loc.F("update.starting", v));
            await Install(http, zipUrl, shaUrl, name);
        }
        catch (Exception e) { App.LogError(e); report?.Invoke(Loc.T("update.failed")); }
        finally { _busy = false; }
    }

    static string Notes(string body)
    {
        body = (body ?? "").Replace("\r\n", "\n"); int i = body.IndexOf("## Türkçe", StringComparison.Ordinal);
        return i < 0 ? body.Trim() : Loc.IsTr ? body[(i + 9)..].Trim() : body[..i].Trim();
    }

    static async Task Install(HttpClient http, string zipUrl, string shaUrl, string name)
    {
        http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var dir = Directory.CreateTempSubdirectory("tidy-update-").FullName;
        var zip = Path.Combine(dir, name);
        await using (var f = File.Create(zip)) await (await http.GetStreamAsync(zipUrl)).CopyToAsync(f);
        var want = UpdateCheck.ExpectedHash(await http.GetStringAsync(shaUrl), name);
        if (want == null || want != UpdateCheck.HexSha256(zip)) throw new InvalidDataException("SHA-256 mismatch");
        var (exit, output) = await Files.Tool("/usr/bin/ditto", 120_000, "-x", "-k", zip, dir);
        var fresh = Path.Combine(dir, "Tidy.app");
        if (exit != 0 || !File.Exists(Path.Combine(fresh, "Contents/MacOS/Tidy"))) throw new InvalidDataException("Bad update package: " + output);
        // paths are passed as arguments, never put into the script text; the old version comes back if the copy fails
        const string script = "while kill -0 \"$1\" 2>/dev/null; do sleep 0.2; done; mv \"$2\" \"$3.old\" && { ditto \"$3\" \"$2\" || { rm -rf \"$2\"; mv \"$3.old\" \"$2\"; }; }; open \"$2\"; rm -rf \"$4\"";
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var a in new[] { "-c", script, "tidy-update", Environment.ProcessId.ToString(), Bundle, fresh, dir }) psi.ArgumentList.Add(a);
        Process.Start(psi);
        App.Quit();
    }
}
