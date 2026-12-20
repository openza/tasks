using Avalonia;
using Avalonia.Controls;

namespace Openza.Tasks.Desktop.Views;

public enum TaskBulkAction
{
    MoveToProject, MoveToSpace, Status, Labels, Priority, Dates, Complete, Reopen, Delete,
}

public sealed class TaskBulkActionBar : UserControl
{
    public TaskBulkActionBar()
    {
        var buttons = new WrapPanel();
        Add(TaskBulkAction.MoveToProject, "Move to project");
        Add(TaskBulkAction.MoveToSpace, "Move to space");
        Add(TaskBulkAction.Status, "Status");
        Add(TaskBulkAction.Labels, "Labels");
        Add(TaskBulkAction.Priority, "Priority");
        Add(TaskBulkAction.Dates, "Dates");
        Add(TaskBulkAction.Complete, "Complete");
        Add(TaskBulkAction.Reopen, "Reopen");
        Add(TaskBulkAction.Delete, "Delete");
        Content = buttons;

        void Add(TaskBulkAction action, string label)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4) };
            button.Click += (_, _) => ActionRequested?.Invoke(this, action);
            buttons.Children.Add(button);
        }
    }

    public event EventHandler<TaskBulkAction>? ActionRequested;
}
