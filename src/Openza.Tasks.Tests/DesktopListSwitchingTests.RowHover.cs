using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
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
        // Titles of many lengths, so that some sit just short of wrapping, with and without a project.
        await Task.Run(async () =>
        {
            await context.Store.UpsertProjectAsync(new ProjectItem { Id = "long", Name = "A project with a rather long name" });
            for (var words = 4; words <= 24; words++)
                await context.Store.UpsertTaskAsync(new TaskItem
                {
                    Id = $"length-{words}",
                    Title = string.Join(' ', Enumerable.Repeat("plan", words)),
                    ProjectId = words % 2 == 0 ? "long" : null,
                });
        });
        await context.Vm.RefreshExternalTaskChangesAsync();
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

        var atRest = Layout();
        Assert.Contains(list.GetRealizedContainers(), row => row.Bounds.Height > 50);
        // Down the whole list a little at a time, so the pointer also crosses every border between rows.
        var origin = list.TranslatePoint(default, window)!.Value;
        for (var y = 1; y < list.Bounds.Height; y += 3)
        {
            window.MouseMove(origin + new Point(80, y));
            window.UpdateLayout();
            Assert.Equal(atRest, Layout());
        }
    });
}
