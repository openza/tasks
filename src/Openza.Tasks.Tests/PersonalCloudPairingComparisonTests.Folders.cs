using System.Text.Json;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Design step 9: "Combine both" matches Spaces and projects by name, so they are not made twice.</summary>
public sealed partial class PersonalCloudPairingComparisonTests
{
    private static JsonElement Snapshot(object[] spaces, object[] projects) =>
        JsonDocument.Parse(PersonalCloudK0Codec.Serialize(new { spaces, projects })).RootElement.Clone();

    private static object CloudProject(string id, string name, string spaceId = "space_test", string? parentId = null, string? deletedAt = null) =>
        With(PersonalCloudWorkspaceTests.Project(deletedAt: deletedAt), ("id", id), ("name", name), ("spaceId", spaceId), ("parentId", parentId));

    [Fact]
    public void Spaces_and_projects_match_once_by_exact_name_under_the_same_matched_parent()
    {
        var cloud = Snapshot(
            [PersonalCloudWorkspaceTests.Space(), PersonalCloudWorkspaceTests.Space("space_twin_a", name: "Twin"),
             PersonalCloudWorkspaceTests.Space("space_twin_b", name: "Twin"), PersonalCloudWorkspaceTests.Space("space_default", name: "Personal")],
            [PersonalCloudWorkspaceTests.Project(), CloudProject("project_child", "Child", parentId: "project_test"),
             CloudProject("project_grandchild", "Leaf", parentId: "project_child"), CloudProject("project_gone", "Gone", deletedAt: "2026-10-13T00:00:00.000Z"),
             CloudProject("project_elsewhere", "Elsewhere", spaceId: "space_twin_a"), CloudProject("project_case", "case")]);
        PersonalCloudPairingFolder[] spaces =
        [
            new("space_here", "Example"), new("space_two", "Twin"), new("space_default", "Personal"), new("space_new", "New"),
        ];
        PersonalCloudPairingFolder[] projects =
        [
            new("project_here", "Project", "space_here"),
            new("project_child_here", "Child", "space_here", "project_here"),
            new("project_leaf_here", "Leaf", "space_here", "project_child_here"),
            new("project_gone_here", "Gone", "space_here"),
            new("project_elsewhere_here", "Elsewhere", "space_two"),
            new("project_case_here", "Case", "space_here"),
            new("project_wrong_parent", "Child", "space_here"),
        ];

        var match = PersonalCloudPairingComparer.MatchFolders(spaces, projects, [cloud]);

        // "Twin" fits two cloud Spaces, so it is not matched; the default Space keeps its ID; names are exact.
        Assert.Equal(new Dictionary<string, string> { ["space_here"] = "space_test" }, match.Spaces);
        Assert.Equal(new Dictionary<string, string>
        {
            ["project_here"] = "project_test", ["project_child_here"] = "project_child", ["project_leaf_here"] = "project_grandchild",
        }, match.Projects);
    }

    [Fact]
    public void Two_projects_here_with_the_same_name_and_place_are_not_matched()
    {
        var cloud = Snapshot([PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()]);
        var match = PersonalCloudPairingComparer.MatchFolders([new("space_test", "Example")],
            [new("project_a", "Project", "space_test"), new("project_b", "Project", "space_test")], [cloud]);
        Assert.Empty(match.Spaces);
        Assert.Empty(match.Projects);
    }

    [Fact]
    public async Task Combine_both_puts_tasks_in_the_clouds_Space_and_project_of_the_same_name_and_uploads_only_new_ones()
    {
        var store = await StoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_here", Name = "Example" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_new", Name = "New here" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_here", Name = "Project", SpaceId = "space_here" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_child_here", Name = "Child", SpaceId = "space_here", ParentId = "project_here" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_new", Name = "Only here", SpaceId = "space_here" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_test", Title = "Example here" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_in_child", Title = "In child", SpaceId = "space_here", ProjectId = "project_child_here" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_in_new", Title = "In new project", SpaceId = "space_here", ProjectId = "project_new" });
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => BootstrapAsync(store, paged: true, 9,
            [PersonalCloudWorkspaceTests.TaskRecord()], projects: [CloudProject("project_child", "Child", parentId: "project_test")]));
        Assert.Equal("pairing_choice_required", refused.Code);
        var counts = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts!;

        var result = await store.ApplyPersonalCloudPairingChoiceAsync(Instance, Device, PersonalCloudPairingChoice.Combine, counts);

        Assert.False(result.CountsChanged);
        var inChild = (await store.GetTaskAsync("task_in_child"))!;
        Assert.Equal(("space_test", "project_child"), (inChild.SpaceId, inChild.ProjectId));
        var inNew = (await store.GetTaskAsync("task_in_new"))!;
        Assert.Equal(("space_test", "project_new"), (inNew.SpaceId, inNew.ProjectId));
        Assert.Null((await store.GetProjectAsync("project_new"))!.ParentId);
        Assert.Equal("space_test", (await store.GetProjectAsync("project_new"))!.SpaceId);
        Assert.Null(await store.GetProjectAsync("project_here"));
        Assert.Null(await store.GetProjectAsync("project_child_here"));
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM spaces WHERE id='space_here'"));
        Assert.Equal("Child", (await store.GetProjectAsync("project_child"))!.Name);
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM pragma_foreign_key_check"));

        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        var queued = (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Select(entry => entry.EntityId).ToHashSet();
        Assert.Contains("space_new", queued);
        Assert.Contains("project_new", queued);
        Assert.Contains("task_in_child", queued);
        foreach (var known in new[] { "space_here", "space_test", "project_here", "project_child_here", "project_test", "project_child" })
            Assert.DoesNotContain(known, queued);
    }

    [Fact]
    public async Task Every_column_with_a_Space_or_project_ID_is_moved()
    {
        var path = Path.Combine(_directory, "folders-schema.db");
        Directory.CreateDirectory(_directory);
        await new SqliteTaskStore(path).InitializeAsync();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        var found = new List<(string, string)>();
        var tables = connection.CreateCommand();
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        var names = new List<string>();
        using (var reader = tables.ExecuteReader()) while (reader.Read()) names.Add(reader.GetString(0));
        foreach (var table in names)
        {
            var info = connection.CreateCommand();
            info.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                var column = reader.GetString(0);
                if (column is "space_id" or "project_id" or "suggested_space_id" or "move_to_project_id" ||
                    table == "projects" && column == "parent_id" || table is "spaces" or "projects" && column == "id")
                    found.Add((table, column));
            }
        }
        // Space and project IDs in Personal Cloud tables belong to folders the cloud already knows; those are never moved.
        var listed = SqliteTaskStore.SpaceIdColumns.Concat(SqliteTaskStore.ProjectIdColumns).ToHashSet();
        Assert.All(found, column => Assert.Contains(column, listed));
    }
}
