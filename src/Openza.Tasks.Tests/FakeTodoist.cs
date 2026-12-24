using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>A made-up Todoist account behind the real <see cref="TodoistProvider"/>. Nothing leaves the process.</summary>
internal sealed class FakeTodoist : HttpMessageHandler
{
    internal sealed class Item(string id, string content)
    {
        public string Id { get; } = id;
        public string Content { get; } = content;
        public string? DueDate { get; set; }
        public string? Repeats { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public bool Deleted { get; set; }
    }

    private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);

    /// <summary>Completion, reopening and other changes that Openza sent to the account.</summary>
    public List<string> Writes { get; } = [];
    public List<string> Lookups { get; } = [];
    public int CompletedRequests { get; private set; }
    /// <summary>Todoist documents the single-task request for active tasks only, so both answers must work.</summary>
    public bool CompletedTasksAreNotFound { get; set; } = true;
    public HttpStatusCode? LookupFailure { get; set; }
    public bool OlderCompletionsFail { get; set; }

    public TodoistProvider Provider => new(new HttpClient(this, disposeHandler: false), "synthetic-token");

    public Item Add(string id, string content) => _items[id] = new(id, content);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var uri = request.RequestUri!;
        Assert.Equal("api.todoist.com", uri.Host);
        var path = uri.AbsolutePath["/api/v1".Length..];
        if (request.Method != HttpMethod.Get)
        {
            Writes.Add(path);
            return new(HttpStatusCode.NoContent);
        }
        if (path is "/projects" or "/labels") return Page("results", []);
        if (path == "/tasks") return Page("results", _items.Values.Where(item => !item.Deleted && item.CompletedAt is null));
        if (path == "/tasks/completed/by_completion_date")
        {
            CompletedRequests++;
            var query = HttpUtility.ParseQueryString(uri.Query);
            var since = DateTimeOffset.Parse(query["since"]!);
            var until = DateTimeOffset.Parse(query["until"]!);
            Assert.True(until - since <= TimeSpan.FromDays(90), "Todoist refuses periods over three months.");
            if (OlderCompletionsFail && until < DateTimeOffset.UtcNow.AddDays(-1)) return new(HttpStatusCode.ServiceUnavailable);
            return Page("items", _items.Values.Where(item => !item.Deleted && item.CompletedAt >= since && item.CompletedAt < until));
        }
        var id = path["/tasks/".Length..];
        Lookups.Add(id);
        if (LookupFailure is { } failure) return new(failure);
        if (!_items.TryGetValue(id, out var found) || found.Deleted || found.CompletedAt is not null && CompletedTasksAreNotFound)
            return new(HttpStatusCode.NotFound);
        return Json(Body(found));
    }

    private static object Body(Item item) => new
    {
        id = item.Id, content = item.Content, priority = 1, @checked = item.CompletedAt is not null, is_deleted = item.Deleted,
        completed_at = item.CompletedAt?.ToString("O"),
        due = item.DueDate is null ? null : new { date = item.DueDate, is_recurring = item.Repeats is not null, @string = item.Repeats },
    };

    private static HttpResponseMessage Page(string name, IEnumerable<Item> items) =>
        Json(new Dictionary<string, object?> { [name] = items.Select(Body).ToArray(), ["next_cursor"] = null });

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
