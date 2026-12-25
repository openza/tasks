using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Openza.Tasks.Tests;

/// <summary>Settings shows one part at a time; tests open a part the way a person does, from the list on the left.</summary>
internal static class DesktopSettingsSections
{
    public static async Task ShowSettingsSectionAsync(this Window window, string section)
    {
        window.FindControl<ToggleButton>($"SettingsNav{section}")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var part = window.FindControl<Control>($"SettingsSection{section}")!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            if (part.IsEffectivelyVisible && part.Bounds.Height > 0) return;
            await Task.Delay(10);
        }
        while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Settings part {section} did not show.");
    }
}
