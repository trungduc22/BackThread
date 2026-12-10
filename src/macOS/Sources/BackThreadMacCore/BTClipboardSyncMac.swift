import AppKit
import CryptoKit
import Foundation

public struct BTClipboardHistoryEntry: Identifiable, Sendable {
    public let id: String
    public let originDeviceId: String
    public let originName: String
    public let mime: String
    public let sha256: String
    public let preview: String
    public let text: String?
    public let imageUrl: URL?
    public let sizeBytes: Int
    public let timestampMs: Int64
}

/// Manages two-way Shared Clipboard synchronization on macOS via `NSPasteboard.general`
/// with 15-second `(originDeviceId, sha256)` anti-echo deduplication and a bounded 20-item history.
public final class BTClipboardSyncMac: @unchecked Sendable {
    public static let maxTextBytes = 256 * 1024
    public static let maxImageBytes = 10 * 1024 * 1024
    public static let antiEchoWindowSeconds: TimeInterval = 15.0

    public let localDeviceId: String
    public let localDeviceName: String
    public var enabled: Bool = true
    public var syncImages: Bool = true

    private let lock = NSLock()
    private let cacheDirectory: URL
    private let queue = DispatchQueue(label: "app.backthread.mac.clipboard")
    private var timer: DispatchSourceTimer?
    private var lastChangeCount: Int = 0
    private var seqCounter: Int64 = 0
    private var suppressUntil: Date = .distantPast
    private var recentSeenKeys: [String: Date] = [:]
    private var recentAppliedSha: [String: Date] = [:]
    private var history: [BTClipboardHistoryEntry] = []

    public var onBroadcastMessage: (@Sendable ([String: Any]) -> Void)?
    public var onRegisterBulkImageOffer: (@Sendable (_ transferId: String, _ fileUrl: URL) -> (host: String, port: Int, fingerprint: String)?)?
    public var onPullRemoteImage: (@Sendable (_ originDeviceId: String, _ transferId: String, _ host: String, _ port: Int, _ fingerprint: String?, _ completion: @escaping @Sendable (Data?) -> Void) -> Void)?
    public var onHistoryUpdated: (@Sendable ([BTClipboardHistoryEntry]) -> Void)?
    public var onLog: (@Sendable (String) -> Void)?

    public init(localDeviceId: String, localDeviceName: String, cacheDirectory: URL? = nil) {
        self.localDeviceId = localDeviceId
        self.localDeviceName = localDeviceName
        let base = cacheDirectory ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
            .appendingPathComponent("BackThread/clipboard-cache", isDirectory: true)
        self.cacheDirectory = base
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }

    public func start() {
        lock.lock()
        if timer != nil {
            lock.unlock()
            return
        }
        lastChangeCount = NSPasteboard.general.changeCount
        let src = DispatchSource.makeTimerSource(queue: queue)
        src.schedule(deadline: .now() + 0.65, repeating: 0.65, leeway: .milliseconds(150))
        src.setEventHandler { [weak self] in
            self?.pollPasteboardIfNeeded()
        }
        timer = src
        lock.unlock()
        src.resume()
    }

    public func stop() {
        lock.lock()
        let src = timer
        timer = nil
        lock.unlock()
        src?.cancel()
    }

    public func currentHistory() -> [BTClipboardHistoryEntry] {
        lock.lock()
        defer { lock.unlock() }
        return history
    }

    private func pollPasteboardIfNeeded() {
        guard enabled else { return }
        let pb = NSPasteboard.general
        let currentCount = pb.changeCount
        lock.lock()
        let prevCount = lastChangeCount
        let isSuppressed = Date() < suppressUntil
        if currentCount != prevCount {
            lastChangeCount = currentCount
        }
        lock.unlock()

        guard currentCount != prevCount, !isSuppressed else { return }

        if let str = pb.string(forType: .string), !str.isEmpty {
            _ = processLocalText(str)
            return
        }

        if syncImages {
            if let png = pb.data(forType: .png), !png.isEmpty, png.count <= Self.maxImageBytes {
                _ = processLocalImage(png)
                return
            }
            if let tiff = pb.data(forType: .tiff),
               let rep = NSBitmapImageRep(data: tiff),
               let png = rep.representation(using: .png, properties: [:]),
               !png.isEmpty, png.count <= Self.maxImageBytes {
                _ = processLocalImage(png)
            }
        }
    }

