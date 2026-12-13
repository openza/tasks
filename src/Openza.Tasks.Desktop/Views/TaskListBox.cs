using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

public sealed class TaskListBox : ListBox
{
    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override bool ShouldTriggerSelection(Visual selectable, PointerEventArgs e) =>
        !(selectable is ListBoxItem { DataContext: TaskListEntryViewModel { Task.ShowProjectLink: true } } &&
          e.Properties.PointerUpdateKind is PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased) &&
        base.ShouldTriggerSelection(selectable, e);
}
