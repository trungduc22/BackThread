using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using BackThread.App.Services;
using BackThread.Desktop;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace BackThread.App.Pages;

public sealed partial class MediaAudioPage : Page
{
    private const double IdleDimDelaySeconds = 6.0;
    private const double AmbientDimDurationSeconds = 1.0;
    private const double AmbientWakeDurationSeconds = 0.35;

    private readonly DaemonClient daemon;
    private readonly DispatcherTimer pollTimer;
    private readonly DispatcherTimer progressTimer;
    private readonly DispatcherTimer idleDimTimer;

    private Color primaryColor = ArtworkPaletteExtractor.DefaultPrimary;
    private Color secondaryColor = ArtworkPaletteExtractor.DefaultSecondary;
    private Color accentColor = Color.FromArgb(255, 125, 211, 252);

    private string? lastArtworkBase64;
    private string? lastTrackKey;
    private string activeAudioMode = "Both";
    private bool isPlaying;
    private double anchorPos;
    private double anchorDur;
    private long anchorTickMs;

    // Smooth 1.0s color + opacity interpolation state (runs only during transitions -> 0% idle CPU)
    private bool ambientDimmed;
    private bool animating;
    private Color animFromStart, animFromEnd, animToStart, animToEnd;
    private double animFromDockOpacity, animToDockOpacity, animFromHeroOpacity, animToHeroOpacity;
    private long animStartTimestamp;
    private double animDurationSec;

    public event Action<bool>? AmbientDimChanged;

    public MediaAudioPage(DaemonClient daemon)
    {
        this.daemon = daemon;
        InitializeComponent();

        var (s0, e0) = ArtworkPaletteExtractor.AmbientBlend(primaryColor, secondaryColor, dimmed: false);
        GradStopPrimary.Color = s0;
        GradStopSecondary.Color = e0;

        pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        pollTimer.Tick += async (_, _) => await RefreshMediaAndAudioAsync(includeMixer: MixerSection.Visibility == Visibility.Visible);

        progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        progressTimer.Tick += (_, _) => InterpolateProgress();

        idleDimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(IdleDimDelaySeconds) };
        idleDimTimer.Tick += (_, _) =>
        {
            idleDimTimer.Stop();
            if (UtilityPopupCard.Visibility == Visibility.Visible) return;
            TransitionAmbient(dimmed: true, durationSeconds: AmbientDimDurationSeconds);
        };

