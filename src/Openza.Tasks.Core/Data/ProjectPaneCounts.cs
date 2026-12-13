namespace Openza.Tasks.Core.Data;

public readonly record struct OpenWorkflowCounts(int None, int Inbox, int Next, int Waiting, int Someday);

public sealed record ProjectPaneCounts(int NoProject, IReadOnlyDictionary<string, OpenWorkflowCounts> ByProject);
