using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Task_and_search_json_include_source_capabilities_and_full_objects()
    {
        var store = await CreateStoreAsync();
        var localTask = new TaskItem
        {
            Id = "task_json_local",
            Title = "Synthetic local recurring task",
            RecurrenceRule = "daily",
        };
        var providerTask = new TaskItem
        {
            Id = "task_json_provider",
            Title = "Synthetic Todoist recurring task",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_external_task",
            SourceMetadataJson = "{\"source\":{\"recurrenceRule\":\"daily\"}}",
            CreatedAt = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero),
        };
        var localOverrideTask = new TaskItem
        {
            Id = "task_json_local_override",
            Title = "Synthetic local recurrence override",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_override_external_task",
            SourceMetadataJson = "{\"source\":{\"recurrenceRule\":\"daily\"}}",
            RecurrenceRule = "weekly",
        };
        var providerSubtask = new TaskItem
        {
            Id = "task_json_provider_subtask",
            Title = "Synthetic Todoist subtask",
            ParentId = localTask.Id,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_subtask_external_task",
        };
        await store.UpsertTaskAsync(localTask);
        await store.UpsertTaskAsync(providerTask);
        await store.UpsertTaskAsync(localOverrideTask);
        await store.UpsertTaskAsync(providerSubtask);
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_json_search",
            Name = "Synthetic searchable project",
            SpaceId = SpaceIds.Default,
        });

        var localShown = await RunAsync("task", "show", localTask.Id, "--format", "json");
        AssertSuccess(localShown);
        using (var json = JsonDocument.Parse(localShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal("local", task.GetProperty("source").GetString());
            Assert.Contains("title", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["title", "spaceId", "projectId", "parentId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.Equal("local", task.GetProperty("recurrenceOwner").GetString());
        }

        var shown = await RunAsync("task", "show", providerTask.Id, "--format", "json");
        AssertSuccess(shown);
        using (var json = JsonDocument.Parse(shown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("source").GetString());
            Assert.Contains("notes", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("spaceId", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.DoesNotContain("title", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["spaceId", "projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.True(task.GetProperty("createdAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
            Assert.True(task.GetProperty("isRecurring").GetBoolean());
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("recurrenceOwner").GetString());
        }

        var subtaskShown = await RunAsync("task", "show", providerSubtask.Id, "--format", "json");
        AssertSuccess(subtaskShown);
        using (var json = JsonDocument.Parse(subtaskShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.Equal(IntegrationIds.Todoist, task.GetProperty("source").GetString());
            Assert.DoesNotContain("spaceId", task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(
                ["projectId", "notes", "status", "priority", "plannedOn", "deadlineOn", "reminderAt", "scheduledStart", "durationMinutes", "labels", "completed"],
                task.GetProperty("editableFields").EnumerateArray().Select(x => x.GetString()!).ToArray());
        }

        var overrideShown = await RunAsync("task", "show", localOverrideTask.Id, "--format", "json");
        AssertSuccess(overrideShown);
        using (var json = JsonDocument.Parse(overrideShown.Stdout))
        {
            var task = json.RootElement.GetProperty("data");
            Assert.True(task.GetProperty("isRecurring").GetBoolean());
            Assert.Equal("weekly", task.GetProperty("recurrenceRule").GetString());
            Assert.Equal("local", task.GetProperty("recurrenceOwner").GetString());
        }

        var taskSearch = await RunAsync("search", "Synthetic Todoist recurring", "--format", "json");
        AssertSuccess(taskSearch);
        using (var json = JsonDocument.Parse(taskSearch.Stdout))
        {
            var hit = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray());
            Assert.Equal("task", hit.GetProperty("kind").GetString());
            Assert.True(hit.TryGetProperty("snippet", out _));
            Assert.Equal(providerTask.Id, hit.GetProperty("task").GetProperty("id").GetString());
            Assert.Equal(IntegrationIds.Todoist, hit.GetProperty("task").GetProperty("source").GetString());
        }

        var projectSearch = await RunAsync("search", "Synthetic searchable project", "--format", "json");
        AssertSuccess(projectSearch);
        using var projectJson = JsonDocument.Parse(projectSearch.Stdout);
        var projectHit = Assert.Single(projectJson.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal("project", projectHit.GetProperty("kind").GetString());
        Assert.Equal("Synthetic searchable project", projectHit.GetProperty("project").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Task_delete_dry_run_is_read_only_and_delete_reports_title_and_subtask_count()
    {
        var store = await CreateStoreAsync();
        var parent = new TaskItem { Id = "task_delete_preview", Title = "Synthetic parent task" };
        var child = new TaskItem { Id = "task_delete_preview_child", Title = "Synthetic child task", ParentId = parent.Id };
        var grandchild = new TaskItem { Id = "task_delete_preview_grandchild", Title = "Synthetic grandchild task", ParentId = child.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await store.UpsertTaskAsync(grandchild);

        var preview = await RunAsync("task", "delete", parent.Id, "--dry-run", "--format", "json");
        AssertSuccess(preview);
        using (var json = JsonDocument.Parse(preview.Stdout))
        {
            var data = json.RootElement.GetProperty("data");
            Assert.Equal(parent.Title, data.GetProperty("title").GetString());
            Assert.Equal(2, data.GetProperty("subtaskCount").GetInt32());
        }
        Assert.NotNull(await store.GetTaskAsync(parent.Id));
        Assert.NotNull(await store.GetTaskAsync(child.Id));
        Assert.NotNull(await store.GetTaskAsync(grandchild.Id));

        var staleRevision = await RunAsync("task", "delete", parent.Id, "--dry-run", "--revision", "999");
        Assert.NotEqual(0, staleRevision.ExitCode);
        Assert.NotNull(await store.GetTaskAsync(parent.Id));

        var deleted = await RunAsync("task", "delete", parent.Id, "--yes", "--format", "json");
        AssertSuccess(deleted);
        using var result = JsonDocument.Parse(deleted.Stdout);
        var deletedData = result.RootElement.GetProperty("data");
        Assert.Equal(parent.Title, deletedData.GetProperty("title").GetString());
        Assert.Equal(2, deletedData.GetProperty("deletedSubtaskCount").GetInt32());
        Assert.Null(await store.GetTaskAsync(parent.Id));
        Assert.Null(await store.GetTaskAsync(child.Id));
        Assert.Null(await store.GetTaskAsync(grandchild.Id));

        var providerParent = new TaskItem { Id = "task_delete_provider_parent", Title = "Synthetic local parent" };
        var localGrandchild = new TaskItem
        {
            Id = "task_delete_provider_grandchild",
            Title = "Synthetic local grandchild",
        };
        await store.UpsertTaskAsync(providerParent);
        var providerSource = new ProviderSourceItem
        {
            Id = "source_delete_preview",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "synthetic_delete_provider_task",
            ProviderTaskId = "synthetic_delete_provider_task",
            Title = "Synthetic provider-linked task",
        };
        await store.UpsertProviderSourceItemAsync(providerSource);
        var providerTask = await store.AdoptProviderSourceItemAsync(providerSource.Id, SpaceIds.Default);
        Assert.NotNull(providerTask);
        await store.UpsertTaskAsync(providerTask with { ParentId = providerParent.Id });
        await store.UpsertTaskAsync(localGrandchild with { ParentId = providerTask.Id });
        var providerPreview = await RunAsync("task", "delete", providerParent.Id, "--dry-run");
        Assert.Equal(6, providerPreview.ExitCode);
        var providerDelete = await RunAsync("task", "delete", providerParent.Id, "--yes");
        Assert.Equal(6, providerDelete.ExitCode);
        Assert.NotNull(await store.GetTaskAsync(providerParent.Id));
        Assert.NotNull(await store.GetTaskAsync(providerTask.Id));
        Assert.NotNull(await store.GetTaskAsync(localGrandchild.Id));
    }

    [Fact]
    public async Task Space_project_and_label_text_records_have_field_labels()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_text_test", Name = "Synthetic project", SpaceId = SpaceIds.Default });
        await store.UpsertLabelAsync(new LabelItem { Id = "label_text_test", Name = "Synthetic label" });

        foreach (var command in new[] { "space", "project", "label" })
        {
            var result = await RunAsync(command, "list");
            AssertSuccess(result);
            AssertSeparateTextFields(result.Stdout, ["id", "name", "detail"]);
            AssertTsvSchema(await RunAsync(command, "list", "--format", "tsv"), "id", "name", "detail");
        }
        var jsonList = await RunAsync("label", "list", "--format", "json");
        AssertSuccess(jsonList);
        using (var json = JsonDocument.Parse(jsonList.Stdout))
        {
            var row = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray());
            Assert.True(row.TryGetProperty("id", out _));
            Assert.True(row.TryGetProperty("name", out _));
            Assert.True(row.TryGetProperty("detail", out _));
        }

        var createdSpace = await RunAsync("space", "create", "Synthetic space");
        AssertSuccess(createdSpace);
        AssertSeparateTextFields(createdSpace.Stdout, ["id", "name", "color", "icon", "sort order", "archived"]);
        var createdProject = await RunAsync("project", "create", "Synthetic created project", "--space", SpaceIds.Default);
        AssertSuccess(createdProject);
        AssertSeparateTextFields(createdProject.Stdout, ["id", "space", "name", "description", "color", "icon", "status", "archived", "favorite"]);
        var createdLabel = await RunAsync("label", "create", "Synthetic created label");
        AssertSuccess(createdLabel);
        AssertSeparateTextFields(createdLabel.Stdout, ["id", "name", "color", "description"]);
        var createdLabelId = createdLabel.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0][4..];
        var deletedLabel = await RunAsync("label", "delete", createdLabelId, "--yes");
        AssertSuccess(deletedLabel);
        AssertSeparateTextFields(deletedLabel.Stdout, ["deleted", "id"]);

        static void AssertSeparateTextFields(string output, IReadOnlyList<string> expectedFields)
        {
            var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(expectedFields, lines.Select(line => line.Split("  ", 2)[0]).ToArray());
            Assert.All(lines, line => Assert.Equal(2, line.Split("  ", 2).Length));
        }
    }

    [Fact]
    public async Task Root_help_documents_statuses_and_named_color_format()
    {
        var help = await RunAsync("--help");
        AssertSuccess(help);
        Assert.Contains("none (unassigned)", help.Stdout);
        Assert.Contains("#RRGGBB", help.Stdout);

        var showHelp = await RunAsync("task", "show", "--help");
        AssertSuccess(showHelp);
        Assert.Contains("editableFields", showHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("CLI-mutable task JSON fields", showHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Provider-linked titles and parent relationships are source-owned", showHelp.Stdout, StringComparison.Ordinal);

        var updateHelp = await RunAsync("task", "update", "--help");
        AssertSuccess(updateHelp);
        Assert.Contains("fields supported by task show editableFields", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Set task JSON status", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("provider-linked task titles are owned by the provider", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("provider-linked subtasks cannot move alone", updateHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("provider-linked parent relationships are source-owned", updateHelp.Stdout, StringComparison.Ordinal);
    }
}
