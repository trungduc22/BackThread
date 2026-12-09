import Foundation

public enum BTMeshRole: String, Sendable, Codable, CaseIterable {
    case master = "Master"
    case peer = "Peer"
}

public struct BTScreenMetrics: Sendable, Codable, Equatable {
    public var width: Int
    public var height: Int
    public var scale: Double
    public var originX: Int
    public var originY: Int

    public init(width: Int = 1920, height: Int = 1080, scale: Double = 1.0, originX: Int = 0, originY: Int = 0) {
        self.width = max(1, width)
        self.height = max(1, height)
        self.scale = scale > 0 ? scale : 1.0
        self.originX = originX
        self.originY = originY
    }

    public func toDictionary() -> [String: Any] {
        [
            "width": width,
            "height": height,
            "scale": scale,
            "originX": originX,
            "originY": originY
        ]
    }

    public static func fromDictionary(_ dict: [String: Any]?) -> BTScreenMetrics {
        guard let dict else { return BTScreenMetrics() }
        let w = (dict["width"] as? NSNumber)?.intValue ?? 1920
        let h = (dict["height"] as? NSNumber)?.intValue ?? 1080
        let s = (dict["scale"] as? NSNumber)?.doubleValue ?? 1.0
        let ox = (dict["originX"] as? NSNumber)?.intValue ?? 0
        let oy = (dict["originY"] as? NSNumber)?.intValue ?? 0
        return BTScreenMetrics(width: w, height: h, scale: s, originX: ox, originY: oy)
    }
}

public struct BTMeshNodeLayout: Sendable, Codable, Equatable, Identifiable {
    public var id: String { nodeId }
    public var nodeId: String
    public var name: String
    public var deviceKind: String
    public var role: String
    public var width: Int
    public var height: Int
    public var scale: Double
    public var layoutX: Int
    public var layoutY: Int
    public var online: Bool
    public var isLocal: Bool
    public var supportsKvm: Bool
    public var supportsFileDrag: Bool
    public var bulkPort: Int
    public var hostAddress: String?
    public var fingerprint: String?

    public init(
        nodeId: String,
        name: String,
        deviceKind: String,
        role: String,
        width: Int,
        height: Int,
        scale: Double = 1.0,
        layoutX: Int = 0,
        layoutY: Int = 0,
        online: Bool = true,
        isLocal: Bool = false,
        supportsKvm: Bool = true,
        supportsFileDrag: Bool = true,
        bulkPort: Int = 0,
        hostAddress: String? = nil,
        fingerprint: String? = nil
    ) {
        self.nodeId = nodeId
        self.name = name
        self.deviceKind = deviceKind
        self.role = role
        self.width = max(1, width)
        self.height = max(1, height)
        self.scale = scale > 0 ? scale : 1.0
        self.layoutX = layoutX
        self.layoutY = layoutY
        self.online = online
        self.isLocal = isLocal
        self.supportsKvm = supportsKvm
        self.supportsFileDrag = supportsFileDrag
        self.bulkPort = bulkPort
        self.hostAddress = hostAddress
        self.fingerprint = fingerprint
    }
}

public struct BTEdgeCrossingDecision: Sendable, Equatable {
    public let sourceNodeId: String
    public let targetNodeId: String
    public let exitEdge: BTScreenEdge
    public let entryEdge: BTScreenEdge
    public let normalizedCoordinate: Int
    public let targetX: Int
    public let targetY: Int
}

public final class BTMeshLayoutEngine: @unchecked Sendable {
    public static let defaultSnapGapPx = 40
    private let lock = NSLock()
    private var nodes: [String: BTMeshNodeLayout] = [:]

    public init() {}

    public func snapshot() -> [BTMeshNodeLayout] {
        lock.lock()
        defer { lock.unlock() }
        return nodes.values.sorted { a, b in
            if a.isLocal != b.isLocal { return a.isLocal }
            if a.layoutX != b.layoutX { return a.layoutX < b.layoutX }
            if a.layoutY != b.layoutY { return a.layoutY < b.layoutY }
            return a.nodeId.localizedCaseInsensitiveCompare(b.nodeId) == .orderedAscending
        }
    }

    public func node(for id: String) -> BTMeshNodeLayout? {
        lock.lock()
        defer { lock.unlock() }
        return nodes[id.lowercased()]
    }

