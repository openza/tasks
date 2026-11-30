namespace Openza.Tasks.Core.Models;

public sealed record PendingProviderWriteSummary(
    int Completions,
    int Reopens,
    int DateUpdates,
    int TitleUpdates = 0)
{
    public int Total => Completions + Reopens + DateUpdates + TitleUpdates;
}