        Loaded += async (_, _) =>
        {
            pollTimer.Start();
            progressTimer.Start();
            ResetIdleTimer();
            await RefreshMediaAndAudioAsync(includeMixer: true);
        };
        Unloaded += (_, _) =>
        {
            pollTimer.Stop();
            progressTimer.Stop();
            idleDimTimer.Stop();
            StopAnimationLoop();
        };
    }

    private void OnUserActivity(object sender, RoutedEventArgs e)
    {
        if (ambientDimmed)
        {
            TransitionAmbient(dimmed: false, durationSeconds: AmbientWakeDurationSeconds);
        }
        ResetIdleTimer();
    }

    private void ResetIdleTimer()
    {
        idleDimTimer.Stop();
        idleDimTimer.Start();
    }

    private void TransitionAmbient(bool dimmed, double durationSeconds)
    {
        ambientDimmed = dimmed;
        var (targetStart, targetEnd) = ArtworkPaletteExtractor.AmbientBlend(primaryColor, secondaryColor, dimmed);

        animFromStart = GradStopPrimary.Color;
        animFromEnd = GradStopSecondary.Color;
        animToStart = targetStart;
        animToEnd = targetEnd;

        animFromDockOpacity = BottomDock.Opacity;
        animToDockOpacity = dimmed ? 0.42 : 1.0;
        animFromHeroOpacity = HeroStage.Opacity;
        animToHeroOpacity = dimmed ? 0.88 : 1.0;

        animDurationSec = Math.Max(0.05, durationSeconds);
        animStartTimestamp = Stopwatch.GetTimestamp();

        if (!animating)
        {
            animating = true;
            CompositionTarget.Rendering += OnRenderFrame;
        }

        AmbientDimChanged?.Invoke(dimmed);
    }

    private void StopAnimationLoop()
    {
        if (animating)
        {
            animating = false;
            CompositionTarget.Rendering -= OnRenderFrame;
        }
    }

    private void OnRenderFrame(object? sender, object e)
    {
        double elapsed = (Stopwatch.GetTimestamp() - animStartTimestamp) / (double)Stopwatch.Frequency;
        double t = Math.Clamp(elapsed / animDurationSec, 0.0, 1.0);
        // Smooth cubic ease-in-out
        double ease = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;

        GradStopPrimary.Color = LerpColor(animFromStart, animToStart, ease);
        GradStopSecondary.Color = LerpColor(animFromEnd, animToEnd, ease);
        BottomDock.Opacity = animFromDockOpacity + (animToDockOpacity - animFromDockOpacity) * ease;
        HeroStage.Opacity = animFromHeroOpacity + (animToHeroOpacity - animFromHeroOpacity) * ease;

        if (t >= 1.0)
        {
            StopAnimationLoop();
        }
    }

    private static Color LerpColor(Color a, Color b, double t) => Color.FromArgb(
        255,
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        await SendMediaCommandAsync("toggle");
    }

    private async void OnPrevClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        await SendMediaCommandAsync("previous");
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        await SendMediaCommandAsync("next");
    }

    private async void OnSeekCommit(object sender, PointerRoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        if (!SeekSlider.IsEnabled) return;
        try
        {
            await daemon.CallAsync(DaemonOperations.MediaCommand, new { command = "seek", seconds = SeekSlider.Value });
        }
        catch { }
    }

    private async Task SendMediaCommandAsync(string cmd)
    {
        try
        {
            await daemon.CallAsync(DaemonOperations.MediaCommand, new { command = cmd });
            await Task.Delay(250);
            await RefreshMediaAndAudioAsync(includeMixer: false);
        }
        catch (Exception ex)
        {
            AudioStatusText.Text = "Command failed: " + ex.Message;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshMediaAndAudioAsync(includeMixer: true);
    private async void OnModePcClick(object sender, RoutedEventArgs e) => await SetModeAsync("PcOnly");
    private async void OnModePhoneClick(object sender, RoutedEventArgs e) => await SetModeAsync("PhoneOnly");
    private async void OnModeBothClick(object sender, RoutedEventArgs e) => await SetModeAsync("Both");

    private void OnTogglePipPanelClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        bool show = PipSection.Visibility != Visibility.Visible;
        PipSection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MixerSection.Visibility = Visibility.Collapsed;
        UtilityPopupCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnToggleMixerPanelClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        bool show = MixerSection.Visibility != Visibility.Visible;
        MixerSection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PipSection.Visibility = Visibility.Collapsed;
        UtilityPopupCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            await RefreshMixerOnlyAsync();
        }
    }

    private async void OnSendMediaClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        if (string.IsNullOrWhiteSpace(MediaUrlBox.Text)) return;
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.MediaSubmit, new { url = MediaUrlBox.Text.Trim() });
            MediaStatusText.Text = $"Handoff stage: {res.Str("stage")} ({res.Str("mode")})";
        }
        catch (Exception ex) { MediaStatusText.Text = "Submit failed: " + ex.Message; }
    }

    private async void OnReturnClick(object sender, RoutedEventArgs e)
    {
        OnUserActivity(sender, e);
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.MediaReturn, new { resumeWindows = true });
            MediaStatusText.Text = $"Returned to PC: owner={res.Str("owner")}";
        }
        catch (Exception ex) { MediaStatusText.Text = "Return failed: " + ex.Message; }
    }

    private async Task SetModeAsync(string mode)
    {
        OnUserActivity(this, new RoutedEventArgs());
        try
        {
            var res = await daemon.CallAsync(DaemonOperations.AudioModeSet, new { mode });
            activeAudioMode = res.Str("mode", mode);
            UpdateAudioModePills();
            AudioStatusText.Text = $"Audio: {activeAudioMode} · {res.Str("captureSignalStatus")}";
        }
        catch (Exception ex) { AudioStatusText.Text = "Mode change failed: " + ex.Message; }
    }

    private void UpdateAudioModePills()
    {
        var activeBg = new SolidColorBrush(Color.FromArgb(65, accentColor.R, accentColor.G, accentColor.B));
        var idleBg = new SolidColorBrush(Colors.Transparent);
        var activeFg = new SolidColorBrush(Colors.White);
        var idleFg = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));

        void Style(Button b, bool on) { b.Background = on ? activeBg : idleBg; b.Foreground = on ? activeFg : idleFg; }
        Style(ModePcBtn, string.Equals(activeAudioMode, "PcOnly", StringComparison.OrdinalIgnoreCase));
        Style(ModePhoneBtn, string.Equals(activeAudioMode, "PhoneOnly", StringComparison.OrdinalIgnoreCase));
        Style(ModeBothBtn, string.Equals(activeAudioMode, "Both", StringComparison.OrdinalIgnoreCase));
    }

    private void InterpolateProgress()
    {
        if (!isPlaying || anchorDur <= 0.5) return;
        double elapsed = Math.Clamp((Environment.TickCount64 - anchorTickMs) / 1000.0, 0, 4.0);
        double pos = Math.Min(anchorDur, anchorPos + elapsed);
        SeekSlider.Value = pos;
        ElapsedText.Text = FormatTime(pos);
    }

    private async Task RefreshMediaAndAudioAsync(bool includeMixer)
    {
        try
        {
            var media = await daemon.CallAsync(DaemonOperations.MediaStatus);
            string owner = media.Str("owner", "WindowsOwned");
            string mode = media.Str("mode", "LivePcm");
            string stage = media.Str("stage", "Idle");
            MediaStatusText.Text = $"Owner: {owner} · Stage: {stage} · Mode: {mode}";

            bool phoneOwned = string.Equals(owner, "iPhoneOwned", StringComparison.OrdinalIgnoreCase);
            string title = phoneOwned ? media.Str("title", "") : media.Str("session.title", "");
            string artist = phoneOwned ? media.Str("artist", "") : media.Str("session.artist", "");
            string source = phoneOwned ? "iPhone External PiP" : CleanSourceName(media.Str("session.source", ""));
            string stateStr = media.Str("session.state", "");
            bool playing = phoneOwned ? media.Bool("isPlaying") : string.Equals(stateStr, "Playing", StringComparison.OrdinalIgnoreCase);

            double pos = phoneOwned ? (media.Num("positionSeconds") ?? 0) : (media.Num("session.positionSeconds") ?? 0);
            double dur = phoneOwned ? (media.Num("durationSeconds") ?? 0) : (media.Num("session.durationSeconds") ?? 0);
            bool canSeek = phoneOwned ? dur > 0.5 : media.Bool("session.canSeek") && dur > 0.5;
            bool hasSession = !string.IsNullOrWhiteSpace(title);

            SourceEyebrow.Text = hasSession
                ? (phoneOwned ? "IPHONE EXTERNAL PIP" : $"FROM PC  ·  {source.ToUpperInvariant()}")
                : "BACKTHREAD  ·  NOW PLAYING";
            TrackTitleText.Text = hasSession ? title : "Ready when you are";
            ArtistSubtitleText.Text = !string.IsNullOrWhiteSpace(artist)
                ? artist
                : (hasSession ? source : "Play music or video on Windows, or hand off to iPhone");
            ModeCaptionText.Text = $"Audio: {activeAudioMode}  ·  {mode}";

            isPlaying = playing;
            PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
            PlayPauseButton.IsEnabled = hasSession || phoneOwned;
            PrevButton.IsEnabled = !phoneOwned && media.Bool("session.canPrevious");
            NextButton.IsEnabled = !phoneOwned && media.Bool("session.canNext");

            anchorPos = pos;
            anchorDur = dur;
            anchorTickMs = Environment.TickCount64;
            SeekSlider.Maximum = Math.Max(1.0, dur);
            SeekSlider.Value = Math.Clamp(pos, 0, SeekSlider.Maximum);
            SeekSlider.IsEnabled = canSeek;
            ElapsedText.Text = FormatTime(pos);
            DurationText.Text = dur > 0.5 ? FormatTime(dur) : "—:—";

            string trackKey = $"{source}|{title}|{artist}";
            bool trackChanged = !string.Equals(lastTrackKey, trackKey, StringComparison.Ordinal);
            lastTrackKey = trackKey;

            string? artB64 = media.Get("session.artworkBase64")?.GetString();
            await UpdateArtworkAndPaletteAsync(artB64, trackChanged);

            var audio = await daemon.CallAsync(DaemonOperations.AudioState);
            activeAudioMode = audio.Str("mode", activeAudioMode);
            UpdateAudioModePills();
            string device = audio.Str("deviceName", "");
            AudioStatusText.Text = string.IsNullOrWhiteSpace(device)
                ? $"WASAPI: {audio.Str("captureSignalStatus")}"
                : $"{device} · {audio.Str("captureSignalStatus")}";

            if (includeMixer)
            {
                await RefreshMixerOnlyAsync();
            }
        }
        catch (Exception ex)
        {
            AudioStatusText.Text = "Waiting for daemon (" + ex.Message + ")";
        }
    }

    private async Task UpdateArtworkAndPaletteAsync(string? artB64, bool trackChanged)
    {
        if (string.IsNullOrWhiteSpace(artB64))
        {
            if (lastArtworkBase64 is not null)
            {
                lastArtworkBase64 = null;
                ArtworkImage.Source = null;
                ArtPlaceholderIcon.Visibility = Visibility.Visible;
                primaryColor = ArtworkPaletteExtractor.DefaultPrimary;
                secondaryColor = ArtworkPaletteExtractor.DefaultSecondary;
                accentColor = Color.FromArgb(255, 125, 211, 252);
                SourceEyebrow.Foreground = new SolidColorBrush(accentColor);
                UpdateAudioModePills();
                TransitionAmbient(dimmed: false, durationSeconds: 0.65);
                ResetIdleTimer();
            }
            return;
        }

        if (string.Equals(lastArtworkBase64, artB64, StringComparison.Ordinal))
        {
            if (trackChanged)
            {
                TransitionAmbient(dimmed: false, durationSeconds: 0.45);
                ResetIdleTimer();
            }
            return;
        }

        lastArtworkBase64 = artB64;
        try
        {
            byte[] bytes = Convert.FromBase64String(artB64);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            ArtworkImage.Source = bmp;
            ArtPlaceholderIcon.Visibility = Visibility.Collapsed;

            var (p, s, acc) = await ArtworkPaletteExtractor.ExtractFromBytesAsync(bytes);
            primaryColor = p;
            secondaryColor = s;
            accentColor = acc;
            SourceEyebrow.Foreground = new SolidColorBrush(accentColor);
            UpdateAudioModePills();
            TransitionAmbient(dimmed: false, durationSeconds: 0.65);
            ResetIdleTimer();
        }
        catch { }
    }

    private async Task RefreshMixerOnlyAsync()
    {
        try
        {
            var mixer = await daemon.CallAsync(DaemonOperations.AudioMixerList);
            MixerListPanel.Children.Clear();
            var sessions = mixer.Items("sessions").ToArray();
            if (sessions.Length == 0)
            {
                MixerListPanel.Children.Add(new TextBlock { Text = "No active Windows audio sessions.", Opacity = 0.7 });
                return;
            }

            foreach (var s in sessions)
            {
                int pid = (int)(s.Num("processId") ?? 0);
                double vol = (s.Num("volumeScalar") ?? 1.0) * 100.0;
                bool muted = s.Bool("muted");

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock { Text = s.Str("displayName", s.Str("processName", $"PID {pid}")), VerticalAlignment = VerticalAlignment.Center };
                var slider = new Slider { Minimum = 0, Maximum = 100, Value = vol, VerticalAlignment = VerticalAlignment.Center };
                var muteBtn = new Button { Content = muted ? "Unmute" : "Mute" };

                slider.ValueChanged += async (_, args) =>
                {
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new { processId = pid, volume = (float)(args.NewValue / 100.0) }); }
                    catch { }
                };
                muteBtn.Click += async (_, _) =>
                {
                    muted = !muted;
                    muteBtn.Content = muted ? "Unmute" : "Mute";
                    try { await daemon.CallAsync(DaemonOperations.AudioMixerSet, new { processId = pid, muted }); }
                    catch { }
                };

                Grid.SetColumn(label, 0);
                Grid.SetColumn(slider, 1);
                Grid.SetColumn(muteBtn, 2);
                row.Children.Add(label);
                row.Children.Add(slider);
                row.Children.Add(muteBtn);
                MixerListPanel.Children.Add(row);
            }
        }
        catch { }
    }

    private static string CleanSourceName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Windows Media";
        string trimmed = raw.Split('!').FirstOrDefault() ?? raw;
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        if (trimmed.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (trimmed.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (trimmed.Contains("Thorium", StringComparison.OrdinalIgnoreCase)) return "Thorium";
        if (trimmed.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (trimmed.Contains("Firefox", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        return trimmed;
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "0:00";
        int total = (int)Math.Round(seconds);
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
    }
}
