using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class ChecklistOrderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static TaskItem Item(string id, int minute, long? order = null, long revision = 1) =>
        new() { Id = id, Title = id, ParentId = "parent", CreatedAt = Start.AddMinutes(minute), ChecklistOrder = order, Revision = revision };

    private static string[] Ids(IEnumerable<TaskItem> items) => items.Select(item => item.Id).ToArray();

    private static TaskItem[] Apply(IEnumerable<TaskItem> items, IReadOnlyList<ChecklistOrderChange> changes) =>
        ChecklistOrdering.Sort(items.Select(item => changes.FirstOrDefault(change => change.TaskId == item.Id) is { } change
            ? item with { ChecklistOrder = change.Order }
            : item)).ToArray();

    [Fact]
    public void Numbered_items_come_first_then_unnumbered_by_created_time_then_id()
    {
        TaskItem[] items =
        [
            Item("b", 1), Item("a", 1), Item("late-numbered", 9, order: 5), Item("early", 0), Item("first-numbered", 8, order: 2),
            Item("same-order-later", 3, order: 5),
        ];
        Assert.Equal(new[] { "first-numbered", "same-order-later", "late-numbered", "early", "a", "b" }, Ids(ChecklistOrdering.Sort(items)));
    }

    [Theory]
    [InlineData("c", ChecklistMove.First, null, new[] { "c", "a", "b", "d" })]
    [InlineData("b", ChecklistMove.Last, null, new[] { "a", "c", "d", "b" })]
    [InlineData("c", ChecklistMove.Up, null, new[] { "a", "c", "b", "d" })]
    [InlineData("b", ChecklistMove.Down, null, new[] { "a", "c", "b", "d" })]
    [InlineData("d", ChecklistMove.Before, "b", new[] { "a", "d", "b", "c" })]
    [InlineData("a", ChecklistMove.After, "c", new[] { "b", "c", "a", "d" })]
    public void First_move_in_an_old_checklist_numbers_every_item_with_gaps(string id, ChecklistMove move, string? relativeTo, string[] expected)
    {
        TaskItem[] items = [Item("a", 0), Item("b", 1), Item("c", 2), Item("d", 3)];
        var changes = ChecklistOrdering.PlanMove(items, id, move, relativeTo);
        var moved = Apply(items, changes);
        Assert.Equal(expected, Ids(moved));
        Assert.All(moved, item => Assert.Equal(0, item.ChecklistOrder!.Value % ChecklistOrdering.Gap));
    }

    [Fact]
    public void Later_moves_change_only_the_moved_item_while_there_is_room()
    {
        TaskItem[] items = [Item("a", 0, 1024), Item("b", 1, 2048), Item("c", 2, 3072), Item("d", 3, 4096)];
        foreach (var (id, move, relativeTo, expected) in new (string, ChecklistMove, string?, string[])[]
        {
            ("d", ChecklistMove.First, null, ["d", "a", "b", "c"]),
            ("a", ChecklistMove.Last, null, ["b", "c", "d", "a"]),
            ("c", ChecklistMove.Up, null, ["a", "c", "b", "d"]),
            ("a", ChecklistMove.After, "b", ["b", "a", "c", "d"]),
        })
        {
            var changes = ChecklistOrdering.PlanMove(items, id, move, relativeTo);
            var change = Assert.Single(changes);
            Assert.Equal(id, change.TaskId);
            Assert.Equal(expected, Ids(Apply(items, changes)));
        }
    }

    [Fact]
    public void Crowded_neighbours_and_a_new_unnumbered_item_renumber_the_checklist()
    {
        TaskItem[] crowded = [Item("a", 0, 10), Item("b", 1, 11), Item("c", 2, 12)];
        var changes = ChecklistOrdering.PlanMove(crowded, "c", ChecklistMove.Before, "b");
        Assert.Equal(new[] { "a", "c", "b" }, Ids(Apply(crowded, changes)));
        Assert.Equal(3, changes.Count);

        TaskItem[] withNew = [Item("a", 0, 1024), Item("b", 1, 2048), Item("new", 5)];
        Assert.Equal(new[] { "a", "new", "b" }, Ids(Apply(withNew, ChecklistOrdering.PlanMove(withNew, "new", ChecklistMove.Up))));
    }

    [Fact]
    public void Moves_that_change_nothing_or_name_a_wrong_item_write_nothing()
    {
        TaskItem[] items = [Item("a", 0), Item("b", 1)];
        Assert.Empty(ChecklistOrdering.PlanMove(items, "a", ChecklistMove.Up));
        Assert.Empty(ChecklistOrdering.PlanMove(items, "b", ChecklistMove.Last));
        Assert.Empty(ChecklistOrdering.PlanMove(items, "a", ChecklistMove.Before, "b"));
        Assert.Throws<ArgumentException>(() => ChecklistOrdering.PlanMove(items, "x", ChecklistMove.First));
        Assert.Throws<ArgumentException>(() => ChecklistOrdering.PlanMove(items, "a", ChecklistMove.Before, "x"));
        Assert.Throws<ArgumentException>(() => ChecklistOrdering.PlanMove(items, "a", ChecklistMove.After, null));
    }

    [Fact]
    public async Task Moves_survive_a_restart_and_ordinary_edits_keep_the_order()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openza-checklist-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(root, "tasks.db");
            var store = new SqliteTaskStore(path);
            await store.InitializeAsync();
            await store.UpsertTaskAsync(new TaskItem { Id = "parent", Title = "Pack bag", CreatedAt = Start });
            foreach (var (id, minute) in new[] { ("passport", 1), ("charger", 2), ("adapter", 3) })
                await store.UpsertTaskAsync(new TaskItem { Id = id, Title = id, ParentId = "parent", CreatedAt = Start.AddMinutes(minute) });
            var service = new TaskApplicationService(store);
            Assert.Equal(new[] { "passport", "charger", "adapter" }, Ids(await service.ListChecklistItemsAsync("parent")));

            Assert.Equal(new[] { "adapter", "passport", "charger" }, Ids(await service.MoveChecklistItemAsync("adapter", ChecklistMove.First)));
            Assert.Equal(new[] { "adapter", "charger", "passport" }, Ids(await service.MoveChecklistItemAsync("passport", ChecklistMove.Last)));

            var charger = (await store.GetTaskAsync("charger"))!;
            await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = charger.Id, Title = OptionalValue<string?>.Set("Phone charger"), ExpectedRevision = charger.Revision });
            await store.UpsertTaskAsync((await store.GetTaskAsync("passport"))! with { ChecklistOrder = null, Notes = "Renewed" });

            var reopened = new TaskApplicationService(new SqliteTaskStore(path));
            await reopened.InitializeAsync();
            Assert.Equal(new[] { "adapter", "charger", "passport" }, Ids(await reopened.ListChecklistItemsAsync("parent")));
        }
        finally { TestDirectory.Delete(root); }
    }

    [Fact]
    public async Task A_stale_revision_or_a_neighbour_changed_meanwhile_changes_nothing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openza-checklist-{Guid.NewGuid():N}");
        try
        {
            var store = new SqliteTaskStore(Path.Combine(root, "tasks.db"));
            await store.InitializeAsync();
            await store.UpsertTaskAsync(new TaskItem { Id = "parent", Title = "Pack bag", CreatedAt = Start });
            foreach (var (id, minute) in new[] { ("a", 1), ("b", 2), ("c", 3) })
                await store.UpsertTaskAsync(new TaskItem { Id = id, Title = id, ParentId = "parent", CreatedAt = Start.AddMinutes(minute) });
            var service = new TaskApplicationService(store);
            var before = await service.ListChecklistItemsAsync("parent");

            var a = before[0];
            await Assert.ThrowsAsync<TaskConflictException>(() => service.MoveChecklistItemAsync("c", ChecklistMove.First, expectedRevision: 999));

            // A renumbering plan built before "a" changed must not be half applied.
            var plan = ChecklistOrdering.PlanMove(before, "c", ChecklistMove.First);
            await store.UpsertTaskAsync(a with { Title = "changed elsewhere" });
            Assert.False(await store.TrySetChecklistOrdersAsync(plan));
            var after = await service.ListChecklistItemsAsync("parent");
            Assert.All(after, item => Assert.Null(item.ChecklistOrder));
            Assert.Equal(new[] { "a", "b", "c" }, Ids(after));

            await Assert.ThrowsAsync<ArgumentException>(() => service.MoveChecklistItemAsync("parent", ChecklistMove.First));
        }
        finally { TestDirectory.Delete(root); }
    }

    [Fact]
    public async Task An_older_database_upgrades_with_the_same_visible_order()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openza-checklist-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(root, "tasks.db");
            var store = new SqliteTaskStore(path);
            await store.InitializeAsync();
            await store.UpsertTaskAsync(new TaskItem { Id = "parent", Title = "Pack bag", CreatedAt = Start });
            foreach (var (id, minute) in new[] { ("second", 2), ("first", 1), ("third", 3) })
                await store.UpsertTaskAsync(new TaskItem { Id = id, Title = id, ParentId = "parent", CreatedAt = Start.AddMinutes(minute) });
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE tasks DROP COLUMN checklist_order; PRAGMA user_version = 24;";
                await command.ExecuteNonQueryAsync();
            }

            var upgraded = new SqliteTaskStore(path);
            await upgraded.InitializeAsync();
            var service = new TaskApplicationService(upgraded);
            var items = await service.ListChecklistItemsAsync("parent");
            Assert.Equal(new[] { "first", "second", "third" }, Ids(items));
            Assert.All(items, item => Assert.Null(item.ChecklistOrder));
            Assert.Equal(new[] { "third", "first", "second" }, Ids(await service.MoveChecklistItemAsync("third", ChecklistMove.First)));
        }
        finally { TestDirectory.Delete(root); }
    }
}
