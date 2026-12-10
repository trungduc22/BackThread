import AppKit
import CBTWire
import CryptoKit
import Darwin
import Foundation
import ImageIO
import UniformTypeIdentifiers

public enum BTPortalWireCodec {
    public static let headerSize = Int(BT_PORTAL_HEADER_SIZE)

    public static func encodePacket(
        portalId: UInt16,
        width: UInt16,
        height: UInt16,
        flags: UInt16,
        seq: UInt32,
        jpegPayload: Data
    ) -> Data? {
        guard !jpegPayload.isEmpty, width > 0, height > 0 else { return nil }
        var hdr = BTPortalFrameHeader(
            portal_id: portalId,
            width: width,
            height: height,
            flags: flags,
            seq: seq
        )
        var out = Data(count: headerSize + jpegPayload.count)
        let ok = out.withUnsafeMutableBytes { raw -> Int32 in
            guard let base = raw.bindMemory(to: UInt8.self).baseAddress else { return -1 }
            return bt_portal_encode_header(base, headerSize, &hdr)
        }
        guard ok == 0 else { return nil }
        out.replaceSubrange(headerSize..<(headerSize + jpegPayload.count), with: jpegPayload)
        return out
    }

    public static func decodePacket(_ data: Data) -> (header: BTPortalFrameHeader, jpeg: Data)? {
        var hdr = BTPortalFrameHeader()
        var jpegPtr: UnsafePointer<UInt8>?
        var jpegLen: Int = 0
        let rc = data.withUnsafeBytes { raw -> Int32 in
            guard let base = raw.bindMemory(to: UInt8.self).baseAddress else { return -1 }
            return bt_portal_validate_packet(base, data.count, &hdr, &jpegPtr, &jpegLen)
        }
        guard rc == 0, jpegLen > 0, data.count >= headerSize + jpegLen else { return nil }
        return (hdr, data.subdata(in: headerSize..<(headerSize + jpegLen)))
    }
}

public struct BTPortalWindowInfo: Identifiable, Sendable {
    public var id: String { windowId }
    public let windowId: String
    public let cgWindowId: UInt32
    public let title: String
    public let ownerName: String
    public let width: Int
    public let height: Int
    public let isOccluded: Bool
}

public enum BTMacWindowPortalCapture {
    public static func listCapturableWindows(limit: Int = 24) -> [BTPortalWindowInfo] {
        let options: CGWindowListOption = [.optionAll, .excludeDesktopElements]
        guard let list = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] else {
            return []
        }
        let selfPid = ProcessInfo.processInfo.processIdentifier
        let frontPid = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? -1
        var out: [BTPortalWindowInfo] = []

