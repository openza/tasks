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

    /// <summary>Names this change for screen readers, such as "completion for Buy milk".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AccessibleName => (Type switch
    {
        ProviderWriteTypes.Completion => Completed == false ? "reopening" : "completion",
        ProviderWriteTypes.DateUpdate => "date change",
        ProviderWriteTypes.TitleUpdate => "title change",
        _ => "change",
    }) + $" for {TaskTitle}";

    /// <summary>Whether Send would work now. Set when the list is read; a sync or a new connection can change it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanSend { get; init; }

    /// <summary>The change was still waiting on another computer when it made the restored backup.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFromRestoredBackup => ErrorMessage.StartsWith(Sync.RestoredProviderWrites.Marker, StringComparison.Ordinal);
}
