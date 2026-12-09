import AppKit
import ApplicationServices
import Foundation
import Network

public final class BTNotificationBridge: @unchecked Sendable {
    public static let defaultWebhookPort: UInt16 = 23458

    private let deduper = BTNotificationDeduper(windowSeconds: 5.0)
    private let lock = NSLock()
    private var webhookListener: NWListener?
    private var axTimer: DispatchSourceTimer?
    private var distributedObserver: NSObjectProtocol?
    private var axEnabled = false
    private let queue = DispatchQueue(label: "app.backthread.mac.notifications")
    private var onAcceptedNotification: (@Sendable (BTBridgedNotification) -> Void)?

    public init() {}

    public static var isAccessibilityGranted: Bool {
        AXIsProcessTrusted()
    }

    public static func requestAccessibilityPrompt() {
        let key = "AXTrustedCheckOptionPrompt" as CFString
        let opts = [key: kCFBooleanTrue!] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
    }

    public func start(
        enableAccessibilityObserver: Bool,
        onAccepted: @escaping @Sendable (BTBridgedNotification) -> Void
    ) {
        stop()
        lock.lock()
        onAcceptedNotification = onAccepted
        axEnabled = enableAccessibilityObserver
        lock.unlock()

        startWebhook()
        startDistributedObserver()
        if enableAccessibilityObserver {
            startAccessibilityPolling()
        }
    }

    public func setAccessibilityObserverEnabled(_ enabled: Bool) {
        lock.lock()
        axEnabled = enabled
        lock.unlock()
        if enabled {
            startAccessibilityPolling()
        } else {
            lock.lock()
            let t = axTimer
            axTimer = nil
            lock.unlock()
            t?.cancel()
        }
    }

    public func submit(_ notification: BTBridgedNotification, now: Date = Date()) -> Bool {
        guard !notification.title.isEmpty || !notification.body.isEmpty else { return false }
        guard deduper.shouldAccept(notification, now: now) else { return false }
        lock.lock()
        let cb = onAcceptedNotification
        lock.unlock()
        cb?(notification)
        return true
    }

    public func stop() {
        lock.lock()
        let listener = webhookListener
        webhookListener = nil
        let timer = axTimer
        axTimer = nil
        let obs = distributedObserver
        distributedObserver = nil
        onAcceptedNotification = nil
        lock.unlock()

        listener?.cancel()
        timer?.cancel()
        if let obs {
            DistributedNotificationCenter.default().removeObserver(obs)
        }
    }

    deinit {
        stop()
    }

    private func startWebhook() {
        guard let port = NWEndpoint.Port(rawValue: Self.defaultWebhookPort) else { return }
        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        params.requiredLocalEndpoint = NWEndpoint.hostPort(host: .ipv4(.loopback), port: port)

        guard let listener = try? NWListener(using: params) else { return }
        listener.newConnectionHandler = { [weak self] conn in
            conn.start(queue: self?.queue ?? .global())
            conn.receive(minimumIncompleteLength: 1, maximumLength: 32768) { data, _, _, _ in
                defer { conn.cancel() }
                guard let self, let data, let raw = String(data: data, encoding: .utf8) else { return }
                let accepted = self.handleHttpWebhookPayload(raw)
                let body = accepted ? "{\"accepted\":true}" : "{\"accepted\":false}"
                let resp = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)"
                conn.send(content: Data(resp.utf8), completion: .contentProcessed { _ in })
            }
        }
        lock.lock()
        webhookListener = listener
        lock.unlock()
        listener.start(queue: queue)
    }

    private func handleHttpWebhookPayload(_ rawHttp: String) -> Bool {
        guard let range = rawHttp.range(of: "\r\n\r\n") ?? rawHttp.range(of: "\n\n") else { return false }
        let jsonStr = String(rawHttp[range.upperBound...])
        guard let data = jsonStr.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return false
        }
        let bundleId = (obj["bundleId"] as? String) ?? (obj["source"] as? String) ?? "mac.webhook"
        let appName = (obj["appName"] as? String) ?? "macOS Webhook"
        let title = (obj["title"] as? String) ?? "Thông báo từ Mac"
        let body = (obj["body"] as? String) ?? ""
        let priority = (obj["priority"] as? Int) ?? 1
        return submit(BTBridgedNotification(bundleId: bundleId, appName: appName, title: title, body: body, priority: priority))
    }

    private func startDistributedObserver() {
        let obs = DistributedNotificationCenter.default().addObserver(
            forName: NSNotification.Name("com.lopitan.backthread.notify"),
            object: nil,
            queue: nil
        ) { [weak self] note in
            let info = note.userInfo ?? [:]
            let bundleId = (info["bundleId"] as? String) ?? "com.lopitan.backthread"
            let appName = (info["appName"] as? String) ?? "BackThread"
            let title = (info["title"] as? String) ?? "Notification"
            let body = (info["body"] as? String) ?? ""
            let priority = (info["priority"] as? Int) ?? 1
            _ = self?.submit(BTBridgedNotification(bundleId: bundleId, appName: appName, title: title, body: body, priority: priority))
        }
        lock.lock()
        distributedObserver = obs
        lock.unlock()
    }

    private func startAccessibilityPolling() {
        lock.lock()
        let old = axTimer
        axTimer = nil
        lock.unlock()
        old?.cancel()

        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 1.5, repeating: 1.5)
        timer.setEventHandler { [weak self] in
            self?.scanNotificationCenterBanners()
        }
        lock.lock()
        axTimer = timer
        lock.unlock()
        timer.resume()
    }

    private func scanNotificationCenterBanners() {
        guard AXIsProcessTrusted() else { return }
        guard let ncApp = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.notificationcenterui").first else {
            return
        }
        let root = AXUIElementCreateApplication(ncApp.processIdentifier)
        var windowsRef: CFTypeRef?
        guard AXUIElementCopyAttributeValue(root, kAXWindowsAttribute as CFString, &windowsRef) == .success,
              let windows = windowsRef as? [AXUIElement] else {
            return
        }
        for win in windows {
            var texts: [String] = []
            collectStaticTexts(from: win, depth: 0, out: &texts)
            let cleaned = texts.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
            guard !cleaned.isEmpty else { continue }
            let appName = cleaned.count >= 3 ? cleaned[0] : "macOS"
            let title = cleaned.count >= 3 ? cleaned[1] : cleaned[0]
            let body = cleaned.count >= 3 ? cleaned.dropFirst(2).joined(separator: " ") : (cleaned.count == 2 ? cleaned[1] : "")
            _ = submit(BTBridgedNotification(
                bundleId: "com.apple.notificationcenter.\(appName)",
                appName: appName,
                title: title,
                body: body,
                priority: 1
            ))
        }
    }

    private func collectStaticTexts(from element: AXUIElement, depth: Int, out: inout [String]) {
        guard depth < 8, out.count < 12 else { return }
        var roleRef: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXRoleAttribute as CFString, &roleRef) == .success,
           let role = roleRef as? String,
           role == (kAXStaticTextRole as String) {
            var valRef: CFTypeRef?
            if AXUIElementCopyAttributeValue(element, kAXValueAttribute as CFString, &valRef) == .success,
               let text = valRef as? String {
                out.append(text)
            }
        }
        var childrenRef: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXChildrenAttribute as CFString, &childrenRef) == .success,
           let children = childrenRef as? [AXUIElement] {
            for child in children {
                collectStaticTexts(from: child, depth: depth + 1, out: &out)
            }
        }
    }
}
