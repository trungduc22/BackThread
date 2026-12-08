using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

public sealed partial class MediaPipPage : Page
{
    private readonly DaemonClient daemon;
    private readonly DispatcherTimer timer;
    private CancellationTokenSource? pageCts;
    private bool isRefreshing;

    public MediaPipPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();
        MediaIconHost.Content = NskIcon.Create("play");

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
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

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void OnPrevClick(object sender, RoutedEventArgs e) => await SendCommandAsync("previous");
    private async void OnPlayPauseClick(object sender, RoutedEventArgs e) => await SendCommandAsync("toggle");
    private async void OnNextClick(object sender, RoutedEventArgs e) => await SendCommandAsync("next");

    private async Task SendCommandAsync(string command)
    {
        try
        {
            await daemon.CallAsync(DaemonOperations.MediaCommand, new MediaCommandRequest(command));
            await Task.Delay(250);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Media command failed", ex.Message);
        }
    }

    private async void OnSendMediaClick(object sender, RoutedEventArgs e)
    {
        string url = MediaUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            var res = await daemon.CallAsync(DaemonOperations.MediaSubmit, new MediaSubmitRequest(url));
            ShowStatus(InfoBarSeverity.Success, "Handoff requested", $"Stage: {res.Str("stage")} · Mode: {res.Str("mode")}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Handoff failed", ex.Message);
        }
    }

    private async void OnOffloadCurrentClick(object sender, RoutedEventArgs e)
    {
        OffloadCurrentBtn.IsEnabled = false;
        try
        {
            ShowStatus(InfoBarSeverity.Informational, "Đang lấy luồng video...", "Đang tìm và gửi video đang phát sang iPhone (PC không gánh băng thông phát).");
            var res = await daemon.CallAsync(DaemonOperations.MediaSubmit, new MediaSubmitRequest("", OffloadCurrent: true));
            ShowStatus(InfoBarSeverity.Success, "Đã chuyển sang iPhone", $"Trạng thái: {res.Str("stage")} · Chế độ: {res.Str("mode")}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Không chuyển được sang iPhone", ex.Message);
        }
        finally
        {
            OffloadCurrentBtn.IsEnabled = true;
        }
    }

    private async void OnReturnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.MediaReturn, new MediaReturnRequest(true));
            ShowStatus(InfoBarSeverity.Informational, "Returned to Windows", $"Playback owner: {res.Str("owner")}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Return failed", ex.Message);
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
            var media = await daemon.CallAsync(DaemonOperations.MediaStatus, ct: ct);
            if (ct.IsCancellationRequested)
                return;
            string owner = media.Str("owner", "WindowsOwned");
            string mode = media.Str("mode", "LivePcm");
            string stage = media.Str("stage", "Idle");
            bool phoneOwned = string.Equals(owner, "iPhoneOwned", StringComparison.OrdinalIgnoreCase);

            string title = phoneOwned ? media.Str("title", "") : media.Str("session.title", "");
            string artist = phoneOwned ? media.Str("artist", "") : media.Str("session.artist", "");
            string source = phoneOwned ? "iPhone External PiP" : CleanSource(media.Str("session.source", ""));
            bool playing = phoneOwned
                ? media.Bool("isPlaying")
                : string.Equals(media.Str("session.state", ""), "Playing", StringComparison.OrdinalIgnoreCase);
            bool hasSession = !string.IsNullOrWhiteSpace(title) && title != "—";

            TrackTitleText.Text = hasSession ? title : "Nothing playing";
            TrackSubtitleText.Text = hasSession
                ? (!string.IsNullOrWhiteSpace(artist) && artist != "—" ? $"{artist} · {source}" : source)
                : "Play media on Windows or hand off a URL to iPhone.";
            HandoffStateText.Text = phoneOwned
                ? $"Playing directly on iPhone ({stage})"
                : "Windows playback active";

            PlayPauseBtn.Content = playing ? "⏸" : "▶";
            PlayPauseBtn.IsEnabled = hasSession || phoneOwned;
            PrevBtn.IsEnabled = !phoneOwned && media.Bool("session.canPrevious");
            NextBtn.IsEnabled = !phoneOwned && media.Bool("session.canNext");
            bool highlightReturn = phoneOwned || string.Equals(owner, "TransferPending", StringComparison.OrdinalIgnoreCase);
            ReturnToPcBtn.Style = highlightReturn
                ? (Style)Application.Current.Resources["AccentButtonStyle"]
                : null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Unable to read media status", ex.Message);
        }
        finally
        {
            isRefreshing = false;
        }
    }

    private static string CleanSource(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "—")
            return "Windows Media";
        string trimmed = raw.Split('!').FirstOrDefault() ?? raw;
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        string[] known = ["Thorium", "Spotify", "Chrome", "Edge", "Firefox", "Brave", "Vivaldi", "Opera", "CocCoc", "Arc", "Zen", "VLC", "PotPlayer", "mpv"];
        foreach (string app in known)
        {
            if (trimmed.Contains(app, StringComparison.OrdinalIgnoreCase))
                return app;
        }
        int dotIdx = trimmed.IndexOf('.');
        if (dotIdx > 0 && dotIdx < trimmed.Length - 1)
        {
            string prefix = trimmed[..dotIdx];
            if (prefix.All(char.IsLetter))
                return prefix;
        }
        return "Windows Media";
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
