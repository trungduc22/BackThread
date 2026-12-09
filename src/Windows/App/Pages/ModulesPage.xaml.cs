using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

public sealed partial class ModulesPage : Page
{
    private readonly DaemonClient daemon;
    private readonly Action<string> navigate;
    private readonly LocalizationService text;
    private readonly List<ModuleCardItem> cards = new();
    private int currentCols = 3;

    private sealed record ModuleDescriptor(
        string Id,
        string IconName,
        string TitleEn,
        string TitleVi,
        string DescEn,
        string DescVi,
        string TargetRoute,
        bool ActiveByDefault);

    private sealed class ModuleCardItem
    {
        public required ModuleDescriptor Descriptor;
        public required Border RootBorder;
        public required Border StatusPill;
        public required TextBlock StatusText;
        public required ToggleSwitch? Toggle;
        public bool SuppressToggle;
    }

    public ModulesPage(DaemonClient daemon, Action<string> navigate, LocalizationService localization)
    {
        this.daemon = daemon;
        this.navigate = navigate;
        this.text = localization;
        InitializeComponent();

        PageTitleText.Text = L("BackThread Modules", "Module BackThread");
        PageSubtitleText.Text = L(
            "Load only what you need. Disabling unused features keeps background resources light.",
            "Chỉ bật tính năng bạn cần. Tắt module sẽ giải phóng tài nguyên chạy nền.");
        SummaryPill.Background = ResBrush("NskAccentSubtleBrush");
        SummaryPillText.Foreground = ResBrush("TextFillColorPrimaryBrush");

        BuildCards();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private void BuildCards()
    {
        ModuleDescriptor[] defs =
        [
            new("audio", "speaker_2",
                "Audio Relay", "Truyền âm thanh",
                "Low-latency live audio streaming and sync calibration from Windows to iPhone.",
                "Truyền âm thanh độ trễ thấp và đồng bộ độ trễ từ Windows sang iPhone.",
                "audio", true),
            new("alerts", "alert",
                "Alerts & OmniPush", "Đồng bộ thông báo",
                "Mirror desktop alerts cleanly to your paired iPhone over LAN or OmniPush.",
                "Chuyển thông báo Windows sang iPhone qua mạng nội bộ hoặc OmniPush.",
                "notifications", true),
            new("devices", "phone_laptop",
                "iOS 12+ Bridge", "Kết nối iOS 12+",
                "Optimized USB & Wi-Fi TLS pairing profile for iPhone 6 through modern iOS.",
                "Hồ sơ ghép nối USB và Wi-Fi TLS tối ưu cho iPhone 6 (iOS 12) tới iOS mới.",
                "devices", true),
            new("sync", "arrow_sync",
                "Multi-PC Audio Sync", "Bộ trộn đa máy",
                "Mix audio and inspect latency offsets across multiple Windows PCs.",
                "Trộn âm thanh và theo dõi độ trễ giữa nhiều máy tính Windows cùng lúc.",
                "audio", true),
            new("deck", "grid",
                "Stream Deck", "Stream Deck",
                "Show customizable PC shortcut tiles and media triggers on your iPhone.",
                "Hiển thị các phím tắt PC và nút điều khiển nhanh ngay trên iPhone.",
                "deck", true),
            new("mesh", "grid",
                "Mesh KVM & File Drag", "Mesh KVM & Kéo thả tệp",
                "Share mouse, keyboard, and native file drag across Windows and macOS (up to 8 peers).",
                "Chia sẻ chuột, bàn phím 2D và kéo thả tệp gốc giữa Windows và macOS (tối đa 8 máy).",
                "mesh", true),
            new("workers", "bot",
                "Background Workers", "Tác vụ chạy nền",
                "Power profiles, rule automation, and bounded offload evaluation.",
                "Cấu hình năng lượng, quy tắc tự động và chia tải xử lý sang thiết bị.",
                "workers", false)
        ];

        CardsGrid.Children.Clear();
        cards.Clear();

        foreach (var def in defs)
        {
            var iconBadge = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(8),
                Background = ResBrush(def.ActiveByDefault ? "NskAccentSubtleBrush" : "ControlFillColorSecondaryBrush"),
                Child = NskIcon.Create(def.IconName, filled: def.ActiveByDefault)
            };

            var statusText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            var statusPill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = statusText
            };

            var topRow = new Grid();
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(iconBadge, 0);
            Grid.SetColumn(statusPill, 2);
            topRow.Children.Add(iconBadge);
            topRow.Children.Add(statusPill);

            var title = new TextBlock
            {
                Text = L(def.TitleEn, def.TitleVi),
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap
            };
            var desc = new TextBlock
            {
                Text = L(def.DescEn, def.DescVi),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                MinHeight = 34
            };

            var openBtn = new Button
            {
                Content = L("Configure", "Mở thiết lập"),
                VerticalAlignment = VerticalAlignment.Center
            };
            string route = def.TargetRoute;
            openBtn.Click += (_, _) => navigate(route);

            var toggle = new ToggleSwitch
            {
                IsOn = def.ActiveByDefault,
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };

            var item = new ModuleCardItem
            {
                Descriptor = def,
                RootBorder = new Border
                {
                    Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                    Padding = new Thickness(16)
                },
                StatusPill = statusPill,
                StatusText = statusText,
                Toggle = toggle
            };

            toggle.Toggled += async (_, _) =>
            {
                if (item.SuppressToggle)
                    return;
                await HandleToggleAsync(item);
            };

            var bottomRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(openBtn, 0);
            Grid.SetColumn(toggle, 2);
            bottomRow.Children.Add(openBtn);
            bottomRow.Children.Add(toggle);

            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(topRow);
            stack.Children.Add(title);
            stack.Children.Add(desc);
            stack.Children.Add(bottomRow);
            item.RootBorder.Child = stack;

            UpdateCardBadge(item, def.ActiveByDefault);
            cards.Add(item);
            CardsGrid.Children.Add(item.RootBorder);
        }

