using System.Collections.Concurrent;
using System.Diagnostics;
using BackThread.Host.Mesh;
using BackThread.Transport;

namespace BackThread.Host.Companion;

/// <summary>
/// Orchestrates Stage 5 "BackThread Companion Surface" on Windows:
/// adaptive per-foreground-app surfaces, plugin overrides (e.g. Minecraft Dual-Screen Inventory without pressing E),
/// occluded background Window Portals (<c>"BTP1"</c>), and Instant Continuity Camera.
/// </summary>
public sealed class CompanionSurfaceCoordinator : IAsyncDisposable
{
    private readonly string dataDirectory;
    private readonly string dropDirectory;
    private readonly bool enableOsHooks;

    private readonly ConcurrentDictionary<string, CompanionSurfaceDocument> pluginProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CompanionDeviceAssignment> deviceAssignments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> pluginTimestamps = new(StringComparer.OrdinalIgnoreCase);

    private ForegroundWindowWatcher? foregroundWatcher;
    private LocalSurfaceApiServer? apiServer;
    private CancellationTokenSource? portalCts;
    private Task? portalTask;
    private string activeForegroundProcess = "";
    private string activeForegroundTitle = "";
    private bool disposed;

    public Func<string, CompanionSurfaceDocument, CancellationToken, Task>? SendSurfaceToPeerAsync { get; set; }
    public Func<string, byte[], CancellationToken, Task>? SendPortalFrameToPeerAsync { get; set; }
    public Func<string, CancellationToken, Task>? SendCameraRequestToPeerAsync { get; set; }
    public Func<ClipboardHistoryEntry[]>? GetClipboardHistory { get; set; }
    public Func<string, Task<bool>>? PasteClipboardItemAsync { get; set; }
    public Func<string, byte[], Task>? SavePhotoToClipboardAndDropAsync { get; set; }
    public Func<string, bool>? TriggerDeckAction { get; set; }
    public event Action<string>? Log;

    public int ApiPort => apiServer?.Port ?? 0;
    public string TokenPath => apiServer?.TokenPath ?? Path.Combine(dataDirectory, "surface-token.txt");

