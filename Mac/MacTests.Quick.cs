#if LOCAL_TESTS
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Tidy;

/// <summary>Tests of the quick search window and of file pictures.</summary>
static partial class MacTests
{
    /// <summary>A sunset; its left third is red and its right third blue when <paramref name="plain"/> (to tell mirrored or swapped colours).</summary>
    static byte[] Photo(int w, int h, uint sky, bool plain = false)
    {
        using var s = SKSurface.Create(new SKImageInfo(w, h)); var c = s.Canvas; using var p = new SKPaint { IsAntialias = true };
        if (plain) { c.Clear(SKColors.White); p.Color = SKColors.Red; c.DrawRect(0, 0, w / 3f, h, p); p.Color = SKColors.Blue; c.DrawRect(w * 2 / 3f, 0, w / 3f, h, p); p.Color = SKColors.Black; c.DrawRect(0, 0, w, h / 8f, p); }
        else
        {
            using var shade = SKShader.CreateLinearGradient(new(0, 0), new(0, h), new[] { new SKColor(sky), new SKColor(0xFFFFD9A0) }, SKShaderTileMode.Clamp); p.Shader = shade; c.DrawRect(0, 0, w, h, p); p.Shader = null;
            p.Color = new SKColor(0xFFFFF3C4); c.DrawCircle(w * 0.7f, h * 0.35f, h * 0.12f, p); p.Color = new SKColor(0xFF31434F); using var hill = new SKPath(); hill.MoveTo(0, h); hill.LineTo(0, h * 0.7f); hill.CubicTo(w * 0.3f, h * 0.35f, w * 0.5f, h, w, h * 0.55f); hill.LineTo(w, h); hill.Close(); c.DrawPath(hill, p);
            var dice = new Random(w); for (int k = 0; k < 9000; k++) { p.Color = new SKColor(255, 255, 255, (byte)dice.Next(60)); c.DrawCircle(dice.Next(w), dice.Next(h), 1.5f, p); }   // grain: a file under 25 KB isn't listed one by one
        }
        using var i = s.Snapshot(); using var d = i.Encode(SKEncodedImageFormat.Png, 90); return d.ToArray();
    }

    static Bitmap FakeIcon(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var n = Path.GetFileNameWithoutExtension(name); n = n.Length > 0 ? n : name; uint hue = 7; foreach (var ch in n) hue = hue * 31 + ch;
        using var s = SKSurface.Create(new SKImageInfo(256, 256)); using var p = new SKPaint { IsAntialias = true, Color = SKColor.FromHsv(hue % 360, 60, 90) }; s.Canvas.DrawRoundRect(24, 24, 208, 208, 46, 46, p);
        if (n == "Blackboard") { s.Canvas.Clear(); p.Color = new SKColor(0xFF101114); s.Canvas.DrawCircle(128, 128, 80, p); }   // dark, with a wide empty edge
        p.Color = n == "Blackboard" ? new SKColor(0xFF101114) : SKColors.White; using var f = new SKFont(SKTypeface.Default, 120); s.Canvas.DrawText(n[..1].ToUpperInvariant(), 128, 170, SKTextAlign.Center, f, p);
        using var i = s.Snapshot(); using var d = i.Encode(SKEncodedImageFormat.Png, 90); return new Bitmap(new MemoryStream(d.ToArray()));
    }

    static unsafe (byte r, byte g, byte b, byte a) Pixel(Bitmap b, double x, double y)
    {
        var s = b.PixelSize; var px = new byte[s.Width * s.Height * 4];
        fixed (byte* p = px) b.CopyPixels(new PixelRect(s), (IntPtr)p, px.Length, s.Width * 4);
        int i = ((int)(y * (s.Height - 1)) * s.Width + (int)(x * (s.Width - 1))) * 4; bool rgb = b.Format == PixelFormat.Rgba8888;   // what a PNG becomes on a Mac; Windows has BGRA
        return (px[i + (rgb ? 0 : 2)], px[i + 1], px[i + (rgb ? 2 : 0)], px[i + 3]);
    }

