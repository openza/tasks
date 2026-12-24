using System.Reflection;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>
/// Text typed into the editor while an earlier save is still being written must survive
/// that save, letter for letter, and be saved itself.
/// </summary>
[Collection(nameof(EditorTestCollection))]
public sealed class DesktopTypingDuringSaveTests(EditorTestSession fixture)
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Old notes")]
    public async Task Notes_typed_while_the_title_is_saving_are_kept_and_saved(string? originalNotes)
    {
        var typed = (originalNotes is { Length: > 0 } ? originalNotes + " " : "") + "Use ";
        var (stored, vm) = await RunAsync(
            new TaskItem { Id = "task", Title = "Book train tickets", Notes = originalNotes },
            vm => vm.DetailTitle = "Book train tickets today",
            vm => vm.DetailNotes = typed);

        Assert.Equal("Book train tickets today", stored.Title);
        Assert.Equal(typed.Trim(), stored.Notes);
        // The space at the end is still there, so the next letter starts a new word.
        Assert.Equal(typed, vm.DetailNotes);
        Assert.Equal("Book train tickets today", vm.DetailTitle);
    }

    [Fact]
    public async Task Title_typed_while_the_notes_are_saving_is_kept_and_saved()
    {
        var (stored, vm) = await RunAsync(
            new TaskItem { Id = "task", Title = "Book train tickets" },
            vm => vm.DetailNotes = "Use rain water",
            vm => vm.DetailTitle = "Book train tickets for the ");

        Assert.Equal("Use rain water", stored.Notes);
        Assert.Equal("Book train tickets for the", stored.Title);
        Assert.Equal("Book train tickets for the ", vm.DetailTitle);
        Assert.Equal("Use rain water", vm.DetailNotes);
    }

    private async Task<(TaskItem Stored, MainWindowViewModel Vm)> RunAsync(
        TaskItem task, Action<MainWindowViewModel> firstEdit, Action<MainWindowViewModel> typedDuringSave)
    {
        (TaskItem, MainWindowViewModel)? result = null;
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openza-desktop-typing-during-save-");
            try
            {
                var sqlite = new SqliteTaskStore(Path.Combine(directory.FullName, "tasks.db"));
                await sqlite.InitializeAsync();
                await sqlite.UpsertTaskAsync(task);
                var store = DispatchProxy.Create<ITaskStore, DesktopStartupRefreshTests.ThreadCheckingStore>();
                var proxy = (DesktopStartupRefreshTests.ThreadCheckingStore)store;
                proxy.Inner = sqlite;
                var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(),
                    preferencesStore: new DesktopPreferencesStore(Path.Combine(directory.FullName, "settings.json")));
                await vm.InitializeAsync();
                await vm.SelectTaskAsync(Assert.Single(vm.Tasks));

                // Hold the first save while it reads the task to write, and type meanwhile.
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var reads = 0;
                proxy.Intercept = (method, args) => method.Name == nameof(ITaskStore.GetTaskAsync) &&
                    Interlocked.Increment(ref reads) == 1 ? Pause((string)args![0]!) : null;

                async Task<TaskItem?> Pause(string id)
                {
                    var current = await sqlite.GetTaskAsync(id);
                    entered.SetResult();
                    await release.Task;
                    return current;
                }

                firstEdit(vm);
                var save = vm.SaveSelectedAsync();
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    typedDuringSave(vm);
                }
                finally { release.TrySetResult(); }
                Assert.True(await save);
                Assert.Null(vm.StatusMessage is "This task was updated elsewhere. The view has been refreshed." ? "false conflict" : null);
                result = ((await sqlite.GetTaskAsync("task"))!, vm);
            }
            finally { TestDirectory.Delete(directory.FullName); }
            return true;
        }, CancellationToken.None);
        return result!.Value;
    }
}
