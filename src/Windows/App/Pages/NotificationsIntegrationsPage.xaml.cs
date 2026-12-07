using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.Abstractions.Notifications;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace BackThread.App.Pages;

public sealed partial class NotificationsIntegrationsPage : Page
{
    [LibraryImport("user32.dll")]
    private static partial nint GetActiveWindow();
    private readonly DaemonClient daemon;
    private readonly INotificationService notifications;
    private bool initializing;

    public NotificationsIntegrationsPage(DaemonClient daemon, INotificationService notifications)
    {
        this.daemon = daemon;
        this.notifications = notifications;
        InitializeComponent();

        initializing = true;
        QuietHoursToggle.IsOn = notifications.Preferences.QuietHoursEnabled;
        initializing = false;

        Loaded += async (_, _) => await RefreshAsync();
    }

    private void OnQuietHoursToggled(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        notifications.Preferences.QuietHoursEnabled = QuietHoursToggle.IsOn;
    }

    private async void OnTestNotificationClick(object sender, RoutedEventArgs e)
    {
        var result = await notifications.PublishAsync(new AppNotificationRequest(
            "BackThread Settings",
            "Notification channel is active.",
            NotificationSeverity.Success,
            DeduplicationKey: $"test-{DateTimeOffset.UtcNow.Ticks}"));

        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = "Test notification sent";
        StatusInfoBar.Message = $"In-app: {result.PresentedInApp} · Native: {result.NativeSubmissionStatus}";
        StatusInfoBar.IsOpen = true;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            var status = await daemon.CallAsync(DaemonOperations.NotificationsStatus);
            string access = status.Str("accessStatus", status.Str("status", "Unknown"));
            string detail = status.Str("detail", status.Str("reason", ""));
            ListenerStatusText.Text = string.IsNullOrWhiteSpace(detail) || detail == "—"
                ? $"Listener status: {access}"
                : $"Listener status: {access} · {detail}";

            var op = await daemon.CallAsync(DaemonOperations.OmniPushStatus);
            ApplyOmniPushStatus(op);
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Unable to read notification status";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private void ApplyOmniPushStatus(System.Text.Json.JsonElement op)
    {
        OmniPushEnabledToggle.IsOn = op.Bool("enabled");
        string[] urls = op.Items("serverUrls").Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray();
        OmniPushUrlsBox.Text = string.Join(Environment.NewLine, urls);

        bool hasToken = op.Bool("hasAdminToken");
        bool hasDesk = op.Bool("hasDeskKey");
        string? caDer = op.TryGetProperty("caDerBase64", out var caEl) && caEl.ValueKind == System.Text.Json.JsonValueKind.String
            ? caEl.GetString()
            : null;
        bool hasCa = !string.IsNullOrWhiteSpace(caDer);
        OmniPushCaDerBox.Text = caDer ?? "";
        OmniPushAdminTokenBox.PlaceholderText = hasToken
            ? "Saved in Credential Manager (leave blank to keep)"
            : "Enter admin bearer token";
        OmniPushDeskKeyBox.PlaceholderText = hasDesk
            ? "Saved in Credential Manager (leave blank to keep)"
            : "64 hex characters (32 bytes)";

        string state = op.Str("lastStatus", "Not configured");
        OmniPushStatusText.Text = $"Status: {state} · Token: {(hasToken ? "Saved" : "Missing")} · Desk key: {(hasDesk ? "Saved" : "Missing")} · LAN CA: {(hasCa ? "Loaded" : "None")}";
    }

    private void OnOmniPushGenerateKeyClick(object sender, RoutedEventArgs e)
    {
        OmniPushDeskKeyBox.Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        OmniPushStatusText.Text = "Generated new 64-hex Desk Key. Click Save OmniPush to store it.";
    }

    private async void OnOmniPushBrowseCaClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".cer");
            picker.FileTypeFilter.Add(".crt");
            picker.FileTypeFilter.Add(".der");
            picker.FileTypeFilter.Add(".pem");
            nint hwnd = GetActiveWindow();
            if (hwnd != 0)
                InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
                return;

            byte[] raw = await File.ReadAllBytesAsync(file.Path);
            using var cert = X509CertificateLoader.LoadCertificate(raw);
            OmniPushCaDerBox.Text = Convert.ToBase64String(cert.RawData);
            OmniPushStatusText.Text = $"Loaded CA '{cert.Subject}' from {file.Name}. Click Save OmniPush to apply.";
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Failed to load CA certificate";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void OnOmniPushSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string[] urls = OmniPushUrlsBox.Text
                .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string? adminToken = string.IsNullOrWhiteSpace(OmniPushAdminTokenBox.Password) ? null : OmniPushAdminTokenBox.Password.Trim();
            string? deskKey = string.IsNullOrWhiteSpace(OmniPushDeskKeyBox.Password) ? null : OmniPushDeskKeyBox.Password.Trim();
            string? caDer = string.IsNullOrWhiteSpace(OmniPushCaDerBox.Text) ? "" : OmniPushCaDerBox.Text.Trim();

            var req = new OmniPushSettingsRequest(
                Enabled: OmniPushEnabledToggle.IsOn,
                ServerUrls: urls,
                AdminToken: adminToken,
                DeskKey: deskKey,
                CaDerBase64: caDer);
            var updated = await daemon.CallAsync(DaemonOperations.OmniPushSave, req);
            OmniPushAdminTokenBox.Password = "";
            OmniPushDeskKeyBox.Password = "";
            ApplyOmniPushStatus(updated);

            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = "OmniPush settings saved";
            StatusInfoBar.Message = updated.Str("lastStatus", "Saved");
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Failed to save OmniPush settings";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void OnOmniPushTestClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var health = await daemon.CallAsync(DaemonOperations.OmniPushTest);
            bool ok = health.Bool("healthy");
            string summary = health.Str("summary", ok ? "Healthy" : "Unreachable");
            OmniPushStatusText.Text = $"Relay check: {summary}";
            StatusInfoBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            StatusInfoBar.Title = ok ? "OmniPush relay reachable" : "OmniPush relay check";
            StatusInfoBar.Message = summary;
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "OmniPush relay check failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }
}
