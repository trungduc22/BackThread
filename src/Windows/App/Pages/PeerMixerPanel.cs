using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI.Text;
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
    private readonly TextBlock emptyNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? lifetime;
    private bool busy;

    internal PeerMixerPanel(DaemonClient daemon, LocalizationService text, bool editing)
    {
        this.daemon = daemon;
        this.text = text;
        this.editing = editing;
        emptyNote.Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"];

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(emptyNote);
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
        if (state.Replace(peers))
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
            emptyNote.Text = ex.Message;
            emptyNote.Visibility = Visibility.Visible;
        }
        finally
        {
            busy = false;
        }
    }

    private void Render()
    {
        rows.Children.Clear();
        if (state.Peers.Count == 0)
        {
            emptyNote.Text = L("No active peer devices connected.", "Hiện chưa có thiết bị nào đang kết nối.");
            emptyNote.Visibility = Visibility.Visible;
            return;
        }
        emptyNote.Visibility = Visibility.Collapsed;
        foreach (var peer in state.Peers)
            rows.Children.Add(CreateRow(peer));
    }

    private UIElement CreateRow(DashboardPeer peer)
    {
        var body = new StackPanel { Spacing = 8 };
        string selected = peer.Selected ? L(" · Active", " · Đang phát chính") : "";

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelPanel = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labelPanel.Children.Add(new TextBlock
        {
            Text = $"{peer.PcId} ({peer.Route}){selected}",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        labelPanel.Children.Add(new TextBlock
        {
            Text = peer.DeviceId,
            Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
        });

        var select = Command(peer.Selected ? L("Selected", "Đang chọn") : L("Select", "Chọn"), "checkmark_circle", async ct =>
        {
            await daemon.CallAsync<PeerTargetRequest, DashboardPeer>(DaemonOperations.PeersSelect, state.Target(peer), ct);
            await ReadAsync(ct);
        });
        select.IsEnabled = !peer.Selected;
        Grid.SetColumn(labelPanel, 0);
        Grid.SetColumn(select, 1);
        header.Children.Add(labelPanel);
        header.Children.Add(select);
        body.Children.Add(header);

        if (editing && peer.MixerSupported)
        {
            var volume = new NumberBox
            {
                Value = peer.Gain,
                Minimum = 0,
                Maximum = PeerMixerState.MaxGain,
                SmallChange = 0.05,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                Header = L("Gain (0–1.5)", "Âm lượng (0–1,5)"),
                MinWidth = 148
            };
            AutomationProperties.SetName(volume, L($"Gain for {peer.PcId}", $"Âm lượng cho {peer.PcId}"));

            var audio = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var applyBtn = Command(L("Apply", "Áp dụng"), "checkmark_circle", async ct =>
            {
                await daemon.CallAsync<PeerGainUpdate, DashboardPeer>(DaemonOperations.PeersAudioGainSet,
                    state.SetGain(peer, volume.Value), ct);
                await ReadAsync(ct);
            });
            var muteBtn = Command(peer.Muted ? L("Unmute", "Bật tiếng") : L("Mute", "Tắt tiếng"),
                peer.Muted ? "speaker_2" : "speaker_mute", async ct =>
                {
                    await daemon.CallAsync<PeerMuteUpdate, DashboardPeer>(DaemonOperations.PeersAudioMuteSet,
                        state.SetMute(peer), ct);
                    await ReadAsync(ct);
                });

            audio.Children.Add(volume);
            audio.Children.Add(applyBtn);
            audio.Children.Add(muteBtn);
            body.Children.Add(audio);
        }
        else if (editing)
        {
            body.Children.Add(new TextBlock
            {
                Text = L("Per-peer gain and mute unavailable.", "Thiết bị chưa hỗ trợ chỉnh âm lượng riêng."),
                Style = (Style)Application.Current.Resources["SettingsDescriptionStyle"]
            });
        }

        return new Border
        {
            Child = body,
            Style = (Style)Application.Current.Resources["SettingsRowBorderStyle"]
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
}
