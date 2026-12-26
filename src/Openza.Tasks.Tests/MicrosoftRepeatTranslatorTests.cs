using System.Text.Json;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class MicrosoftRepeatTranslatorTests
{
    [Theory]
    [InlineData("""{"type":"daily","interval":1}""", "Every day")]
    [InlineData("""{"type":"weekly","interval":1,"daysOfWeek":["saturday"],"firstDayOfWeek":"sunday"}""", "Every Saturday")]
    [InlineData("""{"type":"weekly","interval":1,"daysOfWeek":["monday","tuesday","wednesday","thursday","friday"]}""", "Every weekday")]
    [InlineData("""{"type":"weekly","interval":2,"daysOfWeek":["monday","friday"],"firstDayOfWeek":"sunday"}""", "Every 2 weeks on Mon, Fri")]
    [InlineData("""{"type":"absoluteMonthly","interval":3,"dayOfMonth":15}""", "Every 3 months on the 15th")]
    [InlineData("""{"type":"relativeMonthly","interval":1,"daysOfWeek":["saturday"],"index":"third"}""", "Every month on the third Saturday")]
    [InlineData("""{"type":"absoluteYearly","interval":1,"dayOfMonth":15,"month":3}""", "Every year on 15 March")]
    public void Reads_the_patterns_Openza_can_run(string pattern, string expected)
    {
        Assert.True(MicrosoftRepeatTranslator.TryTranslate(Parse("""{"pattern":""" + pattern + ""","range":{"type":"noEnd","endDate":"0001-01-01"}}"""), out var rule));
        Assert.Equal(expected, rule.Describe(), ignoreCase: true);
    }

    [Theory]
    // Sunday and Monday every other week: a Sunday-first week pairs them differently from Openza's.
    [InlineData("""{"pattern":{"type":"weekly","interval":2,"daysOfWeek":["sunday","monday"],"firstDayOfWeek":"sunday"}}""")]
    [InlineData("""{"pattern":{"type":"relativeMonthly","interval":1,"daysOfWeek":["monday","tuesday"],"index":"first"}}""")]
    [InlineData("""{"pattern":{"type":"relativeYearly","interval":1,"daysOfWeek":["monday"],"month":3}}""")]
    [InlineData("""{"pattern":{"type":"daily","interval":0}}""")]
    [InlineData("""{"pattern":{"type":"daily","interval":1},"range":{"type":"numbered","numberOfOccurrences":3}}""")]
    public void Leaves_anything_else_alone(string recurrence) =>
        Assert.False(MicrosoftRepeatTranslator.TryTranslate(Parse(recurrence), out _));

    [Fact]
    public void Keeps_an_end_date()
    {
        Assert.True(MicrosoftRepeatTranslator.TryTranslate(
            Parse("""{"pattern":{"type":"daily","interval":1},"range":{"type":"endDate","endDate":"2027-06-30"}}"""), out var rule));
        Assert.Equal(new DateOnly(2027, 6, 30), rule.Until);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("openza-repeat/1;FREQ=DAILY", "Every day")]
    [InlineData("absoluteYearly", "Repeats in Microsoft To Do")]
    [InlineData("every monday", "every monday")]
    public void A_connected_repeat_reads_in_words(string? stored, string? shown) =>
        Assert.Equal(shown, RepeatRule.DescribeSource(stored));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
