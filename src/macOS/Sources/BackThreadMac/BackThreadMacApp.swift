import AppKit
import BackThreadMacCore
import CoreImage
import CoreImage.CIFilterBuiltins
import Observation
import SwiftUI

enum BackThreadMacTab: String, CaseIterable, Identifiable {
    case overview = "Tổng quan & QR"
    case mesh = "Mesh & KVM"
    case media = "Âm thanh & Video"
    case bridge = "Now Playing & Thông báo"

    var id: String { rawValue }
    var icon: String {
        switch self {
        case .overview: return "qrcode"
        case .mesh: return "display.2"
        case .media: return "speaker.wave.2.fill"
        case .bridge: return "bell.badge"
        }
    }
}

struct MacTransferItem: Identifiable, Sendable {
    let id: String
    let direction: String
    let mode: String
    let itemName: String
    let totalBytes: Int64
    var state: String
    var sha256: String?
}

private final class BTBulkKeyRing: @unchecked Sendable {
    private let lock = NSLock()
    private var keys: [String: Data] = [:]

    func setKey(_ key: Data, for deviceId: String) {
        guard key.count == 32, !deviceId.isEmpty else { return }
        lock.lock()
        keys[deviceId.lowercased()] = key
        lock.unlock()
    }

    func key(for deviceId: String?) -> Data? {
        guard let deviceId, !deviceId.isEmpty else { return nil }
        lock.lock()
        let k = keys[deviceId.lowercased()]
        lock.unlock()
        return k
    }
}

private final class BTSpeculativeStageCache: @unchecked Sendable {
    private final class Entry {
        let group = DispatchGroup()
        var url: URL?
        var cancelled = false
    }

    private let lock = NSLock()
    private var entries: [String: [Int: Entry]] = [:]

    func begin(transferId: String, itemIndex: Int) {
        let e = Entry()
        e.group.enter()
        lock.lock()
        entries[transferId, default: [:]][itemIndex] = e
        lock.unlock()
    }

    func complete(transferId: String, itemIndex: Int, url: URL?) {
        lock.lock()
        let e = entries[transferId]?[itemIndex]
        if let e {
            e.url = e.cancelled ? nil : url
        }
        lock.unlock()
        e?.group.leave()
    }

    func waitForCachedURL(transferId: String, itemIndex: Int, timeoutSeconds: TimeInterval = 30) -> URL? {
        lock.lock()
        let e = entries[transferId]?[itemIndex]
        lock.unlock()
        guard let e else { return nil }
        _ = e.group.wait(timeout: .now() + timeoutSeconds)
        lock.lock()
        let result = e.cancelled ? nil : e.url
        lock.unlock()
        return result
    }

    func cancel(transferId: String) {
        lock.lock()
        if let map = entries[transferId] {
            for e in map.values { e.cancelled = true }
        }
        lock.unlock()
    }

    func remove(transferId: String) {
        lock.lock()
        entries.removeValue(forKey: transferId)
        lock.unlock()
    }
}

private final class BTIncomingPushRegistry: @unchecked Sendable {
    struct RegisteredOffer {
        let transferId: String
        let stagingDir: URL
        let safeNames: [String]
        let autoSave: Bool
        var completedIndices: Set<Int> = []
    }

    private let lock = NSLock()
    private var offers: [String: RegisteredOffer] = [:]

    func register(transferId: String, stagingDir: URL, safeNames: [String], autoSave: Bool) {
        lock.lock()
        offers[transferId] = RegisteredOffer(transferId: transferId, stagingDir: stagingDir, safeNames: safeNames, autoSave: autoSave)
        lock.unlock()
    }

    func prepareDestination(transferId: String, itemIndex: Int) -> URL? {
        lock.lock()
        defer { lock.unlock() }
        guard let o = offers[transferId], itemIndex >= 0, itemIndex < o.safeNames.count else { return nil }
        return o.stagingDir.appendingPathComponent(o.safeNames[itemIndex])
    }

    func markItemCompleted(transferId: String, itemIndex: Int) -> (allDone: Bool, autoSave: Bool, stagingDir: URL, safeNames: [String])? {
        lock.lock()
        defer { lock.unlock() }
        guard var o = offers[transferId] else { return nil }
        o.completedIndices.insert(itemIndex)
        offers[transferId] = o
        let done = o.completedIndices.count >= o.safeNames.count
        if done && o.autoSave {
            offers.removeValue(forKey: transferId)
        }
        return (done, o.autoSave, o.stagingDir, o.safeNames)
    }

    func hasTransfer(_ transferId: String) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return offers[transferId] != nil
    }

    func remove(transferId: String) {
        lock.lock()
        offers.removeValue(forKey: transferId)
        lock.unlock()
    }
}

@Observable
@MainActor
final class MacHostStore: BTHostServerDelegate, BTMeshPeerClientDelegate {
    var isServerRunning = false
    var isPeerConnected = false
    var connectedDeviceName = "Chưa kết nối"
    var checkCode = "---- ----"
    var pairingURI = ""
    var reachableHosts: [String] = []

    // Stage 1: Flexible Mesh Hub + Spatial KVM + Cross-OS File Drag
    var meshRole: BTMeshRole = .master
    var bulkPort: UInt16 = 23454
    var maxPeerSessions = 8
    var isKvmEnabled = true
    var isFileDragEnabled = true
    var edgeDwellMs = 120
    var swapCtrlCmdForWindows = true
    var activeKvmTargetNodeId: String?
    var peerPairingUriInput = ""
    var isPairingMaster = false
    var peerClientState = "Chờ chọn Master"
    var savedMasters: [BTMeshMasterProfile] = []
    var discoveredMasters: [BTBonjourMaster] = []
    var meshNodes: [BTMeshNodeLayout] = []
    var activeTransfers: [MacTransferItem] = []

    var isAudioLoopbackActive = false
    var volume: Float = 1.0
    var isMuted = false
    var audioOutputMode = "Both"
    var focusPolicy = "Auto"

    // Stage 3: Synchronized Multi-Device Surround Sound
    var surroundEnabled = false
    var surroundPreset = "5.1"
    var surroundSourceNodeId = BTSurroundCoordinator.localSourceId
    var surroundSpeakers: [BTSurroundSpeakerState] = []
    var surroundSweepActive = false
    var activeSweepNodeId: String?
    var surroundTargetGroupLatencyMs: Double = 0.0

    var offloadUrlText = ""
    var qualityCap = "auto"
    var customYtDlpPath = ""
    var activeOffloadTitle: String?
    var activeOffloadOriginalUrl: URL?
    var isResolvingOffload = false

    var isNowPlayingEnabled = true
    var nowPlayingSummary = "Không có trình phát nào đang chạy"
    var isNotificationBridgeEnabled = true
    var isAccessibilityBridgeEnabled = false
    var accessibilityGranted = false

    var statusBanner: String?
    var statusIsError = false
    var logs: [String] = []

    // Stage 4 + 5: Shared Clipboard & Companion Surface
    var clipboardSyncEnabled = true
    var clipboardHistory: [BTClipboardHistoryEntry] = []
    var companionAssignments: [BTCompanionAssignment] = []
    var companionWindows: [BTPortalWindowInfo] = []
    var companionApiPort: UInt16 = BTLocalSurfaceApiServer.defaultPort

    private var server: BTTlsHostServer?
    private var bulkServer: BTBulkTlsServer?
    private var peerClient: BTMeshPeerClient?
    private let bonjourBrowser = BTBonjourBrowser()
    private let meshLayout = BTMeshLayoutEngine()
    private var kvmBackend: BTMacKvmBackend?
    private let fileDragBackend = BTMacFileDragBackend()
    private var kvmHeartbeatTimer: Timer?

    private var meshPeerDirectory: [String: (info: BTMeshPeerInfo, sessionKey: Data)] = [:]
    private let bulkKeyRing = BTBulkKeyRing()
    private let speculativeStageCache = BTSpeculativeStageCache()
    private let incomingPushRegistry = BTIncomingPushRegistry()
    private var pendingIncomingDrag: (transferId: String, launch: () -> Void)?
    private var lastLocalEdgeDragUptime: TimeInterval = 0

    private let pairingManager = BTPairingManager()
    private var identity: BTHostIdentity?
    private var audioTap: Any?
    private var peerSourceTap: Any?
    nonisolated private let macAudioReceiver = BTAudioReceiverMac()
    private let surroundCoordinator = BTSurroundCoordinator(
        configURL: BTLanIdentityStore.defaultSupportDirectory().appendingPathComponent("surround-audio.json")
    )
    private var relayPcmBuffer = Data()
    private var surroundSweepTask: Task<Void, Never>?
    private let offloadService = BTVideoOffloadService()
    private let nowPlaying = BTNowPlayingBridge()
    private let notifications = BTNotificationBridge()
    private let meshNotificationDeduper = BTNotificationDeduper()
    private var clipboardSync: BTClipboardSyncMac?
    private let companionCoordinator = BTCompanionSurfaceCoordinator()
    private var nowPlayingTimer: Timer?
    private var lastNowPlayingSnapshot: BTNowPlayingSnapshot?
    private var offloadGeneration: UInt64 = 1

