using System.IO;

namespace Tidy;

/// <summary>Which disks a Mac shows, and which system folders the scanner leaves out.</summary>
public static class MacDisks
{
    const string DataVolume = "/System/Volumes/Data";

    // other volumes and the system's own views of the same disk: scanning them from "/" would count everything twice
    static readonly HashSet<string> NotEntered = new(StringComparer.Ordinal) { "/Volumes", "/System/Volumes", "/dev", "/net", "/home", "/Network", "/.vol", "/.file", "/.nofollow", "/.resolve" };

    public static void Setup()
    {
        if (!OperatingSystem.IsMacOS()) return;
        MountSet();
        Scanner.SkipDir = p => NotEntered.Contains(p) || MountSet().Contains(p);
        Scanner.DiskSize = MacNative.SizeOnDisk;
    }

    /// <summary>
    /// Where disks and servers are connected right now ("/Volumes/USB", "/Users/x/OrbStack"). They can be anywhere, not only under
    /// /Volumes. Comes from the system's own list, so no server is contacted; .NET's list, which does ask them, is only the reserve.
    /// </summary>
    public static string[] Mounts()
    {
        if (!OperatingSystem.IsMacOS()) return Array.Empty<string>();
        try { return (MacNative.MountPoints() ?? DriveInfo.GetDrives().Select(d => d.Name)).Select(d => Visible(d.TrimEnd('/'))).Where(m => m.Length > 0).Distinct().ToArray(); } catch { return Array.Empty<string>(); }
    }

    // the scanner asks once per folder, so the list is kept for a few seconds
    static volatile HashSet<string> _mounts = new(); static long _mountsRead = -60_000;
    static HashSet<string> MountSet()
    {
        long now = Environment.TickCount64, read = Interlocked.Read(ref _mountsRead);
        if (now - read > 5000 && Interlocked.CompareExchange(ref _mountsRead, now, read) == read) _mounts = new(Mounts(), StringComparer.Ordinal);
        return _mounts;
    }

    /// <summary>The first disk or server that is connected at this folder or somewhere inside it, otherwise null.</summary>
    public static string ConnectedIn(string path)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var p = Visible(MacNative.RealPath(path));
        return Mounts().FirstOrDefault(m => m.Equals(p, StringComparison.OrdinalIgnoreCase) || m.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The path as the user knows it: "/System/Volumes/Data/Users/x" is "/Users/x".</summary>
    public static string Visible(string path) =>
        path.StartsWith(DataVolume + "/", StringComparison.Ordinal) ? path[DataVolume.Length..] : path;

    /// <summary>The start-up disk first, then everything mounted under /Volumes.</summary>
    /// <param name="startupOnly">Leaves the other disks out without touching them: a server that is gone can take minutes to answer.</param>
    public static List<DriveCard> List(bool startupOnly = false)
    {
        var list = new List<DriveCard>();
        // development preview / tests: one folder stands in for the disk
        var demo = Environment.GetEnvironmentVariable("TIDY_DEMO");
        if (!string.IsNullOrEmpty(demo)) { list.Add(Card(Scanner.NormalizeRoot(demo), "Macintosh HD", DriveType.Fixed)); return list; }
        if (!OperatingSystem.IsMacOS()) return list;

        string bootName = null;
        var others = new List<string>();
        try
        {
            var connected = startupOnly ? new HashSet<string>(Mounts(), StringComparer.Ordinal) : null;
            foreach (var path in Directory.GetDirectories("/Volumes"))   // names only, nothing is opened
            {
                if (connected?.Contains(path) == true) continue;
                var d = new DirectoryInfo(path);
                if (d.Name.StartsWith('.')) continue;
                if (d.LinkTarget == "/") { bootName = d.Name; continue; }
                if ((d.Attributes & FileAttributes.ReparsePoint) == 0) others.Add(d.FullName);
            }
        }
        catch { }
        list.Add(Card("/", bootName ?? "Macintosh HD", DriveType.Fixed));
        if (startupOnly) return list;
        foreach (var o in others)
        {
            try
            {
                var di = new DriveInfo(o);
                if (di.IsReady && di.TotalSize > 0) list.Add(Card(o, Path.GetFileName(o), di.DriveType));
            }
            catch { }
        }
        return list;
    }

    static DriveCard Card(string root, string name, DriveType type)
    {
        string format = "";
        try { format = new DriveInfo(root).DriveFormat.ToUpperInvariant(); } catch { }
        string kind = type switch { DriveType.Removable => Loc.T("main.drive.type.removable"), DriveType.Network => Loc.T("main.drive.type.network"), _ => "" };
        var c = new DriveCard
        {
            Root = root, Title = name, Indexed = type == DriveType.Fixed,
            Icon = type switch { DriveType.Removable => "\uE88E", DriveType.Network => "\uE8CE", _ => "\uEDA2" },
            Format = format + (kind.Length > 0 ? " · " + kind : ""),
        };
        c.RefreshSpace();
        c.SetState(Loc.T(c.Indexed ? "main.drive.queued" : "main.drive.clicktoscan"), 0xFF5D6470);
        return c;
    }

    /// <summary>Can Tidy read everything (System Settings → Privacy &amp; Security → Full Disk Access)?</summary>
    public static bool FullAccess
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return true;
            var probe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Application Support/com.apple.TCC/TCC.db");
            try { using var f = File.OpenRead(probe); return true; } catch { return false; }
        }
    }

    public const string FullAccessSettings = "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles";
}
