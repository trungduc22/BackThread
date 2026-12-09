import Foundation

public struct BTNowPlayingSnapshot: Equatable, Sendable {
    public let title: String
    public let artist: String
    public let album: String
    public let source: String
    public let isPlaying: Bool
    public let positionSeconds: Double
    public let durationSeconds: Double
}

public final class BTNowPlayingBridge: @unchecked Sendable {
    public init() {}

    public func pollActiveSnapshot() -> BTNowPlayingSnapshot? {
        if let spotify = querySpotify(), spotify.isPlaying || !spotify.title.isEmpty {
            return spotify
        }
        if let music = queryMusic(), music.isPlaying || !music.title.isEmpty {
            return music
        }
        if let chrome = queryBrowserTab(appName: "Google Chrome", sourceLabel: "Chrome") {
            return chrome
        }
        if let safari = querySafariTab() {
            return safari
        }
        return nil
    }

    public func executeCommand(_ command: String, sourceHint: String?, seekSeconds: Double = 0) {
        let targetApp = resolveTargetApp(sourceHint: sourceHint)
        let cmd = command.lowercased()
        let script: String?

        switch targetApp {
        case "Spotify":
            script = switch cmd {
            case "play": "tell application \"Spotify\" to play"
            case "pause": "tell application \"Spotify\" to pause"
            case "toggle", "playpause": "tell application \"Spotify\" to playpause"
            case "next": "tell application \"Spotify\" to next track"
            case "previous", "prev": "tell application \"Spotify\" to previous track"
            case "seek": "tell application \"Spotify\" to set player position to \(max(0, seekSeconds))"
            default: nil
            }
        case "Music":
            script = switch cmd {
            case "play": "tell application \"Music\" to play"
            case "pause": "tell application \"Music\" to pause"
            case "toggle", "playpause": "tell application \"Music\" to playpause"
            case "next": "tell application \"Music\" to next track"
            case "previous", "prev": "tell application \"Music\" to previous track"
            case "seek": "tell application \"Music\" to set player position to \(max(0, seekSeconds))"
            default: nil
            }
        default:
            script = nil
        }

        if let script {
            _ = runAppleScript(script)
        }
    }

    private func resolveTargetApp(sourceHint: String?) -> String {
        let hint = (sourceHint ?? "").lowercased()
        if hint.contains("spotify") { return "Spotify" }
        if hint.contains("music") { return "Music" }
        if isAppRunning("Spotify") { return "Spotify" }
        if isAppRunning("Music") { return "Music" }
        return "Music"
    }

    private func isAppRunning(_ appName: String) -> Bool {
        let out = runAppleScript("application \"\(appName)\" is running")
        return out?.trimmingCharacters(in: .whitespacesAndNewlines) == "true"
    }

    private func querySpotify() -> BTNowPlayingSnapshot? {
        guard isAppRunning("Spotify") else { return nil }
        let script = """
        tell application "Spotify"
            set st to player state as string
            if st is "stopped" then return ""
            set t to name of current track
            set a to artist of current track
            set al to album of current track
            set pos to player position
            set dur to (duration of current track) / 1000.0
            return st & "|||" & t & "|||" & a & "|||" & al & "|||" & pos & "|||" & dur
        end tell
        """
        return parsePlayerOutput(runAppleScript(script), source: "Spotify")
    }

    private func queryMusic() -> BTNowPlayingSnapshot? {
        guard isAppRunning("Music") else { return nil }
        let script = """
        tell application "Music"
            set st to player state as string
            if st is "stopped" then return ""
            set t to name of current track
            set a to artist of current track
            set al to album of current track
            set pos to player position
            set dur to duration of current track
            return st & "|||" & t & "|||" & a & "|||" & al & "|||" & pos & "|||" & dur
        end tell
        """
        return parsePlayerOutput(runAppleScript(script), source: "Apple Music")
    }

    private func queryBrowserTab(appName: String, sourceLabel: String) -> BTNowPlayingSnapshot? {
        guard isAppRunning(appName) else { return nil }
        let script = """
        tell application "\(appName)"
            if (count of windows) = 0 then return ""
            set t to title of active tab of front window
            set u to URL of active tab of front window
            return t & "|||" & u
        end tell
        """
        guard let raw = runAppleScript(script)?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty else { return nil }
        let parts = raw.components(separatedBy: "|||")
        guard parts.count >= 2 else { return nil }
        let urlLower = parts[1].lowercased()
        guard urlLower.contains("youtube.com/watch") || urlLower.contains("music.youtube.com") || urlLower.contains("twitch.tv") else {
            return nil
        }
        return BTNowPlayingSnapshot(
            title: parts[0],
            artist: sourceLabel,
            album: "",
            source: sourceLabel,
            isPlaying: true,
            positionSeconds: 0,
            durationSeconds: 0
        )
    }

    private func querySafariTab() -> BTNowPlayingSnapshot? {
        guard isAppRunning("Safari") else { return nil }
        let script = """
        tell application "Safari"
            if (count of windows) = 0 then return ""
            set t to name of current tab of front window
            set u to URL of current tab of front window
            return t & "|||" & u
        end tell
        """
        guard let raw = runAppleScript(script)?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty else { return nil }
        let parts = raw.components(separatedBy: "|||")
        guard parts.count >= 2 else { return nil }
        let urlLower = parts[1].lowercased()
        guard urlLower.contains("youtube.com/watch") || urlLower.contains("music.youtube.com") else {
            return nil
        }
        return BTNowPlayingSnapshot(
            title: parts[0],
            artist: "Safari",
            album: "",
            source: "Safari",
            isPlaying: true,
            positionSeconds: 0,
            durationSeconds: 0
        )
    }

    private func parsePlayerOutput(_ raw: String?, source: String) -> BTNowPlayingSnapshot? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty else { return nil }
        let parts = trimmed.components(separatedBy: "|||")
        guard parts.count >= 6 else { return nil }
        let isPlaying = parts[0].lowercased() == "playing"
        let pos = Double(parts[4].replacingOccurrences(of: ",", with: ".")) ?? 0
        let dur = Double(parts[5].replacingOccurrences(of: ",", with: ".")) ?? 0
        return BTNowPlayingSnapshot(
            title: parts[1],
            artist: parts[2],
            album: parts[3],
            source: source,
            isPlaying: isPlaying,
            positionSeconds: max(0, pos),
            durationSeconds: max(0, dur)
        )
    }

    private func runAppleScript(_ source: String) -> String? {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
        proc.arguments = ["-e", source]
        let outPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = FileHandle.nullDevice
        do {
            try proc.run()
            let data = outPipe.fileHandleForReading.readDataToEndOfFile()
            proc.waitUntilExit()
            guard proc.terminationStatus == 0 else { return nil }
            return String(data: data, encoding: .utf8)
        } catch {
            return nil
        }
    }
}