    func boot() {
        accessibilityGranted = BTNotificationBridge.isAccessibilityGranted
        loadSavedMasters()
        pruneStaleStagingDirs(maxAgeSeconds: 1800)
        do {
            let id = try BTLanIdentityStore.loadOrCreateIdentity()
            identity = id
            checkCode = id.checkCode
            reachableHosts = BTLanIdentityStore.reachableLanIPv4Addresses()

            let bulk = BTBulkTlsServer(identity: id, controlPort: 23453)
            let keyRing = bulkKeyRing
            let pushReg = incomingPushRegistry
            let stageCache = speculativeStageCache
            bulk.sessionKeyResolver = { deviceId in keyRing.key(for: deviceId) }
            bulk.onIncomingPush = { [weak self] transferId, itemIndex, isDir, readPacket in
                if transferId.lowercased().hasPrefix("clip-"), !pushReg.hasTransfer(transferId) {
                    let clipTmp = FileManager.default.temporaryDirectory.appendingPathComponent("\(transferId).png")
                    _ = try BTBulkStreamProtocol.receiveFile(to: clipTmp, readPacket: readPacket)
                    if let png = try? Data(contentsOf: clipTmp) {
                        try? FileManager.default.removeItem(at: clipTmp)
                        Task { @MainActor [weak self] in
                            self?.clipboardSync?.applyReceivedImageBytes(png, originDeviceId: "remote", originName: "Peer", transferId: transferId)
                        }
                    }
                    return
                }
                guard let destURL = pushReg.prepareDestination(transferId: transferId, itemIndex: itemIndex) else {
                    throw BTBulkError.remoteError("Unknown incoming push transfer \(transferId)")
                }
                let sha = isDir
                    ? try BTBulkStreamProtocol.receiveDirectory(to: destURL, readPacket: readPacket)
                    : try BTBulkStreamProtocol.receiveFile(to: destURL, readPacket: readPacket)
                stageCache.complete(transferId: transferId, itemIndex: itemIndex, url: destURL)
                if let status = pushReg.markItemCompleted(transferId: transferId, itemIndex: itemIndex),
                   status.allDone, status.autoSave {
                    let savedNames = Self.saveStagedItemsToDownloads(stagingDir: status.stagingDir, safeNames: status.safeNames)
                    DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 30) {
                        try? FileManager.default.removeItem(at: status.stagingDir)
                    }
                    Task { @MainActor [weak self] in
                        self?.updateTransferState(transferId, state: "completed", sha256: sha)
                        let joined = savedNames.joined(separator: ", ")
                        self?.setBanner("Đã nhận từ iPhone vào Downloads/BackThreadDrop: \(joined)", isError: false)
                        self?.appendLog("iPhone push saved: \(joined) (sha256: \(sha.prefix(12))…)")
                    }
                } else {
                    Task { @MainActor [weak self] in
                        self?.updateTransferState(transferId, state: "ready", sha256: sha)
                    }
                }
            }
            bulk.onLog = { [weak self] line in
                Task { @MainActor in self?.appendLog(line) }
            }
            try bulk.start()
            bulkServer = bulk
            bulkPort = bulk.boundPort

            let srv = BTTlsHostServer(identity: id, pairingManager: pairingManager, port: 23453, maxPeerSessions: maxPeerSessions)
            srv.bulkPort = bulk.port
            srv.localScreenMetricsProvider = { BTMacKvmBackend.currentScreenMetrics() }
            srv.delegate = self
            try srv.start()
            server = srv
            isServerRunning = true

            let client = BTMeshPeerClient(deviceId: id.pcId, deviceName: id.pcName, fingerprintHex: id.fingerprintHex)
            client.localBulkPort = bulk.port
            client.localScreenMetricsProvider = { BTMacKvmBackend.currentScreenMetrics() }
            client.delegate = self
            peerClient = client

            let metrics = BTMacKvmBackend.currentScreenMetrics()
            meshLayout.upsert(BTMeshNodeLayout(
                nodeId: id.pcId,
                name: id.pcName,
                deviceKind: "macos",
                role: meshRole.rawValue,
                width: metrics.width,
                height: metrics.height,
                scale: metrics.scale,
                layoutX: 0,
                layoutY: 0,
                online: true,
                isLocal: true,
                supportsKvm: isKvmEnabled,
                supportsFileDrag: isFileDragEnabled,
                bulkPort: Int(bulk.port),
                fingerprint: id.fingerprintHex
            ), preserveSavedPosition: false)
            refreshMeshNodesUI()

            surroundCoordinator.registerOrUpdateSpeaker(
                nodeId: BTSurroundCoordinator.localSpeakerId,
                displayName: id.pcName,
                deviceKind: "macos",
                route: "Mac",
                isLocalMac: true,
                canBeAudioSource: true,
                estimatedLatencyMs: 24.0,
                online: true
            )
            srv.multiSpeakerBroadcastEnabled = surroundCoordinator.isEnabled
            refreshSurroundStateUI()

            setupKvmAndFileDrag(localNodeId: id.pcId)

            bonjourBrowser.onUpdate = { [weak self] found in
                Task { @MainActor in self?.discoveredMasters = found }
            }
            bonjourBrowser.start()

            refreshPairingQR()
            startNowPlayingPolling()
            startNotificationBridge()
            setupClipboardAndCompanion(identity: id, bulk: bulk, server: srv, peerClient: client)
        } catch {
            setBanner(error.localizedDescription, isError: true)
            appendLog("Boot error: \(error.localizedDescription)")
        }
    }

    func shutdown() {
        releaseKvmControl()
        kvmBackend?.stop()
        fileDragBackend.stopEdgeCatchers()
        bonjourBrowser.stop()
        peerClient?.disconnect()
        bulkServer?.stop()
        nowPlayingTimer?.invalidate()
        nowPlayingTimer = nil
        stopAudioLoopback()
        clipboardSync?.stop()
        companionCoordinator.stop()
        notifications.stop()
        server?.stop()
        isServerRunning = false
    }

    // MARK: - Stage 1 Mesh / KVM / FileDrag Actions

    func switchMeshRole(_ newRole: BTMeshRole) {
        meshRole = newRole
        if newRole == .master {
            peerClient?.disconnect()
            peerClientState = "Đang chạy Master Hub (tối đa \(maxPeerSessions) máy)"
            setBanner("Đã chuyển sang Master Hub (chấp nhận Windows/macOS/iOS, tối đa 8 máy).", isError: false)
        } else {
            if let first = savedMasters.first {
                connectToSavedMaster(first)
            } else {
                peerClientState = "Chưa ghép đôi Master — dán Pairing URI từ Windows/Mac Master"
            }
        }
        if let id = identity {
            let m = BTMacKvmBackend.currentScreenMetrics()
            meshLayout.upsert(BTMeshNodeLayout(
                nodeId: id.pcId, name: id.pcName, deviceKind: "macos", role: newRole.rawValue,
                width: m.width, height: m.height, scale: m.scale, layoutX: 0, layoutY: 0,
                online: true, isLocal: true, supportsKvm: isKvmEnabled, supportsFileDrag: isFileDragEnabled,
                bulkPort: Int(bulkPort), fingerprint: id.fingerprintHex
            ), preserveSavedPosition: true)
            refreshMeshNodesUI()
        }
    }

    func pairWithMasterURI() {
        let uri = peerPairingUriInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !uri.isEmpty, let id = identity else { return }
        isPairingMaster = true
        BTMeshPeerClient.claimPairing(uriString: uri, deviceId: id.pcId, deviceName: id.pcName) { [weak self] result in
            Task { @MainActor in
                guard let self else { return }
                self.isPairingMaster = false
                switch result {
                case .failure(let err):
                    self.setBanner("Ghép đôi Master thất bại: \(err.localizedDescription)", isError: true)
                    self.appendLog("Pair Master error: \(err.localizedDescription)")
                case .success(let profile):
                    if let keyData = BTAuth.dataFromHex(profile.sessionKeyHex) {
                        self.bulkKeyRing.setKey(keyData, for: profile.pcId)
                    }
                    self.savedMasters.removeAll { $0.pcId.caseInsensitiveCompare(profile.pcId) == .orderedSame }
                    self.savedMasters.insert(profile, at: 0)
                    self.persistSavedMasters()
                    self.peerPairingUriInput = ""
                    self.meshRole = .peer
                    self.connectToSavedMaster(profile)
                    self.setBanner("Đã ghép đôi Master '\(profile.pcName)' (\(profile.checkCode)) qua pinned TLS.", isError: false)
                }
            }
        }
    }

    func connectToSavedMaster(_ profile: BTMeshMasterProfile) {
        meshRole = .peer
        peerClientState = "Đang kết nối \(profile.pcName)..."
        peerClient?.connect(to: profile)
    }

    func updateNodePosition(nodeId: String, layoutX: Int, layoutY: Int) {
        meshLayout.applyPositions([(nodeId: nodeId, layoutX: layoutX, layoutY: layoutY)])
        refreshMeshNodesUI()
    }

    func autoArrangeSideBySide() {
        let current = meshLayout.snapshot()
        var x = 0
        var updates: [(nodeId: String, layoutX: Int, layoutY: Int)] = []
        for n in current {
            updates.append((n.nodeId, x, 0))
            x += max(n.width, 640)
        }
        meshLayout.applyPositions(updates)
        refreshMeshNodesUI()
    }

    func saveAndSyncLayout() {
        let current = meshLayout.snapshot()
        let payloadNodes: [[String: Any]] = current.map {
            ["nodeId": $0.nodeId, "layoutX": $0.layoutX, "layoutY": $0.layoutY]
        }
        if meshRole == .peer {
            peerClient?.sendControl(type: "mesh.layout.sync", body: ["nodes": payloadNodes])
        } else {
            for (_, entry) in meshPeerDirectory {
                let edges = meshLayout.activeNeighborEdges(for: entry.info.peerId).map { Int($0.rawValue) }
                server?.sendControl(to: entry.info.peerId, type: "mesh.layout.sync", body: [
                    "nodes": payloadNodes,
                    "activeEdges": edges
                ])
            }
        }
        syncEdgeDragCatchers()
        setBanner("Đã đồng bộ bố cục màn hình 2D tới toàn mạng Mesh.", isError: false)
    }

    func applyKvmSettings() {
        kvmBackend?.updateSettings(dwellMs: edgeDwellMs, deadZonePx: 24)
        if !isKvmEnabled {
            releaseKvmControl()
        }
        syncEdgeDragCatchers()
    }

    func releaseKvmControl() {
        let prev = activeKvmTargetNodeId
        activeKvmTargetNodeId = nil
        kvmHeartbeatTimer?.invalidate()
        kvmHeartbeatTimer = nil
        kvmBackend?.exitRemoteCapture(warpPoint: nil)
        kvmBackend?.forceReleaseAllInjected()
        if let prev, let relData = try? BTInputWireCodec.encode(BTInputPayload(kind: .releaseAll)) {
            sendInputFrame(to: prev, payload: relData)
        }
    }

    func requestAccessibility() {
        BTNotificationBridge.requestAccessibilityPrompt()
        accessibilityGranted = BTNotificationBridge.isAccessibilityGranted
        if accessibilityGranted, let kvm = kvmBackend, !kvm.isEventTapRunning {
            kvm.stop()
            kvm.start()
            appendLog("Restarted macOS CGEventTap after Accessibility permission granted.")
        }
    }

    private func setupKvmAndFileDrag(localNodeId: String) {
        let kvm = BTMacKvmBackend(layout: meshLayout, localNodeId: localNodeId)
        kvm.updateSettings(dwellMs: edgeDwellMs, deadZonePx: 24)
        kvm.onLog = { [weak self] line in
            Task { @MainActor in self?.appendLog(line) }
        }
        kvm.onEdgeCrossed = { [weak self] decision in
            Task { @MainActor in self?.handleLocalEdgeCrossed(decision) }
        }
        kvm.onCapturedInput = { [weak self] payload in
            Task { @MainActor in self?.handleLocalCapturedInput(payload) }
        }
        kvm.onFailsafeReleased = { [weak self] in
            Task { @MainActor in
                self?.appendLog("KVM fail-safe hotkey triggered (Ctrl+Option+Home / double ScrollLock)")
                self?.releaseKvmControl()
            }
        }
        kvm.onReturnEdgeHit = { [weak self] edge, norm in
            Task { @MainActor in self?.handleReturnEdgeHit(edge: edge, norm: norm) }
        }
        kvm.start()
        kvmBackend = kvm

        fileDragBackend.onLog = { [weak self] line in
            self?.appendLog(line)
        }
        fileDragBackend.onEdgeFilesDragged = { [weak self] edge, urls, pt in
            self?.handleLocalEdgeFilesDragged(edge: edge, urls: urls, point: pt)
        }
    }

    private func syncEdgeDragCatchers() {
        guard isFileDragEnabled, let localId = identity?.pcId else {
            fileDragBackend.stopEdgeCatchers()
            return
        }
        let edges = meshLayout.activeNeighborEdges(for: localId, requireFileDrag: true)
        if edges.isEmpty {
            fileDragBackend.stopEdgeCatchers()
        } else {
            fileDragBackend.updateEdgeCatchers(edges: edges)
        }
    }

    private func handleLocalEdgeCrossed(_ decision: BTEdgeCrossingDecision) {
        guard isKvmEnabled, let entry = meshPeerDirectory[decision.targetNodeId.lowercased()], entry.info.supportsKvm else { return }
        activeKvmTargetNodeId = decision.targetNodeId
        let swap = swapCtrlCmdForWindows && entry.info.deviceKind == "windows"
        let cancelLocalDrag = (ProcessInfo.processInfo.systemUptime - lastLocalEdgeDragUptime) < 3.0
        let leftHeld = kvmBackend?.enterRemoteCapture(swapCtrlCmd: swap, cancelLocalDrag: cancelLocalDrag) ?? false

        let nowUs = UInt64(ProcessInfo.processInfo.systemUptime * 1_000_000)
        let enterPayload = BTInputPayload(
            kind: .edgeEnter,
            flags: decision.entryEdge.rawValue,
            dx: (decision.entryEdge == .top || decision.entryEdge == .bottom) ? Int32(decision.normalizedCoordinate) : 0,
            dy: (decision.entryEdge == .left || decision.entryEdge == .right) ? Int32(decision.normalizedCoordinate) : 0,
            eventTimeUs: nowUs
        )
        if let encoded = try? BTInputWireCodec.encode(enterPayload) {
            sendInputFrame(to: decision.targetNodeId, payload: encoded)
        }
        if leftHeld, let lmb = try? BTInputWireCodec.encode(BTInputPayload(
            kind: .mouseButton,
            flags: BTInputFlags.pressed.rawValue,
            hidUsage: BTMouseButtonId.left,
            eventTimeUs: nowUs
        )) {
            sendInputFrame(to: decision.targetNodeId, payload: lmb)
        }

        kvmHeartbeatTimer?.invalidate()
        let targetId = decision.targetNodeId
        kvmHeartbeatTimer = Timer.scheduledTimer(withTimeInterval: 0.15, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self, self.activeKvmTargetNodeId == targetId else { return }
                if let hb = try? BTInputWireCodec.encode(BTInputPayload(kind: .heartbeat, eventTimeUs: UInt64(ProcessInfo.processInfo.systemUptime * 1_000_000))) {
                    self.sendInputFrame(to: targetId, payload: hb)
                }
            }
        }
        appendLog("KVM crossed \(decision.exitEdge) -> '\(entry.info.deviceName)' (\(entry.info.deviceKind))")
    }

    private func handleLocalCapturedInput(_ payload: BTInputPayload) {
        guard let targetId = activeKvmTargetNodeId,
              let encoded = try? BTInputWireCodec.encode(payload) else { return }
        sendInputFrame(to: targetId, payload: encoded)
    }

    private func handleReturnEdgeHit(edge: BTScreenEdge, norm: Int) {
        let exitPayload = BTInputPayload(
            kind: .edgeExit,
            flags: edge.rawValue,
            dx: (edge == .top || edge == .bottom) ? Int32(norm) : 0,
            dy: (edge == .left || edge == .right) ? Int32(norm) : 0,
            eventTimeUs: UInt64(ProcessInfo.processInfo.systemUptime * 1_000_000)
        )
        guard let data = try? BTInputWireCodec.encode(exitPayload) else { return }
        for (_, entry) in meshPeerDirectory where entry.info.supportsKvm {
            sendInputFrame(to: entry.info.peerId, payload: data)
        }
    }

    private func handleLocalEdgeFilesDragged(edge: BTScreenEdge, urls: [URL], point: CGPoint) {
        guard isFileDragEnabled, let id = identity, let bulk = bulkServer, !urls.isEmpty else { return }
        let metrics = BTMacKvmBackend.currentScreenMetrics()
        lastLocalEdgeDragUptime = ProcessInfo.processInfo.systemUptime
        let localY = max(0, metrics.height - Int(point.y))
        guard let decision = meshLayout.resolveEdgeCrossing(
            sourceNodeId: id.pcId, edge: edge, localX: Int(point.x), localY: localY,
            cornerDeadZonePx: 0, requireFileDrag: true
        ) else { return }

        let transferId = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        let hostIp = BTLanIdentityStore.reachableLanIPv4Addresses().first ?? "127.0.0.1"
        do {
            let offer = try bulk.registerOffer(
                transferId: transferId, sourceNodeId: id.pcId, targetNodeId: decision.targetNodeId,
                bulkHost: hostIp, urls: urls
            )
            let label = offer.items.count == 1 ? offer.items[0].name : "\(offer.items[0].name) (+\(offer.items.count - 1))"
            activeTransfers.insert(MacTransferItem(
                id: transferId, direction: "outgoing", mode: offer.mode,
                itemName: label, totalBytes: offer.totalBytes,
                state: offer.mode == "speculative" ? "prestreaming" : "promised"
            ), at: 0)
            sendMeshControl(to: decision.targetNodeId, type: "filedrag.offer", body: offer.toDictionary())
            appendLog("File drag offer (\(offer.mode), \(offer.items.count) item(s)) -> \(decision.targetNodeId)")
        } catch {
            appendLog("File drag offer error: \(error.localizedDescription)")
        }
    }

    private func handleIncomingFileDragOffer(peerId: String, body: [String: Any]) {
        guard isFileDragEnabled,
              let offer = BTBulkDragOfferManifest.fromDictionary(body),
              let entry = meshPeerDirectory[peerId.lowercased()],
              let localId = identity,
              let safeTransferId = try? BTBulkPathGuard.sanitizeItemName(offer.transferId) else { return }

        let pushMode = (body["pushMode"] as? Bool) ?? (offer.mode.caseInsensitiveCompare("push") == .orderedSame)
        let autoSave = (body["autoSave"] as? Bool) ?? false

        var candidateHosts: [String] = []
        let remoteNorm = BTTlsHostServer.normalizeRemoteAddress(entry.info.remoteAddress)
        if !remoteNorm.isEmpty && remoteNorm.lowercased() != "unknown" {
            candidateHosts.append(remoteNorm)
        }
        let offerHost = BTTlsHostServer.normalizeRemoteAddress(offer.bulkHost)
        if !offer.bulkHost.isEmpty && !candidateHosts.contains(offerHost) {
            candidateHosts.append(offerHost)
        }
        if candidateHosts.isEmpty { candidateHosts = ["127.0.0.1"] }

        let port = UInt16(offer.bulkPort > 0 ? offer.bulkPort : entry.info.bulkPort)
        let fp = offer.fingerprint.isEmpty ? (entry.info.fingerprint ?? "") : offer.fingerprint
        let key = entry.sessionKey
        if !pushMode {
            guard port > 0, !fp.isEmpty else { return }
        }

        let safeNames = offer.items.map { (try? BTBulkPathGuard.sanitizeItemName($0.name)) ?? "item-\($0.index)" }
        let label = safeNames.count == 1 ? safeNames[0] : "\(safeNames[0]) (+\(safeNames.count - 1))"
        activeTransfers.insert(MacTransferItem(
            id: offer.transferId, direction: "incoming", mode: pushMode ? "push" : offer.mode,
            itemName: label, totalBytes: offer.totalBytes,
            state: (pushMode || offer.mode == "speculative") ? "prestreaming" : "promised"
        ), at: 0)

        let stageRoot = BTLanIdentityStore.defaultSupportDirectory()
            .appendingPathComponent("filedrag-staging", isDirectory: true)
            .appendingPathComponent(safeTransferId, isDirectory: true)
        try? FileManager.default.createDirectory(at: stageRoot, withIntermediateDirectories: true)

        if pushMode {
            for item in offer.items {
                speculativeStageCache.begin(transferId: offer.transferId, itemIndex: item.index)
            }
            incomingPushRegistry.register(
                transferId: offer.transferId,
                stagingDir: stageRoot,
                safeNames: safeNames,
                autoSave: autoSave
            )
            if autoSave {
                return
            }
        }

        let pullHosts = candidateHosts
        let stageCache = speculativeStageCache
        let pullFromAnyHost: @Sendable (Int, Bool, URL) throws -> String = { itemIndex, isDir, destURL in
            var lastErr: Error?
            for h in pullHosts {
                do {
                    return try BTBulkTlsClient.pullItemSync(
                        host: h, bulkPort: port, expectedFingerprintHex: fp,
                        sessionKey: key, deviceId: localId.pcId, deviceName: localId.pcName,
                        transferId: offer.transferId, itemIndex: itemIndex,
                        isDirectory: isDir, destinationURL: destURL
                    )
                } catch {
                    lastErr = error
                }
            }
            throw lastErr ?? BTBulkError.remoteError("No reachable Bulk TLS host")
        }

        // Smart Hybrid: <= 25 MiB regular files speculatively pre-stream immediately into staging cache!
        if !pushMode && offer.mode == "speculative" {
            for (pos, item) in offer.items.enumerated() {
                let stageURL = stageRoot.appendingPathComponent(safeNames[pos])
                stageCache.begin(transferId: offer.transferId, itemIndex: item.index)
                DispatchQueue.global(qos: .utility).async { [weak self] in
                    do {
                        let sha = try pullFromAnyHost(item.index, item.isDirectory, stageURL)
                        stageCache.complete(transferId: offer.transferId, itemIndex: item.index, url: stageURL)
                        Task { @MainActor [weak self] in
                            self?.updateTransferState(offer.transferId, state: "ready", sha256: sha)
                        }
                    } catch {
                        stageCache.complete(transferId: offer.transferId, itemIndex: item.index, url: nil)
                        Task { @MainActor [weak self] in
                            self?.updateTransferState(offer.transferId, state: "failed", sha256: nil)
                        }
                    }
                }
            }
        }

        let resolveStaged: (@Sendable (Int) -> URL?)?
        if pushMode || offer.mode == "speculative" {
            let tid = offer.transferId
            resolveStaged = { idx in
                stageCache.waitForCachedURL(transferId: tid, itemIndex: idx, timeoutSeconds: 0.15)
            }
        } else {
            resolveStaged = nil
        }

        let launchNativeDrag: () -> Void = { [weak self] in
            guard let self else { return }
            let pushReg = self.incomingPushRegistry
            self.fileDragBackend.startNativeFilePromiseDrag(
                offer: offer,
                resolveStagedURL: resolveStaged,
                materializeItem: { [weak self] idx, destURL in
                    guard idx >= 0, idx < offer.items.count else {
                        throw BTBulkError.malformedStream("invalid item index")
                    }
                    let item = offer.items[idx]
                    // Wait for in-flight speculative pre-stream without touching @MainActor (zero deadlock, zero duplicate pull!)
                    if let cached = stageCache.waitForCachedURL(transferId: offer.transferId, itemIndex: item.index),
                       FileManager.default.fileExists(atPath: cached.path) {
                        if FileManager.default.fileExists(atPath: destURL.path) {
                            try FileManager.default.removeItem(at: destURL)
                        }
                        try FileManager.default.copyItem(at: cached, to: destURL)
                        return
                    }

                    let sha = try pullFromAnyHost(item.index, item.isDirectory, destURL)
                    Task { @MainActor [weak self] in
                        self?.updateTransferState(offer.transferId, state: "completed", sha256: sha)
                    }
                },
                onCompleted: { [weak self] ok in
                    stageCache.remove(transferId: offer.transferId)
                    pushReg.remove(transferId: offer.transferId)
                    DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 300) {
                        try? FileManager.default.removeItem(at: stageRoot)
                    }
                    Task { @MainActor [weak self] in
                        self?.updateTransferState(offer.transferId, state: ok ? "completed" : "cancelled", sha256: nil)
                    }
                }
            )
        }

        // Launch native NSFilePromiseProvider drag immediately if cursor is already controlled remotely,
        // otherwise launch the instant EdgeEnter positions the cursor on the shared screen edge.
        if kvmBackend?.isBeingControlledRemotely == true {
            launchNativeDrag()
        } else {
            pendingIncomingDrag = (offer.transferId, launchNativeDrag)
        }
    }

    private func pruneStaleStagingDirs(maxAgeSeconds: TimeInterval) {
        let stagingBase = BTLanIdentityStore.defaultSupportDirectory()
            .appendingPathComponent("filedrag-staging", isDirectory: true)
        DispatchQueue.global(qos: .utility).async {
            let fm = FileManager.default
            guard let dirs = try? fm.contentsOfDirectory(at: stagingBase, includingPropertiesForKeys: [.creationDateKey], options: [.skipsHiddenFiles]) else {
                return
            }
            let cutoff = Date().addingTimeInterval(-maxAgeSeconds)
            for url in dirs {
                let attrs = try? url.resourceValues(forKeys: [.creationDateKey])
                if let created = attrs?.creationDate, created < cutoff {
                    try? fm.removeItem(at: url)
                }
            }
        }
    }

    private func updateTransferState(_ id: String, state: String, sha256: String?) {
        if let idx = activeTransfers.firstIndex(where: { $0.id == id }) {
            activeTransfers[idx].state = state
            if let sha256 { activeTransfers[idx].sha256 = sha256 }
        }
    }

    private func sendInputFrame(to peerId: String, payload: Data) {
        if meshRole == .peer {
            peerClient?.sendInputFrame(payload)
        } else {
            server?.sendInputFrame(to: peerId, payload: payload)
        }
    }

    private func sendMeshControl(to peerId: String, type: String, body: [String: Any], replyTo: String? = nil) {
        if meshRole == .peer {
            peerClient?.sendControl(type: type, body: body, replyTo: replyTo)
        } else {
            server?.sendControl(to: peerId, type: type, body: body, replyTo: replyTo)
        }
    }

    private func refreshMeshNodesUI() {
        meshNodes = meshLayout.snapshot()
    }

    private func savedMastersURL() -> URL {
        BTLanIdentityStore.defaultSupportDirectory().appendingPathComponent("mesh-masters.json")
    }

    private func loadSavedMasters() {
        if let data = try? Data(contentsOf: savedMastersURL()),
           let decoded = try? JSONDecoder().decode([BTMeshMasterProfile].self, from: data) {
            savedMasters = decoded
            for m in decoded {
                if let keyData = BTAuth.dataFromHex(m.sessionKeyHex) {
                    bulkKeyRing.setKey(keyData, for: m.pcId)
                }
            }
        }
    }

    private func persistSavedMasters() {
        if let data = try? JSONEncoder().encode(savedMasters) {
            let url = savedMastersURL()
            try? data.write(to: url, options: .atomic)
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        }
    }

    // MARK: - Existing Audio / Video / Bridge Actions

    func refreshPairingQR() {
        guard let identity else { return }
        reachableHosts = BTLanIdentityStore.reachableLanIPv4Addresses()
        let hosts = reachableHosts.isEmpty ? ["127.0.0.1"] : reachableHosts
        let session = pairingManager.createSession(identity: identity, port: 23453, hosts: hosts)
        pairingURI = session.pairingURI
        checkCode = session.checkCode
    }

    func toggleAudioLoopback() {
        if isAudioLoopbackActive { stopAudioLoopback() } else { startAudioLoopback() }
    }

    func startAudioLoopback() {
        guard #available(macOS 14.2, *) else {
            setBanner("CoreAudio Process Tap yêu cầu macOS 14.2 trở lên.", isError: true)
            return
        }
        guard let server else { return }
        let tap = BTCoreAudioTapCapture()
        do {
            try tap.start { [weak server] pcmPacket in
                server?.sendAudioPacket(pcmPacket)
            }
            audioTap = tap
            isAudioLoopbackActive = true
            server.startRemoteAudio(gain: isMuted ? 0 : volume, muted: isMuted)
            pushAudioControlState()
            setBanner("Đang truyền âm thanh hệ thống 48kHz PCM sang iPhone.", isError: false)
        } catch {
            setBanner(error.localizedDescription, isError: true)
            appendLog("Audio tap error: \(error.localizedDescription)")
        }
    }

    func stopAudioLoopback() {
        if #available(macOS 14.2, *), let tap = audioTap as? BTCoreAudioTapCapture {
            tap.stop()
        }
        audioTap = nil
        isAudioLoopbackActive = false
        server?.stopRemoteAudio()
    }

    func pushVolume() {
        server?.sendControl(type: "audio.volume", body: [
            "value": isMuted ? 0.0 : Double(volume),
            "muted": isMuted,
            "origin": "pc"
        ], channel: .control)
    }

    func pushAudioControlState() {
        server?.sendControl(type: "audio.control.state", body: [
            "mode": audioOutputMode,
            "pcVolumeScalar": Double(volume),
            "muted": isMuted
        ], channel: .control)
        if audioOutputMode == "PcOnly" && isAudioLoopbackActive {
            stopAudioLoopback()
        }
    }

    func pushFocusPolicy(_ policy: String) {
        focusPolicy = policy
        let muteVideo = (policy == "MacAudio")
        let duckVideo = (policy == "Both")
        server?.sendControl(type: "media.focus.set", body: [
            "policy": policy,
            "muteVideoAudio": muteVideo,
            "duckVideo": duckVideo,
            "volume": duckVideo ? 0.35 : 1.0
        ], channel: .media)
    }

    func startVideoOffload() async {
        let raw = offloadUrlText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !raw.isEmpty else { return }
        isResolvingOffload = true
        defer { isResolvingOffload = false }

        do {
            let resolved = try await offloadService.resolveStream(
                urlString: raw,
                qualityCap: qualityCap,
                customYtDlpPath: customYtDlpPath.isEmpty ? nil : customYtDlpPath
            )
            offloadGeneration += 1
            let sid = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
            let body: [String: Any] = [
                "sessionId": sid,
                "generation": offloadGeneration,
                "mode": "DirectInternet",
                "provider": resolved.provider,
                "url": resolved.streamUrl.absoluteString,
                "mimeType": resolved.mimeType,
                "title": resolved.title,
                "artist": resolved.artist,
                "seekSeconds": resolved.startSeconds,
                "qualityCap": qualityCap,
                "keepScreenAwake": true,
                "focusPolicy": focusPolicy
            ]
            server?.sendControl(type: "media.handoff", body: body, channel: .media)
            activeOffloadTitle = resolved.title
            activeOffloadOriginalUrl = resolved.originalUrl
            setBanner("Đã đẩy video '\(resolved.title)' sang iPhone PiP.", isError: false)
            appendLog("Offload -> iPhone: \(resolved.title)")
        } catch {
            setBanner(error.localizedDescription, isError: true)
            appendLog("Offload error: \(error.localizedDescription)")
        }
    }

    func interruptPhoneVideoAndReturnToMac() {
        server?.sendControl(type: "media.return_to_windows", body: [
            "resumeWindows": true,
            "positionSeconds": 0
        ], channel: .media)

        if let orig = activeOffloadOriginalUrl {
            NSWorkspace.shared.open(orig)
        }
        let title = activeOffloadTitle ?? "video"
        activeOffloadTitle = nil
        activeOffloadOriginalUrl = nil
        setBanner("Đã ngắt \(title) trên iPhone và trả về Mac.", isError: false)
        appendLog("Interrupted iPhone video -> returned to Mac")
    }

    func sendTestNotification() {
        let note = BTBridgedNotification(
            bundleId: "app.backthread.mac",
            appName: "BackThread Mac",
            title: "Kiểm tra thông báo",
            body: "Kết nối Wi-Fi TLS từ Mac sang iPhone hoạt động bình thường.",
            priority: 1
        )
        if notifications.submit(note) {
            setBanner("Đã gửi thông báo thử (dedupe 5s).", isError: false)
        } else {
            setBanner("Thông báo trùng trong cửa sổ dedupe 5 giây (đã chặn).", isError: false)
        }
    }

    func toggleAccessibilityObserver(_ enabled: Bool) {
        isAccessibilityBridgeEnabled = enabled
        if enabled && !BTNotificationBridge.isAccessibilityGranted {
            BTNotificationBridge.requestAccessibilityPrompt()
        }
        accessibilityGranted = BTNotificationBridge.isAccessibilityGranted
        notifications.setAccessibilityObserverEnabled(enabled)
    }

    func startNowPlayingPolling() {
        nowPlayingTimer?.invalidate()
        nowPlayingTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in self?.pollNowPlayingTick() }
        }
    }

    private func pollNowPlayingTick() {
        guard isNowPlayingEnabled else { return }
        DispatchQueue.global(qos: .utility).async { [weak self] in
            guard let self else { return }
            let snap = self.nowPlaying.pollActiveSnapshot()
            Task { @MainActor in
                if let snap {
                    self.nowPlayingSummary = "\(snap.source): \(snap.title)" + (snap.artist.isEmpty ? "" : " — \(snap.artist)")
                } else {
                    self.nowPlayingSummary = "Không có trình phát nào đang chạy"
                }
                guard snap != self.lastNowPlayingSnapshot else { return }
                self.lastNowPlayingSnapshot = snap
                guard self.isPeerConnected, let snap else { return }
                let sessionDict: [String: Any] = [
                    "title": snap.title, "artist": snap.artist, "album": snap.album,
                    "source": snap.source, "isPlaying": snap.isPlaying,
                    "positionSeconds": snap.positionSeconds, "durationSeconds": snap.durationSeconds
                ]
                self.server?.sendControl(type: "media.state", body: [
                    "owner": "PC", "mode": "LivePcm",
                    "generation": self.server?.currentPeerIds?.generation ?? 1,
                    "provider": snap.source, "session": sessionDict
                ], channel: .media)
            }
        }
    }

    private func startNotificationBridge() {
        notifications.start(enableAccessibilityObserver: isAccessibilityBridgeEnabled) { [weak self] note in
            Task { @MainActor [weak self] in
                guard let self, self.isNotificationBridgeEnabled else { return }
                let expires = ISO8601DateFormatter().string(from: Date().addingTimeInterval(3600))
                self.server?.broadcastMeshControl(type: "event.publish", body: [
                    "id": UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(),
                    "title": note.title, "body": note.body, "source": note.bundleId,
                    "appName": note.appName, "priority": note.priority, "expiresUtc": expires,
                    "originDeviceId": self.identity?.pcId ?? "mac"
                ], channel: .notifications)
                self.appendLog("Notification -> Mesh [\(note.appName)]: \(note.title)")
            }
        }
    }

    // MARK: - BTHostServerDelegate

    nonisolated func hostDidConnectPeer(deviceId: String, deviceName: String) {
        Task { @MainActor in
            isPeerConnected = true
            connectedDeviceName = deviceName
            pushAudioControlState()
            if isAudioLoopbackActive {
                server?.startRemoteAudio(gain: isMuted ? 0 : volume, muted: isMuted)
            }
        }
    }

    nonisolated func hostDidDisconnectPeer() {
        Task { @MainActor in
            isPeerConnected = false
            connectedDeviceName = "Chưa kết nối"
        }
    }

    nonisolated func hostDidReceivePhoneVolume(_ value: Float, muted: Bool) {
        Task { @MainActor in volume = value; isMuted = muted }
    }

    nonisolated func hostDidReceiveMediaCommand(_ body: [String: Any]) {
        let cmd = (body["command"] as? String) ?? ""
        let src = body["source"] as? String
        let sec = (body["seconds"] as? NSNumber)?.doubleValue ?? 0
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            self?.nowPlaying.executeCommand(cmd, sourceHint: src, seekSeconds: sec)
        }
    }

    nonisolated func hostDidReceiveReturnToMac(_ body: [String: Any]) {
        let pos = (body["positionSeconds"] as? NSNumber)?.doubleValue ?? 0
        Task { @MainActor in
            if let orig = activeOffloadOriginalUrl {
                NSWorkspace.shared.open(BTVideoOffloadService.buildResumeUrl(orig, positionSeconds: pos))
            }
            activeOffloadTitle = nil
            activeOffloadOriginalUrl = nil
            setBanner("iPhone đã trả video về Mac.", isError: false)
        }
    }

    nonisolated func hostDidReceiveFocusPolicy(_ policy: String) {
        Task { @MainActor in focusPolicy = policy }
    }

    nonisolated func hostDidLog(_ line: String) {
        Task { @MainActor in appendLog(line) }
    }

    nonisolated func hostDidConnectMeshPeer(_ peer: BTMeshPeerInfo) {
        Task { @MainActor in
            guard let key = identity?.sessionKey else { return }
            registerMeshPeer(peer, sessionKey: key, role: "Peer", broadcastLayout: true)
        }
    }

    nonisolated func hostDidDisconnectMeshPeer(peerId: String) {
        Task { @MainActor in unregisterMeshPeer(peerId: peerId) }
    }

    nonisolated func hostDidReceiveInputFrame(peerId: String, payload: Data) {
        Task { @MainActor in handleIncomingInputFrame(payload) }
    }

    nonisolated func hostDidReceiveAudioFrame(peerId: String, payload: Data) {
        Task { @MainActor in
            guard surroundCoordinator.isEnabled,
                  surroundCoordinator.audioSourceNodeId.caseInsensitiveCompare(peerId) == .orderedSame else { return }
            relayPcmBuffer.append(payload)
            while relayPcmBuffer.count >= 3840 {
                let chunk = Data(relayPcmBuffer.prefix(3840))
                relayPcmBuffer.removeFirst(3840)
                if macAudioReceiver.isRunning {
                    macAudioReceiver.enqueuePcm(chunk)
                }
                server?.sendAudioPacket(chunk)
            }
        }
    }

    nonisolated func hostDidReceiveMeshMessage(peerId: String, type: String, body: [String: Any], replyId: String?) {
        let sendableBody = (try? JSONSerialization.data(withJSONObject: body)) ?? Data()
        Task { @MainActor in
            let parsed = (try? JSONSerialization.jsonObject(with: sendableBody) as? [String: Any]) ?? [:]
            handleIncomingMeshMessage(peerId: peerId, type: type, body: parsed, replyId: replyId)
        }
    }

    // MARK: - BTMeshPeerClientDelegate

    nonisolated func peerClientDidConnectMaster(_ masterInfo: BTMeshPeerInfo) {
        Task { @MainActor in
            let keyHex = savedMasters.first(where: { $0.pcId.caseInsensitiveCompare(masterInfo.peerId) == .orderedSame })?.sessionKeyHex ?? ""
            let key = BTAuth.dataFromHex(keyHex) ?? Data()
            peerClientState = "Đã kết nối Master: \(masterInfo.deviceName)"
            registerMeshPeer(masterInfo, sessionKey: key, role: "Master")
        }
    }

    nonisolated func peerClientDidDisconnectMaster(masterPcId: String, reason: String) {
        Task { @MainActor in
            peerClientState = "Ngắt kết nối Master (\(reason))"
            stopPeerSourceCapture()
            macAudioReceiver.stop()
            unregisterMeshPeer(peerId: masterPcId)
        }
    }

    nonisolated func peerClientDidReceiveInputFrame(masterPcId: String, payload: Data) {
        Task { @MainActor in handleIncomingInputFrame(payload) }
    }

    nonisolated func peerClientDidReceiveAudioFrame(masterPcId: String, payload: Data) {
        macAudioReceiver.enqueuePcm(payload)
    }

    nonisolated func peerClientDidReceiveMeshMessage(masterPcId: String, type: String, body: [String: Any], replyId: String?) {
        let sendableBody = (try? JSONSerialization.data(withJSONObject: body)) ?? Data()
        Task { @MainActor in
            let parsed = (try? JSONSerialization.jsonObject(with: sendableBody) as? [String: Any]) ?? [:]
            handleIncomingMeshMessage(peerId: masterPcId, type: type, body: parsed, replyId: replyId)
        }
    }

    nonisolated func peerClientDidLog(_ line: String) {
        Task { @MainActor in appendLog(line) }
    }

    private func registerMeshPeer(_ peer: BTMeshPeerInfo, sessionKey: Data, role: String, broadcastLayout: Bool = false) {
        meshPeerDirectory[peer.peerId.lowercased()] = (peer, sessionKey)
        bulkKeyRing.setKey(sessionKey, for: peer.peerId)
        meshLayout.upsert(BTMeshNodeLayout(
            nodeId: peer.peerId,
            name: peer.deviceName,
            deviceKind: peer.deviceKind,
            role: role,
            width: peer.screenMetrics.width,
            height: peer.screenMetrics.height,
            scale: peer.screenMetrics.scale,
            layoutX: 0,
            layoutY: 0,
            online: true,
            isLocal: false,
            supportsKvm: peer.supportsKvm,
            supportsFileDrag: peer.supportsFileDrag,
            bulkPort: peer.bulkPort,
            hostAddress: peer.remoteAddress,
            fingerprint: peer.fingerprint
        ), preserveSavedPosition: true)
        refreshMeshNodesUI()
        syncEdgeDragCatchers()
        if peer.supportsCompanion || peer.supportsPortal {
            companionCoordinator.registerPeer(deviceId: peer.deviceId, deviceName: peer.deviceName)
            companionAssignments = companionCoordinator.assignmentsSnapshot()
            companionWindows = BTMacWindowPortalCapture.listCapturableWindows()
        }
        surroundCoordinator.registerOrUpdateSpeaker(
            nodeId: peer.peerId,
            displayName: peer.deviceName,
            deviceKind: peer.deviceKind,
            route: "Wi-Fi",
            isLocalMac: false,
            canBeAudioSource: peer.deviceKind == "windows" || peer.deviceKind == "macos",
            estimatedLatencyMs: (peer.deviceKind == "windows" || peer.deviceKind == "macos") ? 50.0 : 88.0,
            online: true
        )
        refreshSurroundStateUI()
        if surroundCoordinator.isEnabled,
           let spk = surroundCoordinator.speakersSnapshot().first(where: { $0.nodeId.caseInsensitiveCompare(peer.peerId) == .orderedSame }) {
            server?.sendSurroundConfig(
                to: peer.peerId,
                role: spk.role,
                gain: spk.gain,
                muted: spk.muted,
                additionalDelayMs: Int(spk.appliedAdditionalDelayMs.rounded()),
                syncEnabled: true
            )
        }
        if broadcastLayout {
            let payloadNodes: [[String: Any]] = meshLayout.snapshot().map {
                ["nodeId": $0.nodeId, "layoutX": $0.layoutX, "layoutY": $0.layoutY]
            }
            let edges = meshLayout.activeNeighborEdges(for: peer.peerId).map { Int($0.rawValue) }
            server?.sendControl(to: peer.peerId, type: "mesh.layout.sync", body: [
                "nodes": payloadNodes,
                "activeEdges": edges
            ])
        }
    }

    private func unregisterMeshPeer(peerId: String) {
        meshPeerDirectory.removeValue(forKey: peerId.lowercased())
        meshLayout.markOffline(peerId)
        if activeKvmTargetNodeId?.caseInsensitiveCompare(peerId) == .orderedSame {
            releaseKvmControl()
        }
        kvmBackend?.forceReleaseAllInjected()
        companionCoordinator.removePeer(deviceId: peerId)
        companionAssignments = companionCoordinator.assignmentsSnapshot()
        surroundCoordinator.removeSpeaker(nodeId: peerId)
        refreshSurroundStateUI()
        refreshMeshNodesUI()
        syncEdgeDragCatchers()
    }

    private func handleIncomingInputFrame(_ payload: Data) {
        guard isKvmEnabled, let decoded = try? BTInputWireCodec.decode(payload) else { return }
        if decoded.kind == .edgeExit {
            let exitEdge = BTScreenEdge(rawValue: decoded.flags) ?? .left
            let norm = Int((exitEdge == .left || exitEdge == .right) ? decoded.dy : decoded.dx)
            let metrics = BTMacKvmBackend.currentScreenMetrics()
            let pt = BTMeshLayoutEngine.mapEntryPoint(entryEdge: exitEdge.opposite, normalizedCoord: norm, width: metrics.width, height: metrics.height)
            activeKvmTargetNodeId = nil
            kvmHeartbeatTimer?.invalidate()
            kvmHeartbeatTimer = nil
            kvmBackend?.exitRemoteCapture(warpPoint: pt)
            return
        }
        kvmBackend?.injectInputPayload(decoded)
        if decoded.kind == .edgeEnter, let pending = pendingIncomingDrag {
            pendingIncomingDrag = nil
            pending.launch()
        }
    }

    private func handleIncomingMeshMessage(peerId: String, type: String, body: [String: Any], replyId: String?) {
        switch type {
        case "mesh.layout.sync":
            if let arr = body["nodes"] as? [[String: Any]] {
                let updates = arr.compactMap { item -> (String, Int, Int)? in
                    guard let nid = item["nodeId"] as? String else { return nil }
                    let lx = (item["layoutX"] as? NSNumber)?.intValue ?? 0
                    let ly = (item["layoutY"] as? NSNumber)?.intValue ?? 0
                    return (nid, lx, ly)
                }
                meshLayout.applyPositions(updates)
                refreshMeshNodesUI()
                syncEdgeDragCatchers()
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["synced": true], replyTo: replyId) }

        case "mesh.screen.update":
            let metrics = BTScreenMetrics.fromDictionary(body["screenMetrics"] as? [String: Any] ?? body)
            if var entry = meshPeerDirectory[peerId.lowercased()] {
                entry.info.screenMetrics = metrics
                meshPeerDirectory[peerId.lowercased()] = entry
                if var node = meshLayout.node(for: peerId) {
                    node.width = metrics.width
                    node.height = metrics.height
                    node.scale = metrics.scale
                    meshLayout.upsert(node, preserveSavedPosition: true)
                    refreshMeshNodesUI()
                    syncEdgeDragCatchers()
                }
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["updated": true], replyTo: replyId) }

        case "mesh.capabilities.update":
            let caps = Set((body["capabilities"] as? [String]) ?? [])
            if var entry = meshPeerDirectory[peerId.lowercased()] {
                let metrics = body["screenMetrics"] != nil ? BTScreenMetrics.fromDictionary(body["screenMetrics"] as? [String: Any]) : entry.info.screenMetrics
                let nextInfo = BTMeshPeerInfo(
                    peerId: entry.info.peerId,
                    deviceId: entry.info.deviceId,
                    deviceName: entry.info.deviceName,
                    deviceKind: entry.info.deviceKind,
                    remoteAddress: entry.info.remoteAddress,
                    bulkPort: entry.info.bulkPort,
                    fingerprint: entry.info.fingerprint,
                    supportsKvm: caps.contains("kvm-v1"),
                    supportsFileDrag: caps.contains("file-drag-v1") || entry.info.supportsFileDrag,
                    screenMetrics: metrics
                )
                meshPeerDirectory[peerId.lowercased()] = (nextInfo, entry.sessionKey)
                if var node = meshLayout.node(for: peerId) {
                    node.width = metrics.width
                    node.height = metrics.height
                    node.scale = metrics.scale
                    node.supportsKvm = nextInfo.supportsKvm
                    node.supportsFileDrag = nextInfo.supportsFileDrag
                    meshLayout.upsert(node, preserveSavedPosition: true)
                    refreshMeshNodesUI()
                    syncEdgeDragCatchers()
                }
                appendLog("Mesh capabilities updated for '\(nextInfo.deviceName)': kvm=\(nextInfo.supportsKvm)")
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["updated": true], replyTo: replyId) }

        case "kvm.release":
            kvmBackend?.forceReleaseAllInjected()
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["released": true], replyTo: replyId) }

        case "filedrag.offer":
            handleIncomingFileDragOffer(peerId: peerId, body: body)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["accepted": isFileDragEnabled], replyTo: replyId) }

        case "filedrag.cancel":
            if let tid = body["transferId"] as? String {
                bulkServer?.cancelOffer(tid)
                speculativeStageCache.cancel(transferId: tid)
                incomingPushRegistry.remove(transferId: tid)
                if pendingIncomingDrag?.transferId.caseInsensitiveCompare(tid) == .orderedSame {
                    pendingIncomingDrag = nil
                }
                updateTransferState(tid, state: "cancelled", sha256: nil)
            }

        case "audio.start":
            let prime = (body["primeMs"] as? NSNumber)?.intValue ?? 50
            let ring = (body["ringCapacityMs"] as? NSNumber)?.intValue ?? 400
            let ok = macAudioReceiver.start(primeMs: prime, ringCapacityMs: ring)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["ready": ok], replyTo: replyId) }

        case "audio.stop":
            macAudioReceiver.stop()
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["stopped": true], replyTo: replyId) }

        case "audio.volume":
            let gain = (body["value"] as? NSNumber)?.floatValue ?? 1.0
            let muted = (body["muted"] as? Bool) ?? false
            macAudioReceiver.setGain(gain, muted: muted)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["value": Double(gain), "muted": muted], replyTo: replyId) }

        case "audio.stats":
            let st = macAudioReceiver.statsSnapshot
            if let replyId {
                sendMeshControl(to: peerId, type: "ok", body: [
                    "bufferedBytes": st.bufferedBytes,
                    "droppedBytes": st.droppedBytes,
                    "silenceBytes": st.silenceBytes,
                    "hardwareOutputLatencyMs": st.hardwareLatencyMs,
                    "routeTypes": ["DesktopSpeakers"]
                ], replyTo: replyId)
            }

        case "audio.sync.config":
            let syncEn = (body["enabled"] as? Bool) ?? false
            let delayMs = (body["additionalDelayMs"] as? NSNumber)?.intValue ?? 0
            macAudioReceiver.setAdditionalDelayMs(delayMs, enabled: syncEn)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["enabled": syncEn, "additionalDelayMs": delayMs], replyTo: replyId) }

        case "audio.surround.config":
            let roleName = (body["role"] as? String) ?? "stereo"
            macAudioReceiver.setSpatialRoleName(roleName)
            if let gainNum = body["gain"] as? NSNumber {
                let muted = (body["muted"] as? Bool) ?? false
                macAudioReceiver.setGain(gainNum.floatValue, muted: muted)
            }
            if let delayNum = body["additionalDelayMs"] as? NSNumber {
                let syncEn = (body["syncEnabled"] as? Bool) ?? true
                macAudioReceiver.setAdditionalDelayMs(delayNum.intValue, enabled: syncEn)
            }
            if let replyId {
                sendMeshControl(to: peerId, type: "ok", body: ["role": BTSurroundCoordinator.normalizeRoleName(roleName)], replyTo: replyId)
            }

        case "audio.surround.test":
            let hz = (body["freqHz"] as? NSNumber)?.uint32Value ?? 659
            let dur = (body["durationMs"] as? NSNumber)?.uint32Value ?? 350
            _ = macAudioReceiver.start(primeMs: 50, ringCapacityMs: 400)
            macAudioReceiver.playTing(freqHz: hz, durationMs: dur)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["playing": true], replyTo: replyId) }

        case "audio.source.select":
            let enabled = (body["enabled"] as? Bool) ?? false
            if enabled {
                macAudioReceiver.stop()
                startPeerSourceCapture()
            } else {
                stopPeerSourceCapture()
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["capturing": enabled], replyTo: replyId) }

        case "clipboard.sync":
            let accepted = clipboardSync?.handleWireMessage(body, sourceNodeId: peerId) ?? false
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["accepted": accepted], replyTo: replyId) }

        case "clipboard.history.paste":
            if let itemId = body["itemId"] as? String,
               let match = clipboardSync?.currentHistory().first(where: { $0.id == itemId }),
               let text = match.text {
                _ = clipboardSync?.handleWireMessage([
                    "originDeviceId": "history",
                    "originName": match.originName,
                    "mime": "text/plain",
                    "sha256": match.sha256,
                    "text": text
                ], sourceNodeId: "history")
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["pasted": true], replyTo: replyId) }

        case "companion.surface.event":
            var ev = body
            if ev["deviceId"] == nil { ev["deviceId"] = peerId }
            companionCoordinator.enqueueSurfaceEvent(ev)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["accepted": true], replyTo: replyId) }

        case "companion.portal.touch":
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["accepted": true], replyTo: replyId) }

        case "companion.camera.result":
            if let b64 = body["imageBase64"] as? String, let data = Data(base64Encoded: b64) {
                clipboardSync?.applyReceivedImageBytes(data, originDeviceId: "companion-camera", originName: "Continuity Camera", transferId: "cam-\(Int64(Date().timeIntervalSince1970))")
            }
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["saved": true], replyTo: replyId) }

        case "event.publish":
            let src = (body["source"] as? String) ?? "mesh"
            let title = (body["title"] as? String) ?? ""
            let msgBody = (body["body"] as? String) ?? ""
            let n = BTBridgedNotification(bundleId: src, appName: (body["appName"] as? String) ?? src, title: title, body: msgBody, priority: (body["priority"] as? NSNumber)?.intValue ?? 1)
            let accepted = meshNotificationDeduper.shouldAccept(n)
            if let replyId { sendMeshControl(to: peerId, type: "ok", body: ["accepted": accepted], replyTo: replyId) }

        default:
            break
        }
    }

    // MARK: - Stage 4 & 5 Setup / Actions

    private func setupClipboardAndCompanion(
        identity id: BTHostIdentity,
        bulk: BTBulkTlsServer,
        server srv: BTTlsHostServer,
        peerClient client: BTMeshPeerClient
    ) {
        let clip = BTClipboardSyncMac(localDeviceId: id.pcId, localDeviceName: id.pcName)
        clip.enabled = clipboardSyncEnabled
        let hostIp = BTLanIdentityStore.reachableLanIPv4Addresses().first ?? "127.0.0.1"

        clip.onBroadcastMessage = { [weak srv, weak client] wire in
            srv?.broadcastMeshControl(type: "clipboard.sync", body: wire)
            client?.sendControl(type: "clipboard.sync", body: wire)
        }
        clip.onRegisterBulkImageOffer = { [weak bulk] transferId, fileUrl in
            let manifest = try? bulk?.registerOffer(transferId: transferId, sourceNodeId: id.pcId, targetNodeId: "*", bulkHost: hostIp, urls: [fileUrl])
            guard let manifest else { return nil }
            return (hostIp, manifest.bulkPort, id.fingerprintHex)
        }
        clip.onHistoryUpdated = { [weak self] items in
            Task { @MainActor [weak self] in
                self?.clipboardHistory = items
            }
        }
        clip.onPullRemoteImage = { [weak self] originId, transferId, host, port, fp, done in
            Task { @MainActor [weak self] in
                guard let self, let entry = self.meshPeerDirectory[originId.lowercased()] else {
                    done(nil)
                    return
                }
                let useHost = BTTlsHostServer.normalizeRemoteAddress(host.isEmpty ? entry.info.remoteAddress : host)
                let useFp = (fp?.isEmpty == false ? fp! : (entry.info.fingerprint ?? ""))
                let dst = FileManager.default.temporaryDirectory.appendingPathComponent("clip-pull-\(transferId).png")
                let usePort = UInt16(port > 0 ? port : entry.info.bulkPort)
                let sKey = entry.sessionKey
                let devId = id.pcId
                let devName = id.pcName
                DispatchQueue.global(qos: .utility).async {
                    do {
                        _ = try BTBulkTlsClient.pullItemSync(
                            host: useHost,
                            bulkPort: usePort,
                            expectedFingerprintHex: useFp,
                            sessionKey: sKey,
                            deviceId: devId,
                            deviceName: devName,
                            transferId: transferId,
                            itemIndex: 0,
                            isDirectory: false,
                            destinationURL: dst
                        )
                        let data = try Data(contentsOf: dst)
                        try? FileManager.default.removeItem(at: dst)
                        done(data)
                    } catch {
                        done(nil)
                    }
                }
            }
        }
        clip.start()
        clipboardSync = clip

        companionCoordinator.onSendSurfaceDocument = { [weak srv] devId, doc in
            srv?.sendControlToDeviceId(devId, type: "companion.surface.update", body: doc)
        }
        companionCoordinator.onSendPortalPacket = { [weak srv] devId, packet in
            srv?.sendMediaFrameToDeviceId(devId, payload: packet)
        }
        companionCoordinator.onSendCameraRequest = { [weak srv] devId in
            srv?.sendControlToDeviceId(devId, type: "companion.camera.request", body: ["reason": "continuity"])
        }
        companionCoordinator.onLog = { [weak self] line in
            Task { @MainActor [weak self] in self?.appendLog(line) }
        }
        companionCoordinator.start()
        companionApiPort = companionCoordinator.apiServer.boundPort
        companionWindows = BTMacWindowPortalCapture.listCapturableWindows()
    }

    func toggleClipboardSync(_ enabled: Bool) {
        clipboardSyncEnabled = enabled
        clipboardSync?.enabled = enabled
    }

    func assignCompanionDevice(_ devId: String, mode: String, profileId: String? = nil, windowId: String? = nil) {
        companionCoordinator.assign(deviceId: devId, mode: mode, profileId: profileId, portalWindowId: windowId)
        companionAssignments = companionCoordinator.assignmentsSnapshot()
    }

    func refreshCompanionWindows() {
        companionWindows = BTMacWindowPortalCapture.listCapturableWindows()
        companionAssignments = companionCoordinator.assignmentsSnapshot()
    }

    func requestCompanionCamera(deviceId: String) {
        server?.sendControlToDeviceId(deviceId, type: "companion.camera.request", body: ["reason": "continuity"])
        appendLog("Requested Continuity Camera on \(deviceId)")
    }

    // MARK: - Stage 3 Multi-Device Surround Actions

    func refreshSurroundStateUI() {
        surroundEnabled = surroundCoordinator.isEnabled
        surroundPreset = surroundCoordinator.preset
        surroundSourceNodeId = surroundCoordinator.audioSourceNodeId
        surroundTargetGroupLatencyMs = surroundCoordinator.targetGroupLatencyMs
        surroundSpeakers = surroundCoordinator.speakersSnapshot()
    }

    func setSurroundEnabled(_ enabled: Bool) {
        surroundCoordinator.setEnabled(enabled)
        server?.multiSpeakerBroadcastEnabled = enabled
        let src = surroundCoordinator.audioSourceNodeId
        let remoteSource = enabled && src.caseInsensitiveCompare(BTSurroundCoordinator.localSourceId) != .orderedSame
        server?.excludedAudioSourcePeerId = remoteSource ? src : nil

        if remoteSource {
            if isAudioLoopbackActive { stopAudioLoopback() }
            _ = macAudioReceiver.start(primeMs: 50, ringCapacityMs: 400)
            applyLocalMacSurroundSettings()
            server?.startRemoteAudio(gain: isMuted ? 0 : volume, muted: isMuted)
        } else {
            macAudioReceiver.stop()
            if enabled && isAudioLoopbackActive {
                server?.startRemoteAudio(gain: isMuted ? 0 : volume, muted: isMuted)
            }
        }
        pushAllSurroundConfigsAndSources()
        refreshSurroundStateUI()
    }

    func applySurroundPreset(_ preset: String) {
        if !surroundCoordinator.isEnabled {
            setSurroundEnabled(true)
        }
        surroundCoordinator.applyPreset(preset)
        applyLocalMacSurroundSettings()
        pushAllSurroundConfigsAndSources()
        refreshSurroundStateUI()
    }

    func setSurroundAudioSource(_ nodeId: String) {
        surroundCoordinator.setAudioSource(nodeId)
        setSurroundEnabled(surroundCoordinator.isEnabled)
    }

    func updateSurroundSpeaker(
        nodeId: String,
        role: String? = nil,
        stageX: Double? = nil,
        stageY: Double? = nil,
        delayOffsetMs: Double? = nil,
        gain: Float? = nil,
        muted: Bool? = nil
    ) {
        surroundCoordinator.updateSpeaker(
            nodeId: nodeId,
            role: role,
            stageX: stageX,
            stageY: stageY,
            delayOffsetMs: delayOffsetMs,
            gain: gain,
            muted: muted
        )
        applyLocalMacSurroundSettings()
        pushAllSurroundConfigsAndSources()
        refreshSurroundStateUI()
    }

    func startSurroundSweep(singleNodeId: String? = nil) {
        surroundSweepTask?.cancel()
        let order: [BTSurroundSpeakerState]
        if let singleNodeId {
            order = surroundCoordinator.speakersSnapshot().filter { $0.nodeId.caseInsensitiveCompare(singleNodeId) == .orderedSame && $0.online }
        } else {
            order = surroundCoordinator.buildSweepOrder()
        }
        guard !order.isEmpty else { return }

        surroundSweepActive = true
        surroundSweepTask = Task { @MainActor [weak self] in
            guard let self else { return }
            defer {
                self.activeSweepNodeId = nil
                self.surroundSweepActive = false
            }
            for spk in order {
                if Task.isCancelled { break }
                self.activeSweepNodeId = spk.nodeId
                let hz = BTSurroundCoordinator.defaultTingFreqHz(forRole: spk.role)
                if spk.isLocalMac {
                    let wasRunning = self.macAudioReceiver.isRunning
                    _ = self.macAudioReceiver.start(primeMs: 50, ringCapacityMs: 400)
                    self.macAudioReceiver.playTing(freqHz: hz, durationMs: 350)
                    if !wasRunning {
                        Task { @MainActor [weak self] in
                            try? await Task.sleep(for: .milliseconds(550))
                            guard let self else { return }
                            let remoteSrc = self.surroundCoordinator.isEnabled && self.surroundCoordinator.audioSourceNodeId.caseInsensitiveCompare(BTSurroundCoordinator.localSourceId) != .orderedSame
                            if !remoteSrc { self.macAudioReceiver.stop() }
                        }
                    }
                } else {
                    self.server?.sendSurroundTest(to: spk.nodeId, freqHz: hz, durationMs: 350)
                }
                try? await Task.sleep(for: .milliseconds(700))
            }
        }
    }

    private func applyLocalMacSurroundSettings() {
        guard let spk = surroundCoordinator.speakersSnapshot().first(where: { $0.isLocalMac }) else { return }
        macAudioReceiver.setSpatialRoleName(surroundCoordinator.isEnabled ? spk.role : "stereo")
        macAudioReceiver.setGain(spk.gain, muted: spk.muted)
        macAudioReceiver.setAdditionalDelayMs(Int(spk.appliedAdditionalDelayMs.rounded()), enabled: surroundCoordinator.isEnabled)
    }

    private func pushAllSurroundConfigsAndSources() {
        guard let server else { return }
        let enabled = surroundCoordinator.isEnabled
        let src = surroundCoordinator.audioSourceNodeId
        for spk in surroundCoordinator.speakersSnapshot() where !spk.isLocalMac && spk.online {
            server.sendSurroundConfig(
                to: spk.nodeId,
                role: enabled ? spk.role : "stereo",
                gain: spk.gain,
                muted: spk.muted,
                additionalDelayMs: enabled ? Int(spk.appliedAdditionalDelayMs.rounded()) : 0,
                syncEnabled: enabled
            )
            if spk.canBeAudioSource {
                server.sendAudioSourceSelect(to: spk.nodeId, enabled: enabled && spk.nodeId.caseInsensitiveCompare(src) == .orderedSame)
            }
        }
    }

    private func startPeerSourceCapture() {
        guard #available(macOS 14.2, *) else {
            appendLog("Peer audio capture requires macOS 14.2+")
            return
        }
        guard let client = peerClient else { return }
        stopPeerSourceCapture()
        let tap = BTCoreAudioTapCapture()
        do {
            try tap.start { [weak client] pcmPacket in
                client?.sendAudioFrame(pcmPacket)
            }
            peerSourceTap = tap
            appendLog("Sharing Mac system audio as remote surround source")
        } catch {
            appendLog("Peer audio tap error: \(error.localizedDescription)")
        }
    }

    private func stopPeerSourceCapture() {
        if #available(macOS 14.2, *), let tap = peerSourceTap as? BTCoreAudioTapCapture {
            tap.stop()
        }
        peerSourceTap = nil
    }

    private nonisolated static func saveStagedItemsToDownloads(stagingDir: URL, safeNames: [String]) -> [String] {
        let fm = FileManager.default
        let downloads = fm.urls(for: .downloadsDirectory, in: .userDomainMask).first
            ?? fm.homeDirectoryForCurrentUser.appendingPathComponent("Downloads", isDirectory: true)
        let dropRoot = downloads.appendingPathComponent("BackThreadDrop", isDirectory: true)
        try? fm.createDirectory(at: dropRoot, withIntermediateDirectories: true)

        var saved: [String] = []
        for name in safeNames {
            let src = stagingDir.appendingPathComponent(name)
            guard fm.fileExists(atPath: src.path) else { continue }
            var dst = dropRoot.appendingPathComponent(name)
            if fm.fileExists(atPath: dst.path) {
                let stem = (name as NSString).deletingPathExtension
                let ext = (name as NSString).pathExtension
                var suffix = 1
                repeat {
                    let candidate = ext.isEmpty ? "\(stem) (\(suffix))" : "\(stem) (\(suffix)).\(ext)"
                    dst = dropRoot.appendingPathComponent(candidate)
                    suffix += 1
                } while fm.fileExists(atPath: dst.path) && suffix < 500
            }
            do {
                try fm.copyItem(at: src, to: dst)
                saved.append(dst.lastPathComponent)
            } catch { }
        }
        return saved
    }

    private func appendLog(_ line: String) {
        logs.append(line)
        if logs.count > 120 { logs.removeFirst(logs.count - 120) }
    }

    private func setBanner(_ message: String, isError: Bool) {
        statusBanner = message
        statusIsError = isError
    }
}

