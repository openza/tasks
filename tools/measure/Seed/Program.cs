using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

// Made-up tasks only. Usage: <database path> <open task count>
var path = Path.GetFullPath(args[0]);
var count = int.Parse(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
var store = new SqliteTaskStore(path);
await store.InitializeAsync();
var at = DateTimeOffset.UtcNow;
for (var p = 0; p < 8; p++)
    await store.UpsertProjectAsync(new ProjectItem { Id = $"project_{p}", Name = $"Sample project {p}", SortOrder = p, CreatedAt = at });
foreach (var name in new[] { "errands", "calls", "deep work" })
    await store.UpsertLabelAsync(new LabelItem { Id = "label_" + name.Replace(' ', '_'), Name = name, Color = "#3366CC", CreatedAt = at });
var service = new TaskApplicationService(store);
var labels = new[] { "errands", "calls", "deep work" };
for (var i = 0; i < count; i++)
{
    // Every second task sits in the Inbox list, so the opening view grows with the data.
    var inbox = i % 2 == 0;
    await service.CreateTaskAsync(new CreateTaskRequest
    {
        Title = "Sample task",
        Notes = i % 3 == 0 ? "A few made-up lines of notes.\nSecond line." : null,
        Project = inbox ? null : $"Sample project {i % 8}",
        Status = inbox ? TaskWorkflowStatus.Inbox : TaskWorkflowStatus.Next,
        Priority = 1 + i % 4,
        DeadlineOn = i % 5 == 0 ? new DateOnly(2027, 1, 1 + i % 28) : null,
        Labels = i % 4 == 0 ? [labels[i % 3]] : [],
    });
}
Console.WriteLine($"Seeded {count} tasks.");
