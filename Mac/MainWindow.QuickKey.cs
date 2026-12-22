using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Tidy;

/// <summary>The quick search shortcut in Settings: the ready-made ones and "press your own".</summary>
public partial class MainWindow
{
    KeyMods _recordHeld; string _quickProblem;
    /// <summary>Set while Settings is open: shows the shortcut (or the problem with the pressed one) again.</summary>
    Action _showQuickKey;
    Control _quickKeySection;

#if LOCAL_TESTS
    public Settings SettingsForTest => _settings;
#endif

    /// <summary>The next keys become the shortcut; the current one is switched off meanwhile.</summary>
    public bool RecordingKey { get; private set; }

    Control QuickKeySettings()
    {
        var chips = new ContentControl { Focusable = false };
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var record = new Button { Content = Ui.Row(8, Ui.Icon("\uE765", 15), text), HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left, MinWidth = 220 };
        record.Click += (_, _) => { if (RecordingKey) StopRecording(); else StartRecording(); };
        var note = Ui.Text("", 12, "TextDim", margin: new Thickness(0, 8, 0, 0), wrap: true);
        _quickProblem = null; string shown = null;
        _showQuickKey = () =>
        {
            var now = App.QuickKey(_settings.QuickKey);
            var items = App.QuickKeys.Select(k => (k.key, label: k.key == "" ? Loc.T("quick.key.off") : k.label)).ToList();
            if (items.All(i => i.key != now.key)) items.Insert(items.Count - 1, (now.key, now.label));   // the user's own one, before "off"
            var list = now.key + "\n" + string.Join("\n", items);
            if (shown != list || _quickProblem != null)
            {
                shown = list;
                chips.Content = Choices(items.ToArray(), now.key, key =>
                {
                    StopRecording();
                    bool ok = ChooseQuick(key);
                    _quickProblem = ok ? null : Loc.F("quick.own.no.taken", items.First(i => i.key == key).label);
                    _showQuickKey(); record.Focus();   // the pressed button may be gone, and Esc needs the keyboard in here
                });
            }
            text.Text = !RecordingKey ? Loc.T("quick.own.button") : _recordHeld == 0 ? Loc.T("quick.own.press") : KeyCombo.ModText(_recordHeld) + "…";
            record.Classes.Set("accent", RecordingKey);
            bool off = now.key == "", works = App.QuickLabel != null;
            note.Text = _quickProblem ?? (RecordingKey ? Loc.T("quick.own.help") : off ? Loc.T("settings.hotkey.off") : works ? Loc.F("settings.hotkey.active", App.QuickLabel) : Loc.T("settings.hotkey.taken"));
            note.Foreground = Ui.Res(_quickProblem != null || !RecordingKey && !off && !works ? "Io" : "TextDim");
        };
        _showQuickKey();
        return Ui.Col(0, chips, record, note);
    }

    /// <summary>The shortcut or its letter changed (another keyboard layout).</summary>
    public void QuickKeyChanged() { UpdateLaunch(); _showQuickKey?.Invoke(); }

    /// <summary>Changes the shortcut and saves it. If another app has it nothing changes and the old one works on: false.</summary>
    bool ChooseQuick(string key)
    {
        var old = _settings.QuickKey;
        _settings.QuickKey = key;
        bool ok = App.RegisterQuick(_settings, choosing: true);
        if (ok) _settings.Save(); else { _settings.QuickKey = old; App.RegisterQuick(_settings); }
        UpdateLaunch();
        return ok;
    }

    void StartRecording()
    {
        if (RecordingKey) return;
        RecordingKey = true; _recordHeld = 0; _quickProblem = null;
        Hotkey.Clear();   // so the old shortcut can be pressed here too
        AddHandler(KeyDownEvent, RecordDown, RoutingStrategies.Tunnel); AddHandler(KeyUpEvent, RecordUp, RoutingStrategies.Tunnel);
        Deactivated += RecordLost;
        _showQuickKey?.Invoke();
    }

