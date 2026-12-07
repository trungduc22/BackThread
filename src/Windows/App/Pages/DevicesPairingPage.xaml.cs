using System.Runtime.InteropServices.WindowsRuntime;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace BackThread.App.Pages;

public sealed partial class DevicesPairingPage : Page
{
    private readonly DaemonClient daemon;
    private readonly LocalizationService loc;

    public DevicesPairingPage(DaemonClient daemon, LocalizationService? loc = null)
    {
        this.daemon = daemon;
        this.loc = loc ?? new LocalizationService();
        InitializeComponent();
        Loaded += async (_, _) => await RefreshDevicesAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async void OnStartPairingClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var session = await daemon.CallAsync<EmptyRequest, PairingSession>(DaemonOperations.LanPairStart, default);
            var panel = new StackPanel { Spacing = 12, MaxWidth = 420 };

            string base64 = session.QrPngBase64;
            if (!string.IsNullOrEmpty(base64))
            {
                byte[] bytes = Convert.FromBase64String(base64);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);

                panel.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    Padding = new Thickness(12),
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new Image { Source = bmp, Width = 200, Height = 200 }
                });
            }

            string checkCode = session.HumanCheckCode;
            var hosts = session.Hosts;

            panel.Children.Add(new TextBlock
            {
                Text = $"Verification code: {checkCode}",
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                HorizontalAlignment = HorizontalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"Port {session.Port} · Hosts: {string.Join(", ", hosts)}",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = "TLS SHA-256: " + session.Fingerprint,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Open BackThread on your iPhone, go to Settings → Pair via QR, and scan this code. Valid for 5 minutes (single use).",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.75
            });
            if (session.OmniPushEnabled)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "OmniPush auto-pairing is enabled — scanning this QR will also provision OmniPush on your iPhone.",
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.85
                });
            }

            var dialog = new ContentDialog
            {
                Title = "Pair iPhone over Wi-Fi",
                Content = panel,
                CloseButtonText = "Done",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Pairing failed", ex.Message);
        }
    }

    private async Task RefreshDevicesAsync()
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.LanDevicesList);
            DevicesListPanel.Children.Clear();
            var devices = res.Items("devices").ToArray();

            if (devices.Length == 0)
            {
                DevicesListPanel.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                    Child = new TextBlock
                    {
                        Text = "No paired devices yet. Connect via USB cable or select Pair new iPhone (QR).",
                        Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                    }
                });
                return;
            }

            foreach (var dev in devices)
            {
                string id = dev.Str("deviceId", "");
                string name = dev.Str("name", "iPhone");
                bool revoked = dev.Bool("revoked");
                bool isSimulated = string.Equals(id, "simulator", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(dev.Str("lastRoute", ""), "Localhost", StringComparison.OrdinalIgnoreCase);

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var icon = new FontIcon
                {
                    Glyph = "\uE8EA",
                    FontSize = 20,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(icon, 0);
                row.Children.Add(icon);

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                string badges = (isSimulated ? $" [{loc.T("devices.simulated_badge")}]" : "") +
                    (revoked ? $" — {loc.T("devices.revoked_badge")}" : "");
                info.Children.Add(new TextBlock
                {
                    Text = $"{name} ({dev.Str("capabilityTier", "Compact")}){badges}",
                    Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"Route: {dev.Str("lastRoute")} · iOS {dev.Str("iosVersion", "?")} · Battery {dev.Str("batteryLevel", "?")}% · Thermal: {dev.Str("thermalState", "nominal")}",
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                if (!string.IsNullOrEmpty(id))
                {
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                    if (!revoked)
                    {
                        var revokeBtn = new Button { Content = loc.T("devices.revoke") };
                        revokeBtn.Click += async (_, _) => await ConfirmRevokeAsync(id, name);
                        actions.Children.Add(revokeBtn);
                    }
                    var removeBtn = new Button { Content = loc.T("devices.remove") };
                    removeBtn.Click += async (_, _) => await ConfirmRemoveAsync(id, name);
                    actions.Children.Add(removeBtn);
                    Grid.SetColumn(actions, 2);
                    row.Children.Add(actions);
                }

                DevicesListPanel.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"],
                    Child = row
                });
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("devices.load_error"), ex.Message);
        }
    }

    private async Task ConfirmRevokeAsync(string deviceId, string deviceName)
    {
        var dialog = new ContentDialog
        {
            Title = loc.F("devices.revoke.title", deviceName),
            Content = loc.T("devices.revoke.body"),
            PrimaryButtonText = loc.T("devices.revoke"),
            CloseButtonText = loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            await daemon.CallAsync(DaemonOperations.LanDevicesRevoke, new DeviceRequest(deviceId));
            ShowStatus(InfoBarSeverity.Success, loc.T("devices.revoke.success"), loc.F("devices.revoke.success_body", deviceName));
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("devices.revoke"), ex.Message);
        }
    }

    private async Task ConfirmRemoveAsync(string deviceId, string deviceName)
    {
        var dialog = new ContentDialog
        {
            Title = loc.F("devices.remove.title", deviceName),
            Content = loc.T("devices.remove.body"),
            PrimaryButtonText = loc.T("devices.remove"),
            CloseButtonText = loc.T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            await daemon.CallAsync(DaemonOperations.LanDevicesRemove, new DeviceRequest(deviceId));
            ShowStatus(InfoBarSeverity.Success, loc.T("devices.remove.success"), loc.F("devices.remove.success_body", deviceName));
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, loc.T("devices.remove"), ex.Message);
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
