import Foundation
import Network
import Security

public struct BTMeshPeerInfo: Sendable {
    public let peerId: String
    public let deviceId: String
    public let deviceName: String
    public let deviceKind: String
    public let remoteAddress: String
    public let bulkPort: Int
    public let fingerprint: String?
    public let supportsKvm: Bool
    public let supportsFileDrag: Bool
    public let supportsCompanion: Bool
    public let supportsPortal: Bool
    public var screenMetrics: BTScreenMetrics

    public init(
        peerId: String,
        deviceId: String,
        deviceName: String,
        deviceKind: String,
        remoteAddress: String,
        bulkPort: Int,
        fingerprint: String?,
        supportsKvm: Bool,
        supportsFileDrag: Bool,
        screenMetrics: BTScreenMetrics,
        supportsCompanion: Bool = false,
        supportsPortal: Bool = false
    ) {
        self.peerId = peerId
        self.deviceId = deviceId
        self.deviceName = deviceName
        self.deviceKind = deviceKind
        self.remoteAddress = remoteAddress
        self.bulkPort = bulkPort
        self.fingerprint = fingerprint
        self.supportsKvm = supportsKvm
        self.supportsFileDrag = supportsFileDrag
        self.screenMetrics = screenMetrics
        self.supportsCompanion = supportsCompanion
        self.supportsPortal = supportsPortal
    }
}

public protocol BTHostServerDelegate: AnyObject, Sendable {
    func hostDidConnectPeer(deviceId: String, deviceName: String)
    func hostDidDisconnectPeer()
    func hostDidReceivePhoneVolume(_ value: Float, muted: Bool)
    func hostDidReceiveMediaCommand(_ body: [String: Any])
    func hostDidReceiveReturnToMac(_ body: [String: Any])
    func hostDidReceiveFocusPolicy(_ policy: String)
    func hostDidLog(_ line: String)

    // Stage 1 Mesh / KVM / FileDrag callbacks (optional via default extension)
    func hostDidConnectMeshPeer(_ peer: BTMeshPeerInfo)
    func hostDidDisconnectMeshPeer(peerId: String)
    func hostDidReceiveInputFrame(peerId: String, payload: Data)
    func hostDidReceiveAudioFrame(peerId: String, payload: Data)
    func hostDidReceiveMeshMessage(peerId: String, type: String, body: [String: Any], replyId: String?)
}

public extension BTHostServerDelegate {
    func hostDidConnectMeshPeer(_ peer: BTMeshPeerInfo) {}
    func hostDidDisconnectMeshPeer(peerId: String) {}
    func hostDidReceiveInputFrame(peerId: String, payload: Data) {}
    func hostDidReceiveAudioFrame(peerId: String, payload: Data) {}
    func hostDidReceiveMeshMessage(peerId: String, type: String, body: [String: Any], replyId: String?) {}
}

public final class BTTlsHostServer: @unchecked Sendable {
    public let identity: BTHostIdentity
    public let pairingManager: BTPairingManager
    public let port: UInt16
    public let maxPeerSessions: Int
    public var bulkPort: UInt16 = 0
    public var multiSpeakerBroadcastEnabled: Bool = false
    public var excludedAudioSourcePeerId: String?
    public var localScreenMetricsProvider: (@Sendable () -> BTScreenMetrics)?
    public weak var delegate: BTHostServerDelegate?

    private let queue = DispatchQueue(label: "app.backthread.mac.tls", qos: .userInteractive)
    private let stateLock = NSLock()
    private var listener: NWListener?
    private var peers: [String: PeerSession] = [:]
    private var primaryAudioPeerId: String?
    private var generationCounter: UInt64 = 1

    public init(identity: BTHostIdentity, pairingManager: BTPairingManager, port: UInt16 = 23453, maxPeerSessions: Int = 8) {
        self.identity = identity
        self.pairingManager = pairingManager
        self.port = port
        self.maxPeerSessions = min(8, max(1, maxPeerSessions))
    }

