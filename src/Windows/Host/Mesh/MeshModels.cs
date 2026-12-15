namespace BackThread.Host.Mesh;

public enum MeshRole
{
    Master = 0,
    Peer = 1
}

public sealed record MonitorDisplayRect(
    int Index,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsPrimary);

public sealed record ScreenMetricsSnapshot(
    int Width,
    int Height,
    double Scale = 1.0,
    int OriginX = 0,
    int OriginY = 0,
    MonitorDisplayRect[]? Monitors = null);

public sealed record MeshNodeLayout(
    string NodeId,
    string Name,
    string DeviceKind, // "windows" | "macos" | "ios"
    string Role,       // "Master" | "Peer"
    int Width,
    int Height,
    double Scale,
    int LayoutX,
    int LayoutY,
    bool Online,
    bool IsLocal,
    bool SupportsKvm,
    bool SupportsFileDrag,
    int BulkPort = 0,
    string? HostAddress = null,
    string? Fingerprint = null,
    MonitorDisplayRect[]? Monitors = null);

public sealed record MeshMasterProfile(
    string PcId,
    string PcName,
    string Fingerprint,
    string SessionKeyHex,
    int Port,
    string[] Hosts,
    long PairedAtUnixMs);

public sealed record MeshKvmConfig
{
    public string Role { get; set; } = "Master"; // "Master" | "Peer"
    public bool KvmEnabled { get; set; } = true;
    public bool FileDragEnabled { get; set; } = true;
    public int EdgeDwellMs { get; set; } = 40;
    public int CornerDeadZonePx { get; set; } = 24;
    public bool AllowCornerCrossing { get; set; }
    public bool SwapCtrlCmdForMac { get; set; } = true;
    public string RightClickAction { get; set; } = "back_swipe"; // "back_swipe" | "home" | "long_press"
    public double ScrollSensitivity { get; set; } = 1.0;
    public bool QuickJumpHotkeyEnabled { get; set; } = true;
    public string? ActiveMasterPcId { get; set; }
    public MeshNodeLayout[] SavedLayout { get; set; } = [];
}

public sealed record MeshNodePositionUpdate(string NodeId, int LayoutX, int LayoutY);
public sealed record MeshLayoutUpdateRequest(MeshNodePositionUpdate[] Nodes);
public sealed record MeshRoleSetRequest(string Role, string? MasterPcId = null);
public sealed record MeshPairMasterRequest(string PairingUri);
public sealed record MeshKvmSettingsRequest(
    bool? KvmEnabled = null,
    bool? FileDragEnabled = null,
    int? EdgeDwellMs = null,
    int? CornerDeadZonePx = null,
    bool? SwapCtrlCmdForMac = null,
    bool? AllowCornerCrossing = null,
    string? RightClickAction = null,
    double? ScrollSensitivity = null,
    bool? QuickJumpHotkeyEnabled = null);

public sealed record MeshActiveTransferSnapshot(
    string TransferId,
    string Direction, // "outgoing" | "incoming"
    string Mode,      // "speculative" | "promise"
    string ItemName,
    long BytesTransferred,
    long TotalBytes,
    string State,     // "prestreaming" | "promised" | "transferring" | "completed" | "cancelled" | "failed"
    string? Sha256Hex = null,
    string? Error = null);

public sealed record MeshStatusSnapshot(
    string Role,
    string LocalNodeId,
    string LocalName,
    string LocalDeviceKind,
    int BulkPort,
    int MaxPeerSessions,
    bool KvmEnabled,
    bool FileDragEnabled,
    int EdgeDwellMs,
    int CornerDeadZonePx,
    bool SwapCtrlCmdForMac,
    string? ActiveKvmTargetNodeId,
    bool IsBeingControlledRemotely,
    string? ConnectedMasterPcId,
    string? ConnectedMasterName,
    string PeerClientState,
    string? PeerClientError,
    MeshNodeLayout[] Nodes,
    BackThread.Transport.MdnsDiscoveredHost[] DiscoveredMasters,
    MeshMasterSummary[] SavedMasters,
    MeshActiveTransferSnapshot[] Transfers,
    bool AllowCornerCrossing = false,
    string RightClickAction = "back_swipe",
    double ScrollSensitivity = 1.0,
    bool QuickJumpHotkeyEnabled = true);

public sealed record MeshMasterSummary(
    string PcId,
    string PcName,
    string CheckCode,
    int Port,
    string[] Hosts,
    bool Active);