    @discardableResult
    public func processLocalText(_ text: String, now: Date = Date()) -> [String: Any]? {
        guard enabled, !text.isEmpty else { return nil }
        let utf8 = Data(text.utf8)
        guard utf8.count <= Self.maxTextBytes else { return nil }
        let sha = Self.sha256Hex(utf8)
        let dedupeKey = "\(localDeviceId.lowercased())|\(sha)"

        lock.lock()
        pruneLocked(now: now)
        if let appliedExp = recentAppliedSha[sha], appliedExp > now {
            lock.unlock()
            return nil
        }
        if let seenExp = recentSeenKeys[dedupeKey], seenExp > now {
            lock.unlock()
            return nil
        }
        recentAppliedSha[sha] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        recentSeenKeys[dedupeKey] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        seqCounter += 1
        let seq = seqCounter
        lock.unlock()

        let tsMs = Int64(now.timeIntervalSince1970 * 1000)
        let collapsed = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespacesAndNewlines)
        let preview = collapsed.count > 140 ? String(collapsed.prefix(140)) + "…" : collapsed
        addHistoryEntry(BTClipboardHistoryEntry(
            id: "clip-\(seq)",
            originDeviceId: localDeviceId,
            originName: localDeviceName,
            mime: "text/plain",
            sha256: sha,
            preview: preview,
            text: text,
            imageUrl: nil,
            sizeBytes: utf8.count,
            timestampMs: tsMs
        ))

