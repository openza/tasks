using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace Openza.Tasks.Desktop.Services.QuickAdd;

/// <summary>
/// Quick add's key on Windows, through RegisterHotKey on the main window. The main window keeps its
/// handle while it is hidden by the clock, so the key keeps working after the window is closed.
/// Windows reports AltGr as Ctrl+Alt, so a Ctrl+Alt key also fires for AltGr with the same key.
/// </summary>
internal sealed class WindowsGlobalHotkey : IGlobalHotkey
{
    private const int HotkeyId = 0x4F5A; // "OZ"
    private const uint WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;

    private readonly TopLevel _owner;
    private readonly Win32Properties.CustomWndProcHookCallback _hook;
    private Action? _pressed;
    private bool _registered;
    private bool _hooked;

    public WindowsGlobalHotkey(TopLevel owner)
    {
        _owner = owner;
        _hook = OnWndProc;
    }

    public bool IsSupported => true;

    public GlobalHotkeyResult Register(KeyGesture gesture, Action pressed)
    {
        Unregister();
        if (!GlobalHotkeys.IsAllowed(gesture) || VirtualKey(gesture.Key) is not { } key) return GlobalHotkeyResult.Invalid;
        if (_owner.TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero) return GlobalHotkeyResult.NotSupported;
        if (!_hooked)
        {
            Win32Properties.AddWndProcHookCallback(_owner, _hook);
            _hooked = true;
        }

        var modifiers = ModNoRepeat;
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) modifiers |= ModAlt;
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) modifiers |= ModControl;
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) modifiers |= ModShift;
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta)) modifiers |= ModWin;
        if (!RegisterHotKey(handle, HotkeyId, modifiers, key))
            // Usually ERROR_HOTKEY_ALREADY_REGISTERED; any refusal means: pick another key.
            return GlobalHotkeyResult.InUse;

        _pressed = pressed;
        _registered = true;
        return GlobalHotkeyResult.Registered;
    }

    public void Unregister()
    {
        if (_registered && _owner.TryGetPlatformHandle()?.Handle is { } handle)
            UnregisterHotKey(handle, HotkeyId);
        _registered = false;
        _pressed = null;
    }

    public void Dispose()
    {
        Unregister();
        if (_hooked) Win32Properties.RemoveWndProcHookCallback(_owner, _hook);
        _hooked = false;
    }

    private IntPtr OnWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId && _pressed is { } pressed)
        {
            handled = true;
            // Windows lets the app that owns the key bring a window to the front right now.
            Dispatcher.UIThread.Post(pressed, DispatcherPriority.Send);
        }
        return IntPtr.Zero;
    }

    /// <summary>The Windows key code for keys quick add can use, or null.</summary>
    internal static uint? VirtualKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => (uint)('A' + (key - Key.A)),
        >= Key.D0 and <= Key.D9 => (uint)('0' + (key - Key.D0)),
        >= Key.F1 and <= Key.F12 => (uint)(0x70 + (key - Key.F1)),
        Key.Space => 0x20,
        Key.Enter => 0x0D,
        Key.Insert => 0x2D,
        Key.Home => 0x24,
        Key.End => 0x23,
        Key.OemPeriod => 0xBE,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPlus => 0xBB,
        _ => null,
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