@main
struct BackThreadMacApp: App {
    @State private var store = MacHostStore()
    @Environment(\.openWindow) private var openWindow

    var body: some Scene {
        Window("BackThread Mac Host", id: "main") {
            MacHostMainView(store: store)
                .frame(minWidth: 820, minHeight: 580)
                .onAppear {
                    if !store.isServerRunning { store.boot() }
                }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
                    store.shutdown()
                }
        }
        .defaultSize(width: 960, height: 640)

        MenuBarExtra {
            VStack(alignment: .leading, spacing: 6) {
                Text("BackThread Mesh (\(store.meshRole.rawValue))")
                    .font(.headline)
                Text(store.isPeerConnected ? "Đã kết nối: \(store.connectedDeviceName)" : "Đang chờ thiết bị (Wi-Fi TLS)")
                    .font(.caption)
                Text("Check code: \(store.checkCode) · Bulk :\(store.bulkPort)")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                Divider()
                if store.activeKvmTargetNodeId != nil {
                    Button("Nhả điều khiển KVM ngay") {
                        store.releaseKvmControl()
                    }
                }
                Button(store.isAudioLoopbackActive ? "Tắt Audio Loopback" : "Bật Audio Loopback (48kHz)") {
                    store.toggleAudioLoopback()
                }
                if store.activeOffloadTitle != nil {
                    Button("Ngắt video ĐT → Về Mac") {
                        store.interruptPhoneVideoAndReturnToMac()
                    }
                }
                Divider()
                Button("Mở bảng điều khiển") {
                    NSApp.activate(ignoringOtherApps: true)
                    openWindow(id: "main")
                }
                Button("Thoát BackThread") {
                    store.shutdown()
                    NSApp.terminate(nil)
                }
            }
            .padding(8)
        } label: {
            Label("BackThread", systemImage: store.isPeerConnected ? "iphone.radiowaves.left.and.right" : "display.2")
        }
    }
}

