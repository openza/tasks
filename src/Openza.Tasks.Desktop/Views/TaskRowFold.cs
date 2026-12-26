using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// Closes finished rows up before the list removes them, so the rows below slide into place.
/// Only rows on screen are touched, and list rows are reused, so each one is put back afterwards
/// or as soon as the list takes it for something else.
/// </summary>
internal sealed class TaskRowFold : IDisposable
{
    internal static TimeSpan Duration { get; set; } = TimeSpan.FromMilliseconds(280);

    /// <summary>A test sets this: Windows build machines have animations turned off.</summary>
    internal Func<bool> MotionWanted { get; set; } = () => SystemMotion.IsEnabled;

    private readonly ListBox _list;
    private readonly HashSet<Control> _folded = [];

    public TaskRowFold(ListBox list)
    {
        _list = list;
        _list.ContainerClearing += (_, e) =>
        {
            if (_folded.Remove(e.Container)) Restore(e.Container);
        };
    }

    public async Task<IDisposable?> FoldAsync(IReadOnlyCollection<string> taskIds)
    {
        if (Duration <= TimeSpan.Zero || taskIds.Count == 0 || !_list.IsEffectivelyVisible || !MotionWanted())
            return this;

        var leaving = new List<Control>();
        // A group whose tasks all leave takes its heading with it.
        Control? heading = null;
        var headingStays = false;
        void CloseGroup()
        {
            if (heading is not null && !headingStays) leaving.Add(heading);
            heading = null;
        }
        var groupLeaves = false;
        foreach (var container in _list.GetRealizedContainers().OrderBy(_list.IndexFromContainer))
        {
            if (container.DataContext is not TaskListEntryViewModel entry) continue;
            if (entry.IsHeader)
            {
                if (groupLeaves) CloseGroup();
                heading = entry.IsGroupExpanded ? container : null;
                headingStays = false;
                groupLeaves = false;
            }
            else if (taskIds.Contains(entry.Task!.Task.Id))
            {
                leaving.Add(container);
                groupLeaves = true;
            }
            else headingStays = true;
        }
        if (groupLeaves) CloseGroup();

        await Task.WhenAll(leaving.Where(_folded.Add).Select(CloseAsync));
        return this;
    }

    public void Dispose()
    {
        foreach (var row in _folded) Restore(row);
        _folded.Clear();
    }

    private async Task CloseAsync(Control row)
    {
        var height = row.Bounds.Height;
        row.ClipToBounds = true;
        row.MinHeight = 0;
        row.IsHitTestVisible = false;
        var animation = new Animation
        {
            Duration = Duration,
            Easing = new CubicEaseInOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                Frame(0, height, 1),
                // The text is gone before the gap has closed, so it is never cut through.
                Frame(0.6, height * 0.4, 0),
                Frame(1, 0, 0),
            },
        };
        using var cancel = new CancellationTokenSource();
        // Animations stop while nothing is drawn; the list must not wait for them.
        await Task.WhenAny(animation.RunAsync(row, cancel.Token), Task.Delay(Duration * 2));
        if (_folded.Contains(row))
        {
            row.Height = 0;
            row.Opacity = 0;
        }
        cancel.Cancel();
    }

    private static KeyFrame Frame(double at, double height, double opacity) => new()
    {
        Cue = new Cue(at),
        Setters = { new Setter(Layoutable.HeightProperty, height), new Setter(Visual.OpacityProperty, opacity) },
    };

    private static void Restore(Control row)
    {
        row.ClearValue(Layoutable.HeightProperty);
        row.ClearValue(Layoutable.MinHeightProperty);
        row.ClearValue(Visual.OpacityProperty);
        row.ClearValue(Visual.ClipToBoundsProperty);
        row.ClearValue(Avalonia.Input.InputElement.IsHitTestVisibleProperty);
    }
}
