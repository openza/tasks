using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class RepeatRuleTextTests
{
    [Theory]
    [InlineData("every day", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("Daily", "openza-repeat/1;FREQ=DAILY")]
    [InlineData("every 3 days", "openza-repeat/1;FREQ=DAILY;INTERVAL=3")]
    [InlineData("every weekday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR")]
    [InlineData("weekdays", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR")]
    [InlineData("every monday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO")]
    [InlineData("every Mon, Thu", "openza-repeat/1;FREQ=WEEKLY;BYDAY=MO,TH")]
    [InlineData("every tuesday and friday", "openza-repeat/1;FREQ=WEEKLY;BYDAY=TU,FR")]
    [InlineData("every 2 weeks on mon, wed", "openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE")]
    [InlineData("every other week on sunday", "openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;BYDAY=SU")]
    [InlineData("weekly on sat", "openza-repeat/1;FREQ=WEEKLY;BYDAY=SA")]
    [InlineData("every month on the 31st", "openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=31")]
    [InlineData("monthly on the 1st", "openza-repeat/1;FREQ=MONTHLY;BYMONTHDAY=1")]
    [InlineData("every 3 months on day 15", "openza-repeat/1;FREQ=MONTHLY;INTERVAL=3;BYMONTHDAY=15")]
    [InlineData("every month on the third saturday", "openza-repeat/1;FREQ=MONTHLY;BYDAY=SA;BYSETPOS=3")]
    [InlineData("every month on the last friday", "openza-repeat/1;FREQ=MONTHLY;BYDAY=FR;BYSETPOS=-1")]
    [InlineData("every month on the 2nd tue", "openza-repeat/1;FREQ=MONTHLY;BYDAY=TU;BYSETPOS=2")]
    [InlineData("every year on 24 dec", "openza-repeat/1;FREQ=YEARLY;BYMONTH=12;BYMONTHDAY=24")]
    [InlineData("yearly on February 29", "openza-repeat/1;FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29")]
    [InlineData("openza-repeat/1;FREQ=DAILY;INTERVAL=4", "openza-repeat/1;FREQ=DAILY;INTERVAL=4")]
    public void Everyday_phrases_become_rules(string text, string expected)
    {
        Assert.True(RepeatRuleText.TryParse(text, false, out var rule, out var error), error);
        Assert.Equal(expected, rule.ToString());
    }

    [Theory]
    [InlineData("every day", "openza-repeat/1;FREQ=DAILY;MODE=AFTER")]
    [InlineData("every 2 weeks", "openza-repeat/1;FREQ=WEEKLY;INTERVAL=2;MODE=AFTER")]
    [InlineData("every 6 months", "openza-repeat/1;FREQ=MONTHLY;INTERVAL=6;MODE=AFTER")]
    public void After_finishing_counts_whole_units(string text, string expected)
    {
        Assert.True(RepeatRuleText.TryParse(text, true, out var rule, out var error), error);
        Assert.Equal(expected, rule.ToString());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("sometimes", false)]
    [InlineData("every", false)]
    [InlineData("every 0 days", false)]
    [InlineData("every 1000 days", false)]
    [InlineData("every week", false)]
    [InlineData("every 2 weekdays", false)]
    [InlineData("every month on the 32nd", false)]
    [InlineData("every month on the fifth monday", false)]
    [InlineData("every year on 31 apr", false)]
    [InlineData("every funday", false)]
    [InlineData("every monday", true)]
    [InlineData("every month on the 3rd", true)]
    public void Unclear_phrases_are_refused(string text, bool afterFinishing)
    {
        Assert.False(RepeatRuleText.TryParse(text, afterFinishing, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
