import Foundation
import Network
import Security

public protocol BTHostServerDelegate: AnyObject, Sendable {
    func hostDidConnectPeer(deviceId: String, deviceName: String)
    func hostDidDisconnectPeer()
    func hostDidReceivePhoneVolume(_ value: Float, muted: Bool)
    func hostDidReceiveMediaCommand(_ body: [String: Any])
    func hostDidReceiveReturnToMac(_ body: [String: Any])
    func hostDidReceiveFocusPolicy(_ policy: String)
    func hostDidLog(_ line: String)
}

public final class BTTlsHostServer: @unchecked Sendable {
    public let identity: BTHostIdentity
    public let pairingManager: BTPairingManager
    public let port: UInt16
    public weak var delegate: BTHostServerDelegate?

    private let queue = DispatchQueue(label: "app.backthread.mac.tls", qos: .userInteractive)
    private let stateLock = NSLock()
    private var listener: NWListener?
    private var activePeer: PeerSession?
    private var generationCounter: UInt64 = 1

    public init(identity: BTHostIdentity, pairingManager: BTPairingManager, port: UInt16 = 23453) {
        self.identity = identity
        self.pairingManager = pairingManager
        self.port = port
    }

    public var isPeerConnected: Bool {
        stateLock.lock()
        let connected = activePeer?.isReady ?? false
        stateLock.unlock()
        return connected
    }

    public var currentPeerIds: (pcId: String, peerId: String, generation: UInt64)? {
        stateLock.lock()
        defer { stateLock.unlock() }
        guard let p = activePeer, p.isReady else { return nil }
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
        newListener.service = NWListener.Service(name: identity.pcName, type: "_backthread._tcp", domain: "local.", txtRecord: txt)

        newListener.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.delegate?.hostDidLog("Bonjour _backthread._tcp + TLS active on :\(self.port) (\(self.identity.checkCode))")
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
        let p = activePeer
        activePeer = nil
        stateLock.unlock()

        p?.close()
        l?.cancel()
    }

    public func sendControl(type: String, body: [String: Any], channel: BTLogicalChannel = .control, id: String? = UUID().uuidString.lowercased()) {
        stateLock.lock()
        let peer = activePeer
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.sendMessage(type: type, body: body, channel: channel, id: id)
    }

    public func sendAudioPacket(_ pcm3840: Data) {
        stateLock.lock()
        let peer = activePeer
        stateLock.unlock()
        guard let peer, peer.isReady, peer.audioStreaming else { return }
        peer.sendRawFrame(channel: .audio, payload: pcm3840)
    }

    public func startRemoteAudio(gain: Float = 1.0, muted: Bool = false) {
        stateLock.lock()
        let peer = activePeer
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.startAudio(gain: gain, muted: muted)
    }

    public func stopRemoteAudio() {
        stateLock.lock()
        let peer = activePeer
        stateLock.unlock()
        guard let peer, peer.isReady else { return }
        peer.stopAudio()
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
            "sessionKey": identity.sessionKeyHex,
            "hosts": hosts,
            "omnipushStatus": "disabled"
        ]
        delegate?.hostDidLog("Paired '\(deviceName ?? "iPhone")' via QR over pinned TLS")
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

        let deviceId = (body["deviceId"] as? String) ?? "iphone"
        let deviceName = (body["deviceName"] as? String) ?? "iPhone"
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
                        self.delegate?.hostDidLog("Agent HMAC verification failed for \(deviceName)")
                        conn.cancel()
                        return
                    }
                    self.promoteAuthenticatedPeer(conn: conn, deviceId: deviceId, deviceName: deviceName)
                }
            }
        }
    }

    private func promoteAuthenticatedPeer(conn: NWConnection, deviceId: String, deviceName: String) {
        stateLock.lock()
        let prev = activePeer
        generationCounter += 1
        let gen = generationCounter
        let peerId = "mac-\(UUID().uuidString.prefix(8).lowercased())"
        let session = PeerSession(
            conn: conn,
            queue: queue,
            pcId: identity.pcId,
            peerId: peerId,
            generation: gen,
            deviceId: deviceId,
            deviceName: deviceName,
            server: self
        )
        activePeer = session
        stateLock.unlock()

        prev?.close()
        session.start()
    }

    fileprivate func peerDidClose(_ session: PeerSession) {
        var wasCurrent = false
        stateLock.lock()
        if activePeer === session {
            activePeer = nil
            wasCurrent = true
        }
        stateLock.unlock()
        if wasCurrent {
            delegate?.hostDidLog("iPhone disconnected (\(session.deviceName))")
            delegate?.hostDidDisconnectPeer()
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
                    if payloadLen == 0 {
                        let ch = BTLogicalChannel(rawValue: hdr.channel) ?? .control
                        completion(.success(BTWireFrame(channel: ch, sequence: hdr.sequence, timestamp: hdr.timestamp, payload: Data())))
                        return
                    }
                    self.receiveExact(conn, length: payloadLen) { pRes in
                        switch pRes {
                        case .failure(let err):
                            completion(.failure(err))
                        case .success(let payload):
                            guard let ch = BTLogicalChannel(rawValue: hdr.channel) else {
                                completion(.failure(BTWireError.invalidHeader))
                                return
                            }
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
    weak var server: BTTlsHostServer?

    private let lock = NSLock()
    private var sequences = [UInt16: UInt32]()
    private var closed = false
    private(set) var isReady = false
    private(set) var audioStreaming = false
    private var pingTimer: DispatchSourceTimer?

    init(conn: NWConnection, queue: DispatchQueue, pcId: String, peerId: String, generation: UInt64, deviceId: String, deviceName: String, server: BTTlsHostServer) {
        self.conn = conn
        self.queue = queue
        self.pcId = pcId
        self.peerId = peerId
        self.generation = generation
        self.deviceId = deviceId
        self.deviceName = deviceName
        self.server = server
    }

    func start() {
        let helloBody: [String: Any] = [
            "host": "BackThread.Mac",
            "protocol": 2,
            "route": "Wi-Fi",
            "peerId": peerId,
            "pcId": pcId,
            "generation": generation,
            "capabilities": [
                "hybrid-media", "top-bar-notifications", "audio-modes",
                "sync", "wifi-tls", "offload-v2", "multi-pc-v1", "peer-mixer-v1"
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
        guard let msg = try? BTWireCodec.decodeMessage(frame.payload) else { return }
        switch msg.type {
        case "ok":
            if msg.body["agent"] != nil {
                lock.lock()
                isReady = true
                lock.unlock()
                server?.delegate?.hostDidLog("Connected to \(deviceName) (\(deviceId))")
                server?.delegate?.hostDidConnectPeer(deviceId: deviceId, deviceName: deviceName)
            } else if (msg.body["ready"] as? Bool) == true {
                lock.lock()
                audioStreaming = true
                lock.unlock()
                server?.delegate?.hostDidLog("iPhone AudioQueue ready (48kHz stereo 20ms)")
            }
        case "ping":
            sendMessage(type: "pong", body: [:], channel: .control, replyTo: msg.id)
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
                server?.delegate?.hostDidLog("iPhone reported error: \(errText)")
            }
        default:
            break
        }
    }
}
