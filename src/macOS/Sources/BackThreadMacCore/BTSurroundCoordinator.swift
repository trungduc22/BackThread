import CBTWire
import Foundation

public struct BTSurroundSpeakerState: Identifiable, Sendable, Equatable {
    public var id: String { nodeId }
    public let nodeId: String
    public var displayName: String
    public var deviceKind: String
    public var route: String
    public var role: String
    public var stageX: Double
    public var stageY: Double
    public var delayOffsetMs: Double
    public var gain: Float
    public var muted: Bool
    public var online: Bool
    public var isLocalMac: Bool
    public var canBeAudioSource: Bool
    public var estimatedLatencyMs: Double
    public var appliedAdditionalDelayMs: Double

    public init(
        nodeId: String,
        displayName: String,
        deviceKind: String,
        route: String,
        role: String = "stereo",
        stageX: Double = 0.0,
        stageY: Double = 0.0,
        delayOffsetMs: Double = 0.0,
        gain: Float = 1.0,
        muted: Bool = false,
        online: Bool = true,
        isLocalMac: Bool = false,
        canBeAudioSource: Bool = false,
        estimatedLatencyMs: Double = 45.0,
        appliedAdditionalDelayMs: Double = 0.0
    ) {
        self.nodeId = nodeId
        self.displayName = displayName
        self.deviceKind = deviceKind
        self.route = route
        self.role = role
        self.stageX = stageX
        self.stageY = stageY
        self.delayOffsetMs = delayOffsetMs
        self.gain = gain
        self.muted = muted
        self.online = online
        self.isLocalMac = isLocalMac
        self.canBeAudioSource = canBeAudioSource
        self.estimatedLatencyMs = estimatedLatencyMs
        self.appliedAdditionalDelayMs = appliedAdditionalDelayMs
    }
}

public struct BTSurroundSavedConfig: Codable, Sendable, Equatable {
    public var role: String = "stereo"
    public var stageX: Double = 0.0
    public var stageY: Double = 0.0
    public var delayOffsetMs: Double = 0.0
    public var gain: Float = 1.0
    public var muted: Bool = false

    public init(role: String = "stereo", stageX: Double = 0.0, stageY: Double = 0.0, delayOffsetMs: Double = 0.0, gain: Float = 1.0, muted: Bool = false) {
        self.role = role
        self.stageX = stageX
        self.stageY = stageY
        self.delayOffsetMs = delayOffsetMs
        self.gain = gain
        self.muted = muted
    }
}

public struct BTSurroundConfigFile: Codable, Sendable, Equatable {
    public var enabled: Bool = false
    public var preset: String = "5.1"
    public var audioSourceNodeId: String = "local"
    public var speakers: [String: BTSurroundSavedConfig] = [:]

    public init() {}
}

/// Manages Stage 3 Multi-Device Surround Sound & group delay alignment on macOS Host.
public final class BTSurroundCoordinator: @unchecked Sendable {
    public static let localSourceId = "local"
    public static let localSpeakerId = "macos-local"
    public static let minDelayOffsetMs: Double = -50.0
    public static let maxDelayOffsetMs: Double = 50.0
    public static let minGroupTargetMs: Double = 60.0
    public static let maxGroupTargetMs: Double = 800.0

    private struct LiveNode {
        let nodeId: String
        var displayName: String
        var deviceKind: String
        var route: String
        let isLocalMac: Bool
        let canBeAudioSource: Bool
        var online: Bool
        var estimatedLatencyMs: Double
        var appliedAdditionalDelayMs: Double = 0.0
    }

    private let lock = NSLock()
    private let configURL: URL?
    private var config: BTSurroundConfigFile
    private var liveNodes: [String: LiveNode] = [:]
    public private(set) var targetGroupLatencyMs: Double = 0.0

