using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

public sealed class CalendarWeekAndPlanningTests
{
    private static readonly DateOnly TestWednesday = new(2026, 6, 17);

    private static DateTimeOffset AtUtc(DateOnly day, int hour, int minute = 0) =>
        new(day.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);

    private static TaskListItemViewModel Item(
        string id,
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        int? durationMinutes = null,
        DateOnly? plannedOn = null,
        DateOnly? deadlineOn = null,
        TaskCompletionState state = TaskCompletionState.Open,
        string? parentId = null) => new(new TaskItem
        {
            Id = id,
            Title = id,
            CreatedAt = AtUtc(TestWednesday, 8),
            ScheduledStart = start,
            ScheduledEnd = end,
            DurationMinutes = durationMinutes,
            PlannedOn = plannedOn,
            DeadlineOn = deadlineOn,
            CompletionState = state,
            ParentId = parentId,
        }, null);

    private static TimeZoneInfo CreateEasternTestTimeZone()
    {
        var daylightStart = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var daylightEnd = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        return TimeZoneInfo.CreateCustomTimeZone(
            "Calendar Week Test Eastern",
            TimeSpan.FromHours(-5),
            "Calendar Week Test Eastern",
            "EST",
            "EDT",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2026, 1, 1),
                new DateTime(2026, 12, 31),
                TimeSpan.FromHours(1),
                daylightStart,
                daylightEnd)]);
    }

    [Fact]
    public void Week_columns_follow_locale_first_day_of_week_and_navigate_by_seven_days()
    {
        var mondayStart = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        mondayStart.SetSelectedDate(TestWednesday); // Wed 2026-06-17
        mondayStart.SetViewMode(CalendarViewMode.Week);

        Assert.Equal(new DateOnly(2026, 6, 15), mondayStart.WeekStart);
        Assert.Equal(new DateOnly(2026, 6, 21), mondayStart.WeekEnd);
        Assert.Equal(7, mondayStart.WeekColumns.Count);
        Assert.Equal(DayOfWeek.Monday, mondayStart.WeekColumns[0].Date.DayOfWeek);
        Assert.Equal(DayOfWeek.Sunday, mondayStart.WeekColumns[6].Date.DayOfWeek);
        Assert.Equal("Previous week", mondayStart.PreviousPeriodAccessibleName);
        Assert.Equal("Next week", mondayStart.NextPeriodAccessibleName);

        mondayStart.NextPeriod();
        Assert.Equal(new DateOnly(2026, 6, 22), mondayStart.WeekStart);
        mondayStart.PreviousPeriod();
        Assert.Equal(new DateOnly(2026, 6, 15), mondayStart.WeekStart);

        var sundayStart = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Sunday);
        sundayStart.SetSelectedDate(TestWednesday);
        Assert.Equal(new DateOnly(2026, 6, 14), sundayStart.WeekStart);
        Assert.Equal(new DateOnly(2026, 6, 20), sundayStart.WeekEnd);
        Assert.Equal(DayOfWeek.Sunday, sundayStart.WeekColumns[0].Date.DayOfWeek);
        Assert.Equal(DayOfWeek.Saturday, sundayStart.WeekColumns[6].Date.DayOfWeek);
    }

    [Fact]
    public void Week_all_day_row_lists_dated_tasks_without_a_time_and_excludes_scheduled_completed_and_subtasks()
    {
        var viewModel = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        viewModel.SetSelectedDate(TestWednesday);
        var monday = new DateOnly(2026, 6, 15);
        var tuesday = new DateOnly(2026, 6, 16);

        var datedOnly = Item("Dated task", plannedOn: monday);
        var deadlineOnly = Item("Deadline task", deadlineOn: tuesday);
        var sameDateAndDeadline = Item("Both dates", plannedOn: monday, deadlineOn: monday);
        var timedBlock = Item("Timed task", start: AtUtc(monday, 10), end: AtUtc(monday, 11), plannedOn: monday);
        var completedDated = Item("Completed dated", plannedOn: monday, state: TaskCompletionState.Completed);
        var subtaskDated = Item("Subtask dated", plannedOn: monday, parentId: "parent-1");

        viewModel.SetDayTasks([datedOnly, deadlineOnly, sameDateAndDeadline, timedBlock, completedDated, subtaskDated]);

        Assert.True(viewModel.HasAnyWeekAllDayTasks);
        var mondayColumn = viewModel.WeekColumns[0];
        var tuesdayColumn = viewModel.WeekColumns[1];

        Assert.Equal(["Both dates", "Dated task"], mondayColumn.AllDayTasks.Select(t => t.Title));
        Assert.Single(mondayColumn.Blocks, b => b.Title == "Timed task");
        Assert.Equal(["Deadline task"], tuesdayColumn.AllDayTasks.Select(t => t.Title));
        Assert.Empty(tuesdayColumn.Blocks);
    }

    [Fact]
    public void Drop_schedule_uses_30_minute_default_and_the_quarter_hour_under_the_pointer()
    {
        var viewModel = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        viewModel.SetSelectedDate(TestWednesday);

        // 09:08 is in the 09:00 quarter hour, default 30 minutes -> 09:30
        var top = (9 * 60 + 8) * CalendarDayViewModel.HourHeight / 60;
        var (start, end) = viewModel.GetDropSchedule(TestWednesday, top);

        Assert.Equal(AtUtc(TestWednesday, 9, 0), start);
        Assert.Equal(AtUtc(TestWednesday, 9, 30), end);

        // 09:14 is still in the 09:00 quarter hour; 09:15 starts the next one
        Assert.Equal(AtUtc(TestWednesday, 9, 0), viewModel.GetDropSchedule(TestWednesday, (9 * 60 + 14) * CalendarDayViewModel.HourHeight / 60).Start);
        Assert.Equal(AtUtc(TestWednesday, 9, 15), viewModel.GetDropSchedule(TestWednesday, (9 * 60 + 15) * CalendarDayViewModel.HourHeight / 60).Start);

        // Existing duration is preserved when positive
        var (startExisting, endExisting) = viewModel.GetDropSchedule(TestWednesday, top, existingDurationMinutes: 45);
        Assert.Equal(AtUtc(TestWednesday, 9, 0), startExisting);
        Assert.Equal(AtUtc(TestWednesday, 9, 45), endExisting);
    }

    [Fact]
    public void Week_cross_day_move_and_resize_snap_to_15_minutes_and_preserve_duration()
    {
        var viewModel = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        viewModel.SetSelectedDate(TestWednesday);
        var monday = new DateOnly(2026, 6, 15);
        var task = Item("Deep work", start: AtUtc(monday, 9, 0), end: AtUtc(monday, 10, 30));
        viewModel.SetDayTasks([task]);

        var mondayBlock = Assert.Single(viewModel.WeekColumns[0].Blocks);
        // Move +2 days (to Wednesday) and +37 minutes (snaps to +30 min -> 09:30)
        var verticalDelta = 37 * CalendarDayViewModel.HourHeight / 60;
        var (movedStart, movedEnd) = viewModel.MoveBlockBy(mondayBlock, verticalDelta, dayDelta: 2);

        Assert.Equal(AtUtc(TestWednesday, 9, 30), movedStart);
        Assert.Equal(AtUtc(TestWednesday, 11, 0), movedEnd);

        // Resize end by +20 min -> snaps to +15 min (10:45)
        var (resizedStart, resizedEnd) = viewModel.ResizeBlockEndBy(mondayBlock, 20 * CalendarDayViewModel.HourHeight / 60);
        Assert.Equal(AtUtc(monday, 9, 0), resizedStart);
        Assert.Equal(AtUtc(monday, 10, 45), resizedEnd);
    }

    [Fact]
    public void Week_view_handles_dst_spring_forward_and_fall_back_transitions()
    {
        var eastern = CreateEasternTestTimeZone();
        var viewModel = new CalendarDayViewModel(eastern, DayOfWeek.Sunday);

        // Spring-forward Sunday: 2026-03-08 (02:00-02:59 skipped)
        var springSunday = new DateOnly(2026, 3, 8);
        viewModel.SetSelectedDate(springSunday);
        var invalidTop = (2 * 60 + 20) * CalendarDayViewModel.HourHeight / 60;
        var (dropStart, dropEnd) = viewModel.GetDropSchedule(springSunday, invalidTop);

        Assert.False(eastern.IsInvalidTime(viewModel.LocalDateTimeFor(dropStart)));
        Assert.Equal(TimeSpan.FromMinutes(30), dropEnd - dropStart);

        // Fall-back Sunday: 2026-11-01 (01:00-01:59 repeated)
        var fallSunday = new DateOnly(2026, 11, 1);
        viewModel.SetSelectedDate(fallSunday);
        var startEdt = new DateTimeOffset(2026, 11, 1, 1, 0, 0, TimeSpan.FromHours(-4));
        var endEst = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-5)); // 1.5 hours absolute
        var task = Item("Fall-back block", start: startEdt, end: endEst);
        viewModel.SetDayTasks([task]);

        var block = Assert.Single(viewModel.WeekColumns[0].Blocks);
        Assert.Equal(TimeSpan.FromMinutes(90), block.End - block.Start);

        // Moving block to Monday preserves 90-minute absolute duration
        var (movedStart, movedEnd) = viewModel.MoveBlockBy(block, 0, dayDelta: 1);
        Assert.Equal(TimeSpan.FromMinutes(90), movedEnd - movedStart);
        Assert.Equal(new DateOnly(2026, 11, 2), DateOnly.FromDateTime(viewModel.LocalDateTimeFor(movedStart)));
    }

    [Fact]
    public void Week_blocks_include_day_title_start_end_in_accessible_name_and_announce_changes()
    {
        var viewModel = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        viewModel.SetSelectedDate(TestWednesday);
        viewModel.SetNow(AtUtc(TestWednesday, 8, 0));
        var task = Item("Write report", start: AtUtc(TestWednesday, 9, 0), end: AtUtc(TestWednesday, 10, 0));
        viewModel.SetDayTasks([task]);

        var weekBlock = Assert.Single(viewModel.WeekColumns[2].Blocks);
        Assert.Contains("Write report", weekBlock.AccessibleName);
        Assert.Contains("Wednesday", weekBlock.AccessibleName);
        Assert.Contains("09:00 – 10:00", weekBlock.AccessibleName);

        viewModel.AnnounceMoved(task, AtUtc(TestWednesday, 11, 0), AtUtc(TestWednesday, 12, 0));
        Assert.Contains("Moved Write report", viewModel.LiveAnnouncement);
        Assert.Contains("11:00 – 12:00", viewModel.LiveAnnouncement);

        viewModel.AnnounceResized(task, AtUtc(TestWednesday, 11, 0), AtUtc(TestWednesday, 12, 30));
        Assert.Contains("Resized Write report", viewModel.LiveAnnouncement);
        Assert.Contains("11:00 – 12:30", viewModel.LiveAnnouncement);

        viewModel.AnnounceUnscheduled(task);
        Assert.Equal("Unscheduled Write report", viewModel.LiveAnnouncement);
    }

    [Fact]
    public void Block_picker_edit_mode_supports_changing_start_date_time_and_duration()
    {
        var calendarDay = new CalendarDayViewModel(TimeZoneInfo.Utc, DayOfWeek.Monday);
        calendarDay.SetSelectedDate(TestWednesday);
        var task = Item("Review PR", start: AtUtc(TestWednesday, 9, 0), end: AtUtc(TestWednesday, 10, 0));
        calendarDay.SetDayTasks([task]);

        var picker = new CalendarBlockPickerViewModel(calendarDay, AtUtc(TestWednesday, 9, 0), task, 60);
        picker.StartDate = new DateTime(2026, 6, 19); // Friday
        picker.StartTimeText = "14:30";
        picker.DurationMinutes = 45;

        var result = Assert.IsType<CalendarBlockPickerResult>(picker.CreateResult());
        Assert.Equal(AtUtc(new DateOnly(2026, 6, 19), 14, 30), result.Start);
        Assert.Equal(AtUtc(new DateOnly(2026, 6, 19), 15, 15), result.End);
    }

    [Fact]
    public async Task Detail_pane_schedule_editor_sets_updates_and_unschedules_keeping_date_and_deadline()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"openza-cal-detail-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteTaskStore(dbPath);
            await store.InitializeAsync();
            var task = new TaskItem
            {
                Id = "detail-sched-1",
                Title = "Keyboard scheduled task",
                PlannedOn = new DateOnly(2026, 6, 18),
                DeadlineOn = new DateOnly(2026, 6, 20),
                CreatedAt = AtUtc(TestWednesday, 8),
            };
            await store.UpsertTaskAsync(task);

            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), reminderTimeZone: TimeZoneInfo.Utc);
            await vm.InitializeAsync();
            vm.SelectedTask = vm.Tasks.First(t => t.Task.Id == task.Id);

            // Set schedule via keyboard detail pane properties
            vm.DetailScheduleDate = new DateTime(2026, 6, 17);
            vm.DetailScheduleTime = new TimeSpan(10, 30, 0);
            vm.DetailScheduleDurationMinutes = 45;
            Assert.True(await vm.SaveSelectedAsync());

            var saved = await store.GetTaskAsync(task.Id);
            Assert.NotNull(saved);
            Assert.Equal(AtUtc(TestWednesday, 10, 30), saved!.ScheduledStart);
            Assert.Equal(AtUtc(TestWednesday, 11, 15), saved.ScheduledEnd);
            Assert.Equal(45, saved.DurationMinutes);
            Assert.Equal(new DateOnly(2026, 6, 18), saved.PlannedOn);
            Assert.Equal(new DateOnly(2026, 6, 20), saved.DeadlineOn);

            // Unrelated edit preserves schedule
            vm.DetailNotes = "Updated notes only";
            Assert.True(await vm.SaveSelectedAsync());
            var afterNotes = await store.GetTaskAsync(task.Id);
            Assert.Equal(AtUtc(TestWednesday, 10, 30), afterNotes!.ScheduledStart);
            Assert.Equal(AtUtc(TestWednesday, 11, 15), afterNotes.ScheduledEnd);
            Assert.Equal(45, afterNotes.DurationMinutes);

            // Unschedule clears start/end/duration, keeps Date and Deadline
            vm.ClearDetailSchedule();
            Assert.True(await vm.SaveSelectedAsync());
            var unscheduled = await store.GetTaskAsync(task.Id);
            Assert.Null(unscheduled!.ScheduledStart);
            Assert.Null(unscheduled.ScheduledEnd);
            Assert.Null(unscheduled.DurationMinutes);
            Assert.Equal(new DateOnly(2026, 6, 18), unscheduled.PlannedOn);
            Assert.Equal(new DateOnly(2026, 6, 20), unscheduled.DeadlineOn);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Giving_a_dated_task_time_on_another_day_moves_its_date_and_an_undated_task_stays_undated()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"openza-cal-move-day-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteTaskStore(dbPath);
            await store.InitializeAsync();
            var dated = new TaskItem { Id = "dated-1", Title = "Dated", PlannedOn = TestWednesday, CreatedAt = AtUtc(TestWednesday, 8) };
            var undated = new TaskItem { Id = "undated-1", Title = "Undated", CreatedAt = AtUtc(TestWednesday, 8) };
            await store.UpsertTaskAsync(dated);
            await store.UpsertTaskAsync(undated);
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), reminderTimeZone: TimeZoneInfo.Utc);
            await vm.InitializeAsync();
            var saturday = TestWednesday.AddDays(3);

            // Same day: only the time is set.
            await vm.SetCalendarTaskScheduleAsync(new TaskListItemViewModel(dated, null, TaskListKind.Calendar), AtUtc(TestWednesday, 16, 0), AtUtc(TestWednesday, 16, 30));
            Assert.Equal(TestWednesday, (await store.GetTaskAsync(dated.Id))!.PlannedOn);

            // Another day: the date moves with the time.
            await vm.SetCalendarTaskScheduleAsync(new TaskListItemViewModel((await store.GetTaskAsync(dated.Id))!, null, TaskListKind.Calendar), AtUtc(saturday, 16, 0), AtUtc(saturday, 16, 30));
            var moved = (await store.GetTaskAsync(dated.Id))!;
            Assert.Equal(saturday, moved.PlannedOn);
            Assert.Equal(AtUtc(saturday, 16, 0).ToUnixTimeMilliseconds(), moved.ScheduledStart!.Value.ToUnixTimeMilliseconds());

            // Unscheduling keeps the date.
            await vm.SetCalendarTaskScheduleAsync(new TaskListItemViewModel(moved, null, TaskListKind.Calendar), null, null);
            Assert.Equal(saturday, (await store.GetTaskAsync(dated.Id))!.PlannedOn);

            await vm.SetCalendarTaskScheduleAsync(new TaskListItemViewModel(undated, null, TaskListKind.Calendar), AtUtc(saturday, 9, 0), AtUtc(saturday, 9, 30));
            Assert.Null((await store.GetTaskAsync(undated.Id))!.PlannedOn);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Scheduling_provider_linked_tasks_writes_to_their_app_only_when_a_dated_task_moves_to_another_day()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"openza-cal-provider-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteTaskStore(dbPath);
            await store.InitializeAsync();

            var todoistTask = new TaskItem
            {
                Id = "todoist-linked-1",
                Title = "Todoist linked task",
                IntegrationId = IntegrationIds.Local,
                SourceIntegrationId = IntegrationIds.Todoist,
                SourceProviderTaskId = "td-123",
                SourceExternalId = "td-123",
                PlannedOn = new DateOnly(2026, 6, 17),
                SourcePlannedOn = new DateOnly(2026, 6, 17),
                CreatedAt = AtUtc(TestWednesday, 8),
            };
            var msTodoTask = new TaskItem
            {
                Id = "mstodo-linked-1",
                Title = "Microsoft To Do linked task",
                IntegrationId = IntegrationIds.Local,
                SourceIntegrationId = IntegrationIds.MicrosoftToDo,
                SourceProviderTaskId = "list1|ms-456",
                SourceExternalId = "ms-456",
                DeadlineOn = new DateOnly(2026, 6, 19),
                SourceDeadlineOn = new DateOnly(2026, 6, 19),
                CreatedAt = AtUtc(TestWednesday, 8),
            };
            await store.UpsertTaskAsync(todoistTask);
            await store.UpsertTaskAsync(msTodoTask);

            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), reminderTimeZone: TimeZoneInfo.Utc);
            await vm.InitializeAsync();

            var todoistItem = new TaskListItemViewModel(todoistTask, null, TaskListKind.Calendar);
            var msTodoItem = new TaskListItemViewModel(msTodoTask, null, TaskListKind.Calendar);

            // Schedule (30 min), Move, Resize, and Unschedule for both providers
            foreach (var initialItem in new[] { todoistItem, msTodoItem })
            {
                var item = initialItem;
                await vm.SetCalendarTaskScheduleAsync(item, AtUtc(TestWednesday, 9, 0), AtUtc(TestWednesday, 9, 30));
                item = await ReadScheduledTaskAsync(item);
                await vm.SetCalendarTaskScheduleAsync(item, AtUtc(TestWednesday.AddDays(1), 11, 0), AtUtc(TestWednesday.AddDays(1), 11, 30));
                item = await ReadScheduledTaskAsync(item);
                await vm.SetCalendarTaskScheduleAsync(item, AtUtc(TestWednesday.AddDays(1), 11, 0), AtUtc(TestWednesday.AddDays(1), 12, 15));
                item = await ReadScheduledTaskAsync(item);
                await vm.SetCalendarTaskScheduleAsync(item, null, null);
            }

            async Task<TaskListItemViewModel> ReadScheduledTaskAsync(TaskListItemViewModel item) =>
                new((await store.GetTaskAsync(item.Task.Id))!, null, TaskListKind.Calendar);

            // The Todoist task was dated Wednesday and was given time on Thursday, so its date moved: that is
            // an ordinary date edit and goes to Todoist. The undated To Do task stays undated: nothing goes there.
            var todoistDate = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
            Assert.Equal(todoistTask.Id, todoistDate.TaskId);
            Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.MicrosoftToDo));
            foreach (var provider in new[] { IntegrationIds.Todoist, IntegrationIds.MicrosoftToDo })
            {
                Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(provider));
                Assert.Empty(await store.GetPendingCompletionsAsync(provider));
            }

            var savedTodoist = await store.GetTaskAsync(todoistTask.Id);
            Assert.Null(savedTodoist!.ScheduledStart);
            Assert.Null(savedTodoist.ScheduledEnd);
            Assert.Null(savedTodoist.DurationMinutes);
            Assert.Equal(TestWednesday.AddDays(1), savedTodoist.PlannedOn);

            var savedMsTodo = await store.GetTaskAsync(msTodoTask.Id);
            Assert.Null(savedMsTodo!.ScheduledStart);
            Assert.Null(savedMsTodo.ScheduledEnd);
            Assert.Null(savedMsTodo.DurationMinutes);
            Assert.Equal(new DateOnly(2026, 6, 19), savedMsTodo.DeadlineOn);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    private sealed class InMemoryCredentialStore : ICredentialStore
    {
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SaveAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
