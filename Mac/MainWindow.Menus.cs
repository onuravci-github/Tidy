using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Tidy;

/// <summary>File, Edit, View, Window and Help at the top of the screen, beside the app's own menu (App.Initialize).</summary>
public partial class MainWindow
{
    /// <summary>The keys the menus have. macOS gives them to the menu, so Window_KeyDown leaves them alone.</summary>
    readonly HashSet<Key> _menuKeys = new();
    NativeMenuItem _mapItem;
    bool _choosingFolder;   // the system's folder window is open: its keys are not for this window

#if LOCAL_TESTS
    internal bool MenusForTest; internal int MenuRunsForTest;
    bool MenusShown => MenusForTest || NativeMenu.GetIsNativeMenuExported(this);
#else
    /// <summary>Not in the preview on Windows: there the window handles these keys itself.</summary>
    bool MenusShown => NativeMenu.GetIsNativeMenuExported(this);
#endif

    void SetupMenus()
    {
        // page: goes to another page or opens a card, so not while a question is open
        NativeMenuItem Item(string key, Action act, Key k = Key.None, bool page = false, string cap = null)
        {
            var i = new NativeMenuItem(Loc.T(key));
            if (k != Key.None) { i.Gesture = new KeyGesture(k, Ui.CmdKey); _menuKeys.Add(k); }
            i.Click += (_, _) =>
            {
                _lastInput = Environment.TickCount64;
                if (k != Key.None && MenuKeyWasRecorded(cap ?? k.ToString()) || _choosingFolder || page && OverlayOpen) return;
#if LOCAL_TESTS
                MenuRunsForTest++;
#endif
                act();
            };
            return i;
        }
        static NativeMenuItem Menu(string key, params NativeMenuItemBase[] items) { var m = new NativeMenu(); foreach (var i in items) m.Add(i); return new NativeMenuItem(Loc.T(key)) { Menu = m }; }

        _mapItem = Item("mac.bar.map", () => ShowMap(!_settings.ShowMap)); _mapItem.ToggleType = MenuItemToggleType.CheckBox; _mapItem.IsChecked = _settings.ShowMap; _mapItem.IsEnabled = false;
        _menuKeys.Add(Key.OemComma);   // Settings, in the app's own menu
        NativeMenu.SetMenu(this, new NativeMenu
        {
            Menu("mac.bar.file", Item("mac.bar.folder", PickFolder, Key.O, page: true), new NativeMenuItemSeparator(), Item("mac.bar.close", Close, Key.W)),
            Menu("mac.bar.edit",
                Item("mac.bar.cut", () => Edit(b => b.Cut()), Key.X), Item("mac.bar.copy", () => Edit(b => b.Copy(), t => t.Copy(), l => { if (Selected(l) is { Count: > 0 } n) CopyPaths(n); }), Key.C),
                Item("mac.bar.paste", () => Edit(b => b.Paste()), Key.V), new NativeMenuItemSeparator(),
                Item("mac.bar.all", () => Edit(b => b.SelectAll(), t => t.SelectAll(), l => { if (l.SelectionMode.HasFlag(SelectionMode.Multiple)) l.SelectAll(); }), Key.A)),
            Menu("mac.bar.view", Item("mac.bar.home", ShowLaunch, page: true), new NativeMenuItemSeparator(),
                Item("mac.bar.disk", ShowHome, Key.D1, page: true, cap: "1"), Item("mac.bar.search", () => ShowSearch(true), Key.D2, page: true, cap: "2"), Item("mac.bar.care", () => ShowCare(null), Key.D3, page: true, cap: "3"),
                new NativeMenuItemSeparator(), _mapItem),
            Menu("mac.bar.window", Item("mac.bar.minimize", () => WindowState = WindowState.Minimized, Key.M), Item("mac.bar.zoom", Zoom)),
            Menu("mac.bar.help", Item("mac.bar.tidyhelp", ShowHelp, page: true)),
        });
    }

    /// <summary>Cut, copy, paste and select all go to whatever has the keyboard: a text field, a text in a card or a list.</summary>
    void Edit(Action<TextBox> field, Action<SelectableTextBlock> text = null, Action<ListBox> list = null)
    {
        switch (FocusManager.GetFocusedElement())
        {
            case TextBox b: field(b); break;
            case SelectableTextBlock t: text?.Invoke(t); break;
            case Control c when c.FindAncestorOfType<ListBox>(includeSelf: true) is { } l: list?.Invoke(l); break;
        }
    }

    /// <summary>The coloured map on or off: from its button above the list or from the menu.</summary>
    void ShowMap(bool on) { _settings.ShowMap = on; _settings.Save(); _mapChip.IsChecked = _mapItem.IsChecked = on; ApplyMapVisible(); }
}