struct MacHostMainView: View {
    @Bindable var store: MacHostStore
    @State private var selectedTab: BackThreadMacTab = .overview

    var body: some View {
        NavigationSplitView {
            List(BackThreadMacTab.allCases, selection: $selectedTab) { tab in
                Label(tab.rawValue, systemImage: tab.icon).tag(tab)
            }
            .navigationSplitViewColumnWidth(min: 190, ideal: 215)
        } detail: {
            VStack(spacing: 0) {
                if let banner = store.statusBanner {
                    HStack {
                        Image(systemName: store.statusIsError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                            .foregroundStyle(store.statusIsError ? .orange : .green)
                        Text(banner).font(.callout)
                        Spacer()
                        Button("Đóng") { store.statusBanner = nil }.buttonStyle(.borderless)
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 8)
                    .background(.quaternary.opacity(0.4))
                }

                switch selectedTab {
                case .overview: OverviewQrView(store: store)
                case .mesh: MeshKvmView(store: store)
                case .media: AudioVideoView(store: store)
                case .bridge: BridgeSettingsView(store: store)
                }
            }
        }
    }
}

struct MeshKvmView: View {
    @Bindable var store: MacHostStore
    @State private var dragOffsets: [String: CGSize] = [:]

    private let scale: CGFloat = 0.085
    private let originX: CGFloat = 130
    private let originY: CGFloat = 80

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                GroupBox("Vai trò Mesh Hub linh hoạt (Windows ↔ macOS, tối đa 8 máy)") {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            Picker("Vai trò", selection: Binding(
                                get: { store.meshRole },
                                set: { store.switchMeshRole($0) }
                            )) {
                                Text("Master Hub (Host)").tag(BTMeshRole.master)
                                Text("Peer Client").tag(BTMeshRole.peer)
                            }
                            .pickerStyle(.segmented)
                            .frame(maxWidth: 340)

                            Spacer()
                            Button("Nhả KVM ngay") { store.releaseKvmControl() }
                                .buttonStyle(.bordered)
                        }

