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
        foreach (var key in new[] { Key.N, Key.K, Key.F, Key.S })
            Assert.Null(ShortcutCatalog.Match(ShortcutScope.MainWindow, key, modifiers));
    }

    [Fact]
    public void Plain_escape_steps_back() =>
        Assert.Equal(ShortcutCatalog.StepBack, ShortcutCatalog.Match(ShortcutScope.MainWindow, Key.Escape, KeyModifiers.None)?.Id);
}