    public init(configURL: URL? = nil) {
        self.configURL = configURL
        if let configURL,
           let data = try? Data(contentsOf: configURL),
           let loaded = try? JSONDecoder().decode(BTSurroundConfigFile.self, from: data) {
            self.config = loaded
        } else {
            self.config = BTSurroundConfigFile()
        }
    }

    public var isEnabled: Bool {
        lock.lock()
        let v = config.enabled
        lock.unlock()
        return v
    }

    public var preset: String {
        lock.lock()
        let v = config.preset
        lock.unlock()
        return v
    }

    public var audioSourceNodeId: String {
        lock.lock()
        let v = config.audioSourceNodeId
        lock.unlock()
        return v
    }

    public static func normalizeRoleName(_ raw: String?) -> String {
        let val = (raw ?? "stereo")
        let role = val.withCString { bt_spatial_role_from_name($0) }
        return String(cString: bt_spatial_role_name(role))
    }

    public static func defaultTingFreqHz(forRole role: String) -> UInt32 {
        switch normalizeRoleName(role) {
        case "fl": return 523
        case "center": return 659
        case "fr": return 784
        case "sr": return 880
        case "sl": return 698
        case "sub": return 110
        default: return 587
        }
    }

    public func registerOrUpdateSpeaker(
        nodeId: String,
        displayName: String,
        deviceKind: String,
        route: String,
        isLocalMac: Bool,
        canBeAudioSource: Bool,
        estimatedLatencyMs: Double? = nil,
        online: Bool = true
    ) {
        guard !nodeId.isEmpty else { return }
        let key = nodeId.lowercased()
        lock.lock()
        let est = estimatedLatencyMs ?? (liveNodes[key]?.estimatedLatencyMs ?? (isLocalMac ? 24.0 : 50.0))
        liveNodes[key] = LiveNode(
            nodeId: nodeId,
            displayName: displayName.isEmpty ? nodeId : displayName,
            deviceKind: deviceKind.lowercased(),
            route: route,
            isLocalMac: isLocalMac,
            canBeAudioSource: canBeAudioSource,
            online: online,
            estimatedLatencyMs: max(0.0, est),
            appliedAdditionalDelayMs: liveNodes[key]?.appliedAdditionalDelayMs ?? 0.0
        )
        if config.speakers[key] == nil {
            let pos = Self.defaultStagePosition(index: liveNodes.count - 1)
            config.speakers[key] = BTSurroundSavedConfig(role: "stereo", stageX: pos.x, stageY: pos.y)
        }
        recalculateDelaysLocked()
        lock.unlock()
    }

    public func removeSpeaker(nodeId: String) {
        let key = nodeId.lowercased()
        lock.lock()
        liveNodes.removeValue(forKey: key)
        if config.audioSourceNodeId.lowercased() == key {
            config.audioSourceNodeId = Self.localSourceId
            saveLocked()
        }
        recalculateDelaysLocked()
        lock.unlock()
    }

    public func updateEstimatedLatency(nodeId: String, estimatedLatencyMs: Double) {
        let key = nodeId.lowercased()
        lock.lock()
        if var n = liveNodes[key] {
            n.estimatedLatencyMs = max(0.0, min(Self.maxGroupTargetMs, estimatedLatencyMs))
            liveNodes[key] = n
            recalculateDelaysLocked()
        }
        lock.unlock()
    }

    public func setEnabled(_ enabled: Bool) {
        lock.lock()
        config.enabled = enabled
        recalculateDelaysLocked()
        saveLocked()
        lock.unlock()
    }

    public func setAudioSource(_ nodeId: String) {
        let key = nodeId.lowercased()
        lock.lock()
        if key == Self.localSourceId {
            config.audioSourceNodeId = Self.localSourceId
        } else if let n = liveNodes[key], n.online, n.canBeAudioSource {
            config.audioSourceNodeId = n.nodeId
        } else {
            config.audioSourceNodeId = Self.localSourceId
        }
        recalculateDelaysLocked()
        saveLocked()
        lock.unlock()
    }

