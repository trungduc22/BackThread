import AppKit
import CBTWire
import CryptoKit
import XCTest
@testable import BackThreadMacCore

final class BackThreadMacTests: XCTestCase {
    func testWireFrameRoundTripUsesC11BtWire() throws {
        let body: [String: Any] = ["ok": true, "sampleRate": 48000]
        let payload = try BTWireCodec.encodeMessage(type: "hello", body: body, id: "abc-1")
        let encoded = try BTWireCodec.encodeFrame(BTWireFrame(channel: .control, sequence: 7, timestamp: 123456, payload: payload))

        XCTAssertEqual(encoded.count, BTWireCodec.headerSize + payload.count)
        let hdr = try BTWireCodec.decodeHeader(encoded.prefix(BTWireCodec.headerSize))
        XCTAssertEqual(hdr.length, UInt32(payload.count))
        XCTAssertEqual(hdr.channel, BTLogicalChannel.control.rawValue)
        XCTAssertEqual(hdr.sequence, 7)
        XCTAssertEqual(hdr.timestamp, 123456)

        let decoded = try BTWireCodec.decodeMessage(encoded.dropFirst(BTWireCodec.headerSize))
        XCTAssertEqual(decoded.type, "hello")
        XCTAssertEqual(decoded.id, "abc-1")
    }

    func testInputChannel8AndC11InputWireRoundTrip() throws {
        // 1. Relative mouse event -> exact 24-byte C11 layout
        let rel = BTInputPayload(kind: .mouseRel, flags: 0, hidUsage: 0, modifiers: [.leftShift], dx: -42, dy: 17, eventTimeUs: 0x0102030405060708)
        let rawRel = try BTInputWireCodec.encode(rel)
        XCTAssertEqual(rawRel.count, 24)
        XCTAssertEqual(rawRel[0], 1)
        XCTAssertEqual(rawRel[1], BTInputEventKind.mouseRel.rawValue)

        let wireFrame = try BTWireCodec.encodeFrame(BTWireFrame(channel: .input, sequence: 12, timestamp: 999, payload: rawRel))
        let wireHdr = try BTWireCodec.decodeHeader(wireFrame.prefix(BTWireCodec.headerSize))
        XCTAssertEqual(wireHdr.channel, BTLogicalChannel.input.rawValue)
        XCTAssertEqual(wireHdr.length, 24)

        let decodedRel = try BTInputWireCodec.decode(wireFrame.dropFirst(BTWireCodec.headerSize))
        XCTAssertEqual(decodedRel, rel)

        // 2. Vietnamese UTF-8 Unicode text commit
        let viText = "Tiếng Việt ăâđêôơư 🚀"
        let textPayload = BTInputPayload(kind: .unicodeText, eventTimeUs: 777, unicodeText: viText)
        let rawText = try BTInputWireCodec.encode(textPayload)
        XCTAssertEqual(rawText.count, 24 + Data(viText.utf8).count)
        let decodedText = try BTInputWireCodec.decode(rawText)
        XCTAssertEqual(decodedText.kind, .unicodeText)
        XCTAssertEqual(decodedText.unicodeText, viText)

        // 3. Reject malformed frames (invalid edge, trailing bytes, oversized channel 8)
        XCTAssertThrowsError(try BTInputWireCodec.encode(BTInputPayload(kind: .edgeEnter, flags: 9)))
        var bad = rawRel
        bad.append(0xFF)
        XCTAssertThrowsError(try BTInputWireCodec.decode(bad))
        XCTAssertThrowsError(try BTWireCodec.encodeFrame(BTWireFrame(channel: .input, sequence: 1, payload: Data(count: 4097))))
    }

