namespace Tidy;

/// <summary>
/// Names used by earlier versions of this app (Toparla 1.x, and DiskHarita before it). They exist only so that
/// data written by those versions can be found and migrated on first start; nothing new is ever written under them.
/// Keep them exactly as they are: they are the real names on existing users' disks.
/// </summary>
public static class LegacyNames
{
    /// <summary>Old data folders under %APPDATA%, newest first; the first one found is copied to the new data folder.</summary>
    public static readonly string[] DataFolders = { "Toparla", "DiskHarita" };

    /// <summary>Old settings file (now settings.json).</summary>
    public const string SettingsFile = "ayarlar.json";

    /// <summary>Old change history file (now changes.json).</summary>
    public const string ChangesFile = "degisiklikler.json";

    /// <summary>Old pending uninstall leftovers file (now uninstall-leftovers.json).</summary>
    public const string PendingLeftoversFile = "programlar-artiklar.json";

    /// <summary>Tool ids stored in old change history entries, mapped to the current ids.</summary>
    public static readonly IReadOnlyDictionary<string, string> Modules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Temizlik"] = "Cleanup", ["Başlangıç"] = "Startup", ["Programlar"] = "Programs",
        ["Kopya dosyalar"] = "Duplicates", ["Kısayollar"] = "Shortcuts", ["Güvenlik"] = "Security",
    };
}