    public func updateSpeaker(
        nodeId: String,
        role: String? = nil,
        stageX: Double? = nil,
        stageY: Double? = nil,
        delayOffsetMs: Double? = nil,
        gain: Float? = nil,
        muted: Bool? = nil
    ) {
        let key = nodeId.lowercased()
        lock.lock()
        var saved = config.speakers[key] ?? BTSurroundSavedConfig()
        if let role { saved.role = Self.normalizeRoleName(role) }
        if let stageX, stageX.isFinite { saved.stageX = (max(-1.0, min(1.0, stageX)) * 1000).rounded() / 1000 }
        if let stageY, stageY.isFinite { saved.stageY = (max(-1.0, min(1.0, stageY)) * 1000).rounded() / 1000 }
        if let delayOffsetMs, delayOffsetMs.isFinite {
            saved.delayOffsetMs = (max(Self.minDelayOffsetMs, min(Self.maxDelayOffsetMs, delayOffsetMs)) * 10).rounded() / 10
        }
        if let gain, gain.isFinite { saved.gain = max(0.0, min(1.5, gain)) }
        if let muted { saved.muted = muted }
        config.speakers[key] = saved
        recalculateDelaysLocked()
        saveLocked()
        lock.unlock()
    }

    public func applyPreset(_ presetName: String) {
        let normalized: String
        switch presetName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "5.1", "surround": normalized = "5.1"
        case "quad", "4.0": normalized = "quad"
        case "stereo-pair", "pair": normalized = "stereo-pair"
        default: normalized = "all-stereo"
        }

        let layout: [(role: String, x: Double, y: Double)]
        switch normalized {
        case "5.1":
            layout = [
                ("fl", -0.70, -0.70),
                ("fr", 0.70, -0.70),
                ("center", 0.0, -0.82),
                ("sl", -0.80, 0.65),
                ("sr", 0.80, 0.65),
                ("sub", 0.0, -0.38)
            ]
        case "quad":
            layout = [
                ("fl", -0.70, -0.70),
                ("fr", 0.70, -0.70),
                ("sl", -0.75, 0.70),
                ("sr", 0.75, 0.70)
            ]
        case "stereo-pair":
            layout = [
                ("fl", -0.70, -0.55),
                ("fr", 0.70, -0.55)
            ]
        default:
            layout = []
        }

        lock.lock()
        config.preset = normalized
        let ordered = liveNodes.values
            .filter { $0.online }
            .sorted { a, b in
                if a.isLocalMac != b.isLocalMac { return a.isLocalMac }
                let aDesk = (a.deviceKind == "windows" || a.deviceKind == "macos")
                let bDesk = (b.deviceKind == "windows" || b.deviceKind == "macos")
                if aDesk != bDesk { return aDesk }
                return a.displayName.localizedCaseInsensitiveCompare(b.displayName) == .orderedAscending
            }

