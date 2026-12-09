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

    func testPairingUriAndSingleUseClaim() throws {
        let uri = BTPairingManager.buildPairingURI(
            pcName: "Hackintosh Mac",
            fingerprintHex: String(repeating: "a", count: 64),
            port: 23453,
            hosts: ["192.168.1.50"],
            oneTimeCode: "code123"
        )
        XCTAssertTrue(uri.hasPrefix("backthread://pair#v=1"))
        XCTAssertTrue(uri.contains("&fp=" + String(repeating: "a", count: 64)))
        XCTAssertTrue(uri.contains("&port=23453"))
        XCTAssertTrue(uri.contains("&c=code123"))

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
        let samples44k = [Float](repeating: 0.5, count: 1764 * 2) // 40ms at 44.1kHz -> ~2 packets at 48kHz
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
}
