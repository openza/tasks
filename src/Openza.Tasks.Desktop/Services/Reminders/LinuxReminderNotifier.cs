using Openza.Tasks.Core.Data;
using Tmds.DBus.Protocol;

namespace Openza.Tasks.Desktop.Services.Reminders;

/// <summary>
/// Reminders through the desktop's notification service (org.freedesktop.Notifications). Linux has
/// no system schedule, so these appear only while Openza is running.
/// </summary>
public sealed class LinuxReminderNotifier : IReminderNotifier
{
    private const string Service = "org.freedesktop.Notifications";
    private const string Path = "/org/freedesktop/Notifications";
    private const string OpenAction = "default";
    private readonly string? _address;
    private readonly Dictionary<uint, PendingReminder> _shown = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DBusConnection? _connection;
    private IDisposable? _actions;

    public LinuxReminderNotifier(string? address = null) => _address = address ?? DBusAddress.Session;

    public bool ShowsWhenClosed => false;
    public event Action<ReminderAction>? Acted;

    public Task ScheduleAsync(IReadOnlyList<PendingReminder> upcoming) => Task.CompletedTask;

    // Linux holds no schedule, so nothing is shown while Openza is closed.
    public Task<bool> WasShownAsync(PendingReminder reminder) => Task.FromResult(false);

    public async Task<bool> ShowAsync(PendingReminder due)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await ConnectAsync().ConfigureAwait(false) is not { } connection) return false;
            var id = await connection.CallMethodAsync(Notify(connection, due), static (Message message, object? _) =>
                message.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
            lock (_shown) _shown[id] = due;
            return true;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not show a reminder notification: {0}", exception.Message);
            Disconnect();
            return false;
        }
        finally { _gate.Release(); }
    }

    public async Task KeepOnlyAsync(IReadOnlyList<PendingReminder> waiting)
    {
        uint[] stale;
        lock (_shown)
        {
            stale = _shown.Where(pair => !waiting.Any(item => item.TaskId == pair.Value.TaskId && item.At == pair.Value.At))
                .Select(pair => pair.Key).ToArray();
            foreach (var id in stale) _shown.Remove(id);
        }
        await CloseAsync(stale).ConfigureAwait(false);
    }

    private async Task CloseAsync(uint[] ids)
    {
        if (ids.Length == 0 || _connection is not { } connection) return;
        try
        {
            foreach (var id in ids)
                await connection.CallMethodAsync(Close(connection, id)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not close a reminder notification: {0}", exception.Message);
        }
    }

    private async Task<DBusConnection?> ConnectAsync()
    {
        if (_connection is not null) return _connection;
        if (string.IsNullOrEmpty(_address)) return null;
        var connection = new DBusConnection(_address);
        await connection.ConnectAsync().ConfigureAwait(false);
        _actions = await connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = Service, Member = "ActionInvoked", Path = Path },
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return (Id: reader.ReadUInt32(), Key: reader.ReadString());
            },
            (Notification<(uint Id, string Key)> signal) =>
            {
                if (signal.HasValue) OnAction(signal.Value.Id, signal.Value.Key);
            }, emitOnCapturedContext: false).ConfigureAwait(false);
        return _connection = connection;
    }

    private void OnAction(uint id, string key)
    {
        PendingReminder? reminder;
        // Other apps' notifications send the same signal; only our own IDs count.
        lock (_shown)
        {
            if (!_shown.Remove(id, out reminder)) return;
        }
        // Most desktops take an answered notification away themselves; some leave it standing.
        _ = CloseAsync([id]);
        Acted?.Invoke(key == OpenAction
            ? new ReminderAction(reminder.TaskId, reminder.At, ReminderActionKind.Open)
            : new ReminderAction(reminder.TaskId, reminder.At, ReminderActionKind.Snooze, key));
    }

    private static MessageBuffer Notify(DBusConnection connection, PendingReminder reminder)
    {
        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Service, "Notify", "susssasa{sv}i");
        writer.WriteString("Openza Tasks");
        writer.WriteUInt32(0);
        var snap = Environment.GetEnvironmentVariable("SNAP");
        writer.WriteString(snap is null ? "openza-tasks" : System.IO.Path.Combine(snap, "meta/gui/icon.png"));
        writer.WriteString(reminder.Title);
        // The body may be read as markup.
        writer.WriteString(ReminderNotificationContent.Line(reminder).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));
        writer.WriteArray(new[]
        {
            OpenAction, "Open",
            ReminderSnooze.QuarterHour, "In 15 min",
            ReminderSnooze.Hour, "In 1 hour",
            ReminderSnooze.Tomorrow, "Tomorrow",
        });
        var hints = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("desktop-entry");
        writer.WriteVariantString(snap is null ? "openza-tasks" : "openza-tasks_openza-tasks");
        writer.WriteDictionaryEnd(hints);
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    private static MessageBuffer Close(DBusConnection connection, uint id)
    {
        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Service, "CloseNotification", "u");
        writer.WriteUInt32(id);
        return writer.CreateMessage();
    }

    private void Disconnect()
    {
        _actions?.Dispose();
        _actions = null;
        _connection?.Dispose();
        _connection = null;
    }

    public void Dispose() => Disconnect();
}
