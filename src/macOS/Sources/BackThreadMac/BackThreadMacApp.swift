import AppKit
import BackThreadMacCore
import CoreImage
import CoreImage.CIFilterBuiltins
import Observation
import SwiftUI

enum BackThreadMacTab: String, CaseIterable, Identifiable {
    case overview = "Tổng quan & QR"
    case media = "Âm thanh & Video"
    case bridge = "Now Playing & Thông báo"

    var id: String { rawValue }
    var icon: String {
        switch self {
        case .overview: return "qrcode"
        case .media: return "speaker.wave.2.fill"
        case .bridge: return "bell.badge"
        }
    }
}

@Observable
@MainActor
final class MacHostStore: BTHostServerDelegate {
    var isServerRunning = false
    var isPeerConnected = false
    var connectedDeviceName = "Chưa kết nối"
    var checkCode = "---- ----"
    var pairingURI = ""
    var reachableHosts: [String] = []

    var isAudioLoopbackActive = false
    var volume: Float = 1.0
    var isMuted = false
    var audioOutputMode = "Both" // Both | PhoneOnly | PcOnly
    var focusPolicy = "Auto"     // Auto | PhoneVideo | MacAudio | Both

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

    private var server: BTTlsHostServer?
    private let pairingManager = BTPairingManager()
    private var identity: BTHostIdentity?
    private var audioTap: Any?
    private let offloadService = BTVideoOffloadService()
    private let nowPlaying = BTNowPlayingBridge()
    private let notifications = BTNotificationBridge()
    private var nowPlayingTimer: Timer?
    private var lastNowPlayingSnapshot: BTNowPlayingSnapshot?
    private var offloadGeneration: UInt64 = 1

    func boot() {
        accessibilityGranted = BTNotificationBridge.isAccessibilityGranted
        do {
            let id = try BTLanIdentityStore.loadOrCreateIdentity()
            identity = id
            checkCode = id.checkCode
            reachableHosts = BTLanIdentityStore.reachableLanIPv4Addresses()

            let srv = BTTlsHostServer(identity: id, pairingManager: pairingManager, port: 23453)
            srv.delegate = self
            try srv.start()
            server = srv
            isServerRunning = true
            refreshPairingQR()
            startNowPlayingPolling()
            startNotificationBridge()
        } catch {
            setBanner(error.localizedDescription, isError: true)
            appendLog("Boot error: \(error.localizedDescription)")
        }
    }

    func shutdown() {
        nowPlayingTimer?.invalidate()
        nowPlayingTimer = nil
        stopAudioLoopback()
        notifications.stop()
        server?.stop()
        isServerRunning = false
    }

    func refreshPairingQR() {
        guard let identity else { return }
        reachableHosts = BTLanIdentityStore.reachableLanIPv4Addresses()
        let hosts = reachableHosts.isEmpty ? ["127.0.0.1"] : reachableHosts
        let session = pairingManager.createSession(identity: identity, port: 23453, hosts: hosts)
        pairingURI = session.pairingURI
        checkCode = session.checkCode
    }

