using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Openza.Tasks.Desktop.Views;

/// <summary>Shared behaviour of the label boxes that suggest labels as you type.</summary>
internal static class LabelSuggestionBox
{
    /// <summary>
    /// Opens the box's suggestions when its text field is clicked. The box also opens them
    /// when it gets focus, but after a suggestion is picked it keeps focus, so without this
    /// a second click would not show the list again. Presses on the list itself are left alone.
    /// </summary>
    public static void OpenSuggestionsOnClick(AutoCompleteBox box) =>
        box.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<ListBox>(includeSelf: true) is null)
            {
                box.IsDropDownOpen = true;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
}