    public func upsert(_ node: BTMeshNodeLayout, preserveSavedPosition: Bool = true) {
        lock.lock()
        defer { lock.unlock() }
        let key = node.nodeId.lowercased()
        if preserveSavedPosition, let existing = nodes[key] {
            var updated = node
            updated.layoutX = existing.layoutX
            updated.layoutY = existing.layoutY
            nodes[key] = updated
            return
        }
        if !node.isLocal && node.layoutX == 0 && node.layoutY == 0 && !nodes.isEmpty {
            let rightMost = nodes.values.map { $0.layoutX + max($0.width, 640) }.max() ?? 0
            var placed = node
            placed.layoutX = rightMost
            placed.layoutY = 0
            nodes[key] = placed
        } else {
            nodes[key] = node
        }
    }

    public func markOffline(_ nodeId: String) {
        lock.lock()
        defer { lock.unlock() }
        let key = nodeId.lowercased()
        if var existing = nodes[key] {
            existing.online = false
            nodes[key] = existing
        }
    }

    public func applyPositions(_ updates: [(nodeId: String, layoutX: Int, layoutY: Int)]) {
        lock.lock()
        defer { lock.unlock() }
        for u in updates {
            let key = u.nodeId.lowercased()
            if var existing = nodes[key] {
                existing.layoutX = min(16384, max(-16384, u.layoutX))
                existing.layoutY = min(16384, max(-16384, u.layoutY))
                nodes[key] = existing
            }
        }
    }

    public func activeNeighborEdges(for nodeId: String, requireFileDrag: Bool = false) -> [BTScreenEdge] {
        lock.lock()
        defer { lock.unlock() }
        guard let src = nodes[nodeId.lowercased()] else { return [] }
        return BTScreenEdge.allCases.filter { !findNeighborsLocked(src: src, edge: $0, requireFileDrag: requireFileDrag).isEmpty }
    }

    public func resolveEdgeCrossing(
        sourceNodeId: String,
        edge: BTScreenEdge,
        localX: Int,
        localY: Int,
        cornerDeadZonePx: Int = 24,
        requireFileDrag: Bool = false
    ) -> BTEdgeCrossingDecision? {
        lock.lock()
        defer { lock.unlock() }
        guard let src = nodes[sourceNodeId.lowercased()] else { return nil }
        let srcW = max(src.width, 1)
        let srcH = max(src.height, 1)
        let deadZone = min(max(0, cornerDeadZonePx), min(srcW, srcH) / 4)

        if edge == .left || edge == .right {
            if localY < deadZone || localY > srcH - deadZone { return nil }
        } else {
            if localX < deadZone || localX > srcW - deadZone { return nil }
        }

        let candidates = findNeighborsLocked(src: src, edge: edge, requireFileDrag: requireFileDrag)
        guard !candidates.isEmpty else { return nil }

        let virtualCoord: Double = (edge == .left || edge == .right)
            ? Double(src.layoutY + min(srcH, max(0, localY)))
            : Double(src.layoutX + min(srcW, max(0, localX)))

        var chosen: BTMeshNodeLayout?
        var bestDist = Double.greatestFiniteMagnitude
        for cand in candidates {
            let minC = Double((edge == .left || edge == .right) ? cand.layoutY : cand.layoutX)
            let span = Double((edge == .left || edge == .right) ? max(cand.height, 1) : max(cand.width, 1))
            let maxC = minC + span
            let dist = virtualCoord < minC ? (minC - virtualCoord) : (virtualCoord > maxC ? (virtualCoord - maxC) : 0)
            if dist < bestDist {
                bestDist = dist
                chosen = cand
            }
        }
        guard let dst = chosen, bestDist <= 200 else { return nil }

        let dstW = max(dst.width, 1)
        let dstH = max(dst.height, 1)
        let norm: Double
        if edge == .left || edge == .right {
            let overlapTop = Double(max(src.layoutY, dst.layoutY))
            let overlapBottom = Double(min(src.layoutY + srcH, dst.layoutY + dstH))
            if overlapBottom > overlapTop + 4 {
                let clamped = min(overlapBottom, max(overlapTop, virtualCoord))
                norm = min(1.0, max(0.0, (clamped - Double(dst.layoutY)) / Double(dstH)))
            } else {
                norm = min(1.0, max(0.0, Double(localY) / Double(srcH)))
            }
        } else {
            let overlapLeft = Double(max(src.layoutX, dst.layoutX))
            let overlapRight = Double(min(src.layoutX + srcW, dst.layoutX + dstW))
            if overlapRight > overlapLeft + 4 {
                let clamped = min(overlapRight, max(overlapLeft, virtualCoord))
                norm = min(1.0, max(0.0, (clamped - Double(dst.layoutX)) / Double(dstW)))
            } else {
                norm = min(1.0, max(0.0, Double(localX) / Double(srcW)))
            }
        }

        let normInt = Int((norm * 65535.0).rounded())
        let entryEdge = edge.opposite
        let pt = Self.mapEntryPoint(entryEdge: entryEdge, normalizedCoord: normInt, width: dstW, height: dstH)
        return BTEdgeCrossingDecision(
            sourceNodeId: src.nodeId,
            targetNodeId: dst.nodeId,
            exitEdge: edge,
            entryEdge: entryEdge,
            normalizedCoordinate: normInt,
            targetX: pt.x,
            targetY: pt.y
        )
    }

