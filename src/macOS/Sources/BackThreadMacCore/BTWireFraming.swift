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

    public var errorDescription: String? {
        switch self {
        case .invalidHeader: return "Invalid BTH1 wire header"
        case .payloadTooLarge: return "BTH1 payload exceeds channel limit"
        case .invalidEnvelope: return "Invalid BTH1 JSON message envelope"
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
