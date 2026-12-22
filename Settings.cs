using System.IO;
using System.Text.Json;

namespace Tidy;

/// <summary>Small persistent settings (%APPDATA%\Creaps\Tidy\settings.json; the legacy ayarlar.json is migrated).</summary>
public sealed class Settings
{
    public List<string> Recent { get; set; } = new();
    public List<string> Favored { get; set; } = new();
    public bool Cushion { get; set; } = false;
    public double Width { get; set; } = 1400;
    public double Height { get; set; } = 880;
    public bool Maximized { get; set; }
    public bool Tray { get; set; } = true;
    public bool TrayHintShown { get; set; }
    /// <summary>Files below this many KB are not kept one by one (0 = keep them all).</summary>
    public int SmallFileKB { get; set; } = 25;
    /// <summary>Settings file version (used to upgrade old defaults).</summary>
    public int Version { get; set; }   // 0 if missing from the file → Load upgrades old defaults; Save always writes 2
    /// <summary>Hotkey for the small quick-search window: "AltS", "CtrlShiftSpace", "AltQ" or "" (off).</summary>
    public string QuickKey { get; set; } = "AltS";
    /// <summary>Whether to show the colored box map (treemap) in disk analysis (off by default).</summary>
    public bool ShowMap { get; set; }
    /// <summary>Apps pinned beside the quick-search box, in order: "app:&lt;id&gt;" keys or file paths. Null until first use (then the defaults).</summary>
    public List<string> QuickPins { get; set; }
    public static List<string> DefaultQuickPins() => new()
    {
        "app:windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel",   // Settings
        "app:Microsoft.Windows.Explorer",                                                            // File Explorer
        "app:Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",                                         // Calculator
    };

    /// <summary>UI language: "" (follow Windows), "en" or "tr".</summary>
    public string Language { get; set; } = "";
    /// <summary>Show Tidy's own notification cards (deletions finished, rescans finished…).</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>Check GitHub for a new version once a day (installed copies only).</summary>
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    public DateTime LastUpdateCheckUtc { get; set; }
    /// <summary>"Skip this version": no automatic notification for this version.</summary>
    public string SkippedVersion { get; set; } = "";
    /// <summary>True when no settings file existed yet (the very first run); not saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsNew { get; private set; }

    public static string Dir => AppPaths.Data;
    static string FilePath => Path.Combine(Dir, "settings.json");
    /// <summary>Legacy settings file name (Turkish for 'settings') used by Toparla and Tidy before 0.0.1; read once and migrated. Must stay as is.</summary>
    static string LegacyFilePath => Path.Combine(Dir, LegacyNames.SettingsFile);

    public static Settings Load()
    {
        try
        {
            var path = File.Exists(FilePath) ? FilePath : File.Exists(LegacyFilePath) ? LegacyFilePath : null;
            if (path != null)
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new();
                // old version (no Version = 0): the default was 10 KB → new default is 25 KB
                if (s.Version < 2) { if (s.SmallFileKB == 10) s.SmallFileKB = 25; s.Version = 2; }
                return s;
            }
            // no settings file yet: the very first run (a file that couldn't be read is not a first run)
            return new() { IsNew = true };
        }
        catch { }
        return new();
    }

    public void Save()
    {
        Version = 2;
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    public void AddRecent(string q)
    {
        q = q.Trim(); if (q.Length < 2) return;
        Recent.RemoveAll(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, q);
        if (Recent.Count > 10) Recent.RemoveRange(10, Recent.Count - 10);
    }

    public void AddFavored(string path)
    {
        Favored.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        Favored.Insert(0, path);
        if (Favored.Count > 400) Favored.RemoveRange(400, Favored.Count - 400);
    }
}
