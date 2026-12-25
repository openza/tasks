using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopDatePickerTypingTests(EditorTestSession fixture)
{
    // A click on a date box's calendar icon opens the calendar. A date typed then used to be
    // dropped and Enter only closed the calendar, so the deadline stayed empty.
    [Fact]
    public async Task A_deadline_typed_after_clicking_the_calendar_icon_is_saved()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"openza-deadline-typing-{Guid.NewGuid():N}");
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
                await window.ShowEditorDetailAsync("Deadline");

                var picker = window.GetLogicalDescendants().OfType<CalendarDatePicker>()
                    .Single(control => control.Name == "DetailDeadlinePicker");
                // Showing the line opens its calendar; start from it closed.
                await Task.Delay(50);
                picker.IsDropDownOpen = false;
                window.UpdateLayout();
                var icon = picker.TranslatePoint(new Point(picker.Bounds.Width - 14, picker.Bounds.Height / 2), window)!.Value;
                window.MouseDown(icon, MouseButton.Left);
                window.MouseUp(icon, MouseButton.Left);
                Assert.True(picker.IsDropDownOpen);

                var typed = new DateTime(2026, 12, 30).ToString("d", CultureInfo.CurrentCulture);
                window.KeyTextInput(typed);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

                Assert.False(picker.IsDropDownOpen);
                while ((await store.GetTaskAsync("a"))!.DeadlineOn is null) await Task.Delay(10, deadline.Token);
                Assert.Equal(new DateOnly(2026, 12, 30), (await store.GetTaskAsync("a"))!.DeadlineOn);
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
    public async Task Reminder_and_time_block_day_boxes_accept_typed_short_dates()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), $"openza-short-date-typing-{Guid.NewGuid():N}");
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
                // The boxes inside the reminder and time block flyouts read typed dates as the date lines do,
                // though the lines themselves show friendly words.
                foreach (var name in new[] { "DetailReminderPicker", "DetailScheduleDatePicker" })
                {
                    // A custom display format would make the box accept only that exact text.
                    var picker = window.FindEditorControl<CalendarDatePicker>(name)!;
                    Assert.Equal(CalendarDatePickerFormat.Short, picker.SelectedDateFormat);
                }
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
