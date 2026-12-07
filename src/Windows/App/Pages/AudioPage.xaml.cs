using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class AudioPage : Page
{
    private readonly DaemonClient daemon;
    private readonly LocalizationService text;
    private readonly OutputModeSegmentControl outputBar;
    private readonly DispatcherTimer syncTimer;
    private bool updatingSync;
    private bool interactingWithSlider;
    private string currentMode = "Both";

    public AudioPage(DaemonClient daemon, LocalizationService localization)
    {
        this.daemon = daemon;
        this.text = localization;
        InitializeComponent();

        PageLayout.Title = localization.T("audio.title");
        PageLayout.Subtitle = localization.T("audio.subtitle");
        RefreshButton.Content = localization.T("common.refresh");
        OutputSectionTitle.Text = localization.T("audio.mode.header");
        OutputModeTitle.Text = L("Route Windows audio to", "Phát âm thanh Windows tới");
        OutputModeDesc.Text = localization.T("audio.mode.desc");
        SyncSectionTitle.Text = localization.T("audio.sync.title");
        SyncTitleText.Text = localization.T("audio.sync.title");
        SyncSubtitleText.Text = localization.T("audio.sync.subtitle");
        SyncBeepButton.Content = localization.T("audio.sync.test_beep");
        MixerSectionTitle.Text = L("Per-app volume mixer", "Âm lượng từng ứng dụng");
        MixerExpander.Header = L("Windows audio sessions", "Ứng dụng đang phát trên Windows");
        MultiPeerExpander.Header = L("Multi-PC audio", "Âm thanh đa PC");

        outputBar = new OutputModeSegmentControl(localization);
        outputBar.ModeSelected += OnOutputModeSelected;
        OutputModeBarHost.Content = outputBar;

        MultiPeerContent.Content = new PeerMixerPanel(daemon, localization, editing: true);

        syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        syncTimer.Tick += async (_, _) =>
        {
            if (!interactingWithSlider && AdaptiveSyncToggle.IsOn)
                await RefreshAdaptiveSyncAsync();
        };

        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            if (AdaptiveSyncToggle.IsOn)
                syncTimer.Start();
        };
        Unloaded += (_, _) => syncTimer.Stop();
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnOutputModeSelected(object? sender, string mode)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.AudioModeSet, new AudioModeRequest(mode));
            string warning = res.Str("warning", "");
            if (!string.IsNullOrWhiteSpace(warning) && warning != "—")
            {
                ShowStatus(InfoBarSeverity.Warning, L("Audio routing warning", "Lưu ý đầu ra âm thanh"), warning);
            }
            else
            {
                ShowStatus(InfoBarSeverity.Success, L("Audio mode updated", "Đã đổi chế độ đầu ra"),
                    L($"Active mode: {res.Str("mode", mode)}", $"Chế độ hiện tại: {LocalizedModeName(res.Str("mode", mode))}"));
            }
            await RefreshAudioStateOnlyAsync();
            await RefreshAdaptiveSyncAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Failed to change audio mode", "Không thể đổi chế độ âm thanh"), ex.Message);
        }
    }

    private string LocalizedModeName(string mode) =>
        mode.Equals("PhoneOnly", StringComparison.OrdinalIgnoreCase) ? text.T("audio.mode.phone") :
        mode.Equals("PcOnly", StringComparison.OrdinalIgnoreCase) ? text.T("audio.mode.pc") :
        text.T("audio.mode.both");

    private async Task RefreshAsync()
    {
        await RefreshAudioStateOnlyAsync();
        await RefreshAdaptiveSyncAsync();
        await RefreshMixerAsync();
    }

    private async void OnSyncBeepClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await daemon.CallAsync(DaemonOperations.AudioSyncBeep);
            ShowStatus(InfoBarSeverity.Informational, text.T("audio.sync.title"), text.T("audio.sync.beep_started"));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Calibration beep failed", "Không thể phát tiếng thử đồng bộ"), ex.Message);
        }
    }

    private async void OnAdaptiveSyncToggled(object sender, RoutedEventArgs e)
    {
        if (updatingSync)
            return;
        bool enabled = AdaptiveSyncToggle.IsOn;
        if (enabled) syncTimer.Start();
        else syncTimer.Stop();

        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSyncSet, new AudioSyncRequest(enabled));
            ApplyAdaptiveSyncSnapshot(snap);
            ShowStatus(
                enabled ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                enabled ? L("Latency sync enabled", "Đã bật đồng bộ độ trễ") : L("Latency sync disabled", "Đã tắt đồng bộ độ trễ"),
                snap.Str("statusSummary", enabled ? L("Calibrating active outputs…", "Đang đo đồng hồ các thiết bị…") : L("Direct low-latency mode active.", "Đã về chế độ phát trực tiếp.")));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Failed to toggle latency sync", "Không thể bật/tắt đồng bộ độ trễ"), ex.Message);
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
            AdaptiveSyncStatusText.Text = L("Status: Daemon unavailable", "Trạng thái: Dịch vụ nền chưa sẵn sàng");
        }
    }

    private void ApplyAdaptiveSyncSnapshot(System.Text.Json.JsonElement snap)
    {
        updatingSync = true;
        try
        {
            bool enabled = snap.Bool("enabled");
            AdaptiveSyncToggle.IsOn = enabled;
            if (enabled) syncTimer.Start();
            else syncTimer.Stop();

            string status = snap.Str("status", enabled ? "Calibrating" : "Disabled");
            string summary = snap.Str("statusSummary", "—");
            double targetMs = snap.Num("targetGroupLatencyMs") ?? 0;
            AdaptiveSyncStatusText.Text = enabled
                ? L($"Status: {status} — {summary}", $"Trạng thái: {LocalizeSyncStatus(status)}")
                : L("Status: Disabled — direct low-latency mode", "Trạng thái: Đang tắt — truyền trực tiếp độ trễ thấp");
            AdaptiveSyncTargetText.Text = enabled && targetMs > 0
                ? L($"Target latency: {targetMs:0.0} ms", $"Độ trễ mục tiêu: {targetMs:0.0} ms")
                : L("Target latency: — (direct low-latency mode)", "Độ trễ mục tiêu: — (đang tắt đồng bộ)");

            var devices = snap.Items("devices").ToArray();
            var remoteDevs = devices.Where(d => !d.Bool("isPcLocalOutput")).ToArray();
            if (currentMode.Equals("Both", StringComparison.OrdinalIgnoreCase) && remoteDevs.Length > 0)
            {
                double est = remoteDevs[0].Num("estimatedOutputLatencyMs") ?? 75;
                BothModeNoteBar.Message = text.F("audio.sync.both_note", est);
                BothModeNoteBar.IsOpen = true;
            }
            else
            {
                BothModeNoteBar.IsOpen = false;
            }

            AdaptiveSyncDevicesPanel.Children.Clear();
            if (devices.Length == 0)
            {
                AdaptiveSyncDevicesPanel.Children.Add(new TextBlock
                {
                    Text = L("No active audio outputs detected yet.", "Chưa phát hiện đầu ra âm thanh nào đang kết nối."),
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });
                return;
            }

            foreach (var d in devices)
            {
                string devId = d.Str("deviceId", "");
                string name = d.Str("displayName", devId);
                string route = d.Str("route", "Wi-Fi");
                bool isPc = d.Bool("isPcLocalOutput");
                string devStatus = d.Str("status", "—");
                double estMs = d.Num("estimatedOutputLatencyMs") ?? 0;
                double addMs = d.Num("appliedAdditionalDelayMs") ?? 0;
                double calMs = d.Num("manualCalibrationMs") ?? 0;
                double jitterMs = d.Num("jitterMs") ?? 0;
                double bufferedMs = d.Num("reportedBufferedMs") ?? 0;
                double offsetMs = d.Num("clockOffsetMs") ?? 0;

                var card = new Border
                {
                    Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"]
                };
                var inner = new StackPanel { Spacing = 8 };
                inner.Children.Add(new TextBlock
                {
                    Text = $"{name} ({route}) · {LocalizeSyncStatus(devStatus)}",
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });

                string telemetryLine = isPc
                    ? L($"PC render hardware latency ~{estMs:0} ms", $"Độ trễ phần cứng loa PC ~{estMs:0} ms")
                    : L($"Est: {estMs:0.0} ms · Applied delay: +{addMs:0.0} ms · Jitter: {jitterMs:0.0} ms · iPhone buffer: {bufferedMs:0.0} ms · Offset: {offsetMs:0.0} ms",
                        $"Ước tính: {estMs:0.0} ms · Bù thêm: +{addMs:0.0} ms · Jitter: {jitterMs:0.0} ms · Đệm iPhone: {bufferedMs:0.0} ms");

                inner.Children.Add(new TextBlock
                {
                    Text = telemetryLine,
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });

                if (!isPc)
                {
                    var sliderHeader = new Grid { ColumnSpacing = 8 };
                    sliderHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    sliderHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var offsetReadout = new TextBlock
                    {
                        Text = L($"Manual delay offset: {calMs:+0;-0;0} ms", $"Chỉnh lệch thủ công: {calMs:+0;-0;0} ms"),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var resetBtn = new Button { Content = text.T("audio.sync.reset") };
                    Grid.SetColumn(offsetReadout, 0);
                    Grid.SetColumn(resetBtn, 1);
                    sliderHeader.Children.Add(offsetReadout);
                    sliderHeader.Children.Add(resetBtn);
                    inner.Children.Add(sliderHeader);

                    var calSlider = new Slider
                    {
                        Minimum = -150,
                        Maximum = 300,
                        StepFrequency = 5,
                        TickFrequency = 50,
                        Value = Math.Clamp(calMs, -150, 300),
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };

                    async Task ApplyCalibrationAsync(double value)
                    {
                        try
                        {
                            if (!AdaptiveSyncToggle.IsOn)
                            {
                                _ = await daemon.CallAsync(DaemonOperations.AudioSyncSet, new AudioSyncRequest(true));
                            }
                            var updated = await daemon.CallAsync(DaemonOperations.AudioSyncCalibrate, new AudioCalibrationRequest(devId, route, value));
                            ApplyAdaptiveSyncSnapshot(updated);
                        }
                        catch (Exception ex)
                        {
                            ShowStatus(InfoBarSeverity.Error, L("Calibration failed", "Không thể lưu mức bù độ trễ"), ex.Message);
                        }
                    }

                    calSlider.PointerCaptureLost += async (_, _) =>
                    {
                        interactingWithSlider = false;
                        await ApplyCalibrationAsync(calSlider.Value);
                    };
                    calSlider.ValueChanged += (_, args) =>
                    {
                        interactingWithSlider = true;
                        offsetReadout.Text = L($"Manual delay offset: {args.NewValue:+0;-0;0} ms", $"Chỉnh lệch thủ công: {args.NewValue:+0;-0;0} ms");
                    };
                    resetBtn.Click += async (_, _) =>
                    {
                        calSlider.Value = 0;
                        interactingWithSlider = false;
                        await ApplyCalibrationAsync(0);
                    };

                    inner.Children.Add(calSlider);
                }

                card.Child = inner;
                AdaptiveSyncDevicesPanel.Children.Add(card);
            }
        }
        finally
        {
            updatingSync = false;
        }
    }

    private string LocalizeSyncStatus(string raw) => text.IsVietnamese ? raw switch
    {
        "Disabled" => "Đang tắt",
        "Calibrating" => "Đang đo",
        "Synchronized" => "Đã đồng bộ",
        "PartiallySynchronized" => "Đồng bộ iPhone",
        "PcDelayUnavailable" => "Loa PC phát trực tiếp",
        "Degraded" => "Mạng dao động",
        "Disconnected" => "Chưa kết nối",
        _ => raw
    } : raw;

    private async Task RefreshAudioStateOnlyAsync()
    {
        try
        {
            var audio = await daemon.CallAsync(DaemonOperations.AudioState);
            currentMode = audio.Str("mode", "Both");
            outputBar.SetSelectedMode(currentMode);

            string device = audio.Str("deviceName", L("Default Windows Endpoint", "Thiết bị phát mặc định"));
            string signal = audio.Str("captureSignalStatus", "idle");
            string localizedSignal = text.IsVietnamese ? signal switch
            {
                "stopped" or "idle" => "Đang chờ",
                "active" => "Đang thu âm thanh",
                "silent" => "Im lặng",
                "silent-driver-coupled" => "Im lặng do driver tắt tiếng",
                _ => signal
            } : signal;
            CaptureStatusText.Text = L($"Endpoint: {device} · Signal: {signal}", $"Đầu ra: {device} · Tín hiệu: {localizedSignal}");

            string warning = audio.Str("warning", "");
            if (!string.IsNullOrWhiteSpace(warning) && warning != "—")
            {
                ShowStatus(InfoBarSeverity.Warning, L("Audio routing warning", "Lưu ý đầu ra âm thanh"), warning);
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Unable to read audio state", "Không thể đọc trạng thái âm thanh"), ex.Message);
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
                    Text = L("No active Windows audio sessions.", "Chưa có ứng dụng nào đang phát âm thanh trên Windows."),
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
                ToolTipService.SetToolTip(label, name);

                var muteToggle = new ToggleSwitch
                {
                    IsOn = !muted,
                    OnContent = "On",
                    OffContent = "Off",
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
            ShowStatus(InfoBarSeverity.Warning, L("Audio mixer unavailable", "Không thể đọc bộ trộn âm lượng"), ex.Message);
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
