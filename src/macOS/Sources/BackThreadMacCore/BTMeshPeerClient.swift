import CryptoKit
import Foundation
import Network
import Security

public struct BTParsedPairingURI: Sendable, Equatable {
    public let pcName: String
    public let fingerprintHex: String
    public let port: UInt16
    public let hosts: [String]
    public let oneTimeCode: String
}

public struct BTMeshMasterProfile: Sendable, Codable, Equatable, Identifiable {
    public var id: String { pcId }
    public let pcId: String
    public let pcName: String
    public let fingerprintHex: String
    public let sessionKeyHex: String
    public let port: UInt16
    public let hosts: [String]

    public var checkCode: String {
        BTLanIdentityStore.humanCheckCode(from: fingerprintHex)
    }
}

public struct BTBonjourMaster: Sendable, Equatable, Identifiable {
    public var id: String { name + "@" + (pcId.isEmpty ? "lan" : pcId) }
    public let name: String
    public let pcId: String
    public let fingerprintPrefix: String
    public let endpointDescription: String
}

public enum BTPairingURIParser {
    public static func parse(_ raw: String) -> BTParsedPairingURI? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.lowercased().hasPrefix("backthread://pair#"),
              let hashIdx = trimmed.firstIndex(of: "#") else {
            return nil
        }
        let fragment = String(trimmed[trimmed.index(after: hashIdx)...])
        var pcName: String?
        var fp: String?
        var port: UInt16 = 23453
        var hosts: [String] = []
        var code: String?

        for part in fragment.split(separator: "&") {
            let kv = part.split(separator: "=", maxSplits: 1)
            guard kv.count == 2 else { continue }
            let key = String(kv[0])
            let val = String(kv[1]).removingPercentEncoding ?? String(kv[1])
            switch key {
            case "pc", "n":
                pcName = val
            case "fp":
                fp = val.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            case "port":
                if let p = UInt16(val), p >= 1 { port = p }
            case "h":
                hosts = val.split(separator: ",").map { String($0).trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
            case "c":
                code = val
            default:
                break
            }
        }

        guard let fp, BTAuth.isHex(fp, byteCount: 32), let code, !code.isEmpty, !hosts.isEmpty else {
            return nil
        }
        return BTParsedPairingURI(
            pcName: (pcName?.isEmpty == false ? pcName! : hosts[0]),
            fingerprintHex: fp,
            port: port,
            hosts: hosts,
            oneTimeCode: code
        )
    }
}

public enum BTPinnedTlsFactory {
    public static func makePinnedTlsParameters(expectedFingerprintHex: String, queue: DispatchQueue) -> NWParameters {
        let expected = expectedFingerprintHex.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let tlsOptions = NWProtocolTLS.Options()
        let secOpts = tlsOptions.securityProtocolOptions
        sec_protocol_options_set_min_tls_protocol_version(secOpts, .TLSv12)
        sec_protocol_options_set_verify_block(secOpts, { _, trust, verifyComplete in
            let secTrust = sec_trust_copy_ref(trust).takeRetainedValue()
            guard let chain = SecTrustCopyCertificateChain(secTrust) as? [SecCertificate],
                  let leaf = chain.first else {
                verifyComplete(false)
                return
            }
            let der = SecCertificateCopyData(leaf) as Data
            let digest = SHA256.hash(data: der).map { String(format: "%02x", $0) }.joined()
            verifyComplete(BTAuth.constantTimeEqual(digest, expected))
        }, queue)

        let tcpOptions = NWProtocolTCP.Options()
        tcpOptions.noDelay = true
        return NWParameters(tls: tlsOptions, tcp: tcpOptions)
    }
}

/// Passive Bonjour browser for `_backthread._tcp` Masters on LAN.
public final class BTBonjourBrowser: @unchecked Sendable {
    private let queue = DispatchQueue(label: "app.backthread.mac.bonjour.browser", qos: .utility)
    private var browser: NWBrowser?
    public var onUpdate: (@Sendable ([BTBonjourMaster]) -> Void)?

    public init() {}

