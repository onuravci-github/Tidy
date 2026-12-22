using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
#if MAC
using Avalonia;
using Avalonia.Media;
using Brush = Avalonia.Media.IBrush;
using ImageSource = Avalonia.Media.IImage;
#else
using System.Windows;
using System.Windows.Media;
#endif

namespace Tidy;

public abstract class Bindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    protected void Raise(string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A collection that adds/removes in bulk and sends a single "Reset" notification.</summary>
public sealed class BulkCollection<T> : ObservableCollection<T>
{
    List<T> L => (List<T>)Items;
    public void InsertRange(int index, IEnumerable<T> items) { L.InsertRange(index, items); Reset(); }
    public void RemoveRange(int index, int count) { if (count <= 0) return; L.RemoveRange(index, count); Reset(); }
    public void ReplaceAll(IEnumerable<T> items) { L.Clear(); L.AddRange(items); Reset(); }
    public int IndexOfRef(T item) => L.IndexOf(item);
    void Reset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public static class Palette
{
    public static readonly uint[] Colors =
    {
        0xFF5B8DEF, 0xFFF2994A, 0xFF3DDC97, 0xFFEB5757, 0xFFBB6BD9, 0xFFF2C94C,
        0xFF56CCF2, 0xFFFF8FB1, 0xFF9B8AFB, 0xFF8BD17C, 0xFFD4A373, 0xFF2EC4B6,
    };
    public const uint Other = 0xFF7D8590;
    public const uint Folder = 0xFFE8B04B;

    // Shared by the UI thread and background search threads, so it must be thread-safe (a plain Dictionary got corrupted).
    static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, SolidColorBrush> _brushes = new();
    public static SolidColorBrush Brush(uint argb) => _brushes.GetOrAdd(argb, static c =>
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c));
#if !MAC
        b.Freeze();
#endif
        return b;
    });
    /// <summary>A theme colour by name ("Text", "TextFaint"…).</summary>
#if MAC
    public static Brush Theme(string key) => Ui.Res(key);
#else
    public static Brush Theme(string key) => (Brush)Application.Current.FindResource(key);
#endif
    public static SolidColorBrush Soft(uint argb) => Brush((argb & 0x00FFFFFF) | 0x2A000000);

    /// <summary>Extension id → colour (the 12 types taking the most space get a colour).</summary>
    public static uint[] ExtColors = new uint[65536];
    public static uint Of(Node n) => n.IsDir ? Folder : (ExtColors[n.Ext] is uint c && c != 0 ? c : Other);
}

public static class Places
{
    /// <summary>The name to show for the top folder of a disk instead of its path ("Macintosh HD" rather than "/" on a Mac); null: the path is fine.</summary>
    public static Func<Node, string> DiskName = _ => null;
}

public sealed class TreeRow : Bindable
{
    public Node Node;
    public int Depth;
    public bool Expanded;
    public TreeRow(Node n, int depth) { Node = n; Depth = depth; }

    public Thickness Indent => new(Depth * 16 + 4, 0, 0, 0);
    public bool CanExpand => Node.IsDir && Node.Children != null && Node.Children.Length > 0;
    public string Chevron => CanExpand ? (Expanded ? "\uE70D" : "\uE76C") : "";
    public string Icon => Node.IsRoot ? "\uEDA2" : Node.IsDir ? (Expanded ? "\uE838" : "\uE8B7") : Node.IsSmall ? "\uE8FD" : Kinds.Glyph(Kinds.Of(Node));
    public Brush IconBrush => Palette.Brush(Node.IsDir ? Palette.Folder : Node.IsSmall ? Palette.Other : Palette.Of(Node));
#if MAC
    const string Quiet = "TextDim";   // can also be read on the selected row
#else
    const string Quiet = "TextFaint";
#endif
    public Brush NameBrush => Palette.Theme((Node.Flags & NodeFlags.Reparse) != 0 || Node.IsSmall ? Quiet : "Text");
    public string Name => (Node.Flags & NodeFlags.Reparse) != 0 ? Loc.F("rows.link", Node.Name) : Places.DiskName(Node) ?? Node.DisplayName;
    double Frac => Depth == 0 || Node.Parent == null || Node.Parent.Size <= 0 ? 1 : (double)Node.Size / Node.Parent.Size;
    public double BarWidth => Math.Max(Node.Size > 0 ? 2 : 0, Frac * 114);
    public Brush BarBrush => Palette.Brush(Depth switch { 0 => 0xFF7B6CFF, 1 => 0xFF7B6CFF, 2 => 0xFF5B8DEF, 3 => 0xFF2EC4B6, _ => 0xFF8BD17C });
    public string SizeText => Fmt.Size(Node.Size);
    public string PctText => Depth == 0 ? "" : Fmt.Pct(Frac);
    public string FilesText => Node.IsDir ? Fmt.Count(Node.Files) : "";
    public string DateText => Fmt.Date(Node.LastWrite);
#if MAC
    public bool DeniedVis => (Node.Flags & NodeFlags.Denied) != 0;
#else
    public Visibility DeniedVis => (Node.Flags & NodeFlags.Denied) != 0 ? Visibility.Visible : Visibility.Collapsed;
#endif
    public void Refresh() => Raise();
}

