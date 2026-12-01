namespace Openza.Tasks.Core.Models;

public static class ProviderWriteTypes
{
    public const string Completion = "completion";
    public const string DateUpdate = "date-update";
    public const string TitleUpdate = "title-update";
}

public sealed record FailedProviderWrite
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string TaskId { get; init; } = string.Empty;
    public string TaskTitle { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string ProviderTaskId { get; init; } = string.Empty;
    public bool? Completed { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateOnly? PlannedOn { get; init; }
    public DateTimeOffset? PlannedAt { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset FailedAt { get; init; }
    public int RetryCount { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}
