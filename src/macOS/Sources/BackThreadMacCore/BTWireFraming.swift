import CBTWire
import Foundation

public enum BTLogicalChannel: UInt16, Sendable {
    case control = 1
    case audio = 2
    case media = 3
    case notifications = 4
    case jobs = 5
    case files = 6
    case diagnostics = 7
    case input = 8
}

public struct BTWireFrame: Sendable {
    public let channel: BTLogicalChannel
    public let sequence: UInt32
    public let timestamp: UInt64
    public let payload: Data

    public init(channel: BTLogicalChannel, sequence: UInt32, timestamp: UInt64 = 0, payload: Data) {
        self.channel = channel
        self.sequence = sequence
        self.timestamp = timestamp
        self.payload = payload
    }
}

public enum BTWireError: Error, LocalizedError {
    case invalidHeader
    case payloadTooLarge
    case invalidEnvelope
    case invalidInputFrame

    public var errorDescription: String? {
        switch self {
        case .invalidHeader: return "Invalid BTH1 wire header"
        case .payloadTooLarge: return "BTH1 payload exceeds channel limit"
        case .invalidEnvelope: return "Invalid BTH1 JSON message envelope"
        case .invalidInputFrame: return "Invalid BTH1 channel 8 binary input frame"
        }
    }
}

public enum BTWireCodec {
    public static let headerSize = Int(BT_HEADER_SIZE)

    public static func encodeFrame(_ frame: BTWireFrame) throws -> Data {
        var hdr = BTHeader(
            length: UInt32(frame.payload.count),
            channel: frame.channel.rawValue,
            sequence: frame.sequence,
            timestamp: frame.timestamp
        )
        var out = Data(count: headerSize + frame.payload.count)
        let rc = out.withUnsafeMutableBytes { rawBuf -> Int32 in
            guard let ptr = rawBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return -1 }
            return bt_header_encode(ptr, &hdr)
        }
        guard rc == 0 else { throw BTWireError.payloadTooLarge }
        out.replaceSubrange(headerSize..<(headerSize + frame.payload.count), with: frame.payload)
        return out
    }

    public static func decodeHeader(_ headerBytes: Data) throws -> BTHeader {
        guard headerBytes.count == headerSize else { throw BTWireError.invalidHeader }
        var hdr = BTHeader()
        let rc = headerBytes.withUnsafeBytes { rawBuf -> Int32 in
            guard let ptr = rawBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return -1 }
            return bt_header_decode(ptr, &hdr)
        }
        guard rc == 0 else { throw BTWireError.invalidHeader }
        return hdr
    }

    public static func encodeMessage(type: String, body: [String: Any] = [:], id: String? = nil, replyTo: String? = nil) throws -> Data {
        var dict: [String: Any] = [
            "type": type,
            "body": body
        ]
        if let id { dict["id"] = id }
        if let replyTo { dict["replyTo"] = replyTo }
        return try JSONSerialization.data(withJSONObject: dict, options: [])
    }

    public static func decodeMessage(_ payload: Data) throws -> (type: String, id: String?, replyTo: String?, body: [String: Any]) {
        guard let obj = try JSONSerialization.jsonObject(with: payload, options: []) as? [String: Any],
              let type = obj["type"] as? String,
              !type.isEmpty, type.count <= 80,
              let body = obj["body"] as? [String: Any] else {
            throw BTWireError.invalidEnvelope
        }
        let id = obj["id"] as? String
        let replyTo = obj["replyTo"] as? String
        return (type, id, replyTo, body)
    }
}

// MARK: - Channel 8 Compact 24-byte C11 Input Wire Codec (bt_input_wire.h/.c)

public enum BTInputEventKind: UInt8, Sendable {
    case mouseRel = 1
    case mouseAbs = 2
    case mouseButton = 3
    case mouseWheel = 4
    case key = 5
    case unicodeText = 6
    case edgeEnter = 7
    case edgeExit = 8
    case heartbeat = 9
    case releaseAll = 10
}

public enum BTScreenEdge: UInt16, CaseIterable, Sendable, Codable {
    case left = 0
    case right = 1
    case top = 2
    case bottom = 3

    public var opposite: BTScreenEdge {
        switch self {
        case .left: return .right
        case .right: return .left
        case .top: return .bottom
        case .bottom: return .top
        }
    }
}

public struct BTInputFlags: OptionSet, Sendable {
    public let rawValue: UInt16
    public init(rawValue: UInt16) { self.rawValue = rawValue }

    public static let pressed     = BTInputFlags(rawValue: UInt16(BT_INPUT_FLAG_PRESSED))
    public static let repeatKey   = BTInputFlags(rawValue: UInt16(BT_INPUT_FLAG_REPEAT))
    public static let highRes     = BTInputFlags(rawValue: UInt16(BT_INPUT_FLAG_HIGHRES))
    public static let swapCtrlCmd = BTInputFlags(rawValue: UInt16(BT_INPUT_FLAG_SWAP_CTRLCMD))
}

public struct BTInputModifiers: OptionSet, Sendable {
    public let rawValue: UInt16
    public init(rawValue: UInt16) { self.rawValue = rawValue }