    func testMeshLayoutAdjacencyDwellDeadZoneAndProportionalMapping() {
        let layout = BTMeshLayoutEngine()
        layout.upsert(BTMeshNodeLayout(nodeId: "mac", name: "Hackintosh", deviceKind: "macos", role: "Master", width: 2560, height: 1440, scale: 2.0, layoutX: 0, layoutY: 0, online: true, isLocal: true), preserveSavedPosition: false)
        layout.upsert(BTMeshNodeLayout(nodeId: "win", name: "Windows PC", deviceKind: "windows", role: "Peer", width: 1920, height: 1080, scale: 1.0, layoutX: 2560, layoutY: 0, online: true, isLocal: false), preserveSavedPosition: false)

        // Corner dead-zone rejects y=10 and y=1430
        XCTAssertNil(layout.resolveEdgeCrossing(sourceNodeId: "mac", edge: .right, localX: 2559, localY: 10, cornerDeadZonePx: 24))
        XCTAssertNil(layout.resolveEdgeCrossing(sourceNodeId: "mac", edge: .right, localX: 2559, localY: 1430, cornerDeadZonePx: 24))

        // Mid-edge crossing maps onto Windows left edge proportionally
        let crossing = layout.resolveEdgeCrossing(sourceNodeId: "mac", edge: .right, localX: 2559, localY: 540, cornerDeadZonePx: 24)
        XCTAssertNotNil(crossing)
        XCTAssertEqual(crossing?.targetNodeId, "win")
        XCTAssertEqual(crossing?.entryEdge, .left)
        XCTAssertEqual(crossing?.targetX, 4)
        XCTAssertGreaterThan(crossing?.targetY ?? 0, 400)
        XCTAssertLessThan(crossing?.targetY ?? 1080, 700)

        // Anti-accidental dwell tracker
        let dwell = BTEdgeDwellTracker()
        XCTAssertFalse(dwell.update(edge: .right, nowMs: 1000, dwellMs: 120))
        XCTAssertFalse(dwell.update(edge: .right, nowMs: 1119, dwellMs: 120))
        XCTAssertTrue(dwell.update(edge: .right, nowMs: 1120, dwellMs: 120))
        XCTAssertFalse(dwell.update(edge: nil, nowMs: 1130, dwellMs: 120))
        XCTAssertFalse(dwell.update(edge: .right, nowMs: 1140, dwellMs: 120))
    }

    func testHidKeyMappingAndCtrlCmdSwap() {
        XCTAssertEqual(BTHidKeyMap.macKeyCodeToHid(0x08), 0x06) // 'C'
        XCTAssertEqual(BTHidKeyMap.hidToMacKeyCode(0x06), 0x08)

        let swapped = BTHidKeyMap.applySwapCtrlCmd(hidUsage: BTHidKeyMap.hidLeftCtrl, modifiers: [.leftCtrl, .leftShift], swap: true)
        XCTAssertEqual(swapped.0, BTHidKeyMap.hidLeftGui)
        XCTAssertTrue(swapped.1.contains(.leftMeta))
        XCTAssertFalse(swapped.1.contains(.leftCtrl))
        XCTAssertTrue(swapped.1.contains(.leftShift))
    }

    func testKvmWatchdog500msAutoReleaseAndFailsafeHotkeys() {
        let wd = BTKvmInputWatchdog()
        wd.recordKey(hidUsage: 0x04, pressed: true, nowMs: 1000)
        wd.recordKey(hidUsage: BTHidKeyMap.hidLeftCtrl, pressed: true, nowMs: 1010)
        wd.recordMouseButton(buttonId: BTMouseButtonId.left, pressed: true, nowMs: 1020)

        XCTAssertFalse(wd.checkTimeout(nowMs: 1519, timeoutMs: 500).timedOut)
        let expired = wd.checkTimeout(nowMs: 1520, timeoutMs: 500)
        XCTAssertTrue(expired.timedOut)
        XCTAssertEqual(expired.keys.count, 2)
        XCTAssertEqual(expired.buttons.count, 1)
        XCTAssertEqual(wd.heldKeyCount, 0)
        XCTAssertEqual(wd.heldButtonCount, 0)

        let fs = BTFailsafeHotkeyDetector()
        XCTAssertFalse(fs.checkKeyDown(hidUsage: BTHidKeyMap.hidHome, modifiers: [.leftCtrl], nowMs: 100))
        XCTAssertTrue(fs.checkKeyDown(hidUsage: BTHidKeyMap.hidHome, modifiers: [.leftCtrl, .leftAlt], nowMs: 200))
        XCTAssertFalse(fs.checkKeyDown(hidUsage: BTHidKeyMap.hidScrollLock, modifiers: [], nowMs: 1000))
        XCTAssertFalse(fs.checkKeyDown(hidUsage: BTHidKeyMap.hidScrollLock, modifiers: [], nowMs: 1500))
        XCTAssertTrue(fs.checkKeyDown(hidUsage: BTHidKeyMap.hidScrollLock, modifiers: [], nowMs: 1750))
    }

