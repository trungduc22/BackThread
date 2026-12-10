using System.Text.Json;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BackThread.App.Pages;

public sealed partial class CompanionSurfacePage : Page
{
    private readonly DaemonClient daemon;
    private readonly LocalizationService text;
    private bool suppressEvents;

    public CompanionSurfacePage(DaemonClient daemon, LocalizationService localization)
    {
        this.daemon = daemon;
        this.text = localization;
        InitializeComponent();
        ApplyLocalization();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private void ApplyLocalization()
    {
        PageLayout.Title = L("Companion Surface", "Màn hình phụ thông minh");
        PageLayout.Subtitle = L(
            "Adaptive second screen (Minecraft Inventory without E, VS Code, Desktop), Off-Screen Window Portal, and Continuity Camera.",
            "Màn hình phụ thích ứng (túi đồ Minecraft không cần ấn E, VS Code, Desktop), Chiếu cửa sổ ẩn nền và Continuity Camera.");
        RefreshButton.Content = L("Refresh", "Làm mới");
        ApiHeaderText.Text = L("Local Plugin API & Foreground Context", "API Plugin cục bộ & Ứng dụng đang mở");
        DevicesHeaderText.Text = L("Per-Device Surface & Off-Screen Portal Assignment", "Gán chế độ hiển thị riêng cho từng iPhone");
        WindowsHeaderText.Text = L("Capturable Background Windows (PrintWindow Off-Screen Projection)", "Danh sách cửa sổ nền có thể chiếu ngầm");
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.CompanionStatus);
            RenderSnapshot(snap);
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("Unable to load Companion status", "Không thể tải Companion Surface");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private void RenderSnapshot(JsonElement snap)
    {
        suppressEvents = true;
        try
        {
            string url = snap.Str("apiUrl", "http://127.0.0.1:23456");
            string tokenPath = snap.Str("tokenPath", "");
            string fgProc = snap.Str("activeForegroundProcess", "—");
            string fgTitle = snap.Str("activeForegroundTitle", "");

            ApiEndpointText.Text = L($"Local Plugin API: {url}", $"API Plugin cục bộ: {url}");
            TokenPathText.Text = L($"X-BackThread-Token file: {tokenPath}", $"Tệp token X-BackThread-Token: {tokenPath}");
            ForegroundAppText.Text = L(
                $"Active foreground app: {fgProc} ({fgTitle})",
                $"Ứng dụng đang nổi: {fgProc} ({fgTitle})");

            var plugins = snap.Items("pluginProfiles")
                .Select(p => p.GetString() ?? "")
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            PluginProfilesText.Text = plugins.Length > 0
                ? L("Connected live plugin profiles: ", "Plugin đang đẩy dữ liệu trực tiếp: ") + string.Join(", ", plugins)
                : L("No external plugin connected yet (launch Minecraft with BackThreadMC Fabric mod for live HUD).",
                    "Chưa có plugin ngoài nào (mở Minecraft kèm mod Fabric BackThreadMC để đẩy túi đồ trực tiếp).");

            var windows = snap.Items("windows").ToArray();
            RenderDevices(snap.Items("devices").ToArray(), windows);
            RenderWindows(windows);
        }
        finally
        {
            suppressEvents = false;
        }
    }

    private void RenderDevices(JsonElement[] devices, JsonElement[] windows)
    {
        DevicesListPanel.Children.Clear();
        if (devices.Length == 0)
        {
            DevicesListPanel.Children.Add(new TextBlock
            {
                Text = L("No Companion-capable iOS device connected yet.", "Chưa có iPhone nào hỗ trợ Companion đang kết nối."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var dev in devices)
        {
            string devId = dev.Str("deviceId", "");
            string name = dev.Str("deviceName", devId);
            string mode = dev.Str("mode", "auto");
            string activeProfile = dev.Str("activeProfileId", "default");
            string portalWin = dev.Str("portalWindowId", "");

            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(new TextBlock
            {
                Text = $"{name} ({devId}) · {mode} → {activeProfile}",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });

            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var modeBox = new ComboBox { MinWidth = 170 };
            modeBox.Items.Add(new ComboBoxItem { Content = L("Auto by Active App", "Tự động theo App"), Tag = "auto" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Minecraft HUD", "Khóa: Túi đồ Minecraft"), Tag = "locked:minecraft" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Desktop & Clipboard", "Khóa: Desktop & Clipboard"), Tag = "locked:default" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: VS Code Deck", "Khóa: VS Code Deck"), Tag = "locked:vscode" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Off-Screen Window Portal", "Chiếu cửa sổ ẩn nền"), Tag = "window_portal" });

            string targetTag = mode == "window_portal"
                ? "window_portal"
                : mode == "locked_profile"
                    ? "locked:" + activeProfile
                    : "auto";
            int selIdx = 0;
            for (int i = 0; i < modeBox.Items.Count; i++)
            {
                if (((modeBox.Items[i] as ComboBoxItem)?.Tag as string) == targetTag)
                {
                    selIdx = i;
                    break;
                }
            }
            modeBox.SelectedIndex = selIdx;

            var winBox = new ComboBox { MinWidth = 220, Visibility = mode == "window_portal" ? Visibility.Visible : Visibility.Collapsed };
            foreach (var w in windows)
            {
                string wid = w.Str("windowId", "");
                string wtitle = w.Str("title", "Window");
                string wproc = w.Str("processName", "");
                winBox.Items.Add(new ComboBoxItem { Content = $"[{wproc}] {wtitle}", Tag = wid });
            }
            if (winBox.Items.Count > 0)
            {
                int wIdx = 0;
                for (int i = 0; i < winBox.Items.Count; i++)
                {
                    if (((winBox.Items[i] as ComboBoxItem)?.Tag as string) == portalWin)
                    {
                        wIdx = i;
                        break;
                    }
                }
                winBox.SelectedIndex = wIdx;
            }

            async Task ApplySelectionAsync()
            {
                if (suppressEvents) return;
                string tag = (modeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
                string reqMode = "auto";
                string? reqProf = null;
                string? reqWin = null;
                if (tag == "window_portal")
                {
                    reqMode = "window_portal";
                    reqWin = (winBox.SelectedItem as ComboBoxItem)?.Tag as string;
                    winBox.Visibility = Visibility.Visible;
                }
                else if (tag.StartsWith("locked:", StringComparison.Ordinal))
                {
                    reqMode = "locked_profile";
                    reqProf = tag["locked:".Length..];
                    winBox.Visibility = Visibility.Collapsed;
                }
                else
                {
                    winBox.Visibility = Visibility.Collapsed;
                }

                try
                {
                    var next = await daemon.CallAsync(DaemonOperations.CompanionAssign,
                        new CompanionAssignDto(devId, reqMode, reqProf, reqWin));
                    RenderSnapshot(next);
                }
                catch (Exception ex)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Title = L("Assignment failed", "Không thể đổi chế độ");
                    StatusInfoBar.Message = ex.Message;
                    StatusInfoBar.IsOpen = true;
                }
            }

            modeBox.SelectionChanged += async (_, _) => await ApplySelectionAsync();
            winBox.SelectionChanged += async (_, _) =>
            {
                if (((modeBox.SelectedItem as ComboBoxItem)?.Tag as string) == "window_portal")
                    await ApplySelectionAsync();
            };

            var camBtn = new Button { Content = L("Continuity Camera", "Chụp ảnh -> PC") };
            camBtn.Click += async (_, _) =>
            {
                try
                {
                    await daemon.CallAsync(DaemonOperations.CompanionCameraRequest, new DeviceRequest(devId));
                    StatusInfoBar.Severity = InfoBarSeverity.Success;
                    StatusInfoBar.Title = L("Camera opened on iPhone", "Đã mở Camera trên iPhone");
                    StatusInfoBar.Message = L(
                        "Capture a photo on iPhone to copy it into PC Shared Clipboard + Downloads/BackThreadDrop.",
                        "Chụp ảnh trên iPhone — ảnh sẽ tự động vào Clipboard PC và thư mục Downloads/BackThreadDrop.");
                    StatusInfoBar.IsOpen = true;
                }
                catch { }
            };

            controls.Children.Add(modeBox);
            controls.Children.Add(winBox);
            controls.Children.Add(camBtn);
            card.Children.Add(controls);
            DevicesListPanel.Children.Add(card);
        }
    }

    private void RenderWindows(JsonElement[] windows)
    {
        WindowsListPanel.Children.Clear();
        if (windows.Length == 0)
        {
            WindowsListPanel.Children.Add(new TextBlock
            {
                Text = L("No capturable desktop windows enumerated.", "Không tìm thấy cửa sổ nào đang mở."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var w in windows.Take(12))
        {
            string title = w.Str("title", "Window");
            string proc = w.Str("processName", "");
            int ww = (int)(w.Num("width") ?? 0);
            int hh = (int)(w.Num("height") ?? 0);
            bool occ = w.Bool("isOccluded");
            WindowsListPanel.Children.Add(new TextBlock
            {
                Text = $"• [{proc}] {title} ({ww}×{hh})" + (occ ? L(" — Background/Occluded ready", " — Đang ẩn nền, sẵn sàng chiếu") : ""),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                TextWrapping = TextWrapping.Wrap
            });
        }
    }
}