                        Text("Bulk TLS riêng: :\(store.bulkPort) · Trạng thái: \(store.meshRole == .master ? "Master Hub (tối đa \(store.maxPeerSessions) máy)" : store.peerClientState)")
                            .font(.caption)
                            .foregroundStyle(.secondary)

                        if store.meshRole == .peer {
                            HStack {
                                TextField("Dán Pairing URI từ Master (backthread://pair#v=1&...)", text: $store.peerPairingUriInput)
                                Button("Ghép đôi & Kết nối") { store.pairWithMasterURI() }
                                    .buttonStyle(.borderedProminent)
                                    .disabled(store.isPairingMaster || store.peerPairingUriInput.isEmpty)
                            }

                            if !store.savedMasters.isEmpty {
                                HStack {
                                    Text("Master đã lưu:").font(.caption).foregroundStyle(.secondary)
                                    ForEach(store.savedMasters) { master in
                                        Button("\(master.pcName) (\(master.checkCode))") {
                                            store.connectToSavedMaster(master)
                                        }
                                        .buttonStyle(.bordered)
                                    }
                                }
                            }

                            if !store.discoveredMasters.isEmpty {
                                Text("Bonjour LAN (_backthread._tcp): " + store.discoveredMasters.map { $0.name }.joined(separator: ", "))
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                        }
                    }
                    .padding(8)
                }

