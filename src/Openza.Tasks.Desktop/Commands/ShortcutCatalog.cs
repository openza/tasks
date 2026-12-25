using Avalonia.Input;

namespace Openza.Tasks.Desktop.Commands;

/// <summary>Where a shortcut can be pressed.</summary>
public enum ShortcutScope
{
    /// <summary>Anywhere in the main window, unless a dialog is open.</summary>
    MainWindow,
}

/// <summary>One keyboard command: what it is called, its keys and where it works.</summary>
/// <param name="Id">Fixed id, so keys can be listed and, later, changed without renaming commands.</param>
/// <param name="Name">What the help page and menus call it.</param>
/// <param name="Group">The help page heading it sits under.</param>
/// <param name="Gestures">The exact keys, first one shown in menus. Extra modifiers do not match.</param>
/// <param name="Scope">Where it can be pressed.</param>
/// <param name="WorksWhileTyping">Whether it also works with the cursor in a text box.</param>
public sealed record ShortcutCommand(
    string Id,
    string Name,
    string Group,
    IReadOnlyList<KeyGesture> Gestures,
    ShortcutScope Scope,
    bool WorksWhileTyping)
{
    public KeyGesture Gesture => Gestures[0];
}

/// <summary>
/// The single list of keyboard shortcuts (the key map agreed in #218). The window's key handling,
/// and later menu hints, spoken hints and the shortcuts page, read from here so they cannot disagree.
/// </summary>
public static class ShortcutCatalog
{
    public const string General = "General";
    public const string GoTo = "Go to";
    public const string Tasks = "Tasks";

    public const string AddTask = "add-task";
    public const string AddProject = "add-project";
    public const string SearchEverything = "search-everything";
    public const string FindInList = "find-in-list";
    public const string SaveTask = "save-task";
    public const string SyncNow = "sync-now";
    public const string OpenSettings = "open-settings";
    public const string StepBack = "step-back";
    public const string NextPane = "next-pane";
    public const string PreviousPane = "previous-pane";
    public const string GoBack = "go-back";
    public const string GoToListPrefix = "go-to-list-";
    public const string CompleteTask = "complete-task";
    public const string StatusPrefix = "set-status-";
    public const string ScheduleToday = "schedule-today";
    public const string MoveToProject = "move-to-project";
    public const string GoToProject = "go-to-project";
    public const string RenameTask = "rename-task";
    public const string DeleteTask = "delete-task";
    public const string Undo = "undo";
    public const string ShowShortcuts = "show-shortcuts";

    /// <summary>The statuses Ctrl+Shift+1 to 4 set, in the order of the sidebar.</summary>
    public static IReadOnlyList<string> StatusNames { get; } = ["Inbox", "Next", "Waiting For", "Someday"];

    public static IReadOnlyList<ShortcutCommand> Commands { get; } = Build();

    private static ShortcutCommand[] Build()
    {
        var commands = new List<ShortcutCommand>
        {
            Command(AddTask, "Add a task", General, true, Ctrl(Key.N)),
            Command(AddProject, "Add a project", General, true, CtrlShift(Key.N)),
            Command(SearchEverything, "Search everything", General, true, Ctrl(Key.K)),
            Command(FindInList, "Find in this list", General, true, Ctrl(Key.F)),
            Command(SaveTask, "Save the open task", General, true, Ctrl(Key.S)),
            Command(SyncNow, "Sync now", General, true, new KeyGesture(Key.F5), Ctrl(Key.R)),
            Command(OpenSettings, "Settings", General, true, Ctrl(Key.OemComma)),
            Command(ShowShortcuts, "Keyboard shortcuts", General, true, new KeyGesture(Key.F1)),
            Command(StepBack, "Close one thing", General, true, new KeyGesture(Key.Escape)),
            Command(NextPane, "Next area (sidebar, list, task)", General, true, new KeyGesture(Key.F6)),
            Command(PreviousPane, "Previous area", General, true, new KeyGesture(Key.F6, KeyModifiers.Shift)),
            Command(GoBack, "Back", GoTo, false, new KeyGesture(Key.Left, KeyModifiers.Alt)),
        };
        for (var number = 1; number <= 9; number++)
            commands.Add(Command(GoToListPrefix + number, $"Go to list {number} in the sidebar", GoTo, true, Ctrl(Key.D0 + number)));
        commands.Add(Command(CompleteTask, "Complete or reopen", Tasks, true, Ctrl(Key.Enter)));
        for (var index = 0; index < StatusNames.Count; index++)
            commands.Add(Command(StatusPrefix + (index + 1), $"Set status to {StatusNames[index]}", Tasks, true, CtrlShift(Key.D1 + index)));
        commands.AddRange(
        [
            Command(ScheduleToday, "Schedule for today", Tasks, true, Ctrl(Key.T)),
            Command(MoveToProject, "Move to a project", Tasks, true, Ctrl(Key.M)),
            Command(GoToProject, "Go to its project", Tasks, true, Ctrl(Key.L)),
            Command(RenameTask, "Rename", Tasks, false, new KeyGesture(Key.F2)),
            Command(DeleteTask, "Delete", Tasks, false, new KeyGesture(Key.Delete)),
            Command(Undo, "Undo, while Undo is showing", Tasks, false, Ctrl(Key.Z)),
        ]);
        return [.. commands];

        static ShortcutCommand Command(string id, string name, string group, bool whileTyping, params KeyGesture[] gestures) =>
            new(id, name, group, gestures, ShortcutScope.MainWindow, whileTyping);
        static KeyGesture Ctrl(Key key) => new(key, KeyModifiers.Control);
        static KeyGesture CtrlShift(Key key) => new(key, KeyModifiers.Control | KeyModifiers.Shift);
    }

