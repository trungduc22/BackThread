# Changelog

All notable changes to BackThread are documented in this file.

## [`0.5.2`] — Stage 1 Polish: Chromium/Electron `CF_HDROP` & `.fileURL` Drops, Finder Drag Cancel & Defer Cleanup

- **Windows (`WindowsFileDragBackend`, `MeshCoordinator`)**:
  - Exposed `CF_HDROP` alongside `CFSTR_FILEDESCRIPTORW` / `CFSTR_FILECONTENTS` for speculative (`<= 25 MiB`) cross-OS drags so Chrome, Discord, and Electron targets accept drops natively while keeping async `IStream` for Explorer and `> 25 MiB` promise files.
  - Added 30-minute stale staging pruning at startup and 5-minute delayed staging cleanup after virtual drop completion.
  - Extended `VerifyComInteropSelfCheck` to verify speculative `CF_HDROP` + promise `DV_E_FORMATETC` isolation.
- **macOS (`BTMacKvmBackend`, `BTMacFileDragBackend`, `BackThreadMacApp`, `BackThreadMacTests`)**:
  - Added `BTHybridFilePromiseProvider` advertising `.fileURL` alongside `NSFilePromiseProvider` for staged speculative files, multi-Space `hostWindow.collectionBehavior`, and tagged LMB fallback before `beginDraggingSession`.
  - Added `postTaggedEscape()` in `enterRemoteCapture(swapCtrlCmd:cancelLocalDrag:)` when crossing the screen edge during a macOS Finder drag.
  - Deferred `filedrag-staging` directory cleanup by 5 minutes after drop completion and added `testHybridFilePromiseProviderFileUrlAdvertisement`.

## [`0.5.1`] — Stage 1 Hardening: Win32 COM/KVM, Peer→Master Bulk TLS Auth & macOS Promise Fixes

- **Windows Win32 OLE COM & KVM (`WindowsFileDragBackend`, `WindowsKvmBackend`)**:
  - Fixed COM interface pointer handoff (`GetComInterfacePointer` with explicit `Marshal.QueryInterface` for `IID_IDropTarget`, `IID_IDataObject`, `IID_IDropSource`, `IID_IStream`, `IID_ISequentialStream`, and `IID_IEnumFORMATETC` instead of raw `IUnknown*`).
  - Fixed `IAsyncOperation` (`IDataObjectAsyncCapability`) STA lifetime so the drag thread keeps pumping Win32 messages until `EndOperation` completes (preventing `RPC_E_DISCONNECTED`), allowed `QueryGetData(CFSTR_FILECONTENTS, lindex=-1)`, clamped `FILETIME`, implemented `IStream::CopyTo`, and preserved left-mouse-button state across screen edges.
  - Fixed `WindowsKvmBackend.EnterRemoteCapture` `ClipCursor` box (generous centered box instead of 1×1 rect that zeroed `MSLLHOOKSTRUCT.pt` relative deltas), cleanly cancelled local Explorer drag on cross-edge handoff, and fixed `SendInput` virtual-key handling for Win/Apps/PrintScreen/Pause keys.
- **Peer ↔ Master Bulk TLS & Mesh Coordination (`BulkTlsTransport`, `BTBulkTlsTransport`, `MeshCoordinator`, `BackThreadMacApp`)**:
  - Fixed Peer → Master Bulk TLS mutual HMAC-SHA256 authentication on both Windows and macOS via per-device `SessionKeyResolver` so Peer Bulk servers authenticate pulls from their paired Master using the Master's paired session key.
  - Fixed `RegisterOffer` path/item index alignment when missing paths are skipped, eliminated redundant full-file re-hash on Windows `ReadFileAsync`, added graceful TLS finalization + I/O timeouts on macOS `BTBulkTlsServer`/`BTBulkTlsClient`, and added proven-route host fallback (`remoteAddress` + `bulkHost`).
  - Fixed duplicate ghost local node in `MeshCoordinator` when transitioning to TLS `pcId`, fixed infinite `filedrag.cancel` echo loop, prevented connecting Peers from clobbering Master's 2D screen layout, and always loaded local TLS cert for Windows Peer Bulk server.
- **macOS KVM, Peer Client & `NSFilePromiseProvider` (`BTMacKvmBackend`, `BTMacFileDragBackend`, `BTMeshPeerClient`, `BTTlsHostServer`, `BackThreadMacApp`)**:
  - Fixed premature deallocation of weak `NSFilePromiseProvider.delegate` and premature speculative staging cache cleanup before `writePromiseTo` runs; replaced `@MainActor` semaphore lookup with lock-protected `BTSpeculativeStageCache` (`DispatchGroup`) to eliminate deadlocks and duplicate downloads.
  - Enforced `BTBulkPathGuard.sanitizeItemName` on incoming `transferId` and item names, inferred concrete `UTType` by file extension, normalized `NWEndpoint` IPv4-mapped/scoped addresses (`%en0`, `::ffff:`), added multi-host failover + timeout/reconnect in `BTMeshPeerClient`, posted `.flagsChanged` for modifier keys and `mouseEventButtonNumber` for X1/X2, preserved small scroll deltas, and restarted `CGEventTap` immediately when Accessibility is granted.