    public static let leftCtrl   = BTInputModifiers(rawValue: UInt16(BT_MOD_LCTRL))
    public static let leftShift  = BTInputModifiers(rawValue: UInt16(BT_MOD_LSHIFT))
    public static let leftAlt    = BTInputModifiers(rawValue: UInt16(BT_MOD_LALT))
    public static let leftMeta   = BTInputModifiers(rawValue: UInt16(BT_MOD_LMETA))
    public static let rightCtrl  = BTInputModifiers(rawValue: UInt16(BT_MOD_RCTRL))
    public static let rightShift = BTInputModifiers(rawValue: UInt16(BT_MOD_RSHIFT))
    public static let rightAlt   = BTInputModifiers(rawValue: UInt16(BT_MOD_RALT))
    public static let rightMeta  = BTInputModifiers(rawValue: UInt16(BT_MOD_RMETA))
    public static let capsLock   = BTInputModifiers(rawValue: UInt16(BT_MOD_CAPSLOCK))
    public static let numLock    = BTInputModifiers(rawValue: UInt16(BT_MOD_NUMLOCK))
}

public enum BTMouseButtonId {
    public static let left: UInt16   = UInt16(BT_MOUSE_BUTTON_LEFT)
    public static let right: UInt16  = UInt16(BT_MOUSE_BUTTON_RIGHT)
    public static let middle: UInt16 = UInt16(BT_MOUSE_BUTTON_MIDDLE)
    public static let x1: UInt16     = UInt16(BT_MOUSE_BUTTON_X1)
    public static let x2: UInt16     = UInt16(BT_MOUSE_BUTTON_X2)
}

public struct BTInputPayload: Sendable, Equatable {
    public var kind: BTInputEventKind
    public var flags: UInt16
    public var hidUsage: UInt16
    public var modifiers: BTInputModifiers
    public var dx: Int32
    public var dy: Int32
    public var eventTimeUs: UInt64
    public var unicodeText: String?

    public init(
        kind: BTInputEventKind,
        flags: UInt16 = 0,
        hidUsage: UInt16 = 0,
        modifiers: BTInputModifiers = [],
        dx: Int32 = 0,
        dy: Int32 = 0,
        eventTimeUs: UInt64 = 0,
        unicodeText: String? = nil
    ) {
        self.kind = kind
        self.flags = flags
        self.hidUsage = hidUsage
        self.modifiers = modifiers
        self.dx = dx
        self.dy = dy
        self.eventTimeUs = eventTimeUs
        self.unicodeText = unicodeText
    }
}

public enum BTInputWireCodec {
    public static let headerSize = Int(BT_INPUT_HEADER_SIZE)

    public static func encode(_ payload: BTInputPayload) throws -> Data {
        var ev = BTInputEvent(
            version: UInt8(BT_INPUT_VERSION),
            kind: payload.kind.rawValue,
            flags: payload.flags,
            hid_usage: payload.hidUsage,
            modifiers: payload.modifiers.rawValue,
            dx: payload.dx,
            dy: payload.dy,
            event_time_us: payload.eventTimeUs
        )

        let textData = payload.unicodeText.map { Data($0.utf8) } ?? Data()
        var out = Data(count: headerSize + textData.count)
        var written: Int = 0
        let rc: Int32 = out.withUnsafeMutableBytes { outBuf in
            guard let outPtr = outBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return -1 }
            if textData.isEmpty {
                return bt_input_encode(outPtr, outBuf.count, &ev, nil, 0, &written)
            }
            return textData.withUnsafeBytes { txtBuf in
                let txtPtr = txtBuf.baseAddress?.assumingMemoryBound(to: UInt8.self)
                return bt_input_encode(outPtr, outBuf.count, &ev, txtPtr, textData.count, &written)
            }
        }
        guard rc == 0 else { throw BTWireError.invalidInputFrame }
        if written < out.count {
            out.removeSubrange(written..<out.count)
        }
        return out
    }

    public static func decode(_ data: Data) throws -> BTInputPayload {
        var ev = BTInputEvent()
        var textString: String?
        let rc: Int32 = data.withUnsafeBytes { rawBuf in
            guard let inPtr = rawBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return -1 }
            var utf8Ptr: UnsafePointer<UInt8>?
            var utf8Len: Int = 0
            let status = bt_input_decode(inPtr, rawBuf.count, &ev, &utf8Ptr, &utf8Len)
            if status == 0, let utf8Ptr, utf8Len > 0 {
                let slice = Data(bytes: utf8Ptr, count: utf8Len)
                textString = String(data: slice, encoding: .utf8)
                if textString == nil { return -1 }
            }
            return status
        }
        guard rc == 0, let kind = BTInputEventKind(rawValue: ev.kind) else {
            throw BTWireError.invalidInputFrame
        }
        return BTInputPayload(
            kind: kind,
            flags: ev.flags,
            hidUsage: ev.hid_usage,
            modifiers: BTInputModifiers(rawValue: ev.modifiers),
            dx: ev.dx,
            dy: ev.dy,
            eventTimeUs: ev.event_time_us,
            unicodeText: textString
        )
    }
}