        for item in list {
            if out.count >= limit { break }
            let layer = (item[kCGWindowLayer as String] as? NSNumber)?.intValue ?? -1
            if layer != 0 { continue }
            let ownerPid = (item[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value ?? 0
            if ownerPid == selfPid || ownerPid <= 0 { continue }
            guard let wid = (item[kCGWindowNumber as String] as? NSNumber)?.uint32Value, wid != 0 else { continue }
            let bounds = item[kCGWindowBounds as String] as? [String: Any]
            let w = (bounds?["Width"] as? NSNumber)?.intValue ?? 0
            let h = (bounds?["Height"] as? NSNumber)?.intValue ?? 0
            if w < 160 || h < 120 { continue }

            let ownerName = (item[kCGWindowOwnerName as String] as? String) ?? "App"
            let rawTitle = (item[kCGWindowName as String] as? String) ?? ""
            let title = rawTitle.isEmpty ? ownerName : rawTitle
            out.append(BTPortalWindowInfo(
                windowId: "\(wid)",
                cgWindowId: wid,
                title: title.count > 96 ? String(title.prefix(96)) + "…" : title,
                ownerName: ownerName,
                width: w,
                height: h,
                isOccluded: ownerPid != frontPid
            ))
        }
        return out
    }

    public static func capturePortalPacket(
        windowIdString: String,
        portalId: UInt16,
        seq: UInt32,
        forceKeyframe: Bool,
        lastHash: inout UInt64,
        maxWidth: Int = 640,
        maxHeight: Int = 480,
        quality: Double = 0.72
    ) -> Data? {
        guard let wid = UInt32(windowIdString), wid != 0 else { return nil }
        guard let cgImg = CGWindowListCreateImage(
            .null,
            .optionIncludingWindow,
            CGWindowID(wid),
            [.boundsIgnoreFraming, .bestResolution]
        ) else { return nil }

        let srcW = cgImg.width
        let srcH = cgImg.height
        guard srcW >= 64, srcH >= 64 else { return nil }

        let scale = min(1.0, min(Double(maxWidth) / Double(srcW), Double(maxHeight) / Double(srcH)))
        let dstW = max(32, Int((Double(srcW) * scale).rounded()) & ~1)
        let dstH = max(32, Int((Double(srcH) * scale).rounded()) & ~1)

        let cs = CGColorSpaceCreateDeviceRGB()
        guard let ctx = CGContext(
            data: nil,
            width: dstW,
            height: dstH,
            bitsPerComponent: 8,
            bytesPerRow: dstW * 4,
            space: cs,
            bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue
        ) else { return nil }

        ctx.interpolationQuality = .medium
        ctx.draw(cgImg, in: CGRect(x: 0, y: 0, width: dstW, height: dstH))
        guard let scaled = ctx.makeImage() else { return nil }

        if let rawPtr = ctx.data {
            let fp = compute64PointHash(rawPtr.assumingMemoryBound(to: UInt8.self), w: dstW, h: dstH, stride: dstW * 4)
            if !forceKeyframe && fp == lastHash {
                return nil
            }
            lastHash = fp
        }

        let jpeg = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(jpeg, UTType.jpeg.identifier as CFString, 1, nil) else {
            return nil
        }
        let props: [CFString: Any] = [kCGImageDestinationLossyCompressionQuality: quality]
        CGImageDestinationAddImage(dest, scaled, props as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { return nil }

        let flags = UInt16(BT_PORTAL_FLAG_JPEG) | (forceKeyframe ? UInt16(BT_PORTAL_FLAG_KEYFRAME) : 0)
        return BTPortalWireCodec.encodePacket(
            portalId: portalId,
            width: UInt16(dstW),
            height: UInt16(dstH),
            flags: flags,
            seq: seq,
            jpegPayload: jpeg as Data
        )
    }

    private static func compute64PointHash(_ bgra: UnsafePointer<UInt8>, w: Int, h: Int, stride: Int) -> UInt64 {
        var hash: UInt64 = 14695981039346656037
        for gy in 0..<8 {
            let sy = min(h - 1, (gy * h) / 8 + h / 16)
            let rowOff = sy * stride
            for gx in 0..<8 {
                let sx = min(w - 1, (gx * w) / 8 + w / 16)
                let p = rowOff + sx * 4
                hash ^= UInt64(bgra[p]); hash &*= 1099511628211
                hash ^= UInt64(bgra[p + 1]); hash &*= 1099511628211
                hash ^= UInt64(bgra[p + 2]); hash &*= 1099511628211
            }
        }
        return hash
    }
}

/// Lightweight POSIX loopback HTTP/1.1 API (`127.0.0.1:23456`) matching Windows `LocalSurfaceApiServer`
/// so plugins (e.g. BackThreadMC Fabric mod) work identically on macOS and Windows.
public final class BTLocalSurfaceApiServer: @unchecked Sendable {
    public static let defaultPort: UInt16 = 23456
    private static let maxBodyBytes = 512 * 1024

    public let tokenPath: URL
    public private(set) var boundPort: UInt16 = 0
    public var onSurfaceDocument: (@Sendable ([String: Any]) -> Void)?
    public var onLog: (@Sendable (String) -> Void)?

    private let tokenBytes: Data
    private let preferredPort: UInt16
    private let lock = NSLock()
    private var serverFd: Int32 = -1
    private var stopped = false
    private var eventSeq: Int64 = 0
    private var eventRing: [(seq: Int64, event: [String: Any])] = []
    private let clientQueue = DispatchQueue(label: "app.backthread.mac.surfaceapi", attributes: .concurrent)

    public init(supportDirectory: URL? = nil, preferredPort: UInt16 = defaultPort) {
        let dir = supportDirectory ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
            .appendingPathComponent("BackThread", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        self.tokenPath = dir.appendingPathComponent("surface-token.txt")
        self.preferredPort = preferredPort
        let tok = Self.loadOrCreateToken(at: self.tokenPath)
        self.tokenBytes = Data(tok.utf8)
    }

    public func readToken() -> String {
        String(data: tokenBytes, encoding: .utf8) ?? ""
    }

    public func start() {
        lock.lock()
        if serverFd >= 0 {
            lock.unlock()
            return
        }
        stopped = false
        lock.unlock()

        let candidates: [UInt16] = preferredPort > 0 ? [preferredPort, 0] : [0]
        var fd: Int32 = -1
        var actualPort: UInt16 = 0

        for cand in candidates {
            let s = Darwin.socket(AF_INET, SOCK_STREAM, 0)
            if s < 0 { continue }
            var reuse: Int32 = 1
            setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &reuse, socklen_t(MemoryLayout<Int32>.size))

            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = cand.bigEndian
            addr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))

            let bound = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
            if bound == 0 && Darwin.listen(s, 16) == 0 {
                var outAddr = sockaddr_in()
                var outLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                _ = withUnsafeMutablePointer(to: &outAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        getsockname(s, $0, &outLen)
                    }
                }
                fd = s
                actualPort = UInt16(bigEndian: outAddr.sin_port)
                break
            } else {
                Darwin.close(s)
            }
        }