    public static ShortcutCommand Get(string id) =>
        Commands.FirstOrDefault(command => command.Id == id) ??
        throw new ArgumentException($"Unknown shortcut command '{id}'.", nameof(id));

    /// <summary>
    /// Finds the command for a key press, or null. Only the exact keys match: Ctrl+Shift+K is not
    /// Ctrl+K, and Ctrl+Alt+N (AltGr on many Windows keyboards) is a typed character, not a shortcut.
    /// </summary>
    public static ShortcutCommand? Match(ShortcutScope scope, Key key, KeyModifiers modifiers) =>
        Commands.FirstOrDefault(command =>
            command.Scope == scope &&
            command.Gestures.Any(gesture => gesture.Key == key && gesture.KeyModifiers == modifiers));

    /// <summary>
    /// Matches a key press, reading number keys by their place on the keyboard: on French and similar
    /// layouts the top row types symbols unless Shift is held, but Ctrl+1 must still mean list 1.
    /// The number pad is not used.
    /// </summary>
    public static ShortcutCommand? Match(ShortcutScope scope, Key key, PhysicalKey physicalKey, KeyModifiers modifiers) =>
        Match(scope, physicalKey switch
        {
            PhysicalKey.Digit0 => Key.D0,
            PhysicalKey.Digit1 => Key.D1,
            PhysicalKey.Digit2 => Key.D2,
            PhysicalKey.Digit3 => Key.D3,
            PhysicalKey.Digit4 => Key.D4,
            PhysicalKey.Digit5 => Key.D5,
            PhysicalKey.Digit6 => Key.D6,
            PhysicalKey.Digit7 => Key.D7,
            PhysicalKey.Digit8 => Key.D8,
            PhysicalKey.Digit9 => Key.D9,
            _ => key,
        }, modifiers);

    /// <summary>The list number (1 to 9) a go-to-list command opens, or null.</summary>
    public static int? ListNumber(string id) =>
        id.StartsWith(GoToListPrefix, StringComparison.Ordinal) ? int.Parse(id[GoToListPrefix.Length..], System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>The status index (0 Inbox, 1 Next, 2 Waiting For, 3 Someday) a set-status command sets, or null.</summary>
    public static int? StatusIndex(string id) =>
        id.StartsWith(StatusPrefix, StringComparison.Ordinal) ? int.Parse(id[StatusPrefix.Length..], System.Globalization.CultureInfo.InvariantCulture) - 1 : null;

    /// <summary>The keys as shown on screen, such as "Ctrl+Shift+1" or "Ctrl+,".</summary>
    public static string Describe(KeyGesture gesture) => string.Join("+", Parts(gesture, spoken: false));

    /// <summary>The keys as a screen reader says them, such as "Control Shift 1".</summary>
    public static string Speak(KeyGesture gesture) => string.Join(" ", Parts(gesture, spoken: true));

    /// <summary>All of a command's keys as shown on screen, such as "F5 or Ctrl+R".</summary>
    public static string Describe(ShortcutCommand command) => string.Join(" or ", command.Gestures.Select(Describe));

    /// <summary>Text for a tooltip: "Sync now (F5)".</summary>
    public static string Tooltip(string label, string id) => $"{label} ({Describe(Get(id).Gesture)})";

    private static IEnumerable<string> Parts(KeyGesture gesture, bool spoken)
    {
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) yield return spoken ? "Control" : "Ctrl";
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) yield return "Shift";
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) yield return "Alt";
        yield return gesture.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(gesture.Key - Key.D0)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Key.OemComma => spoken ? "Comma" : ",",
            Key.Escape => spoken ? "Escape" : "Esc",
            Key.Left => spoken ? "Left arrow" : "Left",
            Key.Delete => "Delete",
            Key.Enter => "Enter",
            _ => gesture.Key.ToString(),
        };
    }

    /// <summary>The written list in docs/keyboard-shortcuts.md. A test fails when the file differs.</summary>
    public static string ToMarkdown()
    {
        var text = new System.Text.StringBuilder();
        text.Append("# Keyboard shortcuts (Desktop)\n\n");
        text.Append("Made from `src/Openza.Tasks.Desktop/Commands/ShortcutCatalog.cs`; do not edit by hand. ");
        text.Append("Press F1 in the app for the same list. Ctrl+1 to Ctrl+9 open the sidebar lists in their order.\n");
        foreach (var group in Commands.Where(command => ListNumber(command.Id) is null or 1).GroupBy(command => command.Group))
        {
            text.Append($"\n## {group.Key}\n\n| Action | Keys | While typing |\n|---|---|---|\n");
            foreach (var command in group)
            {
                var (name, keys) = ListNumber(command.Id) is null
                    ? (command.Name, Describe(command))
                    : ("Go to a sidebar list, in order", "Ctrl+1 to Ctrl+9");
                text.Append($"| {name} | {keys} | {(command.WorksWhileTyping ? "Yes" : "No")} |\n");
            }
        }
        return text.ToString();
    }
}
