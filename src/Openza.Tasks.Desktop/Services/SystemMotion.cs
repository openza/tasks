using System.Runtime.InteropServices;

namespace Openza.Tasks.Desktop.Services;

/// <summary>Whether the person wants to see animations. Windows says so in Accessibility settings.</summary>
internal static class SystemMotion
{
    private const uint GetClientAreaAnimation = 0x1042;

    public static bool IsEnabled =>
        !OperatingSystem.IsWindows() ||
        !SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) || enabled != 0;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint update);
}
