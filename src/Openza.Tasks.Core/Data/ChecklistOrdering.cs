using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Data;

/// <summary>Where a checklist item goes when it is moved among the items of its task.</summary>
public enum ChecklistMove
{
    First,
    Last,
    Up,
    Down,
    /// <summary>Directly before another item of the same task.</summary>
    Before,
    /// <summary>Directly after another item of the same task.</summary>
    After,
}

/// <summary>A new checklist order for one item, written only if the item is still at <paramref name="ExpectedRevision"/>.</summary>
public sealed record ChecklistOrderChange(string TaskId, long ExpectedRevision, long Order);

/// <summary>
/// The shared order of checklist items (child tasks of one task): numbered items first by number, then
/// items without a number, each by created time and then ID. Every computer sorts the same way, so items
/// with the same number still agree.
/// </summary>
public static class ChecklistOrdering
{
    /// <summary>Space left between numbers, so that a later move normally changes only the moved item.</summary>
    public const long Gap = 1024;

    /// <summary>Numbers stay within what JSON readers such as Personal Cloud keep exactly (2^53 - 1).</summary>
    public const long MaxSafe = 9_007_199_254_740_991;

    public static IComparer<TaskItem> Comparer { get; } = Comparer<TaskItem>.Create(Compare);

    public static int Compare(TaskItem? left, TaskItem? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        var byPresence = (left.ChecklistOrder is null).CompareTo(right.ChecklistOrder is null);
        if (byPresence != 0) return byPresence;
        if (left.ChecklistOrder is { } a && right.ChecklistOrder is { } b && a != b) return a.CompareTo(b);
        var byCreated = left.CreatedAt.CompareTo(right.CreatedAt);
        return byCreated != 0 ? byCreated : string.CompareOrdinal(left.Id, right.Id);
    }

    public static IReadOnlyList<TaskItem> Sort(IEnumerable<TaskItem> items) => items.Order(Comparer).ToList();

    /// <summary>
    /// The order changes that move <paramref name="itemId"/> among <paramref name="siblings"/> (all items of its task,
    /// itself included). Returns no changes when the item is already there. When the neighbours leave room, only the
    /// moved item changes; otherwise, as on the first move in an older checklist, every item is numbered again.
    /// </summary>
    public static IReadOnlyList<ChecklistOrderChange> PlanMove(IEnumerable<TaskItem> siblings, string itemId, ChecklistMove move, string? relativeToId = null)
    {
        var ordered = Sort(siblings).ToList();
        var from = ordered.FindIndex(item => item.Id == itemId);
        if (from < 0) throw new ArgumentException("The item is not in this checklist.", nameof(itemId));
        var item = ordered[from];

        int to;
        if (move is ChecklistMove.Before or ChecklistMove.After)
        {
            if (string.IsNullOrWhiteSpace(relativeToId) || relativeToId == itemId)
                throw new ArgumentException("Choose another item of the same task to move next to.", nameof(relativeToId));
            var others = ordered.Where(other => other.Id != itemId).ToList();
            var anchor = others.FindIndex(other => other.Id == relativeToId);
            if (anchor < 0) throw new ArgumentException("The other item is not in this checklist.", nameof(relativeToId));
            to = move == ChecklistMove.Before ? anchor : anchor + 1;
        }
        else
        {
            to = move switch
            {
                ChecklistMove.First => 0,
                ChecklistMove.Last => ordered.Count - 1,
                ChecklistMove.Up => Math.Max(0, from - 1),
                ChecklistMove.Down => Math.Min(ordered.Count - 1, from + 1),
                _ => throw new ArgumentOutOfRangeException(nameof(move)),
            };
        }

        if (to == from) return [];
        ordered.RemoveAt(from);
        ordered.Insert(to, item);

        var previous = to > 0 ? ordered[to - 1] : null;
        var next = to < ordered.Count - 1 ? ordered[to + 1] : null;
        var allNumbered = ordered.All(other => other.Id == itemId || other.ChecklistOrder is not null);
        if (allNumbered && Between(previous?.ChecklistOrder, next?.ChecklistOrder) is { } order)
            return [new(item.Id, item.Revision, order)];

        var changes = new List<ChecklistOrderChange>();
        for (var index = 0; index < ordered.Count; index++)
        {
            var value = (index + 1) * Gap;
            if (ordered[index].ChecklistOrder != value)
                changes.Add(new(ordered[index].Id, ordered[index].Revision, value));
        }
        return changes;
    }

    private static long? Between(long? before, long? after)
    {
        if (before is null && after is null) return null;
        if (before is null) return after!.Value - Gap >= -MaxSafe ? after.Value - Gap : null;
        if (after is null) return before.Value + Gap <= MaxSafe ? before.Value + Gap : null;
        if (after.Value - before.Value < 2) return null;
        return before.Value + (after.Value - before.Value) / 2;
    }
}
