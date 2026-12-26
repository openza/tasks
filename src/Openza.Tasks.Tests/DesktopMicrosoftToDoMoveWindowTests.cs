using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>Shows the To Do bring-in screen with made-up lists. Set OPENZA_TODO_MOVE_SCREENSHOT_DIR to save pictures of it.</summary>
[Collection(nameof(EditorTestCollection))]
public sealed class DesktopMicrosoftToDoMoveWindowTests(EditorTestSession fixture)
{
    [Fact]
    public Task Unticked_lists_are_left_out() => fixture.Session.Dispatch(async () =>
    {
        IReadOnlyList<MicrosoftToDoListChoice> sent = [];
        var lists = new[] { "Tasks", "Groceries", "Work", "Old trip" }
            .Select(name => new ProjectItem { Id = name, Name = name }).ToArray();
        var options = new MicrosoftToDoMoveOptions("account", lists, [new SpaceItem { Id = "space", Name = "Personal" }], [],
            new Dictionary<string, MicrosoftToDoListDestination?> { ["Old trip"] = null }, "space");
        var window = new MicrosoftToDoMoveWindow(options, (_, choices, _) =>
        {
            sent = choices;
            return Task.FromResult("Done");
        });
        window.Show();
        try
        {
            window.UpdateLayout();
            var ticks = window.GetVisualDescendants().OfType<CheckBox>().ToArray();
            var start = window.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("accent"));
            // A list left out last time stays unticked.
            Assert.Equal([true, true, true, false], ticks.Select(tick => tick.IsChecked == true));
            Assert.Equal("Add open tasks from 3 lists", start.Content);
            Save(window, "bring-in-opened.png");

            foreach (var tick in ticks) tick.IsChecked = false;
            Assert.False(start.IsEnabled);
            ticks[0].IsChecked = true;
            Assert.Equal("Add open tasks from 1 list", start.Content);
            ticks[1].IsChecked = ticks[2].IsChecked = true;
            window.UpdateLayout();
            Save(window, "bring-in-unticked.png");

            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Yield();
            Assert.Equal(["space", "space", "space", null], sent.Select(choice => choice.SpaceId));
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task Unticking_every_list_saves_that_when_one_was_linked_before() => fixture.Session.Dispatch(() =>
    {
        var options = new MicrosoftToDoMoveOptions("account", [new ProjectItem { Id = "Work", Name = "Work" }],
            [new SpaceItem { Id = "space", Name = "Personal" }], [],
            new Dictionary<string, MicrosoftToDoListDestination?> { ["Work"] = new("Work", "space", "gone") }, "space");
        var window = new MicrosoftToDoMoveWindow(options, (_, _, _) => Task.FromResult("Done"));
        window.Show();
        try
        {
            window.UpdateLayout();
            var start = window.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("accent"));
            window.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = false;
            Assert.True(start.IsEnabled);
            Assert.Equal("Save without these lists", start.Content);
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None);

    private static void Save(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("OPENZA_TODO_MOVE_SCREENSHOT_DIR") is not { Length: > 0 } output) return;
        Directory.CreateDirectory(output);
        frame.Save(Path.Combine(output, name), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
