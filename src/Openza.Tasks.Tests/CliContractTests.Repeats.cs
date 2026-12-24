using System.Text.Json;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Repeat_can_be_set_shown_skipped_finished_and_cleared()
    {
        var store = await CreateStoreAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        await store.UpsertTaskAsync(new TaskItem { Id = "task_repeat", Title = "Synthetic repeat", PlannedOn = today });

        var set = await RunAsync("task", "update", "task_repeat", "--repeat", "every 2 days", "--repeat-times", "3", "--format", "json");
        AssertSuccess(set);
        using (var json = JsonDocument.Parse(set.Stdout))
        {
            var data = json.RootElement.GetProperty("data");
            Assert.Equal("openza-repeat/1;FREQ=DAILY;INTERVAL=2;COUNT=3", data.GetProperty("recurrenceRule").GetString());
            Assert.Equal("Every 2 days, 3 times left", data.GetProperty("repeat").GetString());
            Assert.Equal(today.AddDays(2).ToString("yyyy-MM-dd"), data.GetProperty("nextRepeatOn").GetString());
            Assert.Equal("local", data.GetProperty("recurrenceOwner").GetString());
            Assert.Contains("recurrenceRule", data.GetProperty("editableFields").EnumerateArray().Select(field => field.GetString()));
        }
        var shown = await RunAsync("task", "show", "task_repeat");
        AssertSuccess(shown);
        Assert.Contains("repeat  Every 2 days, 3 times left", shown.Stdout);

        var skipped = await RunAsync("task", "skip", "task_repeat", "--format", "json");
        AssertSuccess(skipped);
        Assert.Equal(today.AddDays(2), (await store.GetTaskAsync("task_repeat"))!.PlannedOn);

        AssertSuccess(await RunAsync("task", "complete", "task_repeat"));
        var next = await store.GetTaskAsync(TaskApplicationService.NextRoundId("task_repeat"));
        Assert.NotNull(next);
        Assert.Equal(today.AddDays(4), next!.PlannedOn);
        Assert.Equal(1, RepeatRule.Parse(next.RecurrenceRule!).Count);

        AssertSuccess(await RunAsync("task", "update", next.Id, "--clear-repeat"));
        Assert.Null((await store.GetTaskAsync(next.Id))!.RecurrenceRule);
    }

    [Fact]
    public async Task Repeat_options_are_checked()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_repeat", Title = "Synthetic repeat" });

        var vague = await RunAsync("task", "update", "task_repeat", "--repeat", "now and then");
        Assert.NotEqual(0, vague.ExitCode);
        Assert.Contains("every weekday", vague.Stderr);
        Assert.NotEqual(0, (await RunAsync("task", "update", "task_repeat", "--repeat", "every monday", "--repeat-after-completion")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("task", "update", "task_repeat", "--repeat-times", "2")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("task", "update", "task_repeat", "--repeat", "every day", "--clear-repeat")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("task", "update", "task_repeat", "--repeat", "every day", "--repeat-times", "2", "--repeat-until", "2030-01-01")).ExitCode);
        Assert.NotEqual(0, (await RunAsync("task", "skip", "task_repeat")).ExitCode);

        var after = await RunAsync("task", "update", "task_repeat", "--repeat", "every 3 days", "--repeat-after-completion", "--format", "json");
        AssertSuccess(after);
        Assert.Equal("openza-repeat/1;FREQ=DAILY;INTERVAL=3;MODE=AFTER", (await store.GetTaskAsync("task_repeat"))!.RecurrenceRule);
        // An undated task gets the first matching day.
        Assert.Equal(DateOnly.FromDateTime(DateTime.Now), (await store.GetTaskAsync("task_repeat"))!.PlannedOn);
    }
}
