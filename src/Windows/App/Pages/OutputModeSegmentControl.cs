using BackThread.App.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BackThread.App.Pages;

internal sealed partial class OutputModeSegmentControl : UserControl
{
    private readonly Button phoneButton;
    private readonly Button bothButton;
    private readonly Button pcButton;
    private string currentMode = "Both";
    private bool suppressEvents;

    public event EventHandler<string>? ModeSelected;

    public OutputModeSegmentControl(LocalizationService text)
    {
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Background = ResBrush("NskSurfaceCardBrush"),
            BorderBrush = ResBrush("NskStrokeCardBrush")
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4
        };

        phoneButton = MakeSegment(text.T("audio.mode.phone"), "PhoneOnly");
        bothButton = MakeSegment(text.T("audio.mode.both"), "Both");
        pcButton = MakeSegment(text.T("audio.mode.pc"), "PcOnly");

        panel.Children.Add(phoneButton);
        panel.Children.Add(bothButton);
        panel.Children.Add(pcButton);
        frame.Child = panel;
        Content = frame;
        SetSelectedMode("Both");
    }

    public void SetSelectedMode(string mode)
    {
        suppressEvents = true;
        try
        {
            currentMode = NormalizeMode(mode);
            ApplyVisual(phoneButton, currentMode == "PhoneOnly");
            ApplyVisual(bothButton, currentMode == "Both");
            ApplyVisual(pcButton, currentMode == "PcOnly");
        }
        finally
        {
            suppressEvents = false;
        }
    }

    private Button MakeSegment(string label, string modeTag)
    {
        var btn = new Button
        {
            Content = label,
            Tag = modeTag,
            MinWidth = 0,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1)
        };
        btn.Click += (_, _) =>
        {
            if (suppressEvents) return;
            SetSelectedMode(modeTag);
            ModeSelected?.Invoke(this, modeTag);
        };
        return btn;
    }

    private static void ApplyVisual(Button btn, bool active)
    {
        btn.Background = active ? ResBrush("NskAccentSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.BorderBrush = active ? ResBrush("NskAccentDefaultBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.Foreground = active ? ResBrush("NskTextPrimaryBrush") : ResBrush("NskTextSecondaryBrush");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static string NormalizeMode(string mode) =>
        mode.Equals("PhoneOnly", StringComparison.OrdinalIgnoreCase) ? "PhoneOnly" :
        mode.Equals("PcOnly", StringComparison.OrdinalIgnoreCase) ? "PcOnly" :
        "Both";

    private static Brush ResBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) && val is Brush b
            ? b
            : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
}
