using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Openza.Tasks.Core.Data;

namespace Openza.Tasks.Desktop.Services.Reminders;

/// <summary>What a reminder notification says, and how an answer to it is read back.</summary>
public static class ReminderNotificationContent
{
    public static string Line(PendingReminder reminder, TimeZoneInfo? zone = null)
    {
        var time = TimeZoneInfo.ConvertTime(reminder.At, zone ?? TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
        return reminder.ProjectName is { Length: > 0 } project ? $"Reminder · {time} · {project}" : $"Reminder · {time}";
    }

    /// <summary>A short, stable name for a task's notification (Windows allows 64 characters).</summary>
    public static string Tag(string taskId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(taskId)))[..32];

    public static string Arguments(ReminderActionKind kind, string taskId, DateTimeOffset at) =>
        $"action={(kind == ReminderActionKind.Snooze ? "snooze" : "open")};at={at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)};task={Uri.EscapeDataString(taskId)}";

    public static ReminderAction? Parse(string? arguments, string? snooze)
    {
        if (string.IsNullOrEmpty(arguments)) return null;
        var values = arguments.Split(';').Select(part => part.Split('=', 2)).Where(part => part.Length == 2)
            .GroupBy(part => part[0]).ToDictionary(group => group.Key, group => group.Last()[1]);
        if (!values.TryGetValue("task", out var task) || task.Length == 0 ||
            !values.TryGetValue("at", out var text) || !long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < 0 || seconds > 100_000_000_000 ||
            !values.TryGetValue("action", out var action) || action is not ("open" or "snooze")) return null;
        return new ReminderAction(Uri.UnescapeDataString(task), DateTimeOffset.FromUnixTimeSeconds(seconds),
            action == "snooze" ? ReminderActionKind.Snooze : ReminderActionKind.Open, action == "snooze" ? snooze : null);
    }

    public const string SnoozeInput = "snooze";

    /// <summary>The Windows notification: the task, a snooze choice, Snooze and Open. One sound, no alarm.</summary>
    public static string ToastXml(PendingReminder reminder, TimeZoneInfo? zone = null)
    {
        XElement Choice(string id, string content) => new("selection", new XAttribute("id", id), new XAttribute("content", content));
        XElement Button(string content, ReminderActionKind kind) => new("action", new XAttribute("content", content),
            new XAttribute("arguments", Arguments(kind, reminder.TaskId, reminder.At)), new XAttribute("activationType", "foreground"));
        return new XElement("toast",
            new XAttribute("launch", Arguments(ReminderActionKind.Open, reminder.TaskId, reminder.At)),
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", Clean(reminder.Title)),
                new XElement("text", Clean(Line(reminder, zone))))),
            new XElement("actions",
                new XElement("input", new XAttribute("id", SnoozeInput), new XAttribute("type", "selection"),
                    new XAttribute("defaultInput", ReminderSnooze.QuarterHour),
                    Choice(ReminderSnooze.QuarterHour, "15 minutes"), Choice(ReminderSnooze.Hour, "1 hour"),
                    Choice(ReminderSnooze.ThreeHours, "3 hours"), Choice(ReminderSnooze.Tomorrow, "Tomorrow morning (09:00)")),
                Button("Snooze", ReminderActionKind.Snooze),
                Button("Open", ReminderActionKind.Open))).ToString(SaveOptions.DisableFormatting);
    }

    // Characters XML cannot carry would make the whole notification fail.
    private static string Clean(string text) =>
        new(text.Where(character => XmlConvert.IsXmlChar(character) || char.IsSurrogate(character)).ToArray());
}
