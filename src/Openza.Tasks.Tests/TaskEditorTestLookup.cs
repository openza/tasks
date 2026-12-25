using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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

    /// <summary>The open task's More menu, with its items filled as when it opens.</summary>
    public static MenuFlyout OpenEditorMoreMenu(this Window window)
    {
        var button = window.FindEditorControl<Button>("DetailMoreButton")!;
        var menu = (MenuFlyout)button.Flyout!;
        menu.ShowAt(button);
        return menu;
    }

    /// <summary>A More menu item by its header, at any depth, for example "Copy title" inside Copy.</summary>
    public static MenuItem EditorMoreMenuItem(this Window window, string header)
    {
        var menu = window.OpenEditorMoreMenu();
        return Flatten(menu.Items.OfType<MenuItem>()).Single(item => Equals(item.Header, header));
    }

    /// <summary>Presses a More menu item by its header.</summary>
    public static void ClickEditorMoreMenuItem(this Window window, string header)
    {
        var item = window.EditorMoreMenuItem(header);
        ((MenuFlyout)window.FindEditorControl<Button>("DetailMoreButton")!.Flyout!).Hide();
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>
    /// Shows a detail line that is not set yet, as picking it under Add detail does, for
    /// example "Label" or "Deadline". Does nothing when the line already shows.
    /// </summary>
    public static async Task ShowEditorDetailAsync(this Window window, string name)
    {
        await Task.Delay(50);
        window.UpdateLayout();
        var button = window.FindEditorControl<Button>("DetailAddDetailButton")!;
        var item = ((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>().SingleOrDefault(entry => Equals(entry.Header, name));
        if (item is null) return;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        for (var wait = 0; wait < 200 && ((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>().Any(entry => Equals(entry.Header, name)); wait++)
            await Task.Delay(10);
        window.UpdateLayout();
    }

    private static IEnumerable<MenuItem> Flatten(IEnumerable<MenuItem> items) =>
        items.SelectMany(item => new[] { item }.Concat(Flatten(item.Items.OfType<MenuItem>())));
}
