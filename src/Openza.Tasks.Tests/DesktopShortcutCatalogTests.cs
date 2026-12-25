using Avalonia.Input;
using Openza.Tasks.Desktop.Commands;

namespace Openza.Tasks.Tests;

public sealed class DesktopShortcutCatalogTests
{
    [Fact]
    public void Ids_are_unique()
    {
        var ids = ShortcutCatalog.Commands.Select(command => command.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void No_two_commands_share_keys_in_the_same_place()
    {
        var clashes = ShortcutCatalog.Commands
            .GroupBy(command => (command.Scope, command.Gesture.Key, command.Gesture.KeyModifiers))
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(", ", group.Select(command => command.Id)));
        Assert.Empty(clashes);
    }

    [Fact]
    public void Every_command_has_a_name_and_group()
    {
        Assert.All(ShortcutCatalog.Commands, command =>
        {
            Assert.False(string.IsNullOrWhiteSpace(command.Name));
            Assert.False(string.IsNullOrWhiteSpace(command.Group));
        });
    }

    [Theory]
    [InlineData(Key.N, ShortcutCatalog.AddTask)]
    [InlineData(Key.K, ShortcutCatalog.SearchEverything)]
    [InlineData(Key.F, ShortcutCatalog.FindInList)]
    [InlineData(Key.S, ShortcutCatalog.SaveTask)]
    public void Exact_keys_match(Key key, string id) =>
        Assert.Equal(id, ShortcutCatalog.Match(ShortcutScope.MainWindow, key, KeyModifiers.Control)?.Id);

    [Theory]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Meta)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Alt)]
    [InlineData(KeyModifiers.None)]
    public void Extra_or_missing_modifiers_do_not_match(KeyModifiers modifiers)
    {
        foreach (var (key, id) in new[] { (Key.N, ShortcutCatalog.AddTask), (Key.K, ShortcutCatalog.SearchEverything),
                     (Key.F, ShortcutCatalog.FindInList), (Key.S, ShortcutCatalog.SaveTask) })
            Assert.NotEqual(id, ShortcutCatalog.Match(ShortcutScope.MainWindow, key, modifiers)?.Id);
    }

    [Fact]
    public void Plain_escape_steps_back() =>
        Assert.Equal(ShortcutCatalog.StepBack, ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.Escape, KeyModifiers.None)?.Id);
}

public sealed class DesktopShortcutKeyMapCatalogTests
{
    [Theory]
    [InlineData(Key.N, KeyModifiers.Control | KeyModifiers.Shift, ShortcutCatalog.AddProject)]
    [InlineData(Key.F5, KeyModifiers.None, ShortcutCatalog.SyncNow)]
    [InlineData(Key.R, KeyModifiers.Control, ShortcutCatalog.SyncNow)]
    [InlineData(Key.OemComma, KeyModifiers.Control, ShortcutCatalog.OpenSettings)]
    [InlineData(Key.F6, KeyModifiers.None, ShortcutCatalog.NextPane)]
    [InlineData(Key.F6, KeyModifiers.Shift, ShortcutCatalog.PreviousPane)]
    [InlineData(Key.Left, KeyModifiers.Alt, ShortcutCatalog.GoBack)]
    [InlineData(Key.Enter, KeyModifiers.Control, ShortcutCatalog.CompleteTask)]
    [InlineData(Key.T, KeyModifiers.Control, ShortcutCatalog.ScheduleToday)]
    [InlineData(Key.M, KeyModifiers.Control, ShortcutCatalog.MoveToProject)]
    [InlineData(Key.L, KeyModifiers.Control, ShortcutCatalog.GoToProject)]
    [InlineData(Key.F2, KeyModifiers.None, ShortcutCatalog.RenameTask)]
    [InlineData(Key.Delete, KeyModifiers.None, ShortcutCatalog.DeleteTask)]
    [InlineData(Key.Z, KeyModifiers.Control, ShortcutCatalog.Undo)]
    public void Agreed_keys_match(Key key, KeyModifiers modifiers, string id) =>
        Assert.Equal(id, ShortcutCatalog.Match(ShortcutScope.MainWindow, key, modifiers)?.Id);

    [Fact]
    public void Numbers_go_to_lists_and_set_statuses_by_their_place_on_the_keyboard()
    {
        for (var number = 1; number <= 9; number++)
        {
            // A French keyboard reports a symbol for the top row, but the key's place is still the number.
            var list = ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.Oem7, PhysicalKey.Digit0 + number, KeyModifiers.Control);
            Assert.Equal(number, ShortcutCatalog.ListNumber(list!.Id));
        }
        for (var number = 1; number <= 4; number++)
        {
            var status = ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.Oem7, PhysicalKey.Digit0 + number,
                KeyModifiers.Control | KeyModifiers.Shift);
            Assert.Equal(number - 1, ShortcutCatalog.StatusIndex(status!.Id));
        }
        Assert.Null(ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.D5, PhysicalKey.Digit5, KeyModifiers.Control | KeyModifiers.Shift));
        Assert.Null(ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.NumPad1, PhysicalKey.NumPad1, KeyModifiers.Control));
    }

    [Fact]
    public void Keys_that_clash_with_typing_or_the_system_are_never_used()
    {
        var gestures = ShortcutCatalog.Commands.SelectMany(command => command.Gestures).ToArray();
        Assert.DoesNotContain(gestures, gesture => gesture.KeyModifiers.HasFlag(KeyModifiers.Control) && gesture.KeyModifiers.HasFlag(KeyModifiers.Alt));
        Assert.DoesNotContain(gestures, gesture => gesture.Key == Key.Space || gesture.Key == Key.Insert || gesture.Key == Key.F10);
        Assert.DoesNotContain(gestures, gesture => gesture.Key == Key.D && gesture.KeyModifiers == KeyModifiers.Control);
        // No single letters or digits without a modifier.
        Assert.DoesNotContain(gestures, gesture => gesture.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift &&
            (gesture.Key is >= Key.A and <= Key.Z || gesture.Key is >= Key.D0 and <= Key.D9));
    }

    [Theory]
    [InlineData(Key.D1, KeyModifiers.Control | KeyModifiers.Shift, "Ctrl+Shift+1", "Control Shift 1")]
    [InlineData(Key.OemComma, KeyModifiers.Control, "Ctrl+,", "Control Comma")]
    [InlineData(Key.Left, KeyModifiers.Alt, "Alt+Left", "Alt Left arrow")]
    [InlineData(Key.F5, KeyModifiers.None, "F5", "F5")]
    public void Keys_are_shown_and_spoken_plainly(Key key, KeyModifiers modifiers, string shown, string spoken)
    {
        Assert.Equal(shown, ShortcutCatalog.Describe(new KeyGesture(key, modifiers)));
        Assert.Equal(spoken, ShortcutCatalog.Speak(new KeyGesture(key, modifiers)));
    }
}

public sealed class DesktopShortcutDocsTests
{
    [Fact]
    public void Written_list_matches_the_catalogue()
    {
        var path = Path.Combine(RepoRoot(), "docs", "keyboard-shortcuts.md");
        var expected = ShortcutCatalog.ToMarkdown();
        if (Environment.GetEnvironmentVariable("OPENZA_UPDATE_SHORTCUT_DOCS") == "1")
            File.WriteAllText(path, expected);
        Assert.True(File.Exists(path), "docs/keyboard-shortcuts.md is missing; run with OPENZA_UPDATE_SHORTCUT_DOCS=1.");
        Assert.Equal(expected, File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Openza.Tasks.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
