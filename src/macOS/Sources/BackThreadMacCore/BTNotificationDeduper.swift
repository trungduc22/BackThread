import CryptoKit
import Foundation

public struct BTBridgedNotification: Sendable {
    public let bundleId: String
    public let appName: String
    public let title: String
    public let body: String
    public let priority: Int
    public let dedupeKey: String

    public init(bundleId: String, appName: String, title: String, body: String, priority: Int = 1) {
        self.bundleId = bundleId.trimmingCharacters(in: .whitespacesAndNewlines)
        self.appName = appName.trimmingCharacters(in: .whitespacesAndNewlines)
        self.title = title.trimmingCharacters(in: .whitespacesAndNewlines)
        self.body = body.trimmingCharacters(in: .whitespacesAndNewlines)
        self.priority = max(0, min(3, priority))
        self.dedupeKey = BTNotificationDeduper.makeKey(bundleId: self.bundleId, title: self.title, body: self.body)
    }
}

/// 5-second sliding window deduplication keyed on `(bundleId, title, sha256(body))`
/// to prevent duplicate macOS notifications and avoid collisions with OmniPush.
public final class BTNotificationDeduper: @unchecked Sendable {
    public let windowSeconds: TimeInterval
    private let lock = NSLock()
    private var seen: [String: Date] = [:]

    public init(windowSeconds: TimeInterval = 5.0) {
        self.windowSeconds = windowSeconds
    }

    public static func makeKey(bundleId: String, title: String, body: String) -> String {
        let bodyHash = SHA256.hash(data: Data(body.trimmingCharacters(in: .whitespacesAndNewlines).utf8))
            .map { String(format: "%02x", $0) }
            .joined()
        return "\(bundleId.lowercased())|\(title.trimmingCharacters(in: .whitespacesAndNewlines))|\(bodyHash)"
    }

    public func shouldAccept(_ notification: BTBridgedNotification, now: Date = Date()) -> Bool {
        lock.lock()
        defer { lock.unlock() }

        let cutoff = now.addingTimeInterval(-windowSeconds)
        seen = seen.filter { $0.value > cutoff }

        if let prev = seen[notification.dedupeKey], now.timeIntervalSince(prev) < windowSeconds {
            return false
        }
        seen[notification.dedupeKey] = now
        return true
    }
}
