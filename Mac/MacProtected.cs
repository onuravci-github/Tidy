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
        ".ssh", ".gnupg", ".config", ".Trash",
    }.Select(r => Path.Combine(Home, r.Replace('/', Sep))).Append(Norm(AppContext.BaseDirectory)).ToArray();

    /// <summary>Folders that can't be deleted or cleaned wholesale themselves; single places below them may be.</summary>
    static readonly string[] Exact = SystemFolders.Concat(new[] { "/Users", "/Volumes", "/private/var", "/private/tmp", "/private/etc", "/private/var/folders", Home })
        .Concat(new[] { "Library", "Library/Caches", "Library/Logs", "Library/Containers", "Library/Application Support", "Library/Preferences", "Library/Developer", "Library/LaunchAgents" }
            .Select(r => Path.Combine(Home, r.Replace('/', Sep)))).ToArray();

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

    public static bool IsSystemRoot(string path)
    {
        var p = Norm(path);
        return IsDriveRoot(p) || Exact.Any(r => p.Equals(r, Ci)) || Under(p, "/System") || Under(p, "/usr") || Under(p, "/bin") || Under(p, "/sbin");
    }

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
