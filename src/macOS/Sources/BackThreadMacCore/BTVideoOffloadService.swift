import Foundation

public struct BTResolvedStream: Sendable {
    public let originalUrl: URL
    public let streamUrl: URL
    public let title: String
    public let artist: String
    public let provider: String
    public let mimeType: String
    public let startSeconds: Double
}

public enum BTVideoOffloadError: Error, LocalizedError {
    case ytDlpNotFound
    case invalidUrl
    case resolveFailed(String)

    public var errorDescription: String? {
        switch self {
        case .ytDlpNotFound:
            return "Không tìm thấy yt-dlp (cài qua 'brew install yt-dlp' hoặc chỉ định đường dẫn)."
        case .invalidUrl:
            return "URL video không hợp lệ (cần http:// hoặc https://)."
        case .resolveFailed(let msg):
            return "yt-dlp lỗi: \(msg)"
        }
    }
}

public final class BTVideoOffloadService: @unchecked Sendable {
    public init() {}

    public func findYtDlpBinary(customPath: String? = nil) -> String? {
        if let customPath, !customPath.isEmpty, FileManager.default.isExecutableFile(atPath: customPath) {
            return customPath
        }
        let candidates = [
            "/opt/homebrew/bin/yt-dlp",
            "/usr/local/bin/yt-dlp",
            "/usr/bin/yt-dlp"
        ]
        for path in candidates where FileManager.default.isExecutableFile(atPath: path) {
            return path
        }
        if let pathEnv = ProcessInfo.processInfo.environment["PATH"] {
            for dir in pathEnv.split(separator: ":") {
                let candidate = String(dir) + "/yt-dlp"
                if FileManager.default.isExecutableFile(atPath: candidate) {
                    return candidate
                }
            }
        }
        return nil
    }

    public func resolveStream(urlString: String, qualityCap: String = "auto", customYtDlpPath: String? = nil) async throws -> BTResolvedStream {
        guard let inputUrl = URL(string: urlString.trimmingCharacters(in: .whitespacesAndNewlines)),
              let scheme = inputUrl.scheme?.lowercased(),
              scheme == "http" || scheme == "https" else {
            throw BTVideoOffloadError.invalidUrl
        }

        guard let binary = findYtDlpBinary(customPath: customYtDlpPath) else {
            throw BTVideoOffloadError.ytDlpNotFound
        }

        let formatSelector: String
        switch qualityCap {
        case "720p":
            formatSelector = "best[height<=720][ext=mp4][protocol=https]/best[height<=720][protocol=https]/best[protocol=https]"
        case "480p":
            formatSelector = "best[height<=480][ext=mp4][protocol=https]/best[height<=480][protocol=https]/best[protocol=https]"
        default:
            formatSelector = "best[ext=mp4][protocol=https]/best[protocol=https]"
        }

        return try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let proc = Process()
                proc.executableURL = URL(fileURLWithPath: binary)
                proc.arguments = [
                    "--no-playlist",
                    "--no-warnings",
                    "-f", formatSelector,
                    "--dump-single-json",
                    inputUrl.absoluteString
                ]
                let outPipe = Pipe()
                let errPipe = Pipe()
                proc.standardOutput = outPipe
                proc.standardError = errPipe

                do {
                    try proc.run()
                    let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
                    let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
                    proc.waitUntilExit()

                    guard proc.terminationStatus == 0 else {
                        let msg = String(data: errData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "exit \(proc.terminationStatus)"
                        continuation.resume(throwing: BTVideoOffloadError.resolveFailed(msg))
                        return
                    }

                    guard let json = try JSONSerialization.jsonObject(with: outData) as? [String: Any],
                          let streamStr = json["url"] as? String,
                          let streamUrl = URL(string: streamStr),
                          streamUrl.scheme?.lowercased() == "https" else {
                        continuation.resume(throwing: BTVideoOffloadError.resolveFailed("Không lấy được HTTPS stream URL hợp lệ"))
                        return
                    }

                    let title = (json["title"] as? String) ?? "Video Offload"
                    let artist = (json["uploader"] as? String) ?? (json["channel"] as? String) ?? ""
                    let extractor = (json["extractor_key"] as? String) ?? "YouTube"
                    let ext = (json["ext"] as? String)?.lowercased() ?? "mp4"
                    let mime = ext == "m3u8" ? "application/x-mpegURL" : "video/mp4"
                    let startSec = Self.extractStartSeconds(from: inputUrl)

                    continuation.resume(returning: BTResolvedStream(
                        originalUrl: inputUrl,
                        streamUrl: streamUrl,
                        title: title,
                        artist: artist,
                        provider: extractor,
                        mimeType: mime,
                        startSeconds: startSec
                    ))
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    public static func extractStartSeconds(from url: URL) -> Double {
        guard let comps = URLComponents(url: url, resolvingAgainstBaseURL: false),
              let tVal = comps.queryItems?.first(where: { $0.name == "t" })?.value else {
            return 0
        }
        let cleaned = tVal.trimmingCharacters(in: CharacterSet(charactersIn: "sS"))
        return Double(cleaned) ?? 0
    }

    public static func buildResumeUrl(_ original: URL, positionSeconds: Double) -> URL {
        guard positionSeconds >= 2,
              var comps = URLComponents(url: original, resolvingAgainstBaseURL: false) else {
            return original
        }
        let host = comps.host?.lowercased() ?? ""
        if host.contains("youtube.com") || host.contains("youtu.be") {
            var items = comps.queryItems ?? []
            items.removeAll { $0.name == "t" }
            items.append(URLQueryItem(name: "t", value: "\(Int(positionSeconds))s"))
            comps.queryItems = items
            return comps.url ?? original
        }
        return original
    }
}
