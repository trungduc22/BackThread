using System.Diagnostics;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

public sealed partial class ConnectionPage : Page
{
    private readonly DaemonClient daemon;
    private readonly Action<string> navigate;

    public ConnectionPage(DaemonClient daemon, Action<string> navigate, LocalizationService localization)
    {
        this.daemon = daemon;
        this.navigate = navigate;
        InitializeComponent();
        RouteIconHost.Content = NskIcon.Create("wifi_1");
        MultiPeerContent.Content = new PeerMixerPanel(daemon, localization, editing: false);
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnOpenDevicesClick(object sender, RoutedEventArgs e) => navigate("devices");

    private void OnOpenConfigClick(object sender, RoutedEventArgs e)
    {
        string? configPath = ResolveLocalConfigPath();
        if (configPath is null || !File.Exists(configPath))
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = "Configuration file not found";
            StatusInfoBar.Message = "Expected config/local.json next to BackThread.Daemon.exe or in %LOCALAPPDATA%\\BackThread.";
            StatusInfoBar.IsOpen = true;
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe")
            {
                ArgumentList = { configPath },
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Could not open configuration file";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var status = await daemon.CallAsync(DaemonOperations.StatusGet);
            string state = status.Str("state", "disconnected");
            string route = status.Str("activeRoute", "None");
            string rtt = status.Num("rttMilliseconds") is double r ? $"{r:0.0} ms" : "n/a";
            RouteSummaryText.Text = $"State: {state} · Active route: {route} · RTT: {rtt} · Failovers: {status.Str("failoverCount", "0")}";

            var lan = await daemon.CallAsync(DaemonOperations.LanStatus);
            bool listening = lan.Bool("listening") || lan.Bool("enabled");
            string port = lan.Str("port", "—");
            string mdns = lan.Str("serviceName", lan.Str("mdnsService", "—"));
            var hosts = lan.Items("hosts").Select(h => h.GetString()).Where(h => !string.IsNullOrWhiteSpace(h)).ToArray();
            string hostSummary = hosts.Length > 0 ? string.Join(", ", hosts) : "—";

            LanStatusText.Text = $"Listening: {(listening ? "Yes" : "No")} · Port: {port} · mDNS: {mdns} · Hosts: {hostSummary}";
            string fp = lan.Str("fingerprint", lan.Str("certificateFingerprint", ""));
            FingerprintText.Text = string.IsNullOrWhiteSpace(fp) || fp == "—" ? "" : $"TLS Fingerprint (SHA-256): {fp}";
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Daemon unreachable";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private static string? ResolveLocalConfigPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "config", "local.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackThread", "config", "local.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackThread", "local.json")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
