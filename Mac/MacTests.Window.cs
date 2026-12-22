#if LOCAL_TESTS
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tidy.Care;

namespace Tidy;

/// <summary>Tests of what MAC-UI.md asks for: sizes, the title bar, the way back, menus and keys, dialogs. Without a screen, and on a real Mac (--windowtest).</summary>
static partial class MacTests
{
    static IEnumerable<T> All<T>(Visual w) where T : Control => w.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
    static Button Tipped(Visual w, string key) => All<Button>(w).First(b => ToolTip.GetTip(b) as string == Loc.T(key));
    static Rect Place(Control c, Visual w) => new(c.TranslatePoint(default, w) ?? default, c.Bounds.Size);

    /// <summary>A click with the mouse in the middle of a control, so whatever lies over it gets it instead.</summary>
    static void Click(Window w, Control c) { var p = Place(c, w).Center; w.MouseMove(p); w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); Pump(0.4); }

    /// <summary>In every picture: no text below 12 (11 in small badges), nothing to click below 28 x 28.</summary>
    static void CheckSizes(string picture, Window w)
    {
        bool Badge(Visual t) => t.FindAncestorOfType<Border>() is { CornerRadius.TopLeft: >= 4 and < 12, Background: not null } b && b.Child == t;
        var small = All<TextBlock>(w).Where(t => t.Bounds.Width > 0 && !string.IsNullOrEmpty(t.Text) && t.FontSize < (Badge(t) || t.Text == Loc.T("qs.app.running") ? 11 : 12)).Select(t => $"{t.Text} {t.FontSize}").Distinct().ToList();
        var tight = All<Button>(w).Where(b => b.TemplatedParent == null && b is not (CheckBox or ToggleSwitch) && b.Bounds.Width > 0 && (b.Bounds.Width < 28 || b.Bounds.Height < 28)).Select(b => $"{ToolTip.GetTip(b) ?? b.Content} {b.Bounds.Size}").Distinct().ToList();
        Check("sizes in picture " + picture, small.Count == 0 && tight.Count == 0, small.Count + tight.Count == 0 ? null : string.Join(" | ", small.Concat(tight).Take(6)));
    }

    static double Luminance(Color c) { double L(byte b) { double v = b / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); } return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B); }
    static double Contrast(string text, string on) { double a = Luminance(((ISolidColorBrush)Ui.Res(text)).Color), b = Luminance(((ISolidColorBrush)Ui.Res(on)).Color); return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05); }

    /// <summary>The list of places to search in: opens it with its button and tells where it is on the screen, seen from the button's lower left corner.</summary>
    static async Task<(PixelVector off, string marked)> ScopeList(MainWindow w, Func<double, Task> wait)
    {
        var b = Tipped(w, "ui.scope.tip"); b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await wait(0.5); var m = w.ScopeMenuForTest; var items = m.Items.OfType<MenuItem>().ToList();
        var a = m.PointToScreen(default); var c = b.PointToScreen(new Point(0, b.Bounds.Height)); return (new PixelVector(a.X - c.X, a.Y - c.Y), string.Join(" | ", items.Where(i => i.Icon is GlyphIcon { Glyph: "\uE73E" }).Select(i => i.Header)));
    }

    /// <summary>What this round of findings was about: small windows, buttons without anything to act on, paths, lists that open below their button.</summary>
    static void PolishTests(MainWindow w, Action<string> shot)
    {
        bool mac = OperatingSystem.IsMacOS(); double width = w.Width, tall = w.Height; string Said() => w.StatusForTest.Text ?? ""; var film = Scanner.Walk(w.DriveRoots[0]).First(n => n.Name == "Doğum günü.mp4");
        void Small(double h = 640) { w.Width = 1000; w.Height = h; Pump(0.6); } void Usual() { w.Width = width; w.Height = tall; Pump(0.5); }
        ScrollViewer Card() => All<ScrollViewer>(w).Last(v => v.Content is StackPanel p && p.Children.Any(c => c.Tag as string == "section"));
        // no line of the scrolling part is cut by its upper edge
        bool WholeLines(ScrollViewer v) => v.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Bounds.Width > 0).Select(t => Place(t, v)).All(r => r.Bottom <= 0.5 || r.Top >= -0.5);

        // paths: "~", the end stays, the whole in the tooltip
        var home = Path.GetFullPath(CareView.Home); Check("paths: the home folder is ~", ShortPath.Of(home) == "~" && ShortPath.Of(Path.Combine(home, "Movies", "x")) == Path.Combine("~", "Movies", "x") && ShortPath.Of(home + "x") == home + "x" && ShortPath.Of(null) == null && ShortPath.Of("Macintosh HD") == "Macintosh HD");
        string Cut(string text, double wide) { var c = Ui.PathText(text); c.Measure(new Size(wide, 40)); c.Arrange(new Rect(0, 0, wide, 40)); return string.Concat(c.TextLayout.TextLines[0].TextRuns.Select(r => r.Text.ToString())); }
        const string Long = "~/Documents/Projects/2026/Customers/Aylin/Photos/Raw"; string[] cut = { Cut(Long, 200), Cut(Long + "/film.mov   ·   60 MB   ·   21 Dec 2026", 260), Cut("Macintosh HD with a very long name of its own", 120), Cut("~/A folder with a very long name of its own, really", 120), Cut(Long, 600) };
        Check("paths: cut in the middle, the end stays", cut[0].Contains('…') && cut[0].EndsWith("Raw") && cut[1].Contains('…') && cut[1].EndsWith("2026") && cut[2].Contains('…') && cut[3].Contains('…') && cut[4] == Long, string.Join(" | ", cut));
        w.ShowInMap(film); Pump(0.5); Check("status: ~ and the full path in the tooltip", Said().StartsWith(Path.Combine("~", "Movies", film.Name.Normalize())) && ToolTip.GetTip(w.StatusForTest) as string == film.FullPath, Said());

        // buttons that have nothing to act on; the way up; the key on Home
        Button B(string key) => All<Button>(w).First(b => ToolTip.GetTip(b) as string == Loc.T(key)); string On() => string.Concat(new[] { "open", "explorer", "move", "delete", "refresh" }.Select(k => B("ui.map." + k + ".tip").IsEnabled ? "1" : "0"));
        bool mapWas = w.SettingsForTest.ShowMap; w.ShowMapForTest(); Pump(0.4); var onFile = On(); var tree = All<ListBox>(w).First(l => l.SelectedItem is TreeRow); tree.SelectedItems.Clear(); Pump(0.2); var onNothing = On(); tree.SelectedIndex = 0; Pump(0.2); Check("disk page: buttons only work with something to act on", onFile == "11111" && onNothing == "00001" && On() == "11001", $"{onFile} {onNothing} {On()}");
        var map = All<TreemapView>(w).First(); var up = B("ui.map.up.tip"); w.FocusMapForTest(w.DriveRoots[0]); bool atTop = up.IsEnabled; w.FocusMapForTest(film.Parent); Pump(0.3); shot("4f-map-inside"); Check("map: the way up looks like a button and works only inside", !atTop && up.IsEnabled && up.Classes.Contains("nav") && up.Bounds.Height == 30 && up.Background is ISolidColorBrush { Color.A: 255 }); Click(w, up); Check("  and leads up", map.Root == film.Parent.Parent, map.Root?.Name);
        bool HomeSays(string key) => All<Button>(w).Any(b => ToolTip.GetTip(b) as string == Loc.T(key)); bool onMap = HomeSays("mac.top.backhome.tip") && !HomeSays("ui.top.backhome.tip"); w.ShowCare("Xcode"); Pump(0.3); bool onXcode = HomeSays("mac.top.backhome.tip"); w.ShowCare("Cleaner"); Pump(0.3); Check("Home names ⌘← only where it leads home", onMap && onXcode && HomeSays("ui.top.backhome.tip"), $"{onMap} {onXcode}");

        // the care menu: the mouse on another entry doesn't look like the open one
        w.ShowCare("Security"); Pump(0.4); var menu = All<ToggleButton>(w).Where(b => b.Classes.Contains("side")).ToList(); IBrush Face(ToggleButton b) => b.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First().Background; var other = menu.First(b => b.IsChecked != true);
        w.MouseMove(Place(other, w).Center); Pump(0.3); shot("7k-care-hover"); Check("care menu: hover and open look different", other.IsPointerOver && Face(other) == Ui.Res("Bg2") && Face(menu.Single(b => b.IsChecked == true)) == Ui.Res("AccentSoft"), $"{Face(other)}"); w.MouseMove(new Point(500, 5));

        // disks that are only pretended: the page speaks of its own one
        var first = new DriveCard { Root = Path.Combine(home, "disk 1"), Title = "SSD", Used = 1000, Scanner = new Scanner { FileCount = 700, Bytes = 600 } }; var second = new DriveCard { Root = Path.Combine(home, "disk 2"), Title = "USB", Used = 1000, Scanner = new Scanner(), Queued = true }; var both = new[] { first, second };
        w.ReadingForTest(both, second.Root); Pump(0.3); shot("4g-waiting"); ProgressBar Bar() => All<ProgressBar>(w).First(b => b.Margin.Top == 8); bool Says(string text) => All<TextBlock>(w).Any(t => t.Text == text);
        Check("empty disk page: a waiting disk doesn't show another one's progress", Bar().IsIndeterminate && Says(Loc.T("main.drive.queued")) && !Says(Loc.T("main.drive.scanning")) && Said() == Loc.T("main.drive.queued"), Said());
        Check("empty disk page: no map, and grey buttons", !All<TreemapView>(w).Any() && On() == "00000", On());
        first.Scanner = null; second.Queued = false; second.Scanner.FileCount = 40; second.Scanner.Bytes = 250; w.ReadingForTest(both, second.Root); Pump(0.3); Check("  and its own when its turn has come", !Bar().IsIndeterminate && Bar().Value == 0.25 && Said().Contains("USB") && Says(Loc.T("main.drive.scanning")), $"{Bar().Value} {Said()}"); shot("4h-its-turn");
        w.ReadForTest(both); w.ShowInMap(film); Pump(0.5); Check("  the map comes back with the data", All<TreemapView>(w).Any() && On() == "11111");

        w.ShowMapForTest(mapWas);

        // disk list and search in the smallest window
        w.KeyPress(Key.D1, mac ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.Digit1, "1"); Small(); shot("2b-disks-smallest"); var words = All<TextBlock>(w).First(t => t.Text == Loc.T("ui.home.sub")); var pick = Tipped(w, "ui.home.pickfolder.tip"); Check("disk list: room between the sentence and the button", Place(pick, w).X - Place((Control)words.Parent, w).Right >= 23.5, Place(pick, w).X - Place((Control)words.Parent, w).Right);
        foreach (var (what, pic) in new[] { ("rapor", "5b-search-smallest"), ("kaş", "5c-picture-smallest") })
        {
            w.SearchFor(what); Pump(1); shot(pic); var p = All<MainWindow.PreviewPanel>(w).First(); var (image, text, buttons) = (Place(p.Children[0], w), Place(p.Children[1], w), Place(p.Children[2], w));
            Check($"preview in a low window: everything has its own room ({what})", image.Bottom < text.Top && text.Bottom < buttons.Top && text.Height >= p.Children[1].DesiredSize.Height - 0.5 && image.Height >= 100, $"{image.Height:0} {text.Height:0} of {p.Children[1].DesiredSize.Height:0}, {buttons.Top - text.Bottom:0}");
        }
        var folder = All<TextBlock>(w).First(t => t.Classes.Contains("faint") && t.Text == Path.Combine("~", "Pictures", "Tatil")); Check("results: ~ in the folder line", ToolTip.GetTip(folder) as string == Path.Combine(home, "Pictures", "Tatil"), folder.Text);
        var list = ScopeList(w, s => { Pump(s); return Task.CompletedTask; }).GetAwaiter().GetResult(); shot("5d-location"); Check("location: the list opens below its button, the choice has a check", Math.Abs(list.off.X) <= 2 && list.off.Y is >= 0 and <= 10 && list.marked == Loc.T("main.scope.all"), $"{list.off} {list.marked}"); w.ScopeMenuForTest.Close(); Pump(0.3);
        w.SearchFor("zzqxw"); Pump(0.8); shot("5e-none-smallest"); Check("status: nothing found, nothing said about a file", Said() == "", Said());

        // cards that scroll
        w.ShowSettings(atShortcut: true); Pump(0.5); shot("8h-settings-smallest"); var v = Card(); var head = v.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == Loc.Upper(Loc.T("settings.hotkey.section"))); Check("settings: starts with a heading, the shortcut in sight", v.Offset.Y > 0 && WholeLines(v) && Place(head, v).Y >= 0 && Place(head, v).Bottom + 90 < v.Bounds.Height && v.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Tag as string == "section" && Place(t, v).Y is >= 0 and <= 20), Place(head, v).Y); w.CloseCardForTest(); Pump(0.3);
        Usual(); w.ShowSettings(atShortcut: true); Pump(0.5); v = Card(); Check("settings: no half line at the top in a large window either", WholeLines(v), v.Offset); w.CloseCardForTest(); Pump(0.3);
    }

    /// <summary>A long list of apps while other pictures push requests out of the queue: every row gets its icon.</summary>
    static void AppIcons(MainWindow w)
    {
        var (apps, icon) = (AppEntry.ForTest, Thumbs.TestIcon); const int Many = 160; Thumbs.Clear(); Pump(10, () => Thumbs.Idle); int asked = 0;
        AppEntry.ForTest = Enumerable.Range(0, Many).Select(i => new AppEntry { Name = $"App {i:000}", Path = $"/nowhere/App {i:000}.app", Kind = "" }).ToList(); Thumbs.TestIcon = FakeIcon; Thumbs.TestWait = _ => { asked++; return Task.Delay(20); };
        void Others(string name) => Thumbs.Ask(Enumerable.Range(0, 130).Select(i => HitRow.FromApp(new AppEntry { Name = name + i, Path = $"/nowhere/{name}{i}.app", Kind = "" })).ToList());
        w.ShowCare("Security"); Pump(0.3); Others("one"); w.ShowCare("Uninstall"); Pump(0.3); Others("two"); Pump(0.4); Others("three");
        var page = All<AppsPage>(w).First(); (int rows, int with) Seen_() { var l = page.GetVisualDescendants().OfType<Image>().Where(i => i.Width == 32).ToList(); return (l.Count, l.Count(i => i.Source != null && !((Panel)i.Parent).Children[0].IsVisible)); }
        Pump(30, () => Seen_() is (Many, Many)); Check("apps: every row ends with its own icon", Seen_() is (Many, Many), $"{Seen_()}, {asked} drawn");
        Pump(10, () => Thumbs.Idle); Thumbs.TestWait = _ => Task.CompletedTask; Thumbs.TestIcon = _ => null; var none = Thumbs.IconOf("/nowhere/none.app"); Pump(3, () => none.IsCompleted); var again = Thumbs.IconOf("/nowhere/none.app"); Pump(1, () => again.IsCompleted); Check("  no icon is an answer too", none.IsCompleted && again.IsCompleted && none.Result == (null, false) && again.Result == (null, false));
        (AppEntry.ForTest, Thumbs.TestIcon, Thumbs.TestWait) = (apps, icon, null); Thumbs.Clear(); w.ShowCare("Security"); Pump(0.3); w.ShowCare("Uninstall"); Pump(0.5);
    }

    static void HeaderTests(MainWindow w, Action<string> shot)
    {
        bool mac = OperatingSystem.IsMacOS(); var cmd = mac ? RawInputModifiers.Meta : RawInputModifiers.Control;
        void Press(Key k, RawInputModifiers m = RawInputModifiers.None) { w.KeyPress(k, m, PhysicalKey.None, null); w.KeyRelease(k, m, PhysicalKey.None, null); Pump(0.3); }
        double Wide(FontWeight f) { var t = new TextBlock { Text = "Ana sayfa · Disk analizi", FontSize = 40, FontWeight = f }; t.Measure(Size.Infinity); return t.DesiredSize.Width; }
        FontManager.Current.TryGetGlyphTypeface(new Typeface(FontFamily.Default), out var face); double[] wide = { Wide(FontWeight.Normal), Wide(FontWeight.Medium), Wide(FontWeight.SemiBold), Wide(FontWeight.Bold) };
        Check("the font is Inter, with four real weights", face?.FamilyName == "Inter" && wide.Distinct().Count() == 4, face?.FamilyName + " " + string.Join(" ", wide.Select(x => x.ToString("0.0"))));
        Check("small text can be read on every surface", new[] { "Bg0", "Bg1", "Bg2" }.All(b => Contrast("TextFaint", b) >= 4.45) && new[] { "Bg3", "AccentSoft" }.All(b => Contrast("TextDim", b) >= 4.45), $"{Contrast("TextFaint", "Bg2"):0.00} {Contrast("TextDim", "AccentSoft"):0.00}");

        // the bar: everything on one line in the middle of 52 points, sizes, room for the window buttons
        w.ShowCare("Security"); Pump(0.5); var home = Tipped(w, "ui.top.backhome.tip"); var logo = Tipped(w, "ui.top.logo.tip"); var set = Tipped(w, "ui.top.settings.tip"); var help = Tipped(w, "ui.top.help.tip");
        var box = All<TextBox>(w).First(t => t.PlaceholderText == Loc.T("ui.search.hint")); var field = box.FindAncestorOfType<Border>(); var page = All<TextBlock>(w).First(t => t.FontSize == 17 && t.Text == Loc.T("launch.section.care"));
        var line = new Control[] { logo, home, page, field, set, help, All<Image>(logo).First() }; Check("bar: everything on one line", line.All(c => Math.Abs(Place(c, w).Center.Y - MainWindow.TitleBar / 2) <= 1), string.Join(" ", line.Select(c => Place(c, w).Center.Y)));
        Check("bar: sizes", MainWindow.TitleBar == 52 && home.Bounds.Height == 34 && home.FontSize == 14 && home.FontWeight == FontWeight.Medium && logo.Bounds.Height == 36 && All<Image>(logo).First().Bounds.Width == 28 && field.Bounds.Height == 34 && box.FontSize == 14 && set.Bounds.Size == new Size(36, 36) && help.Bounds.Size == new Size(36, 36) && All<GlyphIcon>(set).First().Size == 18, $"{home.Bounds.Size} {logo.Bounds.Size} {field.Bounds.Size} {set.Bounds.Size}");
        Check("bar: the way home looks like a button without the mouse on it", home.Background is ISolidColorBrush { Color: { A: 255 } bg } && bg != ((ISolidColorBrush)w.Background).Color && home.BorderBrush is ISolidColorBrush { Color.A: 255 } && All<GlyphIcon>(home).First() is { Glyph: "\uE80F", Size: 16 } && home.Foreground == Ui.Res("Text"), home.Background);
        Rect Mark() => Place(All<Image>(logo).First(), w); Check("bar: room for the window buttons", Mark().X == 92, Mark().X); Check("bar: search is 420 wide at the right", field.Bounds.Width == 420 && Place(set, w).X - Place(field, w).Right == 12, $"{field.Bounds.Width} {Place(set, w).X - Place(field, w).Right}");
        double x = Place(field, w).X; w.WindowState = WindowState.FullScreen; Pump(0.4); Check("bar: at the edge in full screen", Mark().X == 16, Mark().X); w.WindowState = WindowState.Normal; Pump(0.4);
        double width = w.Width; w.Width = w.MinWidth; Pump(0.4); var narrow = Place(field, w); Check("bar: nothing overlaps in the smallest window", Place(page, w).Right + 16 <= narrow.X + 0.5 && narrow.Width >= 240 && narrow.Right < Place(set, w).X && page.Bounds.Width >= page.DesiredSize.Width - 1, $"{Place(page, w).Right} {narrow}"); shot("1b-narrow"); w.Width = width; Pump(0.4);

        // clicks go to the buttons, the rest of the bar moves the window
        int moved = w.BarPressesForTest; Click(w, home); Check("bar: a click on Home leads home", !home.IsEffectivelyVisible && w.BarPressesForTest == moved); Check("search stands at the same place on every page", Place(field, w).X == x, Place(field, w).X);
        Click(w, set); Check("bar: a click opens Settings", w.OverlayOpen && w.BarPressesForTest == moved);
        var knobs = All<ToggleSwitch>(w).SelectMany(s => s.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()).ToList(); Check("switches have a large knob", knobs.Count >= 4 && knobs.All(k => k.Bounds.Size == new Size(16, 16)), string.Join(" ", knobs.Select(k => k.Bounds.Size).Distinct()));
        var hint = box.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == Loc.T("ui.search.hint")); Check("the grey hint can be read", hint.Opacity == 1 && (hint.Foreground as ISolidColorBrush)?.Color == ((ISolidColorBrush)Ui.Res("TextFaint")).Color, $"{hint.Opacity} {hint.Foreground}");
        Press(Key.Escape); Check("Esc closes Settings", !w.OverlayOpen);
        w.MouseDown(Place(field, w).TopLeft + new Vector(14, 17), MouseButton.Left); w.MouseUp(Place(field, w).TopLeft + new Vector(14, 17), MouseButton.Left); Pump(0.3); Check("bar: a click on the magnifier puts the keyboard into the search", box.IsFocused && w.BarPressesForTest == moved);
        var free = new Point(Place(logo, w).Right + 60, 26); w.MouseDown(free, MouseButton.Left); w.MouseUp(free, MouseButton.Left); Pump(0.3); Check("bar: a free place moves the window", w.BarPressesForTest == moved + 1, w.BarPressesForTest - moved);

        // leaving a page, and the keys back
        Press(Key.D3, cmd); w.SearchFor("rapor"); Pump(0.8); Press(Key.Left, cmd); Check("⌘← stays in the text", box.IsEffectivelyVisible && box.Text == "rapor" && All<ListBox>(w).Any()); Press(Key.OemOpenBrackets, cmd); Pump(0.4);
        Check("⌘[ leads home, the search is empty and without the keyboard", All<TextBlock>(w).Any(t => t.Text == Loc.T("launch.title")) && string.IsNullOrEmpty(box.Text) && !box.IsFocused, $"{box.Text} {box.IsFocused}");
        Press(Key.D3, cmd); w.ShowCare("Xcode"); Pump(0.3); Press(Key.Left, cmd); Check("⌘← is one step back: the cleanup", All<CleanerPage>(w).Any()); Press(Key.Left, cmd); Check("⌘← then leads home", All<TextBlock>(w).Any(t => t.Text == Loc.T("launch.title")));

        // the disk page in the sizes of a small MacBook, while a disk is read, and with the keyboard in the list
        var film = Scanner.Walk(w.DriveRoots[0]).First(n => n.Name == "Doğum günü.mp4"); w.ShowInMap(film); Pump(0.6); Press(Key.Down); shot("4b-keyboard"); double tall = w.Height; w.Width = 1280; w.Height = 790; Pump(0.6); shot("4c-1280"); w.Width = w.MinWidth; w.Height = w.MinHeight; Pump(0.6); shot("4d-smallest");
        var tools = new[] { "ui.map.open.tip", "ui.map.explorer.tip", "ui.map.move.tip" }.Select(k => Tipped(w, k)).ToList(); Check("disk page: icons only in a small window", tools.All(b => !All<TextBlock>(b).Any() && b.Bounds.Width < 40)); Check("disk page: names stay readable in the smallest window", All<TextBlock>(w).First(t => t.Text == "Ekran kaydı.mov").Bounds is { Width: > 90 }); w.Width = width; w.Height = tall; Pump(0.5); Check("disk page: with words when there is room", tools.All(b => All<TextBlock>(b).Any()));
        Check("the disk has a name, not a path", All<TextBlock>(w).Count(t => t.Text == "Macintosh HD") >= 2 && Tipped(w, "ui.map.drives.tip").Height == 34 && HitRow.From(Scanner.Walk(w.DriveRoots[0]).First(n => n.Name == "Applications")).Folder == "Macintosh HD");
        w.ReadingForTest(); Pump(0.3); shot("4e-reading"); Check("an empty disk page says that the disk is read", All<TextBlock>(w).Any(t => t.Text == Loc.T("main.drive.scanning")) && All<ProgressBar>(w).Any(b => b.IsIndeterminate)); w.ShowInMap(film); Pump(0.4); Check("  and shows it afterwards", !All<ProgressBar>(w).Any(b => b.IsIndeterminate));
        Menus(w); Click(w, help); shot("8g-help"); Press(Key.Escape);
        Check("menu bar icon: shortcuts as menu keys", App.MenuGesture("⌃⌥S") == new KeyGesture(Key.S, KeyModifiers.Control | KeyModifiers.Alt) && App.MenuGesture("⇧⌘Space") == new KeyGesture(Key.Space, KeyModifiers.Shift | KeyModifiers.Meta) && App.MenuGesture("⌘F9")?.Key == Key.F9 && App.MenuGesture("⌥⌘Ş") == null && App.MenuGesture("⌘⌫") == null && App.MenuGesture(null) == null);

        PolishTests(w, shot); AppIcons(w);

        // Return: confirms what can be undone, never what can't
        var sure = w.Ask("a", "b", "c", true, noReturn: true); Pump(0.3); Press(Key.Enter); bool still = !sure.IsCompleted; Press(Key.Escape); Check("a question about deleting for good: Return does nothing, Esc says no", still && sure.IsCompleted && !sure.Result);
        sure = w.Ask("a", "b", "c", true, noReturn: true); Pump(0.3); var red = All<Button>(w).Last(b => b.Classes.Contains("danger")); var no = All<Button>(w).Last(b => Equals((b.Content as TextBlock)?.Text, Loc.T("dialog.cancel"))); Check("Cancel stands left of the action, both wide enough", Place(no, w).Right <= Place(red, w).X && no.Bounds.Width >= 84 && red.Bounds.Width >= 84); Click(w, red); Check("the red button works", sure.IsCompleted && sure.Result);
        sure = w.Ask("a", "b", "c", true); Pump(0.3); Press(Key.Enter); Check("a question about the Trash: Return confirms", sure.IsCompleted && sure.Result);
        w.ShowCare("Cleaner"); Pump(8, () => All<CheckBox>(w).Any(c => c.IsChecked == true)); var go = All<Button>(w).First(b => b.Classes.Contains("accent")); Click(w, go); bool asked = w.OverlayOpen; Press(Key.Enter); Check("the cleanup asks, and Return doesn't start it", asked && w.OverlayOpen); Press(Key.Escape);
        w.ShowCare("Uninstall"); Pump(0.5); w.ShowCare("Security"); w.KeyPress(Key.OemOpenBrackets, cmd, PhysicalKey.BracketLeft, null); Pump(0.3);
    }

    /// <summary>The menu bar: complete, all in one language, and no key twice.</summary>
    static void Menus(MainWindow w)
    {
        var app = NativeMenu.GetMenu(Application.Current);
        // on a Mac with a screen Avalonia adds these itself (--windowtest looks at the real ones)
        if (!app.Items.OfType<NativeMenuItem>().Any(i => i.Header == "Services")) foreach (var h in new[] { "Services", "Hide Tidy", "Hide Others", "Show All", "Quit" }) app.Add(new NativeMenuItem(h));
        App.NameMenu(); Check("menus: the app's own, all in one language", MenuNames(app) == Texts("about settings check services hide hideothers showall quit"), MenuNames(app));
        var bar = NativeMenu.GetMenu(w); Check("menus: File, Edit, View, Window, Help", MenuNames(bar) == Texts("file edit view window help"), MenuNames(bar)); var subs = bar.Items.OfType<NativeMenuItem>().Select(i => i.Menu).ToList();
        Check("menus: their entries", string.Join(" / ", subs.Select(MenuNames)) == string.Join(" / ", new[] { "folder close", "cut copy paste all", "home disk search care map", "minimize zoom", "tidyhelp" }.Select(Texts)), string.Join(" / ", subs.Select(MenuNames)));
        var items = app.Items.Concat(subs.SelectMany(m => m.Items)).OfType<NativeMenuItem>().Where(i => i.Gesture != null).ToList(); Check("menus: every key once", items.Count == 12 && items.Select(i => i.Gesture).Distinct().Count() == items.Count, string.Join(" ", items.Select(i => i.Gesture)));
        void Run(int menu, string key) => RunMenu(w, menu, key);
        bool Disks() => All<TextBlock>(w).Any(t => t.Text == Loc.T("ui.home.title")); void Key1() { w.KeyPress(Key.D1, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, PhysicalKey.Digit1, "1"); Pump(0.3); }
        Run(2, "home"); w.MenusForTest = true; Key1(); bool twice = Disks(); int runs = w.MenuRunsForTest; Run(2, "disk"); bool once = Disks() && w.MenuRunsForTest == runs + 1; w.MenusForTest = false; Run(2, "home"); Key1(); Check("menus: with a menu bar a key works through the menu only, without one in the window", !twice && once && Disks(), $"{twice} {once}");
        Run(2, "care"); Check("menus: View leads to the page", All<CareView>(w).Any()); Run(2, "search"); Pump(0.4); var box = All<TextBox>(w).First(t => t.PlaceholderText == Loc.T("ui.search.hint")); box.Text = "rapor"; Pump(0.5); Run(1, "all"); Check("menus: Select All goes to the text field", box.IsFocused && box.SelectedText == "rapor", box.SelectedText);
        _ = w.Ask("a", "b", "c"); Pump(0.3); Run(2, "home"); Check("menus: an open question keeps the page", w.OverlayOpen && box.Text == "rapor"); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Pump(0.3);
        Run(2, "map"); Check("menus: Map only where there is a map", subs[2].Items.OfType<NativeMenuItem>().Last() is { IsEnabled: false }); if (w.SettingsForTest.ShowMap) Run(2, "map");
        Run(4, "tidyhelp"); Check("menus: Help opens", w.OverlayOpen); w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Pump(0.3); Run(2, "home");
    }

    /// <summary>Chooses an entry of File, Edit, View, Window or Help (0 to 4).</summary>
    static void RunMenu(MainWindow w, int menu, string key)
    {
        var i = NativeMenu.GetMenu(w).Items.OfType<NativeMenuItem>().ElementAt(menu).Menu.Items.OfType<NativeMenuItem>().First(i => i.Header == Loc.T("mac.bar." + key)); ((INativeMenuItemExporterEventsImplBridge)i).RaiseClicked(); Pump(0.4);
    }

    static string MenuNames(NativeMenu m) => string.Join(" | ", m.Items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).Select(i => i.Header));
    static string Texts(string keys) => string.Join(" | ", keys.Split(' ').Select(k => Loc.T("mac.bar." + k)));

    // ---------- a real Mac with a desktop ----------

    static int WindowTest(string dir)
    {
        if (!OperatingSystem.IsMacOS()) { Console.WriteLine("SKIPPED  the window test needs a Mac"); return 0; }
        if (!AppPaths.IsOverride) { Console.WriteLine("FAIL  set CREAPS_DATA_DIR: this test writes settings"); return 1; }
        Directory.CreateDirectory(dir);
        new Settings { Width = 1200, Height = 740, TrayHintShown = true, CheckForUpdatesAutomatically = false, QuickKey = "", Language = Loc.Lang, Version = 2 }.Save();
        new Thread(() => { Thread.Sleep(280_000); Console.WriteLine("FAIL  timed out"); Environment.Exit(1); }) { IsBackground = true }.Start();
        Program.Build().AfterSetup(_ => DispatcherTimer.RunOnce(async () =>
        {
            try { await WindowSteps(App.Main, dir); } catch (Exception e) { Check("no exception", false, e); }
            Console.WriteLine($"{_ok} passed, {_fail} failed"); Environment.Exit(_fail == 0 ? 0 : 1);
        }, TimeSpan.FromSeconds(5))).StartWithClassicDesktopLifetime(Array.Empty<string>());
        return 1;
    }

    static async Task WindowSteps(MainWindow w, string dir)
    {
        static Task Wait(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds));
        Task Picture(string name) => Files.Tool("/usr/sbin/screencapture", 20_000, "-x", Path.Combine(dir, name + ".png"));
        Point Mid(Control c) => Place(c, w).Center;
        w.BringToFront(); await Wait(1); w.ShowCare("Security"); await Wait(1); Console.WriteLine($"window {w.Position} {w.ClientSize}, active: {w.IsActive}");
        var home = Tipped(w, "ui.top.backhome.tip"); var set = Tipped(w, "ui.top.settings.tip"); var logo = Tipped(w, "ui.top.logo.tip"); var box = All<TextBox>(w).First(t => t.PlaceholderText == Loc.T("ui.search.hint"));
        Point Free() => new(Place(box, w).X - 41, 26);   // just left of the search field

        // everything the window hears from the real mouse, at every stage: a window that is deaf after full screen would show here
        var heard = new List<string>(); void Hear(string what, PointerEventArgs e) => heard.Add($"{what} {e.GetPosition(w).X:0},{e.GetPosition(w).Y:0} {(e.Source as Control)?.GetType().Name}");
        w.AddHandler(InputElement.PointerPressedEvent, (_, e) => Hear("down", e), Avalonia.Interactivity.RoutingStrategies.Tunnel, true); w.AddHandler(InputElement.PointerReleasedEvent, (_, e) => Hear("up", e), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        w.AddHandler(InputElement.PointerCaptureLostEvent, (_, e) => heard.Add("capture lost " + (e.Source as Control)?.GetType().Name), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        async Task Heard(string when)
        {
            if (!MacNative.MayUseMouse) return;
            foreach (var (what, at) in new[] { ("body", new Point(700, w.ClientSize.Height - 120)), ("bar", Free() + new Vector(-60, 0)), ("body again", new Point(700, w.ClientSize.Height - 120)) })
            {
                var got = new List<string>(); string top = MacNative.OnTopAt(w, at);
                for (int i = 0; i < 4; i++) { heard.Clear(); var p = w.PointToScreen(at); MacNative.PostMouse(p, 5); await Wait(0.25); MacNative.PostMouse(p, 1); await Wait(0.06); MacNative.PostMouse(p, 2); await Wait(0.5); got.Add(heard.Any(h => h.StartsWith("down")) ? "heard" : heard.Count > 0 ? "part" : "nothing"); }
                Console.WriteLine($"      {when}, {what}: {string.Join(" ", got)}   {top}");
            }
        }
        await Heard("opened");

        // the system's window buttons, in line with the logo, and what lies under a click in the bar
        foreach (var when in new[] { "opened", "resized", "full screen and back" })
        {
            if (when == "resized") { w.Width = 1080; w.Height = 700; await Wait(1); }
            if (when == "full screen and back")
            {
                w.WindowState = WindowState.FullScreen; await Wait(4); await Picture("full-screen");
                if (w.WindowState == WindowState.FullScreen) Check("full screen: the logo is at the edge", Place(logo, w).X == 7, Place(logo, w).X); else Console.WriteLine("NOTE  this machine has no full screen");
                w.WindowState = WindowState.Normal;
                // a slow Mac needs long for the way back, and until then macOS takes every click itself
                var way = System.Diagnostics.Stopwatch.StartNew(); while (way.Elapsed.TotalSeconds < 60 && w.ClientSize.Width > 1200) await Wait(0.5); await Wait(4); Console.WriteLine($"      back from full screen after {way.Elapsed.TotalSeconds:0} s, {w.ClientSize}");
            }
            Console.WriteLine("window buttons"); var (x, y, _) = MacNative.WindowButtonPlace(w, Mid(home)); Check(when + ": window buttons in the middle of the bar", Math.Abs(y - MainWindow.TitleBar / 2) <= 1.5 && x is > 20 and < 40, $"{x:0.0},{y:0.0}");
            foreach (var (name, c) in new (string, Control)[] { ("Home", home), ("settings", set), ("search", box) }) { var hit = MacNative.WindowButtonPlace(w, Mid(c)).hit; Check($"{when}: {name} can be reached", hit?.StartsWith("Avn") == true, hit); }
            await Picture("window-" + when.Split(' ')[0]);
            if (when != "opened") await Heard(when);
        }

        // clicks handed to the window by macOS's own way
        async Task Tap(Control c, Func<Point, Task> press) { await press(Mid(c)); await Wait(0.7); }
        async Task Clicks(string how, Func<Point, Task> press)
        {
            w.ShowCare("Security"); await Wait(0.5); int moved = w.BarPressesForTest;
            await Tap(home, press); Check(how + ": Home leads home", !home.IsEffectivelyVisible); w.ShowCare("Security"); await Wait(0.5);
            await Tap(set, press); Check(how + ": the settings open", w.OverlayOpen); w.CloseCardForTest(); await Wait(0.5);
            await Tap(box, press); Check(how + ": the search gets the keyboard", box.IsFocused); Check(how + ": none of these moved the window", w.BarPressesForTest == moved);
        }
        Console.WriteLine("clicks"); await Clicks("click", async p => { MacNative.SendMouse(w, p, true); await Wait(0.05); MacNative.SendMouse(w, p, false); });

        // the real mouse, if this machine lets a program use it
        if (MacNative.MayUseMouse)
        {
            Console.WriteLine("real mouse"); async Task Mouse(PixelPoint at, uint type) { MacNative.PostMouse(at, type); await Wait(0.06); }
            async Task Press(Point p) { var at = w.PointToScreen(p); await Mouse(at, 5); await Wait(0.2); await Mouse(at, 1); await Wait(0.05); await Mouse(at, 2); }
            async Task Try(string name, Func<Control> c, Func<bool> done)
            {
                w.ShowCare("Security"); await Wait(0.6); int right = 0; for (int i = 0; i < 3; i++) { heard.Clear(); await Press(Mid(c())); await Wait(0.8); bool ok = done(); if (ok) right++; Console.WriteLine($"      {name}, try {i + 1}: {(ok ? "works" : "NOTHING")}  [{string.Join(" | ", heard)}] active {w.IsActive}"); w.CloseCardForTest(); w.ShowCare("Security"); await Wait(0.6); }
                Check("real mouse, three times: " + name, right == 3, right);
            }
            await Try("a button below the bar (care menu)", () => All<ToggleButton>(w).Where(b => b.Classes.Contains("side")).ElementAt(5), () => !All<SecurityPage>(w).Any());
            await Try("Home", () => home, () => !home.IsEffectivelyVisible); await Try("settings", () => set, () => w.OverlayOpen);
            await Clicks("real mouse", Press);
            async Task<PixelVector> Drag(Point from)
            {
                var start = w.PointToScreen(from); var before = w.Position; await Mouse(start, 5); await Mouse(start, 1); for (int i = 1; i <= 10; i++) await Mouse(start + new PixelVector(6 * i, 4 * i), 6); await Mouse(start + new PixelVector(60, 40), 2); await Wait(0.8);
                return new PixelVector(w.Position.X - before.X, w.Position.Y - before.Y);
            }
            w.ShowCare("Security"); await Wait(0.5); var by = await Drag(Free()); Check("real mouse: dragging the bar moves the window", Math.Abs(by.X - 60) <= 12 && Math.Abs(by.Y - 40) <= 12, by);
            by = await Drag(Mid(home)); Check("real mouse: dragging a button doesn't", by == default, by);
        }
        else { int n = w.BarPressesForTest; MacNative.SendMouse(w, Free(), true); MacNative.SendMouse(w, Free(), false); await Wait(0.5); Check("a press on a free place of the bar moves the window", w.BarPressesForTest == n + 1, w.BarPressesForTest - n); Console.WriteLine("SKIPPED  real mouse: this process may not use it"); }

        // menus: Avalonia's own entries found and named, each key once
        var names = MenuNames(NativeMenu.GetMenu(Application.Current)); Check("menu bar: every item in one language", names == Texts("about settings check services hide hideothers showall quit"), names); Check("menu bar: macOS has the window's menus", NativeMenu.GetIsNativeMenuExported(w));
        Console.WriteLine("menu keys"); w.BringToFront(); w.ShowCare("Security"); await Wait(0.5); int runs = w.MenuRunsForTest; MacNative.SendCommandKey(w, 18, "1"); await Wait(0.7); Check("⌘1 works once, through the menu", w.MenuRunsForTest == runs + 1 && All<TextBlock>(w).Any(t => t.Text == Loc.T("ui.home.title")), w.MenuRunsForTest - runs);
        MacNative.SendCommandKey(w, 123, "\uF702", arrow: true); await Wait(0.7); Check("⌘← leads home", All<TextBlock>(w).Any(t => t.Text == Loc.T("launch.title")));
        MacNative.SendCommandKey(w, 43, ","); await Wait(0.7); Check("⌘, opens the settings", w.OverlayOpen); w.CloseCardForTest(); await Wait(0.4);
        MacNative.SendCommandKey(w, 19, "2"); await Wait(0.7); box.Text = ""; box.Focus(); var kept = await w.Clipboard.TryGetTextAsync();
        await w.Clipboard.SetTextAsync("tidy"); MacNative.SendCommandKey(w, 9, "v"); await Wait(0.7); Check("⌘V pastes once", box.Text == "tidy", box.Text);         MacNative.SendCommandKey(w, 0, "a"); await Wait(0.4); Check("⌘A selects the text", box.SelectedText == "tidy", box.SelectedText); await Picture("menus");
        // a drop-down list is a window of its own on a Mac
        var scope = await ScopeList(w, Wait); await Picture("location"); Check("location: the list opens below its button, the choice has a check", Math.Abs(scope.off.X) <= 2 && scope.off.Y is >= 0 and <= 10 && scope.marked == Loc.T("main.scope.all"), $"{scope.off} {scope.marked}"); w.ScopeMenuForTest.Close(); await Wait(0.4);
        // the quick search window has no menus of its own: its keys must not end up in the main window behind it
        App.ShowQuick(); await Wait(1); var q = (Application.Current.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows.OfType<QuickWindow>().FirstOrDefault(); var words = q == null ? null : All<TextBox>(q).First();
        if (q != null) { MacNative.SendCommandKey(q, 9, "v"); await Wait(0.7); } Check("quick search: ⌘V pastes there, once", words?.Text == "tidy" && box.Text == "tidy", $"{words?.Text} / {box.Text}"); await Picture("quick"); if (q != null) { MacNative.SendCommandKey(q, 13, "w"); await Wait(0.7); } Check("quick search: ⌘W closes only that window", q is { IsVisible: false } && w.IsVisible);
        if (kept != null) await w.Clipboard.SetTextAsync(kept); else await w.Clipboard.ClearAsync(); w.BringToFront(); await Wait(0.5);
        MacNative.SendCommandKey(w, 13, "w"); await Wait(1); Check("⌘W closes the window, Tidy goes on", !w.IsVisible); w.BringToFront(); await Wait(1); var (_, again, _) = MacNative.WindowButtonPlace(w, Mid(logo)); Check("opened again: window buttons in the middle of the bar", w.IsVisible && Math.Abs(again - MainWindow.TitleBar / 2) <= 1.5, again);
    }
}
#endif
