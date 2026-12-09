import CryptoKit
import Darwin
import Foundation
import Security

public struct BTHostIdentity: @unchecked Sendable {
    public let secIdentity: SecIdentity
    public let fingerprintHex: String
    public let pcId: String
    public let checkCode: String
    public let pcName: String
    public let sessionKey: Data
    public let sessionKeyHex: String
}

public enum BTLanIdentityStore {
    public static func defaultSupportDirectory() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return appSupport.appendingPathComponent("BackThread", isDirectory: true)
    }

    public static func loadOrCreateIdentity(directory: URL = defaultSupportDirectory(), hostName: String? = nil) throws -> BTHostIdentity {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)

        let pcName = (hostName?.trimmingCharacters(in: .whitespacesAndNewlines)).flatMap { $0.isEmpty ? nil : $0 }
            ?? Host.current().localizedName
            ?? ProcessInfo.processInfo.hostName

        let p12URL = directory.appendingPathComponent("lan-host.p12")
        let keyURL = directory.appendingPathComponent("session.key")
        let passphrase = "backthread-lan-identity"

        let sessionKeyHex = try loadOrCreateSessionKeyHex(at: keyURL)
        guard let sessionKey = BTAuth.dataFromHex(sessionKeyHex), sessionKey.count == 32 else {
            throw NSError(domain: "BackThread.Identity", code: 1, userInfo: [NSLocalizedDescriptionKey: "Invalid session key"])
        }

        if let existing = try? importPkcs12(from: p12URL, passphrase: passphrase) {
            let fp = try leafFingerprintHex(for: existing)
            return BTHostIdentity(
                secIdentity: existing,
                fingerprintHex: fp,
                pcId: String(fp.prefix(16)),
                checkCode: humanCheckCode(from: fp),
                pcName: pcName,
                sessionKey: sessionKey,
                sessionKeyHex: sessionKeyHex
            )
        }

        try generatePkcs12(at: p12URL, commonName: "BackThread Host (\(pcName))", passphrase: passphrase)
        let imported = try importPkcs12(from: p12URL, passphrase: passphrase)
        let fp = try leafFingerprintHex(for: imported)
        return BTHostIdentity(
            secIdentity: imported,
            fingerprintHex: fp,
            pcId: String(fp.prefix(16)),
            checkCode: humanCheckCode(from: fp),
            pcName: pcName,
            sessionKey: sessionKey,
            sessionKeyHex: sessionKeyHex
        )
    }

    public static func humanCheckCode(from fingerprint: String) -> String {
        let up = fingerprint.uppercased()
        guard up.count >= 8 else { return up }
        let idx4 = up.index(up.startIndex, offsetBy: 4)
        let idx8 = up.index(up.startIndex, offsetBy: 8)
        return "\(up[..<idx4]) \(up[idx4..<idx8])"
    }

    public static func reachableLanIPv4Addresses() -> [String] {
        var result: [String] = []
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return [] }
        defer { freeifaddrs(ifaddr) }

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let current = ptr {
            defer { ptr = current.pointee.ifa_next }
            let flags = Int32(current.pointee.ifa_flags)
            guard (flags & IFF_UP) != 0, (flags & IFF_LOOPBACK) == 0,
                  let addr = current.pointee.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET) else {
                continue
            }

            var hostname = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            let len = socklen_t(addr.pointee.sa_len)
            if getnameinfo(addr, len, &hostname, socklen_t(hostname.count), nil, 0, NI_NUMERICHOST) == 0 {
                let ip = String(cString: hostname)
                if !ip.hasPrefix("169.254.") && !result.contains(ip) {
                    result.append(ip)
                }
            }
        }
        return result
    }

    private static func loadOrCreateSessionKeyHex(at url: URL) throws -> String {
        if let existing = try? String(contentsOf: url, encoding: .ascii).trimmingCharacters(in: .whitespacesAndNewlines),
           BTAuth.isHex(existing, byteCount: 32) {
            return existing.lowercased()
        }
        let created = BTAuth.randomHex32Bytes()
        try created.write(to: url, atomically: true, encoding: .ascii)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        return created
    }

    private static func generatePkcs12(at p12URL: URL, commonName: String, passphrase: String) throws {
        let tmpDir = FileManager.default.temporaryDirectory.appendingPathComponent("bt-cert-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tmpDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmpDir) }

        let keyURL = tmpDir.appendingPathComponent("key.pem")
        let certURL = tmpDir.appendingPathComponent("cert.pem")

        try runOpenSSL(["req", "-x509", "-newkey", "rsa:2048", "-nodes",
                        "-keyout", keyURL.path,
                        "-out", certURL.path,
                        "-days", "3650",
                        "-subj", "/CN=\(commonName)"])
        try runOpenSSL(["pkcs12", "-export",
                        "-inkey", keyURL.path,
                        "-in", certURL.path,
                        "-out", p12URL.path,
                        "-passout", "pass:\(passphrase)"])
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: p12URL.path)
    }

    private static func runOpenSSL(_ args: [String]) throws {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/openssl")
        proc.arguments = args
        let errPipe = Pipe()
        proc.standardError = errPipe
        try proc.run()
        proc.waitUntilExit()
        if proc.terminationStatus != 0 {
            let err = String(data: errPipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
            throw NSError(domain: "BackThread.Identity", code: Int(proc.terminationStatus), userInfo: [
                NSLocalizedDescriptionKey: "openssl failed: \(err)"
            ])
        }
    }

    private static func importPkcs12(from url: URL, passphrase: String) throws -> SecIdentity {
        let p12Data = try Data(contentsOf: url)
        var items: CFArray?
        let options: NSDictionary = [kSecImportExportPassphrase as NSString: passphrase]
        let status = SecPKCS12Import(p12Data as CFData, options, &items)
        guard status == errSecSuccess,
              let list = items as? [[String: Any]],
              let first = list.first,
              let identityObj = first[kSecImportItemIdentity as String] else {
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(status), userInfo: [
                NSLocalizedDescriptionKey: "SecPKCS12Import failed (\(status))"
            ])
        }
        return (identityObj as! SecIdentity)
    }

    private static func leafFingerprintHex(for identity: SecIdentity) throws -> String {
        var cert: SecCertificate?
        let status = SecIdentityCopyCertificate(identity, &cert)
        guard status == errSecSuccess, let cert else {
            throw NSError(domain: NSOSStatusErrorDomain, code: Int(status), userInfo: [
                NSLocalizedDescriptionKey: "SecIdentityCopyCertificate failed"
            ])
        }
        let der = SecCertificateCopyData(cert) as Data
        let digest = SHA256.hash(data: der)
        return digest.map { String(format: "%02x", $0) }.joined()
    }
}
