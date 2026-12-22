using System.IO;

namespace Tidy;

/// <summary>
/// App identity and data folders.
/// Settings/data: %APPDATA%\Creaps\Tidy · cache: %LOCALAPPDATA%\Creaps\Tidy.
/// If CREAPS_DATA_DIR is set, everything goes there and the old folder is not migrated (for tests).
/// </summary>
public static class AppPaths
{
    /// <summary>App identity: AppUserModelID, single-instance lock, Run registry value name.</summary>
    public const string Id = "Creaps.Tidy";
    public const string Name = "Tidy";

    // Command-line options.
    public const string ArgTray = "--tray", ArgSearch = "--search", ArgRestart = "--restart", ArgCare = "--care=";
    /// <summary>Asks a running instance to exit cleanly (used by the installer before an update or uninstall).</summary>
    public const string ArgQuit = "--quit";

    public static readonly bool IsOverride;
    public static readonly string Data;
    public static readonly string Cache;

    static AppPaths()
    {
        var o = Environment.GetEnvironmentVariable("CREAPS_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(o))
        {
            IsOverride = true;
            Data = Path.GetFullPath(o);
            Cache = Path.Combine(Data, "cache");
        }
        else
        {
            Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Creaps", Name);
#if MAC
            Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", AppPaths.Id);
#else
            Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Creaps", Name);
#endif
        }
    }

    /// <summary>
    /// First launch: if the new data folder doesn't exist, copies the old one (%APPDATA%\Toparla, or the even older
    /// %APPDATA%\DiskHarita). The old folder is not deleted.
    /// </summary>
    public static void MigrateOld()
    {
        if (IsOverride || Directory.Exists(Data)) return;
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            // legacy folder names (earlier names of the app): must stay as is
            foreach (var old in LegacyNames.DataFolders)
            {
                var src = Path.Combine(roaming, old);
                if (!Directory.Exists(src)) continue;
                CopyDir(src, Data);
                return;
            }
        }
        catch { }
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), false); } catch { }
        foreach (var d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
