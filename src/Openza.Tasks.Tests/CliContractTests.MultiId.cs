using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Multi_id_delete_reports_in_input_order_without_deleting_a_subtask_twice()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "parent", Title = "Parent" });
        await store.UpsertTaskAsync(new TaskItem { Id = "child", Title = "Child", ParentId = "parent" });

        var result = await RunAsync("task", "delete", "child", "missing", "parent", "--yes", "--format", "json");

        Assert.Equal(3, result.ExitCode);
        using var json = JsonDocument.Parse(result.Stdout);
        var rows = json.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(new[] { "child", "missing", "parent" }, rows.Select(row => row.GetProperty("id").GetString()));
        Assert.Equal(new[] { 0, 3, 0 }, rows.Select(row => row.GetProperty("exitCode").GetInt32()));
        Assert.Equal("parent", rows[0].GetProperty("coveredBy").GetString());
        Assert.Equal(1, rows[2].GetProperty("subtaskCount").GetInt32());
        Assert.Null(await store.GetTaskAsync("child"));
        Assert.Null(await store.GetTaskAsync("parent"));
    }
}