    public static func mapEntryPoint(entryEdge: BTScreenEdge, normalizedCoord: Int, width: Int, height: Int) -> (x: Int, y: Int) {
        let w = max(width, 2)
        let h = max(height, 2)
        let frac = min(1.0, max(0.0, Double(normalizedCoord) / 65535.0))
        let inset = 4
        switch entryEdge {
        case .left:
            return (inset, min(h - 1 - inset, max(inset, Int((frac * Double(h - 1)).rounded()))))
        case .right:
            return (w - 1 - inset, min(h - 1 - inset, max(inset, Int((frac * Double(h - 1)).rounded()))))
        case .top:
            return (min(w - 1 - inset, max(inset, Int((frac * Double(w - 1)).rounded()))), inset)
        case .bottom:
            return (min(w - 1 - inset, max(inset, Int((frac * Double(w - 1)).rounded()))), h - 1 - inset)
        }
    }

    private func findNeighborsLocked(src: BTMeshNodeLayout, edge: BTScreenEdge, requireFileDrag: Bool) -> [BTMeshNodeLayout] {
        let srcLeft = src.layoutX
        let srcRight = src.layoutX + max(src.width, 1)
        let srcTop = src.layoutY
        let srcBottom = src.layoutY + max(src.height, 1)
        let gap = Self.defaultSnapGapPx

        return nodes.values.filter { cand in
            guard cand.nodeId.caseInsensitiveCompare(src.nodeId) != .orderedSame,
                  cand.online,
                  cand.supportsKvm else { return false }
            if requireFileDrag && !cand.supportsFileDrag { return false }

            let cLeft = cand.layoutX
            let cRight = cand.layoutX + max(cand.width, 1)
            let cTop = cand.layoutY
            let cBottom = cand.layoutY + max(cand.height, 1)

            switch edge {
            case .right:
                return abs(cLeft - srcRight) <= gap && min(srcBottom, cBottom) > max(srcTop, cTop)
            case .left:
                return abs(srcLeft - cRight) <= gap && min(srcBottom, cBottom) > max(srcTop, cTop)
            case .bottom:
                return abs(cTop - srcBottom) <= gap && min(srcRight, cRight) > max(srcLeft, cLeft)
            case .top:
                return abs(srcTop - cBottom) <= gap && min(srcRight, cRight) > max(srcLeft, cLeft)
            }
        }
    }
}

public final class BTEdgeDwellTracker: @unchecked Sendable {
    private var activeEdge: BTScreenEdge?
    private var contactStartedMs: Int64 = 0

    public init() {}

    public func reset() {
        activeEdge = nil
        contactStartedMs = 0
    }

    public func update(edge: BTScreenEdge?, nowMs: Int64, dwellMs: Int) -> Bool {
        guard let edge else {
            reset()
            return false
        }
        if activeEdge != edge {
            activeEdge = edge
            contactStartedMs = nowMs
            return dwellMs <= 0
        }
        return (nowMs - contactStartedMs) >= Int64(max(0, dwellMs))
    }
}

// MARK: - Bidirectional macOS CGKeyCode <-> USB HID Usage 0x07 + Fail-Safe & Watchdog

public enum BTHidKeyMap {
    public static let hidScrollLock: UInt16 = 0x47
    public static let hidHome: UInt16       = 0x4A
    public static let hidLeftCtrl: UInt16   = 0xE0
    public static let hidLeftShift: UInt16  = 0xE1
    public static let hidLeftAlt: UInt16    = 0xE2
    public static let hidLeftGui: UInt16    = 0xE3
    public static let hidRightCtrl: UInt16  = 0xE4
    public static let hidRightShift: UInt16 = 0xE5
    public static let hidRightAlt: UInt16   = 0xE6
    public static let hidRightGui: UInt16   = 0xE7

