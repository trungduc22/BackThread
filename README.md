# BackThread

[![Release](https://img.shields.io/github/v/release/trungduc22/BackThread?include_prereleases&label=release&style=flat-square)](https://github.com/trungduc22/BackThread/releases/tag/v0.2.0-beta.2)
[![CI](https://github.com/trungduc22/BackThread/actions/workflows/ci.yml/badge.svg)](https://github.com/trungduc22/BackThread/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg?style=flat-square)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square)](#developer-quick-start)
[![Platforms: Windows x64 + iOS 12–18 ARM64](https://img.shields.io/badge/platforms-Windows%2010%2F11%20x64%20%7C%20iOS%2012%E2%80%9318%20ARM64-0078D4?style=flat-square)](#ios-target--packaging-matrix)

**Give an old iPhone (iOS 12–18) sitting in your drawer a second life on your Windows desk.** **BackThread** pairs a Windows 10/11 PC (`.NET 10`, WinUI 3) with an iPhone (`ARM64`, Objective-C / C11 — `.ipa`, TrollStore `.tipa`, rootful & rootless `.deb`) over **Apple USB (`usbmux`)** or **pinned Wi-Fi LAN TLS** for live 48 kHz WASAPI audio routing, Spotify-TV-style ambient media controls, independent External PiP video handoff, top-bar desktop notifications, and bounded file/hash offload jobs.

> **Try It in 30 Seconds ([`v0.2.0-beta.2` Pre-Release](https://github.com/trungduc22/BackThread/releases/tag/v0.2.0-beta.2)):**
> - **Windows 10/11 (x64, no `.NET` SDK needed)**: Download the 1-file installer **`BackThread-Setup-x64.exe`** (per-user, no admin UAC required) or the optional portable **`BackThread-Windows-x64.zip`**.
> - **iOS 12 – iOS 18 (`ARM64`)**: Ready-to-install **`BackThread-iOS12.ipa`**, **`BackThread-iOS12-rootful.deb`**, **`BackThread-iOS13-18.ipa`**, **`BackThread-TrollStore-iOS14-17.tipa`**, **`BackThread-iOS13-14-rootful.deb`**, and **`BackThread-iOS15-18-rootless.deb`** (+ `SHA256SUMS.txt`).
>
> *Maturity note:* 3-OS CI (`ubuntu-latest`, `windows-latest`, `macos-latest` compiling & ad-hoc signing both `iOS 12` legacy dyld and `iOS 13–18` `ARM64`), `51/51` `.NET` tests, `C11` ASan/UBSan palette/protocol tests, `BackThread.Daemon --smoke-test`, and live Windows Spotify-TV WinUI 3 GUI execution pass. Historical USB hardware runs passed on iPhone 6 (`iOS 12.5.8`) through `0.1.2`; live physical iOS 12–18 device QA for the new `v0.2.0-beta.2` packages is pending.

---

## Screenshots & Architecture

### Windows Desktop Dashboard (WinUI 3 · Live Capture)

| Media, WASAPI Audio Routing & Per-App Mixer | Live Overview & Daemon IPC |
| :---: | :---: |
| ![BackThread Windows Media & Audio](docs/images/desktop-media-audio.png) | ![BackThread Windows Overview](docs/images/desktop-overview.png) |

### System Architecture & iOS UI Layout

![BackThread Architecture Diagram](docs/images/hybrid-media-architecture.png)
*System architecture diagram (`docs/images/hybrid-media-architecture.png`). Note: the iOS Now Playing preview below is a rendered UIKit design mockup (`BTTheme`), not a live hardware photo.*

![BackThread Now Playing & 3-Mode Audio Mockup](docs/images/ui-now-playing-mode-a.png)

### Windows & iOS Component Separation

- **Windows Daemon & Host Engine (`net10.0-windows10.0.19041.0`)**:
  - `BackThread.Host` + `BackThread.Tray`: Single user-session coordinator, 48 kHz `WASAPI` loopback (`LoopbackBridge`, `PcmRing`, `PerAppAudioMixer`, `WindowsEndpointAudio`), `LocalApi` loopback HTTP/SSE (`127.0.0.1:23452`), `MediaRouter`, `EventRouter`, Chromium Native Messaging host (`--native-messaging`), `AutomationRuleEngine`, `ChargeGuardService`, and bounded offload `JobScheduler` / `RemoteWorker`.
  - `BackThread.Daemon`: Headless background tray & coordinator process built on [`NativeShellKit`](https://github.com/trungduc22/NativeShellKit) (`0.2.0-alpha.4`) exposing HMAC-authenticated Named Pipe IPC (`--smoke-test` verifiable cross-platform).
  - `BackThread.App`: On-demand WinUI 3 Spotify-TV media dashboard (live 2-color artwork ambient blend, smooth 1.0-second idle dim preserving blended colors, and slide-over `☰` hamburger drawer hiding Overview, Devices & Pairing, Offload & Eco, Deck & Rules, Notifications & Dev, and Diagnostics & Settings) that exits cleanly when closed so idle UI RAM drops to zero while `BackThread.Daemon` stays resident.
- **iOS Companion (`ARM64`, Objective-C / C11)**:
  - `BackThread.app` (embeds `BTAgent`, `bt_wire.c`, `BTPcmRing.c`) and standalone `BackThread.Agent`.
  - `BTAudioReceiver` & `BTAudioSessionCoordinator`: `19,200 B` (`100 ms`) PCM ring buffer, `AudioQueue` playback, post-underrun auto re-priming (`_underrunStreak >= 2`), and 5 audio-focus arbitration policies.
  - `BTDirectMediaPlayer` (Mode A direct Wi-Fi HLS/MP4 `AVPlayer` PiP) & `BTBufferedMediaEngine` (Mode B USB 256 KiB chunked `AVAssetResourceLoaderDelegate` + 24 MiB LRU cache) & opt-in `BTYouTubeEmbedController`.
  - `BTWifiClient`: LAN TLS + QR pairing client.
- **Transport Protocol (`BTH1`)**:
  - 7 bounded logical channels (`Control`, `Audio`, `Media`, `Notify`, `Jobs`, `Files`, `Diag`) over USB `usbmux` (`127.0.0.1:27015 -> :23451`, pure Apple XML-plist without LGPL `libimobiledevice` linkage) or certificate-pinned Wi-Fi LAN TLS (`LanTlsServer`, `LanNetworkDiscovery`, `QrPairingService`).

---

## Feature & Branch Maturity

### Implemented on `master` + Current Branch ([PR #4](https://github.com/trungduc22/BackThread/pull/4))

- **3-Mode Audio Output & Zero-Alloc Buffer Pooling**: `PcOnly` (restores mute state safely on exit/disconnect), `PhoneOnly`, and `Both` over 48 kHz WASAPI loopback + `PerAppAudioMixer` (`PcmRing` pooling, bounded `EventRouter` sweep in PR #4).
- **Wi-Fi LAN TLS & QR Pairing**: Self-signed host certificate pinning + `QRCoder` (`LanTlsServer`, `QrPairingService`, `LanCertificateStore`).
- **Daemon + On-Demand WinUI 3 Dashboard**: `BackThread.Daemon` (headless tray + Named Pipe IPC) paired with `BackThread.App` (`NativeShellKit 0.2.0-alpha.4`).
- **Hybrid Media & Notifications**: `Mode A`/`B`/`C`/`D` handoff, Spotify OAuth 2.0 PKCE + DPAPI (`SpotifyProvider`), YouTube oEmbed (`YouTubeProvider`), priority 0–3 `EventRouter` with privacy masking and top-bar iOS `BTNotificationOverlayView`, Chromium MV3 extension (`extensions/chromium/`).
- **Host Utilities**: `DevSessionMonitor`, `ProcessMonitorService`, `WindowsGpuMonitor`, `ChargeGuardService`, `AutomationRuleEngine`, `SafeFeedProxy`, and bounded `2 GiB` SHA-256 remote worker.

### Open Feature PRs (Not Yet Merged into `master`)

- **[PR #2 (`feat/backthread-wifi-first-and-ios-profiles`)](https://github.com/trungduc22/BackThread/pull/2)**: Milestones C & D — Wi-Fi-first default `auto` transport, per-device 32-byte keys with rotation/revocation, `nw_path_monitor_t` Wi-Fi handover, and 4 explicit iOS 12/15 `.ipa`/`.deb` profiles.
- **[PR #3 (`feat/backthread-input-legacy-web-display-phonebox`)](https://github.com/trungduc22/BackThread/pull/3)**: Milestones E–H — Default-OFF Precision Touchpad & Drawing Pad (`Win32RemoteInputSink`), TLS-only ES5 Legacy Web client, LCD/OLED `DisplayProfileCatalog`, and optional `PhoneBox` compatibility adapter.

### Deliberately Out of Scope / Planned Backlog

- **No virtual Windows kernel audio driver**: Audio capture uses standard WASAPI loopback on the active Windows render endpoint.
- **No DRM stripping or YouTube stream scraping**: Spotify DRM tracks play through Mode C Live PCM; YouTube streams use official oEmbed / foreground `youtube-nocookie` embed only.
- **Physical verification backlog**: Live on-device speaker QA for post-`0.2.0` builds, Wi-Fi LAN TLS audio on physical iOS 15 hardware, interactive WinUI desktop acceptance, and signed MSIX `UserNotificationListener` consent flows (see [docs/NEXT_STEPS.md](docs/NEXT_STEPS.md)).

---

## iOS Target & Packaging Matrix

| Target Profile | Supported iOS | Build Route | Output Format | Verification Boundary |
| --- | --- | --- | --- | --- |
| **Universal Sideload `.ipa`** | iOS 13–18 (`ARM64`) | GitHub Actions `macos-latest` (`xcrun -sdk iphoneos clang -miphoneos-version-min=13.0`) | `BackThread-iOS13-18.ipa` | Compiled, ad-hoc signed & Mach-O validated on `macos-latest` CI; physical iOS 13–18 device QA pending |
| **TrollStore `.tipa`** | iOS 14.0–17.0 (`ARM64`) | GitHub Actions `macos-latest` (`codesign -s -` + `ios_build_support.write_tipa`) | `BackThread-TrollStore-iOS14-17.tipa` | Deterministic ad-hoc signed `.tipa` validated on `macos-latest` CI; physical TrollStore install QA pending |
| **Rootful Jailbreak `.deb`** | iOS 13–14 (`iphoneos-arm`) | GitHub Actions `macos-latest` (`ios_build_support.debian`) | `BackThread-iOS13-14-rootful.deb` | Installs under `/Applications/BackThread.app` (Checkra1n / Unc0ver / Taurine / Odysseyra1n); CI-validated |
| **Rootless Jailbreak `.deb`** | iOS 15–18 (`iphoneos-arm64`) | GitHub Actions `macos-latest` (`ios_build_support.debian_rootless`) | `BackThread-iOS15-18-rootless.deb` | Installs under `/var/jb/Applications/BackThread.app` (Dopamine / Palera1n rootless); CI-validated |
| **`ios12-universal` Legacy `.ipa`** | iOS 12.0 (`ARM64`, SDK 12.4) | [`scripts/build-ios.py`](scripts/build-ios.py) (Zig `0.13.0` + LLD `23.1.5` + `rcodesign`) | `BackThread.ipa` | Historically tested on physical iPhone 6 (`12.5.8`) at `0.1.2`/`6c2fb35`; recent builds pending retest |

> BackThread never bundles Apple SDKs, bypasses AMFI/trustcache, or installs OS tweaks. Ad-hoc `.ipa` builds require user-owned sideloading or provisioning credentials on stock iOS.

---

## Developer Quick Start

### Prerequisites

- **Windows builds & desktop UI**: Windows 10 (19041+) / Windows 11 (`x64`), **.NET 10 SDK (`10.0.x`)**, optional Windows 10/11 SDK for MSIX packaging (`MakeAppx.exe`), and optional `gcc`/`clang` for native `C11` tests.
- **GitHub Packages authentication**: `BackThread.App` and `BackThread.Daemon` reference public [`NativeShellKit`](https://github.com/trungduc22/NativeShellKit) packages (`0.2.0-alpha.4`) configured in [`nuget.config`](nuget.config) and [`Directory.Packages.props`](Directory.Packages.props) (requires a GitHub PAT with `read:packages`).
- **Optional iOS builds**: `macos-latest` Xcode CLT (`xcrun -sdk iphoneos clang`) or `scripts/build-ios.py` with Zig `0.13.0`, LLVM LLD `23.1.5`, Apple iOS 12.4 SDK, and `rcodesign`.

### Build, Smoke Test & Automated Suites

```powershell
# 1. Authenticate GitHub Packages source for NativeShellKit.* (once)
dotnet nuget update source github-nativeshellkit `
  --username <github-username> `
  --password <github-token-with-read-packages> `
  --store-password-in-clear-text `
  --configfile nuget.config

# 2. Build full Windows Desktop solution (Host, Tray, Daemon, WinUI 3 App, Simulator, Tests)
dotnet build BackThread.Desktop.sln -c Release -p:Platform=x64

# 3. Run .NET automated suite (loopback socket, protocol, hybrid media, mixer, daemon contracts)
dotnet run --no-build --project tests/BackThread.Tests/BackThread.Tests.csproj -c Release

# 4. Run cross-platform Daemon IPC smoke test
.\src\Windows\Daemon\bin\Release\net10.0-windows10.0.19041.0\BackThread.Daemon.exe --smoke-test

# 5. Optional: C11 wire & PCM ring unit tests (if GCC is installed)
gcc -std=c11 -Wall -Wextra -Werror -Isrc/Shared/Protocol -Isrc/iOS/AudioReceiver `
  src/Shared/Protocol/bt_wire.c src/iOS/AudioReceiver/BTPcmRing.c tests/native/core_test.c -o artifacts/native-core-tests.exe
.\artifacts\native-core-tests.exe

# 6. Python iOS build & analyzer unit tests
python -m unittest tests/ios_analyzer_test.py tests/ios_device_tool_test.py tests/ios_build_test.py -v
```

### Verification Honesty Summary

| Verification Layer | Execution Scope | Status |
| --- | --- | --- |
| **`linux-core` CI** | `.NET 10` `BackThread.Tests`, `BackThread.Daemon.dll --smoke-test`, `gcc` ASan/UBSan + `clang` C11 tests, `python3` unittest | Automated in `.github/workflows/ci.yml` |
| **`windows-desktop` CI** | `BackThread.Desktop.sln` (`Release | x64`), `BackThread.Tests`, `BackThread.Daemon.exe --smoke-test` | Automated in `.github/workflows/ci.yml` |
| **`macos-ios` CI** | `arm64` `-Werror` iOS 15 compilation & Mach-O validation -> `BackThread-iOS15.ipa` artifact | Automated compilation & packaging (not executed on physical device) |
| **Physical iPhone 6 (`iOS 12.5.8`) + Windows 10** | USB `usbmux`, HMAC auth, 1 MiB worker, 60s continuous WASAPI playback (`6b986ce`/`6c2fb35`) | Historical checkpoint (`0.1.2`); post-`0.2.0` features (`PR #2`/`#3`/`#4`) **NOT TESTED** on physical phone |

---

## Documentation Index

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — Process boundaries, 7-channel `BTH1` protocol, WASAPI rings & external PiP
- [docs/FEATURE_STATUS.md](docs/FEATURE_STATUS.md) — Detailed feature classification & evidence boundaries
- [docs/HARDWARE_TEST_RESULTS.md](docs/HARDWARE_TEST_RESULTS.md) — Physical iPhone 6 hardware logs & reports
- [docs/BUILD_WINDOWS.md](docs/BUILD_WINDOWS.md) & [docs/BUILD_IOS.md](docs/BUILD_IOS.md) — Detailed Windows CLI flags & iOS cross-build guide
- [docs/SECURITY.md](docs/SECURITY.md) — Threat model, HMAC handshake, DPAPI tokens & URL SSRF guards
- [docs/KNOWN_ISSUES.md](docs/KNOWN_ISSUES.md) & [docs/NEXT_STEPS.md](docs/NEXT_STEPS.md) — Known boundaries & hardware acceptance checklist
- [docs/RELEASE_PROCESS.md](docs/RELEASE_PROCESS.md) — Release staging, secret exclusion, checksums, and MSIX packaging
- [CHANGELOG.md](CHANGELOG.md) — Version and active branch history
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — NAudio, QRCoder, NativeShellKit & PhoneBox MIT notices

---

## License

Licensed under the [MIT License](LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for bundled third-party components and attributions.
