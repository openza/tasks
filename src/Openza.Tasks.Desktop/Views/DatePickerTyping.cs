using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Openza.Tasks.Desktop.Views;

/// <summary>Lets a date be typed even when a click opened the date box's calendar.</summary>
internal static class DatePickerTyping
{
    /// <summary>
    /// A click on the calendar icon at the right of a date box opens the calendar, and the
    /// calendar takes the keyboard. A date typed then was dropped without a word, and Enter
    /// only closed the calendar, so the box stayed empty. Typing now closes the calendar and
    /// goes into the box, where Enter sets the date as usual.
    /// </summary>
    public static void TypeIntoBoxWhenCalendarIsOpen(CalendarDatePicker picker) =>
        picker.AddHandler(InputElement.TextInputEvent, (_, e) =>
        {
            if (!picker.IsDropDownOpen || string.IsNullOrWhiteSpace(e.Text) ||
                picker.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is not { } box ||
                ReferenceEquals(e.Source, box))
            {
                return;
            }

            picker.IsDropDownOpen = false;
            box.Focus();
            box.Text = e.Text;
            box.CaretIndex = box.Text.Length;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
}
