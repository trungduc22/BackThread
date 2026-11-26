using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

public sealed partial class OverviewPage : Page
{
    private readonly DaemonClient daemon;
    private readonly Action<string> navigate;
    private readonly DispatcherTimer timer;
    private CancellationTokenSource? pageCts;
    private bool isRefreshing;
    private readonly TextBlock peerSummary = new() { TextWrapping = TextWrapping.Wrap };

    public OverviewPage(DaemonClient daemon, Action<string> navigate, Window window, SpotlightEffects effects, LocalizationService localization)
    {
        this.daemon = daemon;
        this.navigate = navigate;
        InitializeComponent();

        var mixer = new Button { Content = localization.IsVietnamese ? "Mở bộ trộn" : "Open audio mixer" };
        mixer.Click += (_, _) => navigate("audio");
        var spotlightBody = new StackPanel { Spacing = 8 };
        spotlightBody.Children.Add(NskIcon.Create("speaker_2", filled: true));
        spotlightBody.Children.Add(new TextBlock
        {
            Text = localization.IsVietnamese ? "Âm thanh đa PC" : "Multi-PC audio",
            FontSize = 24,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        spotlightBody.Children.Add(peerSummary);
        spotlightBody.Children.Add(mixer);
        var spotlight = new SpotlightBanner { Body = spotlightBody };
        spotlight.Attach(window, effects);
        MixerBannerContent.Content = spotlight;

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            pageCts = new CancellationTokenSource();
            timer.Start();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            timer.Stop();
            pageCts?.Cancel();
            pageCts?.Dispose();
            pageCts = null;
        };
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnOpenDevicesClick(object sender, RoutedEventArgs e) => navigate("devices");
    private void OnOpenConnectionClick(object sender, RoutedEventArgs e) => navigate("connection");
    private void OnOpenAudioClick(object sender, RoutedEventArgs e) => navigate("audio");
    private void OnOpenWorkersClick(object sender, RoutedEventArgs e) => navigate("workers");
    private void OnOpenDiagnosticsClick(object sender, RoutedEventArgs e) => navigate("diagnostics");

    private async Task RefreshAsync()
    {
        if (isRefreshing)
            return;
        var ct = pageCts?.Token ?? CancellationToken.None;
        if (ct.IsCancellationRequested)
            return;

        isRefreshing = true;
        try
        {
            var status = await daemon.CallAsync(DaemonOperations.StatusGet, ct: ct);
            if (ct.IsCancellationRequested)
                return;
            var peers = await daemon.CallAsync<EmptyRequest, DashboardPeer[]>(
                DaemonOperations.PeersList, default, ct);
            ct.ThrowIfCancellationRequested();
            string? selected = peers.FirstOrDefault(peer => peer.Selected)?.PcId;
            peerSummary.Text = $"{peers.Length} connected" + (selected is null ? "" : $" · Selected: {selected}");
            string state = status.Str("state", "disconnected");
            string route = status.Str("activeRoute", "None");
            string rtt = status.Num("rttMilliseconds") is double r ? $"{r:0.0} ms" : "n/a";
            string failovers = status.Str("failoverCount", "0");

            bool connected = string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase);
            StatusInfoBar.Severity = connected ? InfoBarSeverity.Success : InfoBarSeverity.Informational;
            StatusInfoBar.Title = connected ? $"Connected via {route}" : "Daemon running — waiting for iPhone";
            StatusInfoBar.Message = connected
                ? $"RTT {rtt} · Failovers: {failovers}"
                : "Connect your iPhone over USB or pair over Wi-Fi from Devices.";
            StatusInfoBar.IsOpen = true;

            DaemonSummaryText.Text = $"Running · State: {state} · Pipe: {daemon.PipeName}";
            ConnectionSummaryText.Text = connected
                ? $"Active route: {route} · RTT {rtt} · Failovers: {failovers}"
                : "No iPhone connected";

            string audioMode = status.Str("audioOutputMode", "Both");
            string packetMs = status.Str("audioPacketMs", "10");
            string silenceSleep = status.Str("audioSilenceSleep", "No");
            AudioSummaryText.Text = $"Mode: {audioMode} · Packet: {packetMs} ms · Silence sleep: {silenceSleep}";

            string profile = status.Str("powerProfile", "Balanced");
            string offloaded = status.Str("offload.offloadedJobsCount", "0");
            string local = status.Str("offload.keptLocalJobsCount", "0");
            PowerSummaryText.Text = $"Profile: {profile} · Offloaded jobs: {offloaded} · Local: {local}";

            double? cpu = status.Num("telemetry.cpuUsagePercent");
            double? ram = status.Num("telemetry.memoryUsedPercent");
            string battery = status.Str("telemetry.batteryStatus", "");
            TelemetrySummaryText.Text = cpu is double c && ram is double m
                ? $"CPU {c:0}% · Memory {m:0}%" + (string.IsNullOrWhiteSpace(battery) ? "" : $" · {battery}")
                : "Telemetry pending";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "BackThread daemon is not reachable";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;

            peerSummary.Text = "Peer status unavailable";
            DaemonSummaryText.Text = "Offline or unreachable";
            ConnectionSummaryText.Text = "Unavailable while daemon is offline";
        }
        finally
        {
            isRefreshing = false;
        }
    }
}
