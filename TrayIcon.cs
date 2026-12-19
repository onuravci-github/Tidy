using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Tidy;

/// <summary>
/// System tray icon + global hotkey. Works without WinForms, through a hidden window using
/// Shell_NotifyIcon and RegisterHotKey.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    const int WM_TRAY = 0x8000 + 41;
    const int WM_HOTKEY = 0x0312;
    const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_LBUTTONDBLCLK = 0x0203;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    const int HOTKEY_ID = 0x4448, HOTKEY2_ID = 0x4449;
    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    readonly HwndSource _src;
    readonly uint _taskbarCreated;
    IntPtr _hIcon;
    string _tip;
    bool _added, _hotkey, _hotkey2;

    public event Action Click;
    public event Action MenuRequested;
    public event Action HotkeyPressed;
    /// <summary>Second hotkey: the small quick-search window.</summary>
    public event Action QuickHotkeyPressed;

    public TrayIcon(string tip)
    {
        _tip = tip;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var p = new HwndSourceParameters(AppPaths.Id + ".Tray") { Width = 0, Height = 0, WindowStyle = 0 };
        _src = new HwndSource(p);
        _src.AddHook(WndProc);
        _hIcon = LoadAppIcon();
        Add();
    }

    public IntPtr Handle => _src.Handle;

    void Add()
    {
        var d = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIcon(NIM_ADD, ref d);
    }

    public void SetTip(string tip)
    {
        _tip = tip;
        if (!_added) return;
        var d = NewData(NIF_TIP);
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    /// <summary>Shows a short info balloon in the tray.</summary>
    public void Balloon(string title, string text)
    {
        if (!_added) return;
        var d = NewData(NIF_INFO);
        d.szInfoTitle = title.Length > 63 ? title[..63] : title;
        d.szInfo = text.Length > 255 ? text[..255] : text;
        d.dwInfoFlags = 4 | 0x20; // NIIF_USER | NIIF_LARGE_ICON
        d.hBalloonIcon = _hIcon;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    NOTIFYICONDATA NewData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _src.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _hIcon,
        szTip = _tip.Length > 127 ? _tip[..127] : _tip,
        szInfo = "", szInfoTitle = "",
    };

    /// <summary>Registers the global hotkey. Returns false if another app is using it.</summary>
    public bool RegisterHotkey(uint mods, uint vk)
    {
        if (_hotkey) { UnregisterHotKey(_src.Handle, HOTKEY_ID); _hotkey = false; }
        _hotkey = RegisterHotKey(_src.Handle, HOTKEY_ID, mods | MOD_NOREPEAT, vk);
        return _hotkey;
    }

    /// <summary>Registers the quick-search hotkey (mods=0, vk=0 → removes it). False if another app is using it.</summary>
    public bool RegisterQuickHotkey(uint mods, uint vk)
    {
        if (_hotkey2) { UnregisterHotKey(_src.Handle, HOTKEY2_ID); _hotkey2 = false; }
        if (vk == 0) return true;
        _hotkey2 = RegisterHotKey(_src.Handle, HOTKEY2_ID, mods | MOD_NOREPEAT, vk);
        return _hotkey2;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int ev = (int)(lParam.ToInt64() & 0xFFFF);
            if (ev == WM_LBUTTONUP || ev == WM_LBUTTONDBLCLK) Click?.Invoke();
            else if (ev == WM_RBUTTONUP) MenuRequested?.Invoke();
            handled = true;
        }
        else if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke();
            handled = true;
        }
        else if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY2_ID)
        {
            QuickHotkeyPressed?.Invoke();
            handled = true;
        }
        else if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            // Explorer restarted: add the icon again
            Add();
        }
        return IntPtr.Zero;
    }

    /// <summary>Loads the app icon (from the app.ico resource) at tray size.</summary>
    static IntPtr LoadAppIcon()
    {
        try
        {
            int want = GetSystemMetrics(49); // SM_CXSMICON (DPI-aware)
            if (want <= 0) want = 16;
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (res == null) return IntPtr.Zero;
            byte[] ico;
            using (var ms = new MemoryStream()) { res.Stream.CopyTo(ms); ico = ms.ToArray(); }
            int count = BitConverter.ToUInt16(ico, 4);
            int best = -1, bestW = 0;
            for (int i = 0; i < count; i++)
            {
                int e = 6 + i * 16;
                int w = ico[e] == 0 ? 256 : ico[e];
                // the smallest one at least as large as wanted; otherwise the largest
                bool better = best < 0
                    || (w >= want && (bestW < want || w < bestW))
                    || (w < want && bestW < want && w > bestW);
                if (better) { best = i; bestW = w; }
            }
            if (best < 0) return IntPtr.Zero;
            int be = 6 + best * 16;
            int size = BitConverter.ToInt32(ico, be + 8), off = BitConverter.ToInt32(ico, be + 12);
            var img = new byte[size];
            Array.Copy(ico, off, img, 0, size);
            return CreateIconFromResourceEx(img, (uint)size, true, 0x00030000, want, want, 0);
        }
        catch { return IntPtr.Zero; }
    }

    public void Dispose()
    {
        if (_hotkey) { UnregisterHotKey(_src.Handle, HOTKEY_ID); _hotkey = false; }
        if (_hotkey2) { UnregisterHotKey(_src.Handle, HOTKEY2_ID); _hotkey2 = false; }
        if (_added) { var d = NewData(0); Shell_NotifyIcon(NIM_DELETE, ref d); _added = false; }
        if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        _src.Dispose();
    }

    // ---------- start with Windows (HKCU\...\Run) ----------

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = AppPaths.Id;

    public static bool StartsWithWindows
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                var v = k?.GetValue(RunName) as string;
                return v != null && v.Contains(Environment.ProcessPath ?? "\u0000", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    public static bool SetStartWithWindows(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" {AppPaths.ArgTray}");
            else k.DeleteValue(RunName, false);
            return true;
        }
        catch { return false; }
    }

    // ---------- P/Invoke ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int msg, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint ver, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
}
