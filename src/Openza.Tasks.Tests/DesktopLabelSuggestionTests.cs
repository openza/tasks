using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopLabelSuggestionTests(EditorTestSession fixture)
{
    // Picking a suggestion with the mouse selects it in the drop-down list. Clearing the box
    // while that selection was still being applied crashed the app.
    // Text typed right after the pick, before the box is cleared, is kept, even when it
    // differs from the picked label only in case.
    [Theory]
    [InlineData("tr", null)]
    [InlineData("", null)]
    [InlineData("tr", "TRAVEL")]
    public async Task Picking_a_label_suggestion_adds_it_without_crashing(string typed, string? typedAfterPick)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"openza-label-pick-{Guid.NewGuid():N}");
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            await store.UpsertLabelAsync(new LabelItem { Id = "travel", Name = "travel", Color = "#123456" });
            await store.UpsertTaskAsync(new() { Id = "a", Title = "Synthetic task" });
            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false, ShowGetStarted = false });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new MainWindow(vm) { Width = 1440, Height = 900 };
            var crashes = new List<Exception>();
            void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
            {
                crashes.Add(e.Exception);
                e.Handled = true;
            }
            Dispatcher.UIThread.UnhandledException += OnUnhandled;
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (vm.SelectedNavigation is null || vm.IsBusy) await Task.Delay(10, deadline.Token);
                await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
                await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "a"));
                await window.ShowEditorDetailAsync("Label");

                var box = window.GetLogicalDescendants().OfType<AutoCompleteBox>()
                    .Single(control => control.Name == "DetailLabelsBox");
                box.Focus();
                box.Text = typed;
                box.IsDropDownOpen = true;
                window.UpdateLayout();
                var list = box.GetVisualDescendants().OfType<Popup>().Single().Child!
                    .GetVisualDescendants().OfType<ListBox>().Single();
                while (!list.Items.OfType<string>().Contains("travel")) await Task.Delay(10, deadline.Token);

                list.SelectedItem = "travel";
                if (typedAfterPick is not null) box.Text = typedAfterPick;
                while (crashes.Count == 0 && !(await store.GetTaskAsync("a"))!.Labels.Any(label => label.Name == "travel"))
                    await Task.Delay(10, deadline.Token);
                if (typedAfterPick is not null)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(100, deadline.Token);
                    Assert.True(crashes.Count == 0, string.Join(Environment.NewLine, crashes));
                    Assert.Equal(typedAfterPick, box.Text);
                    Assert.Equal("travel", Assert.Single(vm.DetailLabelItems));
                    return true;
                }
                // The box is cleared once the drop-down list has finished with the click.
                while (crashes.Count == 0 && (!string.IsNullOrEmpty(box.Text) || box.SelectedItem is not null))
                    await Task.Delay(10, deadline.Token);

                Assert.True(crashes.Count == 0, string.Join(Environment.NewLine, crashes));
                Assert.Equal("travel", Assert.Single(vm.DetailLabelItems));
                Assert.Equal(string.Empty, box.Text ?? string.Empty);
                Assert.Null(box.SelectedItem);
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                window.Close();
                await Task.Delay(100);
                TestDirectory.Delete(directory);
            }
            return true;
        }, CancellationToken.None);
    }

    // Pressing a suggestion with the mouse adds that suggestion. The list used to be refilled in
    // the middle of the press, so clicking the last label added the first one.
    [Theory]
    [InlineData("work")]
    [InlineData("home")]
    public async Task Clicking_a_label_suggestion_adds_the_label_clicked(string clicked)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"openza-label-click-{Guid.NewGuid():N}");
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            foreach (var name in new[] { "errands", "home", "reading", "shopping", "work" })
                await store.UpsertLabelAsync(new LabelItem { Id = name, Name = name, Color = "#123456" });
            await store.UpsertTaskAsync(new() { Id = "a", Title = "Synthetic task" });
            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false, ShowGetStarted = false });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new MainWindow(vm) { Width = 1440, Height = 900 };
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (vm.SelectedNavigation is null || vm.IsBusy) await Task.Delay(10, deadline.Token);
                await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
                await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "a"));
                await window.ShowEditorDetailAsync("Label");

                var box = window.GetLogicalDescendants().OfType<AutoCompleteBox>()
                    .Single(control => control.Name == "DetailLabelsBox");
                // Showing the line focuses the box; start from elsewhere, as a click would.
                await Task.Delay(50);
                box.IsDropDownOpen = false;
                window.FindEditorControl<TextBox>("DetailTitleBox")!.Focus();
                window.UpdateLayout();
                var boxPoint = box.TranslatePoint(new Avalonia.Point(40, box.Bounds.Height / 2), window)!.Value;
                window.MouseDown(boxPoint, Avalonia.Input.MouseButton.Left);
                window.MouseUp(boxPoint, Avalonia.Input.MouseButton.Left);
                var list = box.GetVisualDescendants().OfType<Popup>().Single().Child!
                    .GetVisualDescendants().OfType<ListBox>().Single();
                ListBoxItem? row = null;
                while ((row = list.GetVisualDescendants().OfType<ListBoxItem>()
                    .FirstOrDefault(item => Equals(item.DataContext, clicked))) is null)
                {
                    await Task.Delay(10, deadline.Token);
                    window.UpdateLayout();
                }
                var root = TopLevel.GetTopLevel(row)!;
                root.UpdateLayout();
                var point = row.TranslatePoint(new Avalonia.Point(20, row.Bounds.Height / 2), root)!.Value;
                root.MouseDown(point, Avalonia.Input.MouseButton.Left);
                root.MouseUp(point, Avalonia.Input.MouseButton.Left);

                while (!(await store.GetTaskAsync("a"))!.Labels.Any()) await Task.Delay(10, deadline.Token);
                Assert.Equal(clicked, Assert.Single((await store.GetTaskAsync("a"))!.Labels).Name);
                Assert.Equal(clicked, Assert.Single(vm.DetailLabelItems));
            }
            finally
            {
                window.Close();
                await Task.Delay(100);
                TestDirectory.Delete(directory);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Enter_in_the_title_saves_it_without_leaving_the_box()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"openza-title-enter-{Guid.NewGuid():N}");
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            await store.UpsertTaskAsync(new() { Id = "a", Title = "Synthetic task" });
            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false, ShowGetStarted = false });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new MainWindow(vm) { Width = 1440, Height = 900 };
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (vm.SelectedNavigation is null || vm.IsBusy) await Task.Delay(10, deadline.Token);
                await vm.SelectNavigationAsync(vm.NavigationItems.Single(item => item.Kind == TaskListKind.Open));
                await vm.SelectTaskAsync(vm.Tasks.Single(item => item.Task.Id == "a"));
                window.UpdateLayout();
                var box = window.FindEditorControl<TextBox>("DetailTitleBox")!;
                box.Focus();
                box.Text = "Renamed task";

                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);

                while ((await store.GetTaskAsync("a"))!.Title != "Renamed task") await Task.Delay(10, deadline.Token);
                Assert.Equal("Renamed task", box.Text);
            }
            finally
            {
                window.Close();
                await Task.Delay(100);
                TestDirectory.Delete(directory);
            }
            return true;
        }, CancellationToken.None);
    }
}
