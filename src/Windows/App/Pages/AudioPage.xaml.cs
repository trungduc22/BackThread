using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class AudioPage : Page
{
    private readonly DaemonClient daemon;
    private bool updatingMode;

    public AudioPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnOutputModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingMode)
            return;
        if (OutputModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;

        try
        {
            var res = await daemon.CallAsync(DaemonOperations.AudioModeSet, new { mode });
            string warning = res.Str("warning", "");
            if (!string.IsNullOrWhiteSpace(warning) && warning != "—")
            {
                ShowStatus(InfoBarSeverity.Warning, "Audio routing warning", warning);
            }
            else
            {
                ShowStatus(InfoBarSeverity.Success, "Audio mode updated", $"Active output mode: {res.Str("mode", mode)}");
            }
            await RefreshAudioStateOnlyAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Failed to change audio mode", ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        await RefreshAudioStateOnlyAsync();
        await RefreshMixerAsync();
    }

    private async Task RefreshAudioStateOnlyAsync()
    {
        try
        {
            var audio = await daemon.CallAsync(DaemonOperations.AudioState);
            string mode = audio.Str("mode", "Both");
            SelectMode(mode);

            string device = audio.Str("deviceName", "Default Windows Endpoint");
            string signal = audio.Str("captureSignalStatus", "Idle");
            CaptureEndpointText.Text = $"Endpoint: {device}";
            CaptureSignalText.Text = $"Capture signal: {signal}";
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Unable to read audio state", ex.Message);
        }
    }

    private async Task RefreshMixerAsync()
    {
        try
        {
            var mixer = await daemon.CallAsync(DaemonOperations.AudioMixerList);
            MixerListPanel.Children.Clear();
            var sessions = mixer.Items("sessions").ToArray();
            if (sessions.Length == 0)
            {
                MixerListPanel.Children.Add(new TextBlock
                {
                    Text = "No active Windows audio sessions.",
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });
                return;
            }

            foreach (var s in sessions)
            {
                int pid = (int)(s.Num("processId") ?? 0);
                double vol = (s.Num("volumeScalar") ?? 1.0) * 100.0;
                bool muted = s.Bool("muted");
                string name = s.Str("displayName", s.Str("processName", $"PID {pid}"));

                var row = new Grid { ColumnSpacing = 14 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = Math.Clamp(vol, 0, 100),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var muteToggle = new ToggleSwitch
                {
                    IsOn = !muted,
                    OnContent = "Active",
                    OffContent = "Muted",
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center
                };

                slider.ValueChanged += async (_, args) =>
                {
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new { processId = pid, volume = (float)(args.NewValue / 100.0) }); }
                    catch { }
                };
                muteToggle.Toggled += async (_, _) =>
                {
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new { processId = pid, muted = !muteToggle.IsOn }); }
                    catch { }
                };

                Grid.SetColumn(label, 0);
                Grid.SetColumn(slider, 1);
                Grid.SetColumn(muteToggle, 2);
                row.Children.Add(label);
                row.Children.Add(slider);
                row.Children.Add(muteToggle);
                MixerListPanel.Children.Add(row);
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Warning, "Audio mixer unavailable", ex.Message);
        }
    }

    private void SelectMode(string mode)
    {
        updatingMode = true;
        try
        {
            foreach (object item in OutputModeCombo.Items)
            {
                if (item is ComboBoxItem cbi &&
                    cbi.Tag is string tag &&
                    string.Equals(tag, mode, StringComparison.OrdinalIgnoreCase))
                {
                    OutputModeCombo.SelectedItem = cbi;
                    return;
                }
            }
        }
        finally
        {
            updatingMode = false;
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