- **Regression Tests**:
  - Added real Win32 COM ABI/QI/`IStream`/`IAsyncOperation`/`RegisterDragDrop` self-check, Peer→Master distinct-key Bulk TLS tests, ghost-node/cancel-loop/layout tests on Windows, and live loopback Peer→Master `BTBulkTlsServer` + path/address/alignment tests on macOS.

## [`0.5.0`] — Stage 1: Flexible Mesh Hub, Spatial KVM (Win ↔ Mac) & Cross-OS Seamless File Drag

- **Flexible Mesh Hub (`Windows ↔ macOS`, up to 8 peers)**:
  - Raised `MaxPeerSessions` from 4 to 8 across Windows (`HostConfig` / `HostRuntime` / `LanTlsServer`) and macOS (`BTTlsHostServer`).
  - Added Master/Peer role toggle and outbound pinned-TLS Peer Client support (`MeshCoordinator` on Windows, `BTMeshPeerClient` on macOS) reusing the existing `BTH1` mutual HMAC-SHA256 protocol, QR/URI pairing claim, and Bonjour/mDNS `_backthread._tcp` discovery (`MdnsBrowser` + `BTBonjourBrowser`).
  - Negotiated `"mesh-peer-v1"`, `"kvm-v1"`, `"file-drag-v1"`, `deviceKind`, `bulkPort`, and `screenMetrics` in `hello`/`ok`.
- **Spatial KVM (`Windows ↔ macOS`)**:
  - Added binary `LogicalChannel.Input = 8` (max 4096 bytes) and compact 24-byte C11 wire framing (`src/Shared/Protocol/bt_input_wire.h/.c`), linked directly into macOS `CBTWire` and matched byte-for-byte in Windows `InputWire.cs`.
  - Supports relative/absolute mouse, mouse buttons, high-res vertical/horizontal scroll wheel, USB HID usage codes with optional `Ctrl ↔ Cmd` swap, Unicode text commit (Vietnamese IME across OSes), 2D proportional edge crossing with corner dead-zone & anti-accidental dwell, fail-safe release hotkey (`Ctrl+Alt+Home` / double `Scroll Lock`), and 500ms disconnect watchdog auto-release.
  - Native OS capture & injection on Windows (`WH_MOUSE_LL`/`WH_KEYBOARD_LL` + `ClipCursor` + `SendInput`) and macOS (`CGEventTap` + `CGAssociateMouseAndMouseCursorPosition` + `CGEvent`), plus interactive 2D screen-layout arrangement UI on WinUI 3 (`MeshKvmPage`) and SwiftUI (`MeshKvmView`).
- **Cross-OS Native Seamless File Drag (`Windows ↔ macOS`)**:
  - Added 2px invisible screen-edge drag catchers using native OS drop APIs (`IDropTarget` via Native AOT `[GeneratedComClass]` on Windows, `NSDraggingDestination` on macOS — zero Explorer/Finder injection).
  - Added dedicated QoS-isolated Bulk TLS transport (`BulkTlsServer`/`BulkTlsClient` & `BTBulkTlsServer`/`BTBulkTlsClient`, preferring `controlPort + 1` with OmniPush port-conflict fallback and reusing pinned TLS certs + mutual HMAC auth).
  - Smart Hybrid timing: regular files `<= 25 MiB` speculatively pre-stream in background; files `> 25 MiB` or directories send lightweight promise manifests and stream directly on drop (directories stream on the fly with zero temp zip on disk); strict Copy semantics; SHA-256 verification and path-traversal protection.
  - True Native OS Drop on target: Win32 `DoDragDrop` (`IDataObject` + `IAsyncOperation` + `CFSTR_FILEDESCRIPTORW`/`CFSTR_FILECONTENTS` / `CF_HDROP` for folders) on Windows, and `NSFilePromiseProvider` + `beginDraggingSession` on macOS.
- **CI & Automated Tests**:
  - Extended C11 ASan/UBSan + Clang tests (`tests/native/core_test.c`), .NET tests (`tests/BackThread.Tests/MeshKvmFileDragTests.cs`), SwiftPM tests (`BackThreadMacTests.swift`), and added `windows-ci` (unit tests + Native AOT Daemon smoke test + Native AOT WinUI 3 self-test) to `BackThread CI`.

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
