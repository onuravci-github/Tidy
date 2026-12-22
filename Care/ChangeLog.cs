using System.IO;
using System.Text.Json;

namespace Tidy.Care;

// ---------------------------------------------------------------------
// Change history (undo)
// ---------------------------------------------------------------------

public sealed class ChangeEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Time { get; set; } = DateTime.Now;
    public string Module { get; set; } = "";        // tool id: "Startup", "Cleanup"…
    public string Title { get; set; } = "";         // shown text, in the language active when it was recorded
    public string Detail { get; set; } = "";
    /// <summary>Undo kind ("" = cannot be undone, informational only).</summary>
    public string UndoKind { get; set; } = "";
    public Dictionary<string, string> Data { get; set; } = new();
    public bool Undone { get; set; }
}

public static class ChangeLog
{
    static readonly object _lock = new();
    static List<ChangeEntry> _items;
    static readonly Dictionary<string, Func<ChangeEntry, (bool ok, string msg)>> _undo = new();
    static string FilePath => Path.Combine(Settings.Dir, "changes.json");
    /// <summary>Legacy (Turkish) history file name used before 0.0.1; read when changes.json does not exist yet. Keep as is.</summary>
    static string LegacyFilePath => Path.Combine(Settings.Dir, LegacyNames.ChangesFile);

    /// <summary>Can be redirected to another file so tests don't write to the real history.</summary>
    public static string OverridePath;

    public static event Action Changed;

    static string PathNow => OverridePath ?? FilePath;

    static List<ChangeEntry> Items
    {
        get
        {
            if (_items != null) return _items;
            try
            {
                var path = File.Exists(PathNow) ? PathNow : OverridePath == null && File.Exists(LegacyFilePath) ? LegacyFilePath : null;
                _items = path != null ? JsonSerializer.Deserialize<List<ChangeEntry>>(File.ReadAllText(path)) ?? new() : new();
                foreach (var e in _items) if (e.Module != null && LegacyNames.Modules.TryGetValue(e.Module, out var m)) e.Module = m;
            }
            catch { _items = new(); }
            return _items;
        }
    }

    public static IReadOnlyList<ChangeEntry> All { get { lock (_lock) return Items.OrderByDescending(x => x.Time).ToList(); } }

    public static void Record(ChangeEntry e)
    {
        lock (_lock)
        {
            Items.Add(e);
            if (Items.Count > 2000) Items.RemoveRange(0, Items.Count - 2000);
            Save();
        }
        OnUi(() => Changed?.Invoke());
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathNow)!);
            File.WriteAllText(PathNow, JsonSerializer.Serialize(Items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>Registers an undo kind (each tool registers its own kinds at startup).</summary>
    public static void RegisterUndo(string kind, Func<ChangeEntry, (bool ok, string msg)> handler) { lock (_lock) _undo[kind] = handler; }

    public static bool CanUndo(ChangeEntry e) { EnsureModules(); lock (_lock) return !e.Undone && e.UndoKind.Length > 0 && _undo.ContainsKey(e.UndoKind); }

    public static (bool ok, string msg) Undo(ChangeEntry e)
    {
        EnsureModules();
        Func<ChangeEntry, (bool, string)> h;
        lock (_lock) { if (e.Undone) return (false, Loc.T("care.common.undo.already")); if (!_undo.TryGetValue(e.UndoKind, out h)) return (false, Loc.T("care.common.undo.cannot")); }
        (bool ok, string msg) r;
        try { r = h(e); } catch (Exception ex) { r = (false, ex.Message); }
        if (r.ok) lock (_lock) { e.Undone = true; Save(); }
        OnUi(() => Changed?.Invoke());
        return r;
    }

#if MAC
    static void OnUi(Action a) => Avalonia.Threading.Dispatcher.UIThread.Post(a);
#else
    static void OnUi(Action a) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(a);

    static ChangeLog()
    {
        RegisterUndo(RegBackup.Kind, RegBackup.UndoEntry);
    }
#endif

    static bool _modulesReady;
    /// <summary>
    /// Runs the static constructors of all tools (Tidy.Care.*Engine), so each tool registers its own undo
    /// kind via ChangeLog.RegisterUndo. The history view and undo call this first.
    /// A tool that registers an undo kind must do so in the STATIC CONSTRUCTOR of its Engine class.
    /// </summary>
    public static void EnsureModules()
    {
        if (_modulesReady) return;
        _modulesReady = true;
        foreach (var t in typeof(ChangeLog).Assembly.GetTypes())
            if (t.Namespace == "Tidy.Care" && t.Name.EndsWith("Engine") && t.IsClass)
                try { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(t.TypeHandle); } catch { }
    }
}
