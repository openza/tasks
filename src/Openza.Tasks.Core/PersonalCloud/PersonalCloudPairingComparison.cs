using System.Globalization;
using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.PersonalCloud;

/// <summary>
/// What a computer that already had tasks found when it first compared them with Personal Cloud,
/// before its first upload. <see cref="Counts"/> is null until the comparison is made, and stays
/// null when it could not be made.
/// </summary>
public sealed record PersonalCloudPairingComparison(
    string InstanceId,
    string DeviceId,
    PersonalCloudPairingComparisonState State,
    DateTimeOffset PairedAt,
    DateTimeOffset? ComparedAt,
    PersonalCloudPairingCounts? Counts);

public enum PersonalCloudPairingComparisonState
{
    /// <summary>The cloud's tasks have not been read and compared yet. Starts again after a restart.</summary>
    Downloading,
    /// <summary>Compared, and the user has to choose. The download stays staged and nothing is uploaded.</summary>
    AwaitingChoice,
    /// <summary>Compared, or no comparison was possible. The first sync goes on as before.</summary>
    Complete,
}

/// <summary>
/// Counts cover open and completed tasks, but not deleted ones. "Last changed" is the latest
/// creation, edit or completion of a task, and in the cloud also the latest deletion.
/// </summary>
public sealed record PersonalCloudPairingCounts(
    int LocalTasks,
    int CloudTasks,
    int SameId,
    int SameSource,
    int OnlyHere,
    int OnlyHereRecent,
    int OnlyInCloud,
    int SameTitle,
    DateTimeOffset? LocalLastChanged,
    DateTimeOffset? CloudLastChanged,
    DateTimeOffset PairedAt)
{
    public static readonly TimeSpan ClearGap = TimeSpan.FromDays(30);
    public static readonly TimeSpan Recent = TimeSpan.FromDays(30);

    /// <summary>Tasks that look the same in both places.</summary>
    public int Matched => SameId + SameSource;

    /// <summary>
    /// False when there is nothing to decide: this computer has no tasks, the cloud has none,
    /// or every task here is already in the cloud under the same ID.
    /// </summary>
    public bool NeedsChoice => LocalTasks > 0 && CloudTasks > 0 && SameId < LocalTasks;

    /// <summary>A task here was created, edited or completed after pairing.</summary>
    public bool EditedAfterPairing => LocalLastChanged is { } changed && changed > PairedAt;

    /// <summary>
    /// Whether "Use my Personal Cloud tasks" may be preselected: only when this computer is
    /// clearly old (its last change is at least 30 days before the cloud's), or when no task that
    /// is only here was added or changed in the 30 days before pairing. Never when a date is
    /// unknown or a task here was changed after pairing.
    /// </summary>
    public bool SuggestCloudCopy => NeedsChoice && !EditedAfterPairing &&
        LocalLastChanged is { } local && CloudLastChanged is { } cloud &&
        (cloud - local >= ClearGap || OnlyHereRecent == 0);
}

/// <summary>
/// Matches this computer's tasks with the cloud's: first by Openza ID, then by the hashed
/// provider item ID. A cloud task matches at most one task here. Tasks with only the same
/// title are never matched; they are counted so the user can judge.
/// </summary>
public static class PersonalCloudPairingComparer
{
    public static PersonalCloudPairingCounts Compare(IReadOnlyCollection<TaskItem> localTasks,
        IEnumerable<JsonElement> cloudSnapshots, DateTimeOffset pairedAt) => Match(localTasks, cloudSnapshots, pairedAt).Counts;

