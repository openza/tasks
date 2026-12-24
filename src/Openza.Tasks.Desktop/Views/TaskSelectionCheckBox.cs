using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Openza.Tasks.Desktop.Views;

public sealed class TaskSelectionCheckBox : CheckBox
{
    protected override Type StyleKeyOverride => typeof(CheckBox);

    protected override void OnClick()
    {
        if (this.FindAncestorOfType<ListBoxItem>() is { } row &&
            row.FindAncestorOfType<TaskListBox>() is { } list)
        {
            list.ToggleTask(row);
            RaiseEvent(new RoutedEventArgs(ClickEvent));
        }
    }
}
