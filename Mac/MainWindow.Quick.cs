using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Tidy;

/// <summary>What the quick search window needs from the main one: apps, pinned apps and the history.</summary>
public partial class MainWindow
{
    List<AppEntry> _allApps = new(); Dictionary<string, string> _appFiles = new();   // path → name of the package, when Finder shows another one
    long _appsRead = -1; bool _readingApps;
    HashSet<string> _openApps = new(); long _openRead = -1;

    /// <summary>Reads the list of apps again when it is older than ten minutes (new ones may have been installed).</summary>
    async void ReadApps()
    {
        if (_readingApps || _appsRead >= 0 && Environment.TickCount64 - _appsRead < 600_000) return;
        _readingApps = true;
        try
        {
            (_allApps, _appFiles) = await Task.Run(() =>
            {
                var list = AppEntry.List(true); var files = new Dictionary<string, string>();
                foreach (var a in list) if (MacNative.ShownName(a.Path) is { Length: > 0 } shown && shown != a.Name) { files[a.Path] = a.Name; a.Name = shown; }
                return (list, files);
            });
            _appsRead = Environment.TickCount64;
        }
        catch (Exception e) { App.LogError(e); }
        finally { _readingApps = false; }
    }

    /// <summary>
    /// Apps for the typed words, best first; open ones and often used ones come earlier. Strong: every word begins a word of the name,
    /// so Return may open it ("cal" → Calculator); "log" in "Catalog" is weak and doesn't push a file away.
    /// </summary>
    public List<(AppEntry app, int pos, int len, bool strong)> FindApps(string text, int max)
    {
        var res = new List<(AppEntry a, int pos, int len, bool strong, int score)>(); text = text.Trim();
        if (text.Length == 0 || text.IndexOfAny([':', '/', '*', '"']) >= 0) return new();
        if (text.Length > 4 && Thumbs.IsApp(text)) text = text[..^4];   // "safari.app"
        var words = Fold.Str(text).Split(' ', StringSplitOptions.RemoveEmptyEntries); var whole = string.Join(' ', words);
        if (words.Length == 0) return new();
        if (_openRead < 0 || Environment.TickCount64 - _openRead > 3000) { _openApps = MacNative.RunningApps(); _openRead = Environment.TickCount64; }
        foreach (var a in _allApps)
        {
            var name = Fold.Str(a.Name); var m = Match(name);
            // the English name of an app that Finder shows in another language; nothing to mark then
            if (m.score == 0 && _appFiles.TryGetValue(a.Path, out var file)) { m = Match(name = Fold.Str(file)); m.pos = -1; }
            if (m.score == 0) continue;
            a.Running = _openApps.Contains(a.Path);
            int score = m.score + (a.Running ? 120 : 0) + (name == whole ? 1000 : 0) + (_index.Favored.Contains(a.Path) ? 150 : 0) - Math.Min(name.Length, 60);
            res.Add((a, m.pos, m.len, m.strong, score));
        }
        return res.OrderByDescending(r => r.score).ThenBy(r => r.a.Name, StringComparer.CurrentCultureIgnoreCase).Take(max).Select(r => (r.a, r.pos, r.len, r.strong)).ToList();

        (int score, int pos, int len, bool strong) Match(string name)
        {
            int score = 0, first = -1; bool strong = true;
            foreach (var w in words)
            {
                int pos = (" " + name).IndexOf(" " + w, StringComparison.Ordinal); bool start = pos >= 0;
                if (!start && (w.Length < 3 || (pos = name.IndexOf(w, StringComparison.Ordinal)) < 0)) return default;
                score += start ? 100 : 30; strong &= start;
                if (w == words[0]) { first = pos; if (pos == 0) score += 200; }
            }
            return (score, first, words[0].Length, strong);
        }
    }

#if LOCAL_TESTS
    internal void AppsForTest(IEnumerable<AppEntry> apps, params string[] open) { _allApps = apps.ToList(); _appsRead = Environment.TickCount64; _openApps = open.ToHashSet(NameForm.Paths); _openRead = long.MaxValue / 2; }
#endif

    /// <summary>The app at this place, also one that isn't in the list (a pinned game, a file).</summary>
    public AppEntry AppAt(string path) => _allApps.FirstOrDefault(a => NameForm.Paths.Equals(a.Path, path))
        ?? new AppEntry { Name = Thumbs.IsApp(path) ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path), Path = path, Kind = Loc.T("mac.app") };

    public List<string> Pins => _settings.QuickPins ??= new() { "/System/Applications/System Settings.app", "/System/Library/CoreServices/Finder.app", "/System/Applications/Calculator.app" };
    public void SavePins() => _settings.Save();
    public IReadOnlyList<string> RecentQueries => _settings.Recent;
    public IReadOnlyList<string> RecentItems => _settings.Favored;
    /// <summary>Changes whenever a new search index or app list is there.</summary>
    public object SearchState => (_index, _indexReady, _allApps);

    public void RememberQuery(string q) { _settings.AddRecent(q); _settings.Save(); }
    public void RememberOpened(string path, string q) { _settings.AddRecent(q); _settings.AddFavored(path); _index.Favored.Add(path); _settings.Save(); }
    public void ClearHistory() { _settings.Recent.Clear(); _settings.Favored.Clear(); _index.Favored.Clear(); _settings.Save(); }

    DispatcherTimer _unseen;
#if LOCAL_TESTS
    internal static double KeepPictures = 45;
#else
    const double KeepPictures = 45;
#endif
    /// <summary>The quick search opens: what changed on the disks while the window was hidden goes into the index now.</summary>
    public void QuickOpened()
    {
        _unseen?.Stop(); ReadApps();
        if (_indexDirty && _drives.All(d => d.Scanner == null)) RebuildIndex(rerun: false);
    }

    /// <summary>The quick search or this window was closed: when Tidy stays out of sight for a while, the pictures are given up.</summary>
    public void RestPictures()
    {
        if (_unseen == null) { _unseen = new(); _unseen.Tick += (_, _) => { _unseen.Stop(); if (!IsVisible) DropPictures(); }; }
        _unseen.Stop(); _unseen.Interval = TimeSpan.FromSeconds(KeepPictures); _unseen.Start();
    }

    void DropPictures()
    {
        Thumbs.Clear();
        // the results in this window hold theirs as well
        foreach (var r in (HitList?.ItemsSource as List<HitRow>) ?? new()) if (r.ThumbAsked) { r.Thumb = null; r.AppIcon = null; r.ThumbAsked = false; }
    }

    /// <summary>This window is shown again: pictures for the rows that are on the screen.</summary>
    void AskPictures() { if (HitList != null) Thumbs.Ask(HitList.GetRealizedContainers().Select(c => c.DataContext).OfType<HitRow>().ToList()); }

    /// <summary>From the quick search window: the same words, and the same kind of files, in the big one.</summary>
    public void SearchFor(string text, Kind kind = Kind.All)
    {
        BringToFront(); SearchBox.Text = text;
        _kindChips.First(c => Equals(c.Tag, kind)).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        ShowSearch(true);
    }
}
