using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Checklist_items_are_listed_in_order_and_can_be_moved()
    {
        var store = await CreateStoreAsync();
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new TaskItem { Id = "task_parent", Title = "Synthetic trip", CreatedAt = start });
        foreach (var (id, minute) in new[] { ("task_one", 1), ("task_two", 2), ("task_three", 3) })
            await store.UpsertTaskAsync(new TaskItem { Id = id, Title = id, ParentId = "task_parent", CreatedAt = start.AddMinutes(minute) });

        static string[] Ids(string stdout)
        {
            using var json = JsonDocument.Parse(stdout);
            return json.RootElement.GetProperty("data").EnumerateArray().Select(row => row.GetProperty("id").GetString()!).ToArray();
        }

        var listed = await RunAsync("task", "checklist", "task_parent", "--format", "json");
        AssertSuccess(listed);
        Assert.Equal(new[] { "task_one", "task_two", "task_three" }, Ids(listed.Stdout));

        var moved = await RunAsync("task", "move-item", "task_three", "--before", "task_one", "--format", "json");
        AssertSuccess(moved);
        Assert.Equal(new[] { "task_three", "task_one", "task_two" }, Ids(moved.Stdout));
        Assert.Equal(new[] { "task_three", "task_one", "task_two" }, Ids((await RunAsync("task", "checklist", "task_parent", "--format", "json")).Stdout));

        Assert.Equal(2, (await RunAsync("task", "move-item", "task_one", "--up", "--down")).ExitCode);
        Assert.Equal(2, (await RunAsync("task", "move-item", "task_parent", "--first")).ExitCode);
        Assert.Equal(3, (await RunAsync("task", "move-item", "task_missing", "--first")).ExitCode);
        Assert.Equal(3, (await RunAsync("task", "checklist", "task_missing")).ExitCode);
        Assert.Equal(4, (await RunAsync("task", "move-item", "task_two", "--first", "--revision", "999")).ExitCode);
    }
    [Fact]
    public async Task Items_added_under_a_task_have_no_status_unless_one_is_given()
    {
        await CreateStoreAsync();
        var parent = await RunAsync("task", "add", "Synthetic trip", "--format", "json");
        AssertSuccess(parent);
        using var parentJson = JsonDocument.Parse(parent.Stdout);
        var parentId = parentJson.RootElement.GetProperty("data").GetProperty("id").GetString()!;
        Assert.Equal("inbox", parentJson.RootElement.GetProperty("data").GetProperty("status").GetString());

        static string Status(string stdout)
        {
            using var json = JsonDocument.Parse(stdout);
            return json.RootElement.GetProperty("data").GetProperty("status").GetString()!;
        }

        var item = await RunAsync("task", "add", "Pack the tent", "--parent", parentId, "--format", "json");
        AssertSuccess(item);
        Assert.Equal("none", Status(item.Stdout));
        var waiting = await RunAsync("task", "add", "Borrow a stove", "--parent", parentId, "--status", "waiting", "--format", "json");
        AssertSuccess(waiting);
        Assert.Equal("waiting", Status(waiting.Stdout));
    }
}