    public var isPeerConnected: Bool {
        stateLock.lock()
        let connected = peers.values.contains(where: { $0.isReady })
        stateLock.unlock()
        return connected
    }

    public var connectedPeerCount: Int {
        stateLock.lock()
        let c = peers.values.filter { $0.isReady }.count
        stateLock.unlock()
        return c
    }

    public var currentPeerIds: (pcId: String, peerId: String, generation: UInt64)? {
        stateLock.lock()
        defer { stateLock.unlock() }
        guard let p = resolvePrimaryAudioPeerLocked(), p.isReady else { return nil }
        return (identity.pcId, p.peerId, p.generation)
    }

    public func start() throws {
        stateLock.lock()
        if listener != nil {
            stateLock.unlock()
            return
        }
        stateLock.unlock()

        guard let secIdentity = sec_identity_create(identity.secIdentity) else {
            throw NSError(domain: "BackThread.TLS", code: 1, userInfo: [NSLocalizedDescriptionKey: "Failed to wrap SecIdentity"])
        }

        let tlsOptions = NWProtocolTLS.Options()
        let secOpts = tlsOptions.securityProtocolOptions
        sec_protocol_options_set_local_identity(secOpts, secIdentity)
        sec_protocol_options_set_min_tls_protocol_version(secOpts, .TLSv12)

        let tcpOptions = NWProtocolTCP.Options()
        tcpOptions.noDelay = true

        let params = NWParameters(tls: tlsOptions, tcp: tcpOptions)
        params.allowLocalEndpointReuse = true

        guard let nwPort = NWEndpoint.Port(rawValue: port) else {
            throw NSError(domain: "BackThread.TLS", code: 2, userInfo: [NSLocalizedDescriptionKey: "Invalid port \(port)"])
        }

        let newListener = try NWListener(using: params, on: nwPort)
        var txt = NWTXTRecord()
        txt["pc"] = identity.pcId
        txt["fp"] = String(identity.fingerprintHex.prefix(16))
        txt["port"] = "\(port)"
        newListener.service = NWListener.Service(name: identity.pcName, type: "_backthread._tcp", domain: "local.", txtRecord: txt)

        newListener.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.delegate?.hostDidLog("Bonjour _backthread._tcp + TLS active on :\(self.port) (max \(self.maxPeerSessions) peers, \(self.identity.checkCode))")
            case .failed(let err):
                self.delegate?.hostDidLog("TLS listener failed: \(err.localizedDescription)")
            default:
                break
            }
        }

        newListener.newConnectionHandler = { [weak self] conn in
            self?.handleIncomingConnection(conn)
        }

        stateLock.lock()
        listener = newListener
        stateLock.unlock()

        newListener.start(queue: queue)
    }

    public func stop() {
        stateLock.lock()
        let l = listener
        listener = nil
        let activeList = Array(peers.values)
        peers.removeAll()
        primaryAudioPeerId = nil
        stateLock.unlock()

        for p in activeList { p.close() }
        l?.cancel()
    }

    public func sendControl(type: String, body: [String: Any], channel: BTLogicalChannel = .control, id: String? = UUID().uuidString.lowercased()) {
        stateLock.lock()
        let peer = resolvePrimaryAudioPeerLocked()
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.sendMessage(type: type, body: body, channel: channel, id: id)
    }

    public func sendControl(to peerId: String, type: String, body: [String: Any], channel: BTLogicalChannel = .control, id: String? = UUID().uuidString.lowercased(), replyTo: String? = nil) {
        stateLock.lock()
        let peer = peers[peerId]
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.sendMessage(type: type, body: body, channel: channel, id: id, replyTo: replyTo)
    }

    public func broadcastMeshControl(type: String, body: [String: Any], channel: BTLogicalChannel = .control) {
        stateLock.lock()
        let targets = peers.values.filter { $0.isReady && $0.isMeshPeer }
        stateLock.unlock()
        for peer in targets {
            peer.sendMessage(type: type, body: body, channel: channel, id: UUID().uuidString.lowercased())
        }
    }

    public func sendInputFrame(to peerId: String, payload: Data) {
        stateLock.lock()
        let peer = peers[peerId]
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.sendRawFrame(channel: .input, payload: payload)
    }

    public func sendMediaFrame(to peerId: String, payload: Data) {
        stateLock.lock()
        let peer = peers[peerId]
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.sendRawFrame(channel: .media, payload: payload)
    }

    public func sendControlToDeviceId(_ deviceId: String, type: String, body: [String: Any], channel: BTLogicalChannel = .control) {
        stateLock.lock()
        let targets = peers.values.filter { $0.isReady && $0.deviceId.caseInsensitiveCompare(deviceId) == .orderedSame }
        stateLock.unlock()
        for peer in targets {
            peer.sendMessage(type: type, body: body, channel: channel, id: UUID().uuidString.lowercased())
        }
    }

    public func sendMediaFrameToDeviceId(_ deviceId: String, payload: Data) {
        stateLock.lock()
        let targets = peers.values.filter { $0.isReady && $0.deviceId.caseInsensitiveCompare(deviceId) == .orderedSame }
        stateLock.unlock()
        for peer in targets {
            peer.sendRawFrame(channel: .media, payload: payload)
        }
    }

    public func sendAudioPacket(_ pcm3840: Data) {
        stateLock.lock()
        let broadcast = multiSpeakerBroadcastEnabled
        let excluded = excludedAudioSourcePeerId?.lowercased()
        if broadcast {
            let targets = peers.values.filter {
                $0.isReady && $0.audioStreaming && ($0.deviceId.lowercased() != excluded && $0.peerId.lowercased() != excluded)
            }
            stateLock.unlock()
            for p in targets {
                p.sendRawFrame(channel: .audio, payload: pcm3840)
            }
        } else {
            let peer = resolvePrimaryAudioPeerLocked()
            stateLock.unlock()
            guard let peer, peer.isReady, peer.audioStreaming else { return }
            peer.sendRawFrame(channel: .audio, payload: pcm3840)
        }
    }

    public func sendAudioPacket(_ pcm3840: Data, to peerId: String) {
        stateLock.lock()
        let peer = peers[peerId]
        stateLock.unlock()
        guard let peer, peer.isReady, peer.audioStreaming else { return }
        peer.sendRawFrame(channel: .audio, payload: pcm3840)
    }

    public func startRemoteAudio(gain: Float = 1.0, muted: Bool = false) {
        stateLock.lock()
        let broadcast = multiSpeakerBroadcastEnabled
        let excluded = excludedAudioSourcePeerId?.lowercased()
        if broadcast {
            let targets = peers.values.filter {
                $0.isReady && $0.supportsAudioReceiver && ($0.deviceId.lowercased() != excluded && $0.peerId.lowercased() != excluded)
            }
            stateLock.unlock()
            for p in targets {
                p.startAudio(gain: gain, muted: muted)
            }
        } else {
            let peer = resolvePrimaryAudioPeerLocked()
            stateLock.unlock()
            guard let peer, peer.isReady else { return }
            peer.startAudio(gain: gain, muted: muted)
        }
    }

    public func stopRemoteAudio() {
        stateLock.lock()
        let broadcast = multiSpeakerBroadcastEnabled
        if broadcast {
            let targets = peers.values.filter { $0.isReady && $0.audioStreaming }
            stateLock.unlock()
            for p in targets {
                p.stopAudio()
            }
        } else {
            let peer = resolvePrimaryAudioPeerLocked()
            stateLock.unlock()
            guard let peer, peer.isReady else { return }
            peer.stopAudio()
        }
    }

    public func sendSurroundConfig(to peerId: String, role: String, gain: Float, muted: Bool, additionalDelayMs: Int, syncEnabled: Bool) {
        sendControl(to: peerId, type: "audio.surround.config", body: [
            "role": role,
            "gain": Double(gain),
            "muted": muted,
            "additionalDelayMs": additionalDelayMs,
            "syncEnabled": syncEnabled
        ])
    }

    public func sendSurroundTest(to peerId: String, freqHz: UInt32, durationMs: UInt32 = 350) {
        sendControl(to: peerId, type: "audio.surround.test", body: [
            "freqHz": Int(freqHz),
            "durationMs": Int(durationMs)
        ])
    }

    public func sendAudioSourceSelect(to peerId: String, enabled: Bool) {
        sendControl(to: peerId, type: "audio.source.select", body: ["enabled": enabled])
    }

    private func resolvePrimaryAudioPeerLocked() -> PeerSession? {
        if let pid = primaryAudioPeerId, let p = peers[pid], p.isReady && !p.isDesktopMeshOnly {
            return p
        }
        return peers.values.first(where: { $0.isReady && !$0.isDesktopMeshOnly })
    }

    public static func normalizeRemoteAddress(_ raw: String) -> String {
        var cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if let pct = cleaned.firstIndex(of: "%") {
            cleaned = String(cleaned[..<pct])
        }
        if cleaned.lowercased().hasPrefix("::ffff:") {
            cleaned = String(cleaned.dropFirst(7))
        }
        return cleaned.isEmpty ? "127.0.0.1" : cleaned
    }

    private func handleIncomingConnection(_ conn: NWConnection) {
        conn.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            if case .ready = state {
                self.beginInitialFrameRead(conn)
            } else if case .failed(_) = state {
                conn.cancel()
            }
        }
        conn.start(queue: queue)
    }

    private func beginInitialFrameRead(_ conn: NWConnection) {
        readFrame(conn) { [weak self] result in
            guard let self else {
                conn.cancel()
                return
            }
            switch result {
            case .failure(let err):
                self.delegate?.hostDidLog("TLS initial read failed: \(err.localizedDescription)")
                conn.cancel()
            case .success(let frame):
                guard frame.channel == .control,
                      let msg = try? BTWireCodec.decodeMessage(frame.payload) else {
                    conn.cancel()
                    return
                }

                if msg.type == "pair.claim" {
                    self.handlePairClaim(conn: conn, msgId: msg.id, body: msg.body)
                } else if msg.type == "auth.challenge" {
                    self.handleAuthChallenge(conn: conn, body: msg.body)
                } else {
                    self.sendOneShot(conn: conn, type: "error", body: ["error": "Unsupported initial TLS control message"], replyTo: msg.id) {
                        conn.cancel()
                    }
                }
            }
        }
    }

    private func handlePairClaim(conn: NWConnection, msgId: String?, body: [String: Any]) {
        let code = body["code"] as? String
        let deviceName = (body["deviceName"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines)
        guard pairingManager.claim(code: code) else {
            delegate?.hostDidLog("Rejected invalid or expired pairing code")
            sendOneShot(conn: conn, type: "error", body: ["error": "Invalid, expired, or already-used pairing code"], replyTo: msgId) {
                conn.cancel()
            }
            return
        }

        let hosts = BTLanIdentityStore.reachableLanIPv4Addresses()
        let respBody: [String: Any] = [
            "pcId": identity.pcId,
            "pcName": identity.pcName,
            "fingerprint": identity.fingerprintHex,
            "checkCode": identity.checkCode,
            "port": Int(port),
            "bulkPort": Int(bulkPort),
            "sessionKey": identity.sessionKeyHex,
            "hosts": hosts,
            "omnipushStatus": "disabled"
        ]
        delegate?.hostDidLog("Paired '\(deviceName ?? "Peer")' via QR over pinned TLS")
        sendOneShot(conn: conn, type: "pair.ok", body: respBody, replyTo: msgId) {
            conn.cancel()
        }
    }

    private func handleAuthChallenge(conn: NWConnection, body: [String: Any]) {
        guard let serverNonce = body["serverNonce"] as? String,
              BTAuth.isHex(serverNonce, byteCount: 32) else {
            conn.cancel()
            return
        }

        let deviceId = (body["deviceId"] as? String) ?? "peer-\(UUID().uuidString.prefix(8))"
        let deviceName = (body["deviceName"] as? String) ?? "BackThread Peer"
        let deviceKind = ((body["deviceKind"] as? String) ?? "ios").lowercased()
        let clientNonce = BTAuth.randomHex32Bytes()
        let hostProof = BTAuth.proof(key: identity.sessionKey, role: "host", serverNonce: serverNonce, clientNonce: clientNonce)

        sendOneShot(conn: conn, type: "auth.response", body: [
            "clientNonce": clientNonce,
            "proof": hostProof
        ], replyTo: nil) { [weak self] in
            guard let self else { return }
            self.readFrame(conn) { result in
                switch result {
                case .failure:
                    conn.cancel()
                case .success(let frame):
                    guard frame.channel == .control,
                          let reply = try? BTWireCodec.decodeMessage(frame.payload),
                          reply.type == "auth.ok",
                          let agentProof = reply.body["proof"] as? String else {
                        conn.cancel()
                        return
                    }
                    let expected = BTAuth.proof(key: self.identity.sessionKey, role: "agent", serverNonce: serverNonce, clientNonce: clientNonce)
                    guard BTAuth.constantTimeEqual(agentProof, expected) else {
                        self.delegate?.hostDidLog("Peer HMAC verification failed for \(deviceName)")
                        conn.cancel()
                        return
                    }
                    self.promoteAuthenticatedPeer(conn: conn, deviceId: deviceId, deviceName: deviceName, deviceKind: deviceKind)
                }
            }
        }
    }

    private func promoteAuthenticatedPeer(conn: NWConnection, deviceId: String, deviceName: String, deviceKind: String) {
        var remoteIp = "127.0.0.1"
        if case .hostPort(let host, _) = conn.endpoint {
            remoteIp = Self.normalizeRemoteAddress("\(host)")
        }

        stateLock.lock()
        // Replace an existing session with the same deviceId if reconnecting, else enforce maxPeerSessions (8).
        let existingSame = peers.values.first(where: { $0.deviceId.caseInsensitiveCompare(deviceId) == .orderedSame })
        if existingSame == nil && peers.count >= maxPeerSessions {
            stateLock.unlock()
            delegate?.hostDidLog("Rejected peer \(deviceName): maxPeerSessions (\(maxPeerSessions)) reached")
            conn.cancel()
            return
        }
        if let existingSame {
            peers.removeValue(forKey: existingSame.peerId)
        }

        generationCounter += 1
        let gen = generationCounter
        let peerId = deviceId.isEmpty ? "mac-\(UUID().uuidString.prefix(8).lowercased())" : deviceId
        let session = PeerSession(
            conn: conn,
            queue: queue,
            pcId: identity.pcId,
            peerId: peerId,
            generation: gen,
            deviceId: deviceId,
            deviceName: deviceName,
            initialDeviceKind: deviceKind,
            remoteAddress: remoteIp,
            server: self
        )
        peers[peerId] = session
        if primaryAudioPeerId == nil && deviceKind == "ios" {
            primaryAudioPeerId = peerId
        }
        stateLock.unlock()

        existingSame?.close()
        session.start()
    }

    fileprivate func peerDidClose(_ session: PeerSession) {
        var wasRemoved = false
        var remainingReady = false
        stateLock.lock()
        if peers[session.peerId] === session {
            peers.removeValue(forKey: session.peerId)
            wasRemoved = true
        }
        if primaryAudioPeerId == session.peerId {
            primaryAudioPeerId = peers.values.first(where: { $0.isReady && !$0.isDesktopMeshOnly })?.peerId
        }
        remainingReady = peers.values.contains(where: { $0.isReady })
        stateLock.unlock()

        if wasRemoved {
            delegate?.hostDidLog("Peer disconnected (\(session.deviceName))")
            if session.isMeshPeer {
                delegate?.hostDidDisconnectMeshPeer(peerId: session.peerId)
            }
            if !remainingReady {
                delegate?.hostDidDisconnectPeer()
            }
        }
    }

    fileprivate func readFrame(_ conn: NWConnection, completion: @escaping (Result<BTWireFrame, Error>) -> Void) {
        receiveExact(conn, length: BTWireCodec.headerSize) { result in
            switch result {
            case .failure(let err):
                completion(.failure(err))
            case .success(let headerData):
                do {
                    let hdr = try BTWireCodec.decodeHeader(headerData)
                    let payloadLen = Int(hdr.length)
                    guard let ch = BTLogicalChannel(rawValue: hdr.channel) else {
                        completion(.failure(BTWireError.invalidHeader))
                        return
                    }
                    if payloadLen == 0 {
                        completion(.success(BTWireFrame(channel: ch, sequence: hdr.sequence, timestamp: hdr.timestamp, payload: Data())))
                        return
                    }
                    self.receiveExact(conn, length: payloadLen) { pRes in
                        switch pRes {
                        case .failure(let err):
                            completion(.failure(err))
                        case .success(let payload):
                            completion(.success(BTWireFrame(channel: ch, sequence: hdr.sequence, timestamp: hdr.timestamp, payload: payload)))
                        }
                    }
                } catch {
                    completion(.failure(error))
                }
            }
        }
    }

    private func receiveExact(_ conn: NWConnection, length: Int, accumulated: Data = Data(), completion: @escaping (Result<Data, Error>) -> Void) {
        let remaining = length - accumulated.count
        guard remaining > 0 else {
            completion(.success(accumulated))
            return
        }
        conn.receive(minimumIncompleteLength: 1, maximumLength: remaining) { data, _, isComplete, error in
            if let error {
                completion(.failure(error))
                return
            }
            var next = accumulated
            if let data, !data.isEmpty {
                next.append(data)
            }
            if next.count >= length {
                completion(.success(next))
            } else if isComplete {
                completion(.failure(EOFError()))
            } else {
                self.receiveExact(conn, length: length, accumulated: next, completion: completion)
            }
        }
    }

    private func sendOneShot(conn: NWConnection, type: String, body: [String: Any], replyTo: String?, completion: @escaping () -> Void) {
        do {
            let payload = try BTWireCodec.encodeMessage(type: type, body: body, id: UUID().uuidString.lowercased(), replyTo: replyTo)
            let frameData = try BTWireCodec.encodeFrame(BTWireFrame(channel: .control, sequence: 1, payload: payload))
            conn.send(content: frameData, completion: .contentProcessed { _ in
                completion()
            })
        } catch {
            completion()
        }
    }
}