        for (i, n) in ordered.enumerated() {
            let key = n.nodeId.lowercased()
            var saved = config.speakers[key] ?? BTSurroundSavedConfig()
            if layout.isEmpty || i >= layout.count {
                let pos = Self.defaultStagePosition(index: i)
                saved.role = "stereo"
                saved.stageX = pos.x
                saved.stageY = pos.y
            } else {
                saved.role = layout[i].role
                saved.stageX = layout[i].x
                saved.stageY = layout[i].y
            }
            config.speakers[key] = saved
        }
        recalculateDelaysLocked()
        saveLocked()
        lock.unlock()
    }

    public func speakersSnapshot() -> [BTSurroundSpeakerState] {
        lock.lock()
        let result = liveNodes.values
            .sorted { a, b in
                if a.isLocalMac != b.isLocalMac { return a.isLocalMac }
                return a.displayName.localizedCaseInsensitiveCompare(b.displayName) == .orderedAscending
            }
            .map { n -> BTSurroundSpeakerState in
                let saved = config.speakers[n.nodeId.lowercased()] ?? BTSurroundSavedConfig()
                return BTSurroundSpeakerState(
                    nodeId: n.nodeId,
                    displayName: n.displayName,
                    deviceKind: n.deviceKind,
                    route: n.route,
                    role: Self.normalizeRoleName(saved.role),
                    stageX: saved.stageX,
                    stageY: saved.stageY,
                    delayOffsetMs: saved.delayOffsetMs,
                    gain: saved.gain,
                    muted: saved.muted,
                    online: n.online,
                    isLocalMac: n.isLocalMac,
                    canBeAudioSource: n.canBeAudioSource,
                    estimatedLatencyMs: n.estimatedLatencyMs,
                    appliedAdditionalDelayMs: n.appliedAdditionalDelayMs
                )
            }
        lock.unlock()
        return result
    }

    public func buildSweepOrder() -> [BTSurroundSpeakerState] {
        speakersSnapshot()
            .filter { $0.online }
            .sorted { a, b in
                let ra = Self.sweepRank(a.role)
                let rb = Self.sweepRank(b.role)
                if ra != rb { return ra < rb }
                return a.displayName.localizedCaseInsensitiveCompare(b.displayName) == .orderedAscending
            }
    }

    private func recalculateDelaysLocked() {
        guard config.enabled else {
            targetGroupLatencyMs = 0.0
            for key in liveNodes.keys {
                liveNodes[key]?.appliedAdditionalDelayMs = 0.0
            }
            return
        }

        let remoteSource = config.audioSourceNodeId.lowercased() != Self.localSourceId
        var slowest = 0.0
        var eligible = 0

        for n in liveNodes.values where n.online {
            // Local Mac is only delay-capable when playing from a remote audio source peer.
            let delayCapable = !n.isLocalMac || remoteSource
            if !delayCapable { continue }
            let saved = config.speakers[n.nodeId.lowercased()] ?? BTSurroundSavedConfig()
            let eff = max(0.0, n.estimatedLatencyMs + saved.delayOffsetMs)
            if eff <= Self.maxGroupTargetMs {
                if eff > slowest { slowest = eff }
                eligible += 1
            }
        }

        guard eligible > 0 else {
            targetGroupLatencyMs = 0.0
            return
        }

        let target = max(Self.minGroupTargetMs, min(Self.maxGroupTargetMs, slowest))
        targetGroupLatencyMs = (target * 10).rounded() / 10

        for (key, n) in liveNodes {
            let delayCapable = n.online && (!n.isLocalMac || remoteSource)
            guard delayCapable else {
                liveNodes[key]?.appliedAdditionalDelayMs = 0.0
                continue
            }
            let saved = config.speakers[key] ?? BTSurroundSavedConfig()
            let eff = max(0.0, n.estimatedLatencyMs + saved.delayOffsetMs)
            let extra = max(0.0, targetGroupLatencyMs - eff)
            liveNodes[key]?.appliedAdditionalDelayMs = (extra * 10).rounded() / 10
        }
    }

    private static func sweepRank(_ role: String) -> Int {
        switch normalizeRoleName(role) {
        case "fl": return 0
        case "center": return 1
        case "fr": return 2
        case "sr": return 3
        case "sl": return 4
        case "sub": return 5
        case "stereo": return 6
        case "mono": return 7
        default: return 8
        }
    }

    private static func defaultStagePosition(index: Int) -> (x: Double, y: Double) {
        switch index % 6 {
        case 0: return (-0.65, -0.65)
        case 1: return (0.65, -0.65)
        case 2: return (0.0, -0.80)
        case 3: return (-0.75, 0.60)
        case 4: return (0.75, 0.60)
        default: return (0.0, 0.75)
        }
    }

    private func saveLocked() {
        guard let configURL else { return }
        if let data = try? JSONEncoder().encode(config) {
            try? data.write(to: configURL, options: .atomic)
        }
    }
}