public sealed class HitRow : Bindable
{
    public Node Node;
    /// <summary>Set when the row is an app (Paint, Calculator…) instead of a file; Node is null then.</summary>
    public AppEntry App;
    public bool ThumbAsked;
    ImageSource _thumb;
    /// <summary>Windows thumbnail (image/video/PDF…); if missing, the type glyph is shown.</summary>
    public ImageSource Thumb { get => _thumb; set { _thumb = value; Raise(nameof(Thumb)); } }
    ImageSource _appIcon;
    /// <summary>For a file without a thumbnail, the Windows icon of the program that opens it.</summary>
    public ImageSource AppIcon { get => _appIcon; set { _appIcon = value; Raise(nameof(AppIcon)); Raise(nameof(GlyphVisibility)); } }
#if MAC
    public bool GlyphVisibility => _appIcon == null;
#else
    public Visibility GlyphVisibility => _appIcon == null ? Visibility.Visible : Visibility.Collapsed;
#endif
    public int Score;
    public string Name { get; set; }
    public string Pre { get; set; } = "";
    public string Mid { get; set; } = "";
    public string Post { get; set; } = "";
    public string Folder { get; set; }
    public string SizeText { get; set; }
    public string DateText { get; set; }
    /// <summary>Short type description such as "Image · JPG", "Folder", "PDF file".</summary>
    public string KindText { get; set; }
    public string Icon { get; set; }
    public Brush IconBrush { get; set; }
    public Brush IconBg { get; set; }

    public static HitRow From(Node n, int score = 0, int mpos = -1, int mlen = 0, bool fullFolder = true)
    {
        var name = n.Name;
        var r = new HitRow { Node = n, Score = score, Name = name };
        if (mpos >= 0 && mlen > 0 && mpos + mlen <= name.Length) { r.Pre = name[..mpos]; r.Mid = name.Substring(mpos, mlen); r.Post = name[(mpos + mlen)..]; }
        else r.Pre = name;
        r.Folder = n.Parent == null ? "" : Places.DiskName(n.Parent) ?? n.Parent.FullPath;
        r.SizeText = n.IsDir ? Fmt.Size(n.Size) : Fmt.Size(n.Size);
        r.DateText = Fmt.Ago(n.LastWrite);
        var kind = Kinds.Of(n);
        r.KindText = KindLabel(n, kind);
        r.Icon = Kinds.Glyph(kind);
        uint col = n.IsDir ? Palette.Folder : kind switch
        {
            Kind.Document => 0xFF5B8DEF, Kind.Image => 0xFF3DDC97, Kind.Video => 0xFFEB5757, Kind.Audio => 0xFFF2C94C,
            Kind.Archive => 0xFFD4A373, Kind.Program => 0xFF56CCF2, Kind.Code => 0xFFBB6BD9, _ => Palette.Other,
        };
        r.IconBrush = Palette.Brush(col);
        r.IconBg = Palette.Soft(col);
        return r;
    }