private struct EOFError: Error {}

private final class PeerSession: @unchecked Sendable {
    let conn: NWConnection
    let queue: DispatchQueue
    let pcId: String
    let peerId: String
    let generation: UInt64
    let deviceId: String
    let deviceName: String
    let remoteAddress: String
    weak var server: BTTlsHostServer?

    private let lock = NSLock()
    private var sequences = [UInt16: UInt32]()
    private var closed = false
    private(set) var isReady = false
    private(set) var audioStreaming = false
    private(set) var isMeshPeer = false
    private(set) var isDesktopMeshOnly = false
    private(set) var supportsAudioReceiver = false
    private var deviceKind: String
    private var pingTimer: DispatchSourceTimer?

    init(
        conn: NWConnection,
        queue: DispatchQueue,
        pcId: String,
        peerId: String,
        generation: UInt64,
        deviceId: String,
        deviceName: String,
        initialDeviceKind: String,
        remoteAddress: String,
        server: BTTlsHostServer
    ) {
        self.conn = conn
        self.queue = queue
        self.pcId = pcId
        self.peerId = peerId
        self.generation = generation
        self.deviceId = deviceId
        self.deviceName = deviceName
        self.deviceKind = initialDeviceKind
        self.remoteAddress = remoteAddress
        self.server = server
    }

