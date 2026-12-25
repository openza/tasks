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

    /// <summary>
    /// Shows other rows in the rows already there: each one takes over the new row at its place, and
    /// only the rows added or removed at the end are announced, each group with one notice. The list
    /// control keeps the rows it has built and only binds them to their new contents.
    /// </summary>
    public void Rebind(IReadOnlyList<T> rows, Action<T, T> become)
    {
        CheckReentrancy();
        var kept = Math.Min(Items.Count, rows.Count);
        for (var index = 0; index < kept; index++) become(Items[index], rows[index]);
        if (Items.Count > rows.Count)
        {
            var removed = new List<T>(Items.Count - rows.Count);
            for (var index = rows.Count; index < Items.Count; index++) removed.Add(Items[index]);
            for (var index = Items.Count - 1; index >= rows.Count; index--) Items.RemoveAt(index);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, rows.Count));
        }
        else if (rows.Count > Items.Count)
        {
            var start = Items.Count;
            var added = new List<T>(rows.Count - start);
            for (var index = start; index < rows.Count; index++)
            {
                Items.Add(rows[index]);
                added.Add(rows[index]);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, added, start));
        }
    }
}
