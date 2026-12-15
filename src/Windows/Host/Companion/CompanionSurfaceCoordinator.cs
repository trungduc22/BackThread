using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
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
    public static readonly string[] DefaultPriorityOrder =
        ["meeting", "minecraft", "vscode", "creative", "browser", "chat", "game", "default"];

    private readonly string dataDirectory;
    private readonly string dropDirectory;
    private readonly string prefsPath;
    private readonly bool enableOsHooks;
    private readonly Lock prefsGate = new();
    private string[] profilePriorityOrder = [.. DefaultPriorityOrder];

    private readonly ConcurrentDictionary<string, CompanionSurfaceDocument> pluginProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CompanionDeviceAssignment> deviceAssignments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> pluginTimestamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, double> dialValues = new(StringComparer.OrdinalIgnoreCase);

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
        this.prefsPath = Path.Combine(this.dataDirectory, "companion-assignments.json");
        this.enableOsHooks = enableOsHooks;
        LoadPersistedPrefs();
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

        string targetProfile = ResolvePrioritizedAutoProfile(activeForegroundProcess, activeForegroundTitle);
        var updated = deviceAssignments.AddOrUpdate(
            deviceId,
            _ => new CompanionDeviceAssignment(deviceId, deviceName, "auto", targetProfile, null),
            (_, existing) =>
            {
                if (!string.IsNullOrWhiteSpace(existing.PinnedProfileId))
                    return existing with { DeviceName = deviceName };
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

        string[] orderCopy;
        lock (prefsGate) orderCopy = [.. profilePriorityOrder];

        return new CompanionStatusSnapshot(
            Enabled: true,
            ApiUrl: $"http://127.0.0.1:{ApiPort}",
            ApiPort: ApiPort,
            TokenPath: TokenPath,
            ActiveForegroundProcess: Volatile.Read(ref activeForegroundProcess),
            ActiveForegroundTitle: Volatile.Read(ref activeForegroundTitle),
            Devices: deviceAssignments.Values.ToArray(),
            Windows: windows,
            PluginProfiles: pluginProfiles.Keys.ToArray(),
            ProfilePriorityOrder: orderCopy);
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
            _ => ResolvePrioritizedAutoProfile(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle))
        };

        var updated = deviceAssignments.AddOrUpdate(
            req.DeviceId,
            id => new CompanionDeviceAssignment(id, id, mode, prof, mode == "window_portal" ? req.PortalWindowId : null),
            (_, existing) => existing with
            {
                Mode = mode,
                ActiveProfileId = prof,
                PortalWindowId = mode == "window_portal" ? req.PortalWindowId : null,
                PinnedProfileId = null,
                PinnedWindowId = null
            });

        _ = PushSurfaceForDeviceAsync(updated, CancellationToken.None);
        return GetStatusSnapshot();
    }

    public async Task<CompanionStatusSnapshot> SetPriorityOrderAsync(string[] order, CancellationToken ct = default)
    {
        var normalized = new List<string>();
        foreach (string raw in order ?? [])
        {
            string k = (raw ?? "").Trim().ToLowerInvariant();
            if (Array.IndexOf(DefaultPriorityOrder, k) >= 0 && !normalized.Contains(k, StringComparer.OrdinalIgnoreCase))
                normalized.Add(k);
        }
        foreach (string d in DefaultPriorityOrder)
        {
            if (!normalized.Contains(d, StringComparer.OrdinalIgnoreCase))
                normalized.Add(d);
        }

        lock (prefsGate)
        {
            profilePriorityOrder = [.. normalized];
            SavePersistedPrefsUnsafe();
        }

        string resolved = ResolvePrioritizedAutoProfile(
            Volatile.Read(ref activeForegroundProcess),
            Volatile.Read(ref activeForegroundTitle));

        foreach (var kv in deviceAssignments)
        {
            var dev = kv.Value;
            if (dev.Mode == "auto" && string.IsNullOrWhiteSpace(dev.PinnedProfileId))
            {
                var updated = dev with { ActiveProfileId = resolved };
                deviceAssignments[kv.Key] = updated;
                await PushSurfaceForDeviceAsync(updated, ct).ConfigureAwait(false);
            }
        }
        return GetStatusSnapshot();
    }

    public async Task<CompanionStatusSnapshot> SetPinAsync(CompanionPinSetRequest req, CancellationToken ct = default)
    {
        var targets = string.IsNullOrWhiteSpace(req.DeviceId) || req.DeviceId == "*"
            ? deviceAssignments.Keys.ToArray()
            : [req.DeviceId.Trim()];

        foreach (string id in targets)
        {
            var updated = deviceAssignments.AddOrUpdate(
                id,
                k => req.Pinned
                    ? new CompanionDeviceAssignment(
                        k, k,
                        string.Equals(req.ProfileId, "window_portal", StringComparison.OrdinalIgnoreCase) ? "window_portal" : "locked_profile",
                        req.ProfileId ?? "default",
                        req.PortalWindowId,
                        req.ProfileId ?? "default",
                        req.PortalWindowId)
                    : new CompanionDeviceAssignment(k, k, "auto", ResolvePrioritizedAutoProfile(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle))),
                (_, existing) =>
                {
                    if (req.Pinned)
                    {
                        string pinProf = string.IsNullOrWhiteSpace(req.ProfileId) ? existing.ActiveProfileId : req.ProfileId.Trim();
                        string? pinWin = req.PortalWindowId ?? existing.PortalWindowId;
                        string nextMode = string.Equals(pinProf, "window_portal", StringComparison.OrdinalIgnoreCase) ? "window_portal" : "locked_profile";
                        return existing with
                        {
                            Mode = nextMode,
                            ActiveProfileId = pinProf,
                            PortalWindowId = nextMode == "window_portal" ? pinWin : null,
                            PinnedProfileId = pinProf,
                            PinnedWindowId = nextMode == "window_portal" ? pinWin : null
                        };
                    }
                    else
                    {
                        string autoProf = ResolvePrioritizedAutoProfile(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle));
                        return existing with
                        {
                            Mode = "auto",
                            ActiveProfileId = autoProf,
                            PortalWindowId = null,
                            PinnedProfileId = null,
                            PinnedWindowId = null
                        };
                    }
                });

            await PushSurfaceForDeviceAsync(updated, ct).ConfigureAwait(false);
        }
        return GetStatusSnapshot();
    }

    public async Task HandlePluginSurfacePushAsync(CompanionSurfaceDocument doc, CancellationToken ct)
    {
        pluginProfiles[doc.ProfileId] = doc;
        pluginTimestamps[doc.ProfileId] = DateTimeOffset.UtcNow;

        string resolvedPriority = ResolvePrioritizedAutoProfile(
            Volatile.Read(ref activeForegroundProcess),
            Volatile.Read(ref activeForegroundTitle));

        foreach (var kv in deviceAssignments)
        {
            var dev = kv.Value;
            if (!string.IsNullOrWhiteSpace(dev.PinnedProfileId))
            {
                // Keep pinned screen locked unless the pinned profile itself matches the pushed update.
                if (string.Equals(dev.PinnedProfileId, doc.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                    SendSurfaceToPeerAsync is not null)
                {
                    await SendSurfaceToPeerAsync(dev.DeviceId, doc with { Pinned = true }, ct).ConfigureAwait(false);
                }
                continue;
            }
            if (dev.Mode == "window_portal") continue;
            if (string.Equals(dev.ActiveProfileId, doc.ProfileId, StringComparison.OrdinalIgnoreCase) ||
                (dev.Mode == "auto" && string.Equals(resolvedPriority, doc.ProfileId, StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(dev.ActiveProfileId, doc.ProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    dev = dev with { ActiveProfileId = doc.ProfileId };
                    deviceAssignments[kv.Key] = dev;
                }
                if (SendSurfaceToPeerAsync is not null)
                    await SendSurfaceToPeerAsync(dev.DeviceId, doc with { Pinned = false }, ct).ConfigureAwait(false);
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

        if (string.Equals(ev.Action, "pin_toggle", StringComparison.OrdinalIgnoreCase))
        {
            bool currentlyPinned = deviceAssignments.TryGetValue(deviceId, out var cur) &&
                                   !string.IsNullOrWhiteSpace(cur.PinnedProfileId);
            await SetPinAsync(new CompanionPinSetRequest(deviceId, Pinned: !currentlyPinned), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(ev.Action, "camera_request", StringComparison.OrdinalIgnoreCase))
        {
            await RequestCameraCaptureAsync(deviceId, ct).ConfigureAwait(false);
            return;
        }

        if (TriggerDeckAction is not null)
        {
            if (ev.Action is "dial_change" or "dial_step")
            {
                string dialKey = $"{deviceId}:{ev.WidgetId}";
                double prev = dialValues.TryGetValue(dialKey, out double existingVal) ? existingVal : 50.0;
                double next = ev.Value ?? prev;
                dialValues[dialKey] = next;

                if (!string.IsNullOrWhiteSpace(ev.Payload))
                {
                    _ = TriggerDeckAction(ev.Payload);
                    return;
                }

                if (Math.Abs(next - prev) >= 1.0)
                {
                    _ = TriggerDeckAction(next >= prev ? "deck:creative_dial_up" : "deck:creative_dial_down");
                }
                return;
            }

            if (!string.IsNullOrWhiteSpace(ev.Payload))
            {
                _ = TriggerDeckAction(ev.Payload);
                return;
            }

            if (!string.IsNullOrWhiteSpace(ev.Action) &&
                ev.Action.StartsWith("deck:", StringComparison.OrdinalIgnoreCase))
            {
                _ = TriggerDeckAction(ev.Action);
            }
        }
    }

    public static CompanionSurfaceDocument BuildMinecraftDemoDocument()
    {
        long rev = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hotbar = new CompanionSlotItem[]
        {
            new(0, "minecraft:netherite_sword", "Netherite Sword", 1, Durability: 210, MaxDurability: 2031, ColorHex: "#5E5CE6", Selected: true, Enchanted: true, Category: "weapon"),
            new(1, "minecraft:diamond_pickaxe", "Fortune Pick", 1, Durability: 340, MaxDurability: 1561, ColorHex: "#0A84FF", Enchanted: true, Category: "tool"),
            new(2, "minecraft:diamond_axe", "Silk Axe", 1, Durability: 95, MaxDurability: 1561, ColorHex: "#0A84FF", Enchanted: true, Category: "tool"),
            new(3, "minecraft:bow", "Power V Bow", 1, Durability: 44, MaxDurability: 384, ColorHex: "#FF9F0A", Enchanted: true, Category: "weapon"),
            new(4, "minecraft:golden_apple", "Golden Apple", 6, ColorHex: "#FFD60A", Enchanted: true, Category: "food"),
            new(5, "minecraft:cooked_beef", "Steak", 32, ColorHex: "#AC8E68", Category: "food"),
            new(6, "minecraft:ender_pearl", "Ender Pearl", 12, ColorHex: "#30D158", Category: "utility"),
            new(7, "minecraft:torch", "Torch", 48, ColorHex: "#FF9F0A", Category: "block"),
            new(8, "minecraft:water_bucket", "Water Bucket", 1, ColorHex: "#32ADE6", Category: "utility"),
        };

        var inventory = new CompanionSlotItem[27];
        for (int i = 0; i < inventory.Length; i++)
        {
            int slotIndex = 9 + i;
            inventory[i] = i switch
            {
                0 => new CompanionSlotItem(slotIndex, "minecraft:diamond", "Diamond", 18, ColorHex: "#32ADE6", Category: "ore"),
                1 => new CompanionSlotItem(slotIndex, "minecraft:netherite_ingot", "Netherite", 3, ColorHex: "#636366", Category: "ore"),
                2 => new CompanionSlotItem(slotIndex, "minecraft:totem_of_undying", "Totem", 1, ColorHex: "#FFD60A", Enchanted: true, Category: "utility"),
                3 => new CompanionSlotItem(slotIndex, "minecraft:cobblestone", "Cobble", 64, ColorHex: "#8E8E93", Category: "block"),
                4 => new CompanionSlotItem(slotIndex, "minecraft:oak_planks", "Oak Planks", 42, ColorHex: "#AC8E68", Category: "block"),
                5 => new CompanionSlotItem(slotIndex, "minecraft:arrow", "Arrow", 64, ColorHex: "#8E8E93", Category: "ammo"),
                6 => new CompanionSlotItem(slotIndex, "minecraft:elytra", "Elytra", 1, Durability: 88, MaxDurability: 432, ColorHex: "#BF5AF2", Enchanted: true, Category: "armor"),
                7 => new CompanionSlotItem(slotIndex, "minecraft:firework_rocket", "Firework", 28, ColorHex: "#FF453A", Category: "utility"),
                _ => new CompanionSlotItem(slotIndex)
            };
        }

        return new CompanionSurfaceDocument(
            ProfileId: "minecraft",
            Title: "Minecraft Dual-Screen HUD (Demo)",
            Subtitle: "Overworld · XYZ 124 68 -310 · Always-On Inventory",
            Source: "backthread.demo",
            Revision: rev,
            Columns: 9,
            Widgets:
            [
                new CompanionWidget(Id: "mc_hp", Type: "gauge", Label: "Health", Value: 20, MaxValue: 20, Unit: "HP", ColorHex: "#FF453A"),
                new CompanionWidget(Id: "mc_food", Type: "gauge", Label: "Hunger", Value: 18, MaxValue: 20, Unit: "Food", ColorHex: "#FF9F0A"),
                new CompanionWidget(Id: "mc_hotbar", Type: "slot_grid", Label: "Hotbar (1-9 · Tap to Equip)", Slots: hotbar),
                new CompanionWidget(Id: "mc_inv", Type: "slot_grid", Label: "Backpack (27 Slots · No E Key Needed)", Slots: inventory),
                new CompanionWidget(Id: "mc_cam", Type: "button_pad", Label: "Snap Screenshot", Sublabel: "Win+Shift+S", ActionId: "deck:screenshot", Payload: "deck:screenshot", ColorHex: "#30D158"),
            ]);
    }

    public async Task<CompanionStatusSnapshot> PushTestSurfaceAsync(
        string deviceId,
        string preset,
        string? portalWindowId = null,
        CancellationToken ct = default)
    {
        string normPreset = (preset ?? "auto").Trim().ToLowerInvariant();
        var targets = string.IsNullOrWhiteSpace(deviceId) || deviceId == "*"
            ? deviceAssignments.Keys.ToArray()
            : [deviceId.Trim()];

        if (normPreset == "minecraft_demo")
        {
            var demoDoc = BuildMinecraftDemoDocument();
            pluginProfiles["minecraft"] = demoDoc;
            pluginTimestamps["minecraft"] = DateTimeOffset.UtcNow;

            foreach (string id in targets)
            {
                var updated = deviceAssignments.AddOrUpdate(
                    id,
                    k => new CompanionDeviceAssignment(k, k, "locked_profile", "minecraft", null),
                    (_, existing) => existing with { Mode = "locked_profile", ActiveProfileId = "minecraft", PortalWindowId = null });
                await PushSurfaceForDeviceAsync(updated, ct).ConfigureAwait(false);
            }
        }
        else if (normPreset == "window_portal")
        {
            string? resolvedWinId = portalWindowId;
            if (string.IsNullOrWhiteSpace(resolvedWinId))
            {
                var windows = ListWindows();
                resolvedWinId = (windows.FirstOrDefault(w => w.IsOccluded) ?? windows.FirstOrDefault())?.WindowId;
            }

            foreach (string id in targets)
            {
                var updated = deviceAssignments.AddOrUpdate(
                    id,
                    k => new CompanionDeviceAssignment(k, k, "window_portal", "window_portal", resolvedWinId),
                    (_, existing) => existing with { Mode = "window_portal", ActiveProfileId = "window_portal", PortalWindowId = resolvedWinId });
                await PushSurfaceForDeviceAsync(updated, ct).ConfigureAwait(false);
            }
        }
        else
        {
            if (pluginProfiles.TryGetValue("minecraft", out var existingDemo) &&
                string.Equals(existingDemo.Source, "backthread.demo", StringComparison.OrdinalIgnoreCase))
            {
                pluginProfiles.TryRemove("minecraft", out _);
                pluginTimestamps.TryRemove("minecraft", out _);
            }

            string autoProfile = ResolveAutoProfileId(Volatile.Read(ref activeForegroundProcess), Volatile.Read(ref activeForegroundTitle));
            foreach (string id in targets)
            {
                var updated = deviceAssignments.AddOrUpdate(
                    id,
                    k => new CompanionDeviceAssignment(k, k, "auto", autoProfile, null),
                    (_, existing) => existing with { Mode = "auto", ActiveProfileId = autoProfile, PortalWindowId = null });
                await PushSurfaceForDeviceAsync(updated, ct).ConfigureAwait(false);
            }
        }

        return GetStatusSnapshot();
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
                        new CompanionWidget(Id: "mc_shot", Type: "button_pad", Label: "Quick Screenshot", Sublabel: "Win+Shift+S", ActionId: "deck:screenshot", Payload: "deck:screenshot", ColorHex: "#0A84FF"),
                        new CompanionWidget(Id: "mc_cam", Type: "button_pad", Label: "Continuity Camera", ActionId: "camera_request", ColorHex: "#30D158")
                    ]);

            case "game":
                return new CompanionSurfaceDocument(
                    ProfileId: "game",
                    Title: "Game Macro & Command HUD",
                    Subtitle: Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "gm_shot", Type: "button_pad", Label: "Quick Capture", Sublabel: "Win+Shift+S", ColorHex: "#0A84FF", ActionId: "deck:screenshot", Payload: "deck:screenshot"),
                        new CompanionWidget(Id: "gm_mic", Type: "button_pad", Label: "Mute Mic", Sublabel: "Toggle", ColorHex: "#FF453A", ActionId: "deck:mic_mute", Payload: "deck:mic_mute"),
                        new CompanionWidget(Id: "gm_mute", Type: "button_pad", Label: "Mute PC Audio", Sublabel: "System", ColorHex: "#FF9F0A", ActionId: "deck:audio_mute", Payload: "deck:audio_mute"),
                        new CompanionWidget(Id: "gm_play", Type: "button_pad", Label: "Play / Pause", Sublabel: "Media", ColorHex: "#5E5CE6", ActionId: "deck:media_toggle", Payload: "deck:media_toggle"),
                        new CompanionWidget(Id: "gm_next", Type: "button_pad", Label: "Next Track", Sublabel: "Music", ColorHex: "#32ADE6", ActionId: "deck:media_next", Payload: "deck:media_next"),
                        new CompanionWidget(Id: "gm_cam", Type: "button_pad", Label: "Snap Photo -> PC", Sublabel: "Clipboard", ColorHex: "#30D158", ActionId: "camera_request")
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
                        new CompanionWidget(Id: "vs_build", Type: "button_pad", Label: "Build", Sublabel: "Ctrl+Shift+B", ColorHex: "#0A84FF", ActionId: "deck:vs_build", Payload: "deck:vs_build"),
                        new CompanionWidget(Id: "vs_run", Type: "button_pad", Label: "Run / Debug", Sublabel: "F5", ColorHex: "#30D158", ActionId: "deck:vs_run", Payload: "deck:vs_run"),
                        new CompanionWidget(Id: "vs_term", Type: "button_pad", Label: "Terminal", Sublabel: "Ctrl+`", ColorHex: "#5E5CE6", ActionId: "deck:vs_terminal", Payload: "deck:vs_terminal"),
                        new CompanionWidget(Id: "vs_fmt", Type: "button_pad", Label: "Format Doc", Sublabel: "Shift+Alt+F", ColorHex: "#FF9F0A", ActionId: "deck:vs_format", Payload: "deck:vs_format"),
                        new CompanionWidget(Id: "vs_cmt", Type: "button_pad", Label: "Toggle Comment", Sublabel: "Ctrl+/", ColorHex: "#32ADE6", ActionId: "deck:vs_comment", Payload: "deck:vs_comment"),
                        new CompanionWidget(Id: "vs_find", Type: "button_pad", Label: "Find in Files", Sublabel: "Ctrl+Shift+F", ColorHex: "#BF5AF2", ActionId: "deck:vs_search", Payload: "deck:vs_search"),
                        new CompanionWidget(Id: "vs_cam", Type: "button_pad", Label: "Quick Photo", Sublabel: "-> Clipboard", ColorHex: "#30D158", ActionId: "camera_request", Payload: "camera")
                    ]);

            case "browser":
                return new CompanionSurfaceDocument(
                    ProfileId: "browser",
                    Title: "Browser & Video Control",
                    Subtitle: Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "br_offload", Type: "button_pad", Label: "Offload Video -> iPhone", Sublabel: "Pause PC & Switch", ColorHex: "#FF453A", ActionId: "deck:video_offload", Payload: "deck:video_offload"),
                        new CompanionWidget(Id: "br_return", Type: "button_pad", Label: "Return Video -> PC", Sublabel: "Resume PC", ColorHex: "#30D158", ActionId: "deck:video_return", Payload: "deck:video_return"),
                        new CompanionWidget(Id: "br_back10", Type: "button_pad", Label: "-10s Rewind", Sublabel: "J", ColorHex: "#0A84FF", ActionId: "deck:browser_back10", Payload: "deck:browser_back10"),
                        new CompanionWidget(Id: "br_fwd10", Type: "button_pad", Label: "+10s Forward", Sublabel: "L", ColorHex: "#0A84FF", ActionId: "deck:browser_fwd10", Payload: "deck:browser_fwd10"),
                        new CompanionWidget(Id: "br_newtab", Type: "button_pad", Label: "New Tab", Sublabel: "Ctrl+T", ColorHex: "#5E5CE6", ActionId: "deck:browser_newtab", Payload: "deck:browser_newtab"),
                        new CompanionWidget(Id: "br_close", Type: "button_pad", Label: "Close Tab", Sublabel: "Ctrl+W", ColorHex: "#FF9F0A", ActionId: "deck:browser_closetab", Payload: "deck:browser_closetab"),
                        new CompanionWidget(Id: "br_cam", Type: "button_pad", Label: "Scan Note / Document", Sublabel: "Camera -> PC", ColorHex: "#30D158", ActionId: "camera_request")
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
                        new CompanionWidget(Id: "cr_zoom", Type: "dial", Label: "Brush / Timeline Size", Value: 50, MaxValue: 100, Unit: "%", ColorHex: "#FF9F0A"),
                        new CompanionWidget(Id: "cr_undo", Type: "button_pad", Label: "Undo", Sublabel: "Ctrl+Z", ColorHex: "#0A84FF", ActionId: "deck:undo", Payload: "deck:undo"),
                        new CompanionWidget(Id: "cr_redo", Type: "button_pad", Label: "Redo", Sublabel: "Ctrl+Y", ColorHex: "#5E5CE6", ActionId: "deck:redo", Payload: "deck:redo"),
                        new CompanionWidget(Id: "cr_fit", Type: "button_pad", Label: "Fit Screen", Sublabel: "Ctrl+0", ColorHex: "#32ADE6", ActionId: "deck:creative_fit", Payload: "deck:creative_fit"),
                        new CompanionWidget(Id: "cr_export", Type: "button_pad", Label: "Quick Export", Sublabel: "Ctrl+Shift+E", ColorHex: "#FF9F0A", ActionId: "deck:creative_export", Payload: "deck:creative_export"),
                        new CompanionWidget(Id: "cr_cam", Type: "button_pad", Label: "Snap Reference", Sublabel: "Camera -> PC", ColorHex: "#30D158", ActionId: "camera_request")
                    ]);

            case "meeting":
                return new CompanionSurfaceDocument(
                    ProfileId: "meeting",
                    Title: "Meeting Control (Zoom / Meet / Teams)",
                    Subtitle: string.IsNullOrWhiteSpace(Volatile.Read(ref activeForegroundTitle)) ? "Active Call" : Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "mt_mic", Type: "button_pad", Label: "Mute / Unmute Mic", Sublabel: "System Mic", ColorHex: "#FF453A", ActionId: "deck:meeting_mic", Payload: "deck:meeting_mic"),
                        new CompanionWidget(Id: "mt_cam", Type: "button_pad", Label: "Toggle Camera", Sublabel: "Alt+V / Video", ColorHex: "#0A84FF", ActionId: "deck:meeting_cam", Payload: "deck:meeting_cam"),
                        new CompanionWidget(Id: "mt_hand", Type: "button_pad", Label: "Raise Hand", Sublabel: "Alt+Y", ColorHex: "#FF9F0A", ActionId: "deck:meeting_hand", Payload: "deck:meeting_hand"),
                        new CompanionWidget(Id: "mt_share", Type: "button_pad", Label: "Share Screen", Sublabel: "Alt+S", ColorHex: "#30D158", ActionId: "deck:meeting_share", Payload: "deck:meeting_share"),
                        new CompanionWidget(Id: "mt_audio", Type: "button_pad", Label: "Mute PC Audio", Sublabel: "Speaker", ColorHex: "#5E5CE6", ActionId: "deck:audio_mute", Payload: "deck:audio_mute"),
                        new CompanionWidget(Id: "mt_leave", Type: "button_pad", Label: "Leave / End Call", Sublabel: "Alt+Q", ColorHex: "#FF453A", ActionId: "deck:meeting_leave", Payload: "deck:meeting_leave")
                    ]);

            case "chat":
            {
                var clips = (GetClipboardHistory?.Invoke() ?? [])
                    .Take(4)
                    .Select(c => new CompanionFeedEntry(c.Id, c.OriginName, c.Preview, "clip_paste", c.Id))
                    .ToArray();
                return new CompanionSurfaceDocument(
                    ProfileId: "chat",
                    Title: "Chat & Voice Companion",
                    Subtitle: Volatile.Read(ref activeForegroundTitle),
                    Source: "backthread.builtin",
                    Revision: rev,
                    Columns: 2,
                    Widgets:
                    [
                        new CompanionWidget(Id: "ch_mic", Type: "button_pad", Label: "Mute Microphone", Sublabel: "Toggle Mic", ColorHex: "#FF453A", ActionId: "deck:mic_mute", Payload: "deck:mic_mute"),
                        new CompanionWidget(Id: "ch_deaf", Type: "button_pad", Label: "Mute PC Audio", Sublabel: "Quick Deafen", ColorHex: "#FF9F0A", ActionId: "deck:audio_mute", Payload: "deck:audio_mute"),
                        new CompanionWidget(Id: "ch_shot", Type: "button_pad", Label: "Capture Region", Sublabel: "Win+Shift+S", ColorHex: "#0A84FF", ActionId: "deck:screenshot", Payload: "deck:screenshot"),
                        new CompanionWidget(Id: "ch_cam", Type: "button_pad", Label: "Instant Photo", Sublabel: "Camera -> Clipboard", ColorHex: "#30D158", ActionId: "camera_request"),
                        new CompanionWidget(Id: "clip_feed", Type: "feed", Label: "Quick Reply Snippets & Clipboard", SpanCols: 2, Feed: clips)
                    ]);
            }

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
                        new CompanionWidget(Id: "btn_shot", Type: "button_pad", Label: "Quick Screenshot", Sublabel: "Win+Shift+S", ColorHex: "#0A84FF", ActionId: "deck:screenshot", Payload: "deck:screenshot"),
                        new CompanionWidget(Id: "btn_portal", Type: "button_pad", Label: "Desktop Lock", Sublabel: "Lock Screen", ColorHex: "#FF9F0A", ActionId: "deck:lock", Payload: "deck:lock")
                    ]);
            }
        }
    }

    public static string ResolveAutoProfileId(string? processName, string? windowTitle)
    {
        if (IsMeetingWindow(processName, windowTitle))
            return "meeting";
        if (IsMinecraftWindow(processName, windowTitle))
            return "minecraft";

        string proc = (processName ?? "").Trim().ToLowerInvariant();
        if (proc is "code" or "devenv" or "rider64" or "idea64" or "windowsterminal" or "wt" or "cursor" or "windsurf")
            return "vscode";
        if (proc is "photoshop" or "illustrator" or "premiere" or "adobe premiere pro" or "resolve" or "blender" or "capcut" or "figma" or "krita" or "afterfx")
            return "creative";
        if (proc is "discord" or "zalo" or "telegram" or "slack" or "messenger" or "teams" or "ms-teams")
            return "chat";
        if (proc is "chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi" or "arc" or "notion" or "obsidian")
            return "browser";
        if (proc is "league of legends" or "valorant-win64-shipping" or "eldenring" or "genshinimpact" or "cs2" or "dota2" or "overwatch" or "cyberpunk2077" or "gta5" or "r5apex" or "fortniteclient-win64-shipping" or "starrail" or "terraria" or "stardew valley" or "robloxplayerbeta")
            return "game";
        return "default";
    }

    public string ResolvePrioritizedAutoProfile(string? processName, string? windowTitle, IEnumerable<string>? extraActiveProfiles = null)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string fg = ResolveAutoProfileId(processName, windowTitle);
        candidates.Add(fg);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (var kv in pluginTimestamps)
        {
            if (now - kv.Value <= TimeSpan.FromMinutes(2))
                candidates.Add(kv.Key);
        }

        if (extraActiveProfiles is not null)
        {
            foreach (string extra in extraActiveProfiles)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                    candidates.Add(extra.Trim().ToLowerInvariant());
            }
        }

        if (enableOsHooks && OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var win in Win32WindowPortalCapture.ListCapturableWindows())
                {
                    string wp = ResolveAutoProfileId(win.ProcessName, win.Title);
                    if (wp is "meeting" or "minecraft")
                        candidates.Add(wp);
                }
            }
            catch { }
        }

        string[] order;
        lock (prefsGate) order = [.. profilePriorityOrder];
        foreach (string ranked in order)
        {
            if (candidates.Contains(ranked))
                return ranked;
        }
        return fg;
    }

    private static bool IsMeetingWindow(string? processName, string? windowTitle)
    {
        string proc = (processName ?? "").Trim().ToLowerInvariant();
        string title = (windowTitle ?? "").Trim().ToLowerInvariant();
        return proc is "zoom" or "cpthost" or "ciscocollabhost" or "webex" or "ms-teams" or "teams" ||
               title.Contains("zoom meeting") ||
               title.Contains("google meet") ||
               title.Contains("microsoft teams") ||
               title.StartsWith("meet - ");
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
        string autoProfile = ResolvePrioritizedAutoProfile(processName, title);

        foreach (var kv in deviceAssignments)
        {
            if (kv.Value.Mode != "auto" || !string.IsNullOrWhiteSpace(kv.Value.PinnedProfileId)) continue;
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
            bool pinned = !string.IsNullOrWhiteSpace(dev.PinnedProfileId);
            await SendSurfaceToPeerAsync(dev.DeviceId, doc with { Pinned = pinned }, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private void LoadPersistedPrefs()
    {
        try
        {
            if (!File.Exists(prefsPath)) return;
            var loaded = JsonSerializer.Deserialize(File.ReadAllText(prefsPath), HostJsonContext.Default.CompanionPersistedPrefs);
            if (loaded?.ProfilePriorityOrder is { Length: > 0 } order)
            {
                lock (prefsGate)
                {
                    var normalized = new List<string>();
                    foreach (string raw in order)
                    {
                        string k = (raw ?? "").Trim().ToLowerInvariant();
                        if (Array.IndexOf(DefaultPriorityOrder, k) >= 0 && !normalized.Contains(k, StringComparer.OrdinalIgnoreCase))
                            normalized.Add(k);
                    }
                    foreach (string d in DefaultPriorityOrder)
                    {
                        if (!normalized.Contains(d, StringComparer.OrdinalIgnoreCase))
                            normalized.Add(d);
                    }
                    profilePriorityOrder = [.. normalized];
                }
            }
        }
        catch { }
    }

    private void SavePersistedPrefsUnsafe()
    {
        try
        {
            string tmp = prefsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(
                new CompanionPersistedPrefs(profilePriorityOrder),
                HostJsonContext.Default.CompanionPersistedPrefs));
            File.Move(tmp, prefsPath, overwrite: true);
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