    func start() {
        let metrics = server?.localScreenMetricsProvider?() ?? BTScreenMetrics()
        let helloBody: [String: Any] = [
            "host": "BackThread.Mac",
            "protocol": 2,
            "route": "Wi-Fi",
            "peerId": peerId,
            "pcId": pcId,
            "generation": generation,
            "deviceKind": "macos",
            "role": "Master",
            "bulkPort": Int(server?.bulkPort ?? 0),
            "fingerprint": server?.identity.fingerprintHex ?? "",
            "screenMetrics": metrics.toDictionary(),
            "capabilities": [
                "hybrid-media", "top-bar-notifications", "audio-modes",
                "sync", "wifi-tls", "offload-v2", "multi-pc-v1", "peer-mixer-v1",
                "mesh-peer-v1", "kvm-v1", "file-drag-v1", "audio-receiver-v1", "surround-v1",
                "clipboard-v1", "companion-v1", "portal-v1"
            ]
        ]
        sendMessage(type: "hello", body: helloBody, channel: .control, id: UUID().uuidString.lowercased())
        startPingTimer()
        readLoop()
    }

    func startAudio(gain: Float, muted: Bool) {
        let body: [String: Any] = [
            "sampleRate": 48000,
            "channels": 2,
            "bits": 16,
            "packetMs": 20,
            "primeMs": 70,
            "ringCapacityMs": 200,
            "pcId": pcId,
            "peerId": peerId,
            "generation": generation,
            "gain": gain,
            "muted": muted
        ]
        sendMessage(type: "audio.start", body: body, channel: .control, id: UUID().uuidString.lowercased())
    }

