using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Tidy.Care;

/// <summary>One icon in the Dock's settings. Path is null if its address can't be read with certainty.</summary>
public sealed record DockIcon(int List, int Index, string Name, string Path, string Id);

public enum DockResult { NoIcon, Removed, ByHand }

/// <summary>
/// Takes the icons of removed apps out of the Dock: the Dock keeps them, with a question mark, when an app is deleted. Which icon goes
/// is decided here from a text copy of the settings; the settings themselves are changed by the system (MacNative.EditDock).
/// </summary>
public static class MacDock
{
    /// <summary>Apps, files and folders next to the Trash, and "recent apps".</summary>
    internal static readonly string[] Keys = { "persistent-apps", "persistent-others", "recent-apps" };
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // ---------- reading ----------

    /// <summary>The file and app icons of one list. Folders, spacers, web addresses and anything unknown are passed over. Throws if this isn't such a list.</summary>
    internal static List<DockIcon> Read(int list, string xml)
    {
        using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var array = XDocument.Load(r).Root?.Elements().SingleOrDefault();
        if (array?.Name != "array") throw new InvalidDataException("not a list");
        var l = new List<DockIcon>(); int i = -1;
        foreach (var e in array.Elements())
        {
            i++;
            if (e.Name != "dict" || Text(e, "tile-type") != "file-tile" || Value(e, "tile-data") is not { } data || data.Name != "dict") continue;
            var file = Value(data, "file-data"); var path = file?.Name == "dict" ? PathOf(Text(file, "_CFURLString"), Value(file, "_CFURLStringType")?.Value) : null;
            var name = Text(data, "file-label"); if (string.IsNullOrWhiteSpace(name)) name = path == null ? "" : System.IO.Path.GetFileNameWithoutExtension(path);
            l.Add(new DockIcon(list, i, name, path, Text(data, "bundle-identifier") ?? ""));
        }
        return l;
    }

    static XElement Value(XElement dict, string key) => dict.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().FirstOrDefault();
    static string Text(XElement dict, string key) => Value(dict, key) is { } v && v.Name == "string" ? v.Value : null;

    /// <summary>
    /// The place an address leads to: "file:///Applications/My%20App.app/" (kind 15) or a plain path (kind 0), without the last slash and
    /// with composed accents. Null for servers, file numbers and everything that isn't perfectly clear.
    /// </summary>
    internal static string PathOf(string url, string kind)
    {
        if (string.IsNullOrEmpty(url)) return null;
        string p;
        if (kind == "0") p = url;
        else if (kind == "15" && url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            p = url[7..]; if (p.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase)) p = p[9..];
            if (p.IndexOfAny(new[] { '?', '#' }) >= 0) return null;
            var bytes = new List<byte>(p.Length);
            for (int i = 0; i < p.Length; i++)
            {
                if (p[i] != '%') { bytes.AddRange(Encoding.UTF8.GetBytes(char.IsSurrogatePair(p, i) ? p.Substring(i++, 2) : p.Substring(i, 1))); continue; }
                if (i + 2 >= p.Length || !char.IsAsciiHexDigit(p[i + 1]) || !char.IsAsciiHexDigit(p[i + 2])) return null;
                bytes.Add(Convert.ToByte(p.Substring(i + 1, 2), 16)); i += 2;
            }
            try { p = new UTF8Encoding(false, true).GetString(bytes.ToArray()); } catch (ArgumentException) { return null; }
        }
        else return null;
        if (p.EndsWith('/')) p = p[..^1];
        if (!p.StartsWith('/') || p.Contains('\0') || p.StartsWith("/.file/", StringComparison.Ordinal) || p[1..].Split('/').Any(x => x is "" or "." or "..")) return null;
        return Plain(p);
    }

    static string Plain(string path) { try { return MacDisks.Visible(path).Normalize(NormalizationForm.FormC); } catch (ArgumentException) { return path; } }

    // ---------- deciding ----------

    /// <summary>Which entries of the lists go. Null: something isn't clear, so nothing may be changed.</summary>
    /// <param name="lists">One text per list, null for a list that isn't there.</param>
    /// <param name="goes">Null means: can't tell.</param>
    internal static int[][] Plan(string[] lists, Func<DockIcon, bool?> goes)
    {
        try
        {
            var plan = new int[lists.Length][];
            for (int i = 0; i < lists.Length; i++)
            {
                var hit = new List<int>();
                foreach (var icon in lists[i] == null ? new() : Read(i, lists[i])) { var g = goes(icon); if (g == null) return null; if (g == true) hit.Add(icon.Index); }
                plan[i] = hit.ToArray();
            }
            return plan;
        }
        catch (Exception e) when (e is XmlException or InvalidDataException or InvalidOperationException) { App.LogError(e); return null; }
    }

    /// <summary>Is this the icon of the app that was removed? Another copy of the same app at another place isn't.</summary>
    internal static bool? BelongsTo(DockIcon i, string app, string id, string home)
    {
        bool sameId = id.Length > 0 && i.Id.Equals(id, StringComparison.OrdinalIgnoreCase);
        if (i.Path == null) return sameId ? null : false;
        app = Plain(app.TrimEnd('/'));
        // the Dock follows an app that is moved, so its icon may already lead into the Trash. If the name is taken there, macOS adds the time: "Rider 14.22.01.app"
        string there = System.IO.Path.GetFileName(i.Path), was = System.IO.Path.GetFileName(app);
        return i.Path == app || sameId && InTrash(i.Path, home) && (there == was || there.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && there.StartsWith(System.IO.Path.GetFileNameWithoutExtension(was) + " ", StringComparison.Ordinal));
    }

    static bool InTrash(string path, string home) => path.StartsWith(Plain(home) + "/.Trash/", StringComparison.Ordinal);

    /// <summary>
    /// Is the app of this icon certainly not there any more? Only for the Applications folder and the user's own folder: every folder on the
    /// way has to be readable and really lack the next name. Other disks, servers, cloud folders and Apple's apps are never judged.
    /// </summary>
    /// <param name="names">The names in a folder; null if it can't be read, is a link or belongs to another disk.</param>
    internal static bool IsGone(DockIcon i, string home, Func<string, IReadOnlyCollection<string>> names)
    {
        home = Plain(home); var p = i.Path;
        if (p == null || !p.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || i.Id.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)) return false;
        if (InTrash(p, home)) return true;
        const string Apps = "/Applications"; var dir = p.StartsWith(Apps + "/", StringComparison.Ordinal) ? Apps : p.StartsWith(home + "/", StringComparison.Ordinal) ? home : null;
        if (dir == null || new[] { "/Library/Mobile Documents/", "/Library/CloudStorage/" }.Any(c => p.StartsWith(home + c, StringComparison.OrdinalIgnoreCase))) return false;
        foreach (var part in p[(dir.Length + 1)..].Split('/'))
        {
            var there = names(dir);
            // an empty folder can be the place of a disk that isn't connected now
            if (there == null || there.Count == 0 && dir != Apps && dir != home + Apps) return false;
            if (!there.Any(n => Plain(n).Equals(part, StringComparison.OrdinalIgnoreCase))) return true;
            dir += "/" + part;
        }
        return false;
    }

    static IReadOnlyCollection<string> Names(string dir)
    {
        try { return Files.IsLink(dir) || MacDisks.Mounts().Contains(dir) ? null : Directory.EnumerateFileSystemEntries(dir).Select(System.IO.Path.GetFileName).ToList(); }
        catch { return null; }
    }

    static bool Gone(DockIcon i) => IsGone(i, Home, Names) && (InTrash(i.Path, Home) || !Files.Exists(i.Path));

    // ---------- doing ----------

