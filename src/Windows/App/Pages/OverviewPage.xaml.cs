using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

public sealed partial class OverviewPage : Page
{
    private readonly DaemonClient daemon;
    private readonly Action<string> navigate;
    private readonly LocalizationService text;
    private readonly OutputModeSegmentControl outputBar;
    private readonly DispatcherTimer timer;
    private CancellationTokenSource? pageCts;
    private bool isRefreshing;
    private bool connected;

    private readonly TextBlock heroTitle = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock heroSub = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border heroBadge = new()
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4, 10, 4),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock heroBadgeText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly Button heroCta = new() { VerticalAlignment = VerticalAlignment.Center };

    public OverviewPage(DaemonClient daemon, Action<string> navigate, Window window, SpotlightEffects effects, LocalizationService localization)
    {
        this.daemon = daemon;
        this.navigate = navigate;
        this.text = localization;
        InitializeComponent();

        PageTitleText.Text = localization.T("nav.overview");
        PageSubtitleText.Text = localization.T("overview.subtitle");
        RefreshBtn.Content = localization.T("common.refresh");
        AudioSectionTitle.Text = localization.T("audio.mode.header");
        QuickActionsTitle.Text = localization.T("overview.quick_actions");
        SessionDevicesTitle.Text = L("Session devices", "Thiết bị trong phiên");
        OpenSyncBtn.Content = localization.T("audio.sync.title");
        AudioEndpointTitle.Text = L("Checking audio output…", "Đang kiểm tra đầu ra âm thanh…");
        AudioSyncSummaryText.Text = "—";
        ActivePhoneVideoIconHost.Content = NskIcon.Create("play");
        ReturnPhoneVideoBtn.Content = L("Stop on iPhone & return to PC", "Ngắt video ĐT → Về PC");

        outputBar = new OutputModeSegmentControl(localization);
        outputBar.ModeSelected += OnOutputModeSelected;
        OutputModeBarHost.Content = outputBar;

        BuildHeroBanner(window, effects);
        BuildQuickActions();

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

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private void BuildHeroBanner(Window window, SpotlightEffects effects)
    {
        heroBadge.Child = heroBadgeText;
        heroTitle.Text = "BackThread";
        heroSub.Text = L("Checking connection…", "Đang kiểm tra kết nối…");
        heroBadgeText.Text = L("Waiting", "Đang chờ");
        heroCta.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        heroCta.Content = text.T("overview.pair_cta");
        heroCta.Click += (_, _) => navigate(connected ? "audio" : "devices");

        var iconHost = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(10),
            Background = ResBrush("NskAccentSubtleBrush"),
            Child = NskIcon.Create("phone_laptop", filled: true)
        };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleRow.Children.Add(heroTitle);
        titleRow.Children.Add(heroBadge);

        var textCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(titleRow);
        textCol.Children.Add(heroSub);

        var heroGrid = new Grid { ColumnSpacing = 16 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconHost, 0);
        Grid.SetColumn(textCol, 1);
        Grid.SetColumn(heroCta, 2);
        heroGrid.Children.Add(iconHost);
        heroGrid.Children.Add(textCol);
        heroGrid.Children.Add(heroCta);

        var spotlight = new SpotlightBanner { Body = heroGrid };
        spotlight.Attach(window, effects);
        MixerBannerContent.Content = spotlight;
    }

    private void BuildQuickActions()
    {
        QuickActionsStack.Children.Clear();
        QuickActionsStack.Children.Add(MakeQuickRow("play", L("Media & PiP", "Media & Phát sang ĐT"), L("Send video URL or return playback to PC", "Gửi link video hoặc kéo video từ ĐT về PC"), "media"));
        QuickActionsStack.Children.Add(MakeQuickRow("alert", text.T("overview.quick.notifications"), text.T("overview.quick.notifications_desc"), "notifications"));
        QuickActionsStack.Children.Add(MakeQuickRow("grid", text.T("overview.quick.deck"), text.T("overview.quick.deck_desc"), "deck"));
        QuickActionsStack.Children.Add(MakeQuickRow("qr_code", text.T("overview.quick.pair"), text.T("overview.quick.pair_desc"), "devices"));
        QuickActionsStack.Children.Add(MakeQuickRow("apps", L("Manage modules", "Quản lý module"), L("Toggle active features on demand", "Bật hoặc tắt các tính năng mở rộng"), "modules"));
    }

    private Button MakeQuickRow(string iconName, string title, string desc, string route)
    {
        var grid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            Background = ResBrush("NskAccentSubtleBrush"),
            Child = NskIcon.Create(iconName)
        };
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        labels.Children.Add(new TextBlock
        {
            Text = desc,
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
        });
        var chevron = NskIcon.Create("chevron_right");
        chevron.VerticalAlignment = VerticalAlignment.Center;
        chevron.Opacity = 0.6;
        chevron.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(labels, 1);
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(icon);
        grid.Children.Add(labels);
        grid.Children.Add(chevron);

        var btn = new Button
        {
            Content = grid,
            Style = (Style)Application.Current.Resources["QuickActionCardButtonStyle"]
        };
        btn.PointerEntered += (_, _) => chevron.Opacity = 1.0;
        btn.PointerExited += (_, _) => chevron.Opacity = 0.6;
        btn.PointerCanceled += (_, _) => chevron.Opacity = 0.6;
        btn.Click += (_, _) => navigate(route);
        return btn;
    }

    private void OnDashboardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 740;
        if (compact)
        {
            LeftCol.Width = new GridLength(1, GridUnitType.Star);
            RightCol.Width = new GridLength(0);
            Grid.SetColumn(AudioColumnPanel, 0);
            Grid.SetRow(AudioColumnPanel, 0);
            Grid.SetColumn(QuickActionsPanel, 0);
            Grid.SetRow(QuickActionsPanel, 1);
        }
        else
        {
            LeftCol.Width = new GridLength(7, GridUnitType.Star);
            RightCol.Width = new GridLength(5, GridUnitType.Star);
            Grid.SetColumn(AudioColumnPanel, 0);
            Grid.SetRow(AudioColumnPanel, 0);
            Grid.SetColumn(QuickActionsPanel, 1);
            Grid.SetRow(QuickActionsPanel, 0);
        }
    }

    private async void OnOutputModeSelected(object? sender, string mode)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.AudioModeSet, new AudioModeRequest(mode));
            string warning = res.Str("warning", "");
            if (!string.IsNullOrWhiteSpace(warning) && warning != "—")
            {
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = L("Audio routing warning", "Lưu ý đầu ra âm thanh");
                StatusInfoBar.Message = warning;
                StatusInfoBar.IsOpen = true;
            }
            else
            {
                StatusInfoBar.IsOpen = false;
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Unable to change output mode", "Không thể đổi chế độ phát");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnOpenAudioClick(object sender, RoutedEventArgs e) => navigate("audio");

    private async void OnReturnPhoneVideoClick(object sender, RoutedEventArgs e)
    {
        ReturnPhoneVideoBtn.IsEnabled = false;
        try
        {
            await daemon.CallAsync(DaemonOperations.MediaReturn, new MediaReturnRequest(true));
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = L("Returned to PC", "Đã đưa video về PC");
            StatusInfoBar.Message = L("Stopped video on iPhone and resumed Windows audio.", "Đã ngắt video trên iPhone và khôi phục phát trên máy tính.");
            StatusInfoBar.IsOpen = true;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = L("Unable to return video to PC", "Không thể ngắt video về PC");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            ReturnPhoneVideoBtn.IsEnabled = true;
        }
    }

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
            var audio = await daemon.CallAsync(DaemonOperations.AudioState, ct: ct);
            var sync = await daemon.CallAsync(DaemonOperations.AudioSyncStatus, ct: ct);
            var mixer = await daemon.CallAsync(DaemonOperations.AudioMixerList, ct: ct);
            ct.ThrowIfCancellationRequested();

            try
            {
                var media = await daemon.CallAsync(DaemonOperations.MediaStatus, ct: ct);
                UpdateActivePhoneVideoBanner(media);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                ActivePhoneVideoBanner.Visibility = Visibility.Collapsed;
            }

            string state = status.Str("state", "disconnected");
            string route = status.Str("activeRoute", "None");
            string deviceName = status.Str("activeDeviceName", "iPhone");
            string rtt = status.Num("rttMilliseconds") is double r ? $"{r:0} ms" : "";
            double? bat = status.Num("telemetry.iphoneBatteryPercent");

            connected = string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase);
            heroTitle.Text = connected ? deviceName : L("No iPhone connected", "Chưa kết nối iPhone");
            heroBadgeText.Text = connected ? L("Active", "Đang hoạt động") : L("Ready", "Sẵn sàng");
            heroBadge.Background = ResBrush(connected ? "NskStatusSuccessBgBrush" : "NskStatusOfflineBgBrush");
            heroBadgeText.Foreground = ResBrush(connected ? "NskStatusSuccessFgBrush" : "NskStatusOfflineFgBrush");
            heroCta.Content = connected ? text.T("overview.audio_cta") : text.T("overview.pair_cta");

            if (connected)
            {
                var parts = new List<string> { route };
                if (!string.IsNullOrEmpty(rtt)) parts.Add(rtt);
                if (bat is double b) parts.Add(L($"Battery {b:0}%", $"Pin {b:0}%"));
                heroSub.Text = string.Join(" · ", parts);
            }
            else
            {
                heroSub.Text = L("Scan a QR code in Devices or plug in a USB cable.", "Quét mã QR trong mục Thiết bị hoặc cắm cáp USB.");
            }

            string mode = audio.Str("mode", status.Str("audioOutputMode", "Both"));
            outputBar.SetSelectedMode(mode);
            string epName = audio.Str("deviceName", L("Windows Speakers", "Loa Windows"));
            AudioEndpointTitle.Text = epName;

            bool syncEn = sync.Bool("enabled");
            double targetMs = sync.Num("targetGroupLatencyMs") ?? 0;
            AudioSyncSummaryText.Text = syncEn
                ? L($"Sync enabled · Target ~{targetMs:0} ms", $"Đang đồng bộ độ trễ · Mục tiêu ~{targetMs:0} ms")
                : L("Low-latency direct audio (sync off)", "Độ trễ thấp trực tiếp (chưa bật đồng bộ)");

            string audioWarn = audio.Str("warning", "");
            if (!string.IsNullOrWhiteSpace(audioWarn) && audioWarn != "—")
            {
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = L("Audio routing warning", "Lưu ý đầu ra âm thanh");
                StatusInfoBar.Message = audioWarn;
                StatusInfoBar.IsOpen = true;
            }
            else if (StatusInfoBar.Severity == InfoBarSeverity.Error)
            {
                StatusInfoBar.IsOpen = false;
            }

            RenderQuickMixer(mixer);
            RenderSessionDevices(connected ? deviceName : L("No iPhone paired", "Chưa kết nối iPhone"),
                connected ? route : L("Ready", "Chờ ghép nối"),
                connected ? (string.IsNullOrEmpty(rtt) ? route : rtt) : L("USB / QR", "USB / QR"),
                epName);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            connected = false;
            ActivePhoneVideoBanner.Visibility = Visibility.Collapsed;
            heroTitle.Text = L("Service unavailable", "Dịch vụ nền chưa sẵn sàng");
            heroBadgeText.Text = text.T("common.offline");
            heroBadge.Background = ResBrush("NskStatusOfflineBgBrush");
            heroBadgeText.Foreground = ResBrush("NskStatusOfflineFgBrush");
            heroSub.Text = ex.Message;
            RenderSessionDevices(L("No iPhone paired", "Chưa kết nối iPhone"), L("Offline", "Ngoại tuyến"), "—", L("This PC", "Máy này"));
        }
        finally
        {
            isRefreshing = false;
        }
    }

    private void UpdateActivePhoneVideoBanner(System.Text.Json.JsonElement media)
    {
        string owner = media.Str("owner", "WindowsOwned");
        bool isPending = string.Equals(owner, "TransferPending", StringComparison.OrdinalIgnoreCase);
        bool isPhone = string.Equals(owner, "iPhoneOwned", StringComparison.OrdinalIgnoreCase);
        if (!isPhone && !isPending)
        {
            ActivePhoneVideoBanner.Visibility = Visibility.Collapsed;
            return;
        }

        string title = media.Str("title", "");
        string stage = media.Str("stage", "Confirmed");
        ActivePhoneVideoTitle.Text = string.IsNullOrWhiteSpace(title) || title == "—"
            ? L("Video is playing on iPhone", "Video đang phát trên iPhone")
            : L($"Playing on iPhone: {title}", $"Đang phát trên iPhone: {title}");
        ActivePhoneVideoSub.Text = isPending
            ? L("Handing off to iPhone… click to cancel and return to PC.", "Đang chuyển sang iPhone… bấm để ngắt và đưa về PC.")
            : L($"Independent playback ({stage}). Click to stop iPhone video and resume on PC.", $"Đang phát độc lập trên ĐT ({stage}). Bấm để ngắt video ĐT và trả về PC.");
        ReturnPhoneVideoBtn.Content = L("Stop on iPhone & return to PC", "Ngắt video ĐT → Về PC");
        ActivePhoneVideoBanner.Visibility = Visibility.Visible;
    }

    private void RenderQuickMixer(System.Text.Json.JsonElement mixer)
    {
        QuickMixerList.Children.Clear();
        var sessions = mixer.Items("sessions").Take(3).ToArray();
        if (sessions.Length == 0)
        {
            QuickMixerList.Children.Add(new TextBlock
            {
                Text = L("No active Windows audio sessions yet.", "Chưa có ứng dụng nào đang phát âm thanh trên Windows."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
            return;
        }

        foreach (var s in sessions)
        {
            int pid = (int)(s.Num("processId") ?? 0);
            double vol = (s.Num("volumeScalar") ?? 1.0) * 100.0;
            string name = s.Str("displayName", s.Str("processName", $"App {pid}"));

            var row = new StackPanel { Spacing = 2 };
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
            var pct = new TextBlock { Text = $"{vol:0}%", Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"] };
            Grid.SetColumn(title, 0);
            Grid.SetColumn(pct, 1);
            head.Children.Add(title);
            head.Children.Add(pct);

            var slider = new Slider { Minimum = 0, Maximum = 100, Value = Math.Clamp(vol, 0, 100), HorizontalAlignment = HorizontalAlignment.Stretch };
            slider.ValueChanged += async (_, args) =>
            {
                pct.Text = $"{args.NewValue:0}%";
                try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new AudioMixerRequest(pid, Volume: (float)(args.NewValue / 100.0))); }
                catch { }
            };

            row.Children.Add(head);
            row.Children.Add(slider);
            QuickMixerList.Children.Add(row);
        }
    }

    private void RenderSessionDevices(string phoneName, string phoneState, string phoneMetric, string pcOutputName)
    {
        SessionDevicesGrid.Children.Clear();
        var items = new (string Icon, string Title, string Sub, string Tag)[]
        {
            ("phone", phoneName, phoneState, phoneMetric),
            ("desktop", Environment.MachineName, L("Primary audio source", "Nguồn phát chính"), pcOutputName),
            ("wifi_1", L("Local LAN & USB", "Mạng nội bộ & USB"), L("Ready for audio & sync", "Sẵn sàng âm thanh & đồng bộ"), "TLS")
        };

        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ico = NskIcon.Create(item.Icon);
            ico.VerticalAlignment = VerticalAlignment.Center;
            var txt = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            txt.Children.Add(new TextBlock { Text = item.Sub, Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"], TextTrimming = TextTrimming.CharacterEllipsis });
            var tag = new TextBlock
            {
                Text = item.Tag,
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"],
                MaxWidth = 100,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(ico, 0);
            Grid.SetColumn(txt, 1);
            Grid.SetColumn(tag, 2);
            g.Children.Add(ico);
            g.Children.Add(txt);
            g.Children.Add(tag);

            var card = new Border
            {
                Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                Child = g
            };
            Grid.SetColumn(card, i);
            SessionDevicesGrid.Children.Add(card);
        }
    }

    private static Brush ResBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) && val is Brush b
            ? b
            : (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
}
