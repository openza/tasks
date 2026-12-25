namespace Openza.Tasks.Desktop.ViewModels;

public sealed class TaskListEntryViewModel : ObservableObject
{
    private TaskListEntryViewModel()
    {
    }

    public bool IsHeader { get; private set; }
    public bool IsTask => !IsHeader;
    public string GroupTitle { get; private set; } = string.Empty;
    public string GroupCount { get; private set; } = string.Empty;
    public string GroupKey { get; private set; } = string.Empty;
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

    /// <summary>
    /// Takes over another entry's header or task, so that a new list can reuse the rows already on
    /// screen. Only what differs is announced.
    /// </summary>
    // Re-reads the row's task, for text that depends on today's date ("Tomorrow" becomes "Today").
    internal void RefreshTask()
    {
        if (Task is not null) OnPropertyChanged(nameof(Task));
    }

    internal void Become(TaskListEntryViewModel other)
    {
        var kindChanged = IsHeader != other.IsHeader;
        var titleChanged = GroupTitle != other.GroupTitle;
        var countChanged = GroupCount != other.GroupCount;
        var expandedChanged = IsGroupExpanded != other.IsGroupExpanded;
        var taskChanged = !ReferenceEquals(Task, other.Task);
        if (!kindChanged && !titleChanged && !countChanged && !expandedChanged && !taskChanged && GroupKey == other.GroupKey) return;
        IsHeader = other.IsHeader;
        GroupKey = other.GroupKey;
        GroupTitle = other.GroupTitle;
        GroupCount = other.GroupCount;
        IsGroupExpanded = other.IsGroupExpanded;
        Task = other.Task;
        if (kindChanged)
        {
            OnPropertyChanged(nameof(IsHeader));
            OnPropertyChanged(nameof(IsTask));
        }
        if (titleChanged) OnPropertyChanged(nameof(GroupTitle));
        if (countChanged) OnPropertyChanged(nameof(GroupCount));
        if (expandedChanged)
        {
            OnPropertyChanged(nameof(IsGroupExpanded));
            OnPropertyChanged(nameof(GroupExpandGlyph));
        }
        if (taskChanged) OnPropertyChanged(nameof(Task));
        OnPropertyChanged(nameof(AccessibleName));
    }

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
