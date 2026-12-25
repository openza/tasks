using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The open task's subtasks, shown under its notes. Its DataContext is the window's
/// <see cref="MainWindowViewModel"/>. Completing a subtask goes through the editor's host,
/// like the other actions that share state with the task list.
/// </summary>
public sealed partial class TaskChecklistView : UserControl
{
    public TaskChecklistView() => InitializeComponent();

    private void OnSubtaskCompletionClicked(object? sender, RoutedEventArgs e)
        => this.FindAncestorOfType<TaskEditorView>()?.OnSubtaskCompletionClickedFromChecklist(sender, e);

    private void OnToggleSubtasksClicked(object? sender, RoutedEventArgs e)
        => (DataContext as MainWindowViewModel)?.ToggleSubtasks();
}
