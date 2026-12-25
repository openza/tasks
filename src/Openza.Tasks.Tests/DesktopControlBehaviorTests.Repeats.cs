using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Repeat_picker_sets_skips_finishes_and_stops_a_repeat() => Run(async context =>
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == "task-0"));
        await context.Window.ShowEditorDetailAsync("Repeat");
        var picker = context.Window.FindEditorControl<RepeatPicker>("DetailRepeatPicker")!;
        Assert.True(picker.IsEffectivelyVisible);
        var kind = picker.GetVisualDescendants().OfType<ComboBox>().First(box => AutomationProperties.GetName(box) == "Repeat");
        Assert.Equal(0, kind.SelectedIndex);

        kind.SelectedIndex = 2;
        await Until(() => !context.Vm.IsBusy && context.Store.GetTaskAsync("task-0").Result?.RecurrenceRule is not null);
        Assert.Equal(RepeatRule.Weekly([today.DayOfWeek]).ToString(), (await context.Store.GetTaskAsync("task-0"))!.RecurrenceRule);
        context.Window.UpdateLayout();
        SaveRepeatFrame(context.Window, "repeat-weekly");

        var skip = picker.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Skip this time"));
        Assert.True(skip.IsEffectivelyVisible);
        skip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => !context.Vm.IsBusy && context.Store.GetTaskAsync("task-0").Result?.PlannedOn == today.AddDays(7));

        await context.Vm.ToggleSelectedCompletionAsync();
        var next = await context.Store.GetTaskAsync(TaskApplicationService.NextRoundId("task-0"));
        Assert.NotNull(next);
        Assert.Equal(today.AddDays(14), next!.PlannedOn);
        Assert.Contains(context.Vm.Tasks, item => item.Task.Id == next.Id);

        await context.Vm.SelectTaskAsync(context.Vm.Tasks.Single(item => item.Task.Id == next.Id));
        context.Window.UpdateLayout();
        kind = picker.GetVisualDescendants().OfType<ComboBox>().First(box => AutomationProperties.GetName(box) == "Repeat");
        Assert.Equal(2, kind.SelectedIndex);
        picker.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Stop repeating"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => !context.Vm.IsBusy && context.Store.GetTaskAsync(next.Id).Result?.RecurrenceRule is null);
        Assert.Equal(0, kind.SelectedIndex);

        // Monthly on the third Saturday, chosen in the picker.
        kind.SelectedIndex = 3;
        await Until(() => !context.Vm.IsBusy && context.Store.GetTaskAsync(next.Id).Result?.RecurrenceRule is not null);
        context.Vm.DetailRepeat.MonthlyByWeekday = true;
        context.Vm.DetailRepeat.WeekOfMonthIndex = 2;
        context.Vm.DetailRepeat.MonthWeekdayIndex = 5;
        await Until(() => !context.Vm.IsBusy &&
            context.Store.GetTaskAsync(next.Id).Result?.RecurrenceRule == RepeatRule.MonthlyOnWeekday(3, DayOfWeek.Saturday).ToString());
        context.Window.UpdateLayout();
        SaveRepeatFrame(context.Window, "repeat-monthly");
    });

    private static void SaveRepeatFrame(Window window, string name)
    {
        var output = Environment.GetEnvironmentVariable("OPENZA_DESIGN_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(output)) return;
        Directory.CreateDirectory(output);
        using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
        frame?.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
    }
}