    public CompanionSurfaceCoordinator(string dataDirectory, bool enableOsHooks = true, int preferredApiPort = LocalSurfaceApiServer.DefaultPort)
    {
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(this.dataDirectory);
        this.dropDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "BackThreadDrop");
        this.enableOsHooks = enableOsHooks;
        this.apiServer = new LocalSurfaceApiServer(this.dataDirectory, preferredApiPort)
        {
            OnSurfacePushedAsync = HandlePluginSurfacePushAsync
        };
        this.apiServer.Log += msg => Log?.Invoke(msg);
    }

    public void Start()
    {
        if (disposed) return;
        apiServer?.Start();

        if (enableOsHooks && OperatingSystem.IsWindows())
        {
            foregroundWatcher = new ForegroundWindowWatcher();
            foregroundWatcher.Log += msg => Log?.Invoke(msg);
            foregroundWatcher.ForegroundChanged += OnForegroundChanged;
            foregroundWatcher.Start();
            var cur = foregroundWatcher.Current;
            activeForegroundProcess = cur.ProcessName;
            activeForegroundTitle = cur.Title;
        }

        portalCts = new CancellationTokenSource();
        portalTask = Task.Run(() => PortalCaptureLoopAsync(portalCts.Token));
    }

    public void RegisterOrUpdatePeer(string deviceId, string deviceName, bool supportsCompanion, bool supportsPortal)
    {
        if (!supportsCompanion && !supportsPortal)
            return;

        string targetProfile = ResolveAutoProfileId(activeForegroundProcess, activeForegroundTitle);
        var updated = deviceAssignments.AddOrUpdate(
            deviceId,
            _ => new CompanionDeviceAssignment(deviceId, deviceName, "auto", targetProfile, null),
            (_, existing) =>
            {
                string prof = existing.Mode == "auto" ? targetProfile : existing.ActiveProfileId;
                return existing with { DeviceName = deviceName, ActiveProfileId = prof };
            });

        _ = PushSurfaceForDeviceAsync(updated, CancellationToken.None);
    }

    public void RemovePeer(string deviceId)
    {
        deviceAssignments.TryRemove(deviceId, out _);
    }

    public CompanionStatusSnapshot GetStatusSnapshot()
    {
        PortalWindowInfo[] windows = enableOsHooks && OperatingSystem.IsWindows()
            ? Win32WindowPortalCapture.ListCapturableWindows()
            : [];

        return new CompanionStatusSnapshot(
            Enabled: true,
            ApiUrl: $"http://127.0.0.1:{ApiPort}",
            ApiPort: ApiPort,
            TokenPath: TokenPath,
            ActiveForegroundProcess: Volatile.Read(ref activeForegroundProcess),
            ActiveForegroundTitle: Volatile.Read(ref activeForegroundTitle),
            Devices: deviceAssignments.Values.ToArray(),
            Windows: windows,
            PluginProfiles: pluginProfiles.Keys.ToArray());
    }

    public PortalWindowInfo[] ListWindows()
        => enableOsHooks && OperatingSystem.IsWindows()
            ? Win32WindowPortalCapture.ListCapturableWindows()
            : [];

    public CompanionStatusSnapshot AssignDevice(CompanionAssignRequest req)
    {
        string mode = req.Mode.Trim().ToLowerInvariant() switch
        {
            "locked_profile" => "locked_profile",
            "window_portal" => "window_portal",
            _ => "auto"
        };

        string prof = mode switch
        {
            "window_portal" => "window_portal",
            "locked_profile" => string.IsNullOrWhiteSpace(req.ProfileId) ? "default" : req.ProfileId.Trim(),
            _ => ResolveAutoProfileId(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle))
        };

        var updated = deviceAssignments.AddOrUpdate(
            req.DeviceId,
            id => new CompanionDeviceAssignment(id, id, mode, prof, mode == "window_portal" ? req.PortalWindowId : null),
            (_, existing) => existing with
            {
                Mode = mode,
                ActiveProfileId = prof,
                PortalWindowId = mode == "window_portal" ? req.PortalWindowId : null
            });

        _ = PushSurfaceForDeviceAsync(updated, CancellationToken.None);
        return GetStatusSnapshot();
    }

    public async Task HandlePluginSurfacePushAsync(CompanionSurfaceDocument doc, CancellationToken ct)
    {
        pluginProfiles[doc.ProfileId] = doc;
        pluginTimestamps[doc.ProfileId] = DateTimeOffset.UtcNow;

        foreach (var kv in deviceAssignments)
        {
            var dev = kv.Value;
            if (dev.Mode == "window_portal") continue;
            if (string.Equals(dev.ActiveProfileId, doc.ProfileId, StringComparison.OrdinalIgnoreCase) ||
                (dev.Mode == "auto" && string.Equals(doc.ProfileId, "minecraft", StringComparison.OrdinalIgnoreCase) &&
                 IsMinecraftWindow(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle))))
            {
                if (!string.Equals(dev.ActiveProfileId, doc.ProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    dev = dev with { ActiveProfileId = doc.ProfileId };
                    deviceAssignments[kv.Key] = dev;
                }
                if (SendSurfaceToPeerAsync is not null)
                    await SendSurfaceToPeerAsync(dev.DeviceId, doc, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task HandleIncomingSurfaceEventAsync(string deviceId, CompanionSurfaceEvent ev, CancellationToken ct)
    {
        apiServer?.EnqueueEvent(ev);

        if (string.Equals(ev.WidgetId, "clip_feed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(ev.Payload) &&
            PasteClipboardItemAsync is not null)
        {
            await PasteClipboardItemAsync(ev.Payload).ConfigureAwait(false);
            return;
        }

        if (string.Equals(ev.Action, "camera_request", StringComparison.OrdinalIgnoreCase))
        {
            await RequestCameraCaptureAsync(deviceId, ct).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(ev.Payload) && TriggerDeckAction is not null)
        {
            _ = TriggerDeckAction(ev.Payload);
        }
    }

    public void HandleIncomingPortalTouch(PortalTouchRequest req)
    {
        if (enableOsHooks && OperatingSystem.IsWindows())
            _ = Win32WindowPortalCapture.DispatchTouchToWindow(req);
    }

    public async Task RequestCameraCaptureAsync(string deviceId, CancellationToken ct)
    {
        if (SendCameraRequestToPeerAsync is not null)
            await SendCameraRequestToPeerAsync(deviceId, ct).ConfigureAwait(false);
    }

    public async Task HandleIncomingCameraPhotoAsync(string deviceId, string filename, byte[] imageBytes, CancellationToken ct)
    {
        if (imageBytes.Length == 0 || imageBytes.Length > WindowsClipboardWatcher.MaxImageBytes)
            return;

        string safeName = BulkPathGuard.SanitizeItemName(string.IsNullOrWhiteSpace(filename)
            ? $"BackThreadCam_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            : filename);
        Directory.CreateDirectory(dropDirectory);
        string dest = Path.Combine(dropDirectory, safeName);
        await File.WriteAllBytesAsync(dest, imageBytes, ct).ConfigureAwait(false);

        if (SavePhotoToClipboardAndDropAsync is not null)
            await SavePhotoToClipboardAndDropAsync(safeName, imageBytes).ConfigureAwait(false);

        Log?.Invoke($"Continuity Camera photo saved from '{deviceId}' -> {dest}");
    }

    public CompanionSurfaceDocument BuildSurfaceDocumentForProfile(string profileId, string? portalWindowId = null)
    {
        if (!string.Equals(profileId, "window_portal", StringComparison.OrdinalIgnoreCase) &&
            pluginProfiles.TryGetValue(profileId, out var pluginDoc))
        {
            if (!pluginTimestamps.TryGetValue(profileId, out var pushedAt) ||
                DateTimeOffset.UtcNow - pushedAt < TimeSpan.FromMinutes(10))
            {
                return pluginDoc;
            }
        }

        long rev = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string norm = profileId.Trim().ToLowerInvariant();
        switch (norm)
        {
            case "window_portal":
                return new CompanionSurfaceDocument(
                    ProfileId: "window_portal",
                    Title: "Off-Screen Window Portal",
                    Subtitle: string.IsNullOrWhiteSpace(portalWindowId) ? "Pick a background window on PC" : "Live background window stream",
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 1,
                    Widgets:
                    [
                        new CompanionWidget(
                            Id: "portal_view",
                            Type: "window_portal",
                            Label: "Hidden Window Portal",
                            PortalWindowId: portalWindowId)
                    ]);

            case "minecraft":
                return new CompanionSurfaceDocument(
                    ProfileId: "minecraft",
                    Title: "Minecraft Dual-Screen Companion",
                    Subtitle: "Install BackThreadMC Fabric mod for live 36-slot Inventory & Hotbar",
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 4,
                    Widgets:
                    [
                        new CompanionWidget(Id: "mc_hint", Type: "feed", Label: "Fabric Mod Status", Feed:
                        [
                            new CompanionFeedEntry("mc_info", "Waiting for BackThreadMC Fabric Mod", "Local API active on 127.0.0.1:" + ApiPort)
                        ]),
                        new CompanionWidget(Id: "mc_cam", Type: "button_pad", Label: "Continuity Camera", ActionId: "camera_request", ColorHex: "#30D158")
                    ]);

            case "vscode":
                return new CompanionSurfaceDocument(
                    ProfileId: "vscode",
                    Title: "VS Code Developer Deck",
                    Subtitle: Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "vs_build", Type: "button_pad", Label: "Build", Sublabel: "Ctrl+Shift+B", ColorHex: "#0A84FF", ActionId: "media.play", Payload: "build"),
                        new CompanionWidget(Id: "vs_term", Type: "button_pad", Label: "Terminal", Sublabel: "Toggle", ColorHex: "#5E5CE6", ActionId: "media.next", Payload: "terminal"),
                        new CompanionWidget(Id: "vs_cam", Type: "button_pad", Label: "Quick Photo", Sublabel: "-> Clipboard", ColorHex: "#30D158", ActionId: "camera_request", Payload: "camera")
                    ]);

            case "creative":
                return new CompanionSurfaceDocument(
                    ProfileId: "creative",
                    Title: "Creative Surface Dial",
                    Subtitle: Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "cr_zoom", Type: "dial", Label: "Brush / Zoom", Value: 50, MaxValue: 100, Unit: "%", ColorHex: "#FF9F0A"),
                        new CompanionWidget(Id: "cr_cam", Type: "button_pad", Label: "Snap Reference", Sublabel: "Camera -> PC", ColorHex: "#30D158", ActionId: "camera_request")
                    ]);

            default:
            {
                var clips = (GetClipboardHistory?.Invoke() ?? [])
                    .Take(5)
                    .Select(c => new CompanionFeedEntry(c.Id, c.OriginName, c.Preview, "clip_paste", c.Id))
                    .ToArray();
                return new CompanionSurfaceDocument(
                    ProfileId: "default",
                    Title: "Desktop Sub-Display",
                    Subtitle: string.IsNullOrWhiteSpace(Volatile.Read(ref activeForegroundProcess)) ? Environment.MachineName : Volatile.Read(ref activeForegroundProcess),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "clip_feed", Type: "feed", Label: "Shared Clipboard History", SpanCols: 2, Feed: clips),
                        new CompanionWidget(Id: "btn_cam", Type: "button_pad", Label: "Continuity Camera", Sublabel: "Shoot -> Clipboard", ColorHex: "#30D158", ActionId: "camera_request"),
                        new CompanionWidget(Id: "btn_portal", Type: "button_pad", Label: "Desktop Lock", Sublabel: "Screen Saver / Lock", ColorHex: "#FF9F0A", ActionId: "media.toggle", Payload: "lock")
                    ]);
            }
        }
    }

    public static string ResolveAutoProfileId(string? processName, string? windowTitle)
    {
        if (IsMinecraftWindow(processName, windowTitle))
            return "minecraft";

        string proc = (processName ?? "").Trim().ToLowerInvariant();
        if (proc is "code" or "devenv" or "rider64" or "idea64" or "windowsterminal" or "wt")
            return "vscode";
        if (proc is "photoshop" or "illustrator" or "premiere" or "resolve" or "blender" or "figma" or "krita")
            return "creative";
        return "default";
    }

    private static bool IsMinecraftWindow(string? processName, string? windowTitle)
    {
        string proc = (processName ?? "").Trim().ToLowerInvariant();
        string title = (windowTitle ?? "").Trim().ToLowerInvariant();
        return proc.Contains("minecraft") ||
               title.Contains("minecraft") ||
               ((proc is "javaw" or "java") && title.Contains("1."));
    }

    private void OnForegroundChanged(string processName, string title)
    {
        Volatile.Write(ref activeForegroundProcess, processName);
        Volatile.Write(ref activeForegroundTitle, title);
        string autoProfile = ResolveAutoProfileId(processName, title);

        foreach (var kv in deviceAssignments)
        {
            if (kv.Value.Mode != "auto") continue;
            var next = kv.Value with { ActiveProfileId = autoProfile };
            deviceAssignments[kv.Key] = next;
            _ = PushSurfaceForDeviceAsync(next, CancellationToken.None);
        }
    }

    private async Task PushSurfaceForDeviceAsync(CompanionDeviceAssignment dev, CancellationToken ct)
    {
        if (SendSurfaceToPeerAsync is null) return;
        try
        {
            var doc = BuildSurfaceDocumentForProfile(dev.ActiveProfileId, dev.PortalWindowId);
            await SendSurfaceToPeerAsync(dev.DeviceId, doc, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task PortalCaptureLoopAsync(CancellationToken ct)
    {
        var lastHashes = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        var sequences = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        long lastKeyframeTick = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var portalDevs = deviceAssignments.Values
                    .Where(d => d.Mode == "window_portal" && !string.IsNullOrWhiteSpace(d.PortalWindowId))
                    .ToArray();

                if (portalDevs.Length == 0 || !enableOsHooks || !OperatingSystem.IsWindows())
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }

                long nowTick = Environment.TickCount64;
                bool keyframe = nowTick - lastKeyframeTick >= 2000;
                if (keyframe) lastKeyframeTick = nowTick;

                foreach (var dev in portalDevs)
                {
                    string winId = dev.PortalWindowId!;
                    lastHashes.TryGetValue(dev.DeviceId, out ulong fp);
                    uint seq = sequences.GetValueOrDefault(dev.DeviceId) + 1;
                    byte[]? packet = Win32WindowPortalCapture.CapturePortalPacket(
                        winId, portalId: 1, seq: seq, forceKeyframe: keyframe, ref fp);
                    if (packet is not null && SendPortalFrameToPeerAsync is not null)
                    {
                        lastHashes[dev.DeviceId] = fp;
                        sequences[dev.DeviceId] = seq;
                        await SendPortalFrameToPeerAsync(dev.DeviceId, packet, ct).ConfigureAwait(false);
                    }
                }

                await Task.Delay(66, ct).ConfigureAwait(false); // ~15 fps cap, frame-diff skips idle scenes
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        portalCts?.Cancel();
        if (portalTask is not null)
        {
            try { await portalTask; } catch { }
        }
        portalCts?.Dispose();
        foregroundWatcher?.Dispose();
        if (apiServer is not null)
            await apiServer.DisposeAsync().ConfigureAwait(false);
    }
}