    public func start() {
        stop()
        let params = NWParameters.tcp
        params.includePeerToPeer = true
        let b = NWBrowser(for: .bonjourWithTXTRecord(type: "_backthread._tcp", domain: "local."), using: params)
        b.browseResultsChangedHandler = { [weak self] results, _ in
            guard let self else { return }
            var found: [BTBonjourMaster] = []
            for r in results {
                var name = "BackThread Host"
                if case .service(let svcName, _, _, _) = r.endpoint {
                    name = svcName
                }
                var pcId = ""
                var fp = ""
                if case .bonjour(let txt) = r.metadata {
                    pcId = txt["pc"] ?? ""
                    fp = txt["fp"] ?? ""
                }
                found.append(BTBonjourMaster(
                    name: name,
                    pcId: pcId,
                    fingerprintPrefix: fp,
                    endpointDescription: "\(r.endpoint)"
                ))
            }
            self.onUpdate?(found.sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending })
        }
        browser = b
        b.start(queue: queue)
    }

    public func stop() {
        browser?.cancel()
        browser = nil
    }
}

public protocol BTMeshPeerClientDelegate: AnyObject, Sendable {
    func peerClientDidConnectMaster(_ masterInfo: BTMeshPeerInfo)
    func peerClientDidDisconnectMaster(masterPcId: String, reason: String)
    func peerClientDidReceiveInputFrame(masterPcId: String, payload: Data)
    func peerClientDidReceiveAudioFrame(masterPcId: String, payload: Data)
    func peerClientDidReceiveMeshMessage(masterPcId: String, type: String, body: [String: Any], replyId: String?)
    func peerClientDidLog(_ line: String)
}

public extension BTMeshPeerClientDelegate {
    func peerClientDidReceiveAudioFrame(masterPcId: String, payload: Data) {}
}

/// Outbound pinned-TLS `BTH1` Peer Client allowing macOS to join a Windows (or macOS) Master Hub.
public final class BTMeshPeerClient: @unchecked Sendable {
    public weak var delegate: BTMeshPeerClientDelegate?
    public var localDeviceId: String
    public var localDeviceName: String
    public var localBulkPort: UInt16 = 0
    public var localFingerprintHex: String
    public var localScreenMetricsProvider: (@Sendable () -> BTScreenMetrics)?

    private let queue = DispatchQueue(label: "app.backthread.mac.peerclient", qos: .userInteractive)
    private let lock = NSLock()
    private var conn: NWConnection?
    private var activeMaster: BTMeshMasterProfile?
    private var sequences = [UInt16: UInt32]()
    private var stopped = true
    private var connectionAttemptGeneration: UInt64 = 0
    private var hostAttemptIndex = 0
    private var reconnectWorkItem: DispatchWorkItem?

    public init(deviceId: String, deviceName: String, fingerprintHex: String) {
        self.localDeviceId = deviceId
        self.localDeviceName = deviceName
        self.localFingerprintHex = fingerprintHex
    }

    public func connect(to master: BTMeshMasterProfile) {
        disconnect()
        lock.lock()
        activeMaster = master
        stopped = false
        sequences.removeAll()
        connectionAttemptGeneration &+= 1
        let gen = connectionAttemptGeneration
        hostAttemptIndex = 0
        lock.unlock()

        attemptNextHost(master: master, generation: gen)
    }

