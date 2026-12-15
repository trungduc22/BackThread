using System.Text.Json;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BackThread.App.Pages;

public sealed partial class MeshKvmPage : Page
{
    private double activeCanvasScale = 0.085;
    private double activeCanvasOriginX = 120.0;
    private double activeCanvasOriginY = 70.0;

    private sealed record DisplayRectItem(int Index, string Name, int X, int Y, int Width, int Height, bool IsPrimary);

    private sealed class DraggableNode
    {
        public required string NodeId { get; init; }
        public required string Name { get; set; }
        public required string DeviceKind { get; set; }
        public required int Width { get; set; }
        public required int Height { get; set; }
        public int LayoutX { get; set; }
        public int LayoutY { get; set; }
        public bool Online { get; set; }
        public bool IsLocal { get; set; }
        public bool SupportsKvm { get; set; }
        public DisplayRectItem[] Monitors { get; set; } = [];
        public Border? Visual { get; set; }
        public TextBlock? CoordLabel { get; set; }
    }

    private readonly DaemonClient daemon;
    private readonly LocalizationService text;
    private readonly List<DraggableNode> nodes = [];
    private bool suppressEvents;
    private DraggableNode? draggingNode;
    private Point dragStartPointer;
    private double dragStartLeft;
    private double dragStartTop;