    void StopRecording()
    {
        if (!RecordingKey) return;
        RecordingKey = false; _quickProblem = null;
        RemoveHandler(KeyDownEvent, RecordDown); RemoveHandler(KeyUpEvent, RecordUp);
        Deactivated -= RecordLost;
        App.RegisterQuick(_settings);
        _showQuickKey?.Invoke();
    }

    void RecordLost(object s, EventArgs e) => StopRecording();

    /// <summary>⌘Q reaches the app menu before the window. While recording it must not quit: true if it was only a try.</summary>
    public bool QuitWasRecorded()
    {
        if (!RecordingKey) return false;
        StopRecording(); SayRecording(Loc.F("quick.own.no.apps", KeyCombo.ModText(KeyMods.Meta) + "Q"));   // no longer recording, so the next one quits
        return true;
    }

    /// <summary>The menus at the top get their keys before the window. While recording they must do nothing: true if it was only a try.</summary>
    internal bool MenuKeyWasRecorded(string cap)
    {
        if (!RecordingKey) return false;
        SayRecording(Loc.F(cap == "M" ? "quick.own.no.system" : "quick.own.no.apps", KeyCombo.ModText(KeyMods.Meta) + cap));
        return true;
    }

    static KeyMods Held(KeyModifiers m) => (m.HasFlag(KeyModifiers.Control) ? KeyMods.Ctrl : 0) | (m.HasFlag(KeyModifiers.Alt) ? KeyMods.Alt : 0) | (m.HasFlag(KeyModifiers.Shift) ? KeyMods.Shift : 0) | (m.HasFlag(KeyModifiers.Meta) ? KeyMods.Meta : 0);
    static KeyMods Modifier(PhysicalKey k) => k switch
    {
        PhysicalKey.ControlLeft or PhysicalKey.ControlRight => KeyMods.Ctrl, PhysicalKey.AltLeft or PhysicalKey.AltRight => KeyMods.Alt,
        PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight => KeyMods.Shift, PhysicalKey.MetaLeft or PhysicalKey.MetaRight => KeyMods.Meta, _ => 0,
    };

    void ShowHeld(KeyMods m) { if (m == _recordHeld) return; _recordHeld = m; _showQuickKey?.Invoke(); }

    void RecordUp(object s, KeyEventArgs e) { e.Handled = true; ShowHeld(Held(e.KeyModifiers) & ~Modifier(e.PhysicalKey)); }

    void RecordDown(object s, KeyEventArgs e)
    {
        e.Handled = true;
        var mods = Held(e.KeyModifiers);
        if (Modifier(e.PhysicalKey) is var m and not 0) { ShowHeld(mods | m); return; }
        if (e.Key == Key.Escape || e.PhysicalKey == PhysicalKey.Escape) { StopRecording(); return; }
        // the Return or Space that pressed the button is still held down
        if (mods == 0 && e.PhysicalKey is PhysicalKey.Enter or PhysicalKey.Space) return;
        Record(mods, KeyPlace.Named(e.PhysicalKey.ToString()));
    }

    /// <summary>Why the pressed keys can't be used; it stays until the next try.</summary>
    void SayRecording(string why) { _quickProblem = why; _showQuickKey?.Invoke(); }

    /// <summary>Takes the pressed keys as the new shortcut, or says why not and waits for others.</summary>
    void Record(KeyMods mods, KeyPlace key)
    {
        if (key == null || key.Mac < 0) { SayRecording(Loc.T("quick.own.no.key")); return; }
        var c = new KeyCombo(mods, key); var label = c.Label(MacNative.KeyCap(key)); uint code = (uint)key.Mac, held = App.CarbonMods(mods);
        var ready = App.QuickKeys.Select(k => App.QuickKey(k.key)).FirstOrDefault(k => k.mods != 0 && k.code == code && k.mods == held);
        if (ready.key == null)
        {
            var why = c.Refusal(MacNative.KeyLetter(key)) ?? (MacNative.IsSystemShortcut(code, held) ? "quick.own.no.system" : null);
            if (why != null) { SayRecording(Loc.F(why, label)); return; }
        }
        if (!ChooseQuick(ready.key ?? c.Saved)) { Hotkey.Clear(); SayRecording(Loc.F("quick.own.no.taken", label)); return; }
        StopRecording();
    }
}
