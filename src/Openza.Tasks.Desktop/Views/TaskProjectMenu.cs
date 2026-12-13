using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

internal static class TaskProjectMenu
{
    public static void Open(Control row, ContextRequestedEventArgs request, TaskListItemViewModel task, Action goToProject)
    {
        if (!task.ShowProjectLink)
            return;

        var action = new MenuItem { Header = "Go to project" };
        AutomationProperties.SetName(action, task.GoToProjectAccessibleName);
        action.Click += (_, _) => goToProject();
        var menu = new ContextMenu
        {
            Placement = request.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.Bottom,
            Items = { action },
        };
        menu.Open(row);
        request.Handled = true;
    }
}
