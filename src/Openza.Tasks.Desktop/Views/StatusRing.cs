using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The Ring button at the start of a task: it shows the task's status and completes the
/// task when pressed. It is a check box, so keyboard, toggle state and screen readers work
/// as before. Checked means completed.
/// </summary>
public class StatusRing : CheckBox
{
    public static readonly StyledProperty<TaskWorkflowStatus> StatusProperty =
        AvaloniaProperty.Register<StatusRing, TaskWorkflowStatus>(nameof(Status));
    public static readonly DirectProperty<StatusRing, TaskItemStatus> MarkProperty =
        AvaloniaProperty.RegisterDirect<StatusRing, TaskItemStatus>(nameof(Mark), ring => ring.Mark);

    private TaskItemStatus _mark;

    static StatusRing()
    {
        StatusProperty.Changed.AddClassHandler<StatusRing>((ring, _) => ring.Update());
        IsCheckedProperty.Changed.AddClassHandler<StatusRing>((ring, _) => ring.Update());
    }

    public StatusRing() => Update();

    /// <summary>The task's status, shown while it is open.</summary>
    public TaskWorkflowStatus Status
    {
        get => GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    /// <summary>What the ring shows: the status, or Completed once checked.</summary>
    public TaskItemStatus Mark
    {
        get => _mark;
        private set => SetAndRaise(MarkProperty, ref _mark, value);
    }

    public static string StatusName(TaskWorkflowStatus status) => status switch
    {
        TaskWorkflowStatus.Inbox => "Inbox",
        TaskWorkflowStatus.Next => "Next",
        TaskWorkflowStatus.Waiting => "Waiting For",
        TaskWorkflowStatus.Someday => "Someday",
        _ => "No status",
    };

    private void Update()
    {
        var completed = IsChecked == true;
        Mark = completed ? TaskItemStatus.Completed : Status switch
        {
            TaskWorkflowStatus.Inbox => TaskItemStatus.Inbox,
            TaskWorkflowStatus.Next => TaskItemStatus.Next,
            TaskWorkflowStatus.Waiting => TaskItemStatus.Waiting,
            TaskWorkflowStatus.Someday => TaskItemStatus.Someday,
            _ => TaskItemStatus.None,
        };
        var status = StatusName(Status);
        ToolTip.SetTip(this, completed ? "Completed. Press to reopen" : $"{status}. Press to complete");
        AutomationProperties.SetHelpText(this, completed ? "Status: Completed" : $"Status: {status}");
    }
}