        RelayoutCards(currentCols);
    }

    private async Task HandleToggleAsync(ModuleCardItem item)
    {
        bool on = item.Toggle?.IsOn ?? false;
        UpdateCardBadge(item, on);
        UpdateSummaryPill();

        try
        {
            if (item.Descriptor.Id == "workers")
            {
                await daemon.CallAsync(DaemonOperations.RulesPause, new RulesPauseRequest(on ? 0 : 60));
            }
            else if (item.Descriptor.Id == "audio")
            {
                await daemon.CallAsync(DaemonOperations.AudioModeSet, new AudioModeRequest(on ? "Both" : "PcOnly"));
            }
            else if (item.Descriptor.Id == "sync")
            {
                await daemon.CallAsync(DaemonOperations.AudioSyncSet, new AudioSyncRequest(on));
            }
            else if (item.Descriptor.Id == "mesh")
            {
                await daemon.CallAsync(DaemonOperations.MeshKvmSettingsSet, new MeshKvmSettingsDto(KvmEnabled: on, FileDragEnabled: on));
            }
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = L("Unable to update module", "Không thể cập nhật module");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var audio = await daemon.CallAsync(DaemonOperations.AudioState);
            var sync = await daemon.CallAsync(DaemonOperations.AudioSyncStatus);
            var rules = await daemon.CallAsync(DaemonOperations.RulesStatus);
            var mesh = await daemon.CallAsync(DaemonOperations.MeshStatus);

            SetToggleState("audio", !string.Equals(audio.Str("mode", "Both"), "PcOnly", StringComparison.OrdinalIgnoreCase));
            SetToggleState("sync", sync.Bool("enabled"));
            SetToggleState("mesh", mesh.Bool("kvmEnabled") || mesh.Bool("fileDragEnabled"));
            SetToggleState("workers", !rules.Bool("paused"));
            UpdateSummaryPill();
        }
        catch
        {
            UpdateSummaryPill();
        }
    }

    private void SetToggleState(string id, bool enabled)
    {
        var item = cards.FirstOrDefault(c => c.Descriptor.Id == id);
        if (item?.Toggle is null)
            return;
        item.SuppressToggle = true;
        item.Toggle.IsOn = enabled;
        UpdateCardBadge(item, enabled);
        item.SuppressToggle = false;
    }

    private void UpdateCardBadge(ModuleCardItem item, bool enabled)
    {
        item.StatusText.Text = enabled ? L("Enabled", "Đang bật") : L("Standby", "Tạm tắt");
        item.StatusPill.Background = ResBrush(enabled ? "NskStatusSuccessBgBrush" : "NskStatusOfflineBgBrush");
        item.StatusText.Foreground = ResBrush(enabled ? "NskStatusSuccessFgBrush" : "NskStatusOfflineFgBrush");
    }

    private void UpdateSummaryPill()
    {
        int active = cards.Count(c => c.Toggle?.IsOn == true);
        SummaryPillText.Text = L($"{active} / {cards.Count} modules active", $"{active} / {cards.Count} module đang bật");
    }

    private void OnCardsGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        int cols = e.NewSize.Width >= 820 ? 3 : (e.NewSize.Width >= 520 ? 2 : 1);
        if (cols == currentCols)
            return;
        currentCols = cols;
        Col2.Width = cols >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Col3.Width = cols >= 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RelayoutCards(cols);
    }

    private void RelayoutCards(int cols)
    {
        CardsGrid.RowDefinitions.Clear();
        int rows = (cards.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
            CardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < cards.Count; i++)
        {
            Grid.SetRow(cards[i].RootBorder, i / cols);
            Grid.SetColumn(cards[i].RootBorder, i % cols);
        }
    }

    private static Brush ResBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) && val is Brush b
            ? b
            : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
}