    func stopAudio() {
        lock.lock()
        audioStreaming = false
        lock.unlock()
        sendMessage(type: "audio.stop", body: [:], channel: .control, id: UUID().uuidString.lowercased())
    }

    func sendMessage(type: String, body: [String: Any], channel: BTLogicalChannel, id: String? = nil, replyTo: String? = nil) {
        guard let payload = try? BTWireCodec.encodeMessage(type: type, body: body, id: id, replyTo: replyTo) else { return }
        sendRawFrame(channel: channel, payload: payload)
    }

    func sendRawFrame(channel: BTLogicalChannel, payload: Data) {
        lock.lock()
        if closed {
            lock.unlock()
            return
        }
        let seq = (sequences[channel.rawValue] ?? 0) &+ 1
        sequences[channel.rawValue] = seq
        lock.unlock()

        let tsUs = UInt64(Date().timeIntervalSince1970 * 1_000_000)
        guard let bytes = try? BTWireCodec.encodeFrame(BTWireFrame(channel: channel, sequence: seq, timestamp: tsUs, payload: payload)) else {
            return
        }
        conn.send(content: bytes, completion: .contentProcessed { [weak self] err in
            if err != nil {
                self?.close()
            }
        })
    }

    func close() {
        lock.lock()
        if closed {
            lock.unlock()
            return
        }
        closed = true
        isReady = false
        audioStreaming = false
        let timer = pingTimer
        pingTimer = nil
        lock.unlock()

        timer?.cancel()
        conn.cancel()
        server?.peerDidClose(self)
    }

