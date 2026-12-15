using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace BackThread.App.Pages;

public sealed partial class AudioPage : Page
{
    private static readonly (string Key, string Label)[] SurroundRoleOptions =
    [
        ("stereo", "Stereo"),
        ("mono", "Mono"),
        ("fl", "Front Left (FL)"),
        ("fr", "Front Right (FR)"),
        ("center", "Center (C)"),
        ("sl", "Surround Left (SL)"),
        ("sr", "Surround Right (SR)"),
        ("sub", "Subwoofer (Sub)")
    ];

    private sealed class SurroundStageNodeTag
    {
        public required string NodeId { get; init; }
        public double StageX { get; set; }
        public double StageY { get; set; }
    }

    private readonly DaemonClient daemon;
    private readonly LocalizationService text;
    private readonly OutputModeSegmentControl outputBar;
    private readonly DispatcherTimer syncTimer;
    private readonly DispatcherTimer surroundSweepTimer;
    private bool updatingSync;
    private bool updatingSurround;
    private bool interactingWithSlider;
    private System.Text.Json.JsonElement? lastSurroundSnapshot;
    private Border? draggingStagePill;
    private Point stageDragStartPointer;
    private double stageDragStartLeft;
    private double stageDragStartTop;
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
        SurroundSectionTitle.Text = L("Multi-Device Surround Stage (2D)", "Dàn âm thanh vòm đa thiết bị (Surround 2D)");
        SurroundTitleText.Text = L("Enable synchronized surround sound", "Bật dàn âm thanh vòm đồng bộ");
        SurroundSubtitleText.Text = L("Assign FL/C/FR/SL/SR/Sub roles across PC, Mac and iPhones, drag positions on stage, and fine-tune ±50 ms.",
            "Gán vai trò FL/C/FR/SL/SR/Sub cho từng PC, Mac và iPhone, kéo thả vị trí 2D và chỉnh trễ tay ±50 ms.");
        SurroundSweepButton.Content = L("Acoustic Sweep \"Ting!\"", "Quét tiếng Ting! (FL → Sub)");
        SurroundSourceLabel.Text = L("Audio source:", "Nguồn phát:");
        PresetAllStereoButton.Content = L("All Stereo", "Tất cả Stereo");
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

        surroundSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        surroundSweepTimer.Tick += async (_, _) =>
        {
            if (!interactingWithSlider)
                await RefreshSurroundAsync();
        };

        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            if (AdaptiveSyncToggle.IsOn)
                syncTimer.Start();
        };
        Unloaded += (_, _) =>
        {
            syncTimer.Stop();
            surroundSweepTimer.Stop();
        };
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnAudioSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        string tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "classic";
        ClassicAudioPanel.Visibility = tag == "classic" ? Visibility.Visible : Visibility.Collapsed;
        SurroundSyncPanel.Visibility = tag == "surround" ? Visibility.Visible : Visibility.Collapsed;
    }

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
        await RefreshSurroundAsync();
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

    private async Task RefreshSurroundAsync()
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSurroundStatus);
            ApplySurroundSnapshot(snap);
        }
        catch { }
    }

    private void OnSurroundCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (lastSurroundSnapshot is { } snap)
            RenderSurroundStage(snap);
    }

    private async void OnSurroundEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (updatingSurround) return;
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSurroundSet, new AudioSurroundSetDto(Enabled: SurroundEnabledToggle.IsOn));
            ApplySurroundSnapshot(snap);
            await RefreshAdaptiveSyncAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Surround toggle failed", "Không thể bật/tắt âm thanh vòm"), ex.Message);
            await RefreshSurroundAsync();
        }
    }

    private async void OnSurroundPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset }) return;
        try
        {
            if (!SurroundEnabledToggle.IsOn)
                _ = await daemon.CallAsync(DaemonOperations.AudioSurroundSet, new AudioSurroundSetDto(Enabled: true));
            var snap = await daemon.CallAsync(DaemonOperations.AudioSurroundPresetApply, new AudioSurroundPresetDto(preset));
            ApplySurroundSnapshot(snap);
            await RefreshAdaptiveSyncAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Preset failed", "Không thể áp dụng preset"), ex.Message);
        }
    }

    private async void OnSurroundSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSurround) return;
        if (SurroundSourceCombo.SelectedItem is ComboBoxItem { Tag: string sourceId })
        {
            try
            {
                var snap = await daemon.CallAsync(DaemonOperations.AudioSurroundSet, new AudioSurroundSetDto(AudioSourceNodeId: sourceId));
                ApplySurroundSnapshot(snap);
                await RefreshAdaptiveSyncAsync();
            }
            catch (Exception ex)
            {
                ShowStatus(InfoBarSeverity.Error, L("Source change failed", "Không thể đổi nguồn phát"), ex.Message);
            }
        }
    }

    private async void OnSurroundSweepClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.AudioSurroundTestSweep, new AudioSurroundTestSweepDto());
            ApplySurroundSnapshot(snap);
            surroundSweepTimer.Start();
            ShowStatus(InfoBarSeverity.Informational, L("Acoustic Sweep", "Quét tiếng kiểm âm vòm"),
                L("Playing \"Ting!\" sequentially (FL → C → FR → SR → SL → Sub)...", "Đang phát tiếng \"Ting!\" lần lượt qua từng loa..."));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, L("Sweep failed", "Không thể quét tiếng thử"), ex.Message);
        }
    }

    private void ApplySurroundSnapshot(System.Text.Json.JsonElement snap)
    {
        lastSurroundSnapshot = snap;
        updatingSurround = true;
        try
        {
            bool enabled = snap.Bool("enabled");
            bool sweepActive = snap.Bool("sweepActive");
            string preset = snap.Str("preset", "5.1");
            string activeSource = snap.Str("audioSourceNodeId", "local");
            double targetMs = snap.Num("targetGroupLatencyMs") ?? 0;

            SurroundEnabledToggle.IsOn = enabled;
            SurroundSweepButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            SurroundPresetsBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            SurroundStageBorder.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            SurroundSpeakersPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (sweepActive) surroundSweepTimer.Start();
            else surroundSweepTimer.Stop();

            SurroundStatusText.Text = enabled
                ? L($"Surround Active · Preset: {preset.ToUpperInvariant()} · Group latency: {targetMs:0.0} ms",
                    $"Đang bật âm thanh vòm · Cấu hình: {preset.ToUpperInvariant()} · Độ trễ nhóm: {targetMs:0.0} ms")
                : L("Classic direct audio mode active (low-latency, Surround & AudioSync off)",
                    "Đang chạy chế độ âm thanh Classic (ổn định, tắt Surround & AudioSync)");

            SurroundSourceCombo.Items.Clear();
            foreach (var src in snap.Items("availableSources"))
            {
                string id = src.Str("nodeId", "local");
                string name = src.Str("displayName", id);
                var item = new ComboBoxItem { Content = name, Tag = id };
                SurroundSourceCombo.Items.Add(item);
                if (string.Equals(id, activeSource, StringComparison.OrdinalIgnoreCase))
                    SurroundSourceCombo.SelectedItem = item;
            }
            if (SurroundSourceCombo.SelectedIndex < 0 && SurroundSourceCombo.Items.Count > 0)
                SurroundSourceCombo.SelectedIndex = 0;

            RenderSurroundStage(snap);
            RenderSurroundSpeakerCards(snap);
        }
        finally
        {
            updatingSurround = false;
        }
    }

    private void RenderSurroundStage(System.Text.Json.JsonElement snap)
    {
        SurroundStageCanvas.Children.Clear();
        double w = SurroundStageCanvas.ActualWidth > 40 ? SurroundStageCanvas.ActualWidth : 460;
        double h = SurroundStageCanvas.ActualHeight > 40 ? SurroundStageCanvas.ActualHeight : 230;
        double cx = w * 0.5;
        double cy = h * 0.5;
        double rx = Math.Max(80, cx - 54);
        double ry = Math.Max(60, cy - 28);

        var ringBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128));
        foreach (double scale in new[] { 0.45, 0.85 })
        {
            double ew = rx * 2 * scale;
            double eh = ry * 2 * scale;
            var ring = new Ellipse
            {
                Width = ew,
                Height = eh,
                Stroke = ringBrush,
                StrokeThickness = 1
            };
            Canvas.SetLeft(ring, cx - ew * 0.5);
            Canvas.SetTop(ring, cy - eh * 0.5);
            SurroundStageCanvas.Children.Add(ring);
        }

        var listener = new Border
        {
            Width = 56,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 0, 120, 215)),
            Child = new TextBlock
            {
                Text = L("You", "Bạn"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Canvas.SetLeft(listener, cx - 28);
        Canvas.SetTop(listener, cy - 12);
        SurroundStageCanvas.Children.Add(listener);

        string sweepId = snap.Str("activeSweepNodeId", "");
        foreach (var spk in snap.Items("speakers"))
        {
            string nodeId = spk.Str("nodeId", "");
            string name = spk.Str("displayName", nodeId);
            string kind = spk.Str("deviceKind", "ios");
            string role = spk.Str("role", "stereo").ToUpperInvariant();
            double sx = Math.Clamp(spk.Num("stageX") ?? 0.0, -1.0, 1.0);
            double sy = Math.Clamp(spk.Num("stageY") ?? 0.0, -1.0, 1.0);
            bool online = spk.Bool("online");
            bool isSweeping = !string.IsNullOrEmpty(sweepId) && string.Equals(sweepId, nodeId, StringComparison.OrdinalIgnoreCase);

            string icon = kind switch { "windows" => "💻", "macos" => "🖥", _ => "📱" };
            var bg = isSweeping
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(230, 255, 140, 0))
                : online
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(215, 0, 103, 192))
                    : new SolidColorBrush(Windows.UI.Color.FromArgb(140, 100, 100, 100));

            var pill = new Border
            {
                Tag = new SurroundStageNodeTag { NodeId = nodeId, StageX = sx, StageY = sy },
                Background = bg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 4, 8, 4),
                Child = new TextBlock
                {
                    Text = $"{icon} {role} · {name}",
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    MaxWidth = 132,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };

            pill.Measure(new Size(140, 32));
            double pw = Math.Max(76, pill.DesiredSize.Width);
            double ph = Math.Max(26, pill.DesiredSize.Height);
            double px = Math.Clamp(cx + sx * rx - pw * 0.5, 4, Math.Max(4, w - pw - 4));
            double py = Math.Clamp(cy + sy * ry - ph * 0.5, 4, Math.Max(4, h - ph - 4));
            Canvas.SetLeft(pill, px);
            Canvas.SetTop(pill, py);

            pill.PointerPressed += (s, args) =>
            {
                if (s is not Border b) return;
                draggingStagePill = b;
                stageDragStartPointer = args.GetCurrentPoint(SurroundStageCanvas).Position;
                stageDragStartLeft = Canvas.GetLeft(b);
                stageDragStartTop = Canvas.GetTop(b);
                b.CapturePointer(args.Pointer);
                args.Handled = true;
            };
            pill.PointerMoved += (s, args) =>
            {
                if (!ReferenceEquals(draggingStagePill, s) || s is not Border b) return;
                var pt = args.GetCurrentPoint(SurroundStageCanvas).Position;
                double nextX = Math.Clamp(stageDragStartLeft + (pt.X - stageDragStartPointer.X), 4, Math.Max(4, w - pw - 4));
                double nextY = Math.Clamp(stageDragStartTop + (pt.Y - stageDragStartPointer.Y), 4, Math.Max(4, h - ph - 4));
                Canvas.SetLeft(b, nextX);
                Canvas.SetTop(b, nextY);
                args.Handled = true;
            };
            pill.PointerReleased += async (s, args) =>
            {
                if (!ReferenceEquals(draggingStagePill, s) || s is not Border b) return;
                draggingStagePill = null;
                b.ReleasePointerCapture(args.Pointer);
                if (b.Tag is SurroundStageNodeTag tag)
                {
                    double nx = Math.Clamp((Canvas.GetLeft(b) + pw * 0.5 - cx) / rx, -1.0, 1.0);
                    double ny = Math.Clamp((Canvas.GetTop(b) + ph * 0.5 - cy) / ry, -1.0, 1.0);
                    if (Math.Abs(nx - tag.StageX) < 0.02 && Math.Abs(ny - tag.StageY) < 0.02)
                    {
                        var swept = await daemon.CallAsync(DaemonOperations.AudioSurroundTestSweep, new AudioSurroundTestSweepDto(tag.NodeId));
                        ApplySurroundSnapshot(swept);
                        surroundSweepTimer.Start();
                    }
                    else
                    {
                        var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundSpeakerSet, new AudioSurroundSpeakerDto(tag.NodeId, StageX: nx, StageY: ny));
                        ApplySurroundSnapshot(updated);
                    }
                }
                args.Handled = true;
            };

            SurroundStageCanvas.Children.Add(pill);
        }
    }

    private void RenderSurroundSpeakerCards(System.Text.Json.JsonElement snap)
    {
        SurroundSpeakersPanel.Children.Clear();
        var speakers = snap.Items("speakers").ToArray();
        if (speakers.Length == 0)
        {
            SurroundSpeakersPanel.Children.Add(new TextBlock
            {
                Text = L("Connect iPhones or desktop peers to build a surround stage.", "Hãy kết nối iPhone hoặc PC/Mac để ghép dàn loa vòm."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var spk in speakers)
        {
            string nodeId = spk.Str("nodeId", "");
            string name = spk.Str("displayName", nodeId);
            string kind = spk.Str("deviceKind", "ios");
            string route = spk.Str("route", "Wi-Fi");
            string role = spk.Str("role", "stereo");
            double trimMs = spk.Num("delayOffsetMs") ?? 0.0;
            double gainPct = (spk.Num("gain") ?? 1.0) * 100.0;
            bool muted = spk.Bool("muted");
            double addMs = spk.Num("appliedAdditionalDelayMs") ?? 0.0;

            var card = new Border { Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"] };
            var stack = new StackPanel { Spacing = 8 };

            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = $"{name} ({kind.ToUpperInvariant()} · {route}) · Sync +{addMs:0} ms",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };

            var roleCombo = new ComboBox { MinWidth = 148 };
            foreach (var (rKey, rLabel) in SurroundRoleOptions)
            {
                var item = new ComboBoxItem { Content = rLabel, Tag = rKey };
                roleCombo.Items.Add(item);
                if (string.Equals(rKey, role, StringComparison.OrdinalIgnoreCase))
                    roleCombo.SelectedItem = item;
            }
            if (roleCombo.SelectedIndex < 0) roleCombo.SelectedIndex = 0;

            var tingBtn = new Button { Content = "Ting!" };
            Grid.SetColumn(title, 0);
            Grid.SetColumn(roleCombo, 1);
            Grid.SetColumn(tingBtn, 2);
            header.Children.Add(title);
            header.Children.Add(roleCombo);
            header.Children.Add(tingBtn);
            stack.Children.Add(header);

            var delayRow = new Grid { ColumnSpacing = 12 };
            delayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            delayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            delayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var delayLabel = new TextBlock
            {
                Text = L($"Fine delay: {trimMs:+0;-0;0} ms", $"Chỉnh trễ tay: {trimMs:+0;-0;0} ms"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var delaySlider = new Slider
            {
                Minimum = -50,
                Maximum = 50,
                StepFrequency = 1,
                Value = Math.Clamp(trimMs, -50, 50),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var muteSwitch = new ToggleSwitch
            {
                IsOn = !muted,
                OnContent = L("Sound", "Mở"),
                OffContent = L("Muted", "Tắt"),
                MinWidth = 0
            };

            Grid.SetColumn(delayLabel, 0);
            Grid.SetColumn(delaySlider, 1);
            Grid.SetColumn(muteSwitch, 2);
            delayRow.Children.Add(delayLabel);
            delayRow.Children.Add(delaySlider);
            delayRow.Children.Add(muteSwitch);
            stack.Children.Add(delayRow);

            var gainRow = new Grid { ColumnSpacing = 12 };
            gainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            gainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var gainLabel = new TextBlock
            {
                Text = L($"Gain: {gainPct:0}%", $"Âm lượng: {gainPct:0}%"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var gainSlider = new Slider
            {
                Minimum = 0,
                Maximum = 150,
                StepFrequency = 5,
                Value = Math.Clamp(gainPct, 0, 150),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            Grid.SetColumn(gainLabel, 0);
            Grid.SetColumn(gainSlider, 1);
            gainRow.Children.Add(gainLabel);
            gainRow.Children.Add(gainSlider);
            stack.Children.Add(gainRow);

            roleCombo.SelectionChanged += async (_, _) =>
            {
                if (updatingSurround) return;
                if (roleCombo.SelectedItem is ComboBoxItem { Tag: string newRole })
                {
                    var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundSpeakerSet, new AudioSurroundSpeakerDto(nodeId, Role: newRole));
                    ApplySurroundSnapshot(updated);
                }
            };
            tingBtn.Click += async (_, _) =>
            {
                var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundTestSweep, new AudioSurroundTestSweepDto(nodeId));
                ApplySurroundSnapshot(updated);
                surroundSweepTimer.Start();
            };
            muteSwitch.Toggled += async (_, _) =>
            {
                if (updatingSurround) return;
                var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundSpeakerSet, new AudioSurroundSpeakerDto(nodeId, Muted: !muteSwitch.IsOn));
                ApplySurroundSnapshot(updated);
            };
            delaySlider.ValueChanged += (_, args) =>
            {
                interactingWithSlider = true;
                delayLabel.Text = L($"Fine delay: {args.NewValue:+0;-0;0} ms", $"Chỉnh trễ tay: {args.NewValue:+0;-0;0} ms");
            };
            delaySlider.PointerCaptureLost += async (_, _) =>
            {
                interactingWithSlider = false;
                var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundSpeakerSet, new AudioSurroundSpeakerDto(nodeId, DelayOffsetMs: delaySlider.Value));
                ApplySurroundSnapshot(updated);
                await RefreshAdaptiveSyncAsync();
            };
            gainSlider.ValueChanged += (_, args) =>
            {
                interactingWithSlider = true;
                gainLabel.Text = L($"Gain: {args.NewValue:0}%", $"Âm lượng: {args.NewValue:0}%");
            };
            gainSlider.PointerCaptureLost += async (_, _) =>
            {
                interactingWithSlider = false;
                var updated = await daemon.CallAsync(DaemonOperations.AudioSurroundSpeakerSet, new AudioSurroundSpeakerDto(nodeId, Gain: (float)(gainSlider.Value / 100.0)));
                ApplySurroundSnapshot(updated);
            };

            card.Child = stack;
            SurroundSpeakersPanel.Children.Add(card);
        }
    }
}
