using System.IO;

namespace Tidy;

/// <summary>An installed Mac app (a .app package).</summary>
public sealed class AppEntry
{
    public string Name, Path, Kind;
    public bool Running;
    public bool Typed;   // a place typed into the quick search, not an app

    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly (string dir, bool system)[] Folders =
    {
        ("/Applications", false), (System.IO.Path.Combine(Home, "Applications"), false),
        ("/System/Applications", true), ("/System/Applications/Utilities", true),
    };

#if LOCAL_TESTS
    internal static List<AppEntry> ForTest;   // pictures of the app list on Windows
#endif

    /// <summary>All apps, or only those the user installed.</summary>
    public static List<AppEntry> List(bool withSystem)
    {
#if LOCAL_TESTS
        if (ForTest != null) return ForTest.ToList();
#endif
        var l = new List<AppEntry>();
        void From(string dir, int depth)
        {
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { return; }
            foreach (var d in subs)
            {
                if (d.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                    l.Add(new AppEntry { Name = System.IO.Path.GetFileNameWithoutExtension(d), Path = d, Kind = Loc.T("mac.app") });
                else if (depth < 2) From(d, depth + 1);   // "Adobe Photoshop 2026/Adobe Photoshop 2026.app"
            }
        }
        foreach (var (dir, system) in Folders) if (withSystem || !system) From(dir, system ? 2 : 0);
        return l.GroupBy(a => a.Path).Select(g => g.First()).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
