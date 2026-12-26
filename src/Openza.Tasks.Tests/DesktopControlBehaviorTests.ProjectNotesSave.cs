using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Project_switch_keeps_notes_draft_when_sqlite_rejects_the_save(bool deleted) => Run(async context =>
    {
        await context.Store.UpsertProjectAsync(new ProjectItem { Id = "other", Name = "Other" });
        await context.Vm.ApplyListOptionsAsync();
        var projects = context.Window.FindControl<ListBox>("ProjectList")!;
        projects.SelectedItem = context.Vm.ProjectItems.Single(item => item.Project.Id == "project");
        await Until(() => context.Vm.PageTitle == "Release" && !context.Vm.IsBusy);
        var editor = context.Window.FindControl<TextBox>("ProjectNotesBox")!;
        context.Window.FindControl<Button>("ProjectNotesEditButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        const string draft = "Keep this unsaved draft";
        editor.Text = draft;

        await using var connection = new SqliteConnection($"Data Source={context.Store.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_project_notes BEFORE UPDATE OF description ON projects
            WHEN NEW.id = 'project' AND NEW.description IS NOT NULL
            BEGIN SELECT RAISE(ABORT, 'Test: project notes write rejected'); END;
            """;
        await command.ExecuteNonQueryAsync();
        try
        {
            projects.SelectedItem = context.Vm.ProjectItems.Single(item => item.Project.Id == "other");
            await Until(() => context.Vm.IsStatusMessagePersistent &&
                context.Vm.StatusDetail?.Contains("Test: project notes write rejected") == true && !context.Vm.IsBusy);
            if (context.Vm.SelectedProject?.Project.Id != "project")
            {
                projects.SelectedItem = context.Vm.ProjectItems.Single(item => item.Project.Id == "project");
                await Until(() => context.Vm.PageTitle == "Release" && !context.Vm.IsBusy);
            }
            Assert.True(editor.IsVisible);
            Assert.Equal(draft, editor.Text);
            Assert.Null((await context.Store.GetProjectAsync("project"))!.Description);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER reject_project_notes;";
            await command.ExecuteNonQueryAsync();
        }

        if (!deleted) return;
        await context.Store.DeleteProjectAsync("project", moveTasksToInbox: true);
        try
        {
            context.Window.Close();
            await Until(() => !context.Window.IsVisible);
        }
        finally
        {
            if (context.Window.IsVisible)
                await context.Store.UpsertProjectAsync(new ProjectItem { Id = "project", Name = "Release" });
        }
    });
}
