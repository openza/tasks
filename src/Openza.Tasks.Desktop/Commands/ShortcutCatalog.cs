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
/// <param name="Gesture">The exact keys. Extra modifiers do not match.</param>
/// <param name="Scope">Where it can be pressed.</param>
/// <param name="WorksWhileTyping">Whether it also works with the cursor in a text box.</param>
public sealed record ShortcutCommand(
    string Id,
    string Name,
    string Group,
    KeyGesture Gesture,
    ShortcutScope Scope,
    bool WorksWhileTyping);

/// <summary>
/// The single list of keyboard shortcuts. The window's key handling, and later menu hints,
/// spoken hints and the shortcuts page, read from here so they cannot disagree.
/// </summary>
public static class ShortcutCatalog
{
    public const string SearchEverything = "search-everything";
    public const string AddTask = "add-task";
    public const string FindInList = "find-in-list";
    public const string SaveTask = "save-task";
    public const string StepBack = "step-back";

    public static IReadOnlyList<ShortcutCommand> Commands { get; } =
    [
        new(AddTask, "Add a task", "General", new KeyGesture(Key.N, KeyModifiers.Control), ShortcutScope.MainWindow, true),
        new(SearchEverything, "Search everything", "General", new KeyGesture(Key.K, KeyModifiers.Control), ShortcutScope.MainWindow, true),
        new(FindInList, "Find in this list", "General", new KeyGesture(Key.F, KeyModifiers.Control), ShortcutScope.MainWindow, true),
        new(SaveTask, "Save the open task", "General", new KeyGesture(Key.S, KeyModifiers.Control), ShortcutScope.MainWindow, true),
        new(StepBack, "Close or go back", "General", new KeyGesture(Key.Escape), ShortcutScope.MainWindow, true),
    ];

    public static ShortcutCommand Get(string id) =>
        Commands.FirstOrDefault(command => command.Id == id) ??
        throw new ArgumentException($"Unknown shortcut command '{id}'.", nameof(id));

    /// <summary>
    /// Finds the command for a key press, or null. Only the exact keys match: Ctrl+Shift+N is not
    /// Ctrl+N, and Ctrl+Alt+N (AltGr on many Windows keyboards) is a typed character, not a shortcut.
    /// </summary>
    public static ShortcutCommand? Match(ShortcutScope scope, Key key, KeyModifiers modifiers) =>
        Commands.FirstOrDefault(command =>
            command.Scope == scope &&
            command.Gesture.Key == key &&
            command.Gesture.KeyModifiers == modifiers);
}
