using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App.Pages;

internal sealed partial class PeerMixerPanel : UserControl
{
    private readonly DaemonClient daemon;
    private readonly LocalizationService text;
    private readonly bool editing;
    private readonly PeerMixerState state = new();
    private readonly StackPanel rows = new() { Spacing = 8 };
    private readonly InfoBar status = new() { Severity = InfoBarSeverity.Informational };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? lifetime;
    private bool busy;

    internal PeerMixerPanel(DaemonClient daemon, LocalizationService text, bool editing)
    {
        this.daemon = daemon;
        this.text = text;
        this.editing = editing;
        var body = new StackPanel { Spacing = 10 };
        var refresh = new Button { Content = L("Refresh peers", "Làm mới thiết bị") };
        refresh.Click += async (_, _) => await RefreshAsync();
        body.Children.Add(new TextBlock { Text = L("Multi-PC audio", "Âm thanh đa PC"), FontSize = 20 });
        body.Children.Add(refresh);
        body.Children.Add(status);
        body.Children.Add(rows);
        Content = body;
        timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            if (lifetime is not null)
                return;
            lifetime = new CancellationTokenSource();
            timer.Start();
            Render();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            timer.Stop();
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            state.Replace([]);
            rows.Children.Clear();
        };
    }

    private string L(string en, string vi) => text.IsVietnamese ? vi : en;

    private async Task RefreshAsync() => await RunAsync(ReadAsync);

    private async Task ReadAsync(CancellationToken ct)
    {
        var peers = await daemon.CallAsync<EmptyRequest, DashboardPeer[]>(DaemonOperations.PeersList, default, ct);
        ct.ThrowIfCancellationRequested();
        if (state.Replace(peers) || status.Severity == InfoBarSeverity.Warning)
            Render();
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (busy || lifetime is null)
            return;
        busy = true;
        var ct = lifetime.Token;
        try
        {
            await action(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                return;
            state.Replace([]);
            Render();
            Show(ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            busy = false;
        }
    }

    private void Render()
    {
        rows.Children.Clear();
        status.IsOpen = false;
        if (state.Peers.Count == 0)
        {
            Show(L("No active peers", "Không có thiết bị đang kết nối"), InfoBarSeverity.Informational);
            return;
        }
        foreach (var peer in state.Peers)
            rows.Children.Add(CreateRow(peer));
    }

    private UIElement CreateRow(DashboardPeer peer)
    {
        var body = new StackPanel { Spacing = 8 };
        string selected = peer.Selected ? L(" · Selected", " · Đang chọn") : "";
        body.Children.Add(new TextBlock
        {
            Text = $"{peer.PcId} · {peer.Route} · {peer.PacketMs} ms{selected}",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        body.Children.Add(new TextBlock
        {
            Text = L($"Device {peer.DeviceId} · Generation {peer.Generation}", $"Thiết bị {peer.DeviceId} · Thế hệ {peer.Generation}"),
            TextWrapping = TextWrapping.Wrap
        });
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var select = Command(L("Select", "Chọn"), "checkmark_circle", async ct =>
        {
            await daemon.CallAsync<PeerTargetRequest, DashboardPeer>(DaemonOperations.PeersSelect, state.Target(peer), ct);
            await ReadAsync(ct);
        });
        select.IsEnabled = !peer.Selected;
        commands.Children.Add(select);
        commands.Children.Add(Command(L("Lease details", "Chi tiết phiên"), "info", async ct =>
        {
            var lease = await daemon.CallAsync<PeerTargetRequest, DashboardPeerLease>(
                DaemonOperations.PeersLeaseStatus, state.Target(peer), ct);
            ct.ThrowIfCancellationRequested();
            Show(L($"Generation {lease.Peer.Generation} · TTL {lease.TtlSeconds}s · {string.Join(", ", lease.Capabilities)}",
                $"Thế hệ {lease.Peer.Generation} · TTL {lease.TtlSeconds}s · {string.Join(", ", lease.Capabilities)}"),
                InfoBarSeverity.Informational);
        }));
        body.Children.Add(commands);
        if (editing && peer.MixerSupported)
        {
            var volume = new NumberBox
            {
                Value = peer.Gain, Minimum = 0, Maximum = PeerMixerState.MaxGain, SmallChange = 0.05,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                Header = L("Gain (0–1.5)", "Độ khuếch đại (0–1,5)"),
                Width = 132
            };
            AutomationProperties.SetName(volume, L($"Gain for {peer.PcId}", $"Độ khuếch đại của {peer.PcId}"));
            var audio = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            audio.Children.Add(volume);
            audio.Children.Add(Command(L("Apply gain", "Áp dụng"), "checkmark_circle", async ct =>
            {
                await daemon.CallAsync<PeerGainUpdate, DashboardPeer>(DaemonOperations.PeersAudioGainSet,
                    state.SetGain(peer, volume.Value), ct);
                await ReadAsync(ct);
            }));
            audio.Children.Add(Command(peer.Muted ? L("Unmute", "Bật tiếng") : L("Mute", "Tắt tiếng"),
                peer.Muted ? "speaker_2" : "speaker_mute", async ct =>
                {
                    await daemon.CallAsync<PeerMuteUpdate, DashboardPeer>(DaemonOperations.PeersAudioMuteSet,
                        state.SetMute(peer), ct);
                    await ReadAsync(ct);
                }));
            body.Children.Add(audio);
        }
        else if (editing)
            body.Children.Add(new TextBlock { Text = L("Per-peer gain and mute unavailable", "Thiết bị chưa hỗ trợ chỉnh âm lượng riêng") });

        return new Border
        {
            Child = body, Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
        };
    }

    private Button Command(string label, string icon, Func<CancellationToken, Task> execute)
    {
        var body = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        body.Children.Add(NskIcon.Create(icon));
        body.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = body, VerticalAlignment = VerticalAlignment.Bottom };
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) => await RunAsync(execute);
        return button;
    }

    private void Show(string message, InfoBarSeverity severity)
    {
        status.Message = message;
        status.Severity = severity;
        status.IsOpen = true;
    }
}