    private func attemptNextHost(master: BTMeshMasterProfile, generation: UInt64) {
        lock.lock()
        guard !stopped, connectionAttemptGeneration == generation else {
            lock.unlock()
            return
        }
        let hosts = master.hosts.filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
        guard !hosts.isEmpty, let nwPort = NWEndpoint.Port(rawValue: master.port) else {
            lock.unlock()
            delegate?.peerClientDidLog("No reachable host for Master \(master.pcName)")
            return
        }
        let idx = hostAttemptIndex % hosts.count
        hostAttemptIndex &+= 1
        let host = hosts[idx]
        sequences.removeAll()
        lock.unlock()

        let params = BTPinnedTlsFactory.makePinnedTlsParameters(expectedFingerprintHex: master.fingerprintHex, queue: queue)
        let c = NWConnection(host: NWEndpoint.Host(host), port: nwPort, using: params)
        lock.lock()
        guard !stopped, connectionAttemptGeneration == generation else {
            lock.unlock()
            c.cancel()
            return
        }
        conn = c
        lock.unlock()

        c.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.beginMutualAuth(conn: c, master: master, host: host, generation: generation)
            case .failed(let err):
                self.handleConnectionDropped(conn: c, master: master, generation: generation, reason: err.localizedDescription)
            case .cancelled:
                self.handleConnectionDropped(conn: c, master: master, generation: generation, reason: "Disconnected")
            default:
                break
            }
        }
        c.start(queue: queue)
    }

    public func disconnect() {
        lock.lock()
        stopped = true
        connectionAttemptGeneration &+= 1
        let work = reconnectWorkItem
        reconnectWorkItem = nil
        let c = conn
        conn = nil
        let m = activeMaster
        activeMaster = nil
        lock.unlock()
        work?.cancel()
        c?.cancel()
        if let m {
            delegate?.peerClientDidDisconnectMaster(masterPcId: m.pcId, reason: "Stopped")
        }
    }

    public func sendInputFrame(_ payload: Data) {
        sendRawFrame(channel: .input, payload: payload)
    }

    public func sendAudioFrame(_ pcmPayload: Data) {
        sendRawFrame(channel: .audio, payload: pcmPayload)
    }

    public func sendControl(type: String, body: [String: Any], channel: BTLogicalChannel = .control, id: String? = UUID().uuidString.lowercased(), replyTo: String? = nil) {
        guard let payload = try? BTWireCodec.encodeMessage(type: type, body: body, id: id, replyTo: replyTo) else { return }
        sendRawFrame(channel: channel, payload: payload)
    }

    /// Claims a one-time pairing URI from a Windows or macOS BackThread Master over pinned TLS.
    /// Tries all candidate hosts in the URI sequentially with a per-host timeout.
    public static func claimPairing(
        uriString: String,
        deviceId: String,
        deviceName: String,
        completion: @escaping @Sendable (Result<BTMeshMasterProfile, Error>) -> Void
    ) {
        guard let parsed = BTPairingURIParser.parse(uriString) else {
            completion(.failure(NSError(domain: "BackThread.Pair", code: 1, userInfo: [NSLocalizedDescriptionKey: "Invalid backthread://pair# URI"])))
            return
        }
        guard !parsed.hosts.isEmpty, let nwPort = NWEndpoint.Port(rawValue: parsed.port) else {
            completion(.failure(NSError(domain: "BackThread.Pair", code: 2, userInfo: [NSLocalizedDescriptionKey: "No host in pairing URI"])))
            return
        }

        let q = DispatchQueue(label: "app.backthread.mac.pairclaim", qos: .userInitiated)
        attemptClaimHost(parsed: parsed, nwPort: nwPort, hostIndex: 0, deviceId: deviceId, deviceName: deviceName, queue: q, lastError: nil, completion: completion)
    }

    private static func attemptClaimHost(
        parsed: BTParsedPairingURI,
        nwPort: NWEndpoint.Port,
        hostIndex: Int,
        deviceId: String,
        deviceName: String,
        queue: DispatchQueue,
        lastError: Error?,
        completion: @escaping @Sendable (Result<BTMeshMasterProfile, Error>) -> Void
    ) {
        guard hostIndex < parsed.hosts.count else {
            let err = lastError ?? NSError(domain: "BackThread.Pair", code: 5, userInfo: [NSLocalizedDescriptionKey: "No reachable host for Master pairing"])
            completion(.failure(err))
            return
        }

        let host = parsed.hosts[hostIndex]
        let params = BTPinnedTlsFactory.makePinnedTlsParameters(expectedFingerprintHex: parsed.fingerprintHex, queue: queue)
        let conn = NWConnection(host: NWEndpoint.Host(host), port: nwPort, using: params)
        final class ClaimGate: @unchecked Sendable {
            private let lock = NSLock()
            private var done = false
            func tryClaim() -> Bool {
                lock.lock()
                defer { lock.unlock() }
                if done { return false }
                done = true
                return true
            }
        }
        let gate = ClaimGate()
        let timeoutWork = DispatchWorkItem {
            if gate.tryClaim() {
                conn.cancel()
                let err = NSError(domain: "BackThread.Pair", code: 6, userInfo: [NSLocalizedDescriptionKey: "Pairing timeout on \(host):\(parsed.port)"])
                attemptClaimHost(parsed: parsed, nwPort: nwPort, hostIndex: hostIndex + 1, deviceId: deviceId, deviceName: deviceName, queue: queue, lastError: err, completion: completion)
            }
        }
        queue.asyncAfter(deadline: .now() + 6.0, execute: timeoutWork)

        let finish: @Sendable (Result<BTMeshMasterProfile, Error>, Bool) -> Void = { res, allowRetry in
            guard gate.tryClaim() else { return }
            timeoutWork.cancel()
            conn.cancel()
            switch res {
            case .success:
                completion(res)
            case .failure(let err):
                if allowRetry && hostIndex + 1 < parsed.hosts.count {
                    attemptClaimHost(parsed: parsed, nwPort: nwPort, hostIndex: hostIndex + 1, deviceId: deviceId, deviceName: deviceName, queue: queue, lastError: err, completion: completion)
                } else {
                    completion(.failure(err))
                }
            }
        }

        conn.stateUpdateHandler = { state in
            switch state {
            case .ready:
                let reqBody: [String: Any] = [
                    "code": parsed.oneTimeCode,
                    "deviceId": deviceId,
                    "deviceName": deviceName,
                    "deviceKind": "macos"
                ]
                guard let payload = try? BTWireCodec.encodeMessage(type: "pair.claim", body: reqBody, id: UUID().uuidString.lowercased()),
                      let frame = try? BTWireCodec.encodeFrame(BTWireFrame(channel: .control, sequence: 1, payload: payload)) else {
                    finish(.failure(BTWireError.invalidEnvelope), false)
                    return
                }
                conn.send(content: frame, completion: .contentProcessed { err in
                    if let err { finish(.failure(err), true); return }
                    Self.readSingleFrame(conn) { res in
                        switch res {
                        case .failure(let e):
                            finish(.failure(e), true)
                        case .success(let f):
                            guard let msg = try? BTWireCodec.decodeMessage(f.payload) else {
                                finish(.failure(BTWireError.invalidEnvelope), false)
                                return
                            }
                            if msg.type != "pair.ok" {
                                let errText = (msg.body["error"] as? String) ?? "Master rejected pairing"
                                finish(.failure(NSError(domain: "BackThread.Pair", code: 3, userInfo: [NSLocalizedDescriptionKey: errText])), false)
                                return
                            }
                            let pcId = (msg.body["pcId"] as? String) ?? String(parsed.fingerprintHex.prefix(16))
                            let pcName = (msg.body["pcName"] as? String) ?? parsed.pcName
                            let fp = ((msg.body["fingerprint"] as? String) ?? parsed.fingerprintHex).lowercased()
                            let keyHex = ((msg.body["sessionKey"] as? String) ?? "").lowercased()
                            let masterPort = UInt16((msg.body["port"] as? NSNumber)?.intValue ?? Int(parsed.port))
                            var hosts = (msg.body["hosts"] as? [String]) ?? parsed.hosts
                            if !hosts.contains(host) { hosts.insert(host, at: 0) }
                            guard BTAuth.isHex(keyHex, byteCount: 32) else {
                                finish(.failure(NSError(domain: "BackThread.Pair", code: 4, userInfo: [NSLocalizedDescriptionKey: "Invalid session key from Master"])), false)
                                return
                            }
                            finish(.success(BTMeshMasterProfile(
                                pcId: pcId, pcName: pcName, fingerprintHex: fp,
                                sessionKeyHex: keyHex, port: masterPort, hosts: hosts
                            )), false)
                        }
                    }
                })
            case .failed(let err):
                finish(.failure(err), true)
            default:
                break
            }
        }
        conn.start(queue: queue)
    }

    private func beginMutualAuth(conn: NWConnection, master: BTMeshMasterProfile, host: String, generation: UInt64) {
        guard let keyData = BTAuth.dataFromHex(master.sessionKeyHex), keyData.count == 32 else {
            handleConnectionDropped(conn: conn, master: master, generation: generation, reason: "Invalid session key")
            return
        }
        let serverNonce = BTAuth.randomHex32Bytes()
        let challenge: [String: Any] = [
            "serverNonce": serverNonce,
            "deviceId": localDeviceId,
            "deviceName": localDeviceName,
            "deviceKind": "macos"
        ]
        sendControl(type: "auth.challenge", body: challenge)

        Self.readSingleFrame(conn) { [weak self] res in
            guard let self else { return }
            switch res {
            case .failure(let err):
                self.handleConnectionDropped(conn: conn, master: master, generation: generation, reason: err.localizedDescription)
            case .success(let frame):
                guard frame.channel == .control,
                      let resp = try? BTWireCodec.decodeMessage(frame.payload),
                      resp.type == "auth.response",
                      let clientNonce = resp.body["clientNonce"] as? String,
                      let proof = resp.body["proof"] as? String,
                      BTAuth.isHex(clientNonce, byteCount: 32) else {
                    self.handleConnectionDropped(conn: conn, master: master, generation: generation, reason: "Expected auth.response from Master")
                    return
                }
                let expected = BTAuth.proof(key: keyData, role: "host", serverNonce: serverNonce, clientNonce: clientNonce)
                guard BTAuth.constantTimeEqual(proof, expected) else {
                    self.handleConnectionDropped(conn: conn, master: master, generation: generation, reason: "Master HMAC proof mismatch")
                    return
                }
                let agentProof = BTAuth.proof(key: keyData, role: "agent", serverNonce: serverNonce, clientNonce: clientNonce)
                self.sendControl(type: "auth.ok", body: ["proof": agentProof, "protocol": 1])
                self.delegate?.peerClientDidLog("Authenticated with Master \(master.pcName) (\(host):\(master.port))")
                self.readLoop(conn: conn, master: master, host: host, generation: generation)
            }
        }
    }

    private func readLoop(conn: NWConnection, master: BTMeshMasterProfile, host: String, generation: UInt64) {
        Self.readSingleFrame(conn) { [weak self] res in
            guard let self else { return }
            switch res {
            case .failure(let err):
                self.handleConnectionDropped(conn: conn, master: master, generation: generation, reason: err.localizedDescription)
            case .success(let frame):
                self.handleFrame(frame, master: master, host: host)
                self.readLoop(conn: conn, master: master, host: host, generation: generation)
            }
        }
    }

    private func handleFrame(_ frame: BTWireFrame, master: BTMeshMasterProfile, host: String) {
        if frame.channel == .input {
            delegate?.peerClientDidReceiveInputFrame(masterPcId: master.pcId, payload: frame.payload)
            return
        }
        if frame.channel == .audio {
            delegate?.peerClientDidReceiveAudioFrame(masterPcId: master.pcId, payload: frame.payload)
            return
        }
        if frame.channel == .files {
            return
        }
        guard let msg = try? BTWireCodec.decodeMessage(frame.payload) else { return }
        switch msg.type {
        case "hello":
            let metrics = localScreenMetricsProvider?() ?? BTScreenMetrics()
            let okBody: [String: Any] = [
                "agent": "BackThread.MacPeer",
                "deviceId": localDeviceId,
                "deviceName": localDeviceName,
                "deviceKind": "macos",
                "role": "Peer",
                "bulkPort": Int(localBulkPort),
                "fingerprint": localFingerprintHex,
                "screenMetrics": metrics.toDictionary(),
                "capabilities": ["mesh-peer-v1", "kvm-v1", "file-drag-v1", "audio-receiver-v1", "surround-v1", "clipboard-v1", "companion-v1", "portal-v1"]
            ]
            sendControl(type: "ok", body: okBody, replyTo: msg.id)

            let caps = Set((msg.body["capabilities"] as? [String]) ?? [])
            let masterKind = ((msg.body["deviceKind"] as? String) ?? "windows").lowercased()
            let masterBulkPort = (msg.body["bulkPort"] as? NSNumber)?.intValue ?? Int(master.port + 1)
            let masterMetrics = BTScreenMetrics.fromDictionary(msg.body["screenMetrics"] as? [String: Any])
            let info = BTMeshPeerInfo(
                peerId: master.pcId,
                deviceId: master.pcId,
                deviceName: master.pcName,
                deviceKind: masterKind,
                remoteAddress: host,
                bulkPort: masterBulkPort,
                fingerprint: master.fingerprintHex,
                supportsKvm: caps.contains("kvm-v1"),
                supportsFileDrag: caps.contains("file-drag-v1"),
                screenMetrics: masterMetrics
            )
            delegate?.peerClientDidConnectMaster(info)

        case "ping":
            sendControl(type: "pong", body: [:], replyTo: msg.id)

        case "audio.sync.ping":
            let t2Us = DispatchTime.now().uptimeNanoseconds / 1000
            let t1Us = (msg.body["t1HostSendUs"] as? NSNumber)?.int64Value ?? 0
            let gen = (msg.body["clockGeneration"] as? NSNumber)?.intValue ?? 1
            let t3Us = DispatchTime.now().uptimeNanoseconds / 1000
            sendControl(type: "ok", body: [
                "t1HostSendUs": t1Us,
                "t2DeviceRecvUs": Int64(t2Us),
                "t3DeviceSendUs": Int64(t3Us),
                "clockGeneration": gen,
                "hardwareOutputLatencyMs": 24.0
            ], channel: frame.channel, replyTo: msg.id)

        case "mesh.layout.sync", "mesh.screen.update", "kvm.release", "filedrag.offer", "filedrag.cancel",
             "audio.start", "audio.stop", "audio.volume", "audio.sync.config", "audio.surround.config",
             "audio.surround.test", "audio.source.select", "audio.stats",
             "clipboard.sync", "clipboard.history.paste", "event.publish":
            delegate?.peerClientDidReceiveMeshMessage(masterPcId: master.pcId, type: msg.type, body: msg.body, replyId: msg.id)

        default:
            if let reqId = msg.id {
                sendControl(type: "ok", body: [:], channel: frame.channel, replyTo: reqId)
            }
        }
    }

    private func sendRawFrame(channel: BTLogicalChannel, payload: Data) {
        lock.lock()
        guard let c = conn, !stopped else {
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
        c.send(content: bytes, completion: .contentProcessed { _ in })
    }

    private func handleConnectionDropped(conn dropped: NWConnection, master: BTMeshMasterProfile, generation: UInt64, reason: String) {
        lock.lock()
        guard !stopped, connectionAttemptGeneration == generation, conn === dropped else {
            lock.unlock()
            return
        }
        conn?.cancel()
        conn = nil
        let work = DispatchWorkItem { [weak self] in
            self?.attemptNextHost(master: master, generation: generation)
        }
        reconnectWorkItem?.cancel()
        reconnectWorkItem = work
        lock.unlock()

        delegate?.peerClientDidDisconnectMaster(masterPcId: master.pcId, reason: reason)
        queue.asyncAfter(deadline: .now() + 2.5, execute: work)
    }

    fileprivate static func readSingleFrame(_ conn: NWConnection, completion: @escaping (Result<BTWireFrame, Error>) -> Void) {
        receiveExact(conn, length: BTWireCodec.headerSize) { res in
            switch res {
            case .failure(let err):
                completion(.failure(err))
            case .success(let hdrBytes):
                do {
                    let hdr = try BTWireCodec.decodeHeader(hdrBytes)
                    guard let ch = BTLogicalChannel(rawValue: hdr.channel) else {
                        completion(.failure(BTWireError.invalidHeader))
                        return
                    }
                    let len = Int(hdr.length)
                    if len == 0 {
                        completion(.success(BTWireFrame(channel: ch, sequence: hdr.sequence, timestamp: hdr.timestamp, payload: Data())))
                        return
                    }
                    receiveExact(conn, length: len) { pRes in
                        switch pRes {
                        case .failure(let err): completion(.failure(err))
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

    fileprivate static func receiveExact(_ conn: NWConnection, length: Int, accumulated: Data = Data(), completion: @escaping (Result<Data, Error>) -> Void) {
        let rem = length - accumulated.count
        guard rem > 0 else { completion(.success(accumulated)); return }
        conn.receive(minimumIncompleteLength: 1, maximumLength: rem) { data, _, isComplete, err in
            if let err { completion(.failure(err)); return }
            var next = accumulated
            if let data, !data.isEmpty { next.append(data) }
            if next.count >= length {
                completion(.success(next))
            } else if isComplete {
                completion(.failure(NSError(domain: "BackThread.EOF", code: 1)))
            } else {
                receiveExact(conn, length: length, accumulated: next, completion: completion)
            }
        }
    }
}
