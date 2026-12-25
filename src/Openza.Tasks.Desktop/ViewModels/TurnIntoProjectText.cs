using Openza.Tasks.Application.Tasks;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>Plain words for what Turn into project will do, shown before it runs.</summary>
public static class TurnIntoProjectText
{
    public static string Describe(TaskToProjectPlan plan)
    {
        var open = plan.Moves.Count(move => move.ParentId is null && !move.Completed);
        var done = plan.Moves.Count(move => move.ParentId is null && move.Completed);
        var lines = new List<string>
        {
            $"A new project “{plan.ProjectName}” is made in this space.",
            (open == 1 ? "Its open item becomes a task there" : $"Its {open} open items become tasks there") + ", in Inbox, ready to sort." +
                (done == 0 ? string.Empty : $" {Count(done, "finished item")} {(done == 1 ? "moves" : "move")} as finished."),
        };
        if (plan.Kept.Count > 0)
            lines.Add($"{Count(plan.Kept.Count, "item")} from {plan.Kept[0].LinkedTo} {(plan.Kept.Count == 1 ? "stays" : "stay")} with the task.");
        if (plan.LinkedTo is { } linkedTo)
            lines.Add($"The task stays, still linked to {linkedTo}.");
        else if (plan.DeletesOriginal)
            lines.Add(plan.NotCarriedOver.Count == 0
                ? "The task goes to Recently deleted."
                : $"The task goes to Recently deleted. A project has no {Join(plan.NotCarriedOver)}, so those stay with it.");
        lines.Add("A restore point is made first.");
        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    private static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " or " + items[^1],
    };
}