    /// <summary>
    /// The last part of the engine tests, on the main thread: what waits for an answer there goes on only while its message loop runs.
    /// </summary>
    static void Pictures(string box)
    {
        Console.WriteLine("pictures"); var all = PictureCalls(box); Pump(240, () => all.IsCompleted); Check("pictures: every call came back", all.IsCompleted); if (all.IsCompleted) all.GetAwaiter().GetResult();
    }

    /// <summary>The system calls behind file pictures.</summary>
    static async Task PictureCalls(string box)
    {
        const string Calc = "/System/Applications/Calculator.app"; box = Path.Combine(Path.GetFullPath(box), "resimler ğü"); Directory.CreateDirectory(box);
        int main = Environment.CurrentManagedThreadId; await Task.Delay(20); Check("pictures: the answer comes back on the main thread", main == Environment.CurrentManagedThreadId, main + " " + Environment.CurrentManagedThreadId);
        using (var own = new Bitmap(new MemoryStream(Photo(90, 60, 0, plain: true)))) Check("pictures: colours are read right", RedAndBlue(own), $"{own.Format} {Pixel(own, 0.1, 0.6)} {Pixel(own, 0.9, 0.6)}");
        Part("order of the pictures", 60); await PictureOrder();
        Part("a thread that hangs", 30); await WorkerTests();
        Part("icon files", 60); IconFiles(box);
        if (!OperatingSystem.IsMacOS()) return;
        Part("picture files", 60); PictureFiles(box);
        Part("names and running apps", 60);
        Console.WriteLine("apps and pointer"); Check("shown name of an app", MacNative.ShownName(Calc) is { Length: > 0 } n && !n.EndsWith(".app"), MacNative.ShownName(Calc));
        var open = MacNative.RunningApps(); Check("open apps", open.Any(o => o.EndsWith("/Finder.app")), string.Join(", ", open.Take(8).Select(Path.GetFileName)));
        Check("pointer", MacNative.Pointer() is { X: > -10000 and < 20000, Y: > -10000 and < 20000 } && !MacNative.LeftDown, MacNative.Pointer());
    }

    /// <summary>Fast typing while macOS is slow: what the last search shows on the screen is drawn next, and nothing of it is dropped.</summary>
    static async Task PictureOrder()
    {
        var order = new List<string>(); var gate = new TaskCompletionSource(); Thumbs.Clear(); Thumbs.TestWait = p => { order.Add(Path.GetFileNameWithoutExtension(p)); return gate.Task; };
        static List<HitRow> Rows(string name, int n) => Enumerable.Range(0, n).Select(i => HitRow.FromApp(new AppEntry { Name = name + i, Path = $"/nowhere/{name}{i}.app", Kind = "" })).ToList();
        var last = new List<HitRow>(); Thumbs.Ask(Rows("first", 44)); bool front = order.SequenceEqual(new[] { "first0", "first1", "first2", "first3" });
        // the best four are already there from the third letter on
        for (int s = 1; s <= 6; s++) Thumbs.Ask(last = Rows(s < 3 ? "early" + s + "-" : "best", 4).Concat(Rows("row" + s + "-", 40)).ToList());
        gate.SetResult(); for (int i = 0; i < 600 && !(Thumbs.Idle && order.Count >= 48); i++) await Task.Delay(50);
        Check("pictures: the first search starts with its best results", front, string.Join(" ", order.Take(4)));
        Check("pictures: the last search comes next, best results first", order.Skip(4).Take(44).SequenceEqual(last.Select(r => r.App.Name)), string.Join(" ", order.Skip(4).Take(12)));
        Check("pictures: none of it was dropped", last.All(r => r.ThumbAsked) && order.Distinct().Count() == order.Count, order.Count); Thumbs.TestWait = null; Thumbs.Clear();
    }

