using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The open task's checklist, shown under its notes. Its DataContext is the window's
/// <see cref="MainWindowViewModel"/>. Completing an item goes through the editor's host, like
/// the other actions that share state with the task list. An item's text is edited in place:
/// Enter or leaving the line saves, Escape restores, and empty text never deletes. Text being
/// typed is saved before the list redraws, so a refresh never loses it.
/// </summary>
public sealed partial class TaskChecklistView : UserControl
{
    // Item boxes whose typed text was already saved or thrown away, so leaving or redrawing doesn't save it
    // twice. Weak, so boxes of a redrawn list go away with it.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, object> _settledBoxes = new();

    public TaskChecklistView() => InitializeComponent();

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    /// <summary>Puts the caret in "Add item…".</summary>
    public void FocusAddBox() => ChecklistAddBox.Focus();

    private void OnSubtaskCompletionClicked(object? sender, RoutedEventArgs e)
        => this.FindAncestorOfType<TaskEditorView>()?.OnSubtaskCompletionClickedFromChecklist(sender, e);

    private void OnItemLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: TaskListItemViewModel item } box) return;
        // A Todoist subtask keeps its name: it can be ticked and moved, not renamed here.
        box.IsReadOnly = !MainWindowViewModel.CanEditChecklistItem(item);
        box.DetachedFromVisualTree -= OnItemDetached;
        box.DetachedFromVisualTree += OnItemDetached;
    }

    private async void OnItemKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: TaskListItemViewModel item } box) return;
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await SaveItemAsync(box, item);
                break;
            case Key.Escape:
                e.Handled = true;
                RestoreItem(box, item);
                break;
            case Key.F2:
                e.Handled = true;
                box.SelectAll();
                break;
            case Key.Up when e.KeyModifiers == KeyModifiers.Alt:
                e.Handled = true;
                await MoveAsync(box, item, ChecklistMove.Up);
                break;
            case Key.Down when e.KeyModifiers == KeyModifiers.Alt:
                e.Handled = true;
                await MoveAsync(box, item, ChecklistMove.Down);
                break;
            default:
                _settledBoxes.Remove(box);
                break;
        }
    }

    private async void OnItemLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: TaskListItemViewModel item } box) await SaveItemAsync(box, item);
    }

    // The list redraws after every change; typed text that wasn't saved yet is saved first.
    private void OnItemDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not TextBox { DataContext: TaskListItemViewModel item } box) return;
        box.DetachedFromVisualTree -= OnItemDetached;
        // Settle it first: leaving the line can come after this and must not save it again.
        if (_settledBoxes.TryAdd(box, true) && IsChanged(box, item) && ViewModel is { } viewModel)
            Dispatcher.UIThread.Post(() => _ = viewModel.RenameChecklistItemAsync(item, box.Text!));
    }

    private static bool IsChanged(TextBox box, TaskListItemViewModel item) =>
        !box.IsReadOnly && !string.IsNullOrWhiteSpace(box.Text) && box.Text.Trim() != item.Task.Title.Trim();

    private async Task SaveItemAsync(TextBox box, TaskListItemViewModel item)
    {
        if (_settledBoxes.TryGetValue(box, out _)) return;
        if (!IsChanged(box, item))
        {
            // Empty text never deletes: it goes back to the saved name.
            if (string.IsNullOrWhiteSpace(box.Text)) box.Text = item.Task.Title;
            return;
        }
        _settledBoxes.AddOrUpdate(box, true);
        if (ViewModel is { } viewModel) await viewModel.RenameChecklistItemAsync(item, box.Text!);
    }

    private void RestoreItem(TextBox box, TaskListItemViewModel item)
    {
        box.Text = item.Task.Title;
        _settledBoxes.AddOrUpdate(box, true);
        ChecklistAddBox.Focus();
    }

    private async Task MoveAsync(TextBox box, TaskListItemViewModel item, ChecklistMove move)
    {
        if (ViewModel is not { } viewModel) return;
        await SaveItemAsync(box, item);
        var id = item.Task.Id;
        _settledBoxes.AddOrUpdate(box, true);
        if (await viewModel.MoveChecklistItemAsync(item, move)) FocusItem(id);
    }

    /// <summary>Puts focus back on an item after the list redraws, such as after a move.</summary>
    private void FocusItem(string taskId) => Dispatcher.UIThread.Post(() =>
    {
        var box = ChecklistItems.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(candidate => candidate.DataContext is TaskListItemViewModel item && item.Task.Id == taskId);
        box?.Focus();
    }, DispatcherPriority.Loaded);

    private void OnItemMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout { Target: Button { DataContext: TaskListItemViewModel item } button } menu || ViewModel is not { } viewModel) return;
        button.Classes.Add("open");
        var index = viewModel.VisibleSubtasks.IndexOf(item);
        var editable = MainWindowViewModel.CanEditChecklistItem(item);
        foreach (var entry in menu.Items.OfType<MenuItem>())
        {
            entry.IsEnabled = entry.Tag switch
            {
                "rename" or "delete" => editable,
                "up" => index > 0,
                "down" => index >= 0 && index < viewModel.VisibleSubtasks.Count - 1,
                _ => true,
            };
        }
    }

    private void OnItemMenuClosed(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target: Button button }) button.Classes.Remove("open");
    }

    private async void OnItemMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TaskListItemViewModel item, Tag: string action } || ViewModel is not { } viewModel) return;
        var box = ChecklistItems.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, item));
        switch (action)
        {
            case "rename" when box is not null:
                box.Focus();
                box.SelectAll();
                break;
            case "up" when box is not null:
                await MoveAsync(box, item, ChecklistMove.Up);
                break;
            case "down" when box is not null:
                await MoveAsync(box, item, ChecklistMove.Down);
                break;
            case "delete":
                if (box is not null) _settledBoxes.AddOrUpdate(box, true);
                var next = NextItemId(viewModel, item);
                await viewModel.DeleteChecklistItemAsync(item);
                // Focus goes to the next item, or to "Add item…" after the last one.
                if (next is not null) FocusItem(next); else ChecklistAddBox.Focus();
                break;
        }
    }

    private static string? NextItemId(MainWindowViewModel viewModel, TaskListItemViewModel item)
    {
        var index = viewModel.VisibleSubtasks.IndexOf(item);
        if (index < 0) return null;
        if (index + 1 < viewModel.VisibleSubtasks.Count) return viewModel.VisibleSubtasks[index + 1].Task.Id;
        return index > 0 ? viewModel.VisibleSubtasks[index - 1].Task.Id : null;
    }

    private async void OnAddKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ChecklistAddBox.Text = string.Empty;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await AddAsync();
        // The box stays ready for the next item.
        ChecklistAddBox.Focus();
    }

    // An unfinished "Add item…" line is added when you leave it, as other fields save.
    private async void OnAddLostFocus(object? sender, RoutedEventArgs e) => await AddAsync();

    private async Task AddAsync()
    {
        var text = ChecklistAddBox.Text;
        if (string.IsNullOrWhiteSpace(text) || ViewModel is not { } viewModel) return;
        ChecklistAddBox.Text = string.Empty;
        if (!await viewModel.AddChecklistItemAsync(text)) ChecklistAddBox.Text = text;
    }
}
