import Foundation

public struct BTPairingSession: Sendable {
    public let oneTimeCode: String
    public let pairingURI: String
    public let checkCode: String
    public let hosts: [String]
    public let port: Int
    public let expiresAt: Date
}

public final class BTPairingManager: @unchecked Sendable {
    public static let defaultLifetimeSeconds: TimeInterval = 300
    public static let maxFailures = 10

    private let lock = NSLock()
    private var activeCode: String?
    private var expiresAt: Date = .distantPast
    private var failures = 0

    public init() {}

    public func createSession(identity: BTHostIdentity, port: Int, hosts: [String], now: Date = Date()) -> BTPairingSession {
        var bytes = [UInt8](repeating: 0, count: 16)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        let code = Data(bytes).base64EncodedString()
            .replacingOccurrences(of: "=", with: "")
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
        let exp = now.addingTimeInterval(Self.defaultLifetimeSeconds)

        lock.lock()
        activeCode = code
        expiresAt = exp
        failures = 0
        lock.unlock()

        let uri = Self.buildPairingURI(
            pcName: identity.pcName,
            fingerprintHex: identity.fingerprintHex,
            port: port,
            hosts: hosts,
            oneTimeCode: code
        )
        return BTPairingSession(
            oneTimeCode: code,
            pairingURI: uri,
            checkCode: identity.checkCode,
            hosts: hosts,
            port: port,
            expiresAt: exp
        )
    }

    public func claim(code: String?, now: Date = Date()) -> Bool {
        guard let code, !code.isEmpty, code.count <= 64 else { return false }
        lock.lock()
        defer { lock.unlock() }

        guard let expected = activeCode else { return false }
        if now > expiresAt {
            activeCode = nil
            return false
        }
        guard BTAuth.constantTimeEqual(code, expected) else {
            failures += 1
            if failures >= Self.maxFailures {
                activeCode = nil
            }
            return false
        }
        activeCode = nil
        return true
    }

    public static func buildPairingURI(
        pcName: String,
        fingerprintHex: String,
        port: Int,
        hosts: [String],
        oneTimeCode: String
    ) -> String {
        let encName = pcName.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? pcName
        let encHosts = hosts
            .map { $0.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? $0 }
            .joined(separator: ",")
        let encCode = oneTimeCode.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? oneTimeCode
        return "backthread://pair#v=1&pc=\(encName)&fp=\(fingerprintHex.lowercased())&port=\(port)&h=\(encHosts)&c=\(encCode)"
    }
}
