namespace BackThread.Host.Companion;

public sealed record CompanionSlotItem(
    int SlotIndex,
    string? ItemId = null,
    string? Name = null,
    int Count = 0,
    int Durability = 0,
    int MaxDurability = 0,
    string? ColorHex = null,
    bool Selected = false,
    bool Enchanted = false,
    string? Category = null);

public sealed record CompanionFeedEntry(
    string Id,
    string Title,
    string Subtitle,
    string? ActionId = null,
    string? Payload = null);

public sealed record CompanionWidget(
    string Id,
    string Type, // "slot_grid" | "button_pad" | "dial" | "gauge" | "feed" | "window_portal"
    string? Label = null,
    string? Sublabel = null,
    int? SpanCols = null,
    int? SpanRows = null,
    string? ColorHex = null,
    double? Value = null,
    double? MaxValue = null,
    string? Unit = null,
    CompanionSlotItem[]? Slots = null,
    CompanionFeedEntry[]? Feed = null,
    string? PortalWindowId = null,
    string? ActionId = null,
    string? Payload = null);

public sealed record CompanionSurfaceDocument(
    string ProfileId,
    string Title,
    string Subtitle,
    string Source,
    long Revision,
    int Columns,
    CompanionWidget[] Widgets,
    bool Pinned = false);

public sealed record CompanionSurfaceEvent(
    string DeviceId,
    string ProfileId,
    string WidgetId,
    string Action,
    int? SlotIndex = null,
    double? Value = null,
    string? Payload = null,
    long TimestampMs = 0);

public sealed record PortalWindowInfo(
    string WindowId,
    long Handle,
    string Title,
    string ProcessName,
    int Width,
    int Height,
    bool IsOccluded);

public sealed record PortalTouchRequest(
    string WindowId,
    string Kind, // "tap" | "right_click" | "scroll" | "drag_start" | "drag_move" | "drag_end"
    double NormX,
    double NormY,
    double DeltaY = 0.0);

public sealed record CompanionDeviceAssignment(
    string DeviceId,
    string DeviceName,
    string Mode, // "auto" | "locked_profile" | "window_portal"
    string ActiveProfileId,
    string? PortalWindowId = null,
    string? PinnedProfileId = null,
    string? PinnedWindowId = null);

public sealed record CompanionAssignRequest(
    string DeviceId,
    string Mode,
    string? ProfileId = null,
    string? PortalWindowId = null);

public sealed record CompanionPrioritySetRequest(string[] ProfileOrder);

public sealed record CompanionPinSetRequest(
    string DeviceId,
    bool Pinned,
    string? ProfileId = null,
    string? PortalWindowId = null);

public sealed record CompanionPersistedPrefs(string[]? ProfilePriorityOrder = null);

public sealed record CompanionTestRequest(
    string DeviceId,
    string Preset,
    string? PortalWindowId = null);

public sealed record CompanionStatusSnapshot(
    bool Enabled,
    string ApiUrl,
    int ApiPort,
    string TokenPath,
    string ActiveForegroundProcess,
    string ActiveForegroundTitle,
    CompanionDeviceAssignment[] Devices,
    PortalWindowInfo[] Windows,
    string[] PluginProfiles,
    string[]? ProfilePriorityOrder = null);

public sealed record CompanionEventsResponse(
    long Seq,
    CompanionSurfaceEvent[] Events);

public sealed record CompanionHealthResponse(
    bool Ok,
    string Version);