    private static let macToHidTable: [UInt16: UInt16] = [
        // Letters A-Z (ANSI macOS virtual key codes)
        0x00: 0x04, 0x0B: 0x05, 0x08: 0x06, 0x02: 0x07, 0x0E: 0x08, 0x03: 0x09,
        0x05: 0x0A, 0x04: 0x0B, 0x22: 0x0C, 0x26: 0x0D, 0x28: 0x0E, 0x25: 0x0F,
        0x2E: 0x10, 0x2D: 0x11, 0x1F: 0x12, 0x23: 0x13, 0x0C: 0x14, 0x0F: 0x15,
        0x01: 0x16, 0x11: 0x17, 0x20: 0x18, 0x09: 0x19, 0x0D: 0x1A, 0x07: 0x1B,
        0x10: 0x1C, 0x06: 0x1D,
        // Digits 1-9, 0
        0x12: 0x1E, 0x13: 0x1F, 0x14: 0x20, 0x15: 0x21, 0x17: 0x22,
        0x16: 0x23, 0x1A: 0x24, 0x1C: 0x25, 0x19: 0x26, 0x1D: 0x27,
        // Control & whitespace
        0x24: 0x28, // Return
        0x35: 0x29, // Escape
        0x33: 0x2A, // Backspace (Delete)
        0x30: 0x2B, // Tab
        0x31: 0x2C, // Space
        // Punctuation
        0x1B: 0x2D, // -
        0x18: 0x2E, // =
        0x21: 0x2F, // [
        0x1E: 0x30, // ]
        0x2A: 0x31, // \
        0x29: 0x33, // ;
        0x27: 0x34, // '
        0x32: 0x35, // `
        0x2B: 0x36, // ,
        0x2F: 0x37, // .
        0x2C: 0x38, // /
        0x39: 0x39, // CapsLock
        // F1-F12
        0x7A: 0x3A, 0x78: 0x3B, 0x63: 0x3C, 0x76: 0x3D, 0x60: 0x3E, 0x61: 0x3F,
        0x62: 0x40, 0x64: 0x41, 0x65: 0x42, 0x6D: 0x43, 0x67: 0x44, 0x6F: 0x45,
        // System & navigation
        0x6B: 0x47, // F14 / ScrollLock on macOS
        0x72: 0x49, // Help / Insert
        0x73: 0x4A, // Home
        0x74: 0x4B, // PageUp
        0x75: 0x4C, // Forward Delete
        0x77: 0x4D, // End
        0x79: 0x4E, // PageDown
        0x7C: 0x4F, // RightArrow
        0x7B: 0x50, // LeftArrow
        0x7D: 0x51, // DownArrow
        0x7E: 0x52, // UpArrow
        // Keypad
        0x4B: 0x54, 0x43: 0x55, 0x4E: 0x56, 0x45: 0x57, 0x4C: 0x58,
        0x53: 0x59, 0x54: 0x5A, 0x55: 0x5B, 0x56: 0x5C, 0x57: 0x5D,
        0x58: 0x5E, 0x59: 0x5F, 0x5B: 0x60, 0x5C: 0x61, 0x52: 0x62, 0x41: 0x63,
        // Modifiers
        0x3B: hidLeftCtrl,
        0x38: hidLeftShift,
        0x3A: hidLeftAlt,
        0x37: hidLeftGui,
        0x3E: hidRightCtrl,
        0x3C: hidRightShift,
        0x3D: hidRightAlt,
        0x36: hidRightGui
    ]

    private static let hidToMacTable: [UInt16: UInt16] = {
        var rev = [UInt16: UInt16]()
        for (macCode, hid) in macToHidTable {
            rev[hid] = macCode
        }
        return rev
    }()

    public static func macKeyCodeToHid(_ keyCode: UInt16) -> UInt16 {
        macToHidTable[keyCode] ?? 0
    }

    public static func hidToMacKeyCode(_ hidUsage: UInt16) -> UInt16? {
        hidToMacTable[hidUsage]
    }