                GroupBox("Sắp xếp màn hình 2D (Kéo thả theo vị trí bàn làm việc)") {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            Text("Kéo màn hình để đặt Trái / Phải / Trên / Dưới. Con trỏ và kéo tệp sẽ xuyên qua cạnh chung.")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                            Spacer()
                            Button("Xếp ngang tự động") { store.autoArrangeSideBySide() }
                            Button("Lưu & Đồng bộ") { store.saveAndSyncLayout() }
                                .buttonStyle(.borderedProminent)
                        }

                        ZStack(alignment: .topLeading) {
                            RoundedRectangle(cornerRadius: 10)
                                .fill(.quaternary.opacity(0.25))
                                .overlay(RoundedRectangle(cornerRadius: 10).stroke(.secondary.opacity(0.3)))

                            ForEach(store.meshNodes) { node in
                                let w = min(220, max(100, CGFloat(node.width) * scale))
                                let h = min(135, max(64, CGFloat(node.height) * scale))
                                let offset = dragOffsets[node.nodeId] ?? .zero
                                let posX = originX + CGFloat(node.layoutX) * scale + offset.width
                                let posY = originY + CGFloat(node.layoutY) * scale + offset.height

                                VStack(alignment: .leading, spacing: 2) {
                                    Text(node.name + (node.isLocal ? " (Mac này)" : ""))
                                        .font(.caption.bold())
                                        .lineLimit(1)
                                    Text("\(node.deviceKind.uppercased()) · \(node.online ? "Online" : "Offline")")
                                        .font(.caption2)
                                        .foregroundStyle(node.online ? .green : .secondary)
                                    Text("(\(node.layoutX), \(node.layoutY)) · \(node.width)×\(node.height)")
                                        .font(.caption2.monospacedDigit())
                                        .foregroundStyle(.secondary)
                                }
                                .padding(8)
                                .frame(width: w, height: h, alignment: .leading)
                                .background(node.isLocal ? Color.accentColor.opacity(0.18) : Color(nsColor: .controlBackgroundColor))
                                .overlay(
                                    RoundedRectangle(cornerRadius: 8)
                                        .stroke(node.online ? Color.accentColor : Color.secondary.opacity(0.4), lineWidth: node.isLocal ? 2 : 1)
                                )
                                .clipShape(RoundedRectangle(cornerRadius: 8))
                                .offset(x: max(8, posX), y: max(8, posY))
                                .gesture(
                                    DragGesture()
                                        .onChanged { value in
                                            dragOffsets[node.nodeId] = value.translation
                                        }
                                        .onEnded { value in
                                            let newX = Int((Double(node.layoutX) + Double(value.translation.width / scale)) / 20.0) * 20
                                            let newY = Int((Double(node.layoutY) + Double(value.translation.height / scale)) / 20.0) * 20
                                            dragOffsets[node.nodeId] = .zero
                                            store.updateNodePosition(nodeId: node.nodeId, layoutX: newX, layoutY: newY)
                                        }
                                )
                            }
                        }
                        .frame(height: 250)
                        .clipped()
                    }
                    .padding(8)
                }

                GroupBox("KVM Chuột/Bàn phím & Kéo thả tệp gốc xuyên OS") {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            Toggle("Bật Spatial KVM (Kênh 8 nhị phân + Tiếng Việt Unicode)", isOn: Binding(
                                get: { store.isKvmEnabled },
                                set: { store.isKvmEnabled = $0; store.applyKvmSettings() }
                            ))
                            Spacer()
                            Button(store.accessibilityGranted ? "Đã có quyền Trợ năng" : "Cấp quyền Trợ năng") {
                                store.requestAccessibility()
                            }
                            .font(.caption)
                        }

                        Toggle("Tự động đảo Ctrl ↔ Cmd khi điều khiển Windows", isOn: $store.swapCtrlCmdForWindows)

                        HStack {
                            Text("Độ trễ giữ cạnh (chống chạm nhầm):")
                            Slider(value: Binding(
                                get: { Double(store.edgeDwellMs) },
                                set: { store.edgeDwellMs = Int($0); store.applyKvmSettings() }
                            ), in: 0...500, step: 10)
                            Text("\(store.edgeDwellMs) ms").monospacedDigit().frame(width: 55, alignment: .trailing)
                        }

                        Text("Phím thoát khẩn cấp: Ctrl+Option+Home hoặc nhấn đúp Scroll Lock (F14). Watchdog 500ms tự nhả phím kẹt khi mất mạng.")
                            .font(.caption)
                            .foregroundStyle(.secondary)

                        Divider()

                        Toggle("Bật kéo thả tệp gốc qua cạnh màn hình 2px (Bulk TLS :\(store.bulkPort))", isOn: Binding(
                            get: { store.isFileDragEnabled },
                            set: { store.isFileDragEnabled = $0; store.applyKvmSettings() }
                        ))
                        Text("Lai thông minh: <= 25 MB truyền ngầm ngay khi chạm cạnh; > 25 MB & thư mục truyền trực tiếp khi thả (không zip tạm). Luôn Copy + SHA-256.")
                            .font(.caption)
                            .foregroundStyle(.secondary)

                        if !store.activeTransfers.isEmpty {
                            ForEach(store.activeTransfers.prefix(5)) { tr in
                                HStack {
                                    Text("\(tr.direction == "outgoing" ? "↑" : "↓") \(tr.itemName) [\(tr.mode)]")
                                        .font(.caption.bold())
                                    Spacer()
                                    Text("\(tr.state) (\(tr.totalBytes) B)")
                                        .font(.caption.monospacedDigit())
                                        .foregroundStyle(.secondary)
                                }
                            }
                        }
                    }
                    .padding(8)
                }
            }
            .padding(20)
        }
    }
}

