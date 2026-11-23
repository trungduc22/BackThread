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

    public DevicesPairingPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshDevicesAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async void OnStartPairingClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var session = await daemon.CallAsync(DaemonOperations.LanPairStart);
            var panel = new StackPanel { Spacing = 12, MaxWidth = 420 };

            string base64 = session.Str("qrPngBase64", "");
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

            string checkCode = session.Str("humanCheckCode", "—");
            var hosts = session.Items("hosts").Select(h => h.GetString()).Where(h => !string.IsNullOrWhiteSpace(h));

            panel.Children.Add(new TextBlock
            {
                Text = $"Verification code: {checkCode}",
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                HorizontalAlignment = HorizontalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"Port {session.Str("port")} · Hosts: {string.Join(", ", hosts)}",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = "TLS SHA-256: " + session.Str("fingerprint"),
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

                var row = new Grid { ColumnSpacing = 16 };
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
                info.Children.Add(new TextBlock
                {
                    Text = $"{name} ({dev.Str("capabilityTier", "Compact")})" + (revoked ? " — Revoked" : ""),
                    Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
                });
                info.Children.Add(new TextBlock
                {
                    Text = $"Last route: {dev.Str("lastRoute")} · iOS {dev.Str("iosVersion", "?")} · Battery {dev.Str("batteryLevel", "?")}% · Thermal: {dev.Str("thermalState", "nominal")}",
                    Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                if (!revoked && !string.IsNullOrEmpty(id))
                {
                    var revokeBtn = new Button { Content = "Revoke", VerticalAlignment = VerticalAlignment.Center };
                    revokeBtn.Click += async (_, _) => await ConfirmRevokeAsync(id, name);
                    Grid.SetColumn(revokeBtn, 2);
                    row.Children.Add(revokeBtn);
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
            ShowStatus(InfoBarSeverity.Error, "Unable to load devices", ex.Message);
        }
    }

    private async Task ConfirmRevokeAsync(string deviceId, string deviceName)
    {
        var dialog = new ContentDialog
        {
            Title = $"Revoke {deviceName}?",
            Content = "This device will be disconnected and will need to pair again before reconnecting over Wi-Fi.",
            PrimaryButtonText = "Revoke",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            await daemon.CallAsync(DaemonOperations.LanDevicesRevoke, new { deviceId });
            ShowStatus(InfoBarSeverity.Success, "Device revoked", $"{deviceName} has been revoked.");
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Revoke failed", ex.Message);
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
