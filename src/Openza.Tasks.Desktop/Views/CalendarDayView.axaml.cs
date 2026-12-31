using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

public sealed partial class CalendarDayView : UserControl
{
    private const double HourGutterWidth = 56;
    private const double MinWeekColumnWidth = 112;
    private const double TaskDragThreshold = 6;

    private CalendarDayViewModel? _viewModel;
    private bool _timelineRenderQueued;
    private bool _clockVisualUpdateQueued;
    private Border? _activeBlockBorder;
    private IPointer? _activeBlockPointer;
    private CalendarDayBlockViewModel? _activeBlock;
    private bool _activeBlockIsWeek;
    private int _activeBlockColumnIndex;
    private double _blockLeftAtStart;
    private Flyout? _activeBlockFlyout;
    private Visual? _gestureCoordinateRoot;

    private Point _pointerOrigin;
    private double _explicitScrollOffsetDelta;
    private double _wheelScrollOffsetAtStart;
    private double _pendingWheelScrollOffsetDelta;
    private bool _wheelInputInProgress;
    private long _scrollChangedGeneration;
    private long _wheelInputStartGeneration;
    private double _wheelInputScrollOffsetDelta;
    private bool _wheelInputHasLayoutChange;
    private double _blockTopAtStart;
    private double _blockHeightAtStart;
    private bool _resizeGesture;
    private bool _blockWasDragged;
    private bool _blockPickerRequestInProgress;

    // Task-list / all-day drag-to-schedule state
    private TaskListItemViewModel? _pendingTaskDragItem;
    private Point _pendingTaskDragOrigin;
    private TaskListItemViewModel? _draggingTask;
    private IPointer? _draggingTaskPointer;
    private Border? _dropPreviewBorder;
    private Canvas? _dropPreviewCanvas;

