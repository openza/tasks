using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

public sealed class TaskListBox : ListBox
{
    public TaskListBox()
    {
        SelectionMode = SelectionMode.Multiple;
        AddHandler(PointerPressedEvent, OnSelectionPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnSelectionKeyDown, RoutingStrategies.Tunnel);
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    public IReadOnlyList<string> SelectedTaskIds => Selection.SelectedItems
        .Select(TaskIdentity).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    public int SelectedTaskCount => SelectedTaskIds.Count;

    public event EventHandler? SelectionCleared;

    public bool IsSelectingTasks { get; private set; }

    internal bool IsRestoringSelection { get; private set; }

    // Replacing a row object drops its selection, so re-select by task ID after the rows are reconciled.
    internal void PreserveSelection(Action updateItems)
    {
        var ids = SelectedTaskIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            updateItems();
            return;
        }
        var anchor = Selection.AnchorIndex >= 0 && Selection.AnchorIndex < ItemCount
            ? TaskIdentity(ItemsView[Selection.AnchorIndex]) : null;
        IsRestoringSelection = true;
        try
        {
            updateItems();
            using var batch = Selection.BatchUpdate();
            Selection.Clear();
            for (var index = 0; index < ItemCount; index++)
            {
                if (TaskIdentity(ItemsView[index]) is not { } id || !ids.Contains(id)) continue;
                Selection.Select(index);
                if (id == anchor) Selection.AnchorIndex = index;
            }
        }
        finally
        {
            IsRestoringSelection = false;
        }
    }

    internal void ToggleTask(ListBoxItem row)
    {
        var index = IndexFromContainer(row);
        if (index >= 0 && TaskIdentity(ItemsView[index]) is { } id)
        {
            IsSelectingTasks = true;
            var deselect = Selection.IsSelected(index);
            using (Selection.BatchUpdate())
            {
                for (var i = 0; i < ItemCount; i++)
                {
                    if (TaskIdentity(ItemsView[i]) != id) continue;
                    if (deselect) Selection.Deselect(i);
                    else Selection.Select(i);
                }
                Selection.AnchorIndex = index;
            }
            if (Selection.Count == 0) SelectionCleared?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ClearTaskSelection()
    {
        ResetTaskSelection();
        SelectionCleared?.Invoke(this, EventArgs.Empty);
    }

    public void ResetTaskSelection()
    {
        IsSelectingTasks = false;
        Selection.Clear();
    }

    public void ActivateTask(object item)
    {
        IsSelectingTasks = false;
        SelectOnly(ItemsView.IndexOf(item));
    }

    protected override bool ShouldTriggerSelection(Visual selectable, PointerEventArgs e) =>
        selectable is ListBoxItem row && TaskIdentity(row.DataContext) is not null &&
        !(row.DataContext is TaskListEntryViewModel { Task.ShowProjectLink: true } &&
          e.Properties.PointerUpdateKind is PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased) &&
        base.ShouldTriggerSelection(selectable, e);

    protected override bool ShouldTriggerSelection(Visual selectable, KeyEventArgs e) =>
        selectable is ListBoxItem row && TaskIdentity(row.DataContext) is not null &&
        base.ShouldTriggerSelection(selectable, e);

    public override bool UpdateSelectionFromEvent(Control container, RoutedEventArgs eventArgs)
    {
        if (!eventArgs.Handled &&
            (eventArgs is PointerEventArgs pointer && ShouldTriggerSelection(container, pointer) ||
             eventArgs is KeyEventArgs key && ShouldTriggerSelection(container, key)))
            IsSelectingTasks = false;
        return base.UpdateSelectionFromEvent(container, eventArgs);
    }

    private void OnSelectionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Properties.IsLeftButtonPressed ||
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) == 0 ||
            e.Source is not Visual source ||
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } row ||
            IndexFromContainer(row) < 0)
        {
            return;
        }

        if (source.FindAncestorOfType<Button>(includeSelf: true) is { } button &&
            !button.Classes.Contains("task-selection-activator"))
            return;

        var index = IndexFromContainer(row);
        if (TaskIdentity(ItemsView[index]) is null) return;
        e.Handled = true;
        row.Focus();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            SelectRange(Selection.AnchorIndex, index);
        else
            ToggleTask(row);
    }

    private void OnSelectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Selection.Count > 0)
        {
            e.Handled = true;
            ClearTaskSelection();
        }
        else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            SelectRange(0, ItemCount - 1);
        }
        else if (e.Key is Key.Up or Key.Down && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            e.Handled = true;
            var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            var current = row is null ? SelectedIndex : IndexFromContainer(row);
            var step = e.Key == Key.Up ? -1 : 1;
            var start = current < 0 ? (step > 0 ? 0 : ItemCount - 1) : current + step;
            for (var index = start; index >= 0 && index < ItemCount; index += step)
            {
                if (TaskIdentity(ItemsView[index]) is null) continue;
                if (e.KeyModifiers == KeyModifiers.Shift)
                    SelectRange(Selection.AnchorIndex >= 0 ? Selection.AnchorIndex : current, index);
                else
                {
                    IsSelectingTasks = false;
                    SelectOnly(index);
                }
                ScrollIntoView(index);
                ContainerFromIndex(index)?.Focus();
                break;
            }
        }
    }

    private void SelectOnly(int index)
    {
        using var batch = Selection.BatchUpdate();
        Selection.Clear();
        Selection.Select(index);
    }

    private void SelectRange(int anchor, int end)
    {
        if (end < 0) return;
        IsSelectingTasks = true;
        if (anchor < 0) anchor = end;
        var ids = Enumerable.Range(Math.Min(anchor, end), Math.Abs(end - anchor) + 1)
            .Select(index => TaskIdentity(ItemsView[index])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        using var batch = Selection.BatchUpdate();
        Selection.Clear();
        for (var index = 0; index < ItemCount; index++)
        {
            if (TaskIdentity(ItemsView[index]) is { } id && ids.Contains(id))
                Selection.Select(index);
        }
        Selection.AnchorIndex = anchor;
    }

    private static string? TaskIdentity(object? item) => item switch
    {
        TaskListEntryViewModel entry => entry.Task?.Task.Id,
        TaskListItemViewModel task => task.Task.Id,
        GlobalSearchResult { Kind: GlobalSearchResultKind.Task } result => result.Id,
        _ => null,
    };
}
