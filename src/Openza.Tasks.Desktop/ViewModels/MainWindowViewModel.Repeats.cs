using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels.Editing;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private RepeatPickerViewModel? _detailRepeat;

    /// <summary>The repeat picker for the selected task.</summary>
    public RepeatPickerViewModel DetailRepeat
    {
        get
        {
            if (_detailRepeat is not null) return _detailRepeat;
            _detailRepeat = new RepeatPickerViewModel();
            _detailRepeat.RuleChosen += rule => _ = SetSelectedRepeatAsync(rule);
            _detailRepeat.SkipRequested += () => _ = SkipSelectedRoundAsync();
            _detailRepeat.StopRequested += () => _ = StopSelectedRepeatAsync();
            return _detailRepeat;
        }
    }

    /// <summary>Sets, changes or clears the selected task's repeat.</summary>
    public async Task SetSelectedRepeatAsync(string? rule)
    {
        if (SelectedTask?.Task is not { } task) return;
        // The choice is for this task even if another list has loaded while the save waited its turn.
        if (!await SaveSelectedAsync()) return;
        TaskItem? saved = null;
        if (!await RunBusyAsync(async () => saved = await ReadAfterSaveAsync(task.Id), showBusy: false) || saved is null) return;
        await UpdateTaskFromRowAsync(() => SelectedTask?.Task.Id == task.Id ? SelectedTask.Task : saved,
            new UpdateTaskRequest { TaskId = task.Id, RecurrenceRule = OptionalValue<string?>.Set(rule) },
            rule is null ? "Repeat stopped" : "Repeat saved");
        DetailRepeat.Load(SelectedTask?.Task);
    }

    // Once the selection has moved, only the store has what the save wrote and the new revision.
    private async Task<TaskItem?> ReadAfterSaveAsync(string taskId)
    {
        if (SelectedTask?.Task is { } selected && selected.Id == taskId) return selected;
        var task = await _store.GetTaskAsync(taskId);
        if (task is null) StatusMessage = "That task is no longer available.";
        return task;
    }

    /// <summary>Moves the selected repeating task to its next date without finishing it.</summary>
    public async Task SkipSelectedRoundAsync()
    {
        if (SelectedTask?.Task is not { } task) return;
        if (!await SaveSelectedAsync()) return;
        await RunBusyAsync(async () =>
        {
            if (await ReadAfterSaveAsync(task.Id) is not { } current) return;
            var skipped = await _taskService.SkipRoundAsync(current.Id, current.Revision);
            StatusMessage = skipped.PlannedOn is { } date
                ? $"Skipped to {date.ToString("d MMM", System.Globalization.CultureInfo.CurrentCulture)}"
                : "Skipped to the next date";
            // Keeps the skipped task selected, unless the user has since gone to another.
            await RefreshAsyncCore(SelectedTask?.Task.Id);
        });
        DetailRepeat.Load(SelectedTask?.Task);
    }

    /// <summary>Ends the selected task's repeat and keeps the task.</summary>
    public Task StopSelectedRepeatAsync() => SetSelectedRepeatAsync(null);
}
