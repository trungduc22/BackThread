import CryptoKit
import Foundation
import Network
import Security

public struct BTBulkDragItemManifest: Sendable, Codable, Equatable {
    public let index: Int
    public let name: String
    public let isDirectory: Bool
    public let size: Int64
    public let modifiedUnixMs: Int64

    public init(index: Int, name: String, isDirectory: Bool, size: Int64, modifiedUnixMs: Int64) {
        self.index = index
        self.name = name
        self.isDirectory = isDirectory
        self.size = size
        self.modifiedUnixMs = modifiedUnixMs
    }

    public func toDictionary() -> [String: Any] {
        [
            "index": index,
            "name": name,
            "isDirectory": isDirectory,
            "size": size,
            "modifiedUnixMs": modifiedUnixMs
        ]
    }
}

public struct BTBulkDragOfferManifest: Sendable, Codable, Equatable {
    public let transferId: String
    public let sourceNodeId: String
    public let targetNodeId: String
    public let bulkHost: String
    public let bulkPort: Int
    public let fingerprint: String
    public let mode: String // "speculative" | "promise"
    public let totalBytes: Int64
    public let items: [BTBulkDragItemManifest]

    public func toDictionary() -> [String: Any] {
        [
            "transferId": transferId,
            "sourceNodeId": sourceNodeId,
            "targetNodeId": targetNodeId,
            "bulkHost": bulkHost,
            "bulkPort": bulkPort,
            "fingerprint": fingerprint,
            "mode": mode,
            "totalBytes": totalBytes,
            "items": items.map { $0.toDictionary() }
        ]
    }

    public static func fromDictionary(_ dict: [String: Any]) -> BTBulkDragOfferManifest? {
        guard let transferId = dict["transferId"] as? String, !transferId.isEmpty,
              let rawItems = dict["items"] as? [[String: Any]] else {
            return nil
        }
        var items: [BTBulkDragItemManifest] = []
        for (idx, it) in rawItems.enumerated() {
            guard let name = it["name"] as? String else { continue }
            items.append(BTBulkDragItemManifest(
                index: (it["index"] as? NSNumber)?.intValue ?? idx,
                name: name,
                isDirectory: (it["isDirectory"] as? Bool) ?? false,
                size: (it["size"] as? NSNumber)?.int64Value ?? 0,
                modifiedUnixMs: (it["modifiedUnixMs"] as? NSNumber)?.int64Value ?? 0
            ))
        }
        guard !items.isEmpty else { return nil }
        return BTBulkDragOfferManifest(
            transferId: transferId,
            sourceNodeId: (dict["sourceNodeId"] as? String) ?? "",
            targetNodeId: (dict["targetNodeId"] as? String) ?? "",
            bulkHost: (dict["bulkHost"] as? String) ?? "",
            bulkPort: (dict["bulkPort"] as? NSNumber)?.intValue ?? 0,
            fingerprint: ((dict["fingerprint"] as? String) ?? "").lowercased(),
            mode: (dict["mode"] as? String) ?? "promise",
            totalBytes: (dict["totalBytes"] as? NSNumber)?.int64Value ?? 0,
            items: items
        )
    }
}

public enum BTBulkError: Error, LocalizedError {
    case invalidPath(String)
    case sha256Mismatch
    case malformedStream(String)
    case remoteError(String)
    case unexpectedEOF

    public var errorDescription: String? {
        switch self {
        case .invalidPath(let msg): return "Invalid bulk transfer path: \(msg)"
        case .sha256Mismatch: return "SHA-256 verification failed"
        case .malformedStream(let msg): return "Malformed bulk stream: \(msg)"
        case .remoteError(let msg): return "Remote bulk error: \(msg)"
        case .unexpectedEOF: return "Unexpected EOF in bulk stream"
        }
    }
}

/// Cross-OS path sanitizer matching Windows `BulkPathGuard` (blocks `..`, absolute paths, drive colons, Windows reserved names).
public enum BTBulkPathGuard {
    private static let windowsReserved: Set<String> = [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ]

    public static func sanitizeItemName(_ raw: String) throws -> String {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.count <= 240,
              !trimmed.contains("/"), !trimmed.contains("\\"), !trimmed.contains(":"), !trimmed.contains("\0") else {
            throw BTBulkError.invalidPath(raw)
        }
        try validateSegment(trimmed)
        return trimmed
    }

    public static func validateRelativePath(_ relative: String) throws -> String {
        guard !relative.isEmpty, relative.count <= 1024,
              !relative.hasPrefix("/"), !relative.hasPrefix("\\"),
              !relative.contains("\0"), !relative.contains(":") else {
            throw BTBulkError.invalidPath(relative)
        }
        let normalized = relative.replacingOccurrences(of: "\\", with: "/")
        let segments = normalized.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard !segments.isEmpty, segments.count <= 64 else {
            throw BTBulkError.invalidPath(relative)
        }
        for seg in segments {
            try validateSegment(seg)
        }
        return segments.joined(separator: "/")
    }

