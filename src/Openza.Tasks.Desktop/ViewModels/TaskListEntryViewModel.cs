namespace Openza.Tasks.Desktop.ViewModels;

public sealed class TaskListEntryViewModel : ObservableObject
{
    private TaskListEntryViewModel()
    {
    }

    public bool IsHeader { get; private init; }
    public bool IsTask => !IsHeader;
    public string GroupTitle { get; private set; } = string.Empty;
    public string GroupCount { get; private set; } = string.Empty;
    public string GroupKey { get; private init; } = string.Empty;
    public bool IsGroupExpanded { get; private set; }
    public string GroupExpandGlyph => IsGroupExpanded ? "▾" : "▸";
    public TaskListItemViewModel? Task { get; private set; }
    public string AccessibleName => IsHeader ? $"{GroupTitle}, {GroupCount}" : Task is { } task ? $"{task.Title}, {task.RingStatusName}" : string.Empty;

    public static TaskListEntryViewModel Header(string key, string title, int count, bool isExpanded) => new()
    {
        IsHeader = true,
        GroupKey = key,
        GroupTitle = title,
        GroupCount = count == 1 ? "1 task" : $"{count} tasks",
        IsGroupExpanded = isExpanded,
    };

    public static TaskListEntryViewModel Item(TaskListItemViewModel task, string groupKey = "") => new() { Task = task, GroupKey = groupKey };

    internal TaskListEntryViewModel UpdateFrom(TaskListEntryViewModel updated)
    {
        if (GroupTitle == updated.GroupTitle && GroupCount == updated.GroupCount &&
            IsGroupExpanded == updated.IsGroupExpanded && ReferenceEquals(Task, updated.Task)) return this;
        GroupTitle = updated.GroupTitle;
        GroupCount = updated.GroupCount;
        IsGroupExpanded = updated.IsGroupExpanded;
        Task = updated.Task;
        if (IsHeader)
        {
            OnPropertyChanged(nameof(GroupTitle));
            OnPropertyChanged(nameof(GroupCount));
            OnPropertyChanged(nameof(IsGroupExpanded));
            OnPropertyChanged(nameof(GroupExpandGlyph));
        }
        else OnPropertyChanged(nameof(Task));
        OnPropertyChanged(nameof(AccessibleName));
        return this;
    }
}