        guard fd >= 0 else {
            onLog?("Local Surface API could not bind 127.0.0.1")
            return
        }

        lock.lock()
        serverFd = fd
        boundPort = actualPort
        lock.unlock()
        onLog?("Local Companion Surface API listening on http://127.0.0.1:\(actualPort)/")

        Thread.detachNewThread { [weak self] in
            self?.acceptLoop(fd: fd)
        }
    }

    public func stop() {
        lock.lock()
        stopped = true
        let fd = serverFd
        serverFd = -1
        boundPort = 0
        lock.unlock()
        if fd >= 0 {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }

    public func enqueueEvent(_ event: [String: Any]) {
        lock.lock()
        eventSeq += 1
        eventRing.append((eventSeq, event))
        if eventRing.count > 256 {
            eventRing.removeFirst(eventRing.count - 256)
        }
        lock.unlock()
    }

    private func acceptLoop(fd: Int32) {
        while true {
            lock.lock()
            let shouldStop = stopped
            lock.unlock()
            if shouldStop { break }

            var clientAddr = sockaddr_in()
            var clientLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let clientFd = withUnsafeMutablePointer(to: &clientAddr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.accept(fd, $0, &clientLen)
                }
            }
            if clientFd < 0 { break }
            clientQueue.async { [weak self] in
                self?.handleClient(fd: clientFd)
            }
        }
    }

    private func handleClient(fd: Int32) {
        defer { Darwin.close(fd) }
        var buf = Data()
        var chunk = [UInt8](repeating: 0, count: 4096)
        let sep = Data("\r\n\r\n".utf8)
        var headerEndRange: Range<Data.Index>?

        while buf.count < 16384 {
            let n = Darwin.read(fd, &chunk, chunk.count)
            if n <= 0 { return }
            buf.append(contentsOf: chunk[0..<n])
            if let r = buf.range(of: sep) {
                headerEndRange = r
                break
            }
        }
        guard let hdrEnd = headerEndRange else { return }
        guard let hdrStr = String(data: buf.subdata(in: 0..<hdrEnd.lowerBound), encoding: .utf8) else { return }

        let lines = hdrStr.components(separatedBy: "\r\n")
        guard let reqLine = lines.first else { return }
        let parts = reqLine.split(separator: " ", maxSplits: 2)
        guard parts.count >= 2 else { return }
        let method = String(parts[0]).uppercased()
        let fullTarget = String(parts[1])
        let targetParts = fullTarget.split(separator: "?", maxSplits: 1)
        let path = String(targetParts[0])
        let query = targetParts.count > 1 ? String(targetParts[1]) : ""

        var headers: [String: String] = [:]
        for line in lines.dropFirst() {
            if let idx = line.firstIndex(of: ":") {
                let k = line[..<idx].trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                let v = line[line.index(after: idx)...].trimmingCharacters(in: .whitespacesAndNewlines)
                headers[k] = v
            }
        }

        let contentLength = min(Self.maxBodyBytes, max(0, Int(headers["content-length"] ?? "0") ?? 0))
        var body = Data(buf[hdrEnd.upperBound...])
        while body.count < contentLength {
            let rem = contentLength - body.count
            let n = Darwin.read(fd, &chunk, min(chunk.count, rem))
            if n <= 0 { break }
            body.append(contentsOf: chunk[0..<n])
        }

        if method == "GET" && path == "/v1/health" {
            Self.writeResponse(fd: fd, code: 200, reason: "OK", json: "{\"ok\":true,\"version\":\"0.10.0\"}")
            return
        }

        let provided = Data((headers["x-backthread-token"] ?? "").utf8)
        guard constantTimeEqual(provided, tokenBytes) else {
            Self.writeResponse(fd: fd, code: 401, reason: "Unauthorized", json: "{\"error\":\"Unauthorized\"}")
            return
        }

        if method == "POST" && path == "/v1/surface/push" {
            if let obj = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
               obj["profileId"] is String, obj["widgets"] is [[String: Any]] {
                onSurfaceDocument?(obj)
                Self.writeResponse(fd: fd, code: 200, reason: "OK", json: "{\"accepted\":true}")
            } else {
                Self.writeResponse(fd: fd, code: 400, reason: "Bad Request", json: "{\"error\":\"Invalid document\"}")
            }
            return
        }

        if method == "GET" && path == "/v1/surface/events" {
            let since = Self.parseQueryInt64(query: query, key: "since", defaultValue: 0)
            let waitMs = min(25_000, max(0, Self.parseQueryInt64(query: query, key: "waitMs", defaultValue: 0)))
            let deadline = Date().addingTimeInterval(Double(waitMs) / 1000.0)
            var matched: [[String: Any]] = []
            var latestSeq: Int64 = since

            while true {
                lock.lock()
                latestSeq = eventSeq
                matched = eventRing.filter { $0.seq > since }.map { $0.event }
                lock.unlock()
                if !matched.isEmpty || Date() >= deadline { break }
                Thread.sleep(forTimeInterval: 0.04)
            }

            let payload: [String: Any] = ["seq": latestSeq, "events": matched]
            if let data = try? JSONSerialization.data(withJSONObject: payload),
               let json = String(data: data, encoding: .utf8) {
                Self.writeResponse(fd: fd, code: 200, reason: "OK", json: json)
            } else {
                Self.writeResponse(fd: fd, code: 200, reason: "OK", json: "{\"seq\":0,\"events\":[]}")
            }
            return
        }

        Self.writeResponse(fd: fd, code: 404, reason: "Not Found", json: "{\"error\":\"Not found\"}")
    }

    private func constantTimeEqual(_ a: Data, _ b: Data) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    private static func writeResponse(fd: Int32, code: Int, reason: String, json: String) {
        let body = Data(json.utf8)
        let hdr = "HTTP/1.1 \(code) \(reason)\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: \(body.count)\r\nConnection: close\r\n\r\n"
        let full = Data(hdr.utf8) + body
        _ = full.withUnsafeBytes { raw -> Int in
            guard let ptr = raw.baseAddress else { return -1 }
            return Darwin.write(fd, ptr, full.count)
        }
    }

    private static func parseQueryInt64(query: String, key: String, defaultValue: Int64) -> Int64 {
        for part in query.split(separator: "&") {
            let kv = part.split(separator: "=", maxSplits: 1)
            if kv.count == 2 && kv[0].caseInsensitiveCompare(key) == .orderedSame,
               let parsed = Int64(kv[1]) {
                return parsed
            }
        }
        return defaultValue
    }

    private static func loadOrCreateToken(at url: URL) -> String {
        if let existing = try? String(contentsOf: url, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines),
           existing.count >= 32 {
            return existing
        }
        var bytes = [UInt8](repeating: 0, count: 32)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        let hex = bytes.map { String(format: "%02x", $0) }.joined()
        try? Data(hex.utf8).write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: NSNumber(value: Int16(0o600))], ofItemAtPath: url.path)
        return hex
    }
}