    public static func resolveUnderRoot(rootDirectory: URL, relativePath: String) throws -> URL {
        let safeRel = try validateRelativePath(relativePath)
        let rootStd = rootDirectory.resolvingSymlinksInPath().standardizedFileURL
        let combined = rootStd.appendingPathComponent(safeRel).standardizedFileURL
        let rootPrefix = rootStd.path.hasSuffix("/") ? rootStd.path : rootStd.path + "/"
        guard combined.path.hasPrefix(rootPrefix) else {
            throw BTBulkError.invalidPath(relativePath)
        }
        return combined
    }

    private static func validateSegment(_ seg: String) throws {
        guard !seg.isEmpty, seg != ".", seg != "..",
              !seg.hasSuffix("."), !seg.hasSuffix(" ") else {
            throw BTBulkError.invalidPath(seg)
        }
        for scalar in seg.unicodeScalars {
            if scalar.value < 0x20 || "<>\"|?*:".unicodeScalars.contains(scalar) {
                throw BTBulkError.invalidPath(seg)
            }
        }
        let stem = (seg.split(separator: ".").first.map(String.init) ?? seg).uppercased()
        if windowsReserved.contains(stem) {
            throw BTBulkError.invalidPath(seg)
        }
    }
}

/// Wire-compatible binary bulk stream codec matching `BackThread.Transport.BulkStreamProtocol`.
/// Streams files and directories on the fly (ZERO temp zip on disk!) with per-file and overall SHA-256 verification.
public enum BTBulkStreamProtocol {
    public static let speculativeThresholdBytes: Int64 = 25 * 1024 * 1024
    public static let chunkSize = 64 * 1024
    public static let maxChunkSize = 256 * 1024

    public static let kindData: UInt8 = 0x01
    public static let kindEnd: UInt8 = 0x02
    public static let kindError: UInt8 = 0x03
    public static let kindDirEntry: UInt8 = 0x10
    public static let kindFileEntryBegin: UInt8 = 0x11
    public static let kindFileEntryEnd: UInt8 = 0x12

    public static func classifyTransferMode(_ items: [BTBulkDragItemManifest]) -> String {
        guard !items.isEmpty else { return "promise" }
        var total: Int64 = 0
        for item in items {
            if item.isDirectory || item.size < 0 { return "promise" }
            total += item.size
            if total > speculativeThresholdBytes { return "promise" }
        }
        return "speculative"
    }

    public static func inspectLocalURLs(_ urls: [URL]) throws -> (items: [BTBulkDragItemManifest], totalBytes: Int64, mode: String) {
        let res = try inspectLocalURLsWithResolved(urls)
        return (res.items, res.totalBytes, res.mode)
    }