    public CalendarDayView()
    {
        InitializeComponent();
        TimelineScrollViewer.ScrollChanged += OnTimelineScrollChanged;
        TimelineScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, OnTimelineWheelTunnel, RoutingStrategies.Tunnel);
        TimelineScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, OnTimelineWheelBubble, RoutingStrategies.Bubble, handledEventsToo: true);
        WeekTimelineScrollViewer.ScrollChanged += OnTimelineScrollChanged;
        WeekTimelineScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, OnTimelineWheelTunnel, RoutingStrategies.Tunnel);
        WeekTimelineScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, OnTimelineWheelBubble, RoutingStrategies.Bubble, handledEventsToo: true);

        TodayScrollViewer.AddHandler(InputElement.PointerPressedEvent, OnTaskDragSourcePointerPressed, RoutingStrategies.Tunnel);
        TodayTaskList.SelectionCleared += (_, _) => TaskSelectionCleared?.Invoke(this, EventArgs.Empty);
        WeekAllDayGrid.AddHandler(InputElement.PointerPressedEvent, OnTaskDragSourcePointerPressed, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerMovedEvent, OnViewPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerReleasedEvent, OnViewPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerCaptureLostEvent, OnViewPointerCaptureLost, RoutingStrategies.Tunnel);

        SizeChanged += OnCalendarViewSizeChanged;
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !IsVisible)
        {
            CancelActiveBlockGesture();
            CancelTaskDrag();
        }
    }

    public event EventHandler<TaskListItemViewModel>? TaskSelected;
    public event EventHandler? TaskSelectionChanged;
    public event EventHandler? TaskSelectionCleared;
    public event EventHandler<TaskListItemViewModel>? GoToProjectRequested;
    public event Func<DateTimeOffset, Task>? BlockPickerRequested;
    public event Action<Exception>? BlockPickerRequestFailed;
    public event Func<TaskListItemViewModel, DateTimeOffset?, DateTimeOffset?, Task>? BlockScheduleChangeRequested;
    // A task dropped on another day's All day row moves to that day, with no time.
    public event Func<TaskListItemViewModel, DateOnly, Task>? TaskDateChangeRequested;
    public event Func<TaskListItemViewModel, DateTimeOffset, DateTimeOffset, Task>? BlockEditRequested;
    public event Func<TaskListItemViewModel, Task<bool>>? TodayTaskCompletionRequested;

    public Vector TimelineOffset
    {
        get => ActiveTimelineScrollViewer.Offset;
        set => ActiveTimelineScrollViewer.Offset = value;
    }

    public Vector TodayOffset
    {
        get => TodayScrollViewer.Offset;
        set => TodayScrollViewer.Offset = value;
    }

    public int SelectedTaskCount => TodayTaskList.SelectedTaskCount;
    public IReadOnlyList<string> SelectedTaskIds => TodayTaskList.SelectedTaskIds;

    public void ResetTaskSelection() => TodayTaskList.ResetTaskSelection();

    public void ClearTaskSelection() => TodayTaskList.ClearTaskSelection();

    private ScrollViewer ActiveTimelineScrollViewer =>
        _viewModel?.IsWeekView == true ? WeekTimelineScrollViewer : TimelineScrollViewer;

    public void ScrollToCurrentTime()
    {
        if (_viewModel is null) return;
        var hour = _viewModel.IsCurrentPeriodToday ? _viewModel.LocalDateTimeFor(_viewModel.Now).Hour : 8;
        var offset = Math.Max(0, hour * CalendarDayViewModel.HourHeight - CalendarDayViewModel.HourHeight);
        Dispatcher.UIThread.Post(() =>
        {
            TimelineScrollViewer.Offset = new Vector(0, offset);
            WeekTimelineScrollViewer.Offset = new Vector(0, offset);
        }, DispatcherPriority.Loaded);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CancelActiveBlockGesture();
        CancelTaskDrag();
        if (_viewModel is not null)
        {
            _viewModel.Blocks.CollectionChanged -= OnBlocksChanged;
            _viewModel.WeekColumns.CollectionChanged -= OnBlocksChanged;
            _viewModel.PropertyChanged -= OnCalendarDayPropertyChanged;
            _viewModel.PreserveTodaySelection = update => update();
        }

        _viewModel = DataContext as CalendarDayViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Blocks.CollectionChanged += OnBlocksChanged;
            _viewModel.WeekColumns.CollectionChanged += OnBlocksChanged;
            _viewModel.PropertyChanged += OnCalendarDayPropertyChanged;
            _viewModel.PreserveTodaySelection = update =>
            {
                var selected = TodayTaskList.SelectedTaskCount;
                TodayTaskList.PreserveSelection(update);
                if (TodayTaskList.SelectedTaskCount == selected) return;
                TaskSelectionChanged?.Invoke(this, EventArgs.Empty);
                // Open the one task left once the refresh that removed the others has finished.
                if (selected > 1 && TodayTaskList.SelectedTaskCount == 1) Dispatcher.UIThread.Post(() =>
                {
                    if (TodayTaskList.SelectedTaskCount == 1 && TodayTaskList.SelectedItem is TaskListEntryViewModel { Task: { } task })
                        TaskSelected?.Invoke(this, task);
                });
            };
        }

        RebuildAllTimelines();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        UpdateResponsivePanelWidth();
        UpdateWeekContentWidth();
        ScrollToCurrentTime();
    }

    private void OnCalendarViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateResponsivePanelWidth();
    }

    private void UpdateResponsivePanelWidth()
    {
        if (Bounds.Width <= 0) return;
        CalendarTodayPanel.Width = Bounds.Width < 760
            ? Math.Clamp(Bounds.Width * 0.42, 220, 300)
            : 340;
    }

    private void OnWeekViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateWeekContentWidth();
    }

    private void UpdateWeekContentWidth()
    {
        var viewportWidth = WeekHorizontalScrollViewer.Bounds.Width;
        var minWidth = HourGutterWidth + CalendarDayViewModel.DaysPerWeek * MinWeekColumnWidth;
        var targetWidth = viewportWidth > 0 ? Math.Max(viewportWidth, minWidth) : minWidth;
        if (double.IsNaN(WeekContentGrid.Width) || Math.Abs(WeekContentGrid.Width - targetWidth) > 0.5)
        {
            WeekContentGrid.Width = targetWidth;
        }
    }

    private void OnTimelineSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_activeBlockIsWeek) CancelActiveBlockGesture();
        RebuildTimeline();
    }

    private void OnWeekTimelineSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_activeBlockIsWeek) CancelActiveBlockGesture();
        RebuildWeekTimeline();
    }

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_activeBlockBorder is null || !ReferenceEquals(sender, ActiveTimelineScrollViewer)) return;
        _scrollChangedGeneration++;
        var hasLayoutChange = e.ViewportDelta.Y != 0 || e.ExtentDelta.Y != 0;
        if (_wheelInputInProgress)
        {
            _wheelInputScrollOffsetDelta += e.OffsetDelta.Y;
            _wheelInputHasLayoutChange |= hasLayoutChange;
            return;
        }

        if (_pendingWheelScrollOffsetDelta != 0)
        {
            if (e.OffsetDelta.Y != 0 && !hasLayoutChange)
            {
                _explicitScrollOffsetDelta += e.OffsetDelta.Y - _pendingWheelScrollOffsetDelta;
            }
            _pendingWheelScrollOffsetDelta = 0;
            return;
        }

        if (e.OffsetDelta.Y != 0 && !hasLayoutChange)
        {
            _explicitScrollOffsetDelta += e.OffsetDelta.Y;
        }
    }

    private void OnTimelineWheelTunnel(object? sender, PointerWheelEventArgs e)
    {
        if (_activeBlockBorder is null || !ReferenceEquals(sender, ActiveTimelineScrollViewer)) return;
        _wheelInputInProgress = true;
        _wheelInputStartGeneration = _scrollChangedGeneration;
        _wheelInputScrollOffsetDelta = 0;
        _wheelInputHasLayoutChange = false;
        _wheelScrollOffsetAtStart = ActiveTimelineScrollViewer.Offset.Y;
    }

    private void OnTimelineWheelBubble(object? sender, PointerWheelEventArgs e)
    {
        if (!_wheelInputInProgress || !ReferenceEquals(sender, ActiveTimelineScrollViewer)) return;
        var wheelOffsetDelta = ActiveTimelineScrollViewer.Offset.Y - _wheelScrollOffsetAtStart;
        var scrollChangedDuringInput = _scrollChangedGeneration != _wheelInputStartGeneration;
        var scrollOffsetDelta = _wheelInputScrollOffsetDelta;
        var hasLayoutChange = _wheelInputHasLayoutChange;
        _wheelInputInProgress = false;
        _wheelInputStartGeneration = 0;
        _wheelInputScrollOffsetDelta = 0;
        _wheelInputHasLayoutChange = false;

        if (wheelOffsetDelta != 0)
        {
            _explicitScrollOffsetDelta += wheelOffsetDelta;
        }

        if (scrollChangedDuringInput)
        {
            if (hasLayoutChange)
            {
                _pendingWheelScrollOffsetDelta = 0;
            }
            else if (scrollOffsetDelta == 0)
            {
                _pendingWheelScrollOffsetDelta += wheelOffsetDelta;
            }
            else
            {
                _explicitScrollOffsetDelta += scrollOffsetDelta - _pendingWheelScrollOffsetDelta - wheelOffsetDelta;
                _pendingWheelScrollOffsetDelta = 0;
            }
        }
        else
        {
            _pendingWheelScrollOffsetDelta += wheelOffsetDelta;
        }
    }

    private void OnBlocksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueTimelineRebuild();
    }

    private void OnCalendarDayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CalendarDayViewModel.SelectedDate) or nameof(CalendarDayViewModel.ViewMode))
        {
            QueueTimelineRebuild();
        }
        else if (e.PropertyName is nameof(CalendarDayViewModel.Now) or nameof(CalendarDayViewModel.IsSelectedDayToday) or nameof(CalendarDayViewModel.IsCurrentPeriodToday))
        {
            QueueClockVisualUpdate();
        }
        else if (e.PropertyName == nameof(CalendarDayViewModel.IsTodayPanelOpen) && _viewModel?.IsTodayPanelOpen == false)
        {
            ResetTaskSelection();
        }
    }

    private void QueueTimelineRebuild()
    {
        CancelActiveBlockGesture();
        if (_timelineRenderQueued) return;

        _timelineRenderQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _timelineRenderQueued = false;
            CancelActiveBlockGesture();
            RebuildAllTimelines();
        }, DispatcherPriority.Background);
    }

    private void QueueClockVisualUpdate()
    {
        if (_clockVisualUpdateQueued) return;
        _clockVisualUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _clockVisualUpdateQueued = false;
            if (_viewModel is null) return;

            UpdateNowLineOnDayCanvas();
            UpdateNowLineOnWeekCanvas();
            UpdateBlockStatesOnCanvas(TimelineCanvas);
            UpdateBlockStatesOnCanvas(WeekTimelineCanvas);
        }, DispatcherPriority.Background);
    }

    private void UpdateNowLineOnDayCanvas()
    {
        if (_viewModel is null) return;
        var nowLine = TimelineCanvas.Children.OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("calendar-now-rule"));
        if (_viewModel.IsSelectedDayToday)
        {
            if (nowLine is null)
            {
                nowLine = new Border
                {
                    Height = 2,
                    Width = TimelineCanvas.Bounds.Width,
                    IsHitTestVisible = false,
                    Classes = { "calendar-now-rule" },
                };
                TimelineCanvas.Children.Add(nowLine);
            }

            Canvas.SetTop(nowLine, _viewModel.NowTop);
        }
        else if (nowLine is not null)
        {
            TimelineCanvas.Children.Remove(nowLine);
        }
    }

    private void UpdateNowLineOnWeekCanvas()
    {
        if (_viewModel is null) return;
        var nowLine = WeekTimelineCanvas.Children.OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("calendar-now-rule"));
        var todayIndex = -1;
        for (var i = 0; i < _viewModel.WeekColumns.Count; i++)
        {
            if (_viewModel.WeekColumns[i].IsToday)
            {
                todayIndex = i;
                break;
            }
        }

        if (todayIndex >= 0 && WeekTimelineCanvas.Bounds.Width > 0)
        {
            var colWidth = WeekTimelineCanvas.Bounds.Width / CalendarDayViewModel.DaysPerWeek;
            if (nowLine is null)
            {
                nowLine = new Border
                {
                    Height = 2,
                    IsHitTestVisible = false,
                    Classes = { "calendar-now-rule" },
                };
                WeekTimelineCanvas.Children.Add(nowLine);
            }

            nowLine.Width = colWidth;
            Canvas.SetLeft(nowLine, todayIndex * colWidth);
            Canvas.SetTop(nowLine, _viewModel.NowTop);
        }
        else if (nowLine is not null)
        {
            WeekTimelineCanvas.Children.Remove(nowLine);
        }
    }

    private static void UpdateBlockStatesOnCanvas(Canvas canvas)
    {
        foreach (var border in canvas.Children.OfType<Border>()
                     .Where(border => border.DataContext is CalendarDayBlockViewModel))
        {
            var block = (CalendarDayBlockViewModel)border.DataContext!;
            if (border.Opacity != block.Opacity) border.Opacity = block.Opacity;
            AutomationProperties.SetName(border, block.AccessibleName);
            var tooltip = block.CanResizeEnd
                ? $"{block.AccessibleName}. Click for actions; drag to move; drag the bottom edge to resize."
                : $"{block.AccessibleName}. Click for actions or drag to move.";
            if (!Equals(ToolTip.GetTip(border), tooltip)) ToolTip.SetTip(border, tooltip);

            var state = border.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(text => text.Classes.Contains("calendar-block-state"));
            if (state is not null)
            {
                if (state.Text != block.StateText) state.Text = block.StateText;
                var stateIsVisible = block.StateText.Length > 0;
                if (state.IsVisible != stateIsVisible) state.IsVisible = stateIsVisible;
            }
        }
    }

    private void RebuildAllTimelines()
    {
        RebuildTimeline();
        RebuildWeekHeaderAndAllDay();
        RebuildWeekTimeline();
    }

    private void RebuildTimeline()
    {
        HourLabelsCanvas.Children.Clear();
        TimelineCanvas.Children.Clear();
        if (_viewModel is null) return;

        var height = CalendarDayViewModel.HourHeight;
        var width = TimelineCanvas.Bounds.Width;
        for (var hour = 0; hour < CalendarDayViewModel.HoursPerDay; hour++)
        {
            var label = new TextBlock
            {
                Text = $"{hour:00}:00",
                Classes = { "calendar-hour-label" },
            };
            Canvas.SetTop(label, hour * height + 2);
            HourLabelsCanvas.Children.Add(label);

            AddRule(TimelineCanvas, hour * height, width, "calendar-hour-rule");
            if (hour < CalendarDayViewModel.HoursPerDay - 1)
            {
                AddRule(TimelineCanvas, hour * height + height / 2, width, "calendar-half-hour-rule");
            }
        }

        AddRule(TimelineCanvas, CalendarDayViewModel.HoursPerDay * height, width, "calendar-hour-rule");
        foreach (var block in _viewModel.Blocks)
        {
            AddBlock(TimelineCanvas, block, canvasLeft: 0, columnWidth: width, isWeekBlock: false, columnIndex: 0);
        }

        if (_viewModel.IsSelectedDayToday)
        {
            var nowLine = new Border
            {
                Height = 2,
                Width = width,
                IsHitTestVisible = false,
                Classes = { "calendar-now-rule" },
            };
            Canvas.SetTop(nowLine, _viewModel.NowTop);
            TimelineCanvas.Children.Add(nowLine);
        }
    }

    private void RebuildWeekHeaderAndAllDay()
    {
        WeekHeaderGrid.Children.Clear();
        WeekAllDayGrid.Children.Clear();
        if (_viewModel is null) return;

        foreach (var column in _viewModel.WeekColumns)
        {
            var headerStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            headerStack.Children.Add(new TextBlock
            {
                Text = column.DayName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            });
            headerStack.Children.Add(new TextBlock
            {
                Text = column.DayNumber,
                FontSize = 14,
                FontWeight = column.IsToday ? FontWeight.Bold : FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var headerButton = new Button
            {
                Content = headerStack,
                Classes = { "calendar-week-day-header" },
                Margin = new Thickness(2, 0),
            };
            if (column.IsToday) headerButton.Classes.Add("is-today");
            AutomationProperties.SetName(headerButton, column.HeaderAccessibleName);
            ToolTip.SetTip(headerButton, $"{column.FullDateText} — click to open Day view");
            var columnDate = column.Date;
            headerButton.Click += (_, _) =>
            {
                _viewModel?.SetSelectedDate(columnDate);
                _viewModel?.SetViewMode(CalendarViewMode.Day);
            };
            WeekHeaderGrid.Children.Add(headerButton);

            var allDayStack = new StackPanel { Spacing = 4, Margin = new Thickness(3, 0) };
            foreach (var task in column.AllDayTasks)
            {
                var chip = new Button
                {
                    DataContext = task,
                    Classes = { "calendar-allday-chip" },
                    Content = new TextBlock
                    {
                        Text = task.Title,
                        FontSize = 12,
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.NoWrap,
                    },
                };
                AutomationProperties.SetName(chip, $"{task.Title}, {column.FullDateText}, All day");
                ToolTip.SetTip(chip, $"{task.Title} — click to open details, or drag onto the timeline to schedule");
                chip.Click += OnAllDayTaskClicked;
                allDayStack.Children.Add(chip);
            }
            WeekAllDayGrid.Children.Add(allDayStack);
        }
    }

    private void RebuildWeekTimeline()
    {
        WeekHourLabelsCanvas.Children.Clear();
        WeekTimelineCanvas.Children.Clear();
        if (_viewModel is null) return;

        var height = CalendarDayViewModel.HourHeight;
        var width = WeekTimelineCanvas.Bounds.Width;
        var totalHeight = CalendarDayViewModel.HoursPerDay * height;

        for (var hour = 0; hour < CalendarDayViewModel.HoursPerDay; hour++)
        {
            var label = new TextBlock
            {
                Text = $"{hour:00}:00",
                Classes = { "calendar-hour-label" },
            };
            Canvas.SetTop(label, hour * height + 2);
            WeekHourLabelsCanvas.Children.Add(label);

            AddRule(WeekTimelineCanvas, hour * height, width, "calendar-hour-rule");
            if (hour < CalendarDayViewModel.HoursPerDay - 1)
            {
                AddRule(WeekTimelineCanvas, hour * height + height / 2, width, "calendar-half-hour-rule");
            }
        }

        AddRule(WeekTimelineCanvas, totalHeight, width, "calendar-hour-rule");

        var columnWidth = width > 0 ? width / CalendarDayViewModel.DaysPerWeek : MinWeekColumnWidth;
        for (var col = 1; col < CalendarDayViewModel.DaysPerWeek; col++)
        {
            var divider = new Border
            {
                Width = 1,
                Height = totalHeight,
                IsHitTestVisible = false,
                Classes = { "calendar-day-column-rule" },
            };
            Canvas.SetLeft(divider, col * columnWidth);
            Canvas.SetTop(divider, 0);
            WeekTimelineCanvas.Children.Add(divider);
        }

        for (var col = 0; col < _viewModel.WeekColumns.Count; col++)
        {
            var column = _viewModel.WeekColumns[col];
            var columnLeft = col * columnWidth;
            foreach (var block in column.Blocks)
            {
                AddBlock(WeekTimelineCanvas, block, columnLeft, columnWidth, isWeekBlock: true, columnIndex: col);
            }

            if (column.IsToday)
            {
                var nowLine = new Border
                {
                    Height = 2,
                    Width = columnWidth,
                    IsHitTestVisible = false,
                    Classes = { "calendar-now-rule" },
                };
                Canvas.SetLeft(nowLine, columnLeft);
                Canvas.SetTop(nowLine, _viewModel.NowTop);
                WeekTimelineCanvas.Children.Add(nowLine);
            }
        }
    }

    private static void AddRule(Canvas canvas, double top, double width, string styleClass)
    {
        var rule = new Border
        {
            Height = 1,
            Width = width,
            Classes = { styleClass },
            IsHitTestVisible = false,
        };
        Canvas.SetTop(rule, top);
        canvas.Children.Add(rule);
    }

    private void AddBlock(
        Canvas canvas,
        CalendarDayBlockViewModel block,
        double canvasLeft,
        double columnWidth,
        bool isWeekBlock,
        int columnIndex)
    {
        var horizontalInset = isWeekBlock ? 3d : 4d;
        var laneWidth = columnWidth * block.WidthFraction;
        var border = new Border
        {
            DataContext = block,
            Tag = new BlockRenderTag(isWeekBlock, columnIndex),
            Width = Math.Max(1, laneWidth - horizontalInset * 2),
            Height = block.Height,
            Padding = new Thickness(0),
            Opacity = block.Opacity,
            Focusable = true,
            Classes = { "calendar-day-block" },
            Child = BlockContent(block),
        };
        AutomationProperties.SetName(border, block.AccessibleName);
        ToolTip.SetTip(border, block.CanResizeEnd
            ? $"{block.AccessibleName}. Click for actions; drag to move; drag the bottom edge to resize."
            : $"{block.AccessibleName}. Click for actions or drag to move.");
        border.PointerPressed += OnBlockPointerPressed;
        border.PointerMoved += OnBlockPointerMoved;
        border.PointerReleased += OnBlockPointerReleased;
        border.PointerCaptureLost += OnBlockPointerCaptureLost;
        border.KeyDown += OnBlockKeyDown;
        Canvas.SetLeft(border, canvasLeft + columnWidth * block.LeftFraction + horizontalInset);
        Canvas.SetTop(border, block.Top);
        canvas.Children.Add(border);
    }

    private sealed record BlockRenderTag(bool IsWeek, int ColumnIndex);

    private static Control BlockContent(CalendarDayBlockViewModel block)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*"), ColumnSpacing = 0 };
        var accent = new Border { Classes = { "calendar-block-accent" }, CornerRadius = new CornerRadius(3) };
        content.Children.Add(accent);

        var text = new Grid
        {
            Margin = new Thickness(8, 0, 0, 0),
            RowDefinitions = new RowDefinitions(block.IsCompact ? "Auto" : "Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowSpacing = block.IsCompact ? 0 : 1,
        };
        Grid.SetColumn(text, 1);

        var title = new TextBlock
        {
            Text = block.Title,
            Classes = { "calendar-block-title" },
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            TextDecorations = block.IsCompleted ? TextDecorations.Strikethrough : null,
        };
        text.Children.Add(title);

        var state = new TextBlock
        {
            Text = block.StateText,
            Classes = { "calendar-block-state" },
            IsVisible = block.StateText.Length > 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(state, 1);
        text.Children.Add(state);

        if (block.IsCompact)
        {
            content.Children.Add(text);
            return WithResizeHandle(content, block);
        }

        var time = new TextBlock
        {
            Text = block.TimeText,
            Classes = { "calendar-block-time" },
        };
        Grid.SetRow(time, 1);
        Grid.SetColumnSpan(time, 2);
        text.Children.Add(time);
        content.Children.Add(text);
        return WithResizeHandle(content, block);
    }

    private static Control WithResizeHandle(Control content, CalendarDayBlockViewModel block)
    {
        var container = new Grid();
        container.Children.Add(new Border { Padding = new Thickness(6, 3), Child = content });
        if (!block.CanResizeEnd) return container;
        var handleHeight = Math.Min(3, Math.Max(0, (block.Height - 2) / 2));
        if (handleHeight <= 0) return container;
        var handle = new Border
        {
            Height = handleHeight,
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Classes = { "calendar-block-resize-handle" },
        };
        container.Children.Add(handle);
        return container;
    }

    private async void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || !e.GetCurrentPoint(TimelineCanvas).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        var position = e.GetPosition(TimelineCanvas);
        var start = _viewModel.GetTimelineClickStart(position.Y);
        await RequestBlockPickerAsync(start);
    }

    private async void OnWeekTimelinePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || !e.GetCurrentPoint(WeekTimelineCanvas).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        var position = e.GetPosition(WeekTimelineCanvas);
        var colIndex = GetWeekColumnIndex(position.X);
        if (colIndex < 0 || colIndex >= _viewModel.WeekColumns.Count) return;
        var targetDate = _viewModel.WeekColumns[colIndex].Date;
        var start = _viewModel.GetTimelineClickStartForDate(targetDate, position.Y);
        await RequestBlockPickerAsync(start);
    }

    private int GetWeekColumnIndex(double x)
    {
        var width = WeekTimelineCanvas.Bounds.Width;
        if (width <= 0) return 0;
        var colWidth = width / CalendarDayViewModel.DaysPerWeek;
        return Math.Clamp((int)(x / colWidth), 0, CalendarDayViewModel.DaysPerWeek - 1);
    }

    // --- Task drag-to-schedule from Today's tasks or Week all-day row ---

    private void OnTaskDragSourcePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (sender == TodayScrollViewer && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0)
            return;
        if (e.Source is Visual sourceVisual)
        {
            if (sourceVisual.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
                return;
            if (sourceVisual.FindAncestorOfType<Button>(includeSelf: true) is { } btn &&
                btn.Classes.Contains("task-project-link"))
                return;

            var task = FindTaskItemInAncestors(sourceVisual);
            if (task is not null)
            {
                _pendingTaskDragItem = task;
                _pendingTaskDragOrigin = e.GetPosition(this);
            }
        }
    }

    private static TaskListItemViewModel? FindTaskItemInAncestors(Visual visual)
    {
        Visual? current = visual;
        while (current is not null)
        {
            if (current is Control { DataContext: TaskListItemViewModel item })
                return item;
            current = current.GetVisualParent();
        }
        return null;
    }

    private void OnViewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingTask is not null)
        {
            UpdateTaskDropPreview(e);
            e.Handled = true;
            return;
        }

        if (_pendingTaskDragItem is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _pendingTaskDragItem = null;
            return;
        }

        var current = e.GetPosition(this);
        var dx = current.X - _pendingTaskDragOrigin.X;
        var dy = current.Y - _pendingTaskDragOrigin.Y;
        if (Math.Sqrt(dx * dx + dy * dy) < TaskDragThreshold) return;

        _draggingTask = _pendingTaskDragItem;
        _pendingTaskDragItem = null;
        _draggingTaskPointer = e.Pointer;
        e.Pointer.Capture(this);
        UpdateTaskDropPreview(e);
        e.Handled = true;
    }

    private async void OnViewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pendingTaskDragItem = null;
        if (_draggingTask is null) return;

        var task = _draggingTask;
        var dropTarget = ResolveTaskDropTarget(e, task);
        var allDayDate = dropTarget is null ? ResolveAllDayDropDate(e) : null;
        CancelTaskDrag();
        e.Handled = true;

        if (allDayDate is { } date && date != task.Task.PlannedOn && TaskDateChangeRequested is { } moveDate)
        {
            await moveDate(task, date);
            QueueTimelineRebuild();
            return;
        }

        if (dropTarget is not { } target || _viewModel is null || BlockScheduleChangeRequested is not { } handler)
            return;

        await handler(task, target.Start, target.End);
        _viewModel.AnnounceScheduled(task, target.Start, target.End);
        QueueTimelineRebuild();
    }

    private void OnViewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingTask is not null)
        {
            CancelTaskDrag();
        }
    }

    private (Canvas Canvas, DateOnly Date, DateTimeOffset Start, DateTimeOffset End, double Left, double Width, double Top, double Height)? ResolveTaskDropTarget(
        PointerEventArgs e,
        TaskListItemViewModel task)
    {
        if (_viewModel is null) return null;

        if (_viewModel.IsWeekView && WeekTimelineCanvas.Bounds.Width > 0)
        {
            var horizontalViewportPos = e.GetPosition(WeekHorizontalScrollViewer);
            if (horizontalViewportPos.X < 0 || horizontalViewportPos.X > WeekHorizontalScrollViewer.Bounds.Width ||
                horizontalViewportPos.Y < 0 || horizontalViewportPos.Y > WeekHorizontalScrollViewer.Bounds.Height)
                return null;
            var verticalViewportPos = e.GetPosition(WeekTimelineScrollViewer);
            if (verticalViewportPos.Y < 0 || verticalViewportPos.Y > WeekTimelineScrollViewer.Bounds.Height)
                return null;
            var pos = e.GetPosition(WeekTimelineCanvas);
            if (pos.X < 0 || pos.X > WeekTimelineCanvas.Bounds.Width || pos.Y < 0 || pos.Y > WeekTimelineCanvas.Bounds.Height)
                return null;
            var colIndex = GetWeekColumnIndex(pos.X);
            if (colIndex < 0 || colIndex >= _viewModel.WeekColumns.Count) return null;
            var date = _viewModel.WeekColumns[colIndex].Date;
            var schedule = _viewModel.GetDropSchedule(date, pos.Y, task.Task.DurationMinutes);
            var layout = _viewModel.TimelineLayoutFor(date, schedule.Start, schedule.End);
            if (layout is null) return null;
            var colWidth = WeekTimelineCanvas.Bounds.Width / CalendarDayViewModel.DaysPerWeek;
            return (WeekTimelineCanvas, date, schedule.Start, schedule.End, colIndex * colWidth + 3, Math.Max(1, colWidth - 6), layout.Value.Top, layout.Value.Height);
        }

        if (!_viewModel.IsWeekView && TimelineCanvas.Bounds.Width > 0)
        {
            var viewportPos = e.GetPosition(TimelineScrollViewer);
            if (viewportPos.X < 0 || viewportPos.X > TimelineScrollViewer.Bounds.Width ||
                viewportPos.Y < 0 || viewportPos.Y > TimelineScrollViewer.Bounds.Height)
                return null;
            var pos = e.GetPosition(TimelineCanvas);
            if (pos.X < 0 || pos.X > TimelineCanvas.Bounds.Width || pos.Y < 0 || pos.Y > TimelineCanvas.Bounds.Height)
                return null;
            var date = _viewModel.SelectedDate;
            var schedule = _viewModel.GetDropSchedule(date, pos.Y, task.Task.DurationMinutes);
            var layout = _viewModel.TimelineLayoutFor(date, schedule.Start, schedule.End);
            if (layout is null) return null;
            return (TimelineCanvas, date, schedule.Start, schedule.End, 4, Math.Max(1, TimelineCanvas.Bounds.Width - 8), layout.Value.Top, layout.Value.Height);
        }

        return null;
    }

    // The day whose All day row is under the pointer in Week view, if any.
    internal DateOnly? ResolveAllDayDropDate(PointerEventArgs e) =>
        ResolveAllDayDropDate(e.GetPosition(WeekAllDayRow), e.GetPosition(WeekAllDayGrid));

    internal DateOnly? ResolveAllDayDropDate(Point inRow, Point inGrid)
    {
        if (_viewModel is not { IsWeekView: true } || !WeekAllDayRow.IsEffectivelyVisible || WeekAllDayGrid.Bounds.Width <= 0) return null;
        if (inRow.Y < 0 || inRow.Y > WeekAllDayRow.Bounds.Height || inGrid.X < 0 || inGrid.X >= WeekAllDayGrid.Bounds.Width) return null;
        var column = (int)(inGrid.X / (WeekAllDayGrid.Bounds.Width / CalendarDayViewModel.DaysPerWeek));
        return column >= 0 && column < _viewModel.WeekColumns.Count ? _viewModel.WeekColumns[column].Date : null;
    }

    private void UpdateTaskDropPreview(PointerEventArgs e)
    {
        if (_draggingTask is null)
        {
            RemoveTaskDropPreview();
            return;
        }

        var target = ResolveTaskDropTarget(e, _draggingTask);
        if (target is null)
        {
            RemoveTaskDropPreview();
            return;
        }

        var t = target.Value;
        if (_dropPreviewBorder is null || !ReferenceEquals(_dropPreviewCanvas, t.Canvas))
        {
            RemoveTaskDropPreview();
            _dropPreviewCanvas = t.Canvas;
            _dropPreviewBorder = new Border
            {
                IsHitTestVisible = false,
                Classes = { "calendar-drop-preview" },
            };
            t.Canvas.Children.Add(_dropPreviewBorder);
        }

        _dropPreviewBorder.Width = t.Width;
        _dropPreviewBorder.Height = t.Height;
        Canvas.SetLeft(_dropPreviewBorder, t.Left);
        Canvas.SetTop(_dropPreviewBorder, t.Top);
    }

    private void RemoveTaskDropPreview()
    {
        if (_dropPreviewBorder is not null && _dropPreviewCanvas is not null)
        {
            _dropPreviewCanvas.Children.Remove(_dropPreviewBorder);
        }
        _dropPreviewBorder = null;
        _dropPreviewCanvas = null;
    }

    private void CancelTaskDrag()
    {
        var pointer = _draggingTaskPointer;
        _pendingTaskDragItem = null;
        _draggingTask = null;
        _draggingTaskPointer = null;
        RemoveTaskDropPreview();
        pointer?.Capture(null);
    }

    // --- Existing block move/resize gesture handlers (Day & Week) ---

    private void OnBlockPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: CalendarDayBlockViewModel block } border ||
            !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var tag = border.Tag as BlockRenderTag;
        _activeBlock = block;
        _activeBlockBorder = border;
        _activeBlockPointer = e.Pointer;
        _activeBlockIsWeek = tag?.IsWeek == true;
        _activeBlockColumnIndex = tag?.ColumnIndex ?? 0;
        _gestureCoordinateRoot = (Visual?)TopLevel.GetTopLevel(this) ?? this;
        _pointerOrigin = e.GetPosition(_gestureCoordinateRoot);
        _explicitScrollOffsetDelta = 0;
        _pendingWheelScrollOffsetDelta = 0;
        _wheelInputInProgress = false;
        _wheelInputStartGeneration = 0;
        _wheelInputScrollOffsetDelta = 0;
        _wheelInputHasLayoutChange = false;
        _blockLeftAtStart = Canvas.GetLeft(border);
        _blockTopAtStart = Canvas.GetTop(border);
        _blockHeightAtStart = border.Bounds.Height;
        _resizeGesture = IsPointerOnResizeHandle(border, e.GetPosition(border));
        _blockWasDragged = false;
        border.Focus();
        e.Pointer.Capture(border);
        e.Handled = true;
    }

    private void OnBlockPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || !ReferenceEquals(border, _activeBlockBorder) || _viewModel is null) return;
        var deltaY = GetGestureDeltaY(e);
        var deltaX = _activeBlockIsWeek && !_resizeGesture ? GetGestureDeltaX(e) : 0;
        if (!_blockWasDragged && Math.Abs(deltaY) < 4 && Math.Abs(deltaX) < 4) return;
        _blockWasDragged = true;
        var dayDelta = GetDayDelta(e);
        var schedule = GetDragSchedule(_activeBlock!, deltaY, dayDelta, _resizeGesture);
        UpdateBlockPreview(border, schedule.Start, schedule.End, dayDelta);
        e.Handled = true;
    }

    private async void OnBlockPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not Border border || !ReferenceEquals(border, _activeBlockBorder) || _activeBlock is null) return;
        var block = _activeBlock;
        var wasDragged = _blockWasDragged;
        var resizeGesture = _resizeGesture;
        var isWeek = _activeBlockIsWeek;
        var deltaY = GetGestureDeltaY(e);
        var deltaX = isWeek && !resizeGesture ? GetGestureDeltaX(e) : 0;
        var dayDelta = GetDayDelta(e);
        var startLeft = _blockLeftAtStart;
        var startTop = _blockTopAtStart;
        var startHeight = _blockHeightAtStart;
        ResetActiveBlockGestureState();
        e.Pointer.Capture(null);
        e.Handled = true;

        if (!wasDragged)
        {
            border.Height = startHeight;
            Canvas.SetLeft(border, startLeft);
            Canvas.SetTop(border, startTop);
            border.IsVisible = true;
            ShowBlockFlyout(border, block);
            return;
        }

        if (_viewModel is null || BlockScheduleChangeRequested is not { } handler)
        {
            border.Height = startHeight;
            Canvas.SetLeft(border, startLeft);
            Canvas.SetTop(border, startTop);
            border.IsVisible = true;
            return;
        }

        var schedule = GetDragSchedule(block, deltaY, dayDelta, resizeGesture);
        UpdateBlockPreview(border, schedule.Start, schedule.End, dayDelta);
        await handler(block.Item, schedule.Start, schedule.End);
        if (resizeGesture)
            _viewModel.AnnounceResized(block.Item, schedule.Start, schedule.End);
        else
            _viewModel.AnnounceMoved(block.Item, schedule.Start, schedule.End);
        QueueTimelineRebuild();
    }

    private void OnBlockPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (sender is not Border border || !ReferenceEquals(border, _activeBlockBorder)) return;
        border.Height = _blockHeightAtStart;
        Canvas.SetLeft(border, _blockLeftAtStart);
        Canvas.SetTop(border, _blockTopAtStart);
        border.IsVisible = true;
        ResetActiveBlockGestureState();
    }

    private void CancelActiveBlockGesture()
    {
        if (_activeBlockBorder is not { } border) return;
        var pointer = _activeBlockPointer;
        border.Height = _blockHeightAtStart;
        Canvas.SetLeft(border, _blockLeftAtStart);
        Canvas.SetTop(border, _blockTopAtStart);
        border.IsVisible = true;
        ResetActiveBlockGestureState();
        pointer?.Capture(null);
    }

    private void ResetActiveBlockGestureState()
    {
        _activeBlockBorder = null;
        _activeBlockPointer = null;
        _activeBlock = null;
        _activeBlockIsWeek = false;
        _activeBlockColumnIndex = 0;
        _blockWasDragged = false;
        _resizeGesture = false;
        _gestureCoordinateRoot = null;
        _explicitScrollOffsetDelta = 0;
        _pendingWheelScrollOffsetDelta = 0;
        _wheelInputInProgress = false;
        _wheelInputStartGeneration = 0;
        _wheelInputScrollOffsetDelta = 0;
        _wheelInputHasLayoutChange = false;
    }

    private double GetGestureDeltaY(PointerEventArgs e) =>
        e.GetPosition(_gestureCoordinateRoot ?? this).Y - _pointerOrigin.Y + _explicitScrollOffsetDelta;

    private double GetGestureDeltaX(PointerEventArgs e) =>
        e.GetPosition(_gestureCoordinateRoot ?? this).X - _pointerOrigin.X;

    private int GetDayDelta(PointerEventArgs e)
    {
        if (!_activeBlockIsWeek || _resizeGesture) return 0;
        var width = WeekTimelineCanvas.Bounds.Width;
        if (width <= 0) return 0;
        var pointerX = e.GetPosition(WeekTimelineCanvas).X;
        var colWidth = width / CalendarDayViewModel.DaysPerWeek;
        var targetColumn = Math.Clamp((int)Math.Floor(pointerX / colWidth), 0, CalendarDayViewModel.DaysPerWeek - 1);
        return targetColumn - _activeBlockColumnIndex;
    }

    private (DateTimeOffset Start, DateTimeOffset End) GetDragSchedule(
        CalendarDayBlockViewModel block,
        double deltaY,
        int dayDelta,
        bool resizeGesture) =>
        resizeGesture
            ? _viewModel!.ResizeBlockEndBy(block, deltaY)
            : _viewModel!.MoveBlockBy(block, deltaY, dayDelta);

    private static bool IsPointerOnResizeHandle(Border block, Point pointerPosition)
    {
        var handle = block.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(child => child.Classes.Contains("calendar-block-resize-handle"));
        if (handle is null || handle.TranslatePoint(default, block) is not { } origin) return false;
        return pointerPosition.X >= origin.X && pointerPosition.X < origin.X + handle.Bounds.Width &&
            pointerPosition.Y >= origin.Y && pointerPosition.Y < origin.Y + handle.Bounds.Height;
    }

    private void UpdateBlockPreview(Border border, DateTimeOffset start, DateTimeOffset end, int dayDelta)
    {
        if (_viewModel is null) return;
        var targetDate = _activeBlockIsWeek && _activeBlock is not null
            ? _activeBlock.ColumnDate.AddDays(dayDelta)
            : _viewModel.SelectedDate;

        if (_viewModel.TimelineLayoutFor(targetDate, start, end) is not { } layout)
        {
            border.IsVisible = false;
            return;
        }

        border.IsVisible = true;
        if (_activeBlockIsWeek && WeekTimelineCanvas.Bounds.Width > 0)
        {
            var colWidth = WeekTimelineCanvas.Bounds.Width / CalendarDayViewModel.DaysPerWeek;
            var targetCol = Math.Clamp(_activeBlockColumnIndex + dayDelta, 0, CalendarDayViewModel.DaysPerWeek - 1);
            Canvas.SetLeft(border, targetCol * colWidth + 3);
        }
        Canvas.SetTop(border, layout.Top);
        border.Height = layout.Height;
    }

    private void OnBlockKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) ||
            sender is not Border { DataContext: CalendarDayBlockViewModel block } border)
        {
            return;
        }

        ShowBlockFlyout(border, block);
        e.Handled = true;
    }

    private void ShowBlockFlyout(Border border, CalendarDayBlockViewModel block)
    {
        var content = new StackPanel { MinWidth = 240, Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = block.Title,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        var start = _viewModel?.LocalDateTimeFor(block.Start).ToString("dddd, d MMMM · HH:mm") ?? block.TimeText;
        var end = _viewModel?.LocalDateTimeFor(block.End).ToString("dddd, d MMMM · HH:mm") ?? block.TimeText;
        content.Children.Add(new TextBlock
        {
            Text = $"{start} – {end}",
            TextWrapping = TextWrapping.Wrap,
        });

        var flyout = new Flyout { Content = content };
        _activeBlockFlyout = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeBlockFlyout, flyout)) _activeBlockFlyout = null;
        };
        var openButton = new Button { Content = "Open task", HorizontalAlignment = HorizontalAlignment.Stretch };
        openButton.Click += (_, _) =>
        {
            flyout.Hide();
            TaskSelected?.Invoke(this, block.Item);
        };
        content.Children.Add(openButton);

        if (block.Item.ShowProjectLink)
        {
            var projectButton = new Button { Content = "Go to project →", HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(projectButton, block.Item.GoToProjectAccessibleName);
            projectButton.Click += (_, _) =>
            {
                flyout.Hide();
                GoToProjectRequested?.Invoke(this, block.Item);
            };
            content.Children.Add(projectButton);
        }

        var editButton = new Button { Content = "Edit time", HorizontalAlignment = HorizontalAlignment.Stretch };
        editButton.Click += async (_, _) =>
        {
            flyout.Hide();
            if (BlockEditRequested is { } edit) await edit(block.Item, block.Start, block.End);
        };
        content.Children.Add(editButton);

        var unscheduleButton = new Button { Content = "Unschedule", HorizontalAlignment = HorizontalAlignment.Stretch };
        unscheduleButton.Click += async (_, _) =>
        {
            flyout.Hide();
            if (BlockScheduleChangeRequested is { } remove)
            {
                await remove(block.Item, null, null);
                _viewModel?.AnnounceUnscheduled(block.Item);
            }
        };
        content.Children.Add(unscheduleButton);
        flyout.ShowAt(border);
    }

    private void OnPreviousPeriodClicked(object? sender, RoutedEventArgs e) => _viewModel?.PreviousPeriod();

    private void OnNextPeriodClicked(object? sender, RoutedEventArgs e) => _viewModel?.NextPeriod();

    private void OnGoToTodayClicked(object? sender, RoutedEventArgs e)
    {
        _viewModel?.GoToToday();
        ScrollToCurrentTime();
    }

    private async void OnAddBlockClicked(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        await RequestBlockPickerAsync(_viewModel.GetAddBlockStart(_viewModel.Now));
    }

    private async Task RequestBlockPickerAsync(DateTimeOffset start)
    {
        if (_blockPickerRequestInProgress || BlockPickerRequested is not { } handler) return;
        _blockPickerRequestInProgress = true;
        try
        {
            await handler(start);
        }
        catch (Exception exception)
        {
            BlockPickerRequestFailed?.Invoke(exception);
        }
        finally
        {
            _blockPickerRequestInProgress = false;
        }
    }

    private void OnCloseTodayPanelClicked(object? sender, RoutedEventArgs e) => _viewModel?.CloseTodayPanel();

    private void OnTodayTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskListItemViewModel task }) return;
        if (TodayTaskList.ItemsView.OfType<TaskListEntryViewModel>().FirstOrDefault(entry => entry.Task?.Task.Id == task.Task.Id) is { } entry)
            TodayTaskList.ActivateTask(entry);
        TaskSelected?.Invoke(this, task);
    }

    private void OnTodayTaskSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != TodayTaskList || TodayTaskList.IsRestoringSelection) return;
        TaskSelectionChanged?.Invoke(this, EventArgs.Empty);
        if (TodayTaskList.IsSelectingTasks && e.RemovedItems.Count > 0 && TodayTaskList.SelectedTaskCount == 1 &&
            TodayTaskList.SelectedItem is TaskListEntryViewModel { Task: { } task })
            TaskSelected?.Invoke(this, task);
    }

    private void OnAllDayTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskListItemViewModel task }) return;
        ResetTaskSelection();
        TaskSelected?.Invoke(this, task);
    }

    private void OnTodayGoToProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskListItemViewModel task })
            GoToProjectRequested?.Invoke(this, task);
    }

    private void OnTodayTaskContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: TaskListItemViewModel task } row)
            TaskProjectMenu.Open(row, e, task, () => GoToProjectRequested?.Invoke(this, task));
    }

    private async void OnTodayTaskCompletionClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is CheckBox { DataContext: TaskListItemViewModel task } checkBox)
        {
            var isCompleted = task.Task.IsCompleted;
            checkBox.IsEnabled = false;
            try
            {
                if (TodayTaskCompletionRequested is { } completionRequested)
                {
                    isCompleted = await completionRequested(task);
                }
            }
            finally
            {
                checkBox.IsChecked = isCompleted;
                checkBox.IsEnabled = true;
            }
        }
    }
}
