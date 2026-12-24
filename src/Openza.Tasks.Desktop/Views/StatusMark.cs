using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The Ring mark for a task status: a ring with a dot (Inbox), a bolt (Next), a half
/// (Waiting For), a dashed ring (Someday), an empty ring (no status), or a filled ring
/// with a tick (Completed). The shapes are drawn on a 22 by 22 grid and scaled to fit.
/// </summary>
public class StatusMark : Control
{
    public static readonly StyledProperty<TaskItemStatus> StatusProperty =
        AvaloniaProperty.Register<StatusMark, TaskItemStatus>(nameof(Status));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<StatusMark, IBrush?>(nameof(Foreground), Brushes.Black);
    public static readonly StyledProperty<IBrush?> TickBrushProperty =
        AvaloniaProperty.Register<StatusMark, IBrush?>(nameof(TickBrush), Brushes.White);
    public static readonly StyledProperty<bool> ShowsTickHintProperty =
        AvaloniaProperty.Register<StatusMark, bool>(nameof(ShowsTickHint));

    private const double Grid = 22;
    private const double Stroke = 1.7;
    private static readonly Point Centre = new(11, 11);
    private static readonly Geometry Bolt = Geometry.Parse("M12.6,5.6 L7.8,11.7 H10.5 L9.4,16.4 L14.2,10.3 H11.5 Z");
    private static readonly Geometry Half = Geometry.Parse("M11,5.6 A5.4,5.4 0 0 0 11,16.4 Z");
    private static readonly Geometry Tick = Geometry.Parse("M7.85,11.21 L9.95,13.31 L14.15,8.9");

    static StatusMark()
    {
        AffectsRender<StatusMark>(StatusProperty, ForegroundProperty, TickBrushProperty, ShowsTickHintProperty);
    }

    public StatusMark()
    {
        Width = 20;
        Height = 20;
    }

    /// <summary>The status to show. Completed and Cancelled show the filled ring with a tick.</summary>
    public TaskItemStatus Status
    {
        get => GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>The tick's colour inside a completed ring.</summary>
    public IBrush? TickBrush
    {
        get => GetValue(TickBrushProperty);
        set => SetValue(TickBrushProperty, value);
    }

    /// <summary>Shows a faint mark with a tick, so it is clear what pressing will do.</summary>
    public bool ShowsTickHint
    {
        get => GetValue(ShowsTickHintProperty);
        set => SetValue(ShowsTickHintProperty, value);
    }

    public static bool IsDone(TaskItemStatus status) => status is TaskItemStatus.Completed or TaskItemStatus.Cancelled;

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0 || Foreground is not { } foreground) return;
        var scale = size / Grid;
        var offset = new Point((Bounds.Width - size) / 2, (Bounds.Height - size) / 2);
        using var transform = context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset.X, offset.Y));

        if (IsDone(Status))
        {
            context.DrawEllipse(foreground, null, Centre, 9.85, 9.85);
            context.DrawGeometry(null, new Pen(TickBrush, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Tick);
            return;
        }

        if (ShowsTickHint)
        {
            using (context.PushOpacity(0.25)) DrawStatus(context, foreground);
            context.DrawGeometry(null, new Pen(foreground, 1.54, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Tick);
            return;
        }

        DrawStatus(context, foreground);
    }

    private void DrawStatus(DrawingContext context, IBrush foreground)
    {
        var ring = Status == TaskItemStatus.Someday
            ? new Pen(foreground, Stroke, new DashStyle([3.2 / Stroke, 3.08 / Stroke], 0))
            : new Pen(foreground, Stroke);
        context.DrawEllipse(null, ring, Centre, 9, 9);
        switch (Status)
        {
            case TaskItemStatus.Inbox:
                context.DrawEllipse(foreground, null, Centre, 2.6, 2.6);
                break;
            case TaskItemStatus.Next:
                context.DrawGeometry(foreground, null, Bolt);
                break;
            case TaskItemStatus.Waiting:
                context.DrawGeometry(foreground, null, Half);
                break;
        }
    }
}
