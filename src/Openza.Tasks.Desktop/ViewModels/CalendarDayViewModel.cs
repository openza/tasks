using System.Collections.ObjectModel;
using System.Globalization;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels.Navigation;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed class CalendarDayViewModel : ObservableObject
{
    public const int HoursPerDay = 24;
    public const int DaysPerWeek = 7;
    public const double HourHeight = 64;
    public const int DefaultDragDurationMinutes = 30;
    internal const double TimelineHeightValue = HoursPerDay * HourHeight;
    private const int MinutesPerQuarterHour = 15;
    private const int LastQuarterHour = HoursPerDay * 60 - MinutesPerQuarterHour;

    private readonly List<TaskListItemViewModel> _scheduledTasks = [];
    private readonly List<TaskListItemViewModel> _blockPickerTasks = [];
    private readonly List<TaskListItemViewModel> _todayTaskSource = [];
    private readonly List<TaskListItemViewModel> _todayTasks = [];
    private readonly List<TaskListItemViewModel> _nextActionTasks = [];
    private readonly TimeZoneInfo _timeZone;
    private readonly DayOfWeek _firstDayOfWeek;
    private TaskViewContext? _dayTaskContext;
    private DateOnly _selectedDate = DateOnly.FromDateTime(DateTime.Now);
    private DateTimeOffset _now = DateTimeOffset.Now;
    private string? _todaySpaceId;
    private CalendarViewMode _viewMode = CalendarViewMode.List;
    private bool _isTodayPanelOpen;
    private bool _hasSetDayTasks;
    private string _todaySearchText = string.Empty;
    private string _liveAnnouncement = string.Empty;

    public CalendarDayViewModel(TimeZoneInfo? timeZone = null, DayOfWeek? firstDayOfWeek = null)
    {
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _firstDayOfWeek = firstDayOfWeek ?? CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        RebuildWeekColumns();
    }

    public ObservableCollection<CalendarDayBlockViewModel> Blocks { get; } = [];
    public ObservableCollection<CalendarWeekDayColumnViewModel> WeekColumns { get; } = [];
    public ObservableCollection<TaskListItemViewModel> FilteredTodayTasks { get; } = [];
    public ObservableCollection<TaskListItemViewModel> FilteredNextActionTasks { get; } = [];
    // The side panel's rows: each group under its heading, and no heading over an empty group.
    public ObservableCollection<TaskListEntryViewModel> TodayPanelEntries { get; } = [];
    public IReadOnlyList<TaskListItemViewModel> BlockPickerTasks => _blockPickerTasks;
    public IReadOnlyList<int> Hours { get; } = Enumerable.Range(0, HoursPerDay).ToArray();
    public double TimelineHeight => TimelineHeightValue;
    public DayOfWeek FirstDayOfWeek => _firstDayOfWeek;

    public DateOnly SelectedDate
    {
        get => _selectedDate;
        private set
        {
            if (!SetProperty(ref _selectedDate, value)) return;
            OnPropertyChanged(nameof(SelectedDateText));
            OnPropertyChanged(nameof(WeekStart));
            OnPropertyChanged(nameof(WeekEnd));
            OnPropertyChanged(nameof(WeekRangeText));
            OnPropertyChanged(nameof(HeaderDateText));
            OnPropertyChanged(nameof(IsSelectedDayToday));
            OnPropertyChanged(nameof(IsCurrentPeriodToday));
            OnPropertyChanged(nameof(NowTop));
            RebuildBlocks();
        }
    }

    public DateTimeOffset Now => _now;
    public CalendarViewMode ViewMode => _viewMode;
    public bool IsDayView => _viewMode == CalendarViewMode.Day;
    public bool IsWeekView => _viewMode == CalendarViewMode.Week;
    public bool IsTimelineView => _viewMode is CalendarViewMode.Day or CalendarViewMode.Week;
    public bool IsTodayPanelOpen => _isTodayPanelOpen;
    public DateOnly TodayDate => DateOnly.FromDateTime(LocalDateTimeFor(Now));
    public bool IsSelectedDayToday => SelectedDate == TodayDate;
    public bool IsCurrentPeriodToday => IsWeekView ? WeekColumns.Any(column => column.IsToday) : IsSelectedDayToday;
    public DateOnly WeekStart
    {
        get
        {
            var offset = ((int)SelectedDate.DayOfWeek - (int)_firstDayOfWeek + DaysPerWeek) % DaysPerWeek;
            return SelectedDate.AddDays(-offset);
        }
    }
    public DateOnly WeekEnd => WeekStart.AddDays(DaysPerWeek - 1);
    public string SelectedDateText => SelectedDate.ToDateTime(TimeOnly.MinValue).ToString("dddd, d MMMM");
    public string WeekRangeText
    {
        get
        {
            var start = WeekStart.ToDateTime(TimeOnly.MinValue);
            var end = WeekEnd.ToDateTime(TimeOnly.MinValue);
            if (WeekStart.Year == WeekEnd.Year && WeekStart.Month == WeekEnd.Month)
                return $"{WeekStart.Day} – {end:d MMMM}";
            if (WeekStart.Year == WeekEnd.Year)
                return $"{start:d MMM} – {end:d MMM}";
            return $"{start:d MMM yyyy} – {end:d MMM yyyy}";
        }
    }
    public string HeaderDateText => IsWeekView ? WeekRangeText : SelectedDateText;
    public string PreviousPeriodAccessibleName => IsWeekView ? "Previous week" : "Previous day";
    public string NextPeriodAccessibleName => IsWeekView ? "Next week" : "Next day";
    public bool HasAnyWeekAllDayTasks => WeekColumns.Any(column => column.HasAllDayTasks);
    public string LiveAnnouncement => _liveAnnouncement;
    public string TodaySummaryText => $"{LocalDateTimeFor(Now):dddd, d MMMM} · {PanelTaskCount} task{(PanelTaskCount == 1 ? string.Empty : "s")}";
    private int PanelTaskCount => _todayTasks.Count + _nextActionTasks.Count;
    public string NowText => $"Now · {LocalDateTimeFor(Now):HH:mm}";
    public double NowTop => LocalDateTimeFor(Now).TimeOfDay.TotalMinutes * HourHeight / 60;
    public string TodayEmptyText => string.IsNullOrWhiteSpace(TodaySearchText) ? "Nothing for today or next" : "No matching tasks";
    public bool HasNoTodayTasks => FilteredTodayTasks.Count == 0 && FilteredNextActionTasks.Count == 0;

    public string TodaySearchText
    {
        get => _todaySearchText;
        set
        {
            if (SetProperty(ref _todaySearchText, value ?? string.Empty))
            {
                RebuildFilteredTodayTasks();
            }
        }
    }

    public void SetViewMode(CalendarViewMode mode)
    {
        if (_viewMode == mode) return;
        _viewMode = mode;
        OnPropertyChanged(nameof(ViewMode));
        OnPropertyChanged(nameof(IsDayView));
        OnPropertyChanged(nameof(IsWeekView));
        OnPropertyChanged(nameof(IsTimelineView));
        OnPropertyChanged(nameof(HeaderDateText));
        OnPropertyChanged(nameof(IsCurrentPeriodToday));
        OnPropertyChanged(nameof(PreviousPeriodAccessibleName));
        OnPropertyChanged(nameof(NextPeriodAccessibleName));
    }

    public void SetDayView(bool isDayView) =>
        SetViewMode(isDayView ? CalendarViewMode.Day : CalendarViewMode.List);

    public void ToggleTodayPanel() => SetTodayPanelOpen(!IsTodayPanelOpen);

    public void CloseTodayPanel() => SetTodayPanelOpen(false);

    public void SetTodayPanelOpen(bool isOpen)
    {
        if (_isTodayPanelOpen == isOpen) return;
        _isTodayPanelOpen = isOpen;
        OnPropertyChanged(nameof(IsTodayPanelOpen));
    }

    public void PreviousDay() => SetSelectedDate(SelectedDate.AddDays(-1));

    public void NextDay() => SetSelectedDate(SelectedDate.AddDays(1));

    public void PreviousWeek() => SetSelectedDate(SelectedDate.AddDays(-DaysPerWeek));

    public void NextWeek() => SetSelectedDate(SelectedDate.AddDays(DaysPerWeek));

    public void PreviousPeriod()
    {
        if (IsWeekView) PreviousWeek();
        else PreviousDay();
    }

    public void NextPeriod()
    {
        if (IsWeekView) NextWeek();
        else NextDay();
    }

    public void GoToToday() => SetSelectedDate(TodayDate);

    public void SetSelectedDate(DateOnly date) => SelectedDate = date;

    public void Announce(string message)
    {
        if (_liveAnnouncement == message)
        {
            _liveAnnouncement = string.Empty;
            OnPropertyChanged(nameof(LiveAnnouncement));
        }

        _liveAnnouncement = message;
        OnPropertyChanged(nameof(LiveAnnouncement));
    }

    public void AnnounceScheduled(TaskListItemViewModel item, DateTimeOffset start, DateTimeOffset end)
    {
        var localStart = LocalDateTimeFor(start);
        var localEnd = LocalDateTimeFor(end);
        Announce($"Scheduled {item.Title} for {localStart:dddd, d MMMM}, {localStart:HH:mm} – {localEnd:HH:mm}");
    }

    public void AnnounceMoved(TaskListItemViewModel item, DateTimeOffset start, DateTimeOffset end)
    {
        var localStart = LocalDateTimeFor(start);
        var localEnd = LocalDateTimeFor(end);
        Announce($"Moved {item.Title} to {localStart:dddd, d MMMM}, {localStart:HH:mm} – {localEnd:HH:mm}");
    }

    public void AnnounceResized(TaskListItemViewModel item, DateTimeOffset start, DateTimeOffset end)
    {
        var localStart = LocalDateTimeFor(start);
        var localEnd = LocalDateTimeFor(end);
        Announce($"Resized {item.Title} to {localStart:HH:mm} – {localEnd:HH:mm}");
    }

    public void AnnounceUnscheduled(TaskListItemViewModel item) =>
        Announce($"Unscheduled {item.Title}");

    public void SetNow(DateTimeOffset now)
    {
        if (_now == now) return;
        var previousDate = TodayDate;
        _now = now;
        var currentDate = TodayDate;
        OnPropertyChanged(nameof(Now));
        OnPropertyChanged(nameof(TodayDate));
        OnPropertyChanged(nameof(IsSelectedDayToday));
        OnPropertyChanged(nameof(NowText));
        OnPropertyChanged(nameof(NowTop));
        if (previousDate != currentDate)
        {
            RebuildTodayTasks();
        }
        else
        {
            OnPropertyChanged(nameof(TodaySummaryText));
        }
        foreach (var block in Blocks)
        {
            block.SetNow(now);
        }
        foreach (var column in WeekColumns)
        {
            column.IsToday = column.Date == currentDate;
            foreach (var block in column.Blocks)
            {
                block.SetNow(now);
            }
        }
        OnPropertyChanged(nameof(IsCurrentPeriodToday));
    }

    public void SetScheduledTasks(IEnumerable<TaskListItemViewModel> tasks)
    {
        _scheduledTasks.Clear();
        _scheduledTasks.AddRange(tasks);
        RebuildBlocks();
    }

    public void SetDayTasks(IEnumerable<TaskListItemViewModel> tasks, TaskViewContext? context = null)
    {
        var dayTasks = tasks
            .Where(item => item.Task.IsOpen || item.Task.IsCompleted)
            .ToArray();
        if (_hasSetDayTasks && _dayTaskContext == context && HasSameDayTasks(_scheduledTasks, dayTasks)) return;

        _hasSetDayTasks = true;
        _dayTaskContext = context;
        _scheduledTasks.Clear();
        _scheduledTasks.AddRange(dayTasks);
        _blockPickerTasks.Clear();
        _blockPickerTasks.AddRange(dayTasks
            .Where(item => item.Task.IsOpen && string.IsNullOrWhiteSpace(item.Task.ParentId))
            .OrderBy(item => item.Task.WorkflowStatus == TaskWorkflowStatus.Next ? 0 : 1)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase));
        RebuildBlocks();
    }

    private static bool HasSameDayTasks(IReadOnlyList<TaskListItemViewModel> current, IReadOnlyList<TaskListItemViewModel> incoming)
    {
        if (current.Count != incoming.Count) return false;

        var currentById = new Dictionary<string, TaskListItemViewModel>(StringComparer.Ordinal);
        foreach (var item in current)
        {
            if (!currentById.TryAdd(item.Task.Id, item)) return false;
        }

        foreach (var right in incoming)
        {
            if (!currentById.TryGetValue(right.Task.Id, out var left) ||
                !HasSameTask(left.Task, right.Task) ||
                left.ProjectName != right.ProjectName ||
                left.ViewKind != right.ViewKind ||
                left.IsProjectView != right.IsProjectView ||
                left.SubtaskProgressText != right.SubtaskProgressText ||
                left.MatchingSubtaskText != right.MatchingSubtaskText)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasSameTask(TaskItem left, TaskItem right) =>
        left with { Labels = right.Labels } == right &&
        left.Labels.OrderBy(label => label.Id, StringComparer.Ordinal)
            .SequenceEqual(right.Labels.OrderBy(label => label.Id, StringComparer.Ordinal));

    public DateTimeOffset GetTimelineClickStart(double top) =>
        GetTimelineClickStartForDate(SelectedDate, top);

    public DateTimeOffset GetTimelineClickStartForDate(DateOnly date, double top) =>
        TimelineStartAt(date, top, RoundToQuarterHour);

    private DateTimeOffset TimelineStartAt(DateOnly date, double top, Func<DateTime, DateTime> snap)
    {
        var clickedTime = LocalTimeAtTimelinePosition(date, top);
        var roundedTime = snap(clickedTime);
        if (IsInvalidLocalTime(roundedTime))
        {
            var dayStart = clickedTime.Date;
            roundedTime = Enumerable.Range(0, HoursPerDay * 60 / MinutesPerQuarterHour)
                .Select(quarter => dayStart.AddMinutes(quarter * MinutesPerQuarterHour))
                .Where(candidate => !IsInvalidLocalTime(candidate))
                .OrderBy(candidate => (candidate - clickedTime).Duration())
                .ThenByDescending(candidate => candidate)
                .FirstOrDefault(roundedTime);
        }

        return ResolveLocalTime(roundedTime);
    }

    public (DateTimeOffset Start, DateTimeOffset End) GetDropSchedule(
        DateOnly targetDate,
        double top,
        int? existingDurationMinutes = null)
    {
        // A dropped task starts in the quarter hour under the pointer: dropping anywhere in 16:00-16:14 gives 16:00.
        var start = TimelineStartAt(targetDate, top, FloorToQuarterHour);
        var durationMinutes = existingDurationMinutes is > 0 ? existingDurationMinutes.Value : DefaultDragDurationMinutes;
        return (start, AddTimelineDuration(start, TimeSpan.FromMinutes(durationMinutes)));
    }

    public DateTimeOffset GetAddBlockStart(DateTimeOffset now)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, _timeZone);
        var dayStart = SelectedDate.ToDateTime(TimeOnly.MinValue);
        if (DateOnly.FromDateTime(localNow.DateTime) != SelectedDate)
        {
            return ResolveLocalTime(dayStart.AddHours(9));
        }

        var wholeMinutes = localNow.Hour * 60 + localNow.Minute;
        var nextQuarter = Math.Ceiling(wholeMinutes / (double)MinutesPerQuarterHour) * MinutesPerQuarterHour;
        return ResolveLocalTime(dayStart.AddMinutes(Math.Min(nextQuarter, LastQuarterHour)), localNow.Offset);
    }

    public (DateTimeOffset Start, DateTimeOffset End) MoveBlockTo(CalendarDayBlockViewModel block, double top) =>
        MoveBlockTo(block, SelectedDate, top);

    public (DateTimeOffset Start, DateTimeOffset End) MoveBlockTo(CalendarDayBlockViewModel block, DateOnly targetDate, double top)
    {
        var start = SnapLocalTime(LocalTimeAtTimelinePosition(targetDate, top), LocalOffsetFor(block.Start));
        return (start, AddTimelineDuration(start, block.End - block.Start));
    }

    public (DateTimeOffset Start, DateTimeOffset End) MoveBlockBy(CalendarDayBlockViewModel block, double verticalDelta, int dayDelta = 0)
    {
        var localStart = TimeZoneInfo.ConvertTime(block.Start, _timeZone).DateTime;
        if (DateOnly.FromDateTime(localStart) >= block.ColumnDate)
        {
            return MoveBlockTo(block, block.ColumnDate.AddDays(dayDelta), block.Top + verticalDelta);
        }

        var adjustedLocalStart = localStart.AddDays(dayDelta).AddMinutes(verticalDelta * 60 / HourHeight);
        var start = SnapLocalTime(adjustedLocalStart, LocalOffsetFor(block.Start));
        return (start, AddTimelineDuration(start, block.End - block.Start));
    }

    public DateTimeOffset AddTimelineDuration(DateTimeOffset start, TimeSpan duration) =>
        TimeZoneInfo.ConvertTime(start.Add(duration), _timeZone);

    public (double Top, double Height)? TimelineLayoutFor(DateTimeOffset start, DateTimeOffset end) =>
        TimelineLayoutFor(SelectedDate, start, end);

    public (double Top, double Height)? TimelineLayoutFor(DateOnly date, DateTimeOffset start, DateTimeOffset end)
    {
        var dayStartInstant = ResolveLocalDayBoundary(date);
        var dayEndInstant = ResolveLocalDayBoundary(date.AddDays(1));
        if (end <= start || end <= dayStartInstant || start >= dayEndInstant) return null;

        var visibleStart = start < dayStartInstant ? dayStartInstant : start;
        var visibleEnd = end > dayEndInstant ? dayEndInstant : end;
        if (visibleEnd <= visibleStart) return null;

        var localStart = TimeZoneInfo.ConvertTime(visibleStart, _timeZone).DateTime;
        var localEnd = TimeZoneInfo.ConvertTime(visibleEnd, _timeZone).DateTime;
        var top = localStart.TimeOfDay.TotalMinutes * HourHeight / 60;
        var height = CalendarDayBlockViewModel.HeightFor(localStart, localEnd, visibleEnd - visibleStart);
        return (top, height);
    }

    public (DateTimeOffset Start, DateTimeOffset End) ResizeBlockEndBy(CalendarDayBlockViewModel block, double verticalDelta)
    {
        var localEnd = TimeZoneInfo.ConvertTime(block.End, _timeZone).DateTime;
        var adjustedLocalEnd = localEnd.AddMinutes(verticalDelta * 60 / HourHeight);
        var end = SnapLocalTime(adjustedLocalEnd, LocalOffsetFor(block.End));
        var minimumEnd = block.Start.AddMinutes(15);
        if (end < minimumEnd)
        {
            var minimumLocal = TimeZoneInfo.ConvertTime(minimumEnd, _timeZone).DateTime;
            var roundedUpMinutes = Math.Ceiling(minimumLocal.TimeOfDay.TotalMinutes / 15) * 15;
            end = ResolveLocalTime(minimumLocal.Date.AddMinutes(roundedUpMinutes), LocalOffsetFor(minimumEnd));
        }
        return (block.Start, end);
    }

    public void SetTodayTaskSource(IEnumerable<TaskListItemViewModel> tasks, string? spaceId)
    {
        _todayTaskSource.Clear();
        _todayTaskSource.AddRange(tasks);
        _todaySpaceId = spaceId;
        RebuildTodayTasks();
    }

    private void RebuildTodayTasks()
    {
        var today = DateOnly.FromDateTime(Now.LocalDateTime);
        var sourceById = _todayTaskSource.ToDictionary(item => item.Task.Id, StringComparer.Ordinal);
        var tasks = _todayTaskSource.Select(item => item.Task).ToArray();
        TaskListItemViewModel[] ItemsOf(TaskListKind kind) => TaskListProjection.Build(
                tasks, new TaskQuery { SpaceId = _todaySpaceId, Kind = kind }, today)
            .Where(task => string.IsNullOrWhiteSpace(task.ParentId))
            .Select(task => sourceById[task.Id])
            .ToArray();

        _todayTasks.Clear();
        _todayTasks.AddRange(ItemsOf(TaskListKind.Today));
        var todayIds = _todayTasks.Select(item => item.Task.Id).ToHashSet(StringComparer.Ordinal);
        _nextActionTasks.Clear();
        _nextActionTasks.AddRange(ItemsOf(TaskListKind.NextActions).Where(item => !todayIds.Contains(item.Task.Id)));

        OnPropertyChanged(nameof(TodaySummaryText));
        RebuildFilteredTodayTasks();
    }

    // The view wraps row updates so the Today selection survives a refresh.
    internal Action<Action> PreserveTodaySelection { get; set; } = update => update();

    private void RebuildFilteredTodayTasks()
    {
        var search = TodaySearchText.Trim();
        TaskListItemViewModel[] Matching(IEnumerable<TaskListItemViewModel> tasks) => tasks.Where(task => string.IsNullOrWhiteSpace(search) ||
            task.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
            task.CalendarPanelMetadataText.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        static void Reconcile(ObservableCollection<TaskListItemViewModel> current, IEnumerable<TaskListItemViewModel> matches) =>
            MainWindowViewModel.ReconcileItems(current, matches, task => task.Task.Id,
                (existing, updated) => existing.HasSameContent(updated) ? existing : updated);

        Reconcile(FilteredTodayTasks, Matching(_todayTasks));
        Reconcile(FilteredNextActionTasks, Matching(_nextActionTasks));

        var entries = new List<TaskListEntryViewModel>();
        void AddGroup(string title, IReadOnlyList<TaskListItemViewModel> tasks)
        {
            if (tasks.Count == 0) return;
            entries.Add(TaskListEntryViewModel.Header(title, title, tasks.Count, isExpanded: true));
            entries.AddRange(tasks.Select(task => TaskListEntryViewModel.Item(task)));
        }
        AddGroup("Today", FilteredTodayTasks);
        AddGroup("Next Actions", FilteredNextActionTasks);

        PreserveTodaySelection(() => MainWindowViewModel.ReconcileItems(TodayPanelEntries, entries,
            entry => (entry.IsHeader, Id: entry.Task?.Task.Id ?? entry.GroupKey),
            (existing, updated) => existing.UpdateFrom(updated)));
        OnPropertyChanged(nameof(HasNoTodayTasks));
        OnPropertyChanged(nameof(TodayEmptyText));
    }

    private void RebuildBlocks()
    {
        Blocks.Clear();
        BuildBlocksForDate(SelectedDate, Blocks, includeDateInAccessibleName: false);
        RebuildWeekColumns();
    }

    private void RebuildWeekColumns()
    {
        WeekColumns.Clear();
        var weekStart = WeekStart;
        var today = TodayDate;
        for (var i = 0; i < DaysPerWeek; i++)
        {
            var date = weekStart.AddDays(i);
            var column = new CalendarWeekDayColumnViewModel(date, date == today);
            BuildBlocksForDate(date, column.Blocks, includeDateInAccessibleName: true);
            foreach (var task in _scheduledTasks
                         .Where(item => IsAllDayTaskForDate(item.Task, date))
                         .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                column.AllDayTasks.Add(task);
            }
            WeekColumns.Add(column);
        }

        OnPropertyChanged(nameof(HasAnyWeekAllDayTasks));
        OnPropertyChanged(nameof(IsCurrentPeriodToday));
    }

    private void BuildBlocksForDate(
        DateOnly date,
        ObservableCollection<CalendarDayBlockViewModel> target,
        bool includeDateInAccessibleName)
    {
        var dayStartInstant = ResolveLocalDayBoundary(date);
        var dayEndInstant = ResolveLocalDayBoundary(date.AddDays(1));
        foreach (var task in _scheduledTasks)
        {
            if (task.Task.ScheduledStart is not { } start ||
                (!task.Task.IsOpen && !task.Task.IsCompleted))
            {
                continue;
            }

            var end = task.Task.ScheduledEnd ?? start.AddHours(1);
            if (end <= start) continue;

            if (end <= dayStartInstant || start >= dayEndInstant) continue;

            var clippedStart = start < dayStartInstant ? dayStartInstant : start;
            var clippedEnd = end > dayEndInstant ? dayEndInstant : end;
            if (clippedEnd <= clippedStart) continue;

            var localStart = TimeZoneInfo.ConvertTime(clippedStart, _timeZone).DateTime;
            var localEnd = TimeZoneInfo.ConvertTime(clippedEnd, _timeZone).DateTime;
            target.Add(new CalendarDayBlockViewModel(
                task, start, end, clippedStart, clippedEnd, localStart, localEnd, Now, includeDateInAccessibleName));
        }

        AssignOverlapColumns(target);
    }

    private bool IsAllDayTaskForDate(TaskItem task, DateOnly date)
    {
        if (!task.IsOpen || !string.IsNullOrWhiteSpace(task.ParentId) || task.ScheduledStart is not null)
            return false;

        var plannedDate = task.PlannedOn ?? (task.PlannedAt is { } plannedAt
            ? DateOnly.FromDateTime(LocalDateTimeFor(plannedAt))
            : (DateOnly?)null);
        var deadlineDate = task.DeadlineOn ?? (task.DeadlineAt is { } deadlineAt
            ? DateOnly.FromDateTime(LocalDateTimeFor(deadlineAt))
            : (DateOnly?)null);
        return plannedDate == date || deadlineDate == date;
    }

    private DateTimeOffset ResolveLocalDayBoundary(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        for (var minute = 0; minute < 48 * 60; minute++)
        {
            if (!_timeZone.IsInvalidTime(local))
            {
                var offsets = _timeZone.IsAmbiguousTime(local)
                    ? _timeZone.GetAmbiguousTimeOffsets(local)
                    : [_timeZone.GetUtcOffset(local)];
                return new DateTimeOffset(local, offsets.Max());
            }

            local = local.AddMinutes(1);
        }

        throw new InvalidOperationException($"No valid local time found for {date} in {_timeZone.Id}.");
    }

    private DateTime LocalTimeAtTimelinePosition(DateOnly date, double top)
    {
        var minutes = Math.Clamp(top * 60 / HourHeight, 0, LastQuarterHour);
        return date.ToDateTime(TimeOnly.MinValue).AddMinutes(minutes);
    }

    private DateTimeOffset SnapLocalTime(DateTime localTime, TimeSpan? preferredOffset = null) =>
        ResolveLocalTime(RoundToQuarterHour(localTime), preferredOffset);

    private static DateTime FloorToQuarterHour(DateTime localTime)
    {
        var quarters = Math.Floor(localTime.TimeOfDay.TotalMinutes / MinutesPerQuarterHour);
        return localTime.Date.AddMinutes(quarters * MinutesPerQuarterHour);
    }

    private static DateTime RoundToQuarterHour(DateTime localTime)
    {
        var quarters = Math.Round(localTime.TimeOfDay.TotalMinutes / MinutesPerQuarterHour, MidpointRounding.AwayFromZero);
        return localTime.Date.AddMinutes(quarters * MinutesPerQuarterHour);
    }

    public DateTime LocalDateTimeFor(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _timeZone).DateTime;

    public TimeSpan LocalOffsetFor(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _timeZone).Offset;

    public bool IsInvalidLocalTime(DateTime localTime) => _timeZone.IsInvalidTime(DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified));

    public DateTimeOffset ResolveLocalTime(DateTime localTime, TimeSpan? preferredOffset = null)
    {
        localTime = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        for (var minute = 0; minute < 48 * 60; minute++)
        {
            if (!_timeZone.IsInvalidTime(localTime))
            {
                var offsets = _timeZone.IsAmbiguousTime(localTime) ? _timeZone.GetAmbiguousTimeOffsets(localTime) : null;
                var offset = offsets is not null && preferredOffset is { } preferred && offsets.Contains(preferred)
                    ? preferred
                    : offsets?.Max() ?? _timeZone.GetUtcOffset(localTime);
                return new DateTimeOffset(localTime, offset);
            }

            localTime = localTime.AddMinutes(1);
        }

        throw new InvalidOperationException($"No valid local time was found near {localTime}.");
    }

    private static void AssignOverlapColumns(IReadOnlyList<CalendarDayBlockViewModel> blocks)
    {
        var cluster = new List<CalendarDayBlockViewModel>();
        var clusterEnd = DateTime.MinValue;

        foreach (var block in blocks.OrderBy(block => block.LocalStart).ThenBy(block => block.LayoutEnd))
        {
            if (cluster.Count > 0 && block.LocalStart >= clusterEnd)
            {
                AssignClusterColumns(cluster);
                cluster.Clear();
                clusterEnd = DateTime.MinValue;
            }

            cluster.Add(block);
            if (block.LayoutEnd > clusterEnd) clusterEnd = block.LayoutEnd;
        }

        if (cluster.Count > 0) AssignClusterColumns(cluster);
    }

    private static void AssignClusterColumns(IReadOnlyList<CalendarDayBlockViewModel> cluster)
    {
        var active = new List<(int Column, DateTime End)>();
        var maxColumns = 1;
        var assignments = new List<(CalendarDayBlockViewModel Block, int Column)>();

        foreach (var block in cluster.OrderBy(block => block.LocalStart).ThenBy(block => block.LayoutEnd))
        {
            active.RemoveAll(item => item.End <= block.LocalStart);
            var column = 0;
            while (active.Any(item => item.Column == column)) column++;
            active.Add((column, block.LayoutEnd));
            assignments.Add((block, column));
            maxColumns = Math.Max(maxColumns, active.Count);
        }

        foreach (var (block, column) in assignments)
        {
            block.SetOverlapColumn(column, maxColumns);
        }
    }
}
