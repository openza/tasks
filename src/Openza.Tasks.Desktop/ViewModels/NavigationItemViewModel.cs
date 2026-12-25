using Openza.Tasks.Core.Data;
using FluentIcons.Common;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed class NavigationItemViewModel(string title, TaskListKind kind, Icon icon) : ObservableObject
{
    private int _count;

    public string Title { get; } = title;
    public string PageTitle => Kind == TaskListKind.Open ? "All tasks" : Title;
    public TaskListKind Kind { get; } = kind;
    public Icon Icon { get; } = icon;

    /// <summary>The Ring mark for lists that are one status, so the sidebar teaches what the rings mean.</summary>
    public TaskItemStatus? StatusMark { get; } = kind switch
    {
        TaskListKind.Inbox => TaskItemStatus.Inbox,
        TaskListKind.NextActions => TaskItemStatus.Next,
        TaskListKind.Waiting => TaskItemStatus.Waiting,
        TaskListKind.Someday => TaskItemStatus.Someday,
        _ => null,
    };

    public bool HasStatusMark => StatusMark is not null;

    /// <summary>The sidebar comes in three groups: statuses, dates, then everything else.</summary>
    public bool StartsGroup => Kind is TaskListKind.Today or TaskListKind.Open;

    /// <summary>Only lists that ask for attention show a count. The numbers keep their meaning.</summary>
    public bool ShowsCount => Kind is TaskListKind.Inbox or TaskListKind.NextActions or TaskListKind.Waiting
        or TaskListKind.Today or TaskListKind.Overdue;
    public bool HasIcon => StatusMark is null;
    public TaskItemStatus StatusMarkValue => StatusMark ?? TaskItemStatus.None;
    public int Count
    {
        get => _count;
        set
        {
            if (SetProperty(ref _count, value))
            {
                OnPropertyChanged(nameof(CountText));
                OnPropertyChanged(nameof(HasCount));
            }
        }
    }

    public string CountText => Count == 0 ? string.Empty : Count.ToString();
    public bool HasCount => ShowsCount && Count > 0;
}