public struct BTCompanionAssignment: Identifiable, Sendable {
    public var id: String { deviceId }
    public let deviceId: String
    public let deviceName: String
    public var mode: String // "auto" | "locked_profile" | "window_portal"
    public var activeProfileId: String
    public var portalWindowId: String?
}

public final class BTCompanionSurfaceCoordinator: @unchecked Sendable {
    public let apiServer: BTLocalSurfaceApiServer
    public var onSendSurfaceDocument: (@Sendable (_ deviceId: String, _ doc: [String: Any]) -> Void)?
    public var onSendPortalPacket: (@Sendable (_ deviceId: String, _ packet: Data) -> Void)?
    public var onSendCameraRequest: (@Sendable (_ deviceId: String) -> Void)?
    public var onLog: (@Sendable (String) -> Void)?

    private let lock = NSLock()
    private var assignments: [String: BTCompanionAssignment] = [:]
    private var pluginProfiles: [String: [String: Any]] = [:]
    private var activeAppName: String = ""
    private var activeAppBundle: String = ""
    private var fgObserver: NSObjectProtocol?
    private var portalTimer: DispatchSourceTimer?
    private var portalSeqs: [String: UInt32] = [:]
    private var portalHashes: [String: UInt64] = [:]

    public init(supportDirectory: URL? = nil, preferredApiPort: UInt16 = BTLocalSurfaceApiServer.defaultPort) {
        self.apiServer = BTLocalSurfaceApiServer(supportDirectory: supportDirectory, preferredPort: preferredApiPort)
        self.apiServer.onLog = { [weak self] line in self?.onLog?(line) }
        self.apiServer.onSurfaceDocument = { [weak self] doc in
            self?.handlePluginDocument(doc)
        }
    }

