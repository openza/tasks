using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>
/// Rows of a list. A change of list swaps them all with one notice, so the list control builds its
/// rows once instead of once for every row that leaves or arrives.
/// </summary>
internal sealed class RowCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> rows)
    {
        CheckReentrancy();
        if (Items.Count == 0 && rows.Count == 0) return;
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
