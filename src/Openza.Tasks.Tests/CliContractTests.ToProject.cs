using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task To_project_dry_run_writes_nothing_and_the_real_run_reports_ids_and_a_restore_point()
    {
        var store = await CreateStoreAsync();
        var created = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_trip", Title = "Synthetic trip", Notes = "Synthetic notes", DeadlineOn = new DateOnly(2026, 11, 5), Priority = 3, CreatedAt = created,
        });
        await store.UpsertTaskAsync(new TaskItem { Id = "item_open", ParentId = "task_trip", Title = "Open item", WorkflowStatus = TaskWorkflowStatus.Next, CreatedAt = created });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "item_done", ParentId = "task_trip", Title = "Done item", WorkflowStatus = TaskWorkflowStatus.Waiting,
            CompletionState = TaskCompletionState.Completed, CompletedAt = created, CreatedAt = created.AddMinutes(1),
        });
        var restorePoints = Path.Combine(_directory, "restore-points");
        var projects = (await store.GetProjectsAsync()).Count;

        var dryRun = await RunAsync("task", "to-project", "task_trip", "--dry-run");
        AssertSuccess(dryRun);
        Assert.Contains("Turn into project: Synthetic trip", dryRun.Stdout);
        Assert.Contains("item_open  Open item  inbox", dryRun.Stdout);
        Assert.Contains("item_done  Done item  finished, waiting", dryRun.Stdout);
        Assert.Contains("Not carried over: deadline", dryRun.Stdout);
        Assert.DoesNotContain("priority", dryRun.Stdout);
        Assert.Equal("task_trip", (await store.GetTaskAsync("item_open"))!.ParentId);
        Assert.Equal(projects, (await store.GetProjectsAsync()).Count);
        Assert.False(Directory.Exists(restorePoints) && Directory.EnumerateFiles(restorePoints, "*.db").Any());

        var stale = await RunAsync("task", "to-project", "task_trip", "--revision", "999", "--format", "json");
        Assert.Equal(4, stale.ExitCode);
        Assert.Contains("This task changed. Try again.", stale.Stderr);

        var run = await RunAsync("task", "to-project", "task_trip", "--format", "json");
        AssertSuccess(run);
        using var json = JsonDocument.Parse(run.Stdout);
        var data = json.RootElement.GetProperty("data");
        Assert.False(data.GetProperty("dryRun").GetBoolean());
        var projectId = data.GetProperty("projectId").GetString()!;
        Assert.Equal(["item_open", "item_done"], data.GetProperty("movedTaskIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Empty(data.GetProperty("keptTaskIds").EnumerateArray());
        Assert.True(data.GetProperty("originalDeleted").GetBoolean());
        Assert.Equal(["deadline"], data.GetProperty("notCarriedOver").EnumerateArray().Select(item => item.GetString()));
        var restorePoint = data.GetProperty("restorePoint").GetString()!;
        Assert.True(File.Exists(Path.Combine(restorePoints, restorePoint)));
        Assert.Equal("Synthetic notes", (await store.GetProjectAsync(projectId))!.Description);
        Assert.Equal(projectId, (await store.GetTaskAsync("item_open"))!.ProjectId);
        Assert.Null(await store.GetTaskAsync("task_trip"));
    }

    [Fact]
    public async Task To_project_uses_documented_exit_codes()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_plain", Title = "Synthetic plain" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_todoist", Title = "Synthetic Todoist", SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_parent", SourceProviderTaskId = "synthetic_parent_task",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "item_todoist", ParentId = "task_todoist", Title = "Synthetic subtask", SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_child", SourceProviderTaskId = "synthetic_child_task",
        });

        Assert.Equal(2, (await RunAsync("task", "to-project", "task_plain")).ExitCode);
        Assert.Equal(3, (await RunAsync("task", "to-project", "task_missing")).ExitCode);
        Assert.Equal(6, (await RunAsync("task", "to-project", "task_todoist", "--dry-run")).ExitCode);
        Assert.Equal(6, (await RunAsync("task", "to-project", "task_todoist")).ExitCode);
        Assert.Equal("task_todoist", (await store.GetTaskAsync("item_todoist"))!.ParentId);
    }
}
