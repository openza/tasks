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
/// The open task's status line: the current status's Ring mark and name, like the other detail
/// lines. Pressing it opens the five choices, a radio group, so one is always chosen. Completion
/// is not a choice here, because the task's ring completes and reopens it, and choosing a status
/// never changes the task's project. In the open list, the arrow keys choose another status.
/// </summary>
public class StatusPicker : Grid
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
    private readonly StatusMark _lineMark;
    private readonly TextBlock _lineText;
    private readonly Flyout _flyout;
    private bool _updating;

    public StatusPicker()
    {
        ColumnDefinitions = new ColumnDefinitions("20,*");
        ColumnSpacing = 3;
        AutomationProperties.SetName(this, "Task status");

        _lineMark = new StatusMark
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 7, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _lineMark.Classes.Add("status-line-mark");
        _lineText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };

        ChoicesPanel = new StackPanel { MinWidth = 180, Spacing = 1 };
        AutomationProperties.SetName(ChoicesPanel, "Task status");
        ChoicesPanel.KeyDown += OnChoicesKeyDown;
        var group = "status-" + Guid.NewGuid().ToString("N");
        foreach (var status in Choices)
        {
            var mark = new StatusMark
            {
                Status = status.ToLegacyStatus(TaskCompletionState.Open),
                Width = 16,
                Height = 16,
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
                    Spacing = 8,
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
            button.IsCheckedChanged += OnButtonCheckedChanged;
            button.Click += (_, _) => _flyout?.Hide();
            _buttons.Add(button);
            ChoicesPanel.Children.Add(button);
        }

        _flyout = new Flyout { Content = ChoicesPanel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        _flyout.Opened += (_, _) => _buttons.FirstOrDefault(button => button.IsChecked == true)?.Focus();
        LineButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = _lineText,
            Flyout = _flyout,
        };
        LineButton.Classes.Add("detail");
        ToolTip.SetTip(LineButton, "Status");
        SetColumn(LineButton, 1);
        Children.Add(_lineMark);
        Children.Add(LineButton);
        Update();
    }

    /// <summary>The line that shows the current status and opens the choices.</summary>
    public Button LineButton { get; }

    /// <summary>The five choices, shown in a small box under the line.</summary>
    public StackPanel ChoicesPanel { get; }

    /// <summary>The choice buttons, in the order of <see cref="Choices"/>.</summary>
    public IReadOnlyList<RadioButton> ChoiceButtons => _buttons;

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

    private void OnChoicesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter)
        {
            _flyout.Hide();
            LineButton.Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }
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
            _lineMark.Status = SelectedStatus.ToLegacyStatus(TaskCompletionState.Open);
            _lineText.Text = Label(SelectedStatus);
            AutomationProperties.SetName(LineButton, "Status: " + Label(SelectedStatus));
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
