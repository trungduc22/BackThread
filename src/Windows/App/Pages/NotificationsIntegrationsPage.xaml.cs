using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.Abstractions.Notifications;

namespace BackThread.App.Pages;

public sealed partial class NotificationsIntegrationsPage : Page
{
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
}