    public static func inspectLocalURLsWithResolved(_ urls: [URL]) throws -> (items: [BTBulkDragItemManifest], resolvedURLs: [URL], totalBytes: Int64, mode: String) {
        let fm = FileManager.default
        var items: [BTBulkDragItemManifest] = []
        var resolved: [URL] = []
        var total: Int64 = 0
        var idx = 0
        for url in urls {
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: url.path, isDirectory: &isDir) else { continue }
            let attrs = try fm.attributesOfItem(atPath: url.path)
            let size = isDir.boolValue ? Int64(0) : ((attrs[.size] as? NSNumber)?.int64Value ?? 0)
            let mtime = ((attrs[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0) * 1000.0
            let name = try BTBulkPathGuard.sanitizeItemName(url.lastPathComponent)
            total += size
            items.append(BTBulkDragItemManifest(index: idx, name: name, isDirectory: isDir.boolValue, size: size, modifiedUnixMs: Int64(mtime)))
            resolved.append(url)
            idx += 1
        }
        return (items, resolved, total, classifyTransferMode(items))
    }

    public static func encodePacket(kind: UInt8, payload: Data) throws -> Data {
        guard payload.count <= maxChunkSize else { throw BTBulkError.malformedStream("chunk too large") }
        var out = Data(capacity: 5 + payload.count)
        out.append(kind)
        var leLen = UInt32(payload.count).littleEndian
        withUnsafeBytes(of: &leLen) { out.append(contentsOf: $0) }
        out.append(payload)
        return out
    }

    /// Streams a regular file into packet callback (used both for NWConnection bulk sockets and deterministic unit tests).
    public static func streamFile(at sourceURL: URL, writePacket: (Data) throws -> Void) throws -> String {
        let handle = try FileHandle(forReadingFrom: sourceURL)
        defer { try? handle.close() }
        var sha = SHA256()
        while true {
            let chunk = try handle.read(upToCount: chunkSize) ?? Data()
            if chunk.isEmpty { break }
            sha.update(data: chunk)
            try writePacket(try encodePacket(kind: kindData, payload: chunk))
        }
        let digest = Data(sha.finalize())
        try writePacket(try encodePacket(kind: kindEnd, payload: digest))
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    /// Receives a regular file stream into `destinationURL` atomically, verifying SHA-256 and deleting partial file on error.
    public static func receiveFile(to destinationURL: URL, readPacket: () throws -> (UInt8, Data)) throws -> String {
        let fm = FileManager.default
        try fm.createDirectory(at: destinationURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        let tmpURL = destinationURL.appendingPathExtension("btpart-\(UUID().uuidString.prefix(8))")
        fm.createFile(atPath: tmpURL.path, contents: nil)
        do {
            let handle = try FileHandle(forWritingTo: tmpURL)
            var sha = SHA256()
            var finalDigest: Data?
            do {
                while true {
                    let (kind, payload) = try readPacket()
                    if kind == kindData {
                        sha.update(data: payload)
                        try handle.write(contentsOf: payload)
                    } else if kind == kindEnd {
                        guard payload.count == 32 else { throw BTBulkError.malformedStream("invalid SHA-256 length") }
                        let actual = Data(sha.finalize())
                        guard actual == payload else { throw BTBulkError.sha256Mismatch }
                        finalDigest = actual
                        break
                    } else if kind == kindError {
                        throw BTBulkError.remoteError(String(data: payload, encoding: .utf8) ?? "unknown error")
                    } else {
                        throw BTBulkError.malformedStream("unexpected kind \(kind)")
                    }
                }
                try handle.close()
            } catch {
                try? handle.close()
                throw error
            }
            guard let digest = finalDigest else { throw BTBulkError.unexpectedEOF }
            if fm.fileExists(atPath: destinationURL.path) {
                try fm.removeItem(at: destinationURL)
            }
            try fm.moveItem(at: tmpURL, to: destinationURL)
            return digest.map { String(format: "%02x", $0) }.joined()
        } catch {
            try? fm.removeItem(at: tmpURL)
            throw error
        }
    }

    /// Streams an entire directory tree on the fly (zero temp zip on disk!) skipping symlinks.
    public static func streamDirectory(at rootURL: URL, writePacket: (Data) throws -> Void) throws -> String {
        let fm = FileManager.default
        let stdRoot = rootURL.resolvingSymlinksInPath().standardizedFileURL
        var overallSha = SHA256()
        var stack: [URL] = [stdRoot]

        while let current = stack.popLast() {
            let entries = try fm.contentsOfDirectory(at: current, includingPropertiesForKeys: [.isDirectoryKey, .isSymbolicLinkKey, .fileSizeKey, .contentModificationDateKey], options: [])
                .sorted { $0.lastPathComponent < $1.lastPathComponent }

            var dirs: [URL] = []
            var files: [URL] = []
            for entry in entries {
                let values = try entry.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
                if values.isSymbolicLink == true { continue }
                if values.isDirectory == true { dirs.append(entry) } else { files.append(entry) }
            }

            for dir in dirs.reversed() {
                let rel = try relativePath(from: stdRoot, to: dir)
                let relData = Data(rel.utf8)
                var payload = Data(capacity: 4 + relData.count)
                var leLen = UInt32(relData.count).littleEndian
                withUnsafeBytes(of: &leLen) { payload.append(contentsOf: $0) }
                payload.append(relData)
                overallSha.update(data: payload)
                try writePacket(try encodePacket(kind: kindDirEntry, payload: payload))
                stack.append(dir)
            }

            for file in files {
                let rel = try relativePath(from: stdRoot, to: file)
                let relData = Data(rel.utf8)
                let vals = try file.resourceValues(forKeys: [.fileSizeKey, .contentModificationDateKey])
                let size = UInt64(max(0, vals.fileSize ?? 0))
                let mtimeMs = Int64(((vals.contentModificationDate?.timeIntervalSince1970) ?? 0) * 1000.0)

                var hdr = Data(capacity: 20 + relData.count)
                var leLen = UInt32(relData.count).littleEndian
                var leSize = size.littleEndian
                var leMtime = mtimeMs.littleEndian
                withUnsafeBytes(of: &leLen) { hdr.append(contentsOf: $0) }
                withUnsafeBytes(of: &leSize) { hdr.append(contentsOf: $0) }
                withUnsafeBytes(of: &leMtime) { hdr.append(contentsOf: $0) }
                hdr.append(relData)

                overallSha.update(data: hdr)
                try writePacket(try encodePacket(kind: kindFileEntryBegin, payload: hdr))

                var fileSha = SHA256()
                let fh = try FileHandle(forReadingFrom: file)
                defer { try? fh.close() }
                while true {
                    let chunk = try fh.read(upToCount: chunkSize) ?? Data()
                    if chunk.isEmpty { break }
                    fileSha.update(data: chunk)
                    overallSha.update(data: chunk)
                    try writePacket(try encodePacket(kind: kindData, payload: chunk))
                }
                let fDigest = Data(fileSha.finalize())
                overallSha.update(data: fDigest)
                try writePacket(try encodePacket(kind: kindFileEntryEnd, payload: fDigest))
            }
        }

        let overallDigest = Data(overallSha.finalize())
        try writePacket(try encodePacket(kind: kindEnd, payload: overallDigest))
        return overallDigest.map { String(format: "%02x", $0) }.joined()
    }

    /// Extracts a streaming directory archive directly to `destinationURL` (zero temp zip on disk!) with path guard & SHA-256 verification.
    public static func receiveDirectory(to destinationURL: URL, readPacket: () throws -> (UInt8, Data)) throws -> String {
        let fm = FileManager.default
        try fm.createDirectory(at: destinationURL, withIntermediateDirectories: true)

        var overallSha = SHA256()
        var activeHandle: FileHandle?
        var activeTmpURL: URL?
        var activeFinalURL: URL?
        var activeFileSha: SHA256?

        defer {
            try? activeHandle?.close()
            if let tmp = activeTmpURL { try? fm.removeItem(at: tmp) }
        }

        while true {
            let (kind, rawPayload) = try readPacket()
            let payload = Data(rawPayload)
            if kind == kindDirEntry {
                guard activeHandle == nil, payload.count >= 4 else { throw BTBulkError.malformedStream("dir entry") }
                let len = Int(readU32LE(payload, offset: 0))
                guard payload.count == 4 + len,
                      let rel = String(data: payload.subdata(in: 4..<(4 + len)), encoding: .utf8) else {
                    throw BTBulkError.malformedStream("dir name")
                }
                let dirURL = try BTBulkPathGuard.resolveUnderRoot(rootDirectory: destinationURL, relativePath: rel)
                try fm.createDirectory(at: dirURL, withIntermediateDirectories: true)
                overallSha.update(data: payload)
            } else if kind == kindFileEntryBegin {
                guard activeHandle == nil, payload.count >= 20 else { throw BTBulkError.malformedStream("file begin") }
                let len = Int(readU32LE(payload, offset: 0))
                guard payload.count == 20 + len,
                      let rel = String(data: payload.subdata(in: 20..<(20 + len)), encoding: .utf8) else {
                    throw BTBulkError.malformedStream("file name")
                }
                let finalURL = try BTBulkPathGuard.resolveUnderRoot(rootDirectory: destinationURL, relativePath: rel)
                try fm.createDirectory(at: finalURL.deletingLastPathComponent(), withIntermediateDirectories: true)
                let tmpURL = finalURL.appendingPathExtension("btpart-\(UUID().uuidString.prefix(8))")
                fm.createFile(atPath: tmpURL.path, contents: nil)
                activeHandle = try FileHandle(forWritingTo: tmpURL)
                activeTmpURL = tmpURL
                activeFinalURL = finalURL
                activeFileSha = SHA256()
                overallSha.update(data: payload)
            } else if kind == kindData {
                guard let fh = activeHandle, var fSha = activeFileSha else {
                    throw BTBulkError.malformedStream("data outside file")
                }
                fSha.update(data: payload)
                activeFileSha = fSha
                overallSha.update(data: payload)
                try fh.write(contentsOf: payload)
            } else if kind == kindFileEntryEnd {
                guard let fh = activeHandle, let tmpURL = activeTmpURL, let finalURL = activeFinalURL,
                      let fSha = activeFileSha, payload.count == 32 else {
                    throw BTBulkError.malformedStream("file end")
                }
                try fh.close()
                activeHandle = nil
                let actual = Data(fSha.finalize())
                activeFileSha = nil
                guard actual == payload else {
                    try? fm.removeItem(at: tmpURL)
                    activeTmpURL = nil
                    throw BTBulkError.sha256Mismatch
                }
                overallSha.update(data: payload)
                if fm.fileExists(atPath: finalURL.path) { try fm.removeItem(at: finalURL) }
                try fm.moveItem(at: tmpURL, to: finalURL)
                activeTmpURL = nil
                activeFinalURL = nil
            } else if kind == kindEnd {
                guard activeHandle == nil, payload.count == 32 else {
                    throw BTBulkError.malformedStream("incomplete dir stream")
                }
                let actual = Data(overallSha.finalize())
                guard actual == payload else { throw BTBulkError.sha256Mismatch }
                return actual.map { String(format: "%02x", $0) }.joined()
            } else if kind == kindError {
                throw BTBulkError.remoteError(String(data: payload, encoding: .utf8) ?? "remote error")
            } else {
                throw BTBulkError.malformedStream("unknown kind \(kind)")
            }
        }
    }

    private static func relativePath(from root: URL, to item: URL) throws -> String {
        let rootResolved = root.resolvingSymlinksInPath().standardizedFileURL.path
        let rootPath = rootResolved.hasSuffix("/") ? rootResolved : rootResolved + "/"
        let itemPath = item.resolvingSymlinksInPath().standardizedFileURL.path
        guard itemPath.hasPrefix(rootPath) else { throw BTBulkError.invalidPath(itemPath) }
        return try BTBulkPathGuard.validateRelativePath(String(itemPath.dropFirst(rootPath.count)))
    }

    private static func readU32LE(_ data: Data, offset: Int) -> UInt32 {
        let i = data.startIndex + offset
        return UInt32(data[i])
            | (UInt32(data[i + 1]) << 8)
            | (UInt32(data[i + 2]) << 16)
            | (UInt32(data[i + 3]) << 24)
    }
}

/// Dedicated QoS-isolated pinned-TLS Bulk Server on `controlPort + 1` reusing `BTHostIdentity`.
public final class BTBulkTlsServer: @unchecked Sendable {
    private struct OfferedTransfer {
        let transferId: String
        let urls: [URL]
        let items: [BTBulkDragItemManifest]
        let expiresAt: Date
    }

    public let identity: BTHostIdentity
    public let port: UInt16
    /// Optional per-device session key resolver so a macOS Peer can authenticate Bulk TLS pull requests
    /// from its paired Master (using the Master's 32-byte key) as well as local Master clients.
    public var sessionKeyResolver: (@Sendable (String?) -> Data?)?
    public var onIncomingPush: (@Sendable (_ transferId: String, _ itemIndex: Int, _ isDirectory: Bool, _ readPacket: () throws -> (UInt8, Data)) throws -> Void)?
    public var onLog: (@Sendable (String) -> Void)?

    private let queue = DispatchQueue(label: "app.backthread.mac.bulk.server", qos: .utility)
    private let lock = NSLock()
    private var listener: NWListener?
    private var offers: [String: OfferedTransfer] = [:]

    public var boundPort: UInt16 {
        lock.lock()
        let p = listener?.port?.rawValue ?? port
        lock.unlock()
        return p
    }

    public init(identity: BTHostIdentity, controlPort: UInt16 = 23453) {
        self.identity = identity
        self.port = controlPort == 0 ? 0 : (controlPort &+ 1)
    }

    public func start() throws {
        lock.lock()
        if listener != nil { lock.unlock(); return }
        lock.unlock()

        guard let secIdentity = sec_identity_create(identity.secIdentity) else {
            throw NSError(domain: "BackThread.BulkTLS", code: 1)
        }
        let tls = NWProtocolTLS.Options()
        sec_protocol_options_set_local_identity(tls.securityProtocolOptions, secIdentity)
        sec_protocol_options_set_min_tls_protocol_version(tls.securityProtocolOptions, .TLSv12)
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        let params = NWParameters(tls: tls, tcp: tcp)
        params.allowLocalEndpointReuse = true

        let l: NWListener
        if port == 0 {
            l = try NWListener(using: params, on: .any)
        } else {
            guard let nwPort = NWEndpoint.Port(rawValue: port) else {
                throw NSError(domain: "BackThread.BulkTLS", code: 2)
            }
            l = try NWListener(using: params, on: nwPort)
        }
        let readySem = DispatchSemaphore(value: 0)
        final class StartGate: @unchecked Sendable {
            let lock = NSLock()
            var done = false
            var err: Error?
            func finish(_ e: Error?) -> Bool {
                lock.lock()
                defer { lock.unlock() }
                if done { return false }
                done = true
                err = e
                return true
            }
        }
        let gate = StartGate()
        l.stateUpdateHandler = { state in
            switch state {
            case .ready:
                if gate.finish(nil) { readySem.signal() }
            case .failed(let err):
                if gate.finish(err) { readySem.signal() }
            default:
                break
            }
        }
        l.newConnectionHandler = { [weak self] conn in
            self?.handleConnection(conn)
        }
        lock.lock()
        listener = l
        lock.unlock()
        l.start(queue: queue)
        _ = readySem.wait(timeout: .now() + 3.0)
        if let startErr = gate.err {
            stop()
            throw startErr
        }
        onLog?("Bulk TLS server listening on :\(boundPort)")
    }

    public func stop() {
        lock.lock()
        let l = listener
        listener = nil
        offers.removeAll()
        lock.unlock()
        l?.cancel()
    }

    public func registerOffer(
        transferId: String,
        sourceNodeId: String,
        targetNodeId: String,
        bulkHost: String,
        urls: [URL]
    ) throws -> BTBulkDragOfferManifest {
        let inspected = try BTBulkStreamProtocol.inspectLocalURLsWithResolved(urls)
        let offer = OfferedTransfer(
            transferId: transferId,
            urls: inspected.resolvedURLs,
            items: inspected.items,
            expiresAt: Date().addingTimeInterval(15 * 60)
        )
        lock.lock()
        offers = offers.filter { $0.value.expiresAt > Date() }
        offers[transferId] = offer
        lock.unlock()

        return BTBulkDragOfferManifest(
            transferId: transferId,
            sourceNodeId: sourceNodeId,
            targetNodeId: targetNodeId,
            bulkHost: bulkHost,
            bulkPort: Int(boundPort),
            fingerprint: identity.fingerprintHex,
            mode: inspected.mode,
            totalBytes: inspected.totalBytes,
            items: inspected.items
        )
    }

    public func cancelOffer(_ transferId: String) {
        lock.lock()
        offers.removeValue(forKey: transferId)
        lock.unlock()
    }

    private func handleConnection(_ conn: NWConnection) {
        conn.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            if case .ready = state {
                DispatchQueue.global(qos: .utility).async {
                    self.serveBlocking(conn)
                }
            } else if case .failed = state {
                conn.cancel()
            }
        }
        conn.start(queue: queue)
    }

    private func serveBlocking(_ conn: NWConnection) {
        defer { conn.cancel() }
        do {
            // 1. Mutual BTH1 HMAC-SHA256 auth (resolve per-device key for Peer <-> Master symmetry)
            let authFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
            let challenge = try BTWireCodec.decodeMessage(authFrame.payload)
            guard authFrame.channel == .control, challenge.type == "auth.challenge",
                  let serverNonce = challenge.body["serverNonce"] as? String,
                  BTAuth.isHex(serverNonce, byteCount: 32) else {
                return
            }
            let remoteDeviceId = challenge.body["deviceId"] as? String
            let resolvedKey = sessionKeyResolver?(remoteDeviceId)
            let authKey = (resolvedKey != nil && resolvedKey!.count == 32) ? resolvedKey! : identity.sessionKey

            let clientNonce = BTAuth.randomHex32Bytes()
            let hostProof = BTAuth.proof(key: authKey, role: "host", serverNonce: serverNonce, clientNonce: clientNonce)
            try BTBulkConnectionIO.writeWireMessageSync(conn, type: "auth.response", body: [
                "clientNonce": clientNonce,
                "proof": hostProof
            ])
            let okFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
            let okMsg = try BTWireCodec.decodeMessage(okFrame.payload)
            guard okMsg.type == "auth.ok", let agentProof = okMsg.body["proof"] as? String else { return }
            let expected = BTAuth.proof(key: authKey, role: "agent", serverNonce: serverNonce, clientNonce: clientNonce)
            guard BTAuth.constantTimeEqual(agentProof, expected) else { return }

            // 2. Bulk pull or push request
            let reqFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
            let req = try BTWireCodec.decodeMessage(reqFrame.payload)
            guard let transferId = req.body["transferId"] as? String else {
                try BTBulkConnectionIO.writeWireMessageSync(conn, type: "error", body: ["error": "Unsupported bulk command"], replyTo: req.id)
                return
            }
            let itemIndex = (req.body["itemIndex"] as? NSNumber)?.intValue ?? 0

            if req.type == "bulk.push" {
                guard let pushHandler = onIncomingPush else {
                    try BTBulkConnectionIO.writeWireMessageSync(conn, type: "error", body: ["error": "Bulk push handler not enabled"], replyTo: req.id)
                    return
                }
                let isDirectory = (req.body["isDirectory"] as? Bool) ?? false
                try BTBulkConnectionIO.writeWireMessageSync(conn, type: "bulk.ready", body: [
                    "transferId": transferId,
                    "itemIndex": itemIndex
                ], replyTo: req.id)
                try pushHandler(transferId, itemIndex, isDirectory, BTBulkConnectionIO.makePacketReader(conn))
                BTBulkConnectionIO.closeGracefullySync(conn)
                return
            }

            guard req.type == "bulk.pull" else {
                try BTBulkConnectionIO.writeWireMessageSync(conn, type: "error", body: ["error": "Unsupported bulk command"], replyTo: req.id)
                return
            }

            lock.lock()
            let offer = offers[transferId]
            lock.unlock()
            guard let offer, itemIndex >= 0, itemIndex < offer.items.count, itemIndex < offer.urls.count else {
                try BTBulkConnectionIO.writeWireMessageSync(conn, type: "error", body: ["error": "Unknown or expired offer"], replyTo: req.id)
                return
            }

            let item = offer.items[itemIndex]
            let url = offer.urls[itemIndex]
            try BTBulkConnectionIO.writeWireMessageSync(conn, type: "bulk.ready", body: [
                "transferId": transferId,
                "itemIndex": itemIndex,
                "name": item.name,
                "isDirectory": item.isDirectory,
                "size": item.size
            ], replyTo: req.id)

            do {
                if item.isDirectory {
                    _ = try BTBulkStreamProtocol.streamDirectory(at: url) { pkt in
                        try BTBulkConnectionIO.writeRawSync(conn, pkt)
                    }
                } else {
                    _ = try BTBulkStreamProtocol.streamFile(at: url) { pkt in
                        try BTBulkConnectionIO.writeRawSync(conn, pkt)
                    }
                }
                BTBulkConnectionIO.closeGracefullySync(conn)
            } catch {
                if let errPkt = try? BTBulkStreamProtocol.encodePacket(kind: BTBulkStreamProtocol.kindError, payload: Data(error.localizedDescription.utf8)) {
                    try? BTBulkConnectionIO.writeRawSync(conn, errPkt)
                }
                throw error
            }
        } catch {
            onLog?("Bulk TLS serve error: \(error.localizedDescription)")
        }
    }
}

public enum BTBulkTlsClient {
    private static func connectAndAuthenticate(
        host: String,
        bulkPort: UInt16,
        expectedFingerprintHex: String,
        sessionKey: Data,
        deviceId: String,
        deviceName: String,
        queueLabel: String
    ) throws -> NWConnection {
        let q = DispatchQueue(label: queueLabel, qos: .utility)
        guard let nwPort = NWEndpoint.Port(rawValue: bulkPort) else {
            throw BTBulkError.malformedStream("invalid port")
        }
        let params = BTPinnedTlsFactory.makePinnedTlsParameters(expectedFingerprintHex: expectedFingerprintHex, queue: q)
        let conn = NWConnection(host: NWEndpoint.Host(host), port: nwPort, using: params)

        let readySem = DispatchSemaphore(value: 0)
        var connectErr: Error?
        conn.stateUpdateHandler = { state in
            switch state {
            case .ready:
                readySem.signal()
            case .failed(let err):
                connectErr = err
                readySem.signal()
            default:
                break
            }
        }
        conn.start(queue: q)
        if readySem.wait(timeout: .now() + 10) == .timedOut {
            conn.cancel()
            throw BTBulkError.remoteError("Bulk TLS connect timeout")
        }
        if let connectErr {
            conn.cancel()
            throw connectErr
        }

        let serverNonce = BTAuth.randomHex32Bytes()
        try BTBulkConnectionIO.writeWireMessageSync(conn, type: "auth.challenge", body: [
            "serverNonce": serverNonce,
            "deviceId": deviceId,
            "deviceName": deviceName,
            "deviceKind": "macos"
        ])
        let respFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
        let resp = try BTWireCodec.decodeMessage(respFrame.payload)
        guard resp.type == "auth.response",
              let clientNonce = resp.body["clientNonce"] as? String,
              let proof = resp.body["proof"] as? String else {
            conn.cancel()
            throw BTBulkError.remoteError("Bulk auth failed")
        }
        let expected = BTAuth.proof(key: sessionKey, role: "host", serverNonce: serverNonce, clientNonce: clientNonce)
        guard BTAuth.constantTimeEqual(proof, expected) else {
            conn.cancel()
            throw BTBulkError.remoteError("Bulk host proof mismatch")
        }
        let agentProof = BTAuth.proof(key: sessionKey, role: "agent", serverNonce: serverNonce, clientNonce: clientNonce)
        try BTBulkConnectionIO.writeWireMessageSync(conn, type: "auth.ok", body: ["proof": agentProof, "protocol": 1])
        return conn
    }

    public static func pullItemSync(
        host: String,
        bulkPort: UInt16,
        expectedFingerprintHex: String,
        sessionKey: Data,
        deviceId: String,
        deviceName: String,
        transferId: String,
        itemIndex: Int,
        isDirectory: Bool,
        destinationURL: URL
    ) throws -> String {
        let conn = try connectAndAuthenticate(
            host: host, bulkPort: bulkPort, expectedFingerprintHex: expectedFingerprintHex,
            sessionKey: sessionKey, deviceId: deviceId, deviceName: deviceName,
            queueLabel: "app.backthread.mac.bulk.client"
        )
        defer { conn.cancel() }

        try BTBulkConnectionIO.writeWireMessageSync(conn, type: "bulk.pull", body: [
            "transferId": transferId,
            "itemIndex": itemIndex
        ], id: UUID().uuidString.lowercased())

        let replyFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
        let reply = try BTWireCodec.decodeMessage(replyFrame.payload)
        guard reply.type == "bulk.ready" else {
            let msg = (reply.body["error"] as? String) ?? "Bulk pull rejected"
            throw BTBulkError.remoteError(msg)
        }

        let readPacket = BTBulkConnectionIO.makePacketReader(conn)
        return isDirectory
            ? try BTBulkStreamProtocol.receiveDirectory(to: destinationURL, readPacket: readPacket)
            : try BTBulkStreamProtocol.receiveFile(to: destinationURL, readPacket: readPacket)
    }

    public static func pushItemSync(
        host: String,
        bulkPort: UInt16,
        expectedFingerprintHex: String,
        sessionKey: Data,
        deviceId: String,
        deviceName: String,
        transferId: String,
        itemIndex: Int,
        isDirectory: Bool,
        sourceURL: URL
    ) throws -> String {
        let conn = try connectAndAuthenticate(
            host: host, bulkPort: bulkPort, expectedFingerprintHex: expectedFingerprintHex,
            sessionKey: sessionKey, deviceId: deviceId, deviceName: deviceName,
            queueLabel: "app.backthread.mac.bulk.client.push"
        )
        defer { conn.cancel() }

        try BTBulkConnectionIO.writeWireMessageSync(conn, type: "bulk.push", body: [
            "transferId": transferId,
            "itemIndex": itemIndex,
            "isDirectory": isDirectory
        ], id: UUID().uuidString.lowercased())

        let replyFrame = try BTBulkConnectionIO.readWireFrameSync(conn)
        let reply = try BTWireCodec.decodeMessage(replyFrame.payload)
        guard reply.type == "bulk.ready" else {
            let msg = (reply.body["error"] as? String) ?? "Bulk push rejected"
            throw BTBulkError.remoteError(msg)
        }

        let sha = isDirectory
            ? try BTBulkStreamProtocol.streamDirectory(at: sourceURL) { pkt in
                try BTBulkConnectionIO.writeRawSync(conn, pkt)
            }
            : try BTBulkStreamProtocol.streamFile(at: sourceURL) { pkt in
                try BTBulkConnectionIO.writeRawSync(conn, pkt)
            }
        BTBulkConnectionIO.closeGracefullySync(conn)
        return sha
    }
}

private enum BTBulkConnectionIO {
    private static let ioTimeoutSeconds: TimeInterval = 30.0

    static func makePacketReader(_ conn: NWConnection) -> () throws -> (UInt8, Data) {
        {
            let hdr = try readExactSync(conn, length: 5)
            let kind = hdr[0]
            let len = Int(UInt32(hdr[1]) | (UInt32(hdr[2]) << 8) | (UInt32(hdr[3]) << 16) | (UInt32(hdr[4]) << 24))
            guard len <= BTBulkStreamProtocol.maxChunkSize else {
                throw BTBulkError.malformedStream("chunk too large")
            }
            let payload = len == 0 ? Data() : try readExactSync(conn, length: len)
            return (kind, payload)
        }
    }

    static func writeRawSync(_ conn: NWConnection, _ data: Data) throws {
        let sem = DispatchSemaphore(value: 0)
        var sendErr: Error?
        conn.send(content: data, completion: .contentProcessed { err in
            sendErr = err
            sem.signal()
        })
        if sem.wait(timeout: .now() + ioTimeoutSeconds) == .timedOut {
            throw BTBulkError.remoteError("Bulk TLS write timeout")
        }
        if let sendErr { throw sendErr }
    }

    static func closeGracefullySync(_ conn: NWConnection) {
        let sem = DispatchSemaphore(value: 0)
        conn.send(content: nil, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in
            sem.signal()
        })
        _ = sem.wait(timeout: .now() + 2.0)
    }

    static func writeWireMessageSync(_ conn: NWConnection, type: String, body: [String: Any], id: String? = nil, replyTo: String? = nil) throws {
        let payload = try BTWireCodec.encodeMessage(type: type, body: body, id: id, replyTo: replyTo)
        let frame = try BTWireCodec.encodeFrame(BTWireFrame(channel: .control, sequence: 1, payload: payload))
        try writeRawSync(conn, frame)
    }

    static func readWireFrameSync(_ conn: NWConnection) throws -> BTWireFrame {
        let hdrData = try readExactSync(conn, length: BTWireCodec.headerSize)
        let hdr = try BTWireCodec.decodeHeader(hdrData)
        guard let ch = BTLogicalChannel(rawValue: hdr.channel) else { throw BTWireError.invalidHeader }
        let len = Int(hdr.length)
        let payload = len == 0 ? Data() : try readExactSync(conn, length: len)
        return BTWireFrame(channel: ch, sequence: hdr.sequence, timestamp: hdr.timestamp, payload: payload)
    }

    static func readExactSync(_ conn: NWConnection, length: Int) throws -> Data {
        var acc = Data(capacity: length)
        while acc.count < length {
            let sem = DispatchSemaphore(value: 0)
            var chunk: Data?
            var completed = false
            var recvErr: Error?
            conn.receive(minimumIncompleteLength: 1, maximumLength: length - acc.count) { data, _, isComplete, err in
                chunk = data
                completed = isComplete
                recvErr = err
                sem.signal()
            }
            if sem.wait(timeout: .now() + ioTimeoutSeconds) == .timedOut {
                throw BTBulkError.remoteError("Bulk TLS read timeout")
            }
            if let recvErr { throw recvErr }
            if let chunk, !chunk.isEmpty { acc.append(chunk) }
            if acc.count < length && completed { throw BTBulkError.unexpectedEOF }
        }
        return acc
    }
}
