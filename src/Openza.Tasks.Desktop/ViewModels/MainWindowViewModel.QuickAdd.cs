using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Quick add: the task goes to the Inbox of the shown space with no project, whatever list is open,
    /// and the open task stays open. Returns false when it could not be saved.
    /// </summary>
    public async Task<bool> QuickAddToInboxAsync(string title)
    {
        title = title.Trim();
        if (title.Length == 0) return false;
        var added = false;
        await RunBusyAsync(async () =>
        {
            await _taskService.CreateTaskAsync(new CreateTaskRequest
            {
                Title = title,
                Space = _currentSpaceId ?? _defaultSpaceId,
                Status = TaskItemStatus.Inbox.ToWorkflowStatus(),
            });
            added = true;
            StatusMessage = "Task added to Inbox";
            await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: SelectedTask is not null);
        });
        return added;
    }
}
