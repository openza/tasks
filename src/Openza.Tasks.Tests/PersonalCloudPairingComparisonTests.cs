using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>Design step 6: a computer that already has tasks compares them with the cloud's before its first upload.</summary>
public sealed partial class PersonalCloudPairingComparisonTests : IDisposable
{
    private const string Instance = "instance_workspace_test";
    private const string Device = "device_workspace_test";
    private static readonly DateTimeOffset Paired = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"openza-pairing-compare-{Guid.NewGuid():N}");

    [Fact]
    public void Tasks_match_by_id_then_by_source_and_never_by_title_alone()
    {
        TaskItem[] local =
        [
            Local("task_same", "Same ID"),
            Local("task_local_source", "From Todoist", source: "ext_1"),
            Local("task_local_done", "Done in Todoist", source: "ext_2"),
            Local("task_cloud_deleted", "Deleted in the cloud"),
            Local("task_call", "Call the bank", project: "project_home", planned: new DateOnly(2026, 12, 3)),
            Local("task_only", "Only here"),
        ];
        var counts = Compare(local, Snapshot(
            Cloud("task_same", "Same ID"),
            Cloud("task_cloud_source", "From Todoist", source: "ext_1"),
            Cloud("task_cloud_done", "Done in Todoist", source: "ext_2", deletedAt: "2026-11-20T00:00:00.000Z"),
            Cloud("task_cloud_call", "call the bank ", project: "project_home", planned: "2026-12-03"),
            Cloud("task_cloud_only", "Only in the cloud")),
            Tombstone("task_cloud_deleted"));

        Assert.Equal(6, counts.LocalTasks);
        Assert.Equal(4, counts.CloudTasks);
        Assert.Equal(2, counts.SameId);
        Assert.Equal(2, counts.SameSource);
        Assert.Equal(2, counts.OnlyHere);
        Assert.Equal(2, counts.OnlyInCloud);
        Assert.Equal(1, counts.SameTitle);
        Assert.Equal(4, counts.Matched);
        Assert.True(counts.NeedsChoice);
    }

    [Fact]
    public void A_cloud_task_matches_only_one_task_here()
    {
        var counts = Compare([Local("task_a", "A", source: "ext_1"), Local("task_b", "B", source: "ext_1")],
            Snapshot(Cloud("task_cloud", "A", source: "ext_1")));

        Assert.Equal(1, counts.SameSource);
        Assert.Equal(1, counts.OnlyHere);
    }

    [Fact]
    public void Nothing_to_decide_when_either_side_is_empty_or_every_task_here_has_the_same_id()
    {
        Assert.False(Compare([], Snapshot(Cloud("task_cloud", "A"))).NeedsChoice);
        Assert.False(Compare([Local("task_a", "A")], Snapshot()).NeedsChoice);
        Assert.False(Compare([Local("task_a", "A")], Snapshot(Cloud("task_a", "A"), Cloud("task_b", "B"))).NeedsChoice);
        // A source match still changes a task's ID, so it is a choice.
        Assert.True(Compare([Local("task_a", "A", source: "ext_1")], Snapshot(Cloud("task_b", "A", source: "ext_1"))).NeedsChoice);
    }

    [Theory]
    // A clear gap: the last change here is 30 days or more before the cloud's.
    [InlineData(-31, 0, true)]
    // Only one day older, and a recent task is only here: no suggestion.
    [InlineData(-1, -1, false)]
    // Nothing recent exists only here.
    [InlineData(-1, -40, true)]
    public void The_cloud_copy_is_suggested_only_when_this_computer_is_clearly_old(int localDays, int onlyHereDays, bool suggested)
    {
        var counts = Compare(
            [Local("task_same", "Same", changed: Paired.AddDays(localDays)), Local("task_only", "Only here", changed: Paired.AddDays(Math.Min(localDays, onlyHereDays)))],
            Snapshot(Cloud("task_same", "Same", changed: Paired.AddHours(-1))));

        Assert.Equal(suggested, counts.SuggestCloudCopy);
    }

    [Fact]
    public void Nothing_is_suggested_after_an_edit_here_since_pairing_or_with_an_unknown_date()
    {
        var edited = Compare([Local("task_same", "Same", changed: Paired.AddDays(-60)), Local("task_only", "Only", changed: Paired.AddMinutes(5))],
            Snapshot(Cloud("task_same", "Same", changed: Paired.AddHours(-1))));
        Assert.True(edited.EditedAfterPairing);
        Assert.False(edited.SuggestCloudCopy);

        var unknown = Compare([Local("task_only", "Only", changed: Paired.AddDays(-60))],
            Snapshot(new { id = "task_cloud", title = "Cloud", deletedAt = (string?)null }));
        Assert.Null(unknown.CloudLastChanged);
        Assert.False(unknown.SuggestCloudCopy);
    }

    [Fact]
    public async Task Pairing_a_computer_without_tasks_makes_no_comparison()
    {
        var store = await StoreAsync();
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);

        Assert.Null(await store.GetPersonalCloudPairingComparisonAsync(Instance, Device));
    }

    [Fact]
    public async Task An_older_cloud_without_paged_downloads_compares_once_survives_a_restart_and_applies_as_before()
    {
        const bool paged = false;
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_test", Title = "Example" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_local", Title = "Only here" });
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);

        // The waiting state is kept in the database, so a restart picks it up.
        var restarted = new SqliteTaskStore(store.DatabasePath);
        await restarted.InitializeAsync();
        var waiting = Assert.IsType<PersonalCloudPairingComparison>(await restarted.GetPersonalCloudPairingComparisonAsync(Instance, Device));
        Assert.Equal(PersonalCloudPairingComparisonState.Downloading, waiting.State);
        Assert.Null(waiting.Counts);

        await BootstrapAsync(restarted, paged, 9, [PersonalCloudWorkspaceTests.TaskRecord(), PersonalCloudWorkspaceTests.TaskRecord("task_cloud")]);

        var compared = Assert.IsType<PersonalCloudPairingComparison>(await restarted.GetPersonalCloudPairingComparisonAsync(Instance, Device));
        Assert.Equal(PersonalCloudPairingComparisonState.Complete, compared.State);
        var counts = Assert.IsType<PersonalCloudPairingCounts>(compared.Counts);
        Assert.Equal((2, 2, 1, 0, 1, 1), (counts.LocalTasks, counts.CloudTasks, counts.SameId, counts.SameSource, counts.OnlyHere, counts.OnlyInCloud));
        Assert.Equal(DateTimeOffset.Parse("2026-10-13T00:00:00Z"), counts.CloudLastChanged);
        Assert.True(counts.NeedsChoice);
        // Without a staged download there is nothing to hold, so it is applied as before: both places' tasks are here.
        Assert.NotNull(await restarted.GetTaskAsync("task_local"));
        Assert.NotNull(await restarted.GetTaskAsync("task_cloud"));

        // A later download does not compare again.
        await BootstrapAsync(restarted, paged, 10, [PersonalCloudWorkspaceTests.TaskRecord()]);
        Assert.Equal(counts, (await restarted.GetPersonalCloudPairingComparisonAsync(Instance, Device))!.Counts);
    }

    [Fact]
    public async Task A_comparison_the_first_sync_could_not_make_ends_with_unknown_counts()
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_local", Title = "Only here" });
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);

        await store.FinishPersonalCloudPairingComparisonAsync(Instance, Device);

        var comparison = (await store.GetPersonalCloudPairingComparisonAsync(Instance, Device))!;
        Assert.Equal(PersonalCloudPairingComparisonState.Complete, comparison.State);
        Assert.Null(comparison.Counts);
    }

    private static PersonalCloudPairingCounts Compare(IReadOnlyCollection<TaskItem> local, params object[] snapshots)
    {
        var documents = snapshots.Select(snapshot => JsonDocument.Parse(JsonSerializer.Serialize(snapshot))).ToList();
        try { return PersonalCloudPairingComparer.Compare(local, documents.Select(document => document.RootElement), Paired); }
        finally { documents.ForEach(document => document.Dispose()); }
    }

    private static TaskItem Local(string id, string title, string? source = null, string? project = null, DateOnly? planned = null,
        DateTimeOffset? changed = null) => new()
    {
        Id = id, Title = title, ProjectId = project, PlannedOn = planned,
        SourceIntegrationId = source is null ? null : IntegrationIds.Todoist, SourceExternalId = source,
        CreatedAt = (changed ?? Paired.AddDays(-2)).AddDays(-1), UpdatedAt = changed ?? Paired.AddDays(-2),
    };

    private static object Snapshot(params object[] tasks) => new { tasks, tombstones = Array.Empty<object>() };

    private static object Tombstone(string id) => new
    {
        tasks = Array.Empty<object>(),
        tombstones = new[] { new { entityKind = "task", entityId = id, deletedAt = "2026-11-01T00:00:00.000Z" } },
    };

    private static object Cloud(string id, string title, string? source = null, string? project = null, string? planned = null,
        string? deletedAt = null, DateTimeOffset? changed = null) => new
    {
        id, title, projectId = project, plannedOn = planned, deletedAt,
        createdAt = PersonalCloudK0Mapper.FormatTimestamp((changed ?? Paired.AddDays(-3)).AddDays(-1)),
        updatedAt = PersonalCloudK0Mapper.FormatTimestamp(changed ?? Paired.AddDays(-3)),
        source = source is null ? null : new
        {
            integrationKind = IntegrationIds.Todoist,
            externalIdHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{IntegrationIds.Todoist}:{source}"))).ToLowerInvariant(),
        },
    };

    private async Task<SqliteTaskStore> StoreAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return store;
    }

    private static async Task BootstrapAsync(SqliteTaskStore store, bool paged, long checkpoint, object[] tasks,
        object[]? spaces = null, object[]? projects = null)
    {
        string[] names = ["spaces", "projects", "tasks", "labels", "taskLabels", "tombstones", "sourceDescriptors", "externalCommands", "scopes", "catalog", "intents", "routes"];
        object[] Records(string name) => name switch
        {
            "spaces" => [PersonalCloudWorkspaceTests.Space(), .. spaces ?? []], "projects" => [PersonalCloudWorkspaceTests.Project(), .. projects ?? []],
            "tasks" => tasks, _ => [],
        };
        if (!paged)
        {
            await store.ReplacePersonalCloudWorkspaceFromBootstrapAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new
            { protocolVersion = 1, product = "tasks", checkpoint, snapshot = names.ToDictionary(name => name, Records) }));
            return;
        }
        var transfer = await store.BeginPersonalCloudWorkspaceBootstrapAsync(Instance, Device);
        var sections = names.Where(name => Records(name).Length > 0).ToArray();
        string? cursor = null;
        for (var index = 0; index < sections.Length; index++)
        {
            var next = index + 1 < sections.Length ? $"cursor_{checkpoint}_{index}" : null;
            cursor = await store.StagePersonalCloudWorkspaceBootstrapPageAsync(transfer, cursor, PersonalCloudK0Codec.Serialize(new Dictionary<string, object?>
            {
                ["protocolVersion"] = 1, ["product"] = "tasks", ["checkpoint"] = checkpoint, ["hasMore"] = next is not null, ["nextCursor"] = next,
                ["snapshot"] = names.ToDictionary(name => name, name => name == sections[index] ? Records(name) : []),
            }));
        }
        try { await store.CommitPersonalCloudWorkspaceBootstrapAsync(transfer, Instance, Device); }
        finally { await store.DiscardPersonalCloudWorkspaceBootstrapAsync(transfer); }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestDirectory.Delete(_directory);
    }
}
