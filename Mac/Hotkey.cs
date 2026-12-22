using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Tidy;

/// <summary>A shortcut that works in every app (Carbon hot keys: no special permission needed).</summary>
public static unsafe class Hotkey
{
    public const uint Command = 0x100, Shift = 0x200, Option = 0x800, Control = 0x1000;
    const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    [StructLayout(LayoutKind.Sequential)] struct EventType { public uint Class, Kind; }
    [StructLayout(LayoutKind.Sequential)] struct KeyId { public uint Signature, Id; }
    [DllImport(Carbon)] static extern IntPtr GetApplicationEventTarget();
    [DllImport(Carbon)] static extern int InstallEventHandler(IntPtr target, delegate* unmanaged<IntPtr, IntPtr, IntPtr, int> handler, nuint count, EventType* types, IntPtr data, IntPtr* handlerRef);
    [DllImport(Carbon)] static extern int RegisterEventHotKey(uint code, uint mods, KeyId id, IntPtr target, uint options, IntPtr* hotKey);
    [DllImport(Carbon)] static extern int UnregisterEventHotKey(IntPtr hotKey);

    static IntPtr _key; static Action _act; static bool _installed;

    [UnmanagedCallersOnly] static int OnKey(IntPtr next, IntPtr ev, IntPtr data) { Dispatcher.UIThread.Post(() => _act?.Invoke()); return 0; }

#if LOCAL_TESTS
    /// <summary>Tests: answers instead of macOS (code, modifiers → free?).</summary>
    public static Func<uint, uint, bool> Pretend; public static bool On { get; private set; }
#endif

    /// <summary>
    /// Has another app this shortcut? macOS gives one to several apps at once and only tells when it is asked for exclusively,
    /// so that is tried for a moment. Clear Tidy's own one first.
    /// </summary>
    public static bool Taken(uint code, uint mods)
    {
#if LOCAL_TESTS
        if (Pretend != null) return !Pretend(code, mods);
#endif
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            IntPtr k; int error = RegisterEventHotKey(code, mods, new KeyId { Signature = 0x54696479 /* 'Tidy' */, Id = 2 }, GetApplicationEventTarget(), 1 /* exclusive */, &k);
            if (error == 0) UnregisterEventHotKey(k);
            return error == -9878;   // eventHotKeyExistsErr
        }
        catch (Exception e) { App.LogError(e); return false; }
    }

    public static bool Register(uint code, uint mods, Action act)
    {
#if LOCAL_TESTS
        if (Pretend != null) return On = Pretend(code, mods);
#endif
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            _act = act;
            if (!_installed)
            {
                var t = new EventType { Class = 0x6B657962 /* 'keyb' */, Kind = 5 /* pressed */ };
                if (InstallEventHandler(GetApplicationEventTarget(), &OnKey, 1, &t, IntPtr.Zero, null) != 0) return false;
                _installed = true;
            }
            IntPtr k;
            if (RegisterEventHotKey(code, mods, new KeyId { Signature = 0x54696479 /* 'Tidy' */, Id = 1 }, GetApplicationEventTarget(), 0, &k) != 0) return false;
            _key = k; return true;
        }
        catch (Exception e) { App.LogError(e); return false; }
    }

    public static void Clear()
    {
#if LOCAL_TESTS
        On = false;
#endif
        if (_key != IntPtr.Zero) { UnregisterEventHotKey(_key); _key = IntPtr.Zero; }
    }
}