    /// <summary>The counts, and which task here matched which cloud task.</summary>
    public static PersonalCloudPairingMatch Match(IReadOnlyCollection<TaskItem> localTasks,
        IEnumerable<JsonElement> cloudSnapshots, DateTimeOffset pairedAt)
    {
        var live = new Dictionary<string, CloudTask>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var bySource = new Dictionary<string, string>(StringComparer.Ordinal);
        DateTimeOffset? cloudLast = null;
        foreach (var snapshot in cloudSnapshots)
        {
            if (snapshot.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
                foreach (var item in tasks.EnumerateArray())
                {
                    var id = Text(item, "id");
                    if (id is null) continue;
                    var deletedAt = Moment(item, "deletedAt");
                    cloudLast = Latest(cloudLast, Latest(Latest(Moment(item, "createdAt"), Moment(item, "updatedAt")), Latest(Moment(item, "completedAt"), deletedAt)));
                    if (item.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object &&
                        Text(source, "integrationKind") is { } kind && Text(source, "externalIdHash") is { } hash)
                        bySource.TryAdd(SourceKey(kind, hash), id);
                    if (deletedAt is not null) { deleted.Add(id); continue; }
                    live[id] = new(Text(item, "title"), Text(item, "projectId"), Text(item, "plannedOn"));
                }
            if (snapshot.TryGetProperty("tombstones", out var tombstones) && tombstones.ValueKind == JsonValueKind.Array)
                foreach (var item in tombstones.EnumerateArray())
                {
                    if (Text(item, "entityKind") != "task" || Text(item, "entityId") is not { } id) continue;
                    cloudLast = Latest(cloudLast, Moment(item, "deletedAt"));
                    if (!live.ContainsKey(id)) deleted.Add(id);
                }
        }

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var unmatched = new List<TaskItem>();
        var sameIdSet = new HashSet<string>(StringComparer.Ordinal);
        int sameId = 0, sameSource = 0;
        DateTimeOffset? localLast = null;
        foreach (var task in localTasks)
        {
            localLast = Latest(localLast, LastChanged(task));
            // A task the cloud deleted still has its ID there: the cloud's state wins, so it is not "only here".
            if (live.ContainsKey(task.Id) || deleted.Contains(task.Id)) { sameId++; claimed.Add(task.Id); sameIdSet.Add(task.Id); }
            else unmatched.Add(task);
        }
        var onlyHere = new List<TaskItem>();
        var bySourceMatch = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var task in unmatched)
        {
            if (PersonalCloudK0Mapper.CreateSafeSourceDescriptor(task) is { } source &&
                bySource.TryGetValue(SourceKey(source.IntegrationKind, source.ExternalIdHash), out var cloudId) && claimed.Add(cloudId))
            {
                sameSource++;
                bySourceMatch[task.Id] = cloudId;
            }
            else onlyHere.Add(task);
        }

        var recentSince = pairedAt - PersonalCloudPairingCounts.Recent;
        var titles = live.Where(pair => !claimed.Contains(pair.Key))
            .Select(pair => TitleKey(pair.Value.Title, pair.Value.ProjectId, pair.Value.PlannedOn))
            .ToHashSet(StringComparer.Ordinal);
        var counts = new PersonalCloudPairingCounts(
            LocalTasks: localTasks.Count,
            CloudTasks: live.Count,
            SameId: sameId,
            SameSource: sameSource,
            OnlyHere: onlyHere.Count,
            OnlyHereRecent: onlyHere.Count(task => LastChanged(task) >= recentSince),
            OnlyInCloud: live.Keys.Count(id => !claimed.Contains(id)),
            SameTitle: onlyHere.Count(task => titles.Contains(TitleKey(task.Title, task.ProjectId,
                task.PlannedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))),
            LocalLastChanged: localLast,
            CloudLastChanged: cloudLast,
            PairedAt: pairedAt);
        return new(counts,
            sameIdSet,
            bySourceMatch, onlyHere.Select(task => task.Id).ToHashSet(StringComparer.Ordinal));
    }

    private sealed record CloudTask(string? Title, string? ProjectId, string? PlannedOn);

    private static DateTimeOffset LastChanged(TaskItem task) =>
        new[] { task.CreatedAt, task.UpdatedAt ?? task.CreatedAt, task.CompletedAt ?? task.CreatedAt }.Max();

    private static string SourceKey(string kind, string hash) => kind + "\n" + hash;

    private static string TitleKey(string? title, string? projectId, string? plannedOn) =>
        (title ?? "").Trim().ToUpperInvariant() + "\n" + projectId + "\n" + plannedOn;

