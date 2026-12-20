using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace Tidy;

/// <summary>A simple confirmation / information window that matches the app theme.</summary>
public static class Dialog
{
    public static bool Ask(Window owner, string title, string message, string okText, bool danger, string detail = null, bool cancelDefault = false)
        => Show(owner, title, message, okText, Loc.T("dialog.cancel"), danger, detail, cancelDefault);

    public static void Info(Window owner, string title, string message)
        => Show(owner, title, message, Loc.T("dialog.ok"), null, false, null);

    static bool Show(Window owner, string title, string message, string okText, string cancelText, bool danger, string detail, bool cancelDefault = false)
    {
        var app = Application.Current;
        var w = new Window
        {
            Owner = owner?.IsVisible == true ? owner : null,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            SizeToContent = SizeToContent.Height,
            Width = 460,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Title = title,
            Background = (Brush)app.FindResource("Bg1"),
            Foreground = (Brush)app.FindResource("Text"),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            UseLayoutRounding = true,
        };
        WindowChrome.SetWindowChrome(w, new WindowChrome { CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false });

        var root = new Border { BorderBrush = (Brush)app.FindResource("Bg4"), BorderThickness = new Thickness(1), Padding = new Thickness(22, 18, 22, 18) };
        var sp = new StackPanel();
        root.Child = sp;
        root.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { w.DragMove(); } catch { } };

        sp.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        sp.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)app.FindResource("TextDim"), LineHeight = 19 });
        if (!string.IsNullOrEmpty(detail))
        {
            sp.Children.Add(new Border
            {
                Background = (Brush)app.FindResource("Bg0"), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 12, 0, 0), MaxHeight = 170,
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock { Text = detail, FontFamily = new FontFamily("Consolas"), FontSize = 11.5, Foreground = (Brush)app.FindResource("TextDim"), TextWrapping = TextWrapping.Wrap } }
            });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        bool result = false;
        Button cancelBtn = null;
        if (cancelText != null)
        {
            var cancel = new Button { Content = cancelText, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            cancel.Click += (s, e) => { result = false; w.Close(); };
            buttons.Children.Add(cancel);
            cancelBtn = cancel;
        }
        var ok = new Button { Content = okText, MinWidth = 110, IsDefault = !(cancelDefault && cancelBtn != null), Style = (Style)app.FindResource("AccentButton") };
        if (danger) ok.Style = (Style)app.FindResource("DangerButton");
        ok.Click += (s, e) => { result = true; w.Close(); };
        buttons.Children.Add(ok);
        sp.Children.Add(buttons);
        w.Content = root;
        w.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) { result = false; w.Close(); e.Handled = true; }
            // Enter answers with the default button (Cancel for risky actions; Tab moves to the other one)
            else if (e.Key == Key.Enter) { result = Keyboard.FocusedElement == ok || (!(cancelDefault && cancelBtn != null) && Keyboard.FocusedElement != cancelBtn); w.Close(); e.Handled = true; }
        };
        if (cancelDefault && cancelBtn != null) { cancelBtn.IsDefault = true; w.Loaded += (s, e) => cancelBtn.Focus(); }
        w.ShowDialog();
        return result;
    }
}