    func toggleAudioLoopback() {
        if isAudioLoopbackActive {
            stopAudioLoopback()
        } else {
            startAudioLoopback()
        }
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

    /// Chủ động ngắt video trên iPhone và mở lại trên Mac.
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
            Task { @MainActor [weak self] in
                self?.pollNowPlayingTick()
            }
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
                    "title": snap.title,
                    "artist": snap.artist,
                    "album": snap.album,
                    "source": snap.source,
                    "isPlaying": snap.isPlaying,
                    "positionSeconds": snap.positionSeconds,
                    "durationSeconds": snap.durationSeconds
                ]
                self.server?.sendControl(type: "media.state", body: [
                    "owner": "PC",
                    "mode": "LivePcm",
                    "generation": self.server?.currentPeerIds?.generation ?? 1,
                    "provider": snap.source,
                    "session": sessionDict
                ], channel: .media)
            }
        }
    }

    private func startNotificationBridge() {
        notifications.start(enableAccessibilityObserver: isAccessibilityBridgeEnabled) { [weak self] note in
            Task { @MainActor [weak self] in
                guard let self, self.isNotificationBridgeEnabled else { return }
                let expires = ISO8601DateFormatter().string(from: Date().addingTimeInterval(3600))
                self.server?.sendControl(type: "event.publish", body: [
                    "id": UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(),
                    "title": note.title,
                    "body": note.body,
                    "source": note.bundleId,
                    "appName": note.appName,
                    "priority": note.priority,
                    "expiresUtc": expires
                ], channel: .notifications)
                self.appendLog("Notification -> iPhone [\(note.appName)]: \(note.title)")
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
        Task { @MainActor in
            volume = value
            isMuted = muted
        }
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
                let resumeUrl = BTVideoOffloadService.buildResumeUrl(orig, positionSeconds: pos)
                NSWorkspace.shared.open(resumeUrl)
            }
            activeOffloadTitle = nil
            activeOffloadOriginalUrl = nil
            setBanner("iPhone đã trả video về Mac.", isError: false)
        }
    }

    nonisolated func hostDidReceiveFocusPolicy(_ policy: String) {
        Task { @MainActor in
            focusPolicy = policy
        }
    }

    nonisolated func hostDidLog(_ line: String) {
        Task { @MainActor in
            appendLog(line)
        }
    }

    private func appendLog(_ line: String) {
        logs.append(line)
        if logs.count > 120 {
            logs.removeFirst(logs.count - 120)
        }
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
                .frame(minWidth: 780, minHeight: 540)
                .onAppear {
                    if !store.isServerRunning {
                        store.boot()
                    }
                }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
                    store.shutdown()
                }
        }
        .defaultSize(width: 900, height: 600)

        MenuBarExtra {
            VStack(alignment: .leading, spacing: 6) {
                Text(store.isPeerConnected ? "Đã kết nối: \(store.connectedDeviceName)" : "Đang chờ iPhone (Wi-Fi TLS)")
                    .font(.headline)
                Text("Mã kiểm tra: \(store.checkCode)")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Divider()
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
            Label("BackThread", systemImage: store.isPeerConnected ? "iphone.radiowaves.left.and.right" : "iphone")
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
            .navigationSplitViewColumnWidth(min: 190, ideal: 210)
        } detail: {
            VStack(spacing: 0) {
                if let banner = store.statusBanner {
                    HStack {
                        Image(systemName: store.statusIsError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                            .foregroundStyle(store.statusIsError ? .orange : .green)
                        Text(banner).font(.callout)
                        Spacer()
                        Button("Đóng") { store.statusBanner = nil }
                            .buttonStyle(.borderless)
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 8)
                    .background(.quaternary.opacity(0.4))
                }

                switch selectedTab {
                case .overview:
                    OverviewQrView(store: store)
                case .media:
                    AudioVideoView(store: store)
                case .bridge:
                    BridgeSettingsView(store: store)
                }
            }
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
                            Text(store.isPeerConnected ? "Đã kết nối iPhone: \(store.connectedDeviceName)" : "Đang phát Bonjour (_backthread._tcp :23453)")
                                .font(.headline)
                            Text("Check code: \(store.checkCode) · IP LAN: \(store.reachableHosts.joined(separator: ", "))")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Làm mới QR") { store.refreshPairingQR() }
                    }
                    .padding(6)
                }

                GroupBox("Ghép đôi QR (tương thích BackThread iOS 0.3.15)") {
                    HStack(spacing: 20) {
                        if let img = renderQr(store.pairingURI) {
                            Image(nsImage: img)
                                .interpolation(.none)
                                .resizable()
                                .frame(width: 200, height: 200)
                        }
                        VStack(alignment: .leading, spacing: 8) {
                            Text("Quét mã bằng BackThread trên iPhone")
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
                                set: { enabled in
                                    if enabled { store.startAudioLoopback() } else { store.stopAudioLoopback() }
                                }
                            ))
                            Spacer()
                            Toggle("Tắt tiếng", isOn: Binding(
                                get: { store.isMuted },
                                set: { val in
                                    store.isMuted = val
                                    store.pushVolume()
                                }
                            ))
                        }

                        HStack {
                            Text("Âm lượng iPhone:")
                            Slider(value: Binding(
                                get: { Double(store.volume) },
                                set: { val in
                                    store.volume = Float(val)
                                    store.pushVolume()
                                }
                            ), in: 0...1)
                            Text("\(Int(store.volume * 100))%").monospacedDigit()
                        }

                        HStack(spacing: 16) {
                            Picker("Đầu ra", selection: Binding(
                                get: { store.audioOutputMode },
                                set: { mode in
                                    store.audioOutputMode = mode
                                    store.pushAudioControlState()
                                }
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
                                Text("Đang phát trên ĐT: \(title)")
                                    .font(.callout.bold())
                                Spacer()
                                Button("Ngắt video ĐT → Về Mac") {
                                    store.interruptPhoneVideoAndReturnToMac()
                                }
                                .buttonStyle(.bordered)
                                .tint(.red)
                            }
                        } else {
                            HStack {
                                Spacer()
                                Button("Ngắt video ĐT → Về Mac") {
                                    store.interruptPhoneVideoAndReturnToMac()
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
                        Button("Gửi thông báo thử") {
                            store.sendTestNotification()
                        }
                    }
                    .padding(8)
                }
            }
            .padding(20)
        }
    }
}
