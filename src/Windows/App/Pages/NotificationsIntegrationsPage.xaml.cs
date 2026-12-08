using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NativeShellKit.Abstractions.Notifications;
using NativeShellKit.DesignSystem.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace BackThread.App.Pages;

public sealed partial class NotificationsIntegrationsPage : Page
{
    [LibraryImport("user32.dll")]
    private static partial nint GetActiveWindow();

    private readonly DaemonClient daemon;
    private readonly INotificationService notifications;
    private readonly LocalizationService text;
    private readonly Action<string>? navigate;
    private bool initializing;

    public NotificationsIntegrationsPage(
        DaemonClient daemon,
        INotificationService notifications,
        LocalizationService? localization = null,
        Action<string>? navigate = null)
    {
        this.daemon = daemon;
        this.notifications = notifications;
        this.text = localization ?? new LocalizationService();
        this.navigate = navigate;
        InitializeComponent();
        HeroIconHost.Child = NskIcon.Create("alert", filled: true);
        ApplyLocalization();

        initializing = true;
        QuietHoursToggle.IsOn = notifications.Preferences.QuietHoursEnabled;
        initializing = false;

        Loaded += async (_, _) => await RefreshAsync();
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private void ApplyLocalization()
    {
        PageLayout.Title = L("Notifications & OmniPush", "Thông báo & OmniPush");
        PageLayout.Subtitle = L(
            "Automatically sync Windows notifications to iPhone as soon as you scan BackThread QR.",
            "Đồng bộ thông báo Windows sang iPhone tự động ngay khi quét mã QR.");
        RefreshBtn.Content = L("Refresh", "Làm mới");
        HeroTitleText.Text = L("Zero-config OmniPush sync", "Đồng bộ tức thì qua OmniPush");
        HeroSubtitleText.Text = L(
            "Scan BackThread QR in Devices — if your iPhone has the OmniPush tweak, notifications connect automatically with no setup.",
            "Quét mã QR trong mục Thiết bị — nếu iPhone có tweak OmniPush, đồng bộ thông báo sẽ tự nối ngay mà không cần cấu hình.");
        SendTestToIphoneBtn.Content = L("Send test alert to iPhone", "Gửi thông báo thử sang iPhone");
        OpenQrPairBtn.Content = L("Scan pairing QR", "Quét mã QR ghép nối");
        OpenQrPairBtn.Visibility = navigate is null ? Visibility.Collapsed : Visibility.Visible;
        SendLocalToastBtn.Content = L("Test PC toast", "Thử trên PC");

        GeneralSectionHeader.Text = L("Sync preferences", "Tùy chọn đồng bộ");
        AutoPairTitleText.Text = L("Auto-connect OmniPush on QR & USB pairing", "Tự động nối OmniPush khi quét mã QR & USB");
        AutoPairDescText.Text = L(
            "Automatically provisions secure local keys and relay configuration when pairing with BackThread.",
            "Tự tạo khóa bảo mật và cấp cấu hình cho tweak OmniPush trên iPhone ngay trong lúc ghép nối BackThread.");
        OmniPushEnabledToggle.OnContent = L("On", "Bật");
        OmniPushEnabledToggle.OffContent = L("Off", "Tắt");

        ListenerHeaderText.Text = L("Windows notification source", "Nguồn thông báo Windows");
        QuietHoursTitleText.Text = L("PC quiet hours", "Giờ yên lặng trên PC");
        QuietHoursDescText.Text = L(
            "Temporarily mutes non-critical in-app notification banners on this PC.",
            "Ẩn tạm thời các thông báo phụ trong ứng dụng BackThread trên Windows.");
        QuietHoursToggle.OnContent = L("On", "Bật");
        QuietHoursToggle.OffContent = L("Off", "Tắt");

        AdvancedRelayExpander.Header = L("Custom OmniPush relay server (advanced)", "Cấu hình máy chủ OmniPush riêng (nâng cao)");
        RelayModeSelector.Header = L("OmniPush relay mode", "Chế độ máy chủ OmniPush");
        RelayModeSelector.Items[0] = L("Built into BackThread (recommended · zero-config)", "Tích hợp sẵn trong BackThread (khuyên dùng · không cần cấu hình)");
        RelayModeSelector.Items[1] = L("External OmniPush server (Cloudflare Workers / custom relay)", "Máy chủ OmniPush bên ngoài (Cloudflare Workers / Relay riêng)");

        OmniPushUrlsBox.Header = L("Relay HTTPS URL(s)", "Địa chỉ HTTPS Relay (LAN / Cloudflare Workers)");
        OmniPushAdminTokenBox.Header = L("Relay Admin Token", "Admin Token");
        OmniPushDeskKeyBox.Header = L("Desk Zone Key (64 hex)", "Desk Zone Key (64 ký tự hex)");
        GenerateDeskKeyBtn.Content = L("Generate", "Tạo khóa");
        OmniPushCaDerBox.Header = L("LAN CA Certificate (Base64 DER, optional)", "Chứng chỉ LAN CA (Base64 DER, tùy chọn)");
        BrowseCaBtn.Content = L("Browse .cer…", "Chọn .cer…");
        SaveAdvancedBtn.Content = L("Save advanced settings", "Lưu cấu hình nâng cao");
    }

    private void OnQuietHoursToggled(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;
        notifications.Preferences.QuietHoursEnabled = QuietHoursToggle.IsOn;
    }

    private void OnOpenQrPairClick(object sender, RoutedEventArgs e) => navigate?.Invoke("devices");

    private void OnRelayModeChanged(object sender, SelectionChangedEventArgs e)
    {
        ExternalRelayPanel.Visibility = RelayModeSelector.SelectedIndex == 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnTestNotificationClick(object sender, RoutedEventArgs e)
    {
        var result = await notifications.PublishAsync(new AppNotificationRequest(
            "BackThread",
            L("PC notification channel is active.", "Kênh thông báo trên PC đang hoạt động."),
            NotificationSeverity.Success,
            DeduplicationKey: $"test-{DateTimeOffset.UtcNow.Ticks}"));

        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = L("PC test toast sent", "Đã gửi thông báo thử trên PC");
        StatusInfoBar.Message = L(
            $"In-app: {result.PresentedInApp} · Native: {result.NativeSubmissionStatus}",
            $"Trong ứng dụng: {result.PresentedInApp} · Windows: {result.NativeSubmissionStatus}");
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
            ListenerStatusText.Text = FormatListenerStatus(access, detail);

            var op = await daemon.CallAsync(DaemonOperations.OmniPushStatus);
            ApplyOmniPushStatus(op);
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Unable to read notification status", "Không thể đọc trạng thái thông báo");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private string FormatListenerStatus(string access, string detail)
    {
        if (access.Equals("Allowed", StringComparison.OrdinalIgnoreCase))
            return L("Windows toast listener allowed and active.", "Trình lắng nghe thông báo Windows đã được cấp quyền và đang hoạt động.");
        if (access.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            return L("Windows toast collection is disabled.", "Chức năng thu thập thông báo Windows đang tắt.");

        bool unpackaged = detail.Contains("MSIX", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("package identity", StringComparison.OrdinalIgnoreCase);
        if (unpackaged)
        {
            return L(
                "Running in Portable mode (Windows blocks passive toast capture without MSIX), but OmniPush QR sync & test/event push remain active.",
                "Đang chạy bản Portable (Windows giới hạn đọc thụ động toast hệ thống khi chưa đóng gói MSIX), nhưng kênh đẩy OmniPush qua QR và thông báo từ BackThread vẫn hoạt động đầy đủ.");
        }

        return string.IsNullOrWhiteSpace(detail) || detail == "—"
            ? L($"Listener status: {access}", $"Trạng thái: {access}")
            : L($"Listener status: {access} · {detail}", $"Trạng thái: {access} · {detail}");
    }

    private void ApplyOmniPushStatus(JsonElement op)
    {
        initializing = true;
        try
        {
            bool enabled = op.Bool("enabled");
            string mode = op.Str("mode", "builtin");
            bool isBuiltIn = !mode.Equals("external", StringComparison.OrdinalIgnoreCase);
            bool builtInRunning = op.Bool("builtInRunning");
            int activeStreams = (int)(op.Num("activeStreams") ?? 0);
            int regDevices = (int)(op.Num("registeredDevices") ?? 0);

            OmniPushEnabledToggle.IsOn = enabled;
            RelayModeSelector.SelectedIndex = isBuiltIn ? 0 : 1;
            ExternalRelayPanel.Visibility = isBuiltIn ? Visibility.Collapsed : Visibility.Visible;

            string[] serverUrls = op.Items("serverUrls").Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray();
            string[] activeUrls = op.Items("activeUrls").Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray();
            string[] connectedIds = op.Items("connectedDeviceIds").Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray();
            OmniPushUrlsBox.Text = string.Join(Environment.NewLine, serverUrls);

            bool hasToken = op.Bool("hasAdminToken");
            bool hasDesk = op.Bool("hasDeskKey");
            string? caDer = op.TryGetProperty("caDerBase64", out var caEl) && caEl.ValueKind == JsonValueKind.String
                ? caEl.GetString()
                : null;
            bool hasCa = !string.IsNullOrWhiteSpace(caDer);
            OmniPushCaDerBox.Text = caDer ?? "";
            OmniPushAdminTokenBox.PlaceholderText = hasToken
                ? L("Saved in Credential Manager (leave blank to keep)", "Đã lưu an toàn (để trống nếu giữ nguyên)")
                : L("Enter admin bearer token", "Nhập admin bearer token");
            OmniPushDeskKeyBox.PlaceholderText = hasDesk
                ? L("Saved in Credential Manager (leave blank to keep)", "Đã lưu an toàn (để trống nếu giữ nguyên)")
                : L("64 hex characters (32 bytes)", "64 ký tự hex (32 byte)");

            UpdateHeroBanner(enabled, isBuiltIn, builtInRunning, activeStreams, regDevices, activeUrls, connectedIds);

            string state = op.Str("lastStatus", "Not configured");
            OmniPushStatusText.Text = L(
                $"Mode: {(isBuiltIn ? "Built-in" : "External")} · Status: {state} · Key: {(hasDesk ? "Ready" : "Missing")} · CA: {(hasCa ? "Ready" : "None")}",
                $"Chế độ: {(isBuiltIn ? "Tích hợp sẵn" : "Máy chủ riêng")} · Trạng thái: {state} · Khóa: {(hasDesk ? "Sẵn sàng" : "Thiếu")} · CA: {(hasCa ? "Có" : "Không")}");
        }
        finally
        {
            initializing = false;
        }
    }

    private void UpdateHeroBanner(
        bool enabled,
        bool isBuiltIn,
        bool builtInRunning,
        int activeStreams,
        int regDevices,
        string[] activeUrls,
        string[] connectedIds)
    {
        if (!enabled)
        {
            HeroBadgeText.Text = L("Disabled", "Đang tắt");
            HeroBadge.Background = ResBrush("NskStatusOfflineBgBrush");
            HeroBadgeText.Foreground = ResBrush("NskStatusOfflineFgBrush");
            HeroEndpointText.Text = L(
                "Turn on Auto-connect OmniPush below to enable effortless notification sync.",
                "Bật công tắc bên dưới để tự động đồng bộ thông báo khi quét QR.");
            return;
        }

        if (activeStreams > 0)
        {
            HeroBadgeText.Text = L($"Connected ({activeStreams} iPhone)", $"Đã nối {activeStreams} iPhone");
            HeroBadge.Background = ResBrush("NskStatusSuccessBgBrush");
            HeroBadgeText.Foreground = ResBrush("NskStatusSuccessFgBrush");
            string devicesLabel = connectedIds.Length > 0 ? string.Join(", ", connectedIds) : $"{activeStreams} thiết bị";
            HeroEndpointText.Text = L(
                $"Live OmniPush stream active ({devicesLabel}) · {activeUrls.FirstOrDefault() ?? "LAN TLS"}",
                $"Đang kết nối trực tiếp ({devicesLabel}) · {activeUrls.FirstOrDefault() ?? "LAN TLS"}");
        }
        else if (isBuiltIn)
        {
            HeroBadgeText.Text = builtInRunning ? L("Ready via QR", "Sẵn sàng qua QR") : L("Auto-enabled", "Đã bật tự động");
            HeroBadge.Background = ResBrush("NskAccentSubtleBrush");
            HeroBadgeText.Foreground = ResBrush("TextFillColorPrimaryBrush");
            string endpoint = activeUrls.FirstOrDefault() ?? "https://localhost:23454";
            HeroEndpointText.Text = regDevices > 0
                ? L($"Local relay: {endpoint} · {regDevices} paired device(s) (waiting for iPhone reconnect)", $"Kênh cục bộ: {endpoint} · Đã ghép {regDevices} thiết bị (chờ iPhone trực tuyến)")
                : L($"Local relay listening at {endpoint} · Scan QR in Devices to auto-pair OmniPush", $"Kênh cục bộ sẵn sàng tại {endpoint} · Quét mã QR ở mục Thiết bị để tự nối OmniPush");
        }
        else
        {
            HeroBadgeText.Text = L("Custom relay", "Máy chủ riêng");
            HeroBadge.Background = ResBrush("NskAccentSubtleBrush");
            HeroBadgeText.Foreground = ResBrush("TextFillColorPrimaryBrush");
            HeroEndpointText.Text = L(
                $"Using external relay: {activeUrls.FirstOrDefault() ?? "Not set"}",
                $"Đang dùng máy chủ riêng: {activeUrls.FirstOrDefault() ?? "Chưa nhập địa chỉ"}");
        }
    }

    private async void OnOmniPushEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (initializing)
            return;

        try
        {
            string mode = RelayModeSelector.SelectedIndex == 1 ? "external" : "builtin";
            string[] urls = mode == "external"
                ? OmniPushUrlsBox.Text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
            var updated = await daemon.CallAsync(DaemonOperations.OmniPushSave, new OmniPushSettingsRequest(
                Enabled: OmniPushEnabledToggle.IsOn,
                ServerUrls: urls,
                Mode: mode));
            ApplyOmniPushStatus(updated);

            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = OmniPushEnabledToggle.IsOn
                ? L("OmniPush auto-sync enabled", "Đã bật tự động nối OmniPush")
                : L("OmniPush auto-sync disabled", "Đã tắt tự động nối OmniPush");
            StatusInfoBar.Message = OmniPushEnabledToggle.IsOn
                ? L("Scan BackThread QR in Devices to auto-pair OmniPush with zero config.", "Chỉ cần quét mã QR ở mục Thiết bị là OmniPush trên iPhone sẽ tự kết nối.")
                : "";
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            if (RelayModeSelector.SelectedIndex == 1)
            {
                AdvancedRelayExpander.IsExpanded = true;
            }
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("Could not toggle OmniPush", "Không thể bật/tắt OmniPush");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
            await RefreshAsync();
        }
    }

    private void OnOmniPushGenerateKeyClick(object sender, RoutedEventArgs e)
    {
        OmniPushDeskKeyBox.Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        OmniPushStatusText.Text = L(
            "Generated new 64-hex Desk Key. Click Save advanced settings to store it.",
            "Đã tạo Desk Key 64 ký tự hex mới. Nhấn Lưu cấu hình nâng cao để lưu.");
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
            OmniPushStatusText.Text = L(
                $"Loaded CA '{cert.Subject}' from {file.Name}. Click Save to apply.",
                $"Đã nạp CA '{cert.Subject}' từ {file.Name}. Nhấn Lưu để áp dụng.");
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Failed to load CA certificate", "Không thể đọc chứng chỉ CA");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void OnOmniPushSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            bool isExternal = RelayModeSelector.SelectedIndex == 1;
            string mode = isExternal ? "external" : "builtin";
            string[] urls = isExternal
                ? OmniPushUrlsBox.Text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
            string? adminToken = string.IsNullOrWhiteSpace(OmniPushAdminTokenBox.Password) ? null : OmniPushAdminTokenBox.Password.Trim();
            string? deskKey = string.IsNullOrWhiteSpace(OmniPushDeskKeyBox.Password) ? null : OmniPushDeskKeyBox.Password.Trim();
            string? caDer = string.IsNullOrWhiteSpace(OmniPushCaDerBox.Text) ? "" : OmniPushCaDerBox.Text.Trim();

            var req = new OmniPushSettingsRequest(
                Enabled: OmniPushEnabledToggle.IsOn,
                ServerUrls: urls,
                AdminToken: adminToken,
                DeskKey: deskKey,
                CaDerBase64: caDer,
                Mode: mode);
            var updated = await daemon.CallAsync(DaemonOperations.OmniPushSave, req);
            OmniPushAdminTokenBox.Password = "";
            OmniPushDeskKeyBox.Password = "";
            ApplyOmniPushStatus(updated);

            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = L("OmniPush settings saved", "Đã lưu cấu hình OmniPush");
            StatusInfoBar.Message = updated.Str("lastStatus", L("Saved", "Đã lưu"));
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Failed to save OmniPush settings", "Không thể lưu cấu hình OmniPush");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void OnOmniPushTestClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = await daemon.CallAsync(DaemonOperations.OmniPushTest);
            bool healthy = result.Bool("healthy");
            bool alertSent = result.Bool("testAlertSent");
            bool peerNotified = result.Bool("backThreadPeerNotified");
            int streams = (int)(result.Num("activeStreams") ?? 0);
            string summary = result.Str("summary", healthy ? "Healthy" : "Unreachable");

            var op = await daemon.CallAsync(DaemonOperations.OmniPushStatus);
            ApplyOmniPushStatus(op);

            if (streams > 0 || peerNotified)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Success;
                StatusInfoBar.Title = L("Test notification delivered to iPhone", "Đã gửi thông báo thử sang iPhone");
                StatusInfoBar.Message = streams > 0 && peerNotified
                    ? L($"Delivered to {streams} OmniPush stream(s) and active BackThread companion.", $"Đã đẩy thành công qua {streams} luồng OmniPush và ứng dụng BackThread.")
                    : streams > 0
                        ? L($"Delivered encrypted alert to {streams} connected OmniPush iPhone(s).", $"Đã đẩy thông báo mã hóa sang {streams} iPhone qua tweak OmniPush.")
                        : L("Delivered directly to active BackThread companion app.", "Đã gửi trực tiếp sang ứng dụng BackThread đang kết nối.");
            }
            else if (healthy && alertSent)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Informational;
                StatusInfoBar.Title = L("Test notification queued · Waiting for iPhone", "Đã tạo thông báo thử · Chờ kết nối iPhone");
                StatusInfoBar.Message = L(
                    "Local OmniPush relay is ready, but no iPhone is connected yet. Open Devices and scan the QR code on iPhone (with OmniPush tweak installed).",
                    "Máy chủ cục bộ đã sẵn sàng nhưng chưa có iPhone trực tuyến. Hãy mở mục Thiết bị và quét mã QR trên iPhone (đã cài tweak OmniPush).");
            }
            else
            {
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = L("OmniPush check", "Kiểm tra OmniPush");
                StatusInfoBar.Message = summary;
            }
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Test notification failed", "Gửi thông báo thử thất bại");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private static Brush ResBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) && val is Brush b
            ? b
            : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
}