    /// <summary>
    /// Matches Spaces and projects here that the cloud does not have under the same ID, by exact name.
    /// A project must also be in the same (matched) Space, under the same (matched) parent. A name that
    /// fits more than one Space or project, here or in the cloud, is not matched. Deleted cloud records
    /// are never matched by name. The default Space keeps its ID.
    /// </summary>
    public static PersonalCloudPairingFolderMatch MatchFolders(IReadOnlyCollection<PersonalCloudPairingFolder> localSpaces,
        IReadOnlyCollection<PersonalCloudPairingFolder> localProjects, IEnumerable<JsonElement> cloudSnapshots)
    {
        var cloudIds = new HashSet<string>(StringComparer.Ordinal);
        var cloudSpaces = new List<PersonalCloudPairingFolder>();
        var cloudProjects = new List<PersonalCloudPairingFolder>();
        foreach (var snapshot in cloudSnapshots)
        {
            foreach (var (kind, into) in new[] { ("spaces", cloudSpaces), ("projects", cloudProjects) })
            {
                if (!snapshot.TryGetProperty(kind, out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (Text(item, "id") is not { } id) continue;
                    cloudIds.Add(id);
                    if (Text(item, "deletedAt") is null && Text(item, "name") is { } name)
                        into.Add(new(id, name, Text(item, "spaceId"), Text(item, "parentId")));
                }
            }
        }
        var localIds = new HashSet<string>(localSpaces.Concat(localProjects).Select(folder => folder.Id), StringComparer.Ordinal);

        var spaces = new Dictionary<string, string>(StringComparer.Ordinal);
        MatchOnce(localSpaces.Where(space => space.Id != SpaceIds.Default && !cloudIds.Contains(space.Id)).ToList(),
            cloudSpaces.Where(space => !localIds.Contains(space.Id)).ToList(), space => space.Name, space => space.Name, spaces);

        // Parents first: a child can match only once its parent has.
        var projects = new Dictionary<string, string>(StringComparer.Ordinal);
        var waiting = localProjects.Where(project => !cloudIds.Contains(project.Id)).ToList();
        var open = cloudProjects.Where(project => !localIds.Contains(project.Id)).ToList();
        while (true)
        {
            var before = projects.Count;
            MatchOnce(waiting, open,
                project => $"{project.Name}\n{Mapped(spaces, project.SpaceId)}\n{Mapped(projects, project.ParentId)}",
                project => $"{project.Name}\n{project.SpaceId}\n{project.ParentId}", projects);
            if (projects.Count == before) break;
            waiting.RemoveAll(project => projects.ContainsKey(project.Id));
            open.RemoveAll(project => projects.ContainsValue(project.Id));
        }
        return new(spaces, projects);
    }

    private static string? Mapped(IReadOnlyDictionary<string, string> map, string? id) =>
        id is not null && map.TryGetValue(id, out var cloud) ? cloud : id;

    private static void MatchOnce(IReadOnlyList<PersonalCloudPairingFolder> local, IReadOnlyList<PersonalCloudPairingFolder> cloud,
        Func<PersonalCloudPairingFolder, string> localKey, Func<PersonalCloudPairingFolder, string> cloudKey, Dictionary<string, string> into)
    {
        var cloudByKey = cloud.GroupBy(cloudKey, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        foreach (var group in local.Where(folder => !into.ContainsKey(folder.Id)).GroupBy(localKey, StringComparer.Ordinal))
            if (group.Count() == 1 && cloudByKey.TryGetValue(group.Key, out var matches) && matches.Count == 1)
                into[group.Single().Id] = matches[0].Id;
    }

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Moment(JsonElement item, string name) =>
        Text(item, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;
}

/// <param name="SameId">Tasks here whose ID the cloud has, live or deleted.</param>
/// <param name="SameSource">Tasks here matched by provider source, with the cloud task's ID.</param>
/// <param name="OnlyHere">Tasks here without a match.</param>
public sealed record PersonalCloudPairingMatch(
    PersonalCloudPairingCounts Counts,
    IReadOnlySet<string> SameId,
    IReadOnlyDictionary<string, string> SameSource,
    IReadOnlySet<string> OnlyHere);

/// <summary>A Space or project, as far as matching by name needs it.</summary>
public sealed record PersonalCloudPairingFolder(string Id, string Name, string? SpaceId = null, string? ParentId = null);

/// <param name="Spaces">Spaces here that take a cloud Space's ID, by their ID here.</param>
/// <param name="Projects">Projects here that take a cloud project's ID, by their ID here.</param>
public sealed record PersonalCloudPairingFolderMatch(
    IReadOnlyDictionary<string, string> Spaces,
    IReadOnlyDictionary<string, string> Projects);
