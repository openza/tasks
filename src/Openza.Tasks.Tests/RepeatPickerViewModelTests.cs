using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.ViewModels.Editing;

namespace Openza.Tasks.Tests;

public sealed class RepeatPickerViewModelTests
{
    private static readonly DateOnly Thursday = new(2026, 12, 24);

    [Fact]
    public void Loading_a_task_shows_its_repeat_without_saving()
    {
        var picker = new RepeatPickerViewModel();
        var chosen = new List<string?>();
        picker.RuleChosen += chosen.Add;

        picker.Load(Task(RepeatRule.MonthlyOnWeekday(3, DayOfWeek.Saturday).WithCount(4)));

        Assert.Empty(chosen);
        Assert.Equal(RepeatPickerViewModel.Monthly, picker.KindIndex);
        Assert.True(picker.MonthlyByWeekday);
        Assert.Equal(2, picker.WeekOfMonthIndex);
        Assert.Equal(5, picker.MonthWeekdayIndex);
        Assert.Equal(RepeatPickerViewModel.EndsAfterTimes, picker.EndsIndex);
        Assert.Equal("Every month on the third Saturday, 4 times left", picker.Summary);
        Assert.True(picker.CanSkipOrStop);
    }

    [Fact]
    public void Choosing_weekly_starts_on_the_tasks_weekday_and_saves()
    {
        var picker = new RepeatPickerViewModel();
        var chosen = new List<string?>();
        picker.RuleChosen += chosen.Add;
        picker.Load(Task(null));
        Assert.Equal(RepeatPickerViewModel.Never, picker.KindIndex);
        Assert.False(picker.CanSkipOrStop);

        picker.KindIndex = RepeatPickerViewModel.Weekly;
        Assert.True(picker.Thursday);
        Assert.Equal(RepeatRule.Weekly([DayOfWeek.Thursday]).ToString(), Assert.Single(chosen));

        picker.Monday = true;
        Assert.Equal(RepeatRule.Weekly([DayOfWeek.Monday, DayOfWeek.Thursday]).ToString(), chosen[^1]);
        picker.Interval = 2;
        Assert.Equal(RepeatRule.Weekly([DayOfWeek.Monday, DayOfWeek.Thursday], 2).ToString(), chosen[^1]);
        Assert.Equal("Every 2 weeks on Mon, Thu", picker.Summary);
    }

    [Fact]
    public void Unticking_every_weekday_saves_nothing_and_never_clears()
    {
        var picker = new RepeatPickerViewModel();
        picker.Load(Task(RepeatRule.Weekly([DayOfWeek.Thursday])));
        var chosen = new List<string?>();
        picker.RuleChosen += chosen.Add;

        picker.Thursday = false;
        Assert.Empty(chosen);
        Assert.Equal("Choose when it repeats.", picker.Summary);

        picker.KindIndex = RepeatPickerViewModel.Never;
        Assert.Equal([null], chosen);
    }

    [Fact]
    public void Monthly_yearly_after_finishing_and_end_date()
    {
        var picker = new RepeatPickerViewModel();
        picker.Load(Task(null));
        var chosen = new List<string?>();
        picker.RuleChosen += chosen.Add;

        picker.KindIndex = RepeatPickerViewModel.Monthly;
        Assert.Equal(RepeatRule.MonthlyOnDay(24).ToString(), chosen[^1]);
        picker.MonthDay = 31;
        Assert.Equal(RepeatRule.MonthlyOnDay(31).ToString(), chosen[^1]);

        picker.KindIndex = RepeatPickerViewModel.Yearly;
        Assert.Equal(RepeatRule.Yearly(12, 24).ToString(), chosen[^1]);

        picker.KindIndex = RepeatPickerViewModel.AfterFinishing;
        picker.AfterUnitIndex = 1;
        picker.Interval = 3;
        Assert.Equal(RepeatRule.AfterCompletion(RepeatFrequency.Weekly, 3).ToString(), chosen[^1]);

        picker.EndsIndex = RepeatPickerViewModel.EndsOnDate;
        picker.UntilDate = new DateTime(2027, 6, 30);
        Assert.Equal(RepeatRule.AfterCompletion(RepeatFrequency.Weekly, 3).WithUntil(new DateOnly(2027, 6, 30)).ToString(), chosen[^1]);
    }

    [Fact]
    public void Provider_repeats_are_shown_read_only()
    {
        var picker = new RepeatPickerViewModel();
        picker.Load(new TaskItem
        {
            Id = "task", Title = "Linked", IntegrationId = IntegrationIds.Todoist, ExternalId = "remote",
            RecurrenceRule = "every monday", PlannedOn = Thursday,
        });

        Assert.False(picker.IsEditable);
        Assert.Equal("every monday", picker.ProviderRepeat);
        Assert.False(picker.CanSkipOrStop);
    }

    private static TaskItem Task(RepeatRule? rule) => new()
    {
        Id = "task", Title = "Repeat me", PlannedOn = Thursday, RecurrenceRule = rule?.ToString(),
    };
}