    public static func applySwapCtrlCmd(hidUsage: UInt16, modifiers: BTInputModifiers, swap: Bool) -> (UInt16, BTInputModifiers) {
        guard swap else { return (hidUsage, modifiers) }
        let mappedHid: UInt16
        switch hidUsage {
        case hidLeftCtrl: mappedHid = hidLeftGui
        case hidLeftGui: mappedHid = hidLeftCtrl
        case hidRightCtrl: mappedHid = hidRightGui
        case hidRightGui: mappedHid = hidRightCtrl
        default: mappedHid = hidUsage
        }

        var mappedMods = modifiers.subtracting([.leftCtrl, .leftMeta, .rightCtrl, .rightMeta])
        if modifiers.contains(.leftCtrl) { mappedMods.insert(.leftMeta) }
        if modifiers.contains(.leftMeta) { mappedMods.insert(.leftCtrl) }
        if modifiers.contains(.rightCtrl) { mappedMods.insert(.rightMeta) }
        if modifiers.contains(.rightMeta) { mappedMods.insert(.rightCtrl) }
        return (mappedHid, mappedMods)
    }
}

public final class BTFailsafeHotkeyDetector: @unchecked Sendable {
    public static let doubleTapWindowMs: Int64 = 400
    private var lastScrollLockDownMs: Int64 = -10_000

    public init() {}

    public func checkKeyDown(hidUsage: UInt16, modifiers: BTInputModifiers, nowMs: Int64) -> Bool {
        let hasCtrl = modifiers.contains(.leftCtrl) || modifiers.contains(.rightCtrl)
        let hasAlt = modifiers.contains(.leftAlt) || modifiers.contains(.rightAlt)
        if hidUsage == BTHidKeyMap.hidHome && hasCtrl && hasAlt {
            return true
        }
        if hidUsage == BTHidKeyMap.hidScrollLock {
            let triggered = (nowMs - lastScrollLockDownMs) <= Self.doubleTapWindowMs
            lastScrollLockDownMs = triggered ? -10_000 : nowMs
            return triggered
        }
        return false
    }

    public func reset() {
        lastScrollLockDownMs = -10_000
    }
}

public final class BTKvmInputWatchdog: @unchecked Sendable {
    public static let defaultTimeoutMs: Int64 = 500
    private let lock = NSLock()
    private var heldKeys = Set<UInt16>()
    private var heldButtons = Set<UInt16>()
    private var lastActivityMs: Int64 = 0
    private var activeSession = false

    public init() {}

    public var isActive: Bool {
        lock.lock()
        defer { lock.unlock() }
        return activeSession
    }

    public var heldKeyCount: Int {
        lock.lock()
        defer { lock.unlock() }
        return heldKeys.count
    }

    public var heldButtonCount: Int {
        lock.lock()
        defer { lock.unlock() }
        return heldButtons.count
    }

    public func recordActivity(nowMs: Int64) {
        lock.lock()
        lastActivityMs = nowMs
        activeSession = true
        lock.unlock()
    }

    public func recordKey(hidUsage: UInt16, pressed: Bool, nowMs: Int64) {
        lock.lock()
        lastActivityMs = nowMs
        activeSession = true
        if pressed { heldKeys.insert(hidUsage) } else { heldKeys.remove(hidUsage) }
        lock.unlock()
    }

    public func recordMouseButton(buttonId: UInt16, pressed: Bool, nowMs: Int64) {
        lock.lock()
        lastActivityMs = nowMs
        activeSession = true
        if pressed { heldButtons.insert(buttonId) } else { heldButtons.remove(buttonId) }
        lock.unlock()
    }

    public func checkTimeout(nowMs: Int64, timeoutMs: Int64 = defaultTimeoutMs) -> (timedOut: Bool, keys: [UInt16], buttons: [UInt16]) {
        lock.lock()
        defer { lock.unlock() }
        guard activeSession, (nowMs - lastActivityMs) >= timeoutMs else {
            return (false, [], [])
        }
        let keys = Array(heldKeys)
        let buttons = Array(heldButtons)
        heldKeys.removeAll()
        heldButtons.removeAll()
        activeSession = false
        return (true, keys, buttons)
    }

    public func releaseAll() -> (keys: [UInt16], buttons: [UInt16]) {
        lock.lock()
        defer { lock.unlock() }
        let keys = Array(heldKeys)
        let buttons = Array(heldButtons)
        heldKeys.removeAll()
        heldButtons.removeAll()
        activeSession = false
        return (keys, buttons)
    }
}
