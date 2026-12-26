using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopListSwitchingTests
{
    [Theory]
    [InlineData(1200)]
    [InlineData(820)]
    public Task Pointing_at_a_row_moves_nothing_in_the_list(int width) => Run(async context =>
    {
        var window = context.Window;
        var list = window.FindControl<ListBox>("TaskList")!;
        await context.Vm.SelectNavigationAsync(context.List(TaskListKind.Open));
        window.Width = width;
        window.UpdateLayout();
        for (var wait = 0; wait < 10; wait++) { await Task.Delay(30); window.UpdateLayout(); }
        window.MouseMove(new Point(2, 2));
        window.UpdateLayout();

        // Where every row, title and detail sits.
        string[] Layout() => list.GetVisualDescendants().OfType<Control>()
            .Where(control => control is ListBoxItem || control.Classes.Contains("task-title") || control.Classes.Contains("row-details"))
            .Where(control => control.IsEffectivelyVisible || control.Classes.Contains("row-details"))
            .Select(control => $"{control.GetType().Name} {(control.DataContext as TaskListEntryViewModel)?.Task?.Task.Id} " +
                $"{control.IsEffectivelyVisible} {new Rect(control.TranslatePoint(default, list) ?? default, control.Bounds.Size)}")
            .ToArray();

        var rows = list.GetRealizedContainers().Where(row => row.DataContext is TaskListEntryViewModel { IsTask: true }).ToArray();
        Assert.NotEmpty(rows);
        var atRest = Layout();
        foreach (var row in rows)
        {
            window.MouseMove(row.TranslatePoint(new Point(80, row.Bounds.Height / 2), window)!.Value);
            window.UpdateLayout();
            Assert.Equal(atRest, Layout());
        }
    });
}
