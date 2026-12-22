using System.IO;

namespace Tidy.Care;

/// <summary>
/// What the Mac care tools must never delete. Same role and same questions as the Windows class in CareCommon.cs,
/// but with the folders of macOS.
/// </summary>
public static class Protected
{
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar);
    static readonly char Sep = Path.DirectorySeparatorChar;

    /// <summary>Folders that belong to macOS or to all users.</summary>
    public static readonly string[] SystemFolders =
    {
        "/System", "/Library", "/Applications", "/usr", "/bin", "/sbin", "/etc", "/var", "/tmp", "/private", "/opt", "/cores", "/dev", "/Network",
    };

    /// <summary>The user's own content and accounts: the folder and everything below it.</summary>
    static readonly string[] Roots = new[]
    {
        "Desktop", "Documents", "Downloads", "Pictures", "Movies", "Music", "Public", "Applications", "Sites", "Developer", "OneDrive", "Dropbox", "Google Drive",
        "Library/Mobile Documents", "Library/CloudStorage", "Library/Mail", "Library/Messages", "Library/Keychains", "Library/Photos", "Library/Calendars",
        "Library/Contacts", "Library/Notes", "Library/Safari", "Library/Accounts", "Library/Passes", "Library/Reminders", "Library/Group Containers",
        "Library/Application Support/AddressBook", "Library/Application Support/MobileSync", "Library/Application Support/Steam",
        // released builds, Xcode's own settings, and simulators, which only Xcode's tool may delete
        "Library/Developer/Xcode/Archives", "Library/Developer/Xcode/UserData", "Library/Developer/CoreSimulator/Devices", ".android/avd",
        ".ssh", ".gnupg", ".config", ".Trash",
    }.Select(r => Path.Combine(Home, r.Replace('/', Sep))).Append(Norm(AppContext.BaseDirectory)).ToArray();

    /// <summary>
    /// Folders that can't be deleted, moved or cleaned wholesale themselves, not even to the Trash; single places below them may be.
    /// Not everything from Roots: a Steam folder, for example, is something a user may want to get rid of.
    /// </summary>
    static readonly string[] Exact = SystemFolders.Concat(new[] { "/Library/Caches", "/Users", "/Volumes", "/private/var", "/private/tmp", "/private/etc", "/private/var/folders", Home })
        .Concat(new[]
        {
            "Library", "Library/Caches", "Library/Logs", "Library/Containers", "Library/Application Support", "Library/Preferences", "Library/Developer", "Library/LaunchAgents",
            "Desktop", "Documents", "Downloads", "Pictures", "Movies", "Music", "Public", "Applications",
            "Library/Mobile Documents", "Library/Mobile Documents/com~apple~CloudDocs/Desktop", "Library/Mobile Documents/com~apple~CloudDocs/Documents", "Library/CloudStorage",
            "Library/Keychains", "Library/Mail", "Library/Messages", "Library/Photos", "Library/Group Containers", "Library/Calendars", "Library/Contacts", "Library/Notes", "Library/Reminders",
            "Library/Safari", "Library/Accounts", "Library/Application Support/AddressBook", ".ssh", ".gnupg",
        }.Select(r => Path.Combine(Home, r.Replace('/', Sep)))).ToArray();

    // iCloud Drive with the folder of each app, and the folder of each cloud service: deleting one empties it on every device
    static readonly string Mobile = Path.Combine(Home, "Library", "Mobile Documents"), CloudStorage = Path.Combine(Home, "Library", "CloudStorage");
    static readonly string[] CloudNames = { "OneDrive", "Dropbox", "Google Drive" };   // in the user folder: "Dropbox", "Dropbox (Personal)", "OneDrive - Work"

    static bool IsCloudRoot(string p)
    {
        var dir = Path.GetDirectoryName(p); var name = Path.GetFileName(p);
        if (string.IsNullOrEmpty(dir)) return false;
        if (dir.Equals(Home, Ci)) return CloudNames.Any(n => name.Equals(n, Ci) || name.StartsWith(n + " (", Ci) || name.StartsWith(n + " - ", Ci));
        return dir.Equals(Mobile, Ci) || dir.Equals(CloudStorage, Ci);
    }

    /// <summary>Does this item live in iCloud Drive or another cloud folder? Deleting it there deletes it on all devices.</summary>
    public static bool IsCloud(string path)
    {
        var p = Norm(path);
        if (Under(p, Mobile) || Under(p, CloudStorage)) return true;
        for (var d = p; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d)) if (IsCloudRoot(d)) return true;
        return MacNative.IsInCloud(p);
    }

    // macOS disks ignore upper/lower case by default, so the comparison does too (the careful direction)
    const StringComparison Ci = StringComparison.OrdinalIgnoreCase;

    static string Norm(string p)
    {
        try { p = Path.GetFullPath(p); } catch { }
        return IsDriveRoot(p) ? p : p.TrimEnd(Sep);
    }

    static bool Under(string p, string r) => p.Equals(r, Ci) || p.StartsWith(r + Sep, Ci);

    /// <summary>"/" or the top of another volume ("/Volumes/Disk").</summary>
    public static bool IsDriveRoot(string path)
    {
        if (!OperatingSystem.IsMacOS()) return path.Length <= 3;   // development preview on Windows
        if (path.Length <= 1) return true;
        return path.StartsWith("/Volumes/", Ci) && path.TrimEnd('/').IndexOf('/', 9) < 0;
    }

    public static bool IsUserArea(string path) { var p = Norm(path); return Roots.Any(r => Under(p, r)); }

    /// <summary>macOS itself, whole disks, and the user's main and cloud folders as a whole.</summary>
    public static bool IsSystemRoot(string path)
    {
        var p = Norm(path);
        if (Whole(p)) return true;
        // the same folder reached through a link ("/Volumes/Macintosh HD/Users/x/Documents") is the same folder
        var real = MacNative.RealPath(p);
        return real != p && Whole(real);
    }

    static bool Whole(string p) =>
        IsDriveRoot(p) || Exact.Any(r => p.Equals(r, Ci)) || Under(p, "/System") || Under(p, "/usr") || Under(p, "/bin") || Under(p, "/sbin") || IsCloudRoot(p);

    public static bool ContainsUserArea(string dir) { var p = Norm(dir) + Sep; return Roots.Any(r => (r + Sep).StartsWith(p, Ci)); }

    /// <summary>Never a cleanup root: a system or library root itself, or a folder that contains one.</summary>
    public static bool IsCleanForbidden(string root)
    {
        var p = Norm(root);
        return IsSystemRoot(p) || Exact.Any(b => b.StartsWith(p + Sep, Ci));
    }

    public static bool MustNotDelete(string path) => IsUserArea(path) || IsSystemRoot(path) || ContainsUserArea(path);

    /// <summary>Personal content is never deleted by cleanup, not even inside a cache folder. Pictures are the exception: browser and app caches are full of them.</summary>
    static readonly HashSet<string> PersonalExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "pdf", "pages", "numbers", "rtf", "odt", "ods", "odp", "epub",
        "raw", "cr2", "cr3", "nef", "arw", "dng", "psd", "psb", "ai", "xcf", "kra", "mov", "mp4", "mkv", "avi", "m4v", "wav", "flac", "aiff",
        "blend", "fbx", "c4d", "unity", "unitypackage", "uasset", "sav", "kdbx", "pfx", "pem",
    };

    public static bool IsPersonalFile(string path)
    {
        var e = Path.GetExtension(path);
        return e.Length > 1 && PersonalExts.Contains(e[1..]);
    }
}

/// <summary>Games on a Mac: Steam keeps them in the user's library folder.</summary>
public static class GameLibraries
{
    public static IReadOnlyList<string> Detect()
    {
        var steam = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Steam");
        return Directory.Exists(steam) ? new[] { steam } : Array.Empty<string>();
    }

    public static bool Contains(string path) =>
        Detect().Any(g => path.Equals(g, StringComparison.OrdinalIgnoreCase) || path.StartsWith(g + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
}
