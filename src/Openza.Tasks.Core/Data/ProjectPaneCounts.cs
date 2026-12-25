namespace Openza.Tasks.Core.Data;

// Dated counts open tasks with a Date, Deadline or scheduled start, whatever their status:
// a task tied to a day keeps its project moving even without a Next action.
public readonly record struct OpenWorkflowCounts(int None, int Inbox, int Next, int Waiting, int Someday, int Dated = 0);

public sealed record ProjectPaneCounts(int NoProject, IReadOnlyDictionary<string, OpenWorkflowCounts> ByProject);
