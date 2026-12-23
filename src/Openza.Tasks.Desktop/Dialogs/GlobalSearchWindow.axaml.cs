using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Desktop.Dialogs;

public sealed partial class GlobalSearchWindow : Window
{
    private readonly Func<string, bool, bool, Task<IReadOnlyList<GlobalSearchResult>>> _search;
    private readonly Func<Window, IReadOnlyList<string>, TaskBulkAction, Task>? _bulkAction;
    private readonly Func<Window, Task>? _bulkUndo;
    private bool _ready;
    private int _searchGeneration;

    public GlobalSearchWindow()
        : this((_, _, _) => Task.FromResult<IReadOnlyList<GlobalSearchResult>>([]))
    {
    }

    public GlobalSearchWindow(Func<string, bool, bool, Task<IReadOnlyList<GlobalSearchResult>>> search,
        Func<Window, IReadOnlyList<string>, TaskBulkAction, Task>? bulkAction = null,
        Func<Window, Task>? bulkUndo = null)
    {
        _search = search;
        _bulkAction = bulkAction;
        _bulkUndo = bulkUndo;
        InitializeComponent();
        SearchBulkActions.IsVisible = bulkAction is not null;
        TaskResultsList.ItemsSource = TaskResults;
        ProjectResultsList.ItemsSource = ProjectResults;
        ScopeSelector.SelectionChanged += (_, _) => ScopeDescription.Text = ScopeSelector.SelectedIndex == 1
            ? "Find tasks and projects across all spaces."
            : "Find tasks and projects within the sidebar’s space selection.";
        ScopeSelector.SelectedIndex = 0;
        _ready = true;
    }

    private async void OnBulkActionRequested(object? sender, TaskBulkAction action)
    {
        if (_bulkAction is null || TaskResultsList.SelectedTaskIds is not { Count: >= 2 } ids) return;
        await _bulkAction(this, ids, action);
        await SearchAsync();
    }

    internal void ShowBulkStatus(string message, bool canUndo)
    {
        SearchBulkStatusText.Text = message;
        SearchBulkUndo.IsVisible = canUndo && _bulkUndo is not null;
        SearchBulkStatus.IsVisible = true;
    }

    internal void HideBulkUndo() => SearchBulkUndo.IsVisible = false;

    private async void OnBulkUndoClicked(object? sender, RoutedEventArgs e)
    {
        if (_bulkUndo is null) return;
        SearchBulkUndo.IsEnabled = false;
        try
        {
            await _bulkUndo(this);
            await SearchAsync();
        }
        finally { SearchBulkUndo.IsEnabled = true; }
    }

    private ObservableCollection<GlobalSearchResult> TaskResults { get; } = [];

    private ObservableCollection<GlobalSearchResult> ProjectResults { get; } = [];

    private void OnOpened(object? sender, EventArgs e) => SearchBox.Focus();

    private async void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (TaskResultsList.SelectedTaskCount >= 2) TaskResultsList.ClearTaskSelection();
            else Close(null);
            return;
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (SelectedResult() is not null)
        {
            Complete();
        }
        else
        {
            await SearchAsync();
        }
    }

    private async void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_ready)
        {
            await SearchAsync();
        }
    }

    private async void OnSearchOptionsChanged(object? sender, RoutedEventArgs e)
    {
        if (_ready)
        {
            await SearchAsync();
        }
    }

    private async void OnSearchClicked(object? sender, RoutedEventArgs e) => await SearchAsync();

    private async Task SearchAsync()
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            _searchGeneration++;
            ClearResults();
            ResultStatus.Text = "Enter a search term.";
            return;
        }

        var generation = ++_searchGeneration;
        ClearResults();
        ResultStatus.Text = "Searching…";
        IReadOnlyList<GlobalSearchResult> results;
        try
        {
            results = await _search(
                query,
                ScopeSelector.SelectedIndex == 1,
                IncludeCompletedBox.IsChecked == true);
        }
        catch (Exception exception)
        {
            if (generation == _searchGeneration)
            {
                ResultStatus.Text = $"Search failed: {exception.Message}";
            }
            return;
        }
        if (generation != _searchGeneration)
        {
            return;
        }

        ClearResults();
        foreach (var result in results)
        {
            if (result.Kind == GlobalSearchResultKind.Task)
            {
                TaskResults.Add(result);
            }
            else
            {
                ProjectResults.Add(result);
            }
        }
        TaskResultsSection.IsVisible = TaskResults.Count > 0;
        ProjectResultsSection.IsVisible = ProjectResults.Count > 0;
        if (TaskResults.Count > 0)
        {
            TaskResultsList.SelectedIndex = 0;
        }
        else if (ProjectResults.Count > 0)
        {
            ProjectResultsList.SelectedIndex = 0;
        }
        ResultStatus.Text = results.Count == 0
            ? "No matching tasks or projects."
            : $"{results.Count} result{(results.Count == 1 ? string.Empty : "s")}";
        OpenResultButton.IsEnabled = SelectedResult() is not null;
    }

    private void ClearResults()
    {
        OpenResultButton.IsEnabled = false;
        TaskResults.Clear();
        ProjectResults.Clear();
        TaskResultsList.ResetTaskSelection();
        ProjectResultsList.SelectedIndex = -1;
        TaskResultsSection.IsVisible = false;
        ProjectResultsSection.IsVisible = false;
    }

    private void OnTaskSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != TaskResultsList || OpenResultButton is null) return;
        if (TaskResultsList.SelectedItem is not null)
        {
            ProjectResultsList.SelectedIndex = -1;
        }
        var count = TaskResultsList.SelectedTaskCount;
        SearchSelectionBar.IsVisible = count >= 2;
        SearchSelectionCount.Text = count >= 2 ? $"{count} selected" : null;
        OpenResultButton.IsEnabled = SelectedResult() is not null;
    }

    private void OnProjectSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProjectResultsList.SelectedItem is not null)
        {
            TaskResultsList.ResetTaskSelection();
        }
        if (OpenResultButton is not null)
            OpenResultButton.IsEnabled = SelectedResult() is not null;
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None &&
            (e.Source as Avalonia.Visual)?.FindAncestorOfType<TaskSelectionCheckBox>(includeSelf: true) is null)
            Complete();
    }

    private void OnOpenClicked(object? sender, RoutedEventArgs e) => Complete();

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(null);

    private void Complete()
    {
        if (SelectedResult() is { } result)
        {
            Close(result);
        }
    }

    private GlobalSearchResult? SelectedResult() =>
        TaskResultsList.SelectedTaskCount >= 2 ? null :
        TaskResultsList.SelectedItem as GlobalSearchResult ?? ProjectResultsList.SelectedItem as GlobalSearchResult;
}
