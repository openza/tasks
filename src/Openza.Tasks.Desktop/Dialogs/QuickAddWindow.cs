using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Openza.Tasks.Desktop.Dialogs;

/// <summary>
/// Quick add: one line over whatever app is in front. Enter adds the task to the Inbox and closes; Escape,
/// or clicking elsewhere, closes. Made once and kept hidden, so it opens at once (Deependra, 2026-12-25:
/// he types just the task and sorts it later, so there are no dates, projects or labels here).
/// </summary>
public sealed class QuickAddWindow : Window
{
    private readonly Func<string, Task<bool>> _add;
    private readonly TextBox _title;
    private bool _adding;

    public QuickAddWindow(Func<string, Task<bool>> add)
    {
        _add = add;
        Title = "Quick add";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        CornerRadius = new CornerRadius(8);

        _title = new TextBox
        {
            PlaceholderText = "New task",
            FontSize = 16,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_title, "New task for the Inbox");
        Content = new Border { Padding = new Thickness(16), Child = _title };

        _title.KeyDown += OnTitleKeyDown;
        Deactivated += (_, _) => HideBox();
        Closing += (_, e) =>
        {
            // Kept for next time; the app closes it for real when it quits.
            if (!_quitting) { e.Cancel = true; HideBox(); }
        };
    }

    private bool _quitting;

    /// <summary>Lets the window close for good when Openza quits.</summary>
    public void CloseForGood()
    {
        _quitting = true;
        Close();
    }

    /// <summary>Shows the box near the top of the screen with the cursor in it.</summary>
    public void ShowBox()
    {
        ShowBox(string.Empty);
    }

    private void ShowBox(string text)
    {
        _title.Text = text;
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is { } screen)
        {
            var area = screen.WorkingArea;
            var width = (int)(Width * screen.Scaling);
            Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y + area.Height / 5);
        }
        Show();
        Activate();
        _title.Focus();
        _title.CaretIndex = _title.Text?.Length ?? 0;
        // Again once Windows has brought the box to the front.
        Dispatcher.UIThread.Post(() => { _title.Focus(); _title.CaretIndex = _title.Text?.Length ?? 0; }, DispatcherPriority.Input);
    }

    private void HideBox()
    {
        if (!_adding) Hide();
    }

    private async void OnTitleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            HideBox();
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var text = _title.Text?.Trim() ?? string.Empty;
            if (text.Length == 0 || _adding) return;
            _adding = true;
            try
            {
                // Hide first, so the person is back in their app at once; the task is saved meanwhile.
                Hide();
                // If it could not be saved, bring the box back with the text, so nothing typed is lost.
                if (!await _add(text))
                {
                    // Let the window finish hiding (and losing focus) before it comes back.
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    ShowBox(text);
                }
            }
            finally { _adding = false; }
        }
    }
}
