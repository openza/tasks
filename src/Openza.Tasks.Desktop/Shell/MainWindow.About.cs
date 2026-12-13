using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private async void OnAboutLinkClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url }) return;
        var failure = await ProjectLinks.TryOpenAsync(Launcher, url);
        if (failure is not null) ViewModel.ReportError(failure);
    }
}
