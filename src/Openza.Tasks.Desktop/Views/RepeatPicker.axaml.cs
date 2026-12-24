using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Desktop.ViewModels.Editing;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// Repeat choices for one task. Bind its DataContext to a <see cref="RepeatPickerViewModel"/>;
/// the control holds no task logic, so it can move to another panel as it is.
/// </summary>
public sealed partial class RepeatPicker : UserControl
{
    public RepeatPicker()
    {
        InitializeComponent();
    }

    private void OnSkipClicked(object? sender, RoutedEventArgs e) => (DataContext as RepeatPickerViewModel)?.RequestSkip();

    private void OnStopClicked(object? sender, RoutedEventArgs e) => (DataContext as RepeatPickerViewModel)?.RequestStop();
}