    public static HitRow FromApp(AppEntry a, int mpos = -1, int mlen = 0)
    {
        var name = a.Name;
        var r = new HitRow { App = a, Name = name, Folder = a.Running ? Loc.F("rows.app.running", a.Kind) : a.Kind, SizeText = "", DateText = "", KindText = a.Kind };
        Fold.Original(name, ref mpos, ref mlen);   // found in the folded name
        if (mpos >= 0 && mlen > 0 && mpos + mlen <= name.Length) { r.Pre = name[..mpos]; r.Mid = name.Substring(mpos, mlen); r.Post = name[(mpos + mlen)..]; }
        else r.Pre = name;
        r.Icon = "\uE71D"; // app-list glyph (until the real icon arrives)
        r.IconBrush = Palette.Brush(0xFF56CCF2);
        r.IconBg = Palette.Soft(0xFF56CCF2);
        return r;
    }

    static string KindLabel(Node n, Kind kind)
    {
        if (n.IsDir) return Loc.T("rows.kind.folder");
        string ext = (ExtTable.Name(n.Ext) ?? "").ToLowerInvariant();
        string up = string.IsNullOrEmpty(ext) ? "" : ext.ToUpperInvariant();
        string k = kind switch
        {
            Kind.Document => Loc.T("rows.kind.doc"), Kind.Image => Loc.T("rows.kind.image"), Kind.Video => Loc.T("rows.kind.video"), Kind.Audio => Loc.T("rows.kind.audio"),
            Kind.Archive => Loc.T("rows.kind.archive"), Kind.Program => Loc.T("rows.kind.program"),
            Kind.Code => ext is "blend" or "fbx" or "glb" or "gltf" or "obj" or "uproject" or "unity" ? "3D" : Loc.T("rows.kind.code"), _ => "",
        };
        if (k.Length == 0) return up.Length > 0 ? Loc.F("rows.kind.extfile", up) : Loc.T("rows.kind.file");
        return up.Length > 0 ? k + " · " + up : k;
    }
}

public sealed class ExtRow
{
    public ushort Ext;
    public string Name { get; set; }
    public Brush Swatch { get; set; }
    public string SizeText { get; set; }
    public string CountText { get; set; }
    public double BarWidth { get; set; }
}

public sealed class DriveCard : Bindable
{
    public string Root;          // "C:\"
    public Node Node;            // if scanned
    public Scanner Scanner;      // while scanning
    public long Used, Total, Free;
    public bool Indexed;         // scanned automatically at startup?
    /// <summary>Waiting for its turn to scan (another drive is being scanned); no progress shown.</summary>
    public bool Queued;
    /// <summary>File system and drive type ("NTFS", "FAT32 · removable").</summary>
    public string Format = "";
    public string Title { get; set; }
    /// <summary>The card's bottom line: total size · file system.</summary>
    public string Sub => Total > 0 ? Fmt.Size(Total) + (Format.Length > 0 ? " · " + Format : "") : Format;
    public string Icon { get; set; }
    public string State { get; set; } = "";
    public Brush StateBrush { get; set; }
    double Frac => Total <= 0 ? 0 : (double)Used / Total;
    bool Full => Total > 0 && Frac >= 0.9;
    /// <summary>Fill percentage (0–100), for the card's bar.</summary>
    public double UsedPct => Frac * 100;
    public string PctText => Total > 0 ? Loc.F("rows.pct", Frac * 100) : "";
    public double BarWidth => Total <= 0 ? 0 : 262.0 * Used / Total;
    public Brush BarBrush => Palette.Brush(Full ? 0xFFFF5C6C : 0xFF7B6CFF);
    public Brush PctBrush => Full ? Palette.Brush(0xFFFF5C6C) : Palette.Theme("Text");
    public string UsedText => Total > 0 ? Loc.F("rows.drive.used", Fmt.Size(Used)) : "";
    public string FreeText => Total > 0 ? Loc.F("rows.drive.free", Fmt.Size(Free)) : "";

    public void SetState(string text, uint color) { State = text; StateBrush = Palette.Brush(color); Raise(nameof(State)); Raise(nameof(StateBrush)); }
    public void RefreshSpace()
    {
        try { var d = new System.IO.DriveInfo(Root); if (d.IsReady) { Total = d.TotalSize; Free = d.TotalFreeSpace; Used = Total - Free; } } catch { }
        Raise(nameof(BarWidth)); Raise(nameof(BarBrush)); Raise(nameof(UsedText)); Raise(nameof(FreeText));
        Raise(nameof(UsedPct)); Raise(nameof(PctText)); Raise(nameof(PctBrush)); Raise(nameof(Sub));
    }
}