    func testBulkSmartHybridPolicyPathGuardAndStreamingWithSha256() throws {
        let limit25MB: Int64 = 25 * 1024 * 1024
        XCTAssertEqual(BTBulkStreamProtocol.classifyTransferMode([BTBulkDragItemManifest(index: 0, name: "a.pdf", isDirectory: false, size: limit25MB, modifiedUnixMs: 0)]), "speculative")
        XCTAssertEqual(BTBulkStreamProtocol.classifyTransferMode([BTBulkDragItemManifest(index: 0, name: "b.iso", isDirectory: false, size: limit25MB + 1, modifiedUnixMs: 0)]), "promise")
        XCTAssertEqual(BTBulkStreamProtocol.classifyTransferMode([BTBulkDragItemManifest(index: 0, name: "dir", isDirectory: true, size: 0, modifiedUnixMs: 0)]), "promise")

        for bad in ["../escape.txt", "/etc/passwd", "C:\\evil.txt", "CON", "NUL.txt", "LPT1.bin", "trailing.", "bad:name"] {
            XCTAssertThrowsError(try BTBulkPathGuard.validateRelativePath(bad), "Should reject \(bad)")
        }
        XCTAssertEqual(try BTBulkPathGuard.validateRelativePath("sub\\nested\\ok.txt"), "sub/nested/ok.txt")

        // Streaming file & nested directory round-trip (zero temp zip) + SHA-256 tamper rejection
        let fm = FileManager.default
        let tmp = fm.temporaryDirectory.appendingPathComponent("bt-bulk-test-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: tmp) }

        let srcFile = tmp.appendingPathComponent("hello.bin")
        let payload = Data((0..<(96 * 1024 + 33)).map { UInt8($0 & 0xFF) })
        try payload.write(to: srcFile)

        var packets: [(UInt8, Data)] = []
        let sentSha = try BTBulkStreamProtocol.streamFile(at: srcFile) { raw in
            let kind = raw[0]
            packets.append((kind, raw.dropFirst(5)))
        }
        var cursor = 0
        let dstFile = tmp.appendingPathComponent("out/hello.bin")
        let recvSha = try BTBulkStreamProtocol.receiveFile(to: dstFile) {
            let p = packets[cursor]
            cursor += 1
            return p
        }
        XCTAssertEqual(sentSha, recvSha)
        XCTAssertEqual(try Data(contentsOf: dstFile), payload)
        XCTAssertTrue(fm.fileExists(atPath: srcFile.path)) // Copy semantics: source preserved!

        // Tamper SHA-256 trailer -> must throw sha256Mismatch & clean up partial file
        packets[packets.count - 1] = (BTBulkStreamProtocol.kindEnd, Data(repeating: 0, count: 32))
        cursor = 0
        let badDst = tmp.appendingPathComponent("out/bad.bin")
        XCTAssertThrowsError(try BTBulkStreamProtocol.receiveFile(to: badDst) {
            let p = packets[cursor]
            cursor += 1
            return p
        })
        XCTAssertFalse(fm.fileExists(atPath: badDst.path))

        // Streaming nested directory round-trip (zero temp zip!)
        let srcDir = tmp.appendingPathComponent("SrcFolder", isDirectory: true)
        let nestedDir = srcDir.appendingPathComponent("a/b", isDirectory: true)
        let emptyDir = srcDir.appendingPathComponent("empty", isDirectory: true)
        try fm.createDirectory(at: nestedDir, withIntermediateDirectories: true)
        try fm.createDirectory(at: emptyDir, withIntermediateDirectories: true)
        let viData = Data("Tiếng Việt trong thư mục Mac ↔ Win".utf8)
        try viData.write(to: nestedDir.appendingPathComponent("readme.txt"))

        var dirPackets: [(UInt8, Data)] = []
        let sentDirSha = try BTBulkStreamProtocol.streamDirectory(at: srcDir) { raw in
            dirPackets.append((raw[0], raw.dropFirst(5)))
        }
        var dirIdx = 0
        let dstDir = tmp.appendingPathComponent("DstFolder", isDirectory: true)
        let recvDirSha = try BTBulkStreamProtocol.receiveDirectory(to: dstDir) {
            let p = dirPackets[dirIdx]
            dirIdx += 1
            return p
        }
        XCTAssertEqual(sentDirSha, recvDirSha)
        XCTAssertTrue(fm.fileExists(atPath: dstDir.appendingPathComponent("empty").path))
        XCTAssertEqual(try Data(contentsOf: dstDir.appendingPathComponent("a/b/readme.txt")), viData)
    }

    func testPairingUriAndSingleUseClaimAndParser() throws {
        let fp = String(repeating: "a", count: 64)
        let uri = BTPairingManager.buildPairingURI(
            pcName: "Hackintosh Mac",
            fingerprintHex: fp,
            port: 23453,
            hosts: ["192.168.1.50"],
            oneTimeCode: "code123"
        )
        XCTAssertTrue(uri.hasPrefix("backthread://pair#v=1"))
        XCTAssertTrue(uri.contains("&fp=" + fp))
        XCTAssertTrue(uri.contains("&port=23453"))
        XCTAssertTrue(uri.contains("&c=code123"))

        let parsed = BTPairingURIParser.parse(uri)
        XCTAssertEqual(parsed?.pcName, "Hackintosh Mac")
        XCTAssertEqual(parsed?.fingerprintHex, fp)
        XCTAssertEqual(parsed?.port, 23453)
        XCTAssertEqual(parsed?.hosts, ["192.168.1.50"])
        XCTAssertEqual(parsed?.oneTimeCode, "code123")
        XCTAssertNil(BTPairingURIParser.parse("https://example.com"))

        let key = Data(repeating: 0x42, count: 32)
        let p1 = BTAuth.proof(key: key, role: "host", serverNonce: String(repeating: "0", count: 64), clientNonce: String(repeating: "1", count: 64))
        XCTAssertEqual(p1.count, 64)
        XCTAssertTrue(BTAuth.constantTimeEqual(p1, p1))
    }

    func testPcmPackerProducesExact3840BytePacketsAt48kAnd441k() {
        let packer = BTPcmPacker()
        let samples48k = [Float](repeating: 0.25, count: 960 * 2)
        let pkts48 = samples48k.withUnsafeBufferPointer {
            packer.appendInterleavedFloat32(samples: $0, sampleRate: 48_000.0, channels: 2)
        }
        XCTAssertEqual(pkts48.count, 1)
        XCTAssertEqual(pkts48[0].count, 3840)

        packer.reset()
        let samples44k = [Float](repeating: 0.5, count: 1764 * 2)
        let pkts44 = samples44k.withUnsafeBufferPointer {
            packer.appendInterleavedFloat32(samples: $0, sampleRate: 44_100.0, channels: 2)
        }
        XCTAssertGreaterThanOrEqual(pkts44.count, 1)
        for p in pkts44 {
            XCTAssertEqual(p.count, 3840)
        }
    }

    func testNotificationDeduperSuppressesDuplicatesWithin5Seconds() {
        let deduper = BTNotificationDeduper(windowSeconds: 5.0)
        let t0 = Date(timeIntervalSince1970: 1000)
        let n1 = BTBridgedNotification(bundleId: "com.apple.mail", appName: "Mail", title: "Hi", body: "Body text")
        let n2 = BTBridgedNotification(bundleId: "COM.APPLE.MAIL", appName: "Mail", title: "Hi", body: "Body text")

        XCTAssertTrue(deduper.shouldAccept(n1, now: t0))
        XCTAssertFalse(deduper.shouldAccept(n2, now: t0.addingTimeInterval(2.5)))
        XCTAssertTrue(deduper.shouldAccept(n2, now: t0.addingTimeInterval(5.1)))
    }

    func testRemoteAddressNormalizationItemNameGuardAndResolvedUrlAlignment() throws {
        // 1. Network.framework interface scope & IPv4-mapped IPv6 cleanup
        XCTAssertEqual(BTTlsHostServer.normalizeRemoteAddress("192.168.1.55%en0"), "192.168.1.55")
        XCTAssertEqual(BTTlsHostServer.normalizeRemoteAddress("::ffff:192.168.1.55%en0"), "192.168.1.55")
        XCTAssertEqual(BTTlsHostServer.normalizeRemoteAddress("::ffff:100.64.0.12"), "100.64.0.12")
        XCTAssertEqual(BTTlsHostServer.normalizeRemoteAddress("127.0.0.1"), "127.0.0.1")

        // 2. Sanitize item names / transferIds against traversal
        for bad in ["../pwn", "a/b", "a\\b", "CON", "NUL.txt", "bad:stream", "", ".."] {
            XCTAssertThrowsError(try BTBulkPathGuard.sanitizeItemName(bad), "Should reject \(bad)")
        }
        XCTAssertEqual(try BTBulkPathGuard.sanitizeItemName("Tiếng Việt.pdf"), "Tiếng Việt.pdf")

        // 3. inspectLocalURLsWithResolved skips missing files without shifting subsequent indices
        let fm = FileManager.default
        let tmp = fm.temporaryDirectory.appendingPathComponent("bt-align-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: tmp) }

        let missing = tmp.appendingPathComponent("missing.bin")
        let real = tmp.appendingPathComponent("real.bin")
        try Data("payload-ok".utf8).write(to: real)

        let inspected = try BTBulkStreamProtocol.inspectLocalURLsWithResolved([missing, real])
        XCTAssertEqual(inspected.items.count, 1)
        XCTAssertEqual(inspected.resolvedURLs.count, 1)
        XCTAssertEqual(inspected.items[0].index, 0)
        XCTAssertEqual(inspected.items[0].name, "real.bin")
        XCTAssertEqual(inspected.resolvedURLs[0].lastPathComponent, "real.bin")

        // 4. Live loopback BTBulkTlsServer <-> BTBulkTlsClient Peer-to-Master distinct sessionKey test
        let identity = try BTLanIdentityStore.loadOrCreateIdentity(directory: tmp.appendingPathComponent("id", isDirectory: true), hostName: "TestMacPeer")
        let masterKey = Data((0..<32).map { UInt8(($0 &* 7) & 0xFF) })
        XCTAssertNotEqual(identity.sessionKey, masterKey)

        let bulkServer = BTBulkTlsServer(identity: identity, controlPort: 0)
        bulkServer.sessionKeyResolver = { remoteId in
            remoteId?.caseInsensitiveCompare("win-master-01") == .orderedSame ? masterKey : nil
        }
        try bulkServer.start()
        defer { bulkServer.stop() }
        XCTAssertGreaterThan(bulkServer.boundPort, 0)

        let offer = try bulkServer.registerOffer(
            transferId: "mac-peer-offer-1",
            sourceNodeId: identity.pcId,
            targetNodeId: "win-master-01",
            bulkHost: "127.0.0.1",
            urls: [missing, real]
        )
        XCTAssertEqual(offer.items.count, 1)

        let pulledURL = tmp.appendingPathComponent("pulled/real.bin")
        let pulledSha = try BTBulkTlsClient.pullItemSync(
            host: "127.0.0.1",
            bulkPort: bulkServer.boundPort,
            expectedFingerprintHex: identity.fingerprintHex,
            sessionKey: masterKey,
            deviceId: "win-master-01",
            deviceName: "WinMaster",
            transferId: offer.transferId,
            itemIndex: 0,
            isDirectory: false,
            destinationURL: pulledURL
        )
        XCTAssertEqual(pulledSha.count, 64)
        XCTAssertEqual(try Data(contentsOf: pulledURL), Data("payload-ok".utf8))

        // Wrong key for win-master-01 must fail HMAC auth
        let badURL = tmp.appendingPathComponent("pulled/should-fail.bin")
        XCTAssertThrowsError(try BTBulkTlsClient.pullItemSync(
            host: "127.0.0.1",
            bulkPort: bulkServer.boundPort,
            expectedFingerprintHex: identity.fingerprintHex,
            sessionKey: identity.sessionKey,
            deviceId: "win-master-01",
            deviceName: "WinMaster",
            transferId: offer.transferId,
            itemIndex: 0,
            isDirectory: false,
            destinationURL: badURL
        ))
    }

    func testBulkServerHandlesIncomingPushWithSha256() throws {
        let fm = FileManager.default
        let tmp = fm.temporaryDirectory.appendingPathComponent("bt-push-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: tmp) }

        let identity = try BTLanIdentityStore.loadOrCreateIdentity(directory: tmp.appendingPathComponent("id", isDirectory: true), hostName: "TestMacHub")
        let srcFile = tmp.appendingPathComponent("iphone-photo.png")
        let payload = Data("iPhone -> Mac Bulk Push UTF-8 + Binary Payload 🚀".utf8)
        try payload.write(to: srcFile)

        let pushedDst = tmp.appendingPathComponent("staged/iphone-photo.png")
        let pushDone = DispatchSemaphore(value: 0)
        let server = BTBulkTlsServer(identity: identity, controlPort: 0)
        server.onIncomingPush = { _, _, isDir, readPacket in
            defer { pushDone.signal() }
            XCTAssertFalse(isDir)
            _ = try BTBulkStreamProtocol.receiveFile(to: pushedDst, readPacket: readPacket)
        }
        try server.start()
        defer { server.stop() }

        let pushSha = try BTBulkTlsClient.pushItemSync(
            host: "127.0.0.1",
            bulkPort: server.boundPort,
            expectedFingerprintHex: identity.fingerprintHex,
            sessionKey: identity.sessionKey,
            deviceId: "ios-peer-01",
            deviceName: "iPhone 7",
            transferId: "ios-push-1",
            itemIndex: 0,
            isDirectory: false,
            sourceURL: srcFile
        )
        XCTAssertEqual(pushSha.count, 64)
        XCTAssertEqual(pushDone.wait(timeout: .now() + 5), .success)
        XCTAssertEqual(try Data(contentsOf: pushedDst), payload)
    }

    private final class DummyPromiseDelegate: NSObject, NSFilePromiseProviderDelegate {
        func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, fileNameForType fileType: String) -> String {
            "sample.png"
        }
        func filePromiseProvider(_ filePromiseProvider: NSFilePromiseProvider, writePromiseTo url: URL, completionHandler: @escaping ((any Error)?) -> Void) {
            completionHandler(nil)
        }
    }

    func testHybridFilePromiseProviderFileUrlAdvertisement() {
        let pb = NSPasteboard.withUniqueName()
        let delegate = DummyPromiseDelegate()
        let stagedURL = URL(fileURLWithPath: "/tmp/backthread-staged-sample.png")
        let stagedProvider = BTHybridFilePromiseProvider(fileType: "public.png", delegate: delegate) { stagedURL }
        let stagedTypes = stagedProvider.writableTypes(for: pb)
        XCTAssertTrue(stagedTypes.contains(.fileURL))
        XCTAssertEqual(stagedProvider.pasteboardPropertyList(forType: .fileURL) as? String, stagedURL.absoluteString)

        let unstagedProvider = BTHybridFilePromiseProvider(fileType: "public.png", delegate: delegate) { nil }
        let unstagedTypes = unstagedProvider.writableTypes(for: pb)
        XCTAssertFalse(unstagedTypes.contains(.fileURL))
        XCTAssertNil(unstagedProvider.pasteboardPropertyList(forType: .fileURL))
    }

    func testSpatialDspViaCBTWire() {
        var st = BTSpatialState()
        bt_spatial_init(&st, BT_SPATIAL_SUB)
        var lo = [Int16](repeating: 0, count: 1600 * 2)
        for i in 0..<1600 {
            let s = Int16(16000.0 * sin(2.0 * Double.pi * 60.0 * Double(i) / 48000.0))
            lo[i * 2] = s
            lo[i * 2 + 1] = s
        }
        lo.withUnsafeMutableBufferPointer { buf in
            bt_spatial_apply_s16(&st, buf.baseAddress, 1600)
        }
        let peakLo = lo[1600..<3200].map { abs(Int($0)) }.max() ?? 0
        XCTAssertGreaterThan(peakLo, 11000)

        bt_spatial_reset(&st)
        var hi = [Int16](repeating: 0, count: 1600 * 2)
        for i in 0..<1600 {
            let s = Int16(16000.0 * sin(2.0 * Double.pi * 2000.0 * Double(i) / 48000.0))
            hi[i * 2] = s
            hi[i * 2 + 1] = s
        }
        hi.withUnsafeMutableBufferPointer { buf in
            bt_spatial_apply_s16(&st, buf.baseAddress, 1600)
        }
        let peakHi = hi[1600..<3200].map { abs(Int($0)) }.max() ?? 0
        XCTAssertLessThan(peakHi, 800)

        bt_spatial_set_role(&st, BT_SPATIAL_FL)
        var fl: [Int16] = [10000, -5000]
        fl.withUnsafeMutableBufferPointer { buf in
            bt_spatial_apply_s16(&st, buf.baseAddress, 1)
        }
        XCTAssertEqual(fl[0], 10000)
        XCTAssertEqual(fl[1], 10000)
    }

    func testMacAudioReceiverRingDelayAndSpatialRole() {
        let receiver = BTAudioReceiverMac()
        receiver.configureStream(primeMs: 20, ringCapacityMs: 400)
        receiver.setAdditionalDelayMs(20, enabled: true) // total prime = 40ms = 1920 frames
        receiver.setSpatialRole(BT_SPATIAL_FL)

        // Push 20ms (960 frames) -> still below 40ms prime -> renders silence
        var packet20ms = Data(count: 960 * 4)
        packet20ms.withUnsafeMutableBytes { raw in
            let s = raw.bindMemory(to: Int16.self)
            for f in 0..<960 {
                s[f * 2] = 6000
                s[f * 2 + 1] = -2000
            }
        }
        receiver.enqueuePcm(packet20ms)
        let early = receiver.renderPcmFrames(count: 480)
        XCTAssertEqual(early.max() ?? 0, 0)

        // Push another 20ms (total 40ms buffered) -> primes & outputs FL=6000 on both channels
        receiver.enqueuePcm(packet20ms)
        let ready = receiver.renderPcmFrames(count: 480)
        XCTAssertEqual(ready[0], 6000)
        XCTAssertEqual(ready[1], 6000)

        // Play Ting overlays chime even when ring is quiet
        receiver.playTing(freqHz: 659, durationMs: 120)
        let chime = receiver.renderPcmFrames(count: 480)
        let maxAbs = chime.map { abs(Int($0)) }.max() ?? 0
        XCTAssertGreaterThan(maxAbs, 4000)
    }

    func testSurroundCoordinatorFiveSpeakerAlignmentAndSweepOrder() {
        let coord = BTSurroundCoordinator(configURL: nil)
        coord.registerOrUpdateSpeaker(nodeId: BTSurroundCoordinator.localSpeakerId, displayName: "Mac", deviceKind: "macos", route: "Mac", isLocalMac: true, canBeAudioSource: true, estimatedLatencyMs: 24)
        coord.registerOrUpdateSpeaker(nodeId: "win-pc2", displayName: "Windows PC 2", deviceKind: "windows", route: "Wi-Fi", isLocalMac: false, canBeAudioSource: true, estimatedLatencyMs: 50)
        coord.registerOrUpdateSpeaker(nodeId: "ios-1", displayName: "iPhone 7", deviceKind: "ios", route: "USB", isLocalMac: false, canBeAudioSource: false, estimatedLatencyMs: 48)
        coord.registerOrUpdateSpeaker(nodeId: "ios-2", displayName: "iPhone 6s Plus", deviceKind: "ios", route: "Wi-Fi", isLocalMac: false, canBeAudioSource: false, estimatedLatencyMs: 92)
        coord.registerOrUpdateSpeaker(nodeId: "ios-3", displayName: "iPhone 6", deviceKind: "ios", route: "Wi-Fi", isLocalMac: false, canBeAudioSource: false, estimatedLatencyMs: 80)

        coord.setEnabled(true)
        coord.applyPreset("5.1")
        coord.updateSpeaker(nodeId: "ios-1", delayOffsetMs: 120) // clamps to +50ms
        let clampedIos1 = coord.speakersSnapshot().first(where: { $0.nodeId == "ios-1" })
        XCTAssertEqual(clampedIos1?.delayOffsetMs, 50.0)

        // 48 + 50 = 98 ms becomes slowest remote device -> target >= 98 ms
        XCTAssertGreaterThanOrEqual(coord.targetGroupLatencyMs, 98.0)

        // Independent remote source makes local Mac delay-capable too
        coord.setAudioSource("win-pc2")
        XCTAssertEqual(coord.audioSourceNodeId, "win-pc2")
        let localMac = coord.speakersSnapshot().first(where: { $0.isLocalMac })
        XCTAssertGreaterThan(localMac?.appliedAdditionalDelayMs ?? 0, 50.0)

        // Verify sweep order FL -> Center -> FR -> SR -> SL
        let rolesInSweep = coord.buildSweepOrder().map { $0.role }
        XCTAssertEqual(rolesInSweep, ["fl", "center", "fr", "sr", "sl"])
    }

    func testClipboardSyncAntiEchoAndHistoryBound() throws {
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("bt-clip-test-\(UUID().uuidString)")
        let sync = BTClipboardSyncMac(localDeviceId: "mac-1", localDeviceName: "Hackintosh", cacheDirectory: tmp)
        var sentCount = 0
        sync.onBroadcastMessage = { _ in sentCount += 1 }

        let w1 = sync.processLocalText("Copy 1")
        let wDup = sync.processLocalText("Copy 1")
        XCTAssertNotNil(w1)
        XCTAssertNil(wDup)
        XCTAssertEqual(sentCount, 1)

        // Remote payload from win-pc1 is accepted once, ignored on duplicate & suppressed if echoed locally
        let sha = BTClipboardSyncMac.sha256Hex(Data("From Windows".utf8))
        let remote: [String: Any] = [
            "originDeviceId": "win-pc1",
            "originName": "Main PC",
            "mime": "text/plain",
            "sha256": sha,
            "text": "From Windows"
        ]
        XCTAssertTrue(sync.handleWireMessage(remote, sourceNodeId: "win-pc1", writeToSystemPasteboard: false))
        XCTAssertFalse(sync.handleWireMessage(remote, sourceNodeId: "win-pc1", writeToSystemPasteboard: false))
        XCTAssertNil(sync.processLocalText("From Windows"))

        for i in 0..<24 {
            _ = sync.processLocalText("Item \(i)")
        }
        XCTAssertEqual(sync.currentHistory().count, 20)
        try? FileManager.default.removeItem(at: tmp)
    }

    func testPortalWireEncodeDecodeAndCompanionAutoProfile() throws {
        let jpeg = Data([0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9])
        let encoded = BTPortalWireCodec.encodePacket(portalId: 3, width: 640, height: 480, flags: 3, seq: 88, jpegPayload: jpeg)
        XCTAssertNotNil(encoded)
        XCTAssertEqual(encoded?.count, BTPortalWireCodec.headerSize + jpeg.count)

        let decoded = encoded.flatMap { BTPortalWireCodec.decodePacket($0) }
        XCTAssertNotNil(decoded)
        XCTAssertEqual(decoded?.header.portal_id, 3)
        XCTAssertEqual(decoded?.header.width, 640)
        XCTAssertEqual(decoded?.header.height, 480)
        XCTAssertEqual(decoded?.header.seq, 88)
        XCTAssertEqual(decoded?.jpeg, jpeg)

        XCTAssertEqual(BTCompanionSurfaceCoordinator.resolveAutoProfileId(appName: "Minecraft 1.21.1", bundleId: ""), "minecraft")
        XCTAssertEqual(BTCompanionSurfaceCoordinator.resolveAutoProfileId(appName: "Visual Studio Code", bundleId: "com.microsoft.VSCode"), "vscode")
        XCTAssertEqual(BTCompanionSurfaceCoordinator.resolveAutoProfileId(appName: "Finder", bundleId: "com.apple.finder"), "default")
    }
}