    static void QuickShots(MainWindow w, string dir, Action<string, Window> shot)
    {
        bool mac = OperatingSystem.IsMacOS(); var home = Path.GetFullPath(Environment.GetEnvironmentVariable("TIDY_HOME")); if (!mac) { Thumbs.Clear(); Thumbs.TestIcon = FakeIcon; }
        const string Sys = "/System/Applications/"; AppEntry A(string name, string path = null) => new() { Name = name, Path = path ?? Sys + name + ".app", Kind = Loc.T("mac.app") };
        if (!mac) w.AppsForTest(new[] { A("Calculator"), A("Calendar"), A("TextEdit"), A("Tatil Planı"), A("Catalog"), A("Safari", "/Applications/Safari.app"), A("System Settings"), A("Notes") }, Sys + "Calendar.app");
        w.ClearHistory(); w.Pins.RemoveAll(_ => true); w.Pins.AddRange(new[] { Sys + "System Settings.app", "/System/Library/CoreServices/Finder.app", Sys + "Calculator.app" });
        QuickWindow q = null; void Open() { QuickWindow.DraftForTest = ""; q = new QuickWindow(w); q.Show(); Pump(0.5); }
        void Type(string t) { q.KeyTextInput(t); Pump(0.9); }
        void Press(Key k, RawInputModifiers m = RawInputModifiers.None) { q.KeyPress(k, m, PhysicalKey.None, null); if (q.IsVisible) q.KeyRelease(k, m, PhysicalKey.None, null); Pump(0.4); }
        var cmd = mac ? RawInputModifiers.Meta : RawInputModifiers.Control;

        Open(); var place = (q.Position, q.Height, q.BoxForTest); var screen = q.Screens.Primary.WorkingArea; shot("10a-quick-empty", q);
        Check("quick search: bottom centre of the working area", Math.Abs(q.Position.X + q.Width / 2 - (screen.X + screen.Width / 2.0)) < 2 && q.Position.Y + q.Height is var end && end <= screen.Bottom && end > screen.Bottom - 12, $"{q.Position} {q.Width}x{q.Height} in {screen}");
        Type("tatil"); shot("10b-quick-search", q);
        Check("quick search finds files", q.ShownForTest.Count(r => r.Node != null) > 8, q.ShownForTest.Count); Check("quick search: the window doesn't move, the box stays", place == (q.Position, q.Height, q.BoxForTest), $"{place} / {(q.Position, q.Height, q.BoxForTest)}");
        Pump(20, () => q.ShownForTest.Count(r => r.Thumb != null) >= 4); Check("quick search: real pictures", q.ShownForTest.Count(r => r.Thumb != null) >= 4, q.ShownForTest.Count(r => r.Thumb != null));
        var first = q.CurrentForTest; Press(Key.Up); var up = q.CurrentForTest; Press(Key.Down); Check("quick search: arrows", first != null && up != first && q.CurrentForTest == first, up?.Name); q.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " "); q.KeyTextInput(" "); Pump(0.3); Check("quick search: Space is typed", q.GetVisualDescendants().OfType<TextBox>().First().Text == "tatil ");
        q.ChipForTest(4); Pump(0.7); Check("quick search: the PNG chip filters", q.ShownForTest.Count > 0 && q.ShownForTest.All(r => r.Node?.Name.EndsWith(".png") == true), q.ShownForTest.Count); shot("10c-quick-png", q);
        q.ChipForTest(1); Pump(0.7); Check("quick search: the video chip filters", q.ShownForTest.Count == 1, q.ShownForTest.Count);
        Press(Key.Tab); Pump(0.8); Check("quick search: Tab carries words and kind over", !q.IsVisible && w.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == "tatil") && w.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Any(t => Equals(t.Tag, Kind.Video) && t.IsChecked == true) && QuickWindow.DraftForTest == "");
        shot("10d-main-video", w); w.SearchFor("tatil"); Pump(1.2); shot("10e-main-pictures", w); w.SearchFor("ca"); Pump(0.8); shot("10f-main-apps", w);
        double wide = w.Width; w.Width = w.MinWidth; w.SearchFor("kaş"); Pump(1); shot("10m-main-narrow", w); Check("the preview is there in the smallest window too", w.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && ToolTip.GetTip(b) as string == Loc.T("ui.preview.open.tip"))); w.Width = wide; Pump(0.3);

        Open(); Type("cal"); Check("quick search: an app first", q.CurrentForTest?.App != null, q.CurrentForTest?.Name); shot("10g-quick-apps", q);
        Press(Key.Escape); Check("quick search: Esc clears the words first", q.IsVisible && q.GetVisualDescendants().OfType<TextBox>().First().Text is null or ""); Press(Key.Escape); Check("quick search: Esc then closes", !q.IsVisible);
        Open(); Type("rapor"); q.Leave(giveBack: true); Pump(0.2); var draft = QuickWindow.DraftForTest; q = new QuickWindow(w); q.Show(); Pump(0.8); Check("quick search: unfinished words are kept", draft == "rapor" && q.ShownForTest.Count >= 2 && w.RecentQueries.Contains("rapor"), draft); q.MenuForTest(0); Pump(0.4); shot("10h-quick-menu", q); q.Close(); Pump(0.2);

        // history, more pinned apps, dropping, moving and removing them
        foreach (var f in new[] { "Pictures/Tatil/Tatil Kaş.png", "Documents/rapor-son.pdf", "Movies/Tatil 2025.mov" }) w.RememberOpened(Path.Combine(home, f.Replace('/', Path.DirectorySeparatorChar)), "istanbul"); w.RememberOpened(Sys + "Calendar.app", "calendar"); w.RememberQuery("bütçe"); w.RememberQuery("tatil");
        Open(); Check("quick search: history", q.ShownForTest.Count == 4 && q.ShownForTest.Count(r => r.App != null) == 1, q.ShownForTest.Count); shot("10i-quick-history", q);
        var tiles = q.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is string).ToList(); Point Mid(Control c) => c.TranslatePoint(new Point(c.Bounds.Width * 0.75, c.Bounds.Height / 2), q) ?? default;
        q.MouseMove(Mid(tiles[0])); q.MouseDown(Mid(tiles[0]), MouseButton.Left); for (int i = 1; i <= 5; i++) q.MouseMove(Mid(tiles[0]) + (Mid(tiles[2]) - Mid(tiles[0])) * (i / 5.0)); q.MouseUp(Mid(tiles[2]), MouseButton.Left); Pump(0.3);
        Check("pinned apps: dragging changes the order", q.IsVisible && w.Pins.Count == 3 && w.Pins[2].Contains("System Settings") && w.Pins[0].Contains("Finder"), string.Join(", ", w.Pins.Select(Path.GetFileName)));
        void Drop(string path) { var item = q.StorageProvider.TryGetFileFromPathAsync(path).GetAwaiter().GetResult(); if (item == null) return; var d = new DataTransfer(); d.Add(DataTransferItem.CreateFile(item)); var at = new Point(q.BoxForTest.left + 80, q.BoxForTest.bottom - 20); q.DragDrop(at, RawDragEventType.DragEnter, d, DragDropEffects.Link, RawInputModifiers.None); q.DragDrop(at, RawDragEventType.DragOver, d, DragDropEffects.Link, RawInputModifiers.None); q.DragDrop(at, RawDragEventType.Drop, d, DragDropEffects.Link, RawInputModifiers.None); Pump(0.3); }
        var doc = Path.Combine(home, "Documents", "rapor-son.pdf"); Drop(doc); Drop(doc); Check("pinned apps: a dropped file, not twice", w.Pins.Count == 4 && w.Pins.Contains(doc), w.Pins.Count);
        w.Pins.Add(Sys + "TextEdit.app"); w.Pins.Add(Sys + "Notes.app"); q.Close(); Open(); Type("tatil"); shot("10j-quick-column", q);
        q.Height = 560; Pump(0.4); shot("10l-quick-low-screen", q); Check("quick search: on a low screen the list gives way", q.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Content is StackPanel { Children.Count: > 3 }).Bounds.Height is > 40 and < 270);
        w.Pins.Add("/Applications/Blackboard.app"); for (int i = 0; w.Pins.Count < PinGrid.Max - 1; i++) w.Pins.Add("/Applications/" + (char)('b' + i) + "x.app");
        Drop(Path.Combine(home, "Documents", "Notlar.txt")); Check("pinned apps: twenty-four fit", w.Pins.Count == 24, w.Pins.Count); Drop(Path.Combine(home, "Documents", "Bütçe 2026.xlsx")); Check("pinned apps: not one more, and it says so", w.Pins.Count == 24 && q.InfoForTest == Loc.F("qs.pin.full", 24), q.InfoForTest); q.Close();
        Open(); var full = q.BoxForTest; shot("10o-quick-full", q); Type("tatil"); shot("10p-quick-full-results", q); Check("pinned apps: the box doesn't move when results come", full == q.BoxForTest);
        tiles = q.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is string).ToList(); var last = w.Pins[23]; Check("pinned apps: two rows of twelve inside the window", tiles.Count == 24 && Mid(tiles[12]).Y > Mid(tiles[11]).Y && Mid(tiles[11]).X < q.Width - 20 && Mid(tiles[23]).Y < q.Height - 20, $"{Mid(tiles[11])} {Mid(tiles[23])}");
        q.MouseMove(Mid(tiles[23])); q.MouseDown(Mid(tiles[23]), MouseButton.Left); q.MouseMove(Mid(tiles[14])); q.MouseMove(Mid(tiles[1])); q.MouseUp(Mid(tiles[1]), MouseButton.Left); Pump(0.3); Check("pinned apps: dragging from one row to the other", w.Pins[2] == last && w.Pins.Count == 24, w.Pins.IndexOf(last));
        Type(""); q.GetVisualDescendants().OfType<TextBox>().First().Text = ""; q.ChipForTest(6); Pump(0.7); Check("quick search: the Apps chip", q.ShownForTest.Any(r => r.Node?.Name == "Blender.app") && q.ShownForTest.Any(r => r.Node?.Name == "Kurulum.dmg") && q.ShownForTest.All(r => Kinds.ProgramChip.Split(',').Any(e => r.Node.Name.EndsWith("." + e))), string.Join(", ", q.ShownForTest.Select(r => r.Name))); shot("10q-quick-apps-chip", q);
        q.KeyTextInput("cal"); Pump(0.7); Check("quick search: the Apps chip with a word shows apps", q.ShownForTest.Any(r => r.App != null)); q.ChipForTest(-1); q.GetVisualDescendants().OfType<TextBox>().First().Text = "Calculator.app"; Pump(0.7); Check("quick search: the full name of an app", q.CurrentForTest?.App?.Path.EndsWith("Calculator.app") == true, q.CurrentForTest?.Name);
        q.Close(); w.Pins.Clear(); Open(); Type("zzqxw"); shot("10k-quick-none", q); q.Close(); w.ClearHistory(); Pump(0.2); QuickWindow.DraftForTest = "";
        // closed with the red button: the pictures are given up after a while, and are there again when the window is
        w.SearchFor("tatil"); List<HitRow> Hits() => w.GetVisualDescendants().OfType<ListBox>().SelectMany(b => b.GetRealizedContainers()).Select(c => c.DataContext).OfType<HitRow>().ToList(); Pump(1.5); Pump(20, () => Hits().Count(r => r.Thumb != null) >= 4); int had = Hits().Count(r => r.Thumb != null), kept = Thumbs.Cached; var rows = Hits();
        w.SettingsForTest.Tray = true; MainWindow.KeepPictures = 0.4; w.Close(); bool hidden = !w.IsVisible; Pump(5, () => Thumbs.Cached == 0); Check("hidden window: pictures are given up", had >= 4 && kept > 0 && hidden && Thumbs.Cached == 0 && rows.All(r => r.Thumb == null && r.AppIcon == null), $"{had} {kept} {hidden} {Thumbs.Cached}");
        w.BringToFront(); Pump(20, () => Hits().Count(r => r.Thumb != null) >= had); Check("shown again: the pictures are back", Hits().Count(r => r.Thumb != null) >= had, Hits().Count(r => r.Thumb != null)); shot("10n-main-again", w); w.SettingsForTest.Tray = false; MainWindow.KeepPictures = 45;
        Check("quick search: results are drawn quickly", QuickWindow.FastestForTest < 120, QuickWindow.FastestForTest + " ms");
    }
}
#endif