    private func startPingTimer() {
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 10, repeating: 10)
        timer.setEventHandler { [weak self] in
            self?.sendMessage(type: "ping", body: [:], channel: .control, id: UUID().uuidString.lowercased())
        }
        pingTimer = timer
        timer.resume()
    }

    private func readLoop() {
        server?.readFrame(conn) { [weak self] result in
            guard let self else { return }
            switch result {
            case .failure:
                self.close()
            case .success(let frame):
                self.handleFrame(frame)
                self.readLoop()
            }
        }
    }

    private func handleFrame(_ frame: BTWireFrame) {
        if frame.channel == .input {
            server?.delegate?.hostDidReceiveInputFrame(peerId: peerId, payload: frame.payload)
            return
        }
        if frame.channel == .audio {
            server?.delegate?.hostDidReceiveAudioFrame(peerId: peerId, payload: frame.payload)
            return
        }
        if frame.channel == .files {
            return
        }

        guard let msg = try? BTWireCodec.decodeMessage(frame.payload) else { return }
        switch msg.type {
        case "ok":
            if msg.body["agent"] != nil {
                let caps = Set((msg.body["capabilities"] as? [String]) ?? [])
                let dk = ((msg.body["deviceKind"] as? String) ?? deviceKind).lowercased()
                let meshCap = caps.contains("mesh-peer-v1") || caps.contains("kvm-v1") || caps.contains("file-drag-v1")
                let desktopOnly = meshCap && !caps.contains("peer-mixer-v1") && (dk == "windows" || dk == "macos")
                let audioRecvCap = caps.contains("pcm") || caps.contains("audio-receiver-v1")

                lock.lock()
                isReady = true
                deviceKind = dk
                isMeshPeer = meshCap
                isDesktopMeshOnly = desktopOnly
                supportsAudioReceiver = audioRecvCap
                lock.unlock()

                server?.delegate?.hostDidLog("Connected to \(deviceName) (\(dk), \(deviceId))")
                server?.delegate?.hostDidConnectPeer(deviceId: deviceId, deviceName: deviceName)

                if meshCap {
                    let metrics = BTScreenMetrics.fromDictionary(msg.body["screenMetrics"] as? [String: Any])
                    let peerInfo = BTMeshPeerInfo(
                        peerId: peerId,
                        deviceId: deviceId,
                        deviceName: (msg.body["deviceName"] as? String) ?? deviceName,
                        deviceKind: dk,
                        remoteAddress: remoteAddress,
                        bulkPort: (msg.body["bulkPort"] as? NSNumber)?.intValue ?? 0,
                        fingerprint: msg.body["fingerprint"] as? String,
                        supportsKvm: caps.contains("kvm-v1"),
                        supportsFileDrag: caps.contains("file-drag-v1"),
                        screenMetrics: metrics,
                        supportsCompanion: caps.contains("companion-v1"),
                        supportsPortal: caps.contains("portal-v1")
                    )
                    server?.delegate?.hostDidConnectMeshPeer(peerInfo)
                }
            } else if (msg.body["ready"] as? Bool) == true {
                lock.lock()
                audioStreaming = true
                lock.unlock()
                server?.delegate?.hostDidLog("iPhone AudioQueue ready (48kHz stereo 20ms)")
            }
        case "ping":
            sendMessage(type: "pong", body: [:], channel: .control, replyTo: msg.id)
        case "mesh.layout.sync", "mesh.screen.update", "mesh.capabilities.update", "kvm.release", "filedrag.offer", "filedrag.cancel",
             "clipboard.sync", "clipboard.history.paste", "companion.surface.event", "companion.portal.touch", "companion.camera.result", "event.publish":
            server?.delegate?.hostDidReceiveMeshMessage(peerId: peerId, type: msg.type, body: msg.body, replyId: msg.id)
        case "audio.volume.set":
            let vol = (msg.body["value"] as? NSNumber)?.floatValue ?? 1.0
            let muted = (msg.body["muted"] as? Bool) ?? false
            server?.delegate?.hostDidReceivePhoneVolume(vol, muted: muted)
        case "media.command":
            server?.delegate?.hostDidReceiveMediaCommand(msg.body)
        case "media.return_to_windows":
            server?.delegate?.hostDidReceiveReturnToMac(msg.body)
        case "media.focus.set":
            if let policy = msg.body["policy"] as? String {
                server?.delegate?.hostDidReceiveFocusPolicy(policy)
            }
        case "error":
            if let errText = msg.body["error"] as? String {
                server?.delegate?.hostDidLog("Peer reported error: \(errText)")
            }
        default:
            break
        }
    }
}