    public func start() {
        apiServer.start()
        if let front = NSWorkspace.shared.frontmostApplication {
            activeAppName = front.localizedName ?? ""
            activeAppBundle = front.bundleIdentifier ?? ""
        }
        fgObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification,
            object: nil,
            queue: .main
        ) { [weak self] note in
            let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
            self?.handleForegroundChange(name: app?.localizedName ?? "", bundleId: app?.bundleIdentifier ?? "")
        }

        let timer = DispatchSource.makeTimerSource(queue: DispatchQueue.global(qos: .userInitiated))
        timer.schedule(deadline: .now() + 0.1, repeating: .milliseconds(66))
        timer.setEventHandler { [weak self] in
            self?.tickWindowPortals()
        }
        portalTimer = timer
        timer.resume()
    }

    public func stop() {
        if let obs = fgObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(obs)
            fgObserver = nil
        }
        portalTimer?.cancel()
        portalTimer = nil
        apiServer.stop()
    }

    public func registerPeer(deviceId: String, deviceName: String) {
        lock.lock()
        let prof = Self.resolveAutoProfileId(appName: activeAppName, bundleId: activeAppBundle)
        let entry = BTCompanionAssignment(
            deviceId: deviceId,
            deviceName: deviceName,
            mode: assignments[deviceId]?.mode ?? "auto",
            activeProfileId: (assignments[deviceId]?.mode ?? "auto") == "auto" ? prof : (assignments[deviceId]?.activeProfileId ?? prof),
            portalWindowId: assignments[deviceId]?.portalWindowId
        )
        assignments[deviceId] = entry
        lock.unlock()
        pushSurface(for: entry)
    }

    public func removePeer(deviceId: String) {
        lock.lock()
        assignments.removeValue(forKey: deviceId)
        lock.unlock()
    }

    public func assignmentsSnapshot() -> [BTCompanionAssignment] {
        lock.lock()
        defer { lock.unlock() }
        return Array(assignments.values)
    }

    public func assign(deviceId: String, mode: String, profileId: String? = nil, portalWindowId: String? = nil) {
        lock.lock()
        let existing = assignments[deviceId]
        let name = existing?.deviceName ?? deviceId
        let normMode = ["locked_profile", "window_portal"].contains(mode) ? mode : "auto"
        let prof: String
        if normMode == "window_portal" {
            prof = "window_portal"
        } else if normMode == "locked_profile" {
            prof = profileId ?? "default"
        } else {
            prof = Self.resolveAutoProfileId(appName: activeAppName, bundleId: activeAppBundle)
        }
        let next = BTCompanionAssignment(
            deviceId: deviceId,
            deviceName: name,
            mode: normMode,
            activeProfileId: prof,
            portalWindowId: normMode == "window_portal" ? portalWindowId : nil
        )
        assignments[deviceId] = next
        lock.unlock()
        pushSurface(for: next)
    }

    public func enqueueSurfaceEvent(_ event: [String: Any]) {
        apiServer.enqueueEvent(event)
        if (event["action"] as? String) == "camera_request", let devId = event["deviceId"] as? String {
            onSendCameraRequest?(devId)
        }
    }

    public static func resolveAutoProfileId(appName: String, bundleId: String) -> String {
        let lowerName = appName.lowercased()
        let lowerBundle = bundleId.lowercased()
        if lowerName.contains("minecraft") || lowerBundle.contains("minecraft") || lowerName == "java" {
            return "minecraft"
        }
        if lowerBundle.contains("vscode") || lowerName.contains("code") || lowerBundle.contains("xcode") || lowerBundle.contains("terminal") {
            return "vscode"
        }
        return "default"
    }

    private func handlePluginDocument(_ doc: [String: Any]) {
        guard let pid = doc["profileId"] as? String else { return }
        lock.lock()
        pluginProfiles[pid.lowercased()] = doc
        let targets = Array(assignments.values).filter { $0.mode != "window_portal" }
        lock.unlock()

        for var dev in targets {
            if dev.activeProfileId.caseInsensitiveCompare(pid) == .orderedSame ||
               (dev.mode == "auto" && pid.caseInsensitiveCompare("minecraft") == .orderedSame) {
                dev.activeProfileId = pid
                onSendSurfaceDocument?(dev.deviceId, doc)
            }
        }
    }

    private func handleForegroundChange(name: String, bundleId: String) {
        let prof = Self.resolveAutoProfileId(appName: name, bundleId: bundleId)
        lock.lock()
        activeAppName = name
        activeAppBundle = bundleId
        var toPush: [BTCompanionAssignment] = []
        for (k, var v) in assignments where v.mode == "auto" {
            v.activeProfileId = prof
            assignments[k] = v
            toPush.append(v)
        }
        lock.unlock()
        for dev in toPush { pushSurface(for: dev) }
    }

    private func pushSurface(for dev: BTCompanionAssignment) {
        lock.lock()
        let plugin = pluginProfiles[dev.activeProfileId.lowercased()]
        let appTitle = activeAppName
        lock.unlock()

        if dev.activeProfileId != "window_portal", let plugin {
            onSendSurfaceDocument?(dev.deviceId, plugin)
            return
        }
        let rev = Int64(Date().timeIntervalSince1970 * 1000)
        let doc: [String: Any]
        if dev.activeProfileId == "window_portal" {
            doc = [
                "profileId": "window_portal",
                "title": "Off-Screen Window Portal",
                "subtitle": "Mac background window stream",
                "source": "backthread.builtin",
                "revision": rev,
                "columns": 1,
                "widgets": [[
                    "id": "portal_view",
                    "type": "window_portal",
                    "label": "Hidden Window Portal",
                    "portalWindowId": dev.portalWindowId ?? ""
                ]]
            ]
        } else {
            doc = [
                "profileId": dev.activeProfileId,
                "title": dev.activeProfileId == "minecraft" ? "Minecraft Dual-Screen" : "Mac Companion Surface",
                "subtitle": appTitle.isEmpty ? "macOS" : appTitle,
                "source": "backthread.builtin",
                "revision": rev,
                "columns": 2,
                "widgets": [[
                    "id": "btn_cam",
                    "type": "button_pad",
                    "label": "Continuity Camera",
                    "sublabel": "Shoot -> Mac Clipboard",
                    "colorHex": "#30D158",
                    "actionId": "camera_request"
                ]]
            ]
        }
        onSendSurfaceDocument?(dev.deviceId, doc)
    }

    private func tickWindowPortals() {
        lock.lock()
        let portalDevs = Array(assignments.values).filter { $0.mode == "window_portal" && ($0.portalWindowId?.isEmpty == false) }
        lock.unlock()
        if portalDevs.isEmpty { return }

        for dev in portalDevs {
            guard let widStr = dev.portalWindowId else { continue }
            lock.lock()
            var hash = portalHashes[dev.deviceId] ?? 0
            let seq = (portalSeqs[dev.deviceId] ?? 0) &+ 1
            lock.unlock()

            let keyframe = (seq % 30) == 1
            if let packet = BTMacWindowPortalCapture.capturePortalPacket(
                windowIdString: widStr,
                portalId: 1,
                seq: seq,
                forceKeyframe: keyframe,
                lastHash: &hash
            ) {
                lock.lock()
                portalHashes[dev.deviceId] = hash
                portalSeqs[dev.deviceId] = seq
                lock.unlock()
                onSendPortalPacket?(dev.deviceId, packet)
            }
        }
    }
}
