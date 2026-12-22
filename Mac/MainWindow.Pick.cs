using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Tidy;

/// <summary>One line of a question where the user chooses what goes.</summary>
public sealed record PickItem(string Path, bool On, string Note = null);

public partial class MainWindow
{
    /// <summary>A question with a checkbox for every item. Returns the ticked paths, none if the user keeps everything.</summary>
    public Task<List<string>> AskPick(string title, string text, string ok, string cancel, IReadOnlyList<PickItem> items)
    {
        var done = new TaskCompletionSource<List<string>>(); Control layer = null; var boxes = new List<(PickItem i, CheckBox c)>(); Button okb = null;
        List<string> Picked() => boxes.Where(b => b.c.IsChecked == true).Select(b => b.i.Path).ToList();
        void Close(bool r) { if (r && Picked().Count == 0) return; Root.Children.Remove(layer); done.TrySetResult(r ? Picked() : new()); }
        var list = Ui.Col(10);
        foreach (var i in items)
        {
            var words = Ui.Col(1, new TextBlock { Text = i.Path, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Res("Text") }); words.VerticalAlignment = VerticalAlignment.Center;
            if (i.Note != null) words.Children.Add(Ui.Text(i.Note, 11.5, "TextDim", wrap: true));
            var c = new CheckBox { IsChecked = i.On, Content = words, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            c.IsCheckedChanged += (_, _) => okb.IsEnabled = Picked().Count > 0; boxes.Add((i, c)); list.Children.Add(c);
        }
        okb = Ui.Button(null, ok, () => Close(true), "danger"); okb.MinWidth = 96; okb.IsEnabled = Picked().Count > 0;
        var buttons = Ui.Row(8, Ui.Button(null, cancel, () => Close(false)), okb); buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 10, 0, 0);
        var body = Ui.Col(12, Ui.Text(title, 17, weight: FontWeight.SemiBold), new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Res("TextDim"), LineHeight = 20 },
            Ui.Card(new ScrollViewer { MaxHeight = 260, Content = list }, new Thickness(12, 10), 8, "Bg0"), buttons);
        layer = Overlay(body, 600, () => Close(false), () => Close(true));
        return done.Task;
    }
}
