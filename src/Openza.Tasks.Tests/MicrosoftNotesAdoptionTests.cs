using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed class MicrosoftNotesAdoptionTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "openza-todo-notes", Guid.NewGuid().ToString("N"));

    private static ProviderSourceItem Source(string? description, string integration = IntegrationIds.MicrosoftToDo) => new()
    {
        Id = "source_notes", ExternalId = "external_notes", ProviderTaskId = "list|external_notes",
        ProviderConnectionId = "mstodo_default", IntegrationId = integration,
        Title = "Synthetic task", Description = description,
    };

    private async Task<(SqliteTaskStore Store, TaskItem Task)> Adopt(ProviderSourceItem source)
    {
        var store = new SqliteTaskStore(Path.Combine(directory, Guid.NewGuid().ToString("N"), "tasks.db"));
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(source);
        return (store, (await store.AdoptProviderSourceItemAsync(source.Id))!);
    }

    [Fact]
    public async Task Notes_are_copied_once_and_survive_the_link()
    {
        var (store, task) = await Adopt(Source("\r\nFirst line\nSecond line\r\n"));
        Assert.Equal("First line\nSecond line", task.Notes);

        await store.UpsertProviderSourceItemAsync(Source("Changed in To Do"));
        task = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal("First line\nSecond line", task.Notes);
        Assert.Equal("Changed in To Do", task.SourceDescription);

        await store.DetachProviderSourceItemAsync("source_notes");
        Assert.Equal("First line\nSecond line", (await store.GetTaskAsync(task.Id))!.Notes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  \r\n ")]
    public async Task Empty_notes_stay_empty(string? description) => Assert.Null((await Adopt(Source(description))).Task.Notes);

    [Fact]
    public async Task Notes_over_the_personal_cloud_limit_stay_with_the_source()
    {
        Assert.Equal(4096, (await Adopt(Source(new string('a', 4096)))).Task.Notes!.Length);
        var (_, task) = await Adopt(Source(new string('é', 2049)));
        Assert.Null(task.Notes);
        Assert.Equal(2049, task.SourceDescription!.Length);
    }

    [Theory]
    [InlineData(IntegrationIds.MicrosoftToDo, true)]
    [InlineData(IntegrationIds.Todoist, false)]
    public async Task Only_a_task_that_lost_its_to_do_link_is_marked(string integration, bool marked)
    {
        var (store, task) = await Adopt(Source(new string('a', 5000), integration));
        Assert.False(task.LostMicrosoftToDoLink);

        await store.DetachProviderSourceItemAsync("source_notes");
        task = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(marked, task.LostMicrosoftToDoLink);
        Assert.Equal(5000, task.SourceDescription!.Length);

        await store.UpsertTaskAsync(task with { Title = "Renamed" });
        task = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(marked, task.LostMicrosoftToDoLink);
        Assert.Equal(5000, task.SourceDescription!.Length);
    }

    [Fact]
    public async Task Todoist_descriptions_are_not_copied() =>
        Assert.Null((await Adopt(Source("Synthetic", IntegrationIds.Todoist))).Task.Notes);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