#if LOCAL_TESTS
    public static List<DockIcon> GoneForTest;
#endif

    /// <summary>Icons whose app no longer exists. Not the recent apps: they may be hidden, and the Dock drops them itself.</summary>
    public static Task<List<DockIcon>> Gone() => Task.Run(() =>
    {
#if LOCAL_TESTS
        if (GoneForTest != null) return GoneForTest;
#endif
        var l = new List<DockIcon>();
        // only read: nothing is marked to go
        MacNative.EditDock(Keys, lists => Plan(lists, i => { if (i.List != 2 && Gone(i) && !l.Any(x => x.Path == i.Path)) l.Add(i); return false; }));
        return l;
    });

    /// <summary>After the app was moved to the Trash.</summary>
    public static Task<DockResult> Remove(string app, string id) => Task.Run(async () => Files.Exists(app) ? DockResult.NoIcon : await Change(i => BelongsTo(i, app, id, Home)));

    /// <summary>The icons the user saw in the list, as far as their apps are still gone.</summary>
    public static Task<DockResult> RemoveGone(IReadOnlyList<DockIcon> shown) => Task.Run(() => Change(i => i.Path != null && shown.Any(s => s.Path == i.Path) && Gone(i)));

    static async Task<DockResult> Change(Func<DockIcon, bool?> goes)
    {
        if (!OperatingSystem.IsMacOS()) return DockResult.NoIcon;
        try
        {
            var changed = MacNative.EditDock(Keys, l => Plan(l, goes));
            if (changed != true) return changed == null ? DockResult.ByHand : DockResult.NoIcon;
            // the Dock reads its settings only when it starts; macOS opens it again at once
            var (exit, _) = await Files.Tool("/usr/bin/killall", 10_000, "Dock");
            if (exit != 0) return DockResult.ByHand;
            await Task.Delay(1500);
            bool back = false; MacNative.EditDock(Keys, l => Plan(l, i => { back |= goes(i) != false; return false; }));
            return back ? DockResult.ByHand : DockResult.Removed;
        }
        catch (Exception e) { App.LogError(e); return DockResult.ByHand; }
    }
}
