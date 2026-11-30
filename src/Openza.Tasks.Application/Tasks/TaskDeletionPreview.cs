namespace Openza.Tasks.Application.Tasks;

public sealed record TaskDeletionPreview(string Id, string Title, long Revision, int SubtaskCount);
