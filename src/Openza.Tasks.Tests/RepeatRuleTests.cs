using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class RepeatRuleTests
{
    private static DateOnly D(int year, int month, int day) => new(year, month, day);

    [Fact]
    public void Every_weekday_skips_the_weekend()
    {
        var rule = RepeatRule.EveryWeekday();
        // Friday 25 Dec 2026, finished on time: next is Monday.
        Assert.Equal(D(2026, 12, 28), rule.NextDate(D(2026, 12, 25), D(2026, 12, 25)));
        // Monday to Tuesday.
        Assert.Equal(D(2026, 12, 29), rule.NextDate(D(2026, 12, 28), D(2026, 12, 28)));
        Assert.Equal("Every weekday", rule.Describe());
    }

    [Fact]
    public void Monthly_on_the_31st_uses_the_last_day_of_short_months_and_returns_to_the_31st()
    {
        var rule = RepeatRule.MonthlyOnDay(31);
        var dates = new List<DateOnly>();
        DateOnly? current = D(2027, 1, 31);
        for (var i = 0; i < 4; i++)
        {
            current = rule.NextDate(current, current!.Value);
            dates.Add(current!.Value);
        }
        Assert.Equal([D(2027, 2, 28), D(2027, 3, 31), D(2027, 4, 30), D(2027, 5, 31)], dates);
        Assert.Equal(D(2028, 2, 29), rule.NextDate(D(2028, 1, 31), D(2028, 1, 31)));
        Assert.Equal("Every month on the 31st", rule.Describe());
    }

    [Fact]
    public void Finishing_late_on_a_schedule_gives_one_next_round_after_today()
    {
        var rule = RepeatRule.Weekly([DayOfWeek.Monday]);
        // Due Monday 14 Dec, finished Thursday 24 Dec: next is Monday 28 Dec, not 21 Dec.
        Assert.Equal(D(2026, 12, 28), rule.NextDate(D(2026, 12, 14), D(2026, 12, 24)));
        // Finished a week late on the Monday itself: next week, not a fresh one today.
        Assert.Equal(D(2026, 12, 28), rule.NextDate(D(2026, 12, 14), D(2026, 12, 21)));

        var daily = RepeatRule.Daily();
        Assert.Equal(D(2026, 12, 25), daily.NextDate(D(2026, 12, 1), D(2026, 12, 24)));
    }

    [Fact]
    public void Finishing_early_keeps_the_schedule()
    {
        var rule = RepeatRule.Weekly([DayOfWeek.Monday]);
        // Due Monday 28 Dec, finished Saturday 26 Dec: next is 4 Jan.
        Assert.Equal(D(2027, 1, 4), rule.NextDate(D(2026, 12, 28), D(2026, 12, 26)));
    }

    [Fact]
    public void After_finishing_counts_from_the_day_it_was_finished()
    {
        var rule = RepeatRule.AfterCompletion(RepeatFrequency.Daily, 3);
        Assert.Equal(D(2026, 12, 27), rule.NextDate(D(2026, 12, 10), D(2026, 12, 24)));
        Assert.Equal(D(2026, 12, 27), rule.NextDate(null, D(2026, 12, 24)));
        Assert.Equal("3 days after finishing", rule.Describe());

        var monthly = RepeatRule.AfterCompletion(RepeatFrequency.Monthly);
        Assert.Equal(D(2027, 2, 28), monthly.NextDate(D(2027, 1, 1), D(2027, 1, 31)));
    }

    [Fact]
    public void A_moved_round_keeps_the_pattern()
    {
        var rule = RepeatRule.Weekly([DayOfWeek.Monday]);
        // Bins normally Monday 21 Dec, moved to Wednesday 23 Dec this week: next is Monday 28 Dec.
        Assert.Equal(D(2026, 12, 28), rule.NextDate(D(2026, 12, 23), D(2026, 12, 23)));

        var monthly = RepeatRule.MonthlyOnDay(20);
        // Moved from 20 Jan to 15 Jan: next is still 20 Feb.
        Assert.Equal(D(2027, 2, 20), monthly.NextDate(D(2027, 1, 15), D(2027, 1, 15)));

        // Wednesday round moved earlier to Monday 21 Dec: the next one is Wednesday 30 Dec,
        // not a second one on 23 Dec.
        var wednesday = RepeatRule.Weekly([DayOfWeek.Wednesday]);
        Assert.Equal(D(2026, 12, 30), wednesday.NextDate(D(2026, 12, 21), D(2026, 12, 21)));
    }

    [Fact]
    public void Third_saturday_and_last_friday_of_the_month()
    {
        var third = RepeatRule.MonthlyOnWeekday(3, DayOfWeek.Saturday);
        Assert.Equal(D(2027, 1, 16), third.NextDate(D(2026, 12, 19), D(2026, 12, 19)));
        Assert.Equal(D(2027, 2, 20), third.NextDate(D(2027, 1, 16), D(2027, 1, 16)));
        Assert.Equal("Every month on the third Saturday", third.Describe());

        var last = RepeatRule.MonthlyOnWeekday(RepeatRule.LastWeekOfMonth, DayOfWeek.Friday);
        Assert.Equal(D(2027, 1, 29), last.NextDate(D(2026, 12, 25), D(2026, 12, 25)));
        Assert.Equal(D(2027, 4, 30), last.NextDate(D(2027, 3, 26), D(2027, 3, 26)));
    }

    [Fact]
    public void Every_two_weeks_on_two_days()
    {
        var rule = RepeatRule.Weekly([DayOfWeek.Wednesday, DayOfWeek.Monday], 2);
        Assert.Equal(D(2026, 12, 23), rule.NextDate(D(2026, 12, 21), D(2026, 12, 21)));
        Assert.Equal(D(2027, 1, 4), rule.NextDate(D(2026, 12, 23), D(2026, 12, 23)));
        Assert.Equal("Every 2 weeks on Mon, Wed", rule.Describe());
    }

    [Fact]
    public void Yearly_on_29_february_uses_28_february_in_other_years()
    {
        var rule = RepeatRule.Yearly(2, 29);
        Assert.Equal(D(2029, 2, 28), rule.NextDate(D(2028, 2, 29), D(2028, 2, 29)));
        Assert.Equal(D(2032, 2, 29), rule.NextDate(D(2031, 2, 28), D(2031, 2, 28)));
        Assert.Equal("Every year on 29 February", rule.Describe());
    }

    [Fact]
    public void First_matching_day_fills_in_a_missing_date()
    {
        // Thursday 24 Dec: "every Monday" picks Monday 28 Dec.
        Assert.Equal(D(2026, 12, 28), RepeatRule.Weekly([DayOfWeek.Monday]).FirstOnOrAfter(D(2026, 12, 24)));
        Assert.Equal(D(2026, 12, 24), RepeatRule.Weekly([DayOfWeek.Thursday]).FirstOnOrAfter(D(2026, 12, 24)));
        Assert.Equal(D(2026, 12, 31), RepeatRule.MonthlyOnDay(31).FirstOnOrAfter(D(2026, 12, 24)));
        Assert.Equal(D(2027, 1, 16), RepeatRule.MonthlyOnWeekday(3, DayOfWeek.Saturday).FirstOnOrAfter(D(2026, 12, 24)));
        Assert.Equal(D(2027, 3, 1), RepeatRule.Yearly(3, 1).FirstOnOrAfter(D(2026, 12, 24)));
        Assert.Equal(D(2026, 12, 24), RepeatRule.Daily(2).FirstOnOrAfter(D(2026, 12, 24)));
    }

    [Fact]
    public void End_date_and_count_stop_the_repeat()
    {
        var until = RepeatRule.Weekly([DayOfWeek.Monday]).WithUntil(D(2027, 1, 4));
        Assert.Equal(D(2027, 1, 4), until.NextDate(D(2026, 12, 28), D(2026, 12, 28)));
        Assert.Null(until.NextDate(D(2027, 1, 4), D(2027, 1, 4)));

        var counted = RepeatRule.Daily().WithCount(2);
        Assert.Equal(D(2026, 12, 25), counted.NextDate(D(2026, 12, 24), D(2026, 12, 24)));
        var next = counted.ForNextRound();
        Assert.Equal(1, next.Count);
        Assert.True(next.IsLastRound);
        Assert.Null(next.NextDate(D(2026, 12, 25), D(2026, 12, 25)));
        Assert.Equal("Every day, last time", next.Describe());
    }

    [Theory]
    [InlineData("openza-repeat/1;FREQ=DAILY")]
    [InlineData("openza-repeat/1;FREQ=DAILY;INTERVAL=3;MODE=AFTER")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=31;UNTIL=2027-06-30")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYDAY=SA;BYSETPOS=3;COUNT=5")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYDAY=FR;BYSETPOS=-1")]
    [InlineData("openza-repeat/1;FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29")]
    public void Valid_rules_round_trip(string text)
    {
        Assert.True(RepeatRule.TryParse(text, out var rule));
        Assert.Equal(text, rule.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("every monday")]
    [InlineData("RRULE:FREQ=DAILY")]
    [InlineData("openza-repeat/2;FREQ=DAILY")]
    [InlineData("openza-repeat/1;")]
    [InlineData("openza-repeat/1;FREQ=HOURLY")]
    [InlineData("openza-repeat/1;FREQ=DAILY;FREQ=DAILY")]
    [InlineData("openza-repeat/1;FREQ=DAILY;INTERVAL=0")]
    [InlineData("openza-repeat/1;FREQ=DAILY;INTERVAL=01")]
    [InlineData("openza-repeat/1;FREQ=DAILY;INTERVAL=1000")]
    [InlineData("openza-repeat/1;FREQ=DAILY;BYDAY=MO")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,MO")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY;BYDAY=XX")]
    [InlineData("openza-repeat/1;FREQ=WEEKLY;BYDAY=MO;MODE=AFTER")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=32")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYDAY=SA;BYSETPOS=5")]
    [InlineData("openza-repeat/1;FREQ=MONTHLY;BYDAY=SA,SU;BYSETPOS=1")]
    [InlineData("openza-repeat/1;FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30")]
    [InlineData("openza-repeat/1;FREQ=DAILY;COUNT=2;UNTIL=2027-01-01")]
    [InlineData("openza-repeat/1;FREQ=DAILY;UNTIL=2027-13-01")]
    [InlineData("openza-repeat/1;FREQ=DAILY;TZID=UTC")]
    public void Other_text_does_not_parse(string? text)
    {
        Assert.False(RepeatRule.TryParse(text, out _));
    }

    [Fact]
    public void Invalid_rules_cannot_be_built()
    {
        Assert.Throws<ArgumentException>(() => RepeatRule.Weekly([]));
        Assert.Throws<ArgumentException>(() => RepeatRule.MonthlyOnDay(0));
        Assert.Throws<ArgumentException>(() => RepeatRule.Daily(0));
        Assert.Throws<ArgumentException>(() => RepeatRule.Yearly(4, 31));
        Assert.Throws<ArgumentException>(() => RepeatRule.Daily().WithCount(0));
    }
}
