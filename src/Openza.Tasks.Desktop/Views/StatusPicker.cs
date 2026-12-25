using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The open task's status row: five choices, each with its Ring mark. It is a radio group,
/// so one choice is always chosen. Completion is not a choice here, because the task's ring
/// completes and reopens it, and choosing a status never changes the task's project.
/// By keyboard, Tab reaches the chosen status, and the arrow keys choose another.
/// </summary>
public class StatusPicker : WrapPanel
{
    public static readonly StyledProperty<TaskWorkflowStatus> SelectedStatusProperty =
        AvaloniaProperty.Register<StatusPicker, TaskWorkflowStatus>(
            nameof(SelectedStatus), TaskWorkflowStatus.Inbox, defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Raised after the person chooses a status, not when the bound value changes.</summary>
    public static readonly RoutedEvent<RoutedEventArgs> StatusChosenEvent =
        RoutedEvent.Register<StatusPicker, RoutedEventArgs>(nameof(StatusChosen), RoutingStrategies.Bubble);

    public static readonly IReadOnlyList<TaskWorkflowStatus> Choices =
    [
        TaskWorkflowStatus.Inbox,
        TaskWorkflowStatus.Next,
        TaskWorkflowStatus.Waiting,
        TaskWorkflowStatus.Someday,
        TaskWorkflowStatus.None,
    ];

    private readonly List<RadioButton> _buttons = [];
    private bool _updating;

    public StatusPicker()
    {
        Orientation = Orientation.Horizontal;
        AutomationProperties.SetName(this, "Task status");
        var group = "status-" + Guid.NewGuid().ToString("N");
        foreach (var status in Choices)
        {
            var mark = new StatusMark
            {
                Status = status.ToLegacyStatus(TaskCompletionState.Open),
                Width = 18,
                Height = 18,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            var button = new RadioButton
            {
                GroupName = group,
                Tag = status,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        mark,
                        new TextBlock { Text = Label(status), VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            button.Classes.Add("status-choice");
            mark[!StatusMark.ForegroundProperty] = button[!TemplatedControl.ForegroundProperty];
            mark[!StatusMark.TickBrushProperty] = button[!TemplatedControl.BackgroundProperty];
            AutomationProperties.SetName(button, Label(status));
            ToolTip.SetTip(button, Label(status));
            button.IsCheckedChanged += OnButtonCheckedChanged;
            _buttons.Add(button);
            Children.Add(button);
        }
        Update();
    }

    public TaskWorkflowStatus SelectedStatus
    {
        get => GetValue(SelectedStatusProperty);
        set => SetValue(SelectedStatusProperty, value);
    }

    public event EventHandler<RoutedEventArgs> StatusChosen
    {
        add => AddHandler(StatusChosenEvent, value);
        remove => RemoveHandler(StatusChosenEvent, value);
    }

    /// <summary>The words for a status in this row. "Next" is short for Next Actions.</summary>
    public static string Label(TaskWorkflowStatus status) => status switch
    {
        TaskWorkflowStatus.Inbox => "Inbox",
        TaskWorkflowStatus.Next => "Next",
        TaskWorkflowStatus.Waiting => "Waiting For",
        TaskWorkflowStatus.Someday => "Someday",
        _ => "None",
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedStatusProperty) Update();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        var step = e.Key switch
        {
            Key.Left or Key.Up => -1,
            Key.Right or Key.Down => 1,
            _ => 0,
        };
        if (step == 0) return;
        var index = Math.Max(0, _buttons.FindIndex(button => button.IsChecked == true));
        var next = _buttons[(index + step + _buttons.Count) % _buttons.Count];
        next.IsChecked = true;
        next.Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private void OnButtonCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_updating || sender is not RadioButton { IsChecked: true, Tag: TaskWorkflowStatus status }) return;
        UpdateTabStops();
        if (status == SelectedStatus) return;
        SelectedStatus = status;
        RaiseEvent(new RoutedEventArgs(StatusChosenEvent, this));
    }

    private void Update()
    {
        _updating = true;
        try
        {
            foreach (var button in _buttons) button.IsChecked = Equals(button.Tag, SelectedStatus);
        }
        finally
        {
            _updating = false;
        }
        UpdateTabStops();
    }

    // Only the chosen status is a Tab stop, as in other radio groups.
    private void UpdateTabStops()
    {
        foreach (var button in _buttons) button.IsTabStop = button.IsChecked == true;
    }
}
