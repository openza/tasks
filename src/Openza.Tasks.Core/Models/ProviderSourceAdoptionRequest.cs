namespace Openza.Tasks.Core.Models;

public sealed record ProviderSourceAdoptionRequest(
    string SourceItemId,
    string SpaceId,
    MicrosoftToDoListDestination? MicrosoftToDoDestination = null);

public sealed record MicrosoftToDoListDestination(string SourceListId, string SpaceId, string ProjectId);
