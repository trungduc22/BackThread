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
    func peerClientDidReceiveMeshMessage(masterPcId: String, type: String, body: [String: Any], replyId: String?)
    func peerClientDidLog(_ line: String)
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
        lock.unlock()

        guard let firstHost = master.hosts.first,
              let nwPort = NWEndpoint.Port(rawValue: master.port) else {
            delegate?.peerClientDidLog("No reachable host for Master \(master.pcName)")
            return
        }

        let params = BTPinnedTlsFactory.makePinnedTlsParameters(expectedFingerprintHex: master.fingerprintHex, queue: queue)
        let c = NWConnection(host: NWEndpoint.Host(firstHost), port: nwPort, using: params)
        lock.lock()
        conn = c
        lock.unlock()

        c.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.beginMutualAuth(conn: c, master: master, host: firstHost)
            case .failed(let err):
                self.handleClose(masterId: master.pcId, reason: err.localizedDescription)
            case .cancelled:
                self.handleClose(masterId: master.pcId, reason: "Disconnected")
            default:
                break
            }
        }
        c.start(queue: queue)
    }

    public func disconnect() {
        lock.lock()
        stopped = true
        let c = conn
        conn = nil
        let m = activeMaster
        activeMaster = nil
        lock.unlock()
        c?.cancel()
        if let m {
            delegate?.peerClientDidDisconnectMaster(masterPcId: m.pcId, reason: "Stopped")
        }
    }

    public func sendInputFrame(_ payload: Data) {
        sendRawFrame(channel: .input, payload: payload)
    }

    public func sendControl(type: String, body: [String: Any], channel: BTLogicalChannel = .control, id: String? = UUID().uuidString.lowercased(), replyTo: String? = nil) {
        guard let payload = try? BTWireCodec.encodeMessage(type: type, body: body, id: id, replyTo: replyTo) else { return }
        sendRawFrame(channel: channel, payload: payload)
    }

    /// Claims a one-time pairing URI from a Windows or macOS BackThread Master over pinned TLS.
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
        guard let host = parsed.hosts.first, let nwPort = NWEndpoint.Port(rawValue: parsed.port) else {
            completion(.failure(NSError(domain: "BackThread.Pair", code: 2, userInfo: [NSLocalizedDescriptionKey: "No host in pairing URI"])))
            return
        }

        let q = DispatchQueue(label: "app.backthread.mac.pairclaim", qos: .userInitiated)
        let params = BTPinnedTlsFactory.makePinnedTlsParameters(expectedFingerprintHex: parsed.fingerprintHex, queue: q)
        let conn = NWConnection(host: NWEndpoint.Host(host), port: nwPort, using: params)
        let doneLock = NSLock()
        var finished = false
        let finish: (Result<BTMeshMasterProfile, Error>) -> Void = { res in
            doneLock.lock()
            let shouldRun = !finished
            finished = true
            doneLock.unlock()
            if shouldRun {
                conn.cancel()
                completion(res)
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
                    finish(.failure(BTWireError.invalidEnvelope))
                    return
                }
                conn.send(content: frame, completion: .contentProcessed { err in
                    if let err { finish(.failure(err)); return }
                    Self.readSingleFrame(conn) { res in
                        switch res {
                        case .failure(let e):
                            finish(.failure(e))
                        case .success(let f):
                            guard let msg = try? BTWireCodec.decodeMessage(f.payload) else {
                                finish(.failure(BTWireError.invalidEnvelope))
                                return
                            }
                            if msg.type != "pair.ok" {
                                let errText = (msg.body["error"] as? String) ?? "Master rejected pairing"
                                finish(.failure(NSError(domain: "BackThread.Pair", code: 3, userInfo: [NSLocalizedDescriptionKey: errText])))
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
                                finish(.failure(NSError(domain: "BackThread.Pair", code: 4, userInfo: [NSLocalizedDescriptionKey: "Invalid session key from Master"])))
                                return
                            }
                            finish(.success(BTMeshMasterProfile(
                                pcId: pcId, pcName: pcName, fingerprintHex: fp,
                                sessionKeyHex: keyHex, port: masterPort, hosts: hosts
                            )))
                        }
                    }
                })
            case .failed(let err):
                finish(.failure(err))
            default:
                break
            }
        }
        conn.start(queue: q)
    }

    private func beginMutualAuth(conn: NWConnection, master: BTMeshMasterProfile, host: String) {
        guard let keyData = BTAuth.dataFromHex(master.sessionKeyHex), keyData.count == 32 else {
            handleClose(masterId: master.pcId, reason: "Invalid session key")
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
                self.handleClose(masterId: master.pcId, reason: err.localizedDescription)
            case .success(let frame):
                guard frame.channel == .control,
                      let resp = try? BTWireCodec.decodeMessage(frame.payload),
                      resp.type == "auth.response",
                      let clientNonce = resp.body["clientNonce"] as? String,
                      let proof = resp.body["proof"] as? String,
                      BTAuth.isHex(clientNonce, byteCount: 32) else {
                    self.handleClose(masterId: master.pcId, reason: "Expected auth.response from Master")
                    return
                }
                let expected = BTAuth.proof(key: keyData, role: "host", serverNonce: serverNonce, clientNonce: clientNonce)
                guard BTAuth.constantTimeEqual(proof, expected) else {
                    self.handleClose(masterId: master.pcId, reason: "Master HMAC proof mismatch")
                    return
                }
                let agentProof = BTAuth.proof(key: keyData, role: "agent", serverNonce: serverNonce, clientNonce: clientNonce)
                self.sendControl(type: "auth.ok", body: ["proof": agentProof, "protocol": 1])
                self.delegate?.peerClientDidLog("Authenticated with Master \(master.pcName) (\(host):\(master.port))")
                self.readLoop(conn: conn, master: master, host: host)
            }
        }
    }

    private func readLoop(conn: NWConnection, master: BTMeshMasterProfile, host: String) {
        Self.readSingleFrame(conn) { [weak self] res in
            guard let self else { return }
            switch res {
            case .failure(let err):
                self.handleClose(masterId: master.pcId, reason: err.localizedDescription)
            case .success(let frame):
                self.handleFrame(frame, master: master, host: host)
                self.readLoop(conn: conn, master: master, host: host)
            }
        }
    }

    private func handleFrame(_ frame: BTWireFrame, master: BTMeshMasterProfile, host: String) {
        if frame.channel == .input {
            delegate?.peerClientDidReceiveInputFrame(masterPcId: master.pcId, payload: frame.payload)
            return
        }
        if frame.channel == .audio || frame.channel == .files {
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
                "capabilities": ["mesh-peer-v1", "kvm-v1", "file-drag-v1"]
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

        case "mesh.layout.sync", "kvm.release", "filedrag.offer", "filedrag.cancel":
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

    private func handleClose(masterId: String, reason: String) {
        lock.lock()
        let wasActive = !stopped && conn != nil
        conn?.cancel()
        conn = nil
        stopped = true
        lock.unlock()
        if wasActive {
            delegate?.peerClientDidDisconnectMaster(masterPcId: masterId, reason: reason)
        }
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
