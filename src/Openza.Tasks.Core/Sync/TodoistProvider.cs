using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

public sealed class TodoistProvider(HttpClient httpClient, string accessToken, string providerConnectionId = "todoist_default") : ITaskDateUpdateProvider, ITaskTitleUpdateProvider, ITaskProjectMoveProvider, ITaskLookupProvider, ICompletedHistoryProvider
{
    private const string BaseUrl = "https://api.todoist.com/api/v1";
    private const int PageSize = 200;
    // Todoist answers at most three months of completed tasks per request.
    private const int CompletedWindowDays = 89;
    // Later syncs check the rest, so one long absence cannot use up Todoist's request limit.
    internal const int MaxLookupsPerSync = 50;
    private const int MaxCompletedWindows = 20;
    public string IntegrationId => IntegrationIds.Todoist;
    public string ProviderConnectionId => providerConnectionId;

    public async Task ValidateAccessAsync(CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, "/tasks?limit=1");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var tasksJson = await SendPagedJsonAsync("/tasks", cancellationToken).ConfigureAwait(false);
        using var completedTasksJson = await SendPagedJsonAsync(BuildCompletedTasksPath(DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        using var projectsJson = await SendPagedJsonAsync("/projects", cancellationToken).ConfigureAwait(false);
        using var labelsJson = await SendPagedJsonAsync("/labels", cancellationToken).ConfigureAwait(false);
        var account = await ReadAccountAsync(cancellationToken).ConfigureAwait(false);

        var projects = MapProjects(projectsJson.RootElement, providerConnectionId);
        var labels = MapLabels(labelsJson.RootElement, providerConnectionId);
        var projectNames = projects.Where(p => p.ExternalId is not null).ToDictionary(p => p.ExternalId!, p => p.Name, StringComparer.Ordinal);
        var tasks = MapTasks(tasksJson.RootElement, projectNames);
        var completedTasks = MapCompletedTasks(completedTasksJson.RootElement, projectNames);

        return new ProviderSnapshot(tasks, projects, labels)
        {
            CompletedTasks = completedTasks,
            Account = account,
        };
    }

    private async Task<string?> ReadAccountAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Get, "/user");
            using var user = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false);
            return user.RootElement.ValueKind == JsonValueKind.Object && GetString(user.RootElement, "id") is { Length: > 0 } id
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("todoist-account:" + id))).ToLowerInvariant() : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null; // The refresh itself still works. Without an account no task is called deleted.
        }
    }

    public async Task<IReadOnlyDictionary<string, ProviderTaskState>> LookUpTasksAsync(IReadOnlyList<ProviderTaskLookup> tasks,
        CancellationToken cancellationToken = default)
    {
        var states = new Dictionary<string, ProviderTaskState>(StringComparer.Ordinal);
        var notFound = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            // In random order, so tasks that stay without an answer never keep the others from being checked.
            foreach (var task in tasks.OrderBy(_ => Random.Shared.Next()).Take(MaxLookupsPerSync))
            {
                using var request = CreateRequest(HttpMethod.Get, $"/tasks/{Uri.EscapeDataString(task.ExternalId)}");
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) { notFound[task.ExternalId] = task.LastSeenAt; continue; }
                if (response.StatusCode == HttpStatusCode.TooManyRequests) break;
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (json.RootElement.ValueKind != JsonValueKind.Object || GetString(json.RootElement, "id") != task.ExternalId) continue;
                states[task.ExternalId] = GetBool(json.RootElement, "is_deleted") ? ProviderTaskState.Gone
                    : GetBool(json.RootElement, "checked") || GetBool(json.RootElement, "is_completed") ? ProviderTaskState.Completed
                    : ProviderTaskState.Open;
            }

            // Todoist documents the single-task request for active tasks only, so "not found" alone does not
            // prove a deletion. A completed task is still listed in the period in which it was completed.
            var until = DateTimeOffset.UtcNow.AddDays(1 - CompletedWindowDays);
            for (var window = 0; window < MaxCompletedWindows && notFound.Values.Any(seen => seen < until); window++)
            {
                using var completed = await SendPagedJsonAsync(BuildCompletedTasksPath(until), cancellationToken).ConfigureAwait(false);
                foreach (var item in completed.RootElement.EnumerateArray())
                    if ((GetString(item, "task_id") ?? GetString(item, "id")) is { } id && notFound.Remove(id))
                        states[id] = ProviderTaskState.Completed;
                until = until.AddDays(1 - CompletedWindowDays);
            }
            // Tasks last seen before the last period searched may have been completed earlier than that.
            foreach (var (id, seen) in notFound) states[id] = seen < until ? ProviderTaskState.Unknown : ProviderTaskState.Gone;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Tasks without an answer keep their link. The next sync asks again.
        }
        return states;
    }

    public async Task ReadCompletedHistoryAsync(Func<string, bool> read, CancellationToken cancellationToken = default)
    {
        // The snapshot already covers the latest period. Todoist accepts only a limited period in one request.
        var until = DateTimeOffset.UtcNow.AddDays(1 - CompletedWindowDays);
        for (var window = 0; window < MaxCompletedWindows; window++)
        {
            using var completed = await SendPagedJsonAsync(BuildCompletedTasksPath(until), cancellationToken).ConfigureAwait(false);
            foreach (var item in completed.RootElement.EnumerateArray())
                if ((GetString(item, "task_id") ?? GetString(item, "id")) is { } id && !read(id)) return;
            until = until.AddDays(1 - CompletedWindowDays);
        }
    }

    public async Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default)
    {
        var suffix = completion.Completed ? "close" : "reopen";
        using var request = CreateRequest(HttpMethod.Post, $"/tasks/{completion.ProviderTaskId}/{suffix}");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(update.ProviderTaskId)}");
        request.Content = new StringContent(
            JsonSerializer.Serialize(BuildDateUpdatePayload(update)),
            Encoding.UTF8,
            "application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task UpdateTaskTitleAsync(PendingTaskTitleUpdate update, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(update.ProviderTaskId)}");
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { content = update.Title }),
            Encoding.UTF8,
            "application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task MoveTaskAsync(string taskId, string projectId, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(taskId)}/move");
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { project_id = projectId }),
            Encoding.UTF8,
            "application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new TodoistRateLimitException(retryAfter?.Delta ??
                (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null));
        }
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{BaseUrl}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendPagedJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();

        string? cursor = null;
        do
        {
            using var request = CreateRequest(HttpMethod.Get, BuildPagedPath(path, cursor));
            using var page = await SendJsonAsync(request, cancellationToken).ConfigureAwait(false);
            cursor = CopyPageResults(page.RootElement, writer);
        }
        while (!string.IsNullOrWhiteSpace(cursor));

        writer.WriteEndArray();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        buffer.Position = 0;
        return await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string BuildPagedPath(string path, string? cursor)
    {
        var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var query = $"limit={PageSize.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            query += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        return $"{path}{separator}{query}";
    }

    private static string? CopyPageResults(JsonElement root, Utf8JsonWriter writer)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                item.WriteTo(writer);
            }

            return null;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (TryGetPageItems(root, out var results))
        {
            foreach (var item in results.EnumerateArray())
            {
                item.WriteTo(writer);
            }
        }

        var nextCursor = GetString(root, "next_cursor");
        return string.IsNullOrWhiteSpace(nextCursor) ? null : nextCursor;
    }

    private static bool TryGetPageItems(JsonElement root, out JsonElement items)
    {
        if (root.TryGetProperty("results", out items) && items.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        return root.TryGetProperty("items", out items) && items.ValueKind == JsonValueKind.Array;
    }

    private static IReadOnlyList<ProjectItem> MapProjects(JsonElement root, string providerConnectionId)
    {
        return root.EnumerateArray().Select(project => new ProjectItem
        {
            Id = $"todoist_{GetString(project, "id")}",
            ExternalId = GetString(project, "id"),
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = providerConnectionId,
            Name = GetString(project, "name") ?? "Todoist project",
            Color = TodoistColorToHex(GetString(project, "color")),
            ParentId = PrefixOrNull("todoist_", GetString(project, "parent_id")),
            SortOrder = GetInt(project, "order", GetInt(project, "child_order", GetInt(project, "default_order"))),
            IsFavorite = GetBool(project, "is_favorite"),
            IsArchived = GetBool(project, "is_archived"),
            CreatedAt = DateTimeOffset.UtcNow,
            ProviderMetadataJson = project.GetRawText(),
        }).ToList();
    }

    private static IReadOnlyList<LabelItem> MapLabels(JsonElement root, string providerConnectionId)
    {
        return root.EnumerateArray().Select(label =>
        {
            var name = GetString(label, "name") ?? "label";
            return new LabelItem
            {
                Id = $"todoist_label_{name}",
                ExternalId = GetString(label, "id"),
                IntegrationId = IntegrationIds.Todoist,
                ProviderConnectionId = providerConnectionId,
                Name = name,
                Color = TodoistColorToHex(GetString(label, "color")),
                SortOrder = GetInt(label, "order"),
                CreatedAt = DateTimeOffset.UtcNow,
                ProviderMetadataJson = label.GetRawText(),
            };
        }).ToList();
    }

    private IReadOnlyList<TaskItem> MapTasks(JsonElement root, IReadOnlyDictionary<string, string> projectNames)
    {
        return root.EnumerateArray().Select(task =>
        {
            var id = GetString(task, "id") ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var plannedDate = ParseTodoistDue(task);
            var deadlineDate = ParseTodoistDeadline(task);
            return new TaskItem
            {
                Id = $"todoist_{id}",
                ExternalId = id,
                IntegrationId = IntegrationIds.Todoist,
                ProviderConnectionId = providerConnectionId,
                Title = GetString(task, "content") ?? string.Empty,
                Description = GetString(task, "description"),
                ProjectId = PrefixOrNull("todoist_", GetString(task, "project_id")),
                ParentId = PrefixOrNull("todoist_", GetString(task, "parent_id")),
                Priority = 5 - Math.Clamp(GetInt(task, "priority", defaultValue: 1), 1, 4),
                Status = GetBool(task, "is_completed") || GetBool(task, "checked") ? TaskItemStatus.Completed : TaskItemStatus.None,
                PlannedOn = plannedDate.Date,
                PlannedAt = plannedDate.ExactTime,
                DeadlineOn = deadlineDate.Date,
                DeadlineAt = deadlineDate.ExactTime,
                RecurrenceRule = ParseTodoistRecurrence(task),
                CreatedAt = ParseDate(GetString(task, "created_at")) ?? ParseDate(GetString(task, "added_at")) ?? DateTimeOffset.UtcNow,
                CompletedAt = ParseDate(GetString(task, "completed_at")),
                Labels = MapTaskLabels(task, providerConnectionId),
                ProviderMetadataJson = BuildTodoistMetadata(task, projectNames),
            };
        }).ToList();
    }

    private IReadOnlyList<TaskItem> MapCompletedTasks(JsonElement root, IReadOnlyDictionary<string, string> projectNames)
    {
        return root.EnumerateArray().Select(task =>
        {
            var id = GetString(task, "task_id") ?? GetString(task, "id") ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var completedAt = ParseDate(GetString(task, "completed_at")) ?? ParseDate(GetString(task, "completed_date"));
            return new TaskItem
            {
                Id = $"todoist_{id}",
                ExternalId = id,
                IntegrationId = IntegrationIds.Todoist,
                ProviderConnectionId = providerConnectionId,
                Title = GetString(task, "content") ?? GetString(task, "task_content") ?? string.Empty,
                Description = GetString(task, "description"),
                ProjectId = PrefixOrNull("todoist_", GetString(task, "project_id")),
                ParentId = PrefixOrNull("todoist_", GetString(task, "parent_id")),
                Priority = 5 - Math.Clamp(GetInt(task, "priority", defaultValue: 1), 1, 4),
                CompletionState = TaskCompletionState.Completed,
                CreatedAt = ParseDate(GetString(task, "created_at")) ?? ParseDate(GetString(task, "added_at")) ?? completedAt ?? DateTimeOffset.UtcNow,
                CompletedAt = completedAt,
                ProviderMetadataJson = BuildTodoistMetadata(task, projectNames),
            };
        }).ToList();
    }

    private static IReadOnlyList<LabelItem> MapTaskLabels(JsonElement task, string providerConnectionId)
    {
        if (!task.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return labels.EnumerateArray().Select(label =>
        {
            var name = label.GetString() ?? string.Empty;
            return new LabelItem
            {
                Id = $"todoist_label_{name}",
                ExternalId = name,
                IntegrationId = IntegrationIds.Todoist,
                ProviderConnectionId = providerConnectionId,
                Name = name,
                CreatedAt = DateTimeOffset.UtcNow,
            };
        }).ToList();
    }

    private static string BuildTodoistMetadata(JsonElement task, IReadOnlyDictionary<string, string> projectNames)
    {
        var projectId = GetString(task, "project_id");
        var projectName = projectId is not null && projectNames.TryGetValue(projectId, out var name) ? name : null;
        var labels = GetStringArray(task, "labels");
        return JsonSerializer.Serialize(new
        {
            todoist = new { id = GetString(task, "id"), synced_at = DateTimeOffset.UtcNow },
            sourceTask = new { projectId, projectName, parentId = GetString(task, "parent_id"), labels },
        });
    }

    private static TodoistDateValue ParseTodoistDue(JsonElement task)
    {
        if (!task.TryGetProperty("due", out var due) || due.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return default;
        }

        return ParseTodoistDateValue(due);
    }

    private static TodoistDateValue ParseTodoistDeadline(JsonElement task)
    {
        if (!task.TryGetProperty("deadline", out var deadline) || deadline.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return default;
        }

        return ParseTodoistDateValue(deadline);
    }

    private static TodoistDateValue ParseTodoistDateValue(JsonElement value)
    {
        if (ParseDate(GetString(value, "datetime")) is { } exactTime)
        {
            return new TodoistDateValue(TaskDateValues.FromDateTimeOffset(exactTime), exactTime);
        }

        var rawDate = GetString(value, "date");
        var date = TaskDateValues.FromStorageValue(rawDate);
        if (date is not null)
        {
            return new TodoistDateValue(date, null);
        }

        if (ParseTodoistDateField(rawDate) is { } parsedDate)
        {
            return new TodoistDateValue(TaskDateValues.FromDateTimeOffset(parsedDate), parsedDate);
        }

        return default;
    }

    private static string? ParseTodoistRecurrence(JsonElement task)
    {
        if (!task.TryGetProperty("due", out var due) || due.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return GetBool(due, "is_recurring") ? GetString(due, "string") ?? "recurring" : null;
    }

    private static string? PrefixOrNull(string prefix, string? value) => string.IsNullOrWhiteSpace(value) ? null : $"{prefix}{value}";

    private static string BuildCompletedTasksPath(DateTimeOffset until)
    {
        var since = until.AddDays(-CompletedWindowDays);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"/tasks/completed/by_completion_date?since={Uri.EscapeDataString(since.ToString("O", CultureInfo.InvariantCulture))}&until={Uri.EscapeDataString(until.ToString("O", CultureInfo.InvariantCulture))}");
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label!)
            .ToList();
    }

    private static int GetInt(JsonElement element, string property, int defaultValue = 0) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : defaultValue;

    private static bool GetBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static object BuildDateUpdatePayload(PendingTaskDateUpdate update)
    {
        if (update.PlannedAt is { } plannedAt)
        {
            return new { due_datetime = plannedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) };
        }

        if (update.PlannedOn is { } plannedOn)
        {
            return new { due_date = plannedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }

        return new { due_string = "no date" };
    }

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    private static DateTimeOffset? ParseTodoistDateField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.EndsWith('Z') || value.Contains('+') || value.LastIndexOf('-') > "yyyy-MM-dd".Length - 1)
        {
            return ParseDate(value);
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? new DateTimeOffset(parsed)
            : null;
    }

    private readonly record struct TodoistDateValue(DateOnly? Date, DateTimeOffset? ExactTime);

    private static string TodoistColorToHex(string? colorName) => colorName switch
    {
        "berry_red" => "#b8255f",
        "red" => "#db4035",
        "orange" => "#ff9933",
        "yellow" => "#fad000",
        "olive_green" => "#afb83b",
        "lime_green" => "#7ecc49",
        "green" => "#299438",
        "mint_green" => "#6accbc",
        "teal" => "#158fad",
        "sky_blue" => "#14aaf5",
        "light_blue" => "#96c3eb",
        "blue" => "#4073ff",
        "grape" => "#884dff",
        "violet" => "#af38eb",
        "lavender" => "#eb96eb",
        "magenta" => "#e05194",
        "salmon" => "#ff8d85",
        "charcoal" => "#808080",
        "grey" => "#b8b8b8",
        "taupe" => "#ccac93",
        _ => "#808080",
    };
}
