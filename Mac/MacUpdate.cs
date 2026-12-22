using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Creaps.Updates;

namespace Tidy;

/// <summary>What only the Mac version has to remember (mac-state.json, next to the shared settings).</summary>
public sealed class MacState
{
    /// <summary>"Start at login" was switched on once by itself, or the user has decided.</summary>
    public bool LoginDefaultDone { get; set; }
    /// <summary>The version that ran last, and whether it had Full Disk Access.</summary>
    public string Version { get; set; }
    public bool FullAccess { get; set; }
    /// <summary>An update made macOS forget the access; the user hasn't been told yet.</summary>
    public bool AccessLost { get; set; }
    /// <summary>The version being installed; still set and still newer at the next start = it didn't work.</summary>
    public string Updating { get; set; }
    /// <summary>Hidden folders with the half copies of moves that are running or never ended (Files.CleanMoves).</summary>
    public List<string> Moves { get; set; } = new();

    readonly object _lock = new();   // moves run in the background
    /// <summary>Remembers such a folder, or forgets it.</summary>
    public void Move(string hold, bool on) { lock (_lock) { Moves.Remove(hold); if (on) Moves.Add(hold); Save(); } }
    public string[] MovesNow() { lock (_lock) return Moves.ToArray(); }

    /// <summary>Tests keep their own file.</summary>
    public static string OverridePath;
    static string FilePath => OverridePath ?? Path.Combine(Settings.Dir, "mac-state.json");
    public static readonly MacState Now = Load();

    static MacState Load() { try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<MacState>(File.ReadAllText(FilePath)) ?? new(); } catch { } return new(); }
    public void Save() { try { lock (_lock) { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)); File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); } } catch (Exception e) { App.LogError(e); } }
}

/// <summary>
/// Updates from the same GitHub releases as the Windows app. A release that has no Mac file yet is simply not offered.
/// The new version is checked with SHA-256, swapped in after Tidy has closed, and opened again.
/// </summary>
public static class MacUpdate
{
    const string Repo = "onuravci-github/Tidy";
    const string Page = "https://github.com/" + Repo + "/releases/latest";
    public static string Version => typeof(MacUpdate).Assembly.GetName().Version.ToString(3);
    static string Arch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    /// <summary>"/Applications/Tidy.app", or null when not running from an installed app package.</summary>
    static string Bundle { get { var b = AppContext.BaseDirectory; int i = b.IndexOf(".app/", StringComparison.Ordinal); return LoginItem.Installed && i > 0 ? b[..(i + 4)] : null; } }
    public static bool CanUpdate => Bundle != null;
    /// <summary>What the update helper had to say.</summary>
    static string Log => Path.Combine(Settings.Dir, "update.log");

    sealed record Found(string Version, string Notes, string ZipUrl, string ShaUrl, string Name);
    static bool _busy;
    static Found _pending;     // found while the window was hidden or a move was running
    static string _failed;     // this version should have been installed before this start

    // ---------- checking ----------

    /// <summary>Returns the answer as text, or null when there is nothing (more) to say because a question was shown or kept for later.</summary>
    public static async Task<string> Check(Settings s, bool manual, Action<string> report = null)
    {
        string Say(string t) { report?.Invoke(t); return t; }
        if (!CanUpdate) return manual ? Say(Loc.T("mac.update.move")) : null;
        if (_busy || !manual && !UpdateCheck.ShouldCheckAutomatically(s.LastUpdateCheckUtc, s.CheckForUpdatesAutomatically)) return null;
        _busy = true;
        try
        {
            Say(Loc.T("update.checking"));
            var f = await Find();
            s.LastUpdateCheckUtc = DateTime.UtcNow; s.Save();
            _pending = null;
            if (f == null) return Say(Loc.T("update.uptodate"));
            Say(Loc.F("update.ready", AppPaths.Name, f.Version));
            if (!manual && f.Version == s.SkippedVersion) return null;
            // started at login, no window: ask when the user opens it (App.CheckPendingUpdate). During a move: when that has ended
            if (!manual && (!App.Main.IsVisible || App.Main.Moving)) { _pending = f; return null; }
            await Offer(s, f, manual, report);
            return null;
        }
        catch (Exception e)
        {
            // being offline is normal for the check that runs by itself
            if (manual || e is not (HttpRequestException or OperationCanceledException)) App.LogError(e);
            return Say(Loc.T("update.failed"));
        }
        finally { _busy = false; }
    }

