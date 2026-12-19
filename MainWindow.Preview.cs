using System.Windows;
using System.Windows.Media;

namespace Tidy;

/// <summary>Thumbnails in the search results and the large preview of the selected file.</summary>
public partial class MainWindow
{
    const int RowThumb = 96, BigThumb = 512;
    HitRow _previewRow;

    void SetupPreview()
    {
        HitList.SelectionChanged += (s, e) => UpdatePreview();
        SearchView.SizeChanged += (s, e) => UpdatePreview();
        PreviewPane.SizeChanged += (s, e) => { if (PreviewPane.Visibility == Visibility.Visible) LayoutPreview(); };
        BtnPreviewOpen.Click += (s, e) => { if (_previewRow != null) OpenFromSearch(_previewRow.Node); };
        BtnPreviewReveal.Click += (s, e) => { if (_previewRow != null) RevealFromSearch(_previewRow.Node, true); };
        PreviewImage.MouseLeftButtonDown += (s, e) => { if (e.ClickCount == 2 && _previewRow != null) OpenFromSearch(_previewRow.Node); };
    }

    void HitThumb_Loaded(object sender, RoutedEventArgs e) => AskRowThumb((sender as FrameworkElement)?.DataContext as HitRow);
    void HitThumb_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => AskRowThumb(e.NewValue as HitRow);

    const int RowIcon = 48, BigIcon = 256;

    static void AskRowThumb(HitRow r)
    {
        if (r == null || r.ThumbAsked) return;
        r.ThumbAsked = true;
        if (r.Node.IsDir) return; // folders keep a plain icon
        bool thumb = Thumbs.Worth(r.Node);
        var path = r.Node.FullPath;
        void Set(Pic p) { if (p.IsIcon) r.AppIcon = p.Image; else r.Thumb = p.Image; }
        var c = Thumbs.Cached(path, RowThumb, thumb);
        if (c != null) { Set(c); return; }
        Thumbs.Request(path, RowThumb, RowIcon, thumb, Set);
    }

    /// <summary>
    /// Sizes the preview panel relative to the window: width is ~28% of the search area (320–460),
    /// the picture box is square but small enough to leave room for the name/info/buttons in the panel.
    /// </summary>
    void LayoutPreview()
    {
        double w = Math.Clamp(Math.Round(SearchView.ActualWidth * 0.28 / 8) * 8, 320, 460);
        if (Math.Abs(PreviewPane.Width - w) > 0.5) PreviewPane.Width = w;
        double inner = w - 32;                                   // Padding 16 + 16
        double room = PreviewPane.ActualHeight > 0 ? PreviewPane.ActualHeight - 32 - 230 : inner;
        double h = Math.Max(140, Math.Min(inner, room));
        // without a real picture (folder, program icon) use a plain, low area instead of a huge coloured box
        if (!_previewHasImage) h = Math.Min(h, 168);
        PreviewPicBox.Height = h;
    }

    bool _previewHasImage;

    void ShowPreviewPic(Pic p)
    {
        PreviewImage.Source = p != null && !p.IsIcon ? p.Image : null;
        PreviewAppIcon.Source = p != null && p.IsIcon ? p.Image : null;
        PreviewIconBox.Visibility = p == null || p.IsIcon ? Visibility.Visible : Visibility.Collapsed;
        // the icon / type glyph sits on a plain background (instead of a huge coloured box)
        PreviewIconBox.Background = (Brush)FindResource("Bg2");
        PreviewIcon.Visibility = p == null ? Visibility.Visible : Visibility.Collapsed;
        bool img = p != null && !p.IsIcon;
        if (img != _previewHasImage) { _previewHasImage = img; LayoutPreview(); }
    }

    void UpdatePreview()
    {
        var h = HitList.SelectedItem as HitRow;
        bool room = SearchView.ActualWidth >= 980;
        if (h == null || !room) { PreviewPane.Visibility = Visibility.Collapsed; _previewRow = null; return; }
        PreviewPane.Visibility = Visibility.Visible;
        LayoutPreview();
        if (h == _previewRow) return;
        _previewRow = h;

        var n = h.Node;
        PreviewName.Text = n.Name;
        PreviewFolder.Text = n.Parent?.FullPath ?? "";
        string kind = n.IsDir ? Loc.T("preview.folder") : (ExtTable.Name(n.Ext) is { Length: > 0 } ext ? Loc.F("preview.extfile", ext.ToUpperInvariant()) : Loc.T("preview.file"));
        PreviewMeta.Text = n.IsDir
            ? Loc.P("preview.meta.dir", n.Files, kind, Fmt.Size(n.Size), Fmt.Count(n.Files), Fmt.Date(n.LastWrite))
            : Loc.F("preview.meta.file", kind, Fmt.Size(n.Size), Fmt.Date(n.LastWrite));
        PreviewIcon.Text = h.Icon;
        PreviewIcon.Foreground = h.IconBrush;

        if (n.IsDir) { ShowPreviewPic(null); return; }
        bool thumb = Thumbs.Worth(n);
        var big = Thumbs.Cached(n.FullPath, BigThumb, thumb);
        // show what we already have first (the row's thumbnail / icon), then load the large one
        ShowPreviewPic(big ?? (h.Thumb != null ? new Pic(h.Thumb, false) : h.AppIcon != null ? new Pic(h.AppIcon, true) : null));
        if (big == null)
            Thumbs.Request(n.FullPath, BigThumb, BigIcon, thumb, p => { if (_previewRow == h) ShowPreviewPic(p); });
    }
}
