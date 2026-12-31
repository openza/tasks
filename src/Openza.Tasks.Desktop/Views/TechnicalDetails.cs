using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Openza.Tasks.Desktop.Views;

/// <summary>"Show details" under a plain message. Takes no room when there is nothing more to show.</summary>
public sealed class TechnicalDetails : StackPanel
{
    public static readonly StyledProperty<string?> DetailsProperty = AvaloniaProperty.Register<TechnicalDetails, string?>(nameof(Details));

    private readonly Button _toggle = new() { HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0, 2), FontSize = 12 };
    private readonly SelectableTextBlock _text = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };

    public TechnicalDetails()
    {
        Spacing = 4;
        IsVisible = false;
        _toggle.Classes.Add("quiet");
        _toggle.Click += (_, _) => Show(!_text.IsVisible);
        Children.Add(_toggle);
        Children.Add(_text);
        Show(false);
    }

    public string? Details { get => GetValue(DetailsProperty); set => SetValue(DetailsProperty, value); }

    private void Show(bool open)
    {
        _text.IsVisible = open;
        _toggle.Content = open ? "Hide details" : "Show details";
        AutomationProperties.SetName(_toggle, (string)_toggle.Content);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != DetailsProperty) return;
        _text.Text = Details;
        IsVisible = !string.IsNullOrWhiteSpace(Details);
        Show(false);
    }
}