    static HttpClient Web()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Creaps-Tidy/" + Version);
        return http;
    }

    /// <summary>The latest release if it is newer and has a file for this Mac, otherwise null.</summary>
    static async Task<Found> Find()
    {
        using var http = Web();
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        var r = doc.RootElement;
        var v = r.GetProperty("tag_name").GetString().TrimStart('v');
        var name = $"Tidy-{v}-Mac-{Arch}.zip";
        string Url(string n) => r.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == n).Select(a => a.GetProperty("browser_download_url").GetString()).FirstOrDefault();
        string zip = Url(name), sha = Url(name + ".sha256");
        bool newer = zip != null && sha != null && UpdateCheck.BelongsToRepo(zip, Repo) && UpdateCheck.BelongsToRepo(sha, Repo) && UpdateCheck.CompareVersions(v, Version) > 0;
        return newer ? new Found(v, Notes(r.GetProperty("body").GetString()), zip, sha, name) : null;
    }

    static string Notes(string body)
    {
        body = (body ?? "").Replace("\r\n", "\n"); int i = body.IndexOf("## Türkçe", StringComparison.Ordinal);
        return i < 0 ? body.Trim() : Loc.IsTr ? body[(i + 9)..].Trim() : body[..i].Trim();
    }

    static async Task Offer(Settings s, Found f, bool manual, Action<string> report)
    {
        // a standard user can't replace an app an administrator installed: say so before downloading anything
        bool can = MacNative.CanWrite(Bundle) && MacNative.CanWrite(Path.GetDirectoryName(Bundle));
        bool yes = await App.Main.Ask(Loc.F("update.ready", AppPaths.Name, f.Version), Loc.T(can ? "mac.update.text" : "mac.update.norights"), Loc.T(can ? "update.update" : "mac.update.page"), detail: f.Notes, cancel: Loc.T(manual ? "update.later" : "update.skip"));
        if (!yes || !can) { if (yes || !manual) { s.SkippedVersion = f.Version; s.Save(); } if (yes) Files.OpenUrl(Page); return; }
        report ??= App.Main.SetStatus;
        report(Loc.F("update.starting", f.Version));
        try { await Install(f, report); }
        catch (Exception e) { App.LogError(e); report(Loc.T("mac.update.failed.title")); await TellFailed(e.Message); }
    }

    static async Task TellFailed(string why)
    {
        if (await App.Main.Ask(Loc.T("mac.update.failed.title"), Loc.T("mac.update.failed.text"), Loc.T("mac.update.page"), detail: why, cancel: Loc.T("update.later"))) Files.OpenUrl(Page);
    }

    // ---------- installing ----------

    // $1 Tidy's process, $2 the installed app, $3 the new app, $4 the download folder, $5 the log. Paths are arguments, never part of this text.
    // The copy is made next to the old version first, so the change itself is two renames; if anything fails, the old version stays or comes back.
    const string Swap = """
        (: >"$5") 2>/dev/null && exec >"$5" 2>&1
        n=0
        while kill -0 "$1" 2>/dev/null; do
          n=$((n+1)); if [ $n -gt 300 ]; then echo "Tidy did not close"; rm -rf "$4"; exit 1; fi
          sleep 0.2
        done
        rm -rf "$2.new" "$2.old"
        if [ -e "$2.new" ] || [ -e "$2.old" ]; then echo "files of an earlier update are in the way"
        elif /usr/bin/ditto "$3" "$2.new" && mv "$2" "$2.old"; then
          if mv "$2.new" "$2"; then rm -rf "$2.old"; else mv "$2.old" "$2"; fi
        fi
        rm -rf "$2.new" "$4"
        /usr/bin/open "$2" || { sleep 2; /usr/bin/open "$2"; }
        """;

    static async Task Install(Found f, Action<string> report)
    {
        var dir = Directory.CreateTempSubdirectory("tidy-update-").FullName;
        var st = MacState.Now;
        try
        {
            var fresh = await Task.Run(() => Download(f, dir));
            // Tidy has to close now, and that would cut off a move that is still copying
            if (App.Main.Moving) { report(Loc.T("mac.update.aftermove")); while (App.Main.Moving) await Task.Delay(500); }
            st.Updating = f.Version; st.FullAccess |= MacDisks.FullAccess; st.Save();
            MacNative.SpawnDetached("/bin/sh", "-c", Swap.Replace("\r", ""), "tidy-update", Environment.ProcessId.ToString(), Bundle, fresh, dir, Log);
        }
        catch
        {
            st.Updating = null; st.Save();
            try { Directory.Delete(dir, true); } catch { }
            throw;
        }
        App.Quit();
    }

    /// <summary>Downloads, checks and unpacks the new version. Returns the path of the new Tidy.app.</summary>
    static async Task<string> Download(Found f, string dir)
    {
        using var http = Web();
        var zip = Path.Combine(dir, f.Name);
        // HttpClient's own limit ends when the headers arrive. This one starts again with every piece: slow is fine, silent is not
        var quiet = TimeSpan.FromSeconds(60);
        using var stalled = new CancellationTokenSource(quiet);
        await using (var from = await http.GetStreamAsync(f.ZipUrl, stalled.Token))
        await using (var to = File.Create(zip))
        {
            var buffer = new byte[1 << 16]; int n;
            while ((n = await from.ReadAsync(buffer, stalled.Token)) > 0) { await to.WriteAsync(buffer.AsMemory(0, n)); stalled.CancelAfter(quiet); }
        }
        var want = UpdateCheck.ExpectedHash(await http.GetStringAsync(f.ShaUrl), f.Name);
        if (want == null || want != UpdateCheck.HexSha256(zip)) throw new InvalidDataException("SHA-256 mismatch");
        var (exit, output) = await Files.Tool("/usr/bin/ditto", 120_000, "-x", "-k", zip, dir);
        var fresh = Path.Combine(dir, "Tidy.app");
        if (exit != 0 || !File.Exists(Path.Combine(fresh, "Contents/MacOS/Tidy"))) throw new InvalidDataException("Bad update package: " + output);
        return fresh;
    }

    // ---------- after an update ----------

    /// <summary>Compares this start with the last one: did the update arrive, and did macOS keep the disk access?</summary>
    public static void AtStart()
    {
        var st = MacState.Now;
        if (st.Updating != null) { if (UpdateCheck.CompareVersions(Version, st.Updating) < 0) _failed = st.Updating; else st.Updating = null; }
        // without an Apple certificate every build is a new app to macOS: the access is gone although its switch still looks on
        if (MacDisks.FullAccess) { st.FullAccess = true; st.AccessLost = false; }
        else if (st.FullAccess) { st.AccessLost = st.Version != Version; st.FullAccess = false; }
        st.Version = Version; st.Save();
    }

    /// <summary>Shows what had to wait for a visible window: a failed update, lost disk access, a new version. Each one once.</summary>
    public static async Task ShowPending(Settings s)
    {
        if (_busy || App.Main is not { IsVisible: true }) return;
        var st = MacState.Now;
        _busy = true;
        try
        {
            if (_failed != null)
            {
                // not offered by itself again: it would only fail the same way
                s.SkippedVersion = _failed; s.Save(); _failed = null; st.Updating = null; st.Save();
                string why = null; try { why = File.ReadAllText(Log).Trim(); } catch { }
                await TellFailed(why);
            }
            if (st.AccessLost)
            {
                st.AccessLost = false; st.Save();
                if (!MacDisks.FullAccess && await App.Main.Ask(Loc.T("mac.access.lost.title"), Loc.T("mac.access.lost.text"), Loc.T("mac.access.open"), cancel: Loc.T("mac.access.later"))) Files.OpenUrl(MacDisks.FullAccessSettings);
            }
            if (_pending is Found f && !App.Main.Moving) { _pending = null; if (f.Version != s.SkippedVersion) await Offer(s, f, false, null); }
        }
        catch (Exception e) { App.LogError(e); }
        finally { _busy = false; }
    }
}
