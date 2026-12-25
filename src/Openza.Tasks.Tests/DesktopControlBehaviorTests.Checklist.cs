using Avalonia.Controls;
using Avalonia.Input;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Empty_checklist_waits_behind_add_detail_and_opens_ready_to_type() => Run(async context =>
    {
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        await Task.Delay(50); context.Window.UpdateLayout();
        var checklist = context.Window.FindEditorControl<TaskChecklistView>("DetailChecklist")!;
        Assert.False(context.Vm.HasSubtasks);
        // The panel settles its detail lines just after the task opens.
        await Until(() => { context.Window.UpdateLayout(); return !checklist.IsEffectivelyVisible; });

        await context.Window.ShowEditorDetailAsync("Checklist");
        var addBox = checklist.FindControl<TextBox>("ChecklistAddBox")!;
        Assert.True(addBox.IsEffectivelyVisible);
        await Until(() => addBox.IsFocused);

        addBox.Text = "First item";
        addBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = addBox });
        await Until(() => !context.Vm.IsBusy && context.Vm.VisibleSubtasks.Count == 1);
        Assert.Equal("First item", context.Vm.VisibleSubtasks[0].Task.Title);
        context.Window.UpdateLayout();
        Assert.True(checklist.IsEffectivelyVisible);
    });
}
