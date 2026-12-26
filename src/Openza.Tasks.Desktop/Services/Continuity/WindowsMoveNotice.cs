namespace Openza.Tasks.Desktop.Services.Continuity;

/// <summary>
/// The note shown after tasks move from the old Windows app. Settings keep what still needs
/// the person, not the sentence, so each part can leave once it no longer applies.
/// </summary>
public static class WindowsMoveNotice
{
    public const string Sync = "moved:sync";
    public const string Backup = "moved:backup";
    public const string Todoist = "moved:todoist";
    public const string GitHub = "moved:github";
    public const string ToDo = "moved:todo";
    public const string OneDrive = "moved:onedrive";

    public sealed record State(bool AutomaticSyncOn, bool HasSomethingToSync, bool BackupOn, bool HasBackupAccount,
        bool TodoistSignedOut, bool GitHubSignedOut, bool ToDoSignedOut, bool OneDriveSignedOut);

    /// <summary>Settings written by 2.0.0 and earlier hold whole sentences. Anything unknown is kept as it is.</summary>
    public static IReadOnlyList<string> Read(IEnumerable<string> saved) => saved.SelectMany(value => value switch
    {
        _ when value.StartsWith("Windows transition:", StringComparison.Ordinal) => [Sync, Backup],
        _ when value.StartsWith("Legacy provider tokens", StringComparison.Ordinal) => [Todoist, GitHub],
        _ when value.StartsWith("Some Windows settings remain", StringComparison.Ordinal) => [],
        _ when value.StartsWith("Microsoft To Do cache was not imported", StringComparison.Ordinal) => [ToDo],
        _ when value.StartsWith("OneDrive cache was not imported", StringComparison.Ordinal) => [OneDrive],
        WindowsContinuityCoordinator.EarlierCloudRecoveryNotice => [WindowsContinuityCoordinator.CloudRecoveryNotice],
        _ => new[] { value },
    }).Distinct(StringComparer.Ordinal).ToArray();

    public static bool IsMovePart(string code) => code.StartsWith("moved:", StringComparison.Ordinal);

    public static IReadOnlyList<string> StillNeeded(IEnumerable<string> codes, State state) => codes.Where(code => code switch
    {
        Sync => !state.AutomaticSyncOn && state.HasSomethingToSync,
        Backup => !state.BackupOn && state.HasBackupAccount,
        Todoist => state.TodoistSignedOut,
        GitHub => state.GitHubSignedOut,
        ToDo => state.ToDoSignedOut,
        OneDrive => state.OneDriveSignedOut,
        _ => true,
    }).ToArray();

    public static string? Message(IReadOnlyList<string> codes)
    {
        var sentences = new List<string>();
        if (codes.Any(IsMovePart))
        {
            sentences.Add("Openza Tasks moved your tasks to the new Windows app.");
            var (sync, backup) = (codes.Contains(Sync), codes.Contains(Backup));
            if (sync && backup) sentences.Add("To be safe, automatic sync and OneDrive backup were paused. Turn them back on in Settings when you're ready.");
            else if (sync) sentences.Add("To be safe, automatic sync was paused. Turn it back on in Settings when you're ready.");
            else if (backup) sentences.Add("To be safe, OneDrive backup was paused. Turn it back on in Settings when you're ready.");
            var syncing = new[] { codes.Contains(Todoist) ? "Todoist" : null, codes.Contains(ToDo) ? "Microsoft To Do" : null }.OfType<string>().ToArray();
            if (syncing.Length > 0) sentences.Add($"Connect {string.Join(" and ", syncing)} again in Settings to keep syncing.");
            if (codes.Contains(OneDrive)) sentences.Add("Sign in to OneDrive again in Settings to keep backing up.");
            if (codes.Contains(GitHub)) sentences.Add("Connect GitHub again in Settings to create issues from tasks.");
        }
        sentences.AddRange(codes.Where(code => !IsMovePart(code)));
        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }
}