        let wire: [String: Any] = [
            "originDeviceId": localDeviceId,
            "originName": localDeviceName,
            "seq": seq,
            "mime": "text/plain",
            "sha256": sha,
            "text": text,
            "timestampMs": tsMs
        ]
        onBroadcastMessage?(wire)
        return wire
    }

    @discardableResult
    public func processLocalImage(_ pngData: Data, now: Date = Date()) -> [String: Any]? {
        guard enabled, syncImages, !pngData.isEmpty, pngData.count <= Self.maxImageBytes else { return nil }
        let sha = Self.sha256Hex(pngData)
        let dedupeKey = "\(localDeviceId.lowercased())|\(sha)"

        lock.lock()
        pruneLocked(now: now)
        if let appliedExp = recentAppliedSha[sha], appliedExp > now {
            lock.unlock()
            return nil
        }
        if let seenExp = recentSeenKeys[dedupeKey], seenExp > now {
            lock.unlock()
            return nil
        }
        recentAppliedSha[sha] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        recentSeenKeys[dedupeKey] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        seqCounter += 1
        let seq = seqCounter
        lock.unlock()

        let transferId = "clip-\(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(16).lowercased())"
        let staged = cacheDirectory.appendingPathComponent("\(transferId).png")
        try? pngData.write(to: staged, options: .atomic)
        let tsMs = Int64(now.timeIntervalSince1970 * 1000)

        addHistoryEntry(BTClipboardHistoryEntry(
            id: transferId,
            originDeviceId: localDeviceId,
            originName: localDeviceName,
            mime: "image/png",
            sha256: sha,
            preview: "PNG Image (\(pngData.count / 1024) KB)",
            text: nil,
            imageUrl: staged,
            sizeBytes: pngData.count,
            timestampMs: tsMs
        ))

        let meta = onRegisterBulkImageOffer?(transferId, staged)
        var wire: [String: Any] = [
            "originDeviceId": localDeviceId,
            "originName": localDeviceName,
            "seq": seq,
            "mime": "image/png",
            "sha256": sha,
            "bulkTransferId": transferId,
            "totalBytes": pngData.count,
            "pushMode": false,
            "timestampMs": tsMs
        ]
        if let meta {
            wire["bulkHost"] = meta.host
            wire["bulkPort"] = meta.port
            wire["fingerprint"] = meta.fingerprint
        }
        onBroadcastMessage?(wire)
        return wire
    }

    @discardableResult
    public func handleWireMessage(_ body: [String: Any], sourceNodeId: String, now: Date = Date(), writeToSystemPasteboard: Bool = true) -> Bool {
        guard enabled else { return false }
        let originId = ((body["originDeviceId"] as? String) ?? sourceNodeId).trimmingCharacters(in: .whitespacesAndNewlines)
        guard originId.caseInsensitiveCompare(localDeviceId) != .orderedSame else { return false }

        let mime = ((body["mime"] as? String) ?? "").lowercased()
        let sha = ((body["sha256"] as? String) ?? "").lowercased()
        guard !sha.isEmpty else { return false }

        let key = "\(originId.lowercased())|\(sha)"
        lock.lock()
        pruneLocked(now: now)
        if let seenExp = recentSeenKeys[key], seenExp > now {
            lock.unlock()
            return false
        }
        recentSeenKeys[key] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        recentAppliedSha[sha] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        lock.unlock()

        let originName = (body["originName"] as? String) ?? originId
        let tsMs = (body["timestampMs"] as? NSNumber)?.int64Value ?? Int64(now.timeIntervalSince1970 * 1000)

        if mime == "text/plain", let text = body["text"] as? String {
            guard text.utf8.count <= Self.maxTextBytes else { return false }
            let actualSha = Self.sha256Hex(Data(text.utf8))
            lock.lock()
            recentAppliedSha[actualSha] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
            if writeToSystemPasteboard {
                suppressUntil = now.addingTimeInterval(0.75)
            }
            lock.unlock()

            if writeToSystemPasteboard {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(text, forType: .string)
                lock.lock()
                lastChangeCount = pb.changeCount
                lock.unlock()
            }

            let collapsed = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespacesAndNewlines)
            let preview = collapsed.count > 140 ? String(collapsed.prefix(140)) + "…" : collapsed
            addHistoryEntry(BTClipboardHistoryEntry(
                id: "clip-\(tsMs)",
                originDeviceId: originId,
                originName: originName,
                mime: "text/plain",
                sha256: actualSha,
                preview: preview,
                text: text,
                imageUrl: nil,
                sizeBytes: text.utf8.count,
                timestampMs: tsMs
            ))
            return true
        }

        if mime == "image/png", syncImages,
           let transferId = body["bulkTransferId"] as? String,
           let totalBytes = (body["totalBytes"] as? NSNumber)?.intValue,
           totalBytes > 0, totalBytes <= Self.maxImageBytes,
           let host = body["bulkHost"] as? String,
           let bulkPort = (body["bulkPort"] as? NSNumber)?.intValue, bulkPort > 0 {
            let fp = body["fingerprint"] as? String
            onPullRemoteImage?(originId, transferId, host, bulkPort, fp) { [weak self] data in
                guard let self, let data, !data.isEmpty else { return }
                self.applyReceivedImageBytes(data, originDeviceId: originId, originName: originName, transferId: transferId, writeToSystemPasteboard: writeToSystemPasteboard)
            }
            return true
        }

        return false
    }

    public func applyReceivedImageBytes(
        _ pngData: Data,
        originDeviceId: String,
        originName: String,
        transferId: String,
        writeToSystemPasteboard: Bool = true
    ) {
        guard !pngData.isEmpty, pngData.count <= Self.maxImageBytes else { return }
        let now = Date()
        let sha = Self.sha256Hex(pngData)
        lock.lock()
        pruneLocked(now: now)
        recentSeenKeys["\(originDeviceId.lowercased())|\(sha)"] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        recentAppliedSha[sha] = now.addingTimeInterval(Self.antiEchoWindowSeconds)
        if writeToSystemPasteboard {
            suppressUntil = now.addingTimeInterval(0.75)
        }
        lock.unlock()

        if writeToSystemPasteboard {
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.setData(pngData, forType: .png)
            lock.lock()
            lastChangeCount = pb.changeCount
            lock.unlock()
        }

        let safeName = transferId.replacingOccurrences(of: "/", with: "_")
        let dest = cacheDirectory.appendingPathComponent("\(safeName).png")
        try? pngData.write(to: dest, options: .atomic)

        addHistoryEntry(BTClipboardHistoryEntry(
            id: safeName,
            originDeviceId: originDeviceId,
            originName: originName,
            mime: "image/png",
            sha256: sha,
            preview: "PNG Image (\(pngData.count / 1024) KB)",
            text: nil,
            imageUrl: dest,
            sizeBytes: pngData.count,
            timestampMs: Int64(now.timeIntervalSince1970 * 1000)
        ))
    }

    private func addHistoryEntry(_ entry: BTClipboardHistoryEntry) {
        lock.lock()
        history.removeAll { $0.sha256 == entry.sha256 && $0.mime == entry.mime }
        history.insert(entry, at: 0)
        var evictedUrls: [URL] = []
        while history.count > 20 {
            if let removed = history.popLast(), let url = removed.imageUrl {
                evictedUrls.append(url)
            }
        }
        let snapshot = history
        lock.unlock()

        for url in evictedUrls {
            try? FileManager.default.removeItem(at: url)
        }
        onHistoryUpdated?(snapshot)
    }

    private func pruneLocked(now: Date) {
        if recentSeenKeys.count > 128 {
            recentSeenKeys = recentSeenKeys.filter { $0.value > now }
        }
        if recentAppliedSha.count > 128 {
            recentAppliedSha = recentAppliedSha.filter { $0.value > now }
        }
    }

    public static func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }
}