struct OverviewQrView: View {
    @Bindable var store: MacHostStore

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                GroupBox("Trạng thái kết nối") {
                    HStack {
                        VStack(alignment: .leading, spacing: 4) {
                            Text(store.isPeerConnected ? "Đã kết nối: \(store.connectedDeviceName)" : "Đang phát Bonjour (_backthread._tcp :23453, tối đa 8 máy)")
                                .font(.headline)
                            Text("Check code: \(store.checkCode) · Bulk TLS :\(store.bulkPort) · IP LAN: \(store.reachableHosts.joined(separator: ", "))")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Làm mới QR") { store.refreshPairingQR() }
                    }
                    .padding(6)
                }

                GroupBox("Ghép đôi QR / Pairing URI (tương thích iPhone & Windows Peer)") {
                    HStack(spacing: 20) {
                        if let img = renderQr(store.pairingURI) {
                            Image(nsImage: img)
                                .interpolation(.none)
                                .resizable()
                                .frame(width: 200, height: 200)
                        }
                        VStack(alignment: .leading, spacing: 8) {
                            Text("Quét bằng iPhone hoặc dán Pairing URI vào Windows Peer")
                                .font(.headline)
                            Text("Mã kiểm tra TLS SHA-256: \(store.checkCode)")
                                .font(.callout.monospaced())
                            Text(store.pairingURI)
                                .font(.caption2.monospaced())
                                .foregroundStyle(.secondary)
                                .textSelection(.enabled)
                        }
                    }
                    .padding(8)
                }

                GroupBox("Nhật ký kết nối") {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 2) {
                            ForEach(Array(store.logs.enumerated()), id: \.offset) { _, line in
                                Text(line).font(.system(.caption, design: .monospaced))
                            }
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .frame(height: 150)
                }
            }
            .padding(20)
        }
    }

    private func renderQr(_ text: String) -> NSImage? {
        guard !text.isEmpty, let data = text.data(using: .utf8) else { return nil }
        let filter = CIFilter.qrCodeGenerator()
        filter.message = data
        filter.correctionLevel = "M"
        guard let output = filter.outputImage else { return nil }
        let scaled = output.transformed(by: CGAffineTransform(scaleX: 7, y: 7))
        let ctx = CIContext()
        guard let cg = ctx.createCGImage(scaled, from: scaled.extent) else { return nil }
        return NSImage(cgImage: cg, size: NSSize(width: scaled.extent.width, height: scaled.extent.height))
    }
}

