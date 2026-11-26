using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class AudioPage : Page
{
    private readonly DaemonClient daemon;
    private bool updatingMode;
    private bool updatingSync;

    public AudioPage(DaemonClient daemon, LocalizationService localization)
    {
        this.daemon = daemon;
        InitializeComponent();
        MultiPeerContent.Content = new PeerMixerPanel(daemon, localization, editing: true);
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
            var res = await daemon.CallAsync(DaemonOperations.AudioModeSet, new AudioModeRequest(mode));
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
        await RefreshAdaptiveSyncAsync();
        await RefreshMixerAsync();
    }

    private async void OnAdaptiveSyncToggled(object sender, RoutedEventArgs e)
    {
        if (updatingSync)
            return;
        bool enabled = AdaptiveSyncToggle.IsOn;
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSyncSet, new AudioSyncRequest(enabled));
            ApplyAdaptiveSyncSnapshot(snap);
            ShowStatus(
                enabled ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                enabled ? "Adaptive Audio Sync enabled" : "Adaptive Audio Sync disabled",
                snap.Str("statusSummary", enabled ? "Calibrating active outputs…" : "Returned to ordinary low-latency audio."));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Failed to toggle Adaptive Audio Sync", ex.Message);
            await RefreshAdaptiveSyncAsync();
        }
    }

    private async Task RefreshAdaptiveSyncAsync()
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSyncStatus);
            ApplyAdaptiveSyncSnapshot(snap);
        }
        catch
        {
            AdaptiveSyncStatusText.Text = "Status: Daemon unavailable";
        }
    }

    private void ApplyAdaptiveSyncSnapshot(System.Text.Json.JsonElement snap)
    {
        updatingSync = true;
        try
        {
            bool enabled = snap.Bool("enabled");
            AdaptiveSyncToggle.IsOn = enabled;
            if (enabled) AdaptiveSyncExpander.IsExpanded = true;

            string status = snap.Str("status", enabled ? "Calibrating" : "Disabled");
            string summary = snap.Str("statusSummary", "—");
            double targetMs = snap.Num("targetGroupLatencyMs") ?? 0;
            AdaptiveSyncStatusText.Text = $"Status: {status} — {summary}";
            AdaptiveSyncTargetText.Text = enabled && targetMs > 0
                ? $"Common target latency: {targetMs:0.0} ms (slowest active delay-capable output)"
                : "Common target latency: — (low-latency mode)";

            AdaptiveSyncDevicesPanel.Children.Clear();
            var devices = snap.Items("devices").ToArray();
            if (devices.Length == 0)
            {
                AdaptiveSyncDevicesPanel.Children.Add(new TextBlock
                {
                    Text = "No active audio outputs detected.",
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });
                return;
            }

            foreach (var d in devices)
            {
                string devId = d.Str("deviceId", "");
                string name = d.Str("displayName", devId);
                string route = d.Str("route", "Wi-Fi");
                string devStatus = d.Str("status", "—");
                string detail = d.Str("detail", "");
                double estMs = d.Num("estimatedOutputLatencyMs") ?? 0;
                double addMs = d.Num("appliedAdditionalDelayMs") ?? 0;
                double calMs = d.Num("manualCalibrationMs") ?? 0;

                var card = new StackPanel { Spacing = 4 };
                card.Children.Add(new TextBlock
                {
                    Text = $"{name} ({route}) · {devStatus}",
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                    TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock
                {
                    Text = $"Estimated: {estMs:0.0} ms · Applied delay: +{addMs:0.0} ms · {detail}",
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                    TextWrapping = TextWrapping.Wrap
                });

                var calRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var calBox = new NumberBox
                {
                    Header = "Manual calibration offset (ms)",
                    Minimum = -150,
                    Maximum = 300,
                    Value = Math.Clamp(calMs, -150, 300),
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                    SmallChange = 5,
                    Width = 220
                };
                var applyBtn = new Button { Content = "Apply", VerticalAlignment = VerticalAlignment.Bottom };
                applyBtn.Click += async (_, _) =>
                {
                    try
                    {
                        double offset = double.IsNaN(calBox.Value) ? 0 : calBox.Value;
                        var updated = await daemon.CallAsync(DaemonOperations.AudioSyncCalibrate, new AudioCalibrationRequest(devId, route, offset));
                        ApplyAdaptiveSyncSnapshot(updated);
                        ShowStatus(InfoBarSeverity.Success, "Calibration saved", $"Saved {offset:+0;-0;0} ms offset for {name} ({route}).");
                    }
                    catch (Exception ex)
                    {
                        ShowStatus(InfoBarSeverity.Error, "Calibration failed", ex.Message);
                    }
                };
                calRow.Children.Add(calBox);
                calRow.Children.Add(applyBtn);
                card.Children.Add(calRow);
                AdaptiveSyncDevicesPanel.Children.Add(card);
            }
        }
        finally
        {
            updatingSync = false;
        }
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

                var row = new StackPanel { Spacing = 4 };
                var top = new Grid { ColumnSpacing = 12 };
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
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
                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = Math.Clamp(vol, 0, 100),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };

                slider.ValueChanged += async (_, args) =>
                {
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new AudioMixerRequest(pid, Volume: (float)(args.NewValue / 100.0))); }
                    catch { }
                };
                muteToggle.Toggled += async (_, _) =>
                {
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new AudioMixerRequest(pid, Muted: !muteToggle.IsOn)); }
                    catch { }
                };

                Grid.SetColumn(label, 0);
                Grid.SetColumn(muteToggle, 1);
                top.Children.Add(label);
                top.Children.Add(muteToggle);
                row.Children.Add(top);
                row.Children.Add(slider);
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
