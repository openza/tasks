using Avalonia.Controls;
using Avalonia.Input;

namespace Openza.Tasks.Desktop.Services.QuickAdd;

/// <summary>The result of asking the system for a key that works while another app is in front.</summary>
public enum GlobalHotkeyResult
{
    Registered,
    /// <summary>Another app already holds the key. The person must pick another; never fail silently.</summary>
    InUse,
    /// <summary>This system cannot give Openza such a key (for now, desktops other than Windows).</summary>
    NotSupported,
    /// <summary>The key cannot be used, for example a key without Ctrl, Alt or the Windows key.</summary>
    Invalid,
}

/// <summary>A key that works anywhere in the system, for quick add.</summary>
public interface IGlobalHotkey : IDisposable
{
    bool IsSupported { get; }
    GlobalHotkeyResult Register(KeyGesture gesture, Action pressed);
    void Unregister();
}

public static class GlobalHotkeys
{
    /// <summary>The platform's global key, bound to a window that stays alive while Openza runs.</summary>
    public static IGlobalHotkey Create(TopLevel owner) =>
        OperatingSystem.IsWindows() ? new WindowsGlobalHotkey(owner) : new UnsupportedGlobalHotkey();

    /// <summary>
    /// A global key needs Ctrl, Alt or the Windows key, so plain typing never triggers it, and a main key
    /// the system can register.
    /// </summary>
    public static bool IsAllowed(KeyGesture gesture) =>
        (gesture.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0 &&
        WindowsGlobalHotkey.VirtualKey(gesture.Key) is not null;

    /// <summary>Reads a key saved in settings, such as "Ctrl+Alt+Space"; null when it cannot be read.</summary>
    public static KeyGesture? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return KeyGesture.Parse(text); }
        catch (ArgumentException) { return null; }
        catch (FormatException) { return null; }
    }

    /// <summary>The key as saved in settings and shown on screen, such as "Ctrl+Alt+Space".</summary>
    public static string Format(KeyGesture gesture)
    {
        var parts = new List<string>();
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        parts.Add(gesture.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(gesture.Key - Key.D0)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => gesture.Key.ToString(),
        });
        return string.Join("+", parts);
    }
}

internal sealed class UnsupportedGlobalHotkey : IGlobalHotkey
{
    public bool IsSupported => false;
    public GlobalHotkeyResult Register(KeyGesture gesture, Action pressed) => GlobalHotkeyResult.NotSupported;
    public void Unregister() { }
    public void Dispose() { }
}
