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

    private JsonElement[] lastWindows = [];
    private string? lastDeviceId;
    private string[] currentPriorityOrder = ["meeting", "minecraft", "vscode", "creative", "browser", "chat", "game", "default"];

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
            "Adaptive second screen (Meeting/Zoom, Minecraft Inventory without E, VS Code), Portal HD, and App Priority.",
            "Màn hình phụ thích ứng (Họp Zoom/Meet, Túi đồ Minecraft, VS Code), Window Portal HD và Thứ tự ưu tiên App.");
        RefreshButton.Content = L("Refresh", "Làm mới");
        QuickTestHeaderText.Text = L("Quick Test on iPhone", "Test nhanh trên iPhone");
        QuickTestDescText.Text = L(
            "Trigger an instant Full-Screen Companion pop-over on connected iPhones without launching a game first.",
            "Đẩy ngay giao diện Companion toàn màn hình sang iPhone để thử nghiệm tức thì.");
        TestMinecraftButton.Content = L("Test Minecraft Inventory (Demo)", "Test Túi đồ Minecraft (Demo)");
        TestPortalButton.Content = L("Project Background Window Now (Portal HD)", "Chiếu cửa sổ nền ngay (Portal HD)");
        TestAutoButton.Content = L("Return to Auto by App", "Về chế độ Tự động theo App");
        ApiHeaderText.Text = L("Local Plugin API & Foreground Context", "API Plugin cục bộ & Ứng dụng đang mở");
        DevicesHeaderText.Text = L("Per-Device Surface & Off-Screen Portal Assignment", "Gán chế độ hiển thị riêng cho từng iPhone");
        WindowsHeaderText.Text = L("Capturable Background Windows (PrintWindow Off-Screen Projection)", "Danh sách cửa sổ nền có thể chiếu ngầm");
    }

    private void OnCompanionSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        string tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "priority";
        PriorityPanel.Visibility = tag == "priority" ? Visibility.Visible : Visibility.Collapsed;
        QuickTestPanel.Visibility = tag == "quick_test" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPanel.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnTestMinecraftClick(object sender, RoutedEventArgs e)
        => await PushQuickTestAsync("minecraft_demo", null,
            L("Minecraft Demo HUD pushed to iPhone.", "Đã đẩy Túi đồ Minecraft Demo lên iPhone."));

    private async void OnTestPortalClick(object sender, RoutedEventArgs e)
    {
        string? pickWin = null;
        foreach (var w in lastWindows)
        {
            if (w.Bool("isOccluded"))
            {
                pickWin = w.Str("windowId", "");
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(pickWin) && lastWindows.Length > 0)
            pickWin = lastWindows[0].Str("windowId", "");

        if (string.IsNullOrWhiteSpace(pickWin))
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("No capturable window found", "Không tìm thấy cửa sổ nền");
            StatusInfoBar.Message = L("Open another desktop window (Discord, Browser, Terminal) then Refresh.", "Hãy mở thêm 1 cửa sổ khác (Discord, Trình duyệt, Terminal) rồi bấm Làm mới.");
            StatusInfoBar.IsOpen = true;
            return;
        }

        await PushQuickTestAsync("window_portal", pickWin,
            L("HD Window Portal pushed full-screen to iPhone.", "Đã bật Chiếu cửa sổ nền HD toàn màn hình trên iPhone."));
    }

    private async void OnTestAutoClick(object sender, RoutedEventArgs e)
        => await PushQuickTestAsync("auto", null,
            L("Restored Auto Companion by Foreground App.", "Đã đưa iPhone về chế độ Tự động theo App."));

    private async Task PushQuickTestAsync(string preset, string? windowId, string successMessage)
    {
        try
        {
            var next = await daemon.CallAsync(
                DaemonOperations.CompanionTestPush,
                new CompanionTestDto(lastDeviceId ?? "*", preset, windowId));
            RenderSnapshot(next);
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = successMessage;
            StatusInfoBar.Message = L("Check your connected iPhone screen.", "Kiểm tra trực tiếp trên màn hình iPhone.");
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("Quick test failed", "Không thể đẩy bài test");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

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

            var order = snap.Items("profilePriorityOrder")
                .Select(p => p.GetString() ?? "")
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (order.Length > 0)
                currentPriorityOrder = order;

            var windows = snap.Items("windows").ToArray();
            var devices = snap.Items("devices").ToArray();
            lastWindows = windows;
            lastDeviceId = devices.FirstOrDefault().ValueKind == JsonValueKind.Object ? devices[0].Str("deviceId", "*") : "*";
            RenderPriorityList(devices);
            RenderDevices(devices, windows);
            RenderWindows(windows);
        }
        finally
        {
            suppressEvents = false;
        }
    }

    private void RenderPriorityList(JsonElement[] devices)
    {
        PriorityListPanel.Children.Clear();
        for (int idx = 0; idx < currentPriorityOrder.Length; idx++)
        {
            int index = idx;
            string pid = currentPriorityOrder[idx];
            string label = pid switch
            {
                "meeting" => L("Meeting & Calls (Zoom, Google Meet, MS Teams)", "Cuộc họp & Gọi video (Zoom, Meet, Teams)"),
                "minecraft" => L("Minecraft Dual-Screen (Inventory & Hotbar)", "Minecraft 2 màn hình (Túi đồ & Hotbar)"),
                "vscode" => L("VS Code / IDE / Terminal", "Lập trình (VS Code, Visual Studio, Terminal)"),
                "creative" => L("Creative Apps (Photoshop, Premiere, Blender Dial)", "Đồ họa & Dựng phim (Photoshop, Premiere, Dial)"),
                "browser" => L("Browser / YouTube / Notion", "Trình duyệt / YouTube / Notion"),
                "chat" => L("Chat Apps (Discord, Zalo, Telegram)", "Nhắn tin (Discord, Zalo, Telegram)"),
                "game" => L("Other PC Games (Macro HUD)", "Game PC khác (Macro HUD)"),
                _ => L("Desktop Idle (Clipboard & Quick Deck)", "Màn hình chờ Desktop & Clipboard")
            };

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = $"#{idx + 1}",
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });

            var titleTb = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(titleTb, 1);
            row.Children.Add(titleTb);

            var upBtn = new Button { Content = "↑", IsEnabled = index > 0 };
            upBtn.Click += async (_, _) => await MovePriorityAsync(index, -1);
            Grid.SetColumn(upBtn, 2);
            row.Children.Add(upBtn);

            var downBtn = new Button { Content = "↓", IsEnabled = index < currentPriorityOrder.Length - 1 };
            downBtn.Click += async (_, _) => await MovePriorityAsync(index, +1);
            Grid.SetColumn(downBtn, 3);
            row.Children.Add(downBtn);

            bool pinnedHere = devices.Any(d => string.Equals(d.Str("pinnedProfileId", ""), pid, StringComparison.OrdinalIgnoreCase));
            var pinBtn = new Button { Content = pinnedHere ? L("Unpin", "Bỏ ghim") : L("📌 Pin", "📌 Ghim") };
            pinBtn.Click += async (_, _) =>
            {
                try
                {
                    var next = await daemon.CallAsync(DaemonOperations.CompanionPinSet,
                        new CompanionPinSetDto(lastDeviceId ?? "*", Pinned: !pinnedHere, ProfileId: pid));
                    RenderSnapshot(next);
                }
                catch (Exception ex)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Title = L("Pin update failed", "Không thể ghim");
                    StatusInfoBar.Message = ex.Message;
                    StatusInfoBar.IsOpen = true;
                }
            };
            Grid.SetColumn(pinBtn, 4);
            row.Children.Add(pinBtn);

            PriorityListPanel.Children.Add(row);
        }
    }

    private async Task MovePriorityAsync(int index, int delta)
    {
        int nextIdx = index + delta;
        if (nextIdx < 0 || nextIdx >= currentPriorityOrder.Length) return;
        string[] nextOrder = [.. currentPriorityOrder];
        (nextOrder[index], nextOrder[nextIdx]) = (nextOrder[nextIdx], nextOrder[index]);
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.CompanionPrioritySet, new CompanionPrioritySetDto(nextOrder));
            RenderSnapshot(snap);
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("Failed to update priority", "Không thể đổi thứ tự ưu tiên");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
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
            string pinnedProf = dev.Str("pinnedProfileId", "");
            string portalWin = dev.Str("portalWindowId", "");

            var card = new StackPanel { Spacing = 6 };
            string pinBadge = string.IsNullOrWhiteSpace(pinnedProf) ? "" : $" · 📌 Pinned: {pinnedProf}";
            card.Children.Add(new TextBlock
            {
                Text = $"{name} ({devId}) · {mode} → {activeProfile}{pinBadge}",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });

            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var modeBox = new ComboBox { MinWidth = 170 };
            modeBox.Items.Add(new ComboBoxItem { Content = L("Auto by Active App", "Tự động theo App"), Tag = "auto" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Meeting (Zoom/Teams)", "Khóa: Họp Zoom/Teams"), Tag = "locked:meeting" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Minecraft HUD", "Khóa: Túi đồ Minecraft"), Tag = "locked:minecraft" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Game Macro HUD", "Khóa: Macro Game"), Tag = "locked:game" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: VS Code Deck", "Khóa: VS Code Deck"), Tag = "locked:vscode" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Browser & Video", "Khóa: Trình duyệt & Video"), Tag = "locked:browser" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Creative Dial", "Khóa: Đồ họa (Dial)"), Tag = "locked:creative" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Chat & Voice", "Khóa: Chat (Discord/Zalo)"), Tag = "locked:chat" });
            modeBox.Items.Add(new ComboBoxItem { Content = L("Lock: Desktop & Clipboard", "Khóa: Desktop & Clipboard"), Tag = "locked:default" });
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
