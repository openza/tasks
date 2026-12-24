using Avalonia.Controls;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

/// <summary>
/// The task editor is its own view with its own names, so a window lookup by name
/// does not reach its controls. Use this to find one of them by its name.
/// </summary>
internal static class TaskEditorTestLookup
{
    public static T? FindEditorControl<T>(this Window window, string name) where T : Control =>
        window.FindControl<TaskEditorView>("TaskEditor")?.FindControl<T>(name);
}