    public MeshKvmPage(DaemonClient daemon, LocalizationService localization)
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
        PageLayout.Title = L("Mesh & KVM", "Mesh & KVM");
        PageLayout.Subtitle = L(
            "Flexible Master/Peer hub (up to 8 devices), 2D spatial mouse/keyboard sharing, and native cross-OS file drag.",
            "Hub Master/Peer linh hoạt (tối đa 8 máy), chia sẻ chuột/phím 2D và kéo thả tệp gốc giữa Windows ↔ macOS.");
        ReleaseKvmButton.Content = L("Release KVM", "Nhả KVM ngay");
        RefreshButton.Content = L("Refresh", "Làm mới");
        RoleHeaderText.Text = L("Flexible Mesh Hub Role", "Vai trò Hub Mesh linh hoạt");
        RoleTitleText.Text = L("Device role in BackThread Mesh", "Vai trò thiết bị trong mạng Mesh");
        PairMasterLabel.Text = L(
            "Connect to a Windows or macOS Master (paste Pairing URI from Master QR):",
            "Kết nối tới máy Master Windows hoặc macOS (dán mã Pairing URI từ QR trên máy Master):");
        PairMasterButton.Content = L("Pair & Connect", "Ghép đôi & Kết nối");
        LayoutHeaderText.Text = L("2D Screen Layout Arrangement", "Sắp xếp vị trí màn hình 2D");
        LayoutHintText.Text = L(
            "Drag screens to match your physical desk layout (Left, Right, Top, Bottom). Cursor and file drags cross shared edges smoothly.",
            "Kéo thả các màn hình khớp với vị trí thực tế trên bàn (Trái, Phải, Trên, Dưới). Chuột và kéo tệp sẽ đi xuyên qua cạnh chung.");
        AutoArrangeButton.Content = L("Auto Side-by-Side", "Xếp ngang tự động");
        SaveLayoutButton.Content = L("Save & Sync Layout", "Lưu & Đồng bộ bố cục");
        KvmHeaderText.Text = L("Spatial KVM & Seamless File Drag", "Điều khiển KVM & Kéo thả tệp liền mạch");
        KvmToggleTitle.Text = L("Spatial Mouse & Keyboard Sharing (Channel 8)", "Chia sẻ Chuột & Bàn phím 2D (Kênh 8)");
        KvmToggleDesc.Text = L(
            "Fail-safe release: Ctrl+Alt+Home or double Scroll Lock. 500ms disconnect watchdog prevents stuck keys.",
            "Phím thoát khẩn cấp: Ctrl+Alt+Home hoặc nhấn đúp Scroll Lock. Watchdog 500ms tự động nhả phím nếu mất kết nối.");
        SwapCtrlCmdTitle.Text = L("Swap Ctrl ↔ Cmd when controlling macOS", "Đảo Ctrl ↔ Cmd khi điều khiển macOS");
        SwapCtrlCmdDesc.Text = L(
            "Maps Windows Ctrl+C/V/X/Z/A/S shortcuts naturally to macOS Command shortcuts.",
            "Tự động ánh xạ tổ hợp Ctrl+C/V/X/Z/A/S trên Windows sang Command trên macOS.");
        QuickJumpTitle.Text = L("Quick-jump cursor hotkey to iPhone (Ctrl+Alt+I)", "Phím tắt nhảy nhanh chuột sang iPhone (Ctrl+Alt+I)");
        QuickJumpDesc.Text = L(
            "Press Ctrl+Alt+I anytime to jump directly to iPhone or immediately release back to PC.",
            "Nhấn Ctrl+Alt+I bất kỳ lúc nào để chuyển thẳng chuột sang iPhone hoặc thu hồi ngay về PC.");
        RightClickHeaderText.Text = L("iPhone Right-Click Action:", "Hành động khi nhấn Chuột phải trên iPhone:");
        ScrollSensitivityLabel.Text = L("iOS Scroll Smoothness:", "Độ mượt cuộn iOS:");
        CornerCrossTitle.Text = L("Allow screen crossing at corners", "Cho phép chuyển màn khi chạm góc");
        CornerCrossDesc.Text = L(
            "Off: keeps a 24 px corner guard so Close X / Start clicks won't jump screens. On: touching corners crosses smoothly.",
            "Tắt: giữ vùng bảo vệ góc 24 px khỏi bấm nhầm nút X / Start. Bật: chạm sát góc vẫn chuyển màn.");
        DwellLabelText.Text = L("Edge dwell delay:", "Độ trễ giữ cạnh:");
        FileDragToggleTitle.Text = L(
            "Cross-OS Native Seamless File Drag (2px Edge Catcher + Bulk TLS)",
            "Kéo thả tệp gốc xuyên hệ điều hành (Cạnh 2px + Luồng Bulk TLS riêng)");
        FileDragToggleDesc.Text = L(
            "Smart Hybrid: <= 25 MB pre-streams in background; > 25 MB & folders stream on drop (zero temp zip). Always Copy + SHA-256 verified.",
            "Lai thông minh: <= 25 MB truyền ngầm ngay khi chạm cạnh; > 25 MB & thư mục truyền trực tiếp khi thả (không nén zip tạm). Luôn Copy + kiểm tra SHA-256.");
        ClipboardHeaderText.Text = L("Shared Clipboard Mesh (Text + PNG Images)", "Clipboard dùng chung đa máy (Văn bản + Ảnh PNG)");
        ClipboardToggleTitle.Text = L("2-Way Shared Clipboard (Anti-Echo 15s Dedupe)", "Đồng bộ Clipboard 2 chiều (Chống vọng 15 giây)");
        ClipboardToggleDesc.Text = L(
            "Syncs copied text (<= 256 KB) and PNG images (<= 10 MB via Bulk TLS) across Windows, macOS, and iOS.",
            "Đồng bộ văn bản (<= 256 KB) và ảnh PNG (<= 10 MB qua Bulk TLS) giữa Windows, macOS và iOS.");
        ClipboardImagesTitle.Text = L("Sync Clipboard Images (PNG via Bulk TLS)", "Đồng bộ cả ảnh Clipboard (PNG qua Bulk TLS)");
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnReleaseKvmClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.MeshKvmRelease);
            RenderStatus(snap);
            ShowBanner(InfoBarSeverity.Success, L("KVM released", "Đã nhả điều khiển KVM"),
                L("Local mouse and keyboard are unlocked.", "Chuột và bàn phím cục bộ đã được giải phóng."));
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Release failed", "Không thể nhả KVM"), ex.Message);
        }
    }

    private async void OnRoleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressEvents) return;
        string role = (RoleCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Master";
        PeerPairingPanel.Visibility = role == "Peer" ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.MeshRoleSet, new MeshRoleRequest(role));
            RenderStatus(snap);
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Unable to switch role", "Không thể đổi vai trò"), ex.Message);
        }
    }

    private async void OnPairMasterClick(object sender, RoutedEventArgs e)
    {
        string uri = (PairingUriBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(uri)) return;
        PairMasterButton.IsEnabled = false;
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.MeshPairMaster, new MeshPairMasterRequestDto(uri));
            PairingUriBox.Text = "";
            RenderStatus(snap);
            ShowBanner(InfoBarSeverity.Success, L("Paired with Master", "Đã ghép đôi Master"),
                L("Pinned TLS credentials saved and peer connection started.", "Đã lưu chứng chỉ TLS và bắt đầu kết nối tới máy Master."));
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, L("Master pairing failed", "Ghép đôi Master thất bại"), ex.Message);
        }
        finally
        {
            PairMasterButton.IsEnabled = true;
        }
    }

    private void OnAutoArrangeClick(object sender, RoutedEventArgs e)
    {
        int x = 0;
        foreach (var node in nodes)
        {
            node.LayoutX = x;
            node.LayoutY = 0;
            x += Math.Max(node.Width, 640);
        }
        RenderLayoutCanvas();
    }

    private async void OnSaveLayoutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var updates = nodes.Select(n => new MeshNodePosDto(n.NodeId, n.LayoutX, n.LayoutY)).ToArray();
            var snap = await daemon.CallAsync(DaemonOperations.MeshLayoutSet, new MeshLayoutRequestDto(updates));
            RenderStatus(snap);
            ShowBanner(InfoBarSeverity.Success, L("Layout synced", "Đã đồng bộ bố cục"),
                L("Updated 2D screen positions saved and broadcast across the Mesh.", "Đã lưu và đồng bộ vị trí màn hình 2D tới toàn mạng Mesh."));
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Layout save failed", "Không thể lưu bố cục"), ex.Message);
        }
    }

    private async void OnKvmSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (suppressEvents) return;
        await PushKvmSettingsAsync();
    }

    private void OnSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        string tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "layout";
        LayoutPanel.Visibility = tag == "layout" ? Visibility.Visible : Visibility.Collapsed;
        MouseIosPanel.Visibility = tag == "mouse" ? Visibility.Visible : Visibility.Collapsed;
        DragClipboardPanel.Visibility = tag == "drag" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRightClickActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressEvents) return;
        await PushKvmSettingsAsync();
    }

    private async void OnScrollSensitivityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (ScrollSensitivityValueText is not null)
            ScrollSensitivityValueText.Text = $"{e.NewValue:0.0}x";
        if (suppressEvents) return;
        await PushKvmSettingsAsync();
    }

    private async void OnDwellSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DwellValueText is not null)
            DwellValueText.Text = $"{(int)Math.Round(e.NewValue)} ms";
        if (suppressEvents) return;
        await PushKvmSettingsAsync();
    }

    private async Task PushKvmSettingsAsync()
    {
        try
        {
            string rcAction = (RightClickRadios.SelectedItem as RadioButton)?.Tag as string ?? "back_swipe";
            var req = new MeshKvmSettingsDto(
                KvmEnabled: KvmToggle.IsOn,
                FileDragEnabled: FileDragToggle.IsOn,
                EdgeDwellMs: (int)Math.Round(DwellSlider.Value),
                SwapCtrlCmdForMac: SwapCtrlCmdToggle.IsOn,
                AllowCornerCrossing: AllowCornerCrossingToggle.IsOn,
                RightClickAction: rcAction,
                ScrollSensitivity: Math.Round(ScrollSensitivitySlider.Value, 1),
                QuickJumpHotkeyEnabled: QuickJumpToggle.IsOn);
            var snap = await daemon.CallAsync(DaemonOperations.MeshKvmSettingsSet, req);
            RenderStatus(snap);
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Settings update failed", "Không thể lưu thiết lập"), ex.Message);
        }
    }

    private void OnLayoutCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (nodes.Count > 0)
            RenderLayoutCanvas();
    }

    private async Task RefreshAsync()
    {
        try
        {
            var snap = await daemon.CallAsync(DaemonOperations.MeshStatus);
            RenderStatus(snap);
            var clipSnap = await daemon.CallAsync(DaemonOperations.MeshClipboardStatus);
            RenderClipboardStatus(clipSnap);
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Unable to load Mesh status", "Không thể tải trạng thái Mesh"), ex.Message);
        }
    }

    private async void OnClipboardSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (suppressEvents) return;
        try
        {
            var clipSnap = await daemon.CallAsync(DaemonOperations.MeshClipboardSet,
                new MeshClipboardSetDto(ClipboardToggle.IsOn, ClipboardImagesToggle.IsOn));
            RenderClipboardStatus(clipSnap);
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Warning, L("Clipboard settings failed", "Không thể lưu Clipboard"), ex.Message);
        }
    }

    private void RenderClipboardStatus(JsonElement snap)
    {
        suppressEvents = true;
        try
        {
            ClipboardToggle.IsOn = snap.Bool("enabled");
            ClipboardImagesToggle.IsOn = snap.Bool("syncImages");
        }
        finally
        {
            suppressEvents = false;
        }

        ClipboardHistoryPanel.Children.Clear();
        var items = snap.Items("history").Take(6).ToArray();
        if (items.Length == 0)
        {
            ClipboardHistoryPanel.Children.Add(new TextBlock
            {
                Text = L("Clipboard history is empty.", "Chưa có lịch sử Clipboard dùng chung."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var item in items)
        {
            string id = item.Str("id", "");
            string origin = item.Str("originName", "Device");
            string mime = item.Str("mime", "text/plain");
            string preview = item.Str("preview", "");

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = $"[{origin}] {(mime == "image/png" ? "🖼 " : "")}{preview}",
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12
            });

            var copyBtn = new Button { Content = L("Copy", "Chép lại") };
            copyBtn.Click += async (_, _) =>
            {
                try
                {
                    var res = await daemon.CallAsync(DaemonOperations.MeshClipboardPush, new MeshClipboardPushDto(HistoryItemId: id));
                    if (res.TryGetProperty("status", out var st))
                        RenderClipboardStatus(st);
                }
                catch { }
            };
            Grid.SetColumn(copyBtn, 1);
            row.Children.Add(copyBtn);
            ClipboardHistoryPanel.Children.Add(row);
        }
    }

    private void RenderStatus(JsonElement snap)
    {
        suppressEvents = true;
        try
        {
            string role = snap.Str("role", "Master");
            RoleCombo.SelectedIndex = string.Equals(role, "Peer", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            PeerPairingPanel.Visibility = string.Equals(role, "Peer", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;

            int maxPeers = (int)(snap.Num("maxPeerSessions") ?? 8);
            int bulkPort = (int)(snap.Num("bulkPort") ?? 0);
            string peerState = snap.Str("peerClientState", "idle");
            string masterName = snap.Str("connectedMasterName", "");
            string activeTarget = snap.Str("activeKvmTargetNodeId", "");

            RoleSummaryText.Text = string.Equals(role, "Master", StringComparison.OrdinalIgnoreCase)
                ? L($"Master Hub active (up to {maxPeers} peers, Bulk TLS :{bulkPort}).",
                    $"Đang chạy Master Hub (tối đa {maxPeers} máy, Bulk TLS :{bulkPort}).")
                : L($"Peer Client ({peerState})" + (string.IsNullOrEmpty(masterName) || masterName == "—" ? "" : $" → {masterName}"),
                    $"Chế độ Peer Client ({peerState})" + (string.IsNullOrEmpty(masterName) || masterName == "—" ? "" : $" → {masterName}"));

            KvmToggle.IsOn = snap.Bool("kvmEnabled");
            FileDragToggle.IsOn = snap.Bool("fileDragEnabled");
            SwapCtrlCmdToggle.IsOn = snap.Bool("swapCtrlCmdForMac");
            AllowCornerCrossingToggle.IsOn = snap.Bool("allowCornerCrossing");
            QuickJumpToggle.IsOn = !snap.TryGetProperty("quickJumpHotkeyEnabled", out var qjEl) || qjEl.ValueKind != JsonValueKind.False;
            string rcAction = snap.Str("rightClickAction", "back_swipe");
            int rcIdx = rcAction switch { "home" => 1, "long_press" => 2, _ => 0 };
            RightClickRadios.SelectedIndex = rcIdx;
            double scrollSens = snap.Num("scrollSensitivity") ?? 1.0;
            ScrollSensitivitySlider.Value = Math.Clamp(scrollSens, 0.5, 3.0);
            ScrollSensitivityValueText.Text = $"{ScrollSensitivitySlider.Value:0.0}x";
            int dwellMs = (int)(snap.Num("edgeDwellMs") ?? 120);
            DwellSlider.Value = Math.Clamp(dwellMs, 0, 500);
            DwellValueText.Text = $"{dwellMs} ms";

            nodes.Clear();
            foreach (var n in snap.Items("nodes"))
            {
                var mons = n.Items("monitors").Select(m => new DisplayRectItem(
                    Index: (int)(m.Num("index") ?? 1),
                    Name: m.Str("name", "Display"),
                    X: (int)(m.Num("x") ?? 0),
                    Y: (int)(m.Num("y") ?? 0),
                    Width: Math.Max(100, (int)(m.Num("width") ?? 1920)),
                    Height: Math.Max(100, (int)(m.Num("height") ?? 1080)),
                    IsPrimary: m.Bool("isPrimary"))).ToArray();

                nodes.Add(new DraggableNode
                {
                    NodeId = n.Str("nodeId", ""),
                    Name = n.Str("name", "Node"),
                    DeviceKind = n.Str("deviceKind", "windows"),
                    Width = Math.Max(100, (int)(n.Num("width") ?? 1920)),
                    Height = Math.Max(100, (int)(n.Num("height") ?? 1080)),
                    LayoutX = (int)(n.Num("layoutX") ?? 0),
                    LayoutY = (int)(n.Num("layoutY") ?? 0),
                    Online = n.Bool("online"),
                    IsLocal = n.Bool("isLocal"),
                    SupportsKvm = n.Bool("supportsKvm"),
                    Monitors = mons
                });
            }

            string armedSummary = DescribeArmedEdges();
            BulkStatusText.Text = L(
                $"Bulk TLS :{bulkPort} · KVM target: {(string.IsNullOrEmpty(activeTarget) || activeTarget == "—" ? "Local" : activeTarget)} · {armedSummary}",
                $"Bulk TLS :{bulkPort} · Đang điều khiển: {(string.IsNullOrEmpty(activeTarget) || activeTarget == "—" ? "Máy này" : activeTarget)} · {armedSummary}");

            var savedMasters = snap.Items("savedMasters").ToArray();
            SavedMastersText.Text = savedMasters.Length == 0
                ? L("Saved Masters: none yet.", "Master đã lưu: chưa có.")
                : L("Saved Masters: ", "Master đã lưu: ") + string.Join(", ", savedMasters.Select(m => $"{m.Str("pcName")} ({m.Str("checkCode")})"));

            var discovered = snap.Items("discoveredMasters").ToArray();
            DiscoveredMastersText.Text = discovered.Length == 0
                ? L("Bonjour LAN discovery (_backthread._tcp): scanning…", "Tìm kiếm Bonjour LAN (_backthread._tcp): đang quét…")
                : L("Discovered on LAN: ", "Tìm thấy trên LAN: ") + string.Join(", ", discovered.Select(d => $"{d.Str("instanceName")} ({d.Str("hostAddress")}:{d.Str("port")})"));

            RenderLayoutCanvas();
            RenderTransfers(snap.Items("transfers").ToArray());
        }
        finally
        {
            suppressEvents = false;
        }
    }

    private readonly List<Border> liveSeamHighlightBars = [];

    private void RenderLayoutCanvas()
    {
        LayoutCanvas.Children.Clear();
        liveSeamHighlightBars.Clear();
        double canvasW = LayoutCanvas.ActualWidth > 100 ? LayoutCanvas.ActualWidth : 740.0;
        double canvasH = LayoutCanvas.ActualHeight > 100 ? LayoutCanvas.ActualHeight : 280.0;
        if (nodes.Count > 0)
        {
            int minX = nodes.Min(n => n.LayoutX);
            int minY = nodes.Min(n => n.LayoutY);
            int maxX = nodes.Max(n => n.LayoutX + Math.Max(n.Width, 320));
            int maxY = nodes.Max(n => n.LayoutY + Math.Max(n.Height, 240));
            double spanX = Math.Max(400.0, maxX - minX);
            double spanY = Math.Max(300.0, maxY - minY);
            activeCanvasScale = Math.Clamp(Math.Min((canvasW - 110.0) / spanX, (canvasH - 64.0) / spanY), 0.04, 0.14);
            activeCanvasOriginX = Math.Max(20.0, (canvasW - spanX * activeCanvasScale) * 0.5) - minX * activeCanvasScale;
            activeCanvasOriginY = Math.Max(20.0, (canvasH - spanY * activeCanvasScale) * 0.5) - minY * activeCanvasScale;
        }

        // Render local PC per-monitor cards cleanly just like Windows Display Settings!
        var localNode = nodes.FirstOrDefault(n => n.IsLocal);
        if (localNode is not null && localNode.Monitors.Length > 0)
        {
            int minMonX = localNode.Monitors.Min(m => m.X);
            int minMonY = localNode.Monitors.Min(m => m.Y);
            foreach (var mon in localNode.Monitors)
            {
                double mw = Math.Max(72, mon.Width * activeCanvasScale);
                double mh = Math.Max(52, mon.Height * activeCanvasScale);
                double ml = activeCanvasOriginX + (localNode.LayoutX + (mon.X - minMonX)) * activeCanvasScale;
                double mt = activeCanvasOriginY + (localNode.LayoutY + (mon.Y - minMonY)) * activeCanvasScale;

                var monStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                monStack.Children.Add(new TextBlock
                {
                    Text = mon.Name,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                monStack.Children.Add(new TextBlock
                {
                    Text = $"{mon.Width}×{mon.Height}",
                    FontSize = 10.5,
                    Foreground = ResBrush("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                if (!AllowCornerCrossingToggle.IsOn)
                {
                    monStack.Children.Add(new TextBlock
                    {
                        Text = L("Corner guard 24px", "Khóa góc 24px"),
                        FontSize = 9.5,
                        Foreground = ResBrush("TextFillColorSecondaryBrush"),
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                }

                var monBorder = new Border
                {
                    Width = mw,
                    Height = mh,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6),
                    BorderThickness = new Thickness(mon.IsPrimary ? 2 : 1.5),
                    BorderBrush = ResBrush("AccentFillColorDefaultBrush"),
                    Background = ResBrush("NskAccentSubtleBrush"),
                    Child = monStack
                };
                Canvas.SetLeft(monBorder, ml);
                Canvas.SetTop(monBorder, mt);
                LayoutCanvas.Children.Add(monBorder);
            }
        }

        // Draw active KVM shared seam highlights first (under peers)
        DrawSharedSeamHighlights();

        foreach (var node in nodes)
        {
            if (node.IsLocal && node.Monitors.Length > 0)
                continue;

            double w = Math.Max(84, node.Width * activeCanvasScale);
            double h = Math.Max(56, node.Height * activeCanvasScale);
            double left = activeCanvasOriginX + node.LayoutX * activeCanvasScale;
            double top = activeCanvasOriginY + node.LayoutY * activeCanvasScale;

            var coordLabel = new TextBlock
            {
                Text = $"({node.LayoutX}, {node.LayoutY}) · {node.Width}×{node.Height}",
                FontSize = 10.5,
                Foreground = ResBrush("TextFillColorSecondaryBrush")
            };
            var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = node.Name + (node.IsLocal ? L(" (This PC)", " (Máy này)") : ""),
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            string kvmStatusText = node.IsLocal
                ? L("Local Master · ✓ KVM", "Master · ✓ KVM")
                : !node.Online
                    ? L("Offline", "Ngoại tuyến")
                    : node.SupportsKvm
                        ? L("Online · ✓ KVM", "Trực tuyến · ✓ KVM")
                        : L("Online · ⚠ KVM off (Respring iPhone)", "Trực tuyến · ⚠ KVM tắt (Respring iPhone)");
            string statusBrushKey = node.Online && (node.IsLocal || node.SupportsKvm)
                ? "NskStatusSuccessFgBrush"
                : node.Online
                    ? "NskStatusOfflineFgBrush"
                    : "TextFillColorSecondaryBrush";
            stack.Children.Add(new TextBlock
            {
                Text = $"{node.DeviceKind.ToUpperInvariant()} · {kvmStatusText}",
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ResBrush(statusBrushKey)
            });
            stack.Children.Add(coordLabel);

            var border = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 5, 8, 5),
                BorderThickness = new Thickness(node.IsLocal ? 2 : 1.5),
                BorderBrush = ResBrush(node.Online ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush"),
                Background = ResBrush(node.IsLocal ? "NskAccentSubtleBrush" : "CardBackgroundFillColorDefaultBrush"),
                Child = stack
            };
            node.Visual = border;
            node.CoordLabel = coordLabel;

            border.PointerPressed += (s, args) =>
            {
                draggingNode = node;
                dragStartPointer = args.GetCurrentPoint(LayoutCanvas).Position;
                dragStartLeft = Canvas.GetLeft(border);
                dragStartTop = Canvas.GetTop(border);
                border.CapturePointer(args.Pointer);
                args.Handled = true;
            };
            border.PointerMoved += (s, args) =>
            {
                if (!ReferenceEquals(draggingNode, node)) return;
                var cur = args.GetCurrentPoint(LayoutCanvas).Position;
                double maxLeft = Math.Max(20.0, canvasW - w - 8.0);
                double maxTop = Math.Max(20.0, canvasH - h - 8.0);
                double nl = Math.Clamp(dragStartLeft + (cur.X - dragStartPointer.X), 8, maxLeft);
                double nt = Math.Clamp(dragStartTop + (cur.Y - dragStartPointer.Y), 8, maxTop);
                int rawX = (int)(Math.Round(((nl - activeCanvasOriginX) / activeCanvasScale) / 20.0) * 20);
                int rawY = (int)(Math.Round(((nt - activeCanvasOriginY) / activeCanvasScale) / 20.0) * 20);
                node.LayoutX = rawX;
                node.LayoutY = rawY;
                SnapToAdjacentEdge(node);
                Canvas.SetLeft(border, activeCanvasOriginX + node.LayoutX * activeCanvasScale);
                Canvas.SetTop(border, activeCanvasOriginY + node.LayoutY * activeCanvasScale);
                if (node.CoordLabel is not null)
                    node.CoordLabel.Text = $"({node.LayoutX}, {node.LayoutY}) · {node.Width}×{node.Height}";
                DrawSharedSeamHighlights();
                args.Handled = true;
            };
            border.PointerReleased += (s, args) =>
            {
                if (!ReferenceEquals(draggingNode, node)) return;
                draggingNode = null;
                border.ReleasePointerCapture(args.Pointer);
                SnapToAdjacentEdge(node);
                RenderLayoutCanvas();
                args.Handled = true;
            };

            Canvas.SetLeft(border, Math.Clamp(left, 4, Math.Max(4, canvasW - w - 4)));
            Canvas.SetTop(border, Math.Clamp(top, 4, Math.Max(4, canvasH - h - 4)));
            LayoutCanvas.Children.Add(border);
        }

        int onlineCount = nodes.Count(n => n.Online);
        NodesSummaryText.Text = L(
            $"{onlineCount} online node(s) in layout ({nodes.Count} total) · {DescribeArmedEdges()}",
            $"{onlineCount} máy đang trực tuyến trong bố cục ({nodes.Count} tổng cộng) · {DescribeArmedEdges()}");
    }

    private (int Left, int Top, int Width, int Height)[] GetLocalMonitorRects(DraggableNode anchor)
    {
        if (anchor.Monitors.Length == 0)
            return [(anchor.LayoutX, anchor.LayoutY, Math.Max(anchor.Width, 1), Math.Max(anchor.Height, 1))];
        int minMonX = anchor.Monitors.Min(m => m.X);
        int minMonY = anchor.Monitors.Min(m => m.Y);
        return anchor.Monitors
            .Select(m => (anchor.LayoutX + (m.X - minMonX), anchor.LayoutY + (m.Y - minMonY), Math.Max(m.Width, 1), Math.Max(m.Height, 1)))
            .ToArray();
    }

    private static bool RectsOverlap(int x0, int y0, int w0, int h0, (int Left, int Top, int Width, int Height)[] rects)
    {
        int r0 = x0 + w0, b0 = y0 + h0;
        foreach (var r in rects)
        {
            if (Math.Min(r0, r.Left + r.Width) > Math.Max(x0, r.Left) &&
                Math.Min(b0, r.Top + r.Height) > Math.Max(y0, r.Top))
                return true;
        }
        return false;
    }

    private void DrawSharedSeamHighlights()
    {
        foreach (var bar in liveSeamHighlightBars)
            LayoutCanvas.Children.Remove(bar);
        liveSeamHighlightBars.Clear();

        var local = nodes.FirstOrDefault(n => n.IsLocal);
        if (local is null) return;
        var rects = GetLocalMonitorRects(local);
        var greenBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 48, 209, 88));

        foreach (var cand in nodes)
        {
            if (cand.IsLocal || !cand.Online || !cand.SupportsKvm) continue;
            int cL = cand.LayoutX, cR = cand.LayoutX + cand.Width, cT = cand.LayoutY, cB = cand.LayoutY + cand.Height;
            foreach (var r in rects)
            {
                int rR = r.Left + r.Width, rB = r.Top + r.Height;
                if (Math.Abs(cL - rR) <= 120 && Math.Min(rB, cB) > Math.Max(r.Top, cT))
                {
                    AddSeamBar(rR, Math.Max(r.Top, cT), 4, Math.Min(rB, cB) - Math.Max(r.Top, cT), vertical: true, greenBrush);
                }
                else if (Math.Abs(r.Left - cR) <= 120 && Math.Min(rB, cB) > Math.Max(r.Top, cT))
                {
                    AddSeamBar(r.Left, Math.Max(r.Top, cT), 4, Math.Min(rB, cB) - Math.Max(r.Top, cT), vertical: true, greenBrush);
                }
                else if (Math.Abs(cT - rB) <= 120 && Math.Min(rR, cR) > Math.Max(r.Left, cL))
                {
                    AddSeamBar(Math.Max(r.Left, cL), rB, Math.Min(rR, cR) - Math.Max(r.Left, cL), 4, vertical: false, greenBrush);
                }
                else if (Math.Abs(r.Top - cB) <= 120 && Math.Min(rR, cR) > Math.Max(r.Left, cL))
                {
                    AddSeamBar(Math.Max(r.Left, cL), r.Top, Math.Min(rR, cR) - Math.Max(r.Left, cL), 4, vertical: false, greenBrush);
                }
            }
        }
    }

    private void AddSeamBar(int vx, int vy, int vw, int vh, bool vertical, Brush brush)
    {
        var bar = new Border
        {
            Width = vertical ? 4 : Math.Max(6, vw * activeCanvasScale),
            Height = vertical ? Math.Max(6, vh * activeCanvasScale) : 4,
            CornerRadius = new CornerRadius(2),
            Background = brush
        };
        Canvas.SetLeft(bar, activeCanvasOriginX + vx * activeCanvasScale - (vertical ? 2 : 0));
        Canvas.SetTop(bar, activeCanvasOriginY + vy * activeCanvasScale - (vertical ? 0 : 2));
        LayoutCanvas.Children.Add(bar);
        liveSeamHighlightBars.Add(bar);
    }

    private void SnapToAdjacentEdge(DraggableNode node)
    {
        if (node.IsLocal) return;
        var anchor = nodes.FirstOrDefault(n => n.IsLocal);
        if (anchor is null) return;

        var rects = GetLocalMonitorRects(anchor);
        bool overlaps = RectsOverlap(node.LayoutX, node.LayoutY, node.Width, node.Height, rects);

        var candidates = new List<(int X, int Y, double Dist)>();
        foreach (var r in rects)
        {
            int rR = r.Left + r.Width, rB = r.Top + r.Height;
            int clampedY = Math.Clamp(node.LayoutY, r.Top - node.Height + 24, rB - 24);
            int clampedX = Math.Clamp(node.LayoutX, r.Left - node.Width + 24, rR - 24);

            candidates.Add((rR, clampedY, Math.Abs(node.LayoutX - rR) + Math.Abs(node.LayoutY - clampedY) * 0.2));
            candidates.Add((r.Left - node.Width, clampedY, Math.Abs((node.LayoutX + node.Width) - r.Left) + Math.Abs(node.LayoutY - clampedY) * 0.2));
            candidates.Add((clampedX, rB, Math.Abs(node.LayoutY - rB) + Math.Abs(node.LayoutX - clampedX) * 0.2));
            candidates.Add((clampedX, r.Top - node.Height, Math.Abs((node.LayoutY + node.Height) - r.Top) + Math.Abs(node.LayoutX - clampedX) * 0.2));
        }

        var valid = candidates
            .Where(c => !RectsOverlap(c.X, c.Y, node.Width, node.Height, rects))
            .OrderBy(c => c.Dist)
            .ToArray();

        if (valid.Length > 0 && (overlaps || valid[0].Dist <= 420))
        {
            node.LayoutX = valid[0].X;
            node.LayoutY = valid[0].Y;
        }
    }

    private string DescribeArmedEdges()
    {
        var local = nodes.FirstOrDefault(n => n.IsLocal);
        if (local is null) return "";
        var rects = GetLocalMonitorRects(local);

        var armed = new List<string>();
        foreach (var cand in nodes)
        {
            if (cand.IsLocal || !cand.Online || !cand.SupportsKvm) continue;
            foreach (var r in rects)
            {
                bool ovY = Math.Min(r.Top + r.Height, cand.LayoutY + cand.Height) > Math.Max(r.Top, cand.LayoutY);
                bool ovX = Math.Min(r.Left + r.Width, cand.LayoutX + cand.Width) > Math.Max(r.Left, cand.LayoutX);
                if (ovY && Math.Abs(cand.LayoutX - (r.Left + r.Width)) <= 120) armed.Add($"Right→{cand.Name}");
                if (ovY && Math.Abs(r.Left - (cand.LayoutX + cand.Width)) <= 120) armed.Add($"Left→{cand.Name}");
                if (ovX && Math.Abs(cand.LayoutY - (r.Top + r.Height)) <= 120) armed.Add($"Bottom→{cand.Name}");
                if (ovX && Math.Abs(r.Top - (cand.LayoutY + cand.Height)) <= 120) armed.Add($"Top→{cand.Name}");
            }
        }
        return armed.Count > 0
            ? L("Armed edges: ", "Mép KVM sẵn sàng: ") + string.Join(", ", armed.Distinct())
            : L("No armed KVM edge (drag node close & ensure iPhone KVM is ✓)", "Chưa có mép KVM (kéo sát mép & kiểm tra iPhone ✓ KVM)");
    }

    private void RenderTransfers(JsonElement[] items)
    {
        TransfersListPanel.Children.Clear();
        if (items.Length == 0)
        {
            TransfersListPanel.Children.Add(new TextBlock
            {
                Text = L("No recent cross-OS file drags.", "Chưa có lượt kéo thả tệp xuyên máy nào gần đây."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var t in items.Reverse().Take(5))
        {
            string id = t.Str("transferId", "");
            string state = t.Str("state", "");
            string mode = t.Str("mode", "");
            string name = t.Str("itemName", "file");
            long sent = (long)(t.Num("bytesTransferred") ?? 0);
            long total = (long)(t.Num("totalBytes") ?? 0);

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = $"{name} [{mode}] · {state} ({sent}/{total} B)",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12
            });

            if (state is "prestreaming" or "promised" or "transferring")
            {
                var cancelBtn = new Button { Content = L("Cancel", "Hủy") };
                cancelBtn.Click += async (_, _) =>
                {
                    try
                    {
                        var snap = await daemon.CallAsync(DaemonOperations.MeshTransferCancel, new MeshTransferCancelRequestDto(id));
                        RenderStatus(snap);
                    }
                    catch { }
                };
                Grid.SetColumn(cancelBtn, 1);
                row.Children.Add(cancelBtn);
            }
            TransfersListPanel.Children.Add(row);
        }
    }

    private void ShowBanner(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private static Brush ResBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) && val is Brush b
            ? b
            : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
}
