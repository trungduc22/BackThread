using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BackThread.Media;

namespace BackThread.Host.StreamDeck;

/// <summary>
/// Explicit, allowlisted Stream Deck action registry, versioned configuration store,
/// and non-blocking execution engine. Never executes arbitrary shell strings or unvalidated paths.
/// </summary>
public sealed class StreamDeckService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly IReadOnlyList<StreamDeckActionDescriptor> Catalog =
    [
        new("media.toggle", "Media", "Play / Pause", "Toggle active media playback", "\uE768"),
        new("media.previous", "Media", "Previous Track", "Skip to the previous track", "\uE892"),
        new("media.next", "Media", "Next Track", "Skip to the next track", "\uE893"),
        new("audio.mute", "Media", "Mute / Unmute", "Toggle Windows audio mute", "\uE74F"),
        new("audio.volume.down", "Media", "Volume Down", "Decrease volume by 5%", "\uE993"),
        new("audio.volume.up", "Media", "Volume Up", "Increase volume by 5%", "\uE995"),
        new("audio.mode.set", "Media", "Switch Audio Output", "Set PcOnly, PhoneOnly, or Both", "\uE767", ParameterKeys: ["mode"]),
        new("media.return", "Media", "Return Media to PC", "Return playback from iPhone to Windows", "\uE72B"),
        new("app.open.page", "BackThread", "Open BackThread Page", "Open a BackThread dashboard section", "\uE80F", ParameterKeys: ["page"]),
        new("audio.sync.toggle", "BackThread", "Toggle Adaptive Audio Sync", "Enable or disable multi-device audio sync", "\uE895"),
        new("status.show", "BackThread", "Show Connection Status", "Report active USB/Wi-Fi route and latency", "\uE701"),
        new("device.status", "Device", "Show Paired iPhone Status", "Report connected iPhone battery and route", "\uE8EA", RequiresConnectedDevice: true),
        new("win.launch.app", "Windows", "Launch Application", "Launch a user-selected Windows executable", "\uE756", ParameterKeys: ["path"]),
        new("win.open.folder", "Windows", "Open Folder", "Open a user-selected folder in Explorer", "\uE8B7", ParameterKeys: ["path"]),
        new("win.open.url", "Windows", "Open URL", "Open an https:// or http:// link in browser", "\uE774", ParameterKeys: ["url"]),
        new("win.hotkey", "Windows", "Global Shortcut", "Send an allowlisted Windows keyboard shortcut", "\uE765", ParameterKeys: ["hotkey"])
    ];

    private static readonly HashSet<string> AllowedHotkeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "media_play_pause", "media_next", "media_prev",
        "volume_mute", "volume_up", "volume_down",
        "show_desktop", "task_view", "screenshot_snip",
        "copy", "paste", "undo"
    };

    private static readonly HashSet<string> AllowedPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "overview", "devices", "connection", "audio", "media", "notifications", "workers", "deck", "advanced"
    };

    private readonly string persistPath;
    private readonly Lock gate = new();
    private StreamDeckConfig config;
    private int activeExecutions;

    public StreamDeckService(string persistPath)
    {
        this.persistPath = persistPath;
        config = LoadOrDefault(persistPath);
    }

    public event Action<StreamDeckConfig>? ConfigChanged;

    public static IReadOnlyList<StreamDeckActionDescriptor> ActionCatalog => Catalog;

    public StreamDeckConfig GetConfig()
    {
        lock (gate) return Clone(config);
    }

    public StreamDeckConfig SaveConfig(StreamDeckConfig updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var normalized = NormalizeConfig(updated);
        lock (gate)
        {
            config = normalized;
            PersistUnsafe(config);
        }
        ConfigChanged?.Invoke(Clone(normalized));
        return Clone(normalized);
    }

    public StreamDeckConfig SetActiveProfile(string profileId)
    {
        lock (gate)
        {
            if (config.Profiles.Any(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase)))
            {
                config = config with { ActiveProfileId = profileId };
                PersistUnsafe(config);
            }
            var snapshot = Clone(config);
            ConfigChanged?.Invoke(snapshot);
            return snapshot;
        }
    }

    public StreamDeckConfig ApplyPreset(string presetId, bool replaceActive = false)
    {
        var preset = StreamDeckPresets.CreatePreset(presetId);
        lock (gate)
        {
            var profiles = new List<StreamDeckProfile>(config.Profiles);
            if (replaceActive)
            {
                int idx = profiles.FindIndex(p => string.Equals(p.Id, config.ActiveProfileId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) profiles[idx] = preset with { Id = profiles[idx].Id };
                else profiles.Add(preset);
            }
            else
            {
                string uniqueId = preset.Id;
                int suffix = 2;
                while (profiles.Any(p => string.Equals(p.Id, uniqueId, StringComparison.OrdinalIgnoreCase)))
                    uniqueId = $"{preset.Id}-{suffix++}";
                var added = preset with { Id = uniqueId };
                profiles.Add(added);
                config = config with { Profiles = profiles, ActiveProfileId = added.Id };
                PersistUnsafe(config);
                var snapAdded = Clone(config);
                ConfigChanged?.Invoke(snapAdded);
                return snapAdded;
            }

            config = config with { Profiles = profiles };
            PersistUnsafe(config);
            var snap = Clone(config);
            ConfigChanged?.Invoke(snap);
            return snap;
        }
    }

    /// <summary>
    /// Projects the active profile for iPhone display without leaking local Windows executable/folder paths.
    /// </summary>
    public RemoteDeckSnapshot BuildRemoteSnapshot(bool deviceConnected)
    {
        StreamDeckConfig snap = GetConfig();
        var active = snap.Profiles.FirstOrDefault(p => string.Equals(p.Id, snap.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
            ?? snap.Profiles.First();

        var remotePages = active.Pages.Select(page => new RemoteDeckPage(
            page.Id,
            page.Title,
            page.Tiles.Select(tile =>
            {
                var desc = Catalog.FirstOrDefault(c => string.Equals(c.ActionType, tile.ActionType, StringComparison.OrdinalIgnoreCase));
                bool available = tile.Enabled && desc is not null && (!desc.RequiresConnectedDevice || deviceConnected);
                return new RemoteDeckTile(
                    tile.Id,
                    tile.Row,
                    tile.Column,
                    tile.Title,
                    tile.Subtitle,
                    tile.IconGlyph,
                    tile.AccentHex,
                    tile.ActionType,
                    available);
            }).ToArray())).ToArray();

        return new RemoteDeckSnapshot(
            active.Id,
            active.Name,
            active.Columns,
            active.Rows,
            remotePages,
            snap.Profiles.Select(p => p.Id).ToArray(),
            snap.Profiles.Select(p => p.Name).ToArray());
    }

    public async Task<StreamDeckExecutionResult> ExecuteTileAsync(
        string tileId,
        HostRuntime runtime,
        Action<string>? openDashboardPage = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        StreamDeckTile? tile = FindTile(tileId);
        if (tile is null)
            return new StreamDeckExecutionResult(tileId, "unknown", false, "Tile not found in active Stream Deck configuration.", DurationMs: sw.ElapsedMilliseconds);
        if (!tile.Enabled)
            return new StreamDeckExecutionResult(tileId, tile.ActionType, false, "Tile is disabled.", DurationMs: sw.ElapsedMilliseconds);

        if (Interlocked.Increment(ref activeExecutions) > 8)
        {
            Interlocked.Decrement(ref activeExecutions);
            return new StreamDeckExecutionResult(tileId, tile.ActionType, false, "Too many concurrent Stream Deck actions.", DurationMs: sw.ElapsedMilliseconds);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeoutCts.Token;

        try
        {
            return await ExecuteActionCoreAsync(tile, runtime, openDashboardPage, sw, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new StreamDeckExecutionResult(tile.Id, tile.ActionType, false, "Action timed out.", DurationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new StreamDeckExecutionResult(tile.Id, tile.ActionType, false, ex.Message, DurationMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            Interlocked.Decrement(ref activeExecutions);
        }
    }

    private async Task<StreamDeckExecutionResult> ExecuteActionCoreAsync(
        StreamDeckTile tile,
        HostRuntime runtime,
        Action<string>? openDashboardPage,
        Stopwatch sw,
        CancellationToken ct)
    {
        string type = tile.ActionType.Trim().ToLowerInvariant();
        switch (type)
        {
            case "media.toggle":
                await runtime.MediaCommandAsync("toggle", 0, null, null, null, ct).ConfigureAwait(false);
                return Ok(tile, "Toggled media playback", sw);

            case "media.previous":
                await runtime.MediaCommandAsync("previous", 0, null, null, null, ct).ConfigureAwait(false);
                return Ok(tile, "Previous track", sw);

            case "media.next":
                await runtime.MediaCommandAsync("next", 0, null, null, null, ct).ConfigureAwait(false);
                return Ok(tile, "Next track", sw);

            case "audio.mute":
            {
                bool nextMute = await runtime.ToggleMuteAsync(ct).ConfigureAwait(false);
                return Ok(tile, nextMute ? "Muted" : "Unmuted", sw, activeState: nextMute);
            }

            case "audio.volume.down":
            {
                var st = runtime.CurrentAudioControlState();
                float next = Math.Clamp(st.PcVolumeScalar - 0.05f, 0f, 1f);
                await runtime.SetVolumeAsync(next, "auto", ct).ConfigureAwait(false);
                return Ok(tile, $"Volume {(int)Math.Round(next * 100)}%", sw);
            }

            case "audio.volume.up":
            {
                var st = runtime.CurrentAudioControlState();
                float next = Math.Clamp(st.PcVolumeScalar + 0.05f, 0f, 1f);
                await runtime.SetVolumeAsync(next, "auto", ct).ConfigureAwait(false);
                return Ok(tile, $"Volume {(int)Math.Round(next * 100)}%", sw);
            }

            case "audio.mode.set":
            {
                string modeStr = tile.Parameters.GetValueOrDefault("mode") ?? "Both";
                if (!Enum.TryParse<AudioOutputMode>(modeStr, true, out var mode) || !Enum.IsDefined(mode))
                    return Fail(tile, $"Invalid audio mode '{modeStr}'.", sw);
                await runtime.SetAudioOutputModeAsync(mode, ct).ConfigureAwait(false);
                return Ok(tile, $"Audio output: {mode}", sw, activeState: true);
            }

            case "media.return":
                await runtime.ReturnToWindowsAsync(true, ct).ConfigureAwait(false);
                return Ok(tile, "Returned media playback to Windows", sw);

            case "audio.sync.toggle":
            {
                var current = runtime.GetAudioSyncSnapshot();
                var updated = await runtime.SetAudioSyncEnabledAsync(!current.Enabled, ct).ConfigureAwait(false);
                return Ok(tile, updated.Enabled ? "Adaptive Audio Sync ON" : "Adaptive Audio Sync OFF", sw, activeState: updated.Enabled);
            }

            case "app.open.page":
            {
                string page = tile.Parameters.GetValueOrDefault("page") ?? "overview";
                if (!AllowedPages.Contains(page))
                    return Fail(tile, $"Unknown dashboard page '{page}'.", sw);
                openDashboardPage?.Invoke(page);
                return Ok(tile, $"Opened {page}", sw);
            }

            case "status.show":
            {
                var route = runtime.ActiveRoute.Snapshot;
                string msg = route.Route == BackThread.Transport.TransportRouteKind.None
                    ? "Offline — waiting for iPhone"
                    : $"Connected via {route.Route} ({route.RttMilliseconds?.ToString("0.0") ?? "?"} ms)";
                return Ok(tile, msg, sw, activeState: route.Route != BackThread.Transport.TransportRouteKind.None);
            }

            case "device.status":
            {
                var dev = runtime.ActiveDevice;
                if (dev is null)
                    return Fail(tile, "No iPhone currently connected.", sw);
                string msg = $"{dev.Name} · iOS {dev.IosVersion ?? "?"} · Battery {dev.BatteryLevel?.ToString() ?? "?"}% · {dev.LastRoute}";
                return Ok(tile, msg, sw, activeState: true);
            }

            case "win.launch.app":
            {
                if (!OperatingSystem.IsWindows())
                    return Fail(tile, "Windows application launching is only available on Windows.", sw);
                string path = (tile.Parameters.GetValueOrDefault("path") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                    !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return Fail(tile, "Select an existing .exe file to launch.", sw);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
                return Ok(tile, $"Launched {Path.GetFileName(path)}", sw);
            }

            case "win.open.folder":
            {
                if (!OperatingSystem.IsWindows())
                    return Fail(tile, "Opening folders is only available on Windows.", sw);
                string path = (tile.Parameters.GetValueOrDefault("path") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                    return Fail(tile, "Folder does not exist.", sw);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return Ok(tile, $"Opened {Path.GetFileName(path)}", sw);
            }

            case "win.open.url":
            {
                string url = (tile.Parameters.GetValueOrDefault("url") ?? "").Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return Fail(tile, "Only http:// and https:// URLs are allowed.", sw);
                if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                return Ok(tile, $"Opened {uri.Host}", sw);
            }

            case "win.hotkey":
            {
                string hotkey = (tile.Parameters.GetValueOrDefault("hotkey") ?? "").Trim().ToLowerInvariant();
                if (!AllowedHotkeys.Contains(hotkey))
                    return Fail(tile, $"Hotkey '{hotkey}' is not in the allowlist.", sw);
                if (!OperatingSystem.IsWindows())
                    return Fail(tile, "Global shortcuts are only available on Windows.", sw);
                SendAllowlistedHotkey(hotkey);
                return Ok(tile, $"Sent shortcut {hotkey}", sw);
            }

            default:
                return Fail(tile, $"Unsupported action type '{tile.ActionType}'.", sw);
        }
    }

    private StreamDeckTile? FindTile(string tileId)
    {
        lock (gate)
        {
            foreach (var p in config.Profiles)
                foreach (var page in p.Pages)
                    foreach (var t in page.Tiles)
                        if (string.Equals(t.Id, tileId, StringComparison.OrdinalIgnoreCase))
                            return t;
            return null;
        }
    }

    private static StreamDeckExecutionResult Ok(StreamDeckTile tile, string message, Stopwatch sw, bool? activeState = null) =>
        new(tile.Id, tile.ActionType, true, message, activeState, sw.ElapsedMilliseconds);

    private static StreamDeckExecutionResult Fail(StreamDeckTile tile, string message, Stopwatch sw) =>
        new(tile.Id, tile.ActionType, false, message, null, sw.ElapsedMilliseconds);

    private static StreamDeckConfig LoadOrDefault(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<StreamDeckConfig>(File.ReadAllText(path), Json);
                if (loaded is not null && loaded.Profiles.Count > 0)
                    return NormalizeConfig(loaded);
            }
        }
        catch { }

        return StreamDeckPresets.CreateDefaultConfig();
    }

    private static StreamDeckConfig NormalizeConfig(StreamDeckConfig input)
    {
        var profiles = input.Profiles.Count > 0
            ? input.Profiles.Select(p => p with
            {
                Id = string.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N")[..8] : p.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(p.Name) ? "Profile" : p.Name.Trim(),
                Columns = Math.Clamp(p.Columns, 3, 5),
                Rows = Math.Clamp(p.Rows, 2, 4),
                Pages = p.Pages.Count > 0 ? p.Pages : [new StreamDeckPage { Id = "p1", Title = "Page 1" }]
            }).ToList()
            : StreamDeckPresets.CreateDefaultConfig().Profiles;

        string activeId = profiles.Any(p => string.Equals(p.Id, input.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
            ? input.ActiveProfileId
            : profiles[0].Id;

        return new StreamDeckConfig
        {
            SchemaVersion = 1,
            ActiveProfileId = activeId,
            Profiles = profiles
        };
    }

    private void PersistUnsafe(StreamDeckConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(persistPath)) return;
        try
        {
            string full = Path.GetFullPath(persistPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            string tmp = full + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json));
            File.Move(tmp, full, overwrite: true);
        }
        catch { }
    }

    private static StreamDeckConfig Clone(StreamDeckConfig src) =>
        JsonSerializer.Deserialize<StreamDeckConfig>(JsonSerializer.Serialize(src, Json), Json) ?? StreamDeckPresets.CreateDefaultConfig();

    private static void SendAllowlistedHotkey(string hotkey)
    {
        ushort[] keys = hotkey switch
        {
            "media_play_pause" => [0xB3],
            "media_next" => [0xB0],
            "media_prev" => [0xB1],
            "volume_mute" => [0xAD],
            "volume_down" => [0xAE],
            "volume_up" => [0xAF],
            "show_desktop" => [0x5B, 0x44], // Win+D
            "task_view" => [0x5B, 0x09], // Win+Tab
            "screenshot_snip" => [0x5B, 0x10, 0x53], // Win+Shift+S
            "copy" => [0x11, 0x43], // Ctrl+C
            "paste" => [0x11, 0x56], // Ctrl+V
            "undo" => [0x11, 0x5A], // Ctrl+Z
            _ => []
        };
        if (keys.Length == 0) return;

        foreach (ushort vk in keys) keybd_event((byte)vk, 0, 0, nuint.Zero);
        for (int i = keys.Length - 1; i >= 0; i--) keybd_event((byte)keys[i], 0, 0x0002 /* KEYEVENTF_KEYUP */, nuint.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);
}
