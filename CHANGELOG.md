# Changelog

All notable changes to BackThread are documented in this file.

## [`0.2.0-beta.2`] — Spotify-TV Media UI & iOS 13–18 Packaging (`.ipa` / `.tipa` / `.deb`)

- **Spotify-TV Media UI (iOS & Windows `BackThread.App`)**:
  - Added bounded 512-bin 2-color artwork palette extraction (`src/Shared/UI/bt_palette.h` + C11 unit tests, `ArtworkPaletteExtractor.cs`) driving a full-bleed primary/secondary diagonal ambient gradient behind the Now Playing stage.
  - Added smooth **1.0-second ambient idle dim** (dims after inactivity while keeping both blended artwork colors softly visible; wakes smoothly on interaction or track change).
  - Moved secondary utility views (`Overview`, `Devices & Pairing`, `Offload & Eco`, `Deck & Rules`, `Notifications`, `Settings`) behind a clean **3-bar hamburger (`☰`) slide-over drawer** on both iOS (`BTViewController`) and Windows (`MainWindow`).
  - Exposed live Windows SMTC session metadata + bounded album artwork in `DaemonOperations.MediaStatus` so `BackThread.App` reflects playing PC media even before an iPhone connects.
  - Fixed unpackaged WinUI 3 `dotnet publish` in `BackThread.App.csproj` so app `.xbf` and `.pri` files are copied automatically.
- **Universal iOS 13–18 & Jailbreak / TrollStore Packaging**:
  - Lowered `macos-ios` CI deployment target to `-miphoneos-version-min=13.0` (`ARM64`), supporting **iOS 13, 14, 15, 16, 17, and 18**.
  - Added ad-hoc `codesign` + `ios_build_support.write_tipa` and packaged all 4 iOS outputs on `macos-latest` CI: `BackThread-iOS13-18.ipa`, `BackThread-TrollStore-iOS14-17.tipa`, `BackThread-iOS13-14-rootful.deb`, and `BackThread-iOS15-18-rootless.deb`.

## [`0.2.0-beta.1`] — Initial Pre-Release Stream

### Added / Changed on `master` & `perf/lopitan-audio-transport-opt` (`PR #4`)

- **Desktop Daemon & On-Demand WinUI 3 Dashboard**:
  - Upgraded to **.NET 10** (`net10.0` / `net10.0-windows10.0.19041.0`) with Central Package Management (`Directory.Packages.props`) pinning `NativeShellKit.*` (`0.2.0-alpha.4`).
  - Added `BackThread.Daemon` (headless Tray + HMAC Named Pipe IPC + `--smoke-test`) and on-demand WinUI 3 `BackThread.App` (Overview, Media & Audio, Devices & Pairing, Control Deck & Rules, Notifications & Integrations, Offload & Eco, Diagnostics & Settings).
  - Configured 3-OS GitHub Actions CI (`.github/workflows/ci.yml`: `linux-core`, `windows-desktop`, `macos-ios` building `BackThread-iOS15.ipa`).
- **Wi-Fi TLS, Audio & System Utilities**:
  - Added pinned Wi-Fi LAN TLS transport (`LanTlsServer`, `LanNetworkDiscovery`, `QrPairingService`), per-app audio mixer (`PerAppAudioMixer`), `SilenceSleep`, `ChargeGuardService`, `AutomationRuleEngine`, `DevSessionMonitor`, `ProcessMonitorService`, `WindowsGpuMonitor`, and `SafeFeedProxy`.
  - Pooled `PcmRing.FillSine` fixtures, bounded `EventRouter` sweeps, and pooled audio/protocol buffers (`PR #4`).
- **Documentation & Notices**:
  - Rewrote root `README.md` with clear separation between `master`, open feature PRs (`#2`, `#3`, `#4`), iOS 12/15 compatibility, and verified CI vs physical iPhone 6 hardware boundaries.
  - Added `docs/RELEASE_PROCESS.md` and `CHANGELOG.md`.

### Active Feature Branches (Unmerged Open PRs)

- **`PR #2` (`feat/backthread-wifi-first-and-ios-profiles`)**: Wi-Fi-first auto transport with per-device 32-byte credentials, key rotation/revocation, permission gates, `nw_path_monitor_t` Wi-Fi handover, and 4 dual iOS 12/15 rootful/rootless profiles.
- **`PR #3` (`feat/backthread-input-legacy-web-display-phonebox`)**: Default-OFF Precision Touchpad & Drawing Pad (`SendInput`), TLS-only ES5 Legacy Web UI, LCD/OLED `DisplayProfileCatalog`, and optional `PhoneBox` compatibility adapter.

## [`0.1.2` / `6c2fb35`] — Historical Physical iPhone 6 Checkpoint

- Verified USB `usbmux` pairing, mutual HMAC-SHA256 `BTH1` 7-channel protocol, 1 MiB offload worker + SHA-256 verification, and 60-second continuous WASAPI PCM playback on physical iPhone 6 (`iOS 12.5.8`) prior to `0.2.0` desktop/Wi-Fi expansion.