struct AudioVideoView: View {
    @Bindable var store: MacHostStore

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                GroupBox("CoreAudio Process Tap (macOS 14.2+ — Không cần BlackHole)") {
                    VStack(alignment: .leading, spacing: 12) {
                        HStack {
                            Toggle("Truyền âm thanh hệ thống 48kHz Stereo PCM", isOn: Binding(
                                get: { store.isAudioLoopbackActive },
                                set: { enabled in if enabled { store.startAudioLoopback() } else { store.stopAudioLoopback() } }
                            ))
                            Spacer()
                            Toggle("Tắt tiếng", isOn: Binding(
                                get: { store.isMuted },
                                set: { val in store.isMuted = val; store.pushVolume() }
                            ))
                        }

                        HStack {
                            Text("Âm lượng iPhone:")
                            Slider(value: Binding(
                                get: { Double(store.volume) },
                                set: { val in store.volume = Float(val); store.pushVolume() }
                            ), in: 0...1)
                            Text("\(Int(store.volume * 100))%").monospacedDigit()
                        }

                        HStack(spacing: 16) {
                            Picker("Đầu ra", selection: Binding(
                                get: { store.audioOutputMode },
                                set: { mode in store.audioOutputMode = mode; store.pushAudioControlState() }
                            )) {
                                Text("Cả Mac & ĐT").tag("Both")
                                Text("Chỉ ĐT").tag("PhoneOnly")
                                Text("Chỉ Mac").tag("PcOnly")
                            }
                            Picker("Audio Focus", selection: Binding(
                                get: { store.focusPolicy },
                                set: { policy in store.pushFocusPolicy(policy) }
                            )) {
                                Text("Auto").tag("Auto")
                                Text("Ưu tiên Video ĐT").tag("PhoneVideo")
                                Text("Ưu tiên Âm thanh Mac").tag("MacAudio")
                                Text("Trộn cả hai (Duck)").tag("Both")
                            }
                        }
                    }
                    .padding(8)
                }

                GroupBox("Dàn âm thanh vòm 2D (Multi-Device Surround Stage)") {
                    VStack(alignment: .leading, spacing: 12) {
                        HStack {
                            Toggle("Bật dàn âm thanh vòm đồng bộ (tối đa 8 loa)", isOn: Binding(
                                get: { store.surroundEnabled },
                                set: { store.setSurroundEnabled($0) }
                            ))
                            Spacer()
                            Button("Quét tiếng Ting! (FL → Sub)") {
                                store.startSurroundSweep()
                            }
                            .disabled(store.surroundSweepActive)
                        }

                        HStack(spacing: 8) {
                            Button("5.1") { store.applySurroundPreset("5.1") }
                            Button("Quad 4.0") { store.applySurroundPreset("quad") }
                            Button("Stereo L/R") { store.applySurroundPreset("stereo-pair") }
                            Button("All Stereo") { store.applySurroundPreset("all-stereo") }
                            Spacer()
                            Picker("Nguồn phát", selection: Binding(
                                get: { store.surroundSourceNodeId },
                                set: { store.setSurroundAudioSource($0) }
                            )) {
                                Text("Mac này (Mặc định)").tag(BTSurroundCoordinator.localSourceId)
                                ForEach(store.surroundSpeakers.filter { !$0.isLocalMac && $0.canBeAudioSource && $0.online }) { src in
                                    Text(src.displayName).tag(src.nodeId)
                                }
                            }
                            .frame(maxWidth: 220)
                        }

                        GeometryReader { geo in
                            let cx = geo.size.width * 0.5
                            let cy = geo.size.height * 0.5
                            let rx = max(60.0, cx - 56.0)
                            let ry = max(48.0, cy - 26.0)
                            ZStack {
                                Circle()
                                    .stroke(Color.gray.opacity(0.22), lineWidth: 1)
                                    .frame(width: min(rx, ry) * 1.0, height: min(rx, ry) * 1.0)
                                Circle()
                                    .stroke(Color.gray.opacity(0.18), lineWidth: 1)
                                    .frame(width: min(rx, ry) * 1.85, height: min(rx, ry) * 1.85)
                                Text("Bạn")
                                    .font(.caption.bold())
                                    .padding(.horizontal, 10)
                                    .padding(.vertical, 4)
                                    .background(Color.accentColor.opacity(0.2))
                                    .clipShape(Capsule())
                                    .position(x: cx, y: cy)

                                ForEach(store.surroundSpeakers) { spk in
                                    let px = max(48.0, min(geo.size.width - 48.0, cx + spk.stageX * rx))
                                    let py = max(18.0, min(geo.size.height - 18.0, cy + spk.stageY * ry))
                                    let isSweeping = store.activeSweepNodeId?.caseInsensitiveCompare(spk.nodeId) == .orderedSame
                                    Button {
                                        store.startSurroundSweep(singleNodeId: spk.nodeId)
                                    } label: {
                                        Text("\(spk.role.uppercased()) · \(spk.displayName)")
                                            .font(.caption2.bold())
                                            .lineLimit(1)
                                            .padding(.horizontal, 8)
                                            .padding(.vertical, 4)
                                            .background(isSweeping ? Color.orange : Color.accentColor)
                                            .foregroundStyle(.white)
                                            .clipShape(Capsule())
                                    }
                                    .buttonStyle(.plain)
                                    .position(x: px, y: py)
                                }
                            }
                        }
                        .frame(height: 190)
                        .background(Color.secondary.opacity(0.08))
                        .clipShape(RoundedRectangle(cornerRadius: 8))

                        if store.surroundTargetGroupLatencyMs > 0 {
                            Text("Độ trễ đồng bộ nhóm: \(Int(store.surroundTargetGroupLatencyMs.rounded())) ms · Preset: \(store.surroundPreset.uppercased())")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }

                        ForEach(store.surroundSpeakers) { spk in
                            VStack(alignment: .leading, spacing: 6) {
                                HStack {
                                    Text("\(spk.displayName) (\(spk.deviceKind.uppercased())) · Sync +\(Int(spk.appliedAdditionalDelayMs.rounded())) ms")
                                        .font(.callout.bold())
                                    Spacer()
                                    Picker("Vai trò", selection: Binding(
                                        get: { spk.role },
                                        set: { store.updateSurroundSpeaker(nodeId: spk.nodeId, role: $0) }
                                    )) {
                                        Text("Stereo").tag("stereo")
                                        Text("Mono").tag("mono")
                                        Text("Front Left").tag("fl")
                                        Text("Front Right").tag("fr")
                                        Text("Center").tag("center")
                                        Text("Surround L").tag("sl")
                                        Text("Surround R").tag("sr")
                                        Text("Subwoofer").tag("sub")
                                    }
                                    .frame(width: 130)
                                    Button("Ting!") { store.startSurroundSweep(singleNodeId: spk.nodeId) }
                                    Toggle("Tắt", isOn: Binding(
                                        get: { spk.muted },
                                        set: { store.updateSurroundSpeaker(nodeId: spk.nodeId, muted: $0) }
                                    ))
                                    .toggleStyle(.button)
                                }
                                HStack {
                                    Text("Chỉnh trễ tay: \(Int(spk.delayOffsetMs.rounded())) ms").font(.caption).frame(width: 130, alignment: .leading)
                                    Slider(value: Binding(
                                        get: { spk.delayOffsetMs },
                                        set: { store.updateSurroundSpeaker(nodeId: spk.nodeId, delayOffsetMs: $0) }
                                    ), in: -50...50, step: 1)
                                    Text("Gain: \(Int((spk.gain * 100).rounded()))%").font(.caption).frame(width: 80, alignment: .trailing)
                                    Slider(value: Binding(
                                        get: { Double(spk.gain) },
                                        set: { store.updateSurroundSpeaker(nodeId: spk.nodeId, gain: Float($0)) }
                                    ), in: 0...1.5, step: 0.05)
                                    .frame(width: 110)
                                }
                            }
                            .padding(8)
                            .background(Color.secondary.opacity(0.06))
                            .clipShape(RoundedRectangle(cornerRadius: 6))
                        }
                    }
                    .padding(8)
                }

                GroupBox("Video Offload qua yt-dlp (Mac → iPhone PiP)") {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            TextField("Dán link YouTube / video HTTPS...", text: $store.offloadUrlText)
                            Picker("Chất lượng", selection: $store.qualityCap) {
                                Text("Auto").tag("auto")
                                Text("720p").tag("720p")
                                Text("480p").tag("480p")
                            }
                            .frame(width: 110)
                            Button("Gửi sang iPhone PiP") {
                                Task { await store.startVideoOffload() }
                            }
                            .buttonStyle(.borderedProminent)
                            .disabled(store.isResolvingOffload || store.offloadUrlText.isEmpty)
                        }

                        if let title = store.activeOffloadTitle {
                            HStack {
                                Text("Đang phát trên ĐT: \(title)").font(.callout.bold())
                                Spacer()
                                Button("Ngắt video ĐT → Về Mac") { store.interruptPhoneVideoAndReturnToMac() }
                                    .buttonStyle(.bordered)
                                    .tint(.red)
                            }
                        } else {
                            HStack {
                                Spacer()
                                Button("Ngắt video ĐT → Về Mac") { store.interruptPhoneVideoAndReturnToMac() }
                            }
                        }
                    }
                    .padding(8)
                }

                GroupBox("Shared Clipboard Mesh & Companion Surface (Màn hình phụ)") {
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            Toggle("Shared Clipboard 2 chiều (15s anti-echo)", isOn: Binding(
                                get: { store.clipboardSyncEnabled },
                                set: { store.toggleClipboardSync($0) }
                            ))
                            Spacer()
                            Text("Plugin API: 127.0.0.1:\(store.companionApiPort)")
                                .font(.caption.monospaced())
                                .foregroundStyle(.secondary)
                        }
                        if !store.companionAssignments.isEmpty {
                            ForEach(store.companionAssignments) { dev in
                                HStack {
                                    Text("\(dev.deviceName) (\(dev.mode) → \(dev.activeProfileId))").font(.callout)
                                    Spacer()
                                    Button("Auto") { store.assignCompanionDevice(dev.deviceId, mode: "auto") }
                                    Button("Minecraft") { store.assignCompanionDevice(dev.deviceId, mode: "locked_profile", profileId: "minecraft") }
                                    if let firstWin = store.companionWindows.first {
                                        Button("Portal: \(firstWin.ownerName)") {
                                            store.assignCompanionDevice(dev.deviceId, mode: "window_portal", windowId: firstWin.windowId)
                                        }
                                    }
                                    Button("Camera") { store.requestCompanionCamera(deviceId: dev.deviceId) }
                                }
                            }
                        }
                        if !store.clipboardHistory.isEmpty {
                            Text("Lịch sử Clipboard (\(store.clipboardHistory.count)) — bấm để chép lại:")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                            ForEach(store.clipboardHistory.prefix(4)) { entry in
                                HStack {
                                    Text("[\(entry.originName)] \(entry.preview)").font(.caption).lineLimit(1)
                                    Spacer()
                                    if let txt = entry.text {
                                        Button("Chép") {
                                            NSPasteboard.general.clearContents()
                                            NSPasteboard.general.setString(txt, forType: .string)
                                        }
                                        .font(.caption)
                                    }
                                }
                            }
                        }
                    }
                    .padding(8)
                }
            }
            .padding(20)
        }
    }
}

struct BridgeSettingsView: View {
    @Bindable var store: MacHostStore

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                GroupBox("Now Playing & Media Controls (Apple Music / Spotify / Chrome / Safari)") {
                    VStack(alignment: .leading, spacing: 8) {
                        Toggle("Đồng bộ trạng thái phát & nhận nút điều khiển từ iPhone", isOn: $store.isNowPlayingEnabled)
                        Text("Đang phát: \(store.nowPlayingSummary)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    .padding(8)
                }

                GroupBox("Cầu nối thông báo (Dedupe 5 giây — Tránh trùng OmniPush)") {
                    VStack(alignment: .leading, spacing: 10) {
                        Toggle("Bật cầu nối thông báo sang iPhone", isOn: $store.isNotificationBridgeEnabled)
                        HStack {
                            Toggle("Đọc banner NotificationCenter (Accessibility opt-in)", isOn: Binding(
                                get: { store.isAccessibilityBridgeEnabled },
                                set: { val in store.toggleAccessibilityObserver(val) }
                            ))
                            Spacer()
                            Text(store.accessibilityGranted ? "Đã cấp quyền Trợ năng" : "Chưa cấp quyền")
                                .font(.caption)
                                .foregroundStyle(store.accessibilityGranted ? .green : .orange)
                        }
                        Text("Local Webhook: http://127.0.0.1:\(BTNotificationBridge.defaultWebhookPort)/notify (POST JSON {bundleId, appName, title, body})")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                            .textSelection(.enabled)
                        Button("Gửi thông báo thử") { store.sendTestNotification() }
                    }
                    .padding(8)
                }
            }
            .padding(20)
        }
    }
}
