using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Tidy;

/// <summary>The quick search shortcut in Settings: the ready-made ones and "press your own".</summary>
public partial class MainWindow
{
    bool _recording; KeyMods _recordHeld; string _quickProblem;
    /// <summary>Set while Settings is open: shows the shortcut (or the problem with the pressed one) again.</summary>
    Action _showQuickKey;
    FrameworkElement _quickKeySection; ScrollViewer _settingsScroll;

    FrameworkElement QuickKeySettings()
    {
        var chips = new ContentControl { Focusable = false };
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var record = new Button
        {
            Height = 34, MinWidth = 220, Padding = new Thickness(12, 0, 14, 0), HorizontalAlignment = HorizontalAlignment.Left,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "\uE765", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center }, text } },
        };
        record.Click += (s, e) => { if (_recording) StopRecording(); else StartRecording(); };
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var outlook = new TextBlock { Text = Loc.T("settings.hotkey.note"), Foreground = Res("TextFaint"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        _quickProblem = null;
        _showQuickKey = () =>
        {
            var now = QuickKeyNow(); var label = QuickKeyLabel();
            var items = QuickKeys.Select(k => (k.key, k.label)).ToList();
            if (items.All(i => i.key != now.key)) items.Insert(items.Count - 1, (now.key, now.label));   // the user's own one, before "off"
            chips.Content = Choices(items.ToArray(), now.key, key =>
            {
                StopRecording();
                bool ok = ChooseQuick(key);
                _quickProblem = ok ? null : Loc.F("quick.own.no.taken", items.First(i => i.key == key).label);
                _showQuickKey();
            });
            text.Text = !_recording ? Loc.T("quick.own.button") : _recordHeld == 0 ? Loc.T("quick.own.press") : KeyCombo.ModText(_recordHeld) + "…";
            if (_recording) { record.Background = Res("AccentSoft"); record.BorderBrush = Res("Accent"); } else { record.ClearValue(BackgroundProperty); record.ClearValue(BorderBrushProperty); }
            note.Text = _quickProblem ?? (_recording ? Loc.T("quick.own.help") : now.vk == 0 ? Loc.T("settings.hotkey.off") : label != null ? Loc.F("settings.hotkey.active", label) : Loc.T("settings.hotkey.taken"));
            note.Foreground = Res(_quickProblem != null || !_recording && now.vk != 0 && label == null ? "Io" : "TextDim");
            outlook.Visibility = now.key == "AltS" && !_recording ? Visibility.Visible : Visibility.Collapsed;
        };
        _showQuickKey();
        return new StackPanel { Children = { chips, record, note, outlook } };
    }

    /// <summary>Opens Settings at the shortcut (from the tray menu).</summary>
    void ShowQuickKeySettings()
    {
        _openedByHotkey = false; BringToFront(false); ShowSettings();
        _settingsScroll.UpdateLayout();
        _settingsScroll.ScrollToVerticalOffset(Math.Max(0, _quickKeySection.TranslatePoint(new Point(0, 0), (UIElement)_settingsScroll.Content).Y));
    }

    void StartRecording()
    {
        if (_recording) return;
        _recording = true; _recordHeld = 0; _quickProblem = null;
        _tray?.RegisterQuickHotkey(0, 0);   // so the old shortcut can be pressed here too
        ComponentDispatcher.ThreadFilterMessage += RecordMessage;
        Deactivated += RecordLost;
        _showQuickKey?.Invoke();
    }

    void StopRecording()
    {
        if (!_recording) return;
        _recording = false; _quickProblem = null;
        ComponentDispatcher.ThreadFilterMessage -= RecordMessage;
        Deactivated -= RecordLost;
        RegisterQuick(quiet: true);
        _showQuickKey?.Invoke();
    }

    void RecordLost(object s, EventArgs e) => StopRecording();

    /// <summary>While recording, every key comes here first and nowhere else (Alt+F4 must not close the window).</summary>
    void RecordMessage(ref MSG m, ref bool handled)
    {
        const int KeyDown = 0x100, KeyUp = 0x101, SysKeyDown = 0x104, SysKeyUp = 0x105;
        if (handled || m.message is not (KeyDown or KeyUp or SysKeyDown or SysKeyUp)) return;
        handled = true;
        int vk = (int)m.wParam; bool down = m.message is KeyDown or SysKeyDown;
        if (!down || WinKeys.IsModifier(vk))
        {
            var held = WinKeys.Held();
            if (held != _recordHeld) { _recordHeld = held; _showQuickKey?.Invoke(); }
            return;
        }
        if ((m.lParam.ToInt64() & (1L << 30)) != 0) return;   // held down
        if (vk == 0x1B) { StopRecording(); return; }
        Record(WinKeys.Held(), WinKeys.Key(vk, m.lParam.ToInt64()));
    }

    /// <summary>Why the pressed keys can't be used; it stays until the next try.</summary>
    void SayRecording(string why) { _quickProblem = why; _showQuickKey?.Invoke(); }

    /// <summary>Takes the pressed keys as the new shortcut, or says why not and waits for others.</summary>
    void Record(KeyMods mods, KeyPlace key)
    {
        var layout = WinKeys.Layout; uint vk = key == null ? 0 : WinKeys.Vk(key, layout);
        if (vk == 0) { SayRecording(Loc.T("quick.own.no.key")); return; }
        var c = new KeyCombo(mods, key); var label = c.Label(WinKeys.Cap(key, layout));
        var ready = QuickKeys.FirstOrDefault(q => q.vk == vk && q.mods == WinKeys.Mods(mods));
        if (ready.label == null)
        {
            if (c.Refusal(WinKeys.Letter(key, layout)) is string why) { SayRecording(Loc.F(why, label)); return; }
            if (WinKeys.AltGr(c) is string types) { SayRecording(Loc.F("quick.own.no.altgr", label, types)); return; }
        }
        if (!ChooseQuick(ready.label == null ? c.Saved : ready.key)) { _tray?.RegisterQuickHotkey(0, 0); SayRecording(Loc.F("quick.own.no.taken", label)); return; }
        StopRecording();
    }
}
